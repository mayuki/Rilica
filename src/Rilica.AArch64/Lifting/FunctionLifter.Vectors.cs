using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Vector registers, and the instructions that move and combine what is in them.</summary>
/// <remarks>
/// An instruction for 64 bits is one on a vector of that size, as it is for clang, and makes the upper half of its
/// register zero. That is a step of its own, which nothing needs that takes only the lower half again.
/// </remarks>
internal sealed partial class FunctionLifter
{
    // ---- Registers ----

    /// <summary>What a vector register has, without its elements being known (<see cref="IRTypes.Whole"/>).</summary>
    private Value ReadWhole(uint register) => _registers.Read(_build.Block, Registers.FirstVector + (int)register);

    /// <summary>What a vector register has as a vector of 128 bits, or its lower half as one of 64.</summary>
    private Value ReadVector(uint register, VectorType type) =>
        type.Size == 16 ? _build.Reinterpret(ReadWhole(register), type) : _build.LowerHalf(ReadWhole(register), type);

    /// <summary>Writes a vector register. What is narrower than it is zero above.</summary>
    private void WriteVector(uint register, Value value) =>
        _registers.Write(_build.Block, Registers.FirstVector + (int)register, _build.Reinterpret(value.Type.Size == 16 ? value : _build.Widen(value), IRTypes.Whole));

    /// <summary>The vector that an instruction with the fields <c>Q</c> and <c>size</c> is for.</summary>
    private static VectorType VectorOf(A64Instruction instruction) => IRTypes.VectorOf(8 << (int)instruction.size, instruction.Q != 0 ? 16 : 8);

    /// <summary>
    /// The vector to take registers as for what makes no difference between elements: what they were computed as, for the
    /// compiler knows what is done with vectors of one type one after another.
    /// </summary>
    private VectorType VectorOfBits(A64Instruction instruction, params ReadOnlySpan<uint> registers)
    {
        long size = instruction.Q != 0 ? 16 : 8;
        foreach (uint register in registers)
        {
            if (InstructionBuilder.Origin(ReadWhole(register)) is { Type: VectorType { Element: IntType { Bits: >= 8 and var bits } } } and not (PhiInst or LoadInst or IR.Constant))
            {
                return IRTypes.VectorOf(bits, size);
            }
        }

        return IRTypes.VectorOf(8, size);
    }

    // ---- Three registers of the same kind ----

    /// <summary>What computes each element from those of two registers in its place.</summary>
    private void ComputeVector(A64Instruction instruction)
    {
        switch (instruction.Encoding)
        {
            case A64Encoding.AND_asimdsame_only or A64Encoding.BIC_asimdsame_only or A64Encoding.ORR_asimdsame_only or A64Encoding.ORN_asimdsame_only or A64Encoding.EOR_asimdsame_only:
            {
                var type = VectorOfBits(instruction, instruction.Rn, instruction.Rm);
                Value a = ReadVector(instruction.Rn, type), b = ReadVector(instruction.Rm, type);
                WriteVector(instruction.Rd, instruction.Encoding switch
                {
                    A64Encoding.AND_asimdsame_only => _build.And(a, b),
                    A64Encoding.BIC_asimdsame_only => _build.And(a, _build.Not(b)),
                    A64Encoding.ORR_asimdsame_only => _build.Or(a, b),
                    A64Encoding.ORN_asimdsame_only => _build.Or(a, _build.Not(b)),
                    _ => _build.Xor(a, b),
                });
                return;
            }

            case A64Encoding.BSL_asimdsame_only:
                Choose(instruction, instruction.Rd, instruction.Rn, instruction.Rm);
                return;
            case A64Encoding.BIT_asimdsame_only:
                Choose(instruction, instruction.Rm, instruction.Rn, instruction.Rd);
                return;
            case A64Encoding.BIF_asimdsame_only:
                Choose(instruction, instruction.Rm, instruction.Rd, instruction.Rn);
                return;
        }

        Func<Value, Value, Value>? compute = instruction.Encoding switch
        {
            A64Encoding.ADD_asimdsame_only or A64Encoding.ADD_asisdsame_only => _build.Add,
            A64Encoding.SUB_asimdsame_only or A64Encoding.SUB_asisdsame_only => _build.Subtract,
            A64Encoding.CMEQ_asimdsame_only or A64Encoding.CMEQ_asisdsame_only => Compared(IntPredicate.Eq),
            A64Encoding.CMGE_asimdsame_only or A64Encoding.CMGE_asisdsame_only => Compared(IntPredicate.Sge),
            A64Encoding.CMGT_asimdsame_only or A64Encoding.CMGT_asisdsame_only => Compared(IntPredicate.Sgt),
            A64Encoding.CMHI_asimdsame_only or A64Encoding.CMHI_asisdsame_only => Compared(IntPredicate.Ugt),
            A64Encoding.CMHS_asimdsame_only or A64Encoding.CMHS_asisdsame_only => Compared(IntPredicate.Uge),
            A64Encoding.CMTST_asimdsame_only or A64Encoding.CMTST_asisdsame_only =>
                (left, right) => _build.CompareElements(IntPredicate.Ne, _build.And(left, right), InstructionBuilder.Zero(left.Type)),
            _ => null,
        };
        if (compute is null)
        {
            Missing(instruction);
            return;
        }

        var vector = instruction.Group == A64Group.asisdsame ? IRTypes.VectorOf(64, 8) : VectorOf(instruction);
        WriteVector(instruction.Rd, compute(ReadVector(instruction.Rn, vector), ReadVector(instruction.Rm, vector)));

        Func<Value, Value, Value> Compared(IntPredicate predicate) => (left, right) => _build.CompareElements(predicate, left, right);
    }

    /// <summary>The bits of one register where another has ones, and those of a third where it has zeros.</summary>
    private void Choose(A64Instruction instruction, uint where, uint ones, uint zeros)
    {
        var type = VectorOfBits(instruction, where, ones, zeros);
        var mask = ReadVector(where, type);
        WriteVector(instruction.Rd, _build.Or(_build.And(mask, ReadVector(ones, type)), _build.And(_build.Not(mask), ReadVector(zeros, type))));
    }

    // ---- One register ----

    /// <summary>What computes each element from one of another register, or puts them in another order.</summary>
    private void ComputeVectorOfOne(A64Instruction instruction)
    {
        if (instruction.Encoding == A64Encoding.NOT_asimdmisc_R)
        {
            WriteVector(instruction.Rd, _build.Not(ReadVector(instruction.Rn, VectorOfBits(instruction, instruction.Rn))));
            return;
        }

        Func<Value, Value>? compute = instruction.Encoding switch
        {
            A64Encoding.CMEQ_asimdmisc_Z or A64Encoding.CMEQ_asisdmisc_Z => WithZero(IntPredicate.Eq),
            A64Encoding.CMGE_asimdmisc_Z or A64Encoding.CMGE_asisdmisc_Z => WithZero(IntPredicate.Sge),
            A64Encoding.CMGT_asimdmisc_Z or A64Encoding.CMGT_asisdmisc_Z => WithZero(IntPredicate.Sgt),
            A64Encoding.CMLE_asimdmisc_Z or A64Encoding.CMLE_asisdmisc_Z => WithZero(IntPredicate.Sle),
            A64Encoding.CMLT_asimdmisc_Z or A64Encoding.CMLT_asisdmisc_Z => WithZero(IntPredicate.Slt),
            A64Encoding.NEG_asimdmisc_R or A64Encoding.NEG_asisdmisc_R => value => _build.Subtract(InstructionBuilder.Zero(value.Type), value),
            A64Encoding.REV64_asimdmisc_R => value => Turned(value, 64),
            A64Encoding.REV32_asimdmisc_R => value => Turned(value, 32),
            A64Encoding.REV16_asimdmisc_R => value => Turned(value, 16),
            _ => null,
        };
        if (compute is null)
        {
            Missing(instruction);
            return;
        }

        WriteVector(instruction.Rd, compute(ReadVector(instruction.Rn, instruction.Group == A64Group.asisdmisc ? IRTypes.VectorOf(64, 8) : VectorOf(instruction))));

        Func<Value, Value> WithZero(IntPredicate predicate) => value => _build.CompareElements(predicate, value, InstructionBuilder.Zero(value.Type));

        // The elements of each group of so many bits in the opposite order
        Value Turned(Value value, int bits)
        {
            var type = (VectorType)value.Type;
            int last = (bits / type.Element.IntegerBits) - 1;
            return _build.Shuffle(value, null, [.. Enumerable.Range(0, type.Count).Select(i => i ^ last)]);
        }
    }

    // ---- Elements of two registers in another order ----

    private void Extract(A64Instruction instruction)
    {
        var type = IRTypes.VectorOf(8, instruction.Q != 0 ? 16 : 8);
        WriteVector(instruction.Rd, _build.Shuffle(
            ReadVector(instruction.Rn, type), ReadVector(instruction.Rm, type), [.. Enumerable.Range((int)instruction.imm4, type.Count)]));
    }

    private void Permute(A64Instruction instruction)
    {
        var type = VectorOf(instruction);
        int count = type.Count, half = count / 2;
        Func<int, int>? place = instruction.Encoding switch
        {
            A64Encoding.UZP1_asimdperm_only => static i => 2 * i,
            A64Encoding.UZP2_asimdperm_only => static i => (2 * i) + 1,
            A64Encoding.TRN1_asimdperm_only => i => (i & ~1) + ((i & 1) * count),
            A64Encoding.TRN2_asimdperm_only => i => (i | 1) + ((i & 1) * count),
            A64Encoding.ZIP1_asimdperm_only => i => (i / 2) + ((i & 1) * count),
            A64Encoding.ZIP2_asimdperm_only => i => half + (i / 2) + ((i & 1) * count),
            _ => null,
        };
        if (place is null)
        {
            Missing(instruction);
            return;
        }

        WriteVector(instruction.Rd, _build.Shuffle(
            ReadVector(instruction.Rn, type), ReadVector(instruction.Rm, type), [.. Enumerable.Range(0, count).Select(place)]));
    }

    // ---- Single elements ----

    /// <summary>Moves of single elements between vector registers, and to and from general registers.</summary>
    private void MoveElement(A64Instruction instruction)
    {
        // The lowest bit that is set in the field says the size of an element, and those above it say which
        int scale = int.TrailingZeroCount((int)instruction.imm5), index = (int)instruction.imm5 >> (scale + 1);
        var element = IRTypes.OfBits(8 << scale);
        var whole = IRTypes.VectorOf(element.Bits, 16);
        switch (instruction.Encoding)
        {
            case A64Encoding.DUP_asimdins_DR_r:
                WriteVector(instruction.Rd, _build.Repeat(_build.Truncate(Read64(instruction.Rn), element), IRTypes.VectorOf(element.Bits, instruction.Q != 0 ? 16 : 8)));
                break;
            case A64Encoding.DUP_asimdins_DV_v:
                WriteVector(instruction.Rd, _build.Shuffle(
                    ReadVector(instruction.Rn, whole), null, [.. Enumerable.Repeat(index, instruction.Q != 0 ? whole.Count : whole.Count / 2)]));
                break;
            case A64Encoding.DUP_asisdone_only:
                WriteVector(instruction.Rd, _build.Extract(ReadVector(instruction.Rn, whole), index));
                break;
            case A64Encoding.INS_asimdins_IR_r:
                WriteVector(instruction.Rd, _build.Insert(ReadVector(instruction.Rd, whole), _build.Truncate(Read64(instruction.Rn), element), index));
                break;
            case A64Encoding.INS_asimdins_IV_v:
                WriteVector(instruction.Rd, _build.Insert(
                    ReadVector(instruction.Rd, whole), _build.Extract(ReadVector(instruction.Rn, whole), (int)instruction.imm4 >> scale), index));
                break;
            case A64Encoding.UMOV_asimdins_W_w or A64Encoding.UMOV_asimdins_X_x:
                Write(instruction.Rd, _build.Extract(ReadVector(instruction.Rn, whole), index));
                break;
            case A64Encoding.SMOV_asimdins_W_w:
                Write(instruction.Rd, _build.SignExtend(_build.Extract(ReadVector(instruction.Rn, whole), index), IRTypes.I32));
                break;
            case A64Encoding.SMOV_asimdins_X_x:
                Write(instruction.Rd, _build.SignExtend(_build.Extract(ReadVector(instruction.Rn, whole), index), IRTypes.I64));
                break;
            default:
                Missing(instruction);
                break;
        }
    }

    /// <summary>
    /// The instructions for one number of floating point that take one: so far the one that only copies it, which is what a
    /// compiler moves the lowest bits of a register with.
    /// </summary>
    private void ComputeNumberOfOne(A64Instruction instruction)
    {
        if (instruction.Encoding is A64Encoding.FMOV_S_floatdp1 or A64Encoding.FMOV_D_floatdp1 or A64Encoding.FMOV_H_floatdp1)
        {
            WriteVector(instruction.Rd, _build.Lowest(ReadWhole(instruction.Rn), TypeOfPoint(instruction)));
        }
        else
        {
            Missing(instruction);
        }
    }

    /// <summary>A number of floating point as the bits that it is. (3 is the half.)</summary>
    private static IntType TypeOfPoint(A64Instruction instruction) => instruction.ftype switch { 0 => IRTypes.I32, 1 => IRTypes.I64, _ => IRTypes.I16 };

    /// <summary>Moves of bits between a general register and a vector register; the conversions of numbers are not translated yet.</summary>
    private void MoveBetweenKinds(A64Instruction instruction)
    {
        switch (instruction.Encoding)
        {
            case A64Encoding.FMOV_S32_float2int or A64Encoding.FMOV_H32_float2int or A64Encoding.FMOV_D64_float2int or A64Encoding.FMOV_H64_float2int:
                WriteVector(instruction.Rd, _build.Truncate(Read64(instruction.Rn), TypeOfPoint(instruction)));
                break;
            case A64Encoding.FMOV_32S_float2int or A64Encoding.FMOV_32H_float2int or A64Encoding.FMOV_64D_float2int or A64Encoding.FMOV_64H_float2int:
                Write(instruction.Rd, _build.Lowest(ReadWhole(instruction.Rn), TypeOfPoint(instruction)));
                break;
            case A64Encoding.FMOV_V64I_float2int:
                WriteVector(instruction.Rd, _build.Insert(ReadVector(instruction.Rd, IRTypes.Whole), Read64(instruction.Rn), 1));
                break;
            case A64Encoding.FMOV_64VX_float2int:
                Write(instruction.Rd, _build.Extract(ReadVector(instruction.Rn, IRTypes.Whole), 1));
                break;
            default:
                Missing(instruction);
                break;
        }
    }

    // ---- Constants ----

    /// <summary>Constants in the elements of a register, by themselves or joined to what it has.</summary>
    private void VectorImmediate(A64Instruction instruction)
    {
        uint bits = (instruction.a << 7) | (instruction.b << 6) | (instruction.c << 5) | (instruction.d << 4) |
            (instruction.e << 3) | (instruction.f << 2) | (instruction.g << 1) | instruction.h;
        var (width, number) = instruction.Encoding switch
        {
            A64Encoding.MOVI_asimdimm_N_b => (8, bits),
            A64Encoding.MOVI_asimdimm_D_ds or A64Encoding.MOVI_asimdimm_D2_d => (64, BytesOfOnes(bits)),
            A64Encoding.FMOV_asimdimm_H_h => (16, PointOf(bits, 16)),
            A64Encoding.FMOV_asimdimm_S_s => (32, PointOf(bits, 32)),
            A64Encoding.FMOV_asimdimm_D2_d => (64, PointOf(bits, 64)),

            // (shifted, and ones follow)
            A64Encoding.MOVI_asimdimm_M_sm or A64Encoding.MVNI_asimdimm_M_sm => (32, (instruction.cmode & 1) == 0 ? (bits << 8) | 0xFF : (bits << 16) | 0xFFFF),
            A64Encoding.MOVI_asimdimm_L_hl or A64Encoding.MVNI_asimdimm_L_hl or A64Encoding.ORR_asimdimm_L_hl or A64Encoding.BIC_asimdimm_L_hl =>
                (16, bits << (int)((instruction.cmode >> 1 & 1) * 8)),
            _ => (32, bits << (int)((instruction.cmode >> 1 & 3) * 8)),
        };
        var type = instruction.Encoding == A64Encoding.MOVI_asimdimm_D_ds ? IRTypes.VectorOf(64, 8) : IRTypes.VectorOf(width, instruction.Q != 0 ? 16 : 8);
        Value constant = InstructionBuilder.Repeated(type, number), inverted = InstructionBuilder.Repeated(type, ~(UInt128)number);
        WriteVector(instruction.Rd, instruction.Encoding switch
        {
            A64Encoding.MVNI_asimdimm_L_hl or A64Encoding.MVNI_asimdimm_L_sl or A64Encoding.MVNI_asimdimm_M_sm => inverted,
            A64Encoding.ORR_asimdimm_L_hl or A64Encoding.ORR_asimdimm_L_sl => _build.Or(ReadVector(instruction.Rd, type), constant),
            A64Encoding.BIC_asimdimm_L_hl or A64Encoding.BIC_asimdimm_L_sl => _build.And(ReadVector(instruction.Rd, type), inverted),
            _ => constant,
        });
    }

    /// <summary>A byte of ones for each bit that is set.</summary>
    private static ulong BytesOfOnes(uint bits)
    {
        ulong result = 0;
        for (int i = 0; i < 8; i++)
        {
            result |= (bits >> i & 1) * 0xFFUL << (i * 8);
        }

        return result;
    }

    /// <summary>
    /// The number of floating point that 8 bits stand for: a sign, three bits of the exponent, of which the highest is turned
    /// and also fills those that are not given, and four bits of the fraction.
    /// </summary>
    /// <returns>Its bits in a format of so many.</returns>
    private static ulong PointOf(uint bits, int width)
    {
        int exponent = width switch { 16 => 5, 32 => 8, _ => 11 }, fraction = width - 1 - exponent;
        ulong sign = bits >> 7, high = bits >> 6 & 1, rest = bits >> 4 & 3, digits = bits & 0xF;
        ulong filled = high == 0 ? 1UL << (exponent - 1) : ((1UL << (exponent - 3)) - 1) << 2;
        return (sign << (width - 1)) | ((filled | rest) << fraction) | (digits << (fraction - 4));
    }
}
