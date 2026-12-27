using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Loads and stores of general registers. They stay in the order in which the machine code has them.</summary>
internal sealed partial class FunctionLifter
{
    /// <summary>A load or a store of one register.</summary>
    private void Transfer(A64Instruction instruction)
    {
        const uint store = 0, signedTo64 = 2, signedTo32 = 3, doubleword = 3;
        uint size = instruction.size, kind = instruction.opc;
        if (instruction.VR != 0)
        {
            // (its relocation says nothing more)
            _relocation = null;
            Missing(instruction);
            return;
        }

        if (size == doubleword && kind == signedTo64)
        {
            // prfm: nothing depends on whether it is done
            _relocation = null;
            return;
        }

        // What the linker's table of addresses would have is known, whatever the register has
        if (size == doubleword && kind != store && TakeRelocation(ElfRelocationType.LD64_GOT_LO12_NC) is { } entry)
        {
            Write(instruction.Rt, NumberOf(entry));
            return;
        }

        var start = ReadOrStack(instruction.Rn) ?? InstructionBuilder.Undefined(IRTypes.I64);
        long after = 0;
        Value pointer;
        switch (instruction.Group)
        {
            case A64Group.ldst_pos when TakeRelocation(LowPartOf(size)) is { } relocation:
                pointer = _build.PointerTo(AddLowPart(start, relocation), 0);
                break;
            case A64Group.ldst_pos:
                pointer = _build.PointerTo(start, (long)instruction.imm12 << (int)size);
                break;
            case A64Group.ldst_regoff:
                pointer = _build.PointerTo(_build.Add(start, Extended(instruction.Rm, instruction.option, instruction.S != 0 ? (int)size : 0, IRTypes.I64)), 0);
                break;
            case A64Group.ldst_immpost:
                pointer = _build.PointerTo(start, 0);
                after = A64Instruction.Signed(instruction.imm9, 9);
                break;
            case A64Group.ldst_immpre:
                after = A64Instruction.Signed(instruction.imm9, 9);
                pointer = _build.PointerTo(start, after);
                break;
            default:
                pointer = _build.PointerTo(start, A64Instruction.Signed(instruction.imm9, 9));
                break;
        }

        var type = IRTypes.OfBits(8 << (int)size);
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
        if (instruction.Group is A64Group.ldst_immpost or A64Group.ldst_immpre)
        {
            Write(instruction.Rn, _build.Add(start, InstructionBuilder.Constant(IRTypes.I64, after)));
        }

        if (loaded is not null)
        {
            Write(instruction.Rt, kind switch
            {
                signedTo64 => _build.SignExtend(loaded, IRTypes.I64),
                signedTo32 => _build.SignExtend(loaded, IRTypes.I32),
                _ => loaded,
            });
        }
    }

    /// <summary>The relocation of a load or a store of a size that has the lower bits of an address.</summary>
    private static ElfRelocationType LowPartOf(uint size) => size switch
    {
        0 => ElfRelocationType.LDST8_ABS_LO12_NC,
        1 => ElfRelocationType.LDST16_ABS_LO12_NC,
        2 => ElfRelocationType.LDST32_ABS_LO12_NC,
        _ => ElfRelocationType.LDST64_ABS_LO12_NC,
    };

    /// <summary>A load or a store of two registers that lie side by side in memory.</summary>
    private void TransferPair(A64Instruction instruction)
    {
        const uint signedTo64 = 1, doublewords = 2;
        if (instruction.VR != 0)
        {
            Missing(instruction);
            return;
        }

        var type = instruction.opc == doublewords ? IRTypes.I64 : IRTypes.I32;
        var start = ReadOrStack(instruction.Rn) ?? InstructionBuilder.Undefined(IRTypes.I64);
        long distance = A64Instruction.Signed(instruction.imm7, 7) * type.Size;
        long before = instruction.Group == A64Group.ldstpair_post ? 0 : distance;
        Value first = _build.PointerTo(start, before), second = _build.PointerTo(start, before + type.Size);
        Value? one = null, other = null;
        if (instruction.L == 0)
        {
            _build.Store(_build.Truncate(Read64(instruction.Rt), type), first);
            _build.Store(_build.Truncate(Read64(instruction.Rt2), type), second);
        }
        else
        {
            (one, other) = (_build.Load(type, first), _build.Load(type, second));
        }

        if (instruction.Group is A64Group.ldstpair_post or A64Group.ldstpair_pre)
        {
            Write(instruction.Rn, _build.Add(start, InstructionBuilder.Constant(IRTypes.I64, distance)));
        }

        if (one is not null && other is not null)
        {
            Write(instruction.Rt, instruction.opc == signedTo64 ? _build.SignExtend(one, IRTypes.I64) : one);
            Write(instruction.Rt2, instruction.opc == signedTo64 ? _build.SignExtend(other, IRTypes.I64) : other);
        }
    }
}
