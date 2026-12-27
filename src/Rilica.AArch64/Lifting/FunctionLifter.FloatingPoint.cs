using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Floating point: numbers by themselves, which are the lowest element of a vector register, and vectors.</summary>
/// <remarks>
/// As for integers, an instruction's name says what it computes, and its group which numbers it takes. A name is here once,
/// for one number and for vectors: the IR has the same instructions for both, and what it has none for is an intrinsic with
/// the instruction's name. Numbers are rounded to the nearest, which is how a program finds the processor; it cannot set it
/// otherwise (<see cref="MoveSystemRegister"/>).
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>Whether an instruction in a group that has both is for floating point, or converts to it.</summary>
    private static bool IsOfPoints(A64Instruction instruction) => instruction.Mnemonic is ['f', ..] or "scvtf" or "ucvtf";

    /// <summary>The type of the numbers of an instruction for numbers by themselves. (3 is the half.)</summary>
    private static FloatType TypeOfPoint(A64Instruction instruction) => instruction.ftype switch { 0 => IRTypes.Single, 1 => IRTypes.Double, _ => IRTypes.Half };

    /// <summary>What an instruction in a group of the vectors is for: one number, or a vector.</summary>
    private static IRType TypeOfPoints(A64Instruction instruction)
    {
        // Halves came later, with encodings of their own, which have no field for the size (or one that says nothing)
        bool isOfHalves = !A64Table.HasField(instruction.Encoding, A64Field.sz) || instruction.Encoding is
            A64Encoding.FADDP_asisdpair_only_H or A64Encoding.FMAXP_asisdpair_only_H or A64Encoding.FMINP_asisdpair_only_H or
            A64Encoding.FMAXNMP_asisdpair_only_H or A64Encoding.FMINNMP_asisdpair_only_H;
        FloatType element = isOfHalves ? IRTypes.Half : instruction.sz != 0 ? IRTypes.Double : IRTypes.Single;
        return IsOfOneNumber(instruction) ? element : IRTypes.Vector(element, (instruction.Q != 0 ? 16 : 8) / (int)element.Size);
    }

    /// <summary>What a register has as a number, or as a vector.</summary>
    private Value ReadPoints(uint register, IRType type) =>
        type is VectorType vector ? ReadVector(register, vector) : _build.Lowest(ReadWhole(register), type);

    /// <summary>The integers that are as wide as numbers of floating point: one, or a vector of as many.</summary>
    private static IRType IntegersFor(IRType points) => points is VectorType vector
        ? IRTypes.Vector(IRTypes.OfBits((int)vector.Element.Size * 8), vector.Count)
        : IRTypes.OfBits((int)points.Size * 8);

    // ---- What is computed ----

    /// <summary>What an instruction makes of two numbers or vectors, or null for one that is not translated.</summary>
    /// <param name="before">Gives what the register for the result has.</param>
    private Value? PointsOfTwo(string name, Value a, Value b, Func<Value> before)
    {
        switch (name)
        {
            case "fadd":
                return _build.OfPoints(Opcode.FAdd, a, b);
            case "fsub":
                return _build.OfPoints(Opcode.FSub, a, b);
            case "fmul":
                return _build.OfPoints(Opcode.FMul, a, b);
            case "fnmul":
                return _build.Negate(_build.OfPoints(Opcode.FMul, a, b));
            case "fdiv":
                return _build.OfPoints(Opcode.FDiv, a, b);
            case "fmla":
                return _build.MultiplyAndAdd(a, b, before());
            case "fmls":
                return _build.MultiplyAndAdd(_build.Negate(a), b, before());

            // (the first two are no number where one of the two is none, the others are the other one then)
            case "fmax":
                return OfName("llvm.maximum", a, b);
            case "fmin":
                return OfName("llvm.minimum", a, b);
            case "fmaxnm":
                return OfName("llvm.maxnum", a, b);
            case "fminnm":
                return OfName("llvm.minnum", a, b);

            case "fcmeq":
                return ComparePoints(FloatPredicate.Oeq, a, b);
            case "fcmge":
                return ComparePoints(FloatPredicate.Oge, a, b);
            case "fcmgt":
                return ComparePoints(FloatPredicate.Ogt, a, b);
            case "facge" or "facgt":
                return Neon(name, IntegersFor(a.Type), a, b);
            case "fabd":
                return OfName("llvm.fabs", _build.OfPoints(Opcode.FSub, a, b));
            case "fmulx" or "frecps" or "frsqrts" or "faddp" or "fmaxp" or "fminp" or "fmaxnmp" or "fminnmp":
                return Neon(name, a.Type, a, b);
            default:
                return null;
        }
    }

    /// <summary>What an instruction makes of one number or vector that is as wide, or null for one that is not translated.</summary>
    private Value? PointsOfOne(string name, Value value)
    {
        switch (name)
        {
            case "fmov":
                return value;
            case "fneg":
                return _build.Negate(value);
            case "fabs":
                return OfName("llvm.fabs", value);
            case "fsqrt":
                return OfName("llvm.sqrt", value);

            // To an integer: the nearest (of two the even one, or that further from zero), down, up, or towards zero. The last
            // two are the nearest as well, and one of them tells whether that was another number
            case "frintn":
                return OfName("llvm.roundeven", value);
            case "frinta":
                return OfName("llvm.round", value);
            case "frintm":
                return OfName("llvm.floor", value);
            case "frintp":
                return OfName("llvm.ceil", value);
            case "frintz":
                return OfName("llvm.trunc", value);
            case "frintx":
                return OfName("llvm.rint", value);
            case "frinti":
                return OfName("llvm.nearbyint", value);

            case "fcmeq":
                return WithZero(FloatPredicate.Oeq);
            case "fcmge":
                return WithZero(FloatPredicate.Oge);
            case "fcmgt":
                return WithZero(FloatPredicate.Ogt);
            case "fcmle":
                return WithZero(FloatPredicate.Ole);
            case "fcmlt":
                return WithZero(FloatPredicate.Olt);

            case "frecpe" or "frsqrte" or "frecpx":
                return Neon(name, value.Type, value);

            // (the letter before the last says how it is rounded, and the last whether the integer has a sign)
            case ['f', 'c', 'v', 't', 'n' or 'a' or 'm' or 'p' or 'z', 's' or 'u']:
                return Neon(name, IntegersFor(value.Type), value);
            default:
                return null;
        }

        Value WithZero(FloatPredicate predicate) => ComparePoints(predicate, value, InstructionBuilder.Zero(value.Type));
    }

    /// <summary>A call of an intrinsic that takes what it gives.</summary>
    private Value OfName(string name, params Value[] arguments) => _build.Call($"{name}.{IRTypes.NameOf(arguments[0].Type)}", arguments[0].Type, arguments);

    /// <summary>All bits of one where a comparison holds, as a vector register has it.</summary>
    private Value ComparePoints(FloatPredicate predicate, Value left, Value right) =>
        _build.Convert(Opcode.SExt, _build.Compare(predicate, left, right), IntegersFor(left.Type));

    /// <summary>A number of floating point, or a vector, of integers.</summary>
    private Value FromIntegers(bool isSigned, Value value, IRType type) => _build.Convert(isSigned ? Opcode.SIToFP : Opcode.UIToFP, value, type);

    /// <summary>
    /// Conversions of numbers whose lowest binary digits, so many of them, are behind the point: from integers that stand for
    /// such, or to them.
    /// </summary>
    private Value WithDigits(string name, Value value, IRType type, int digits) => Neon(
        name switch { "scvtf" => "vcvtfxs2fp", "ucvtf" => "vcvtfxu2fp", "fcvtzs" => "vcvtfp2fxs", _ => "vcvtfp2fxu" }, type, value, InstructionBuilder.Constant(IRTypes.I32, digits));

    /// <summary>
    /// The same between a half and an integer in a general register, by way of a double, which has all digits of the half. (The
    /// intrinsic is the instruction for integers of 16 bits, whatever type its integer has.)
    /// </summary>
    private Value WithDigitsOfHalf(string name, Value value, IRType type, int digits)
    {
        if (type is not FloatType)
        {
            return Neon(name, type, _build.OfPoints(Opcode.FMul, _build.Convert(Opcode.FPExt, value, IRTypes.Double), PowerOfTwo(digits)));
        }

        // An integer that has more digits than a double is one between two others with a few zeros at the end. Which of those
        // does not matter to the half, but that it is between them does, or it could be rounded twice
        if (value.Type.IntegerBits == 64)
        {
            const long below = 0x7FF;
            const int digitsOfDouble = 53;
            var isLong = name == "scvtf"
                ? _build.Compare(IntPredicate.Ugt, _build.Add(value, Whole(1L << digitsOfDouble)), Whole(2L << digitsOfDouble))
                : _build.Compare(IntPredicate.Ugt, value, Whole(1L << digitsOfDouble));
            var lower = _build.And(_build.Add(_build.And(value, Whole(below)), Whole(below)), Whole(below + 1));
            value = _build.Select(isLong, _build.Or(_build.And(value, Whole(~below)), lower), value);
        }

        return _build.Convert(Opcode.FPTrunc, _build.OfPoints(Opcode.FMul, FromIntegers(name == "scvtf", value, IRTypes.Double), PowerOfTwo(-digits)), type);

        static Constant Whole(long number) => InstructionBuilder.Constant(IRTypes.I64, number);

        static Constant PowerOfTwo(int power) => new ConstantFloat { Type = IRTypes.Double, Value = Math.ScaleB(1, power) };
    }

    // ---- Vectors, and numbers by the instructions of vectors ----

    private void WriteOrMiss(A64Instruction instruction, Value? value)
    {
        if (value is null)
        {
            Missing(instruction);
        }
        else
        {
            WriteVector(instruction.Rd, value);
        }
    }

    private void ComputePoints(A64Instruction instruction)
    {
        var type = TypeOfPoints(instruction);
        WriteOrMiss(instruction, PointsOfTwo(
            instruction.Mnemonic, ReadPoints(instruction.Rn, type), ReadPoints(instruction.Rm, type), () => ReadPoints(instruction.Rd, type)));
    }

    private void ComputePointsWithElement(A64Instruction instruction)
    {
        // (products of halves that are added to numbers twice as wide are of a later processor, and in the same group)
        if (instruction.Mnemonic is not ("fmla" or "fmls" or "fmul" or "fmulx"))
        {
            Missing(instruction);
            return;
        }

        var type = TypeOfPoints(instruction);
        var (all, index) = ElementOfSecond(instruction, type is VectorType vector ? vector.Element : type);
        var factor = type is VectorType { Count: var count } ? _build.Shuffle(all, null, [.. Enumerable.Repeat(index, count)]) : _build.Extract(all, index);
        WriteOrMiss(instruction, PointsOfTwo(instruction.Mnemonic, ReadPoints(instruction.Rn, type), factor, () => ReadPoints(instruction.Rd, type)));
    }

    private void ComputePointsOfOne(A64Instruction instruction)
    {
        string name = instruction.Mnemonic;
        switch (name)
        {
            case "fcvtl":
            {
                var (narrow, wide) = Widths(instruction);
                WriteVector(instruction.Rd, _build.Convert(Opcode.FPExt, ReadHalf(instruction, instruction.Rn, narrow), wide));
                break;
            }

            case "fcvtn":
            {
                var (narrow, wide) = Widths(instruction);
                WriteHalf(instruction, _build.Convert(Opcode.FPTrunc, ReadVector(instruction.Rn, wide), narrow));
                break;
            }

            // (rounded so that a second rounding is none too many)
            case "fcvtxn" when IsOfOneNumber(instruction):
                WriteVector(instruction.Rd, _build.Call("llvm.aarch64.sisd.fcvtxn", IRTypes.Single, ReadPoints(instruction.Rn, IRTypes.Double)));
                break;
            case "fcvtxn":
                WriteHalf(instruction, Neon(name, IRTypes.Vector(IRTypes.Single, 2), ReadVector(instruction.Rn, IRTypes.Vector(IRTypes.Double, 2))));
                break;

            case "scvtf" or "ucvtf":
            {
                var type = TypeOfPoints(instruction);
                WriteVector(instruction.Rd, FromIntegers(name == "scvtf", ReadPoints(instruction.Rn, IntegersFor(type)), type));
                break;
            }

            default:
                WriteOrMiss(instruction, PointsOfOne(name, ReadPoints(instruction.Rn, TypeOfPoints(instruction))));
                break;
        }
    }

    /// <summary>The vector of 64 bits and the one of 128 between which an instruction converts.</summary>
    private static (VectorType Narrow, VectorType Wide) Widths(A64Instruction instruction) => instruction.sz != 0
        ? (IRTypes.Vector(IRTypes.Single, 2), IRTypes.Vector(IRTypes.Double, 2))
        : (IRTypes.Vector(IRTypes.Half, 4), IRTypes.Vector(IRTypes.Single, 4));

    /// <summary>The conversions of numbers with digits behind the point, whose number is in the place of that of a shift.</summary>
    private void ConvertWithDigits(A64Instruction instruction)
    {
        int bits = 8 << int.Log2((int)instruction.immh), digits = (2 * bits) - (int)((instruction.immh << 3) | instruction.immb);
        FloatType element = bits switch { 16 => IRTypes.Half, 32 => IRTypes.Single, _ => IRTypes.Double };
        IRType points = IsOfOneNumber(instruction) ? element : IRTypes.Vector(element, (instruction.Q != 0 ? 128 : 64) / bits), integers = IntegersFor(points);
        string name = instruction.Mnemonic;
        var (from, to) = name is "scvtf" or "ucvtf" ? (integers, points) : (points, integers);
        WriteVector(instruction.Rd, WithDigits(name, ReadPoints(instruction.Rn, from), to, digits));
    }

    /// <summary>One number of all in a register, or of two.</summary>
    private void ReducePoints(A64Instruction instruction)
    {
        string name = instruction.Mnemonic;
        if (name is not ("faddp" or "fmaxp" or "fminp" or "fmaxnmp" or "fminnmp" or "fmaxv" or "fminv" or "fmaxnmv" or "fminnmv"))
        {
            Missing(instruction);
            return;
        }

        var vector = TypeOfPoints(instruction) switch { VectorType all => all, var element => IRTypes.Vector(element, 2) };

        // (two halves are no vector that there is)
        var value = vector.Size >= 8 ? ReadVector(instruction.Rn, vector) : null;
        WriteVector(instruction.Rd, value is null
            ? PointsOfTwo(name[..^1], PointAt(0), PointAt(1), () => throw new InvalidOperationException())!
            : Neon($"{name[..^1]}v", vector.Element, value));

        Value PointAt(int index) => _build.Extract(ReadVector(instruction.Rn, IRTypes.Vector(vector.Element, 8)), index);
    }

    // ---- Numbers by themselves ----

    private void ComputeNumberOfOne(A64Instruction instruction)
    {
        var value = ReadPoints(instruction.Rn, TypeOfPoint(instruction));
        WriteOrMiss(instruction, instruction.Encoding switch
        {
            A64Encoding.FCVT_DS_floatdp1 or A64Encoding.FCVT_DH_floatdp1 => _build.Convert(Opcode.FPExt, value, IRTypes.Double),
            A64Encoding.FCVT_SH_floatdp1 => _build.Convert(Opcode.FPExt, value, IRTypes.Single),
            A64Encoding.FCVT_SD_floatdp1 => _build.Convert(Opcode.FPTrunc, value, IRTypes.Single),
            A64Encoding.FCVT_HD_floatdp1 or A64Encoding.FCVT_HS_floatdp1 => _build.Convert(Opcode.FPTrunc, value, IRTypes.Half),
            _ => PointsOfOne(instruction.Mnemonic, value),
        });
    }

    private void ComputeNumberOfTwo(A64Instruction instruction)
    {
        var type = TypeOfPoint(instruction);
        WriteOrMiss(instruction, PointsOfTwo(
            instruction.Mnemonic, ReadPoints(instruction.Rn, type), ReadPoints(instruction.Rm, type), () => throw new InvalidOperationException()));
    }

    /// <summary>A product and a third number, rounded once: added, or with either or both of them negative.</summary>
    private void MultiplyAndAddNumbers(A64Instruction instruction)
    {
        var type = TypeOfPoint(instruction);
        Value factor = ReadPoints(instruction.Rn, type), other = ReadPoints(instruction.Rm, type), sum = ReadPoints(instruction.Ra, type);
        WriteOrMiss(instruction, instruction.Mnemonic switch
        {
            "fmadd" => _build.MultiplyAndAdd(factor, other, sum),
            "fmsub" => _build.MultiplyAndAdd(_build.Negate(factor), other, sum),
            "fnmadd" => _build.MultiplyAndAdd(_build.Negate(factor), other, _build.Negate(sum)),
            "fnmsub" => _build.MultiplyAndAdd(factor, other, _build.Negate(sum)),
            _ => null,
        });
    }

    /// <summary>
    /// <c>fcmp</c>, with another number or with zero. (<c>fcmpe</c> tells of more cases that one is no number, by a flag that
    /// there is not here.)
    /// </summary>
    private void CompareNumbers(A64Instruction instruction)
    {
        if (instruction.Mnemonic is not ("fcmp" or "fcmpe"))
        {
            Missing(instruction);
            return;
        }

        bool isWithZero = instruction.Encoding is A64Encoding.FCMP_HZ_floatcmp or A64Encoding.FCMP_SZ_floatcmp or A64Encoding.FCMP_DZ_floatcmp or
            A64Encoding.FCMPE_HZ_floatcmp or A64Encoding.FCMPE_SZ_floatcmp or A64Encoding.FCMPE_DZ_floatcmp;
        var type = TypeOfPoint(instruction);
        var left = ReadPoints(instruction.Rn, type);
        var (source, flags) = FlagsOfNumbers(left, isWithZero ? InstructionBuilder.Zero(type) : ReadPoints(instruction.Rm, type));
        SetFlags(source, flags[0], flags[1], flags[2], flags[3]);
    }

    private void CompareNumbersWhere(A64Instruction instruction)
    {
        var type = TypeOfPoint(instruction);
        SetFlagsWhere(instruction, FlagsOfNumbers(ReadPoints(instruction.Rn, type), ReadPoints(instruction.Rm, type)));
    }

    private (FlagSource Source, Value[] Flags) FlagsOfNumbers(Value left, Value right) => (new NumberFlags(left, right),
        [
            _build.Compare(FloatPredicate.Olt, left, right),
            _build.Compare(FloatPredicate.Oeq, left, right),
            _build.Compare(FloatPredicate.Uge, left, right),
            _build.Compare(FloatPredicate.Uno, left, right),
        ]);

    private void SelectNumber(A64Instruction instruction)
    {
        var type = TypeOfPoint(instruction);
        var condition = Condition(instruction.cond);
        WriteVector(instruction.Rd, _build.Select(condition, ReadPoints(instruction.Rn, type), ReadPoints(instruction.Rm, type)));
    }

    // ---- To and from general registers ----

    /// <summary>The conversions between a number and an integer in a general register, which may have digits behind the point.</summary>
    private void ConvertBetweenKinds(A64Instruction instruction, int digits)
    {
        IRType points = TypeOfPoint(instruction), integers = TypeOf(instruction);
        string name = instruction.Mnemonic;
        switch (name)
        {
            case "scvtf" or "ucvtf":
            {
                var number = Read(instruction.Rn, instruction.sf != 0);
                WriteVector(instruction.Rd, digits == 0 ? FromIntegers(name == "scvtf", number, points) : Fixed(number, points));
                break;
            }

            case ['f', 'c', 'v', 't', 'n' or 'a' or 'm' or 'p' or 'z', 's' or 'u']:
            {
                var number = ReadPoints(instruction.Rn, points);
                Write(instruction.Rd, digits == 0 ? Neon(name, integers, number) : Fixed(number, integers));
                break;
            }

            default:
                Missing(instruction);
                break;
        }

        Value Fixed(Value number, IRType type) =>
            points == IRTypes.Half ? WithDigitsOfHalf(name, number, type, digits) : WithDigits(name, number, type, digits);
    }
}
