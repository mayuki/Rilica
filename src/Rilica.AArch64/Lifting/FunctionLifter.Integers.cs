using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>The instructions that compute with general registers.</summary>
internal sealed partial class FunctionLifter
{
    // ---- Sums ----

    private void AddImmediate(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        var left = ReadOrStack(instruction.Rn, is64Bit);
        if (TakeRelocation(ElfRelocationType.ADD_ABS_LO12_NC) is { } relocation && is64Bit)
        {
            WriteOrStack(instruction.Rd, AddLowPart(left, relocation));
            return;
        }

        Add(instruction, left, InstructionBuilder.Constant(left.Type, instruction.imm12 << (instruction.sh != 0 ? 12 : 0)), mayBeStack: true);
    }

    private void AddShifted(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        Add(instruction, Read(instruction.Rn, is64Bit), Shifted(Read(instruction.Rm, is64Bit), instruction.shift, instruction.imm6), mayBeStack: false);
    }

    private void AddExtended(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        var left = ReadOrStack(instruction.Rn, is64Bit);
        Add(instruction, left, Extended(instruction.Rm, instruction.option, (int)instruction.imm3, TypeOf(instruction)), mayBeStack: true);
    }

    /// <summary>Adds or subtracts.</summary>
    /// <param name="mayBeStack">Whether the result is the stack pointer for the number 31, where no flags are set.</param>
    private void Add(A64Instruction instruction, Value left, Value right, bool mayBeStack)
    {
        bool isDifference = instruction.op != 0;
        var result = isDifference ? _build.Subtract(left, right) : _build.Add(left, right);
        if (instruction.S != 0)
        {
            var (source, flags) = FlagsOf(left, right, result, isDifference);
            SetFlags(source, flags[0], flags[1], flags[2], flags[3]);
        }

        if (mayBeStack && instruction.S == 0)
        {
            WriteOrStack(instruction.Rd, result);
        }
        else
        {
            Write(instruction.Rd, result);
        }
    }

    /// <summary>The flags of a sum or a difference: N, Z, C and V.</summary>
    private (FlagSource Source, Value[] Flags) FlagsOf(Value left, Value right, Value result, bool isDifference)
    {
        var zero = InstructionBuilder.Constant(result.Type, 0);
        if (!isDifference && right is ConstantInt added)
        {
            // To add a number is to compare with its negative (cmn): but zero gives no carry where a difference would, and the
            // least number has no negative
            if (added.IsZero)
            {
                return FlagsOf(result);
            }

            if (added.Value != UInt128.One << (added.Bits - 1))
            {
                (right, isDifference) = (InstructionBuilder.Constant(right.Type, UInt128.Zero - added.Value), true);
            }
        }

        // The sign is the wrong one where both numbers of a sum have the other, and of a difference where they differ and
        // the result has not that of the first
        var isNegative = _build.Compare(IntPredicate.Slt, result, zero);
        var overflow = _build.Compare(
            IntPredicate.Slt, _build.And(_build.Xor(left, isDifference ? right : result), _build.Xor(isDifference ? left : right, result)), zero);
        return isDifference
            ? (new ComparisonFlags(left, right), [isNegative, _build.Compare(IntPredicate.Eq, left, right), _build.Compare(IntPredicate.Uge, left, right), overflow])
            : (new ComputedFlags(), [isNegative, _build.Compare(IntPredicate.Eq, result, zero), _build.Compare(IntPredicate.Ult, result, left), overflow]);
    }

    /// <summary>The flags of a number that is no sum.</summary>
    private (FlagSource Source, Value[] Flags) FlagsOf(Value result)
    {
        var zero = InstructionBuilder.Constant(result.Type, 0);
        return (new TestFlags(result),
            [_build.Compare(IntPredicate.Slt, result, zero), _build.Compare(IntPredicate.Eq, result, zero), InstructionBuilder.Truth(false), InstructionBuilder.Truth(false)]);
    }

    private void AddWithCarry(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0, isDifference = instruction.op != 0;
        Value left = Read(instruction.Rn, is64Bit), right = Read(instruction.Rm, is64Bit), carry = _registers.Read(_build.Block, Registers.Carry);
        Value result, carryOut;

        // The carry is what the highest bits say of it: two comparisons would each take a register for its result, and in long
        // numbers, where a carry goes into the next sum, that is twice the instructions
        if (isDifference)
        {
            // (the carry of a difference says that nothing is borrowed)
            result = _build.Subtract(_build.Subtract(left, right), _build.ZeroExtend(_build.Not(carry), TypeOf(instruction)));
            carryOut = _build.Not(IsNegative(_build.Or(
                _build.And(_build.Not(left), right), _build.And(_build.Not(_build.And(_build.Not(right), left)), result))));
        }
        else
        {
            result = _build.Add(_build.Add(left, right), _build.ZeroExtend(carry, TypeOf(instruction)));
            carryOut = IsNegative(_build.Or(_build.And(left, right), _build.And(_build.Not(result), _build.Or(left, right))));
        }

        Value IsNegative(Value value) => _build.Compare(IntPredicate.Slt, value, InstructionBuilder.Constant(value.Type, 0));

        if (instruction.S != 0)
        {
            var zero = InstructionBuilder.Constant(result.Type, 0);
            var overflow = _build.And(_build.Xor(left, isDifference ? right : result), _build.Xor(isDifference ? left : right, result));
            SetFlags(
                new ComputedFlags(),
                _build.Compare(IntPredicate.Slt, result, zero),
                _build.Compare(IntPredicate.Eq, result, zero),
                carryOut,
                _build.Compare(IntPredicate.Slt, overflow, zero));
        }

        Write(instruction.Rd, result);
    }

    private void CompareWhere(A64Instruction instruction, Value right)
    {
        bool isDifference = instruction.op != 0;
        var left = Read(instruction.Rn, instruction.sf != 0);
        SetFlagsWhere(instruction, FlagsOf(left, right, isDifference ? _build.Subtract(left, right) : _build.Add(left, right), isDifference));
    }

    /// <summary>Sets flags where the condition of an instruction holds, and those that it has where it does not.</summary>
    private void SetFlagsWhere(A64Instruction instruction, (FlagSource Source, Value[] Flags) comparison)
    {
        var condition = Condition(instruction.cond);
        var (source, flags) = comparison;
        uint otherwise = instruction.nzcv;
        Value Chosen(int flag) => _build.Select(condition, flags[flag], InstructionBuilder.Truth((otherwise >> (3 - flag) & 1) != 0));
        SetFlags(new ChosenFlags(condition, source, otherwise), Chosen(0), Chosen(1), Chosen(2), Chosen(3));
    }

    // ---- Operands ----

    /// <summary>A register as an operand that is shifted by a number.</summary>
    private Value Shifted(Value value, uint kind, uint by) => kind switch
    {
        0 => _build.Shift(Opcode.Shl, value, (int)by),
        1 => _build.Shift(Opcode.LShr, value, (int)by),
        2 => _build.Shift(Opcode.AShr, value, (int)by),
        _ => _build.RotateRight(value, value, InstructionBuilder.Constant(value.Type, by)),
    };

    /// <summary>The lower part of a register, made as wide as the operation is and shifted to the left.</summary>
    private Value Extended(uint register, uint option, int by, IntType type)
    {
        var part = _build.Truncate(Read64(register), IRTypes.OfBits(Math.Min(8 << (int)(option & 3), type.Bits)));
        return _build.Shift(Opcode.Shl, (option & 4) != 0 ? _build.SignExtend(part, type) : _build.ZeroExtend(part, type), by);
    }

    // ---- Logic ----

    private void LogicImmediate(A64Instruction instruction)
    {
        var left = Read(instruction.Rn, instruction.sf != 0);
        var right = InstructionBuilder.Constant(left.Type, RunsOfOnes(instruction.N, instruction.imms, instruction.immr));
        Combine(instruction, left, right, mayBeStack: true);
    }

    private void LogicShifted(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        var right = Shifted(Read(instruction.Rm, is64Bit), instruction.shift, instruction.imm6);
        Combine(instruction, Read(instruction.Rn, is64Bit), instruction.N != 0 ? _build.Not(right) : right, mayBeStack: false);
    }

    private void Combine(A64Instruction instruction, Value left, Value right, bool mayBeStack)
    {
        const uint and = 0, or = 1, exclusiveOr = 2;
        var result = instruction.opc switch
        {
            or => _build.Or(left, right),
            exclusiveOr => _build.Xor(left, right),
            _ => _build.And(left, right),
        };
        if (instruction.opc is and or or or exclusiveOr)
        {
            if (mayBeStack)
            {
                WriteOrStack(instruction.Rd, result);
                return;
            }
        }
        else
        {
            var (source, flags) = FlagsOf(result);
            SetFlags(source, flags[0], flags[1], flags[2], flags[3]);
        }

        Write(instruction.Rd, result);
    }

    /// <summary>
    /// The number that a logical instruction has: an element of 2 to 64 bits again and again, in which a run of ones was
    /// rotated to the right. The highest bit of <c>N:NOT(imms)</c> that is set says how wide the element is, and the bits
    /// below it are the length of the run less one, and the rotation.
    /// </summary>
    internal static ulong RunsOfOnes(uint n, uint imms, uint immr)
    {
        int width = 1 << (31 - int.LeadingZeroCount((int)((n << 6) | (~imms & 0x3F))));
        int ones = (int)(imms & (uint)(width - 1)) + 1, by = (int)(immr & (uint)(width - 1));
        ulong element = (1ul << ones) - 1;
        if (by > 0)
        {
            element = (element >> by) | (element << (width - by));
        }

        element &= ulong.MaxValue >> (64 - width);
        for (; width < 64; width *= 2)
        {
            element |= element << width;
        }

        return element;
    }

    // ---- Moves of numbers and bits ----

    private void MoveWide(A64Instruction instruction)
    {
        const uint inverted = 0, kept = 3;
        var type = TypeOf(instruction);
        int by = (int)instruction.hw * 16;
        if (_relocation is { } relocation && MoveOfAddress(instruction, relocation, by))
        {
            return;
        }

        UInt128 part = (UInt128)instruction.imm16 << by;
        Write(instruction.Rd, instruction.opc switch
        {
            inverted => InstructionBuilder.Constant(type, ~part),
            kept => _build.Or(
                _build.And(Read(instruction.Rd, instruction.sf != 0), InstructionBuilder.Constant(type, ~((UInt128)0xFFFF << by))),
                InstructionBuilder.Constant(type, part)),
            _ => InstructionBuilder.Constant(type, part),
        });
    }

    /// <summary>
    /// Moves a field of bits: from a place in a register to its lowest bits where <c>imms</c> is not below <c>immr</c>, and
    /// from the lowest bits to a place otherwise. The other bits are zero, copies of the field's sign, or as they were.
    /// </summary>
    private void MoveBits(A64Instruction instruction)
    {
        const uint signed = 0, kept = 1;
        var type = TypeOf(instruction);
        int bits = type.Bits, first = (int)instruction.immr, last = (int)instruction.imms;
        var value = Read(instruction.Rn, instruction.sf != 0);
        bool isTaken = last >= first;
        int width = isTaken ? last - first + 1 : last + 1, to = isTaken ? 0 : bits - first;
        Value result;
        switch (instruction.opc)
        {
            case kept:
            {
                var mask = ((UInt128.One << width) - 1) << to;
                var moved = isTaken ? _build.Shift(Opcode.LShr, value, first) : _build.Shift(Opcode.Shl, value, to);
                result = width == bits
                    ? moved
                    : _build.Or(
                        _build.And(Read(instruction.Rd, instruction.sf != 0), InstructionBuilder.Constant(type, ~mask)),
                        _build.And(moved, InstructionBuilder.Constant(type, mask)));
                break;
            }

            case signed when first == 0 && width is 8 or 16 or 32:
                result = _build.SignExtend(_build.Truncate(value, IRTypes.OfBits(width)), type);
                break;

            case signed:
                result = _build.Shift(Opcode.AShr, _build.Shift(Opcode.Shl, value, isTaken ? bits - 1 - last : bits - width), bits - width - to);
                break;

            default:
                // (a field that ends where the register does is a shift, and one of 32 bits its lower half)
                result = isTaken
                    ? first == 0 && width == 32 ? _build.ZeroExtend(_build.Truncate(value, IRTypes.I32), type)
                        : _build.And(_build.Shift(Opcode.LShr, value, first), InstructionBuilder.Constant(type, (UInt128.One << width) - 1))
                    : to + width == bits ? _build.Shift(Opcode.Shl, value, to)
                    : _build.Shift(Opcode.Shl, _build.And(value, InstructionBuilder.Constant(type, (UInt128.One << width) - 1)), to);
                break;
        }

        Write(instruction.Rd, result);
    }

    private void Select(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        var type = TypeOf(instruction);
        var condition = Condition(instruction.cond);
        Value whenTrue = Read(instruction.Rn, is64Bit), other = Read(instruction.Rm, is64Bit);
        var whenFalse = (instruction.op, instruction.o2) switch
        {
            (0, 0) => other,
            (0, _) => _build.Add(other, InstructionBuilder.Constant(type, 1)),
            (_, 0) => _build.Not(other),
            _ => _build.Subtract(InstructionBuilder.Constant(type, 0), other),
        };

        // The condition as a number (cset, csetm)
        Write(instruction.Rd, (whenTrue, whenFalse) switch
        {
            (ConstantInt { IsZero: true }, ConstantInt { SExtValue: 1 }) => _build.ZeroExtend(_build.Not(condition), type),
            (ConstantInt { IsZero: true }, ConstantInt { SExtValue: -1 }) => _build.SignExtend(_build.Not(condition), type),
            _ => _build.Select(condition, whenTrue, whenFalse),
        });
    }

    // ---- Of one register ----

    private void ComputeOfOne(A64Instruction instruction)
    {
        var value = Read(instruction.Rn, instruction.sf != 0);
        var type = TypeOf(instruction);
        Value? result = instruction.Encoding switch
        {
            A64Encoding.RBIT_32_dp_1src or A64Encoding.RBIT_64_dp_1src => _build.Call($"llvm.bitreverse.{type}", type, value),
            A64Encoding.REV_32_dp_1src or A64Encoding.REV_64_dp_1src => SwapBytes(value),

            // The bytes of each half are the other way round when all are, and the halves are put back
            A64Encoding.REV16_32_dp_1src or A64Encoding.REV32_64_dp_1src => Swapped(SwapBytes(value)),
            A64Encoding.REV16_64_dp_1src => _build.Or(
                _build.And(_build.Shift(Opcode.LShr, value, 8), InstructionBuilder.Constant(type, 0x00FF00FF00FF00FF)),
                _build.And(_build.Shift(Opcode.Shl, value, 8), InstructionBuilder.Constant(type, (UInt128)0xFF00FF00FF00FF00))),
            A64Encoding.CLZ_32_dp_1src or A64Encoding.CLZ_64_dp_1src => _build.CountLeadingZeros(value),

            // The bits after the sign that are as it is
            A64Encoding.CLS_32_dp_1src or A64Encoding.CLS_64_dp_1src => _build.Subtract(
                _build.CountLeadingZeros(_build.Xor(value, _build.Shift(Opcode.AShr, value, type.Bits - 1))), InstructionBuilder.Constant(type, 1)),
            _ => null,
        };
        if (result is null)
        {
            Missing(instruction);
        }
        else
        {
            Write(instruction.Rd, result);
        }

        Value SwapBytes(Value number) => _build.Call($"llvm.bswap.{type}", type, number);
        Value Swapped(Value number) => _build.RotateRight(number, number, InstructionBuilder.Constant(type, type.Bits / 2));
    }

    // ---- Of two registers ----

    private void ComputeOfTwo(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        Value left = Read(instruction.Rn, is64Bit), right = Read(instruction.Rm, is64Bit);
        Value? result = instruction.Encoding switch
        {
            A64Encoding.UDIV_32_dp_2src or A64Encoding.UDIV_64_dp_2src => Divide(left, right, signed: false),
            A64Encoding.SDIV_32_dp_2src or A64Encoding.SDIV_64_dp_2src => Divide(left, right, signed: true),
            A64Encoding.LSLV_32_dp_2src or A64Encoding.LSLV_64_dp_2src => _build.Shift(Opcode.Shl, left, Within(right)),
            A64Encoding.LSRV_32_dp_2src or A64Encoding.LSRV_64_dp_2src => _build.Shift(Opcode.LShr, left, Within(right)),
            A64Encoding.ASRV_32_dp_2src or A64Encoding.ASRV_64_dp_2src => _build.Shift(Opcode.AShr, left, Within(right)),

            // (the intrinsic takes the remainder itself)
            A64Encoding.RORV_32_dp_2src or A64Encoding.RORV_64_dp_2src => _build.RotateRight(left, left, right),
            A64Encoding.CRC32B_32C_dp_2src or A64Encoding.CRC32H_32C_dp_2src or A64Encoding.CRC32W_32C_dp_2src or A64Encoding.CRC32X_64C_dp_2src
                or A64Encoding.CRC32CB_32C_dp_2src or A64Encoding.CRC32CH_32C_dp_2src or A64Encoding.CRC32CW_32C_dp_2src or A64Encoding.CRC32CX_64C_dp_2src =>
                Checksum(instruction),
            _ => null,
        };
        if (result is null)
        {
            Missing(instruction);
        }
        else
        {
            Write(instruction.Rd, result);
        }

        Value Within(Value count) => _build.And(count, InstructionBuilder.Constant(count.Type, count.Type.IntegerBits - 1));
    }

    /// <summary>
    /// The intrinsic of such an instruction, which takes the sum and as many bits of the data as the instruction does, those
    /// below 64 in 32.
    /// </summary>
    private Value Checksum(A64Instruction instruction) => _build.Call(
        $"llvm.aarch64.{instruction.Mnemonic}", IRTypes.I32, Read(instruction.Rn, is64Bit: false), instruction.sz switch
        {
            0 => _build.And(Read(instruction.Rm, is64Bit: false), InstructionBuilder.Constant(IRTypes.I32, 0xFF)),
            1 => _build.And(Read(instruction.Rm, is64Bit: false), InstructionBuilder.Constant(IRTypes.I32, 0xFFFF)),
            2 => Read(instruction.Rm, is64Bit: false),
            _ => Read(instruction.Rm, is64Bit: true),
        });

    /// <summary>
    /// Divides as the processor does: by zero is zero, and the least number by -1 is itself. No division of the IR has
    /// these, so the divisor is another where one of them is asked for: it is done before its result could be refused.
    /// </summary>
    private Value Divide(Value left, Value right, bool signed)
    {
        Value zero = InstructionBuilder.Constant(right.Type, 0), one = InstructionBuilder.Constant(right.Type, 1);
        var isZero = _build.Compare(IntPredicate.Eq, right, zero);
        var isRefused = isZero;
        if (signed)
        {
            int bits = right.Type.IntegerBits;
            isRefused = _build.Or(isZero, _build.And(
                _build.Compare(IntPredicate.Eq, right, InstructionBuilder.Constant(right.Type, -1)),
                _build.Compare(IntPredicate.Eq, left, InstructionBuilder.Constant(right.Type, UInt128.One << (bits - 1)))));
        }

        return _build.Select(isZero, zero, _build.Divide(signed, left, _build.Select(isRefused, one, right)));
    }

    // ---- Of three registers ----

    private void MultiplyAndAdd(A64Instruction instruction)
    {
        bool is64Bit = instruction.sf != 0;
        switch (instruction.Encoding)
        {
            case A64Encoding.MADD_32A_dp_3src or A64Encoding.MSUB_32A_dp_3src or A64Encoding.MADD_64A_dp_3src or A64Encoding.MSUB_64A_dp_3src:
                WriteSum(_build.Multiply(Read(instruction.Rn, is64Bit), Read(instruction.Rm, is64Bit)));
                break;

            case A64Encoding.SMADDL_64WA_dp_3src or A64Encoding.SMSUBL_64WA_dp_3src:
                WriteSum(_build.Multiply(_build.SignExtend(Read(instruction.Rn, false), IRTypes.I64), _build.SignExtend(Read(instruction.Rm, false), IRTypes.I64)));
                break;

            case A64Encoding.UMADDL_64WA_dp_3src or A64Encoding.UMSUBL_64WA_dp_3src:
                WriteSum(_build.Multiply(_build.ZeroExtend(Read(instruction.Rn, false), IRTypes.I64), _build.ZeroExtend(Read(instruction.Rm, false), IRTypes.I64)));
                break;

            case A64Encoding.SMULH_64_dp_3src or A64Encoding.UMULH_64_dp_3src:
            {
                Value Widen(Value value) => instruction.U != 0 ? _build.ZeroExtend(value, IRTypes.I128) : _build.SignExtend(value, IRTypes.I128);
                var product = _build.Multiply(Widen(Read64(instruction.Rn)), Widen(Read64(instruction.Rm)));
                Write(instruction.Rd, _build.Truncate(_build.Shift(Opcode.LShr, product, 64), IRTypes.I64));
                break;
            }

            default:
                Missing(instruction);
                break;
        }

        void WriteSum(Value product)
        {
            var to = Read(instruction.Ra, is64Bit);
            Write(instruction.Rd, instruction.o0 == 0 ? _build.Add(to, product) : _build.Subtract(to, product));
        }
    }
}
