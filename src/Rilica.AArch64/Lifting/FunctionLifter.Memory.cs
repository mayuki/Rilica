using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Loads and stores. They stay in the order in which the machine code has them.</summary>
internal sealed partial class FunctionLifter
{
    /// <summary>A load or a store of one register.</summary>
    private void Transfer(A64Instruction instruction)
    {
        const uint store = 0, signedTo64 = 2, doubleword = 3;
        uint size = instruction.size, kind = instruction.opc;
        if (instruction.VR != 0)
        {
            TransferVector(instruction);
            return;
        }

        if (size == doubleword && kind == signedTo64)
        {
            // prfm, prfum
            if (IsOfData(instruction.Rt))
            {
                Prefetch(instruction.Rt, PlaceOf(instruction, ReadOrStack(instruction.Rn), (int)doubleword));
            }

            _relocation = null;
            return;
        }

        // What the linker's table of addresses would have is known, whatever the register has
        if (size == doubleword && kind != store && TakeRelocation(ElfRelocationType.LD64_GOT_LO12_NC) is { } entry)
        {
            Write(instruction.Rt, NumberOf(entry));
            return;
        }

        var type = IRTypes.OfBits(8 << (int)size);
        if (kind != store && instruction.Rn == ZeroRegister && FixedDistance(instruction, (int)size) is { } place && ReadArgument(place, type) is { } argument)
        {
            WriteLoaded(instruction, argument);
            return;
        }

        var start = ReadOrStack(instruction.Rn);
        var pointer = PlaceOf(instruction, start, (int)size);
        Value? loaded = null;
        if (kind == store)
        {
            _build.Store(_build.Truncate(Read64(instruction.Rt), type), pointer);
        }
        else
        {
            loaded = _build.Load(type, pointer);
        }

        // (Arm leaves open what happens where the register that is loaded is the one with the address: the load wins)
        MoveStart(instruction, start);
        if (loaded is not null)
        {
            WriteLoaded(instruction, loaded);
        }
    }

    /// <summary>
    /// Whether what a <c>prfm</c> names is data of one of the three caches: not instructions (<c>pli</c>), not the cache of the
    /// whole system (<c>pldslc</c>, for which a host has no word), and no operation that Arm has kept for later.
    /// </summary>
    private static bool IsOfData(uint operation) => operation >> 3 is 0 or 2 && ((operation >> 1) & 3) != 3;

    /// <summary>
    /// Tells that a place is going to be read or written (<c>prfm</c>). Nothing depends on whether it is done but the time:
    /// code that walks through memory in steps larger than the processor follows by itself (the blocks of a picture that
    /// motion vectors point at) waits for each of them without it. It becomes what C's <c>__builtin_prefetch</c> is.
    /// </summary>
    /// <remarks>
    /// Only the cache is told on, and not that the data is used once (<c>pldl1strm</c>). LLVM has one number for both, and
    /// its 0 is <c>prefetchnta</c> on x64, which leaves the data out of the second cache on Intel's processors: what is
    /// fetched early can be gone again before it is read. FFmpeg asks for a picture's blocks so, four macroblocks ahead:
    /// against no hint at all, <c>prefetchnta</c> took 2% off its H.264 decoder's time and <c>prefetcht0</c> 10%. What is
    /// really read once is read soon, and that read fills the caches anyway.
    /// </remarks>
    /// <param name="operation">The instruction's operation: what for, which cache, and whether it is used once.</param>
    private void Prefetch(uint operation, Value pointer)
    {
        // LLVM counts the other way: 3 is the nearest cache
        uint level = (operation >> 1) & 3;
        bool isWrite = operation >> 3 == 2;
        _build.Call(
            "llvm.prefetch.p0", IRTypes.Void, pointer, InstructionBuilder.Constant(IRTypes.I32, isWrite ? 1 : 0),
            InstructionBuilder.Constant(IRTypes.I32, 3 - level), InstructionBuilder.Constant(IRTypes.I32, 1));
    }

    /// <summary>The place that a load or a store of one register is of.</summary>
    /// <param name="start">What the register with the address has.</param>
    /// <param name="scale">The logarithm of the size in bytes.</param>
    private Value PlaceOf(A64Instruction instruction, Value start, int scale)
    {
        switch (instruction.Group)
        {
            case A64Group.ldst_pos when TakeRelocation(LowPartOf(scale)) is { } relocation:
                return _build.PointerTo(AddLowPart(start, relocation), 0);
            case A64Group.ldst_pos:
                return _build.PointerTo(start, (long)instruction.imm12 << scale);
            case A64Group.ldst_regoff:
                return _build.PointerTo(_build.Add(start, Extended(instruction.Rm, instruction.option, instruction.S != 0 ? scale : 0, IRTypes.I64)), 0);
            case A64Group.ldst_immpost:
                return _build.PointerTo(start, 0);
            default:
                return _build.PointerTo(start, A64Instruction.Signed(instruction.imm9, 9));
        }
    }

    /// <summary>Moves the register with the address, where the load or the store does.</summary>
    private void MoveStart(A64Instruction instruction, Value start)
    {
        if (instruction.Group is A64Group.ldst_immpost or A64Group.ldst_immpre)
        {
            WriteOrStack(instruction.Rn, _build.Add(start, InstructionBuilder.Constant(IRTypes.I64, A64Instruction.Signed(instruction.imm9, 9))));
        }
    }

    private void WriteLoaded(A64Instruction instruction, Value loaded)
    {
        const uint signedTo64 = 2, signedTo32 = 3;
        Write(instruction.Rt, instruction.opc switch
        {
            signedTo64 => _build.SignExtend(loaded, IRTypes.I64),
            signedTo32 => _build.SignExtend(loaded, IRTypes.I32),
            _ => AsExpected(instruction.Rt, loaded),
        });
    }

    /// <summary>
    /// What a load gives, or the address that it is taken to give because a jump goes by it (<see cref="_expected"/>).
    /// </summary>
    private Value AsExpected(uint register, Value loaded)
    {
        var at = new RegisterAt(_place, (int)register);
        if (_expected.TryGetValue(at, out var address))
        {
            _loadsAsExpected.Add((at, (LoadInst)loaded));
            var expected = NumberOf(address);
            _build.Call(MachineCodeFunctions.Expect, IRTypes.Void, loaded, expected);
            return expected;
        }

        if (loaded is LoadInst { Type: IntType { Bits: 64 } } load)
        {
            _loads.Add((at, load));
        }

        return loaded;
    }

    /// <summary>How far from its register a load is where that is a number and the register stays; null for the others.</summary>
    private long? FixedDistance(A64Instruction instruction, int scale) => instruction.Group switch
    {
        _ when _relocation is not null => null,
        A64Group.ldst_pos => (long)instruction.imm12 << scale,
        A64Group.ldst_unscaled => A64Instruction.Signed(instruction.imm9, 9),
        _ => null,
    };

    /// <summary>The relocation of a load or a store of a size that has the lower bits of an address.</summary>
    private static ElfRelocationType LowPartOf(int scale) => scale switch
    {
        0 => ElfRelocationType.LDST8_ABS_LO12_NC,
        1 => ElfRelocationType.LDST16_ABS_LO12_NC,
        2 => ElfRelocationType.LDST32_ABS_LO12_NC,
        3 => ElfRelocationType.LDST64_ABS_LO12_NC,
        _ => ElfRelocationType.LDST128_ABS_LO12_NC,
    };

    /// <summary>A load or a store of two registers that lie side by side in memory.</summary>
    private void TransferPair(A64Instruction instruction)
    {
        const uint doublewords = 2;
        bool isVector = instruction.VR != 0;
        var type = instruction.opc == doublewords ? IRTypes.I64 : IRTypes.I32;
        long size = isVector ? 4 << (int)instruction.opc : type.Size, distance = A64Instruction.Signed(instruction.imm7, 7) * size;
        if (!isVector && instruction.L != 0 && instruction.Rn == ZeroRegister && instruction.Group is A64Group.ldstpair_off or A64Group.ldstnapair_offs &&
            ReadArgument(distance, type) is { } firstArgument && ReadArgument(distance + type.Size, type) is { } secondArgument)
        {
            WriteLoadedPair(instruction, firstArgument, secondArgument);
            return;
        }

        var start = ReadOrStack(instruction.Rn);
        long before = instruction.Group == A64Group.ldstpair_post ? 0 : distance;
        Value first = _build.PointerTo(start, before), second = _build.PointerTo(start, before + size);
        Value? one = null, other = null;
        if (instruction.L == 0)
        {
            _build.Store(isVector ? ReadBytes(instruction.Rt, size) : _build.Truncate(Read64(instruction.Rt), type), first);
            _build.Store(isVector ? ReadBytes(instruction.Rt2, size) : _build.Truncate(Read64(instruction.Rt2), type), second);
        }
        else
        {
            var loaded = isVector ? TypeOfBytes(size) : type;
            (one, other) = (_build.Load(loaded, first), _build.Load(loaded, second));
        }

        if (instruction.Group is A64Group.ldstpair_post or A64Group.ldstpair_pre)
        {
            WriteOrStack(instruction.Rn, _build.Add(start, InstructionBuilder.Constant(IRTypes.I64, distance)));
        }

        if (one is not null && other is not null)
        {
            WriteLoadedPair(instruction, one, other);
        }
    }

    private void WriteLoadedPair(A64Instruction instruction, Value one, Value other)
    {
        const uint signedTo64 = 1;
        if (instruction.VR != 0)
        {
            WriteVector(instruction.Rt, one);
            WriteVector(instruction.Rt2, other);
            return;
        }

        Write(instruction.Rt, instruction.opc == signedTo64 ? _build.SignExtend(one, IRTypes.I64) : AsExpected(instruction.Rt, one));
        Write(instruction.Rt2, instruction.opc == signedTo64 ? _build.SignExtend(other, IRTypes.I64) : AsExpected(instruction.Rt2, other));
    }
}
