using Rilica.IR;

namespace Rilica.Compiler;

/// <remarks>
/// <para>Of the intrinsics for the vectors of AArch64 those for floating point that have rules of their own: the estimates of
/// 1/x and of 1/sqrt(x) and the steps that make them better (<c>vrecpe</c>, <c>vrecps</c>, <c>vrsqrte</c>,
/// <c>vrsqrts</c>), the product that is never none (<c>vmulx</c>), and the conversions of numbers with a fixed point and
/// to half the bits by the rounding to odd.</para>
/// <para>An estimate has the bits that Arm's manual describes (<c>FPRecipEstimate</c>, <c>FPRSqrtEstimate</c>), and not
/// better ones: a program that takes one step from it, or none, gives what it gives on an AArch64 processor.</para>
/// </remarks>
internal sealed partial class FunctionLowering
{
    /// <summary>How many bits a number has after its point, and what its exponent is counted from.</summary>
    private static (int Digits, int Bias) FormOf(IRType type) => BitsOf(type) switch { 16 => (10, 15), 32 => (23, 127), _ => (52, 1023) };

    /// <summary>A product, or 2 with its sign where that is of zero and an infinite number.</summary>
    private static Value ProductOrTwo(Computation on, Value first, Value second)
    {
        var product = on.Do(Opcode.FMul, first, second);
        var two = on.Call("copysign", on.Float(first.Type, 2), on.Copied(on.Do(Opcode.Xor, on.Bits(first), on.Bits(second)), first.Type));
        return OrNone(on, product, first, second, two);
    }

    /// <summary>
    /// The factor that makes an estimate of 1/x (<c>2 - ab</c>) or of 1/sqrt(x) (<c>(3 - ab) / 2</c>) better, rounded once. A
    /// product of zero and an infinite number is zero to them.
    /// </summary>
    private static Value StepOf(Computation on, Value first, Value second, bool isRoot)
    {
        var type = first.Type;
        var negative = on.Do(Opcode.FMul, first, on.Float(type, -1));
        if (!isRoot)
        {
            return OrNone(on, on.Call("fma", negative, second, on.Float(type, 2)), first, second, on.Float(type, 2));
        }

        // The half is taken of the sum, which has it exactly, or of a factor that is large enough to have it: a product may be
        // more than there is where its half is not
        var half = on.Float(type, 0.5);
        var ofSum = on.Do(Opcode.FMul, on.Call("fma", negative, second, on.Float(type, 3)), half);
        var ofFactor = on.Call("fma", on.Do(Opcode.FMul, negative, half), second, on.Float(type, 1.5));
        var step = on.If(FloatPredicate.Ogt, on.Call("fabs", first), on.Float(type, 1), ofFactor, ofSum);
        return OrNone(on, step, first, second, on.Float(type, 1.5));
    }

    /// <summary>What was made of a product, or something else where that is of zero and an infinite number, which gives no number.</summary>
    private static Value OrNone(Computation on, Value made, Value first, Value second, Value none)
    {
        var isNone = on.Compare(FloatPredicate.Uno, made, made);
        var areNumbers = on.Compare(FloatPredicate.Ord, first, second);
        return on.Select(on.Do(Opcode.And, isNone, areNumbers), none, made);
    }

    // ---- Estimates ----

    /// <summary>
    /// The estimate of 1/x, by the first 8 bits after the point, or of 1/sqrt(x), by those and whether the exponent is odd.
    /// </summary>
    private static Value EstimateOf(Computation on, Value x, bool isRoot)
    {
        var type = x.Type;
        var (digits, bias) = FormOf(type);
        Value zero = on.Float(type, 0), infinite = on.Float(type, double.PositiveInfinity), least = on.Float(type, Math.ScaleB(1, 1 - bias));

        // A number that is smaller than those with all digits is made one of them, and the estimate the other way
        // (by an even power where the root of that is taken)
        int by = isRoot ? (digits + 2) & ~1 : 2;
        var size = on.Call("fabs", x);
        var isSmall = on.Compare(FloatPredicate.Olt, size, least);
        var bits = on.Bits(on.Select(isSmall, on.Do(Opcode.FMul, size, on.Float(type, Math.ScaleB(1, by))), size));
        var exponent = on.Do(Opcode.LShr, bits, on.Number(bits.Type, (uint)digits));
        var first = on.Do(
            Opcode.Or, on.Do(Opcode.And, on.Do(Opcode.LShr, bits, on.Number(bits.Type, (uint)digits - 8)), on.Number(bits.Type, 255)), on.Number(bits.Type, 256));

        // (that of 1/x is made four times as large, since the least there are have fewer digits)
        Value to;
        if (isRoot)
        {
            first = on.Do(Opcode.LShr, first, on.Do(Opcode.And, exponent, on.Number(bits.Type, 1)));
            to = on.Do(Opcode.LShr, on.Do(Opcode.Sub, on.Number(bits.Type, (uint)((3 * bias) - 1)), exponent), on.Number(bits.Type, 1));
        }
        else
        {
            to = on.Do(Opcode.Sub, on.Number(bits.Type, (uint)((2 * bias) + 1)), exponent);
        }

        var found = on.Do(Opcode.And, EstimateOfNine(on, first, type, isRoot), on.Number(bits.Type, 255));
        var made = on.Copied(
            on.Do(
                Opcode.Or, on.Do(Opcode.Shl, to, on.Number(bits.Type, (uint)digits)), on.Do(Opcode.Shl, found, on.Number(bits.Type, (uint)digits - 8))),
            type);

        if (isRoot)
        {
            made = on.Select(isSmall, on.Do(Opcode.FMul, made, on.Float(type, Math.ScaleB(1, by / 2))), made);
            made = on.If(FloatPredicate.Oeq, x, infinite, zero, made);
            made = on.If(FloatPredicate.Olt, x, zero, on.Float(type, double.NaN), made);
            made = on.If(FloatPredicate.Oeq, x, zero, on.Call("copysign", infinite, x), made);
        }
        else
        {
            made = on.Select(isSmall, made, on.Do(Opcode.FMul, made, on.Float(type, 0.25)));
            made = on.If(FloatPredicate.Olt, size, on.Float(type, Math.ScaleB(1, -1 - bias)), infinite, made);
            made = on.Call("copysign", on.If(FloatPredicate.Oeq, size, infinite, zero, made), x);
        }

        return on.If(FloatPredicate.Uno, x, x, on.Do(Opcode.FAdd, x, x), made);
    }

    /// <summary>The same for integers that are the digits of a number below 1, whose highest bit (or one of two) is set.</summary>
    private static Value EstimateOfDigits(Computation on, Value x, bool isRoot)
    {
        IRType single = new FloatType { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
        var type = x.Type is VectorType vector ? Aggregates.VectorOf(single, vector.Count) : single;
        var found = EstimateOfNine(on, on.Do(Opcode.LShr, x, on.Number(x.Type, 23)), type, isRoot);
        return on.If(
            IntPredicate.Ult, x, on.Number(x.Type, isRoot ? 1u << 30 : 1u << 31), on.Number(x.Type, UInt128.MaxValue),
            on.Do(Opcode.Shl, found, on.Number(x.Type, 23)));
    }

    /// <summary>
    /// The nine bits of an estimate for a number's nine first bits. Arm describes it by integers (<c>RecipEstimate</c>: a
    /// quotient; <c>RecipSqrtEstimate</c>: the greatest number whose square is less than a quotient). Neither is ever an
    /// integer before it is rounded down, and floating point of either size comes to the same for each of the 640 inputs.
    /// </summary>
    private static Value EstimateOfNine(Computation on, Value first, IRType type, bool isRoot)
    {
        Value one = on.Number(first.Type, 1);
        var middle = on.Do(Opcode.Or, on.Do(Opcode.Shl, first, one), one);
        if (isRoot)
        {
            middle = on.If(IntPredicate.Ult, first, on.Number(first.Type, 256), middle, on.Do(Opcode.Shl, on.Do(Opcode.Or, first, one), one));
        }

        var number = on.Cast(Opcode.SIToFP, middle, type);
        var quotient = isRoot
            ? on.Do(Opcode.FDiv, on.Float(type, 1 << 14), on.Call("sqrt", number))
            : on.Do(Opcode.FDiv, on.Float(type, 1 << 19), number);
        return on.Do(Opcode.LShr, on.Do(Opcode.Add, on.Cast(Opcode.FPToSI, quotient, first.Type), one), one);
    }

    /// <summary>The power of two that brings a number near to 1, with its sign (<c>vrecpx</c>): its exponent the other way round.</summary>
    private static Value PowerFor(Computation on, Value x) =>
        on.If(FloatPredicate.Uno, x, x, on.Do(Opcode.FAdd, x, x), OppositeExponent(on, x));

    /// <summary>The same of what is a number.</summary>
    private static Value OppositeExponent(Computation on, Value x)
    {
        var (digits, _) = FormOf(x.Type);
        var bits = on.Bits(x);
        int all = BitsOf(x.Type);
        UInt128 sign = UInt128.One << (all - 1), one = UInt128.One << digits, exponents = sign - one;
        var opposite = on.Do(Opcode.And, on.Do(Opcode.Xor, bits, on.Number(bits.Type, exponents)), on.Number(bits.Type, sign | exponents));
        var greatest = on.Do(Opcode.Sub, opposite, on.Number(bits.Type, one));
        var made = on.If(IntPredicate.Eq, on.Do(Opcode.And, bits, on.Number(bits.Type, exponents)), on.Number(bits.Type, 0), greatest, opposite);
        return on.Copied(made, x.Type);
    }

    // ---- Conversions ----

    /// <summary>
    /// A number with half the bits, whose last one is set where any was lost: what is rounded once more after that is as if
    /// it were rounded only then.
    /// </summary>
    private static Value RoundedToOdd(Computation on, Value x, IRType type)
    {
        var near = on.Cast(Opcode.FPTrunc, x, type);
        var back = on.Cast(Opcode.FPExt, near, x.Type);
        var bits = on.Bits(near);

        // (the next one to zero is the one whose bits are one less)
        var below = on.If(
            FloatPredicate.Ogt, on.Call("fabs", back), on.Call("fabs", x), on.Do(Opcode.Sub, bits, on.Number(bits.Type, 1)), bits);
        var made = on.If(FloatPredicate.One, back, x, on.Do(Opcode.Or, below, on.Number(bits.Type, 1)), bits);
        return on.Copied(made, type);
    }

    /// <summary>
    /// An integer that has so many bits after its point as floating point, or the other way round, where the furthest number
    /// stands for one that is further. The power of two changes no digit.
    /// </summary>
    private Value WithFixedPoint(Computation on, Value x, IRType type, int bits, bool isSigned)
    {
        if (x.Type is FloatType or VectorType { Element: FloatType })
        {
            var larger = on.Do(Opcode.FMul, x, on.Float(x.Type, Math.ScaleB(1, bits)));
            return Append(on.Code, on.At, IntrinsicOf(isSigned ? "fptosi.sat" : "fptoui.sat", type, [larger]));
        }

        return on.Do(Opcode.FMul, on.Cast(isSigned ? Opcode.SIToFP : Opcode.UIToFP, x, type), on.Float(type, Math.ScaleB(1, -bits)));
    }
}
