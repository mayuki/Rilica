using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Loads and stores of vector registers.</summary>
internal sealed partial class FunctionLifter
{
    /// <summary>
    /// What some bytes in memory are taken for: a vector where they fill one, and a number where they are its lowest
    /// element.
    /// </summary>
    private static IRType TypeOfBytes(long size) => size switch
    {
        16 => IRTypes.Whole,
        8 => IRTypes.VectorOf(8, 8),
        _ => IRTypes.OfBits((int)size * 8),
    };

    /// <summary>The lowest bytes of a vector register, for a store.</summary>
    private Value ReadBytes(uint register, long size) =>
        TypeOfBytes(size) is VectorType vector ? ReadVector(register, vector) : _build.Lowest(ReadWhole(register), TypeOfBytes(size));

    /// <summary>A load or a store of one vector register, or of its lowest bytes (<c>ldr q0</c>, <c>str b0</c>).</summary>
    private void TransferVector(A64Instruction instruction)
    {
        bool isLoad = (instruction.opc & 1) != 0;
        int scale = (int)(instruction.size | (instruction.opc >> 1 << 2)), size = 1 << scale;
        if (isLoad && size <= 8 && instruction.Rn == ZeroRegister && FixedDistance(instruction, scale) is { } place &&
            ReadArgument(place, IRTypes.OfBits(size * 8)) is { } argument)
        {
            WriteVector(instruction.Rt, argument);
            return;
        }

        var start = ReadOrStack(instruction.Rn);
        var pointer = PlaceOf(instruction, start, scale);
        if (isLoad)
        {
            WriteVector(instruction.Rt, _build.Load(TypeOfBytes(size), pointer));
        }
        else
        {
            _build.Store(ReadBytes(instruction.Rt, size), pointer);
        }

        MoveStart(instruction, start);
    }

    /// <summary>A load of a vector register from a fixed distance.</summary>
    private void LoadVectorLiteral(A64Instruction instruction, Reference? from)
    {
        var type = TypeOfBytes(4 << (int)instruction.opc);
        if (from is { } place && _source.BytesAt(place, type.Size) is { } bytes)
        {
            // (with the zeros above it: there is no vector of 32 bits)
            byte[] all = new byte[16];
            bytes.CopyTo(all);
            WriteVector(instruction.Rt, InstructionBuilder.OfBytes(IRTypes.VectorOf(8, 16), all));
        }
        else
        {
            WriteVector(instruction.Rt, _build.Load(type, _build.PointerTo(NumberOf(from), 0)));
        }
    }

    // ---- Several registers, and single elements ----

    /// <summary>Loads and stores of one to four registers, whose elements lie one after another or take turns.</summary>
    private void TransferStructures(A64Instruction instruction)
    {
        (int registers, bool takeTurns) = instruction.opcode switch
        {
            0b0000 => (4, true),
            0b0010 => (4, false),
            0b0100 => (3, true),
            0b0110 => (3, false),
            0b0111 => (1, false),
            0b1000 => (2, true),
            _ => (2, false),
        };
        long size = instruction.Q != 0 ? 16 : 8;
        var start = ReadOrStack(instruction.Rn);
        if (takeTurns)
        {
            var type = IRTypes.VectorOf(8 << (int)instruction.size, size);
            string name = $"llvm.aarch64.neon.{(instruction.L != 0 ? "ld" : "st")}{registers}.{IRTypes.NameOf(type)}.p0";
            var pointer = _build.PointerTo(start, 0);
            if (instruction.L != 0)
            {
                var loaded = _build.Call(name, IRTypes.Packed([.. Enumerable.Repeat<IRType>(type, registers)]), pointer);
                for (int i = 0; i < registers; i++)
                {
                    WriteVector(After(instruction.Rt, i), _build.ExtractLeaf(loaded, [i], type));
                }
            }
            else
            {
                _build.Call(name, IRTypes.Void, [.. Enumerable.Range(0, registers).Select(i => ReadVector(After(instruction.Rt, i), type)), pointer]);
            }
        }
        else
        {
            for (int i = 0; i < registers; i++)
            {
                var pointer = _build.PointerTo(start, i * size);
                if (instruction.L != 0)
                {
                    WriteVector(After(instruction.Rt, i), _build.Load(TypeOfBytes(size), pointer));
                }
                else
                {
                    _build.Store(ReadBytes(After(instruction.Rt, i), size), pointer);
                }
            }
        }

        MoveStart(instruction, start, registers * size);
    }

    /// <summary>
    /// Loads and stores of one element of each of one to four registers, and loads of one for all elements of a register.
    /// </summary>
    private void TransferElements(A64Instruction instruction)
    {
        int registers = (int)(((instruction.opcode & 1) << 1) | instruction.R) + 1, scale = (int)instruction.opcode >> 1, index = 0;
        bool isForAll = scale == 3;
        if (isForAll)
        {
            scale = (int)instruction.size;
        }
        else
        {
            // The number of the element is in as many of these four bits as there are elements of the size
            int bits = (int)((instruction.Q << 3) | (instruction.S << 2) | instruction.size);
            scale = scale == 2 && (instruction.size & 1) != 0 ? 3 : scale;
            index = bits >> scale;
        }

        int size = 1 << scale;
        var element = IRTypes.OfBits(size * 8);
        var start = ReadOrStack(instruction.Rn);
        for (int i = 0; i < registers; i++)
        {
            uint register = After(instruction.Rt, i);
            var pointer = _build.PointerTo(start, i * size);
            var whole = IRTypes.VectorOf(size * 8, 16);
            if (isForAll)
            {
                WriteVector(register, _build.Repeat(_build.Load(element, pointer), IRTypes.VectorOf(size * 8, instruction.Q != 0 ? 16 : 8)));
            }
            else if (instruction.L != 0)
            {
                WriteVector(register, _build.Insert(ReadVector(register, whole), _build.Load(element, pointer), index));
            }
            else
            {
                _build.Store(_build.Extract(ReadVector(register, whole), index), pointer);
            }
        }

        MoveStart(instruction, start, registers * size);
    }

    /// <summary>The register that follows another by some places; the first follows the last.</summary>
    private static uint After(uint register, int places) => (register + (uint)places) % Registers.VectorRegisters;

    /// <summary>Moves the register with the address by what was loaded or stored, or by what a register has.</summary>
    private void MoveStart(A64Instruction instruction, Value start, long size)
    {
        if (instruction.Group is A64Group.asisdlsep or A64Group.asisdlsop)
        {
            WriteOrStack(instruction.Rn, _build.Add(start, instruction.Rm == ZeroRegister ? InstructionBuilder.Constant(IRTypes.I64, size) : Read64(instruction.Rm)));
        }
    }
}
