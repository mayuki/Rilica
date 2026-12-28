using System.Numerics;

namespace Rilica.Runtime.Tests;

/// <summary>
/// Numbers of 128 bits against the exact results, as integers of any length and exponents of two, that are rounded here once and plainly.
/// The processor has no such numbers to ask, and its doubles (<see cref="SoftFloatTests"/>) have all their digits in one half of what
/// the arithmetic computes with.
/// </summary>
public class QuadArithmeticTests
{
    private const int FractionBits = 112, Bias = 16383, LeastExponent = 1 - Bias - FractionBits;

    private static readonly UInt128 s_one = UInt128.One;
    private static readonly UInt128 s_infinity = (UInt128)0x7fff << FractionBits;
    private static readonly UInt128 s_sign = s_one << 127;
    private static readonly UInt128 s_nan = s_infinity | (s_one << 111);

    private static bool IsNegative(UInt128 value) => value >= s_sign;

    private static bool IsFinite(UInt128 value) => (value & s_infinity) != s_infinity;

    /// <summary>A finite number as an integer with its sign, times a power of two.</summary>
    private static (BigInteger Digits, int Exponent) Exact(UInt128 value)
    {
        int field = (int)(uint)(value >> FractionBits) & 0x7fff;
        BigInteger digits = value & ((s_one << FractionBits) - 1);
        digits += field == 0 ? 0 : BigInteger.One << FractionBits;
        return (IsNegative(value) ? -digits : digits, Math.Max(field, 1) - 1 + LeastExponent);
    }

    /// <summary>The nearest number of a format to <paramref name="numerator"/> × 2^<paramref name="exponent"/> / <paramref name="denominator"/>, which is not zero.</summary>
    private static UInt128 Nearest(BigInteger numerator, int exponent, BigInteger denominator, int precision = 113, int exponentBits = 15)
    {
        int bias = (1 << (exponentBits - 1)) - 1, least = 1 - bias - (precision - 1);
        UInt128 sign = numerator.Sign * denominator.Sign < 0 ? s_one << (precision + exponentBits - 1) : 0;
        numerator = BigInteger.Abs(numerator);
        denominator = BigInteger.Abs(denominator);

        // The exponent of the last digit: such that there are as many as the format has, and not below the least there is
        long last = Math.Max(numerator.GetBitLength() - denominator.GetBitLength() + exponent - precision - 1, least);
        while (true)
        {
            var scaled = last <= exponent ? (numerator << (int)(exponent - last), denominator) : (numerator, denominator << (int)(last - exponent));
            var digits = BigInteger.DivRem(scaled.Item1, scaled.Item2, out var rest);
            if (digits.GetBitLength() > precision)
            {
                last++;
                continue;
            }

            int toHalf = (rest * 2).CompareTo(scaled.Item2);
            digits += toHalf > 0 || (toHalf == 0 && !digits.IsEven) ? 1 : 0;
            var bits = digits + ((BigInteger)(last - least) << (precision - 1));
            var infinity = (BigInteger)((1 << exponentBits) - 1) << (precision - 1);
            return sign | (UInt128)BigInteger.Min(bits, infinity);
        }
    }

    private static UInt128 Nearest((BigInteger Digits, int Exponent) number) => Nearest(number.Digits, number.Exponent, BigInteger.One);

    /// <summary>A number of any kind: most with an exponent near that of others, and many with long rows of the same digit.</summary>
    private static UInt128 Any(Random random)
    {
        var bits = new UInt128((ulong)random.NextInt64(), (ulong)random.NextInt64() << 1 | (uint)random.Next(2)) & ((s_one << FractionBits) - 1);
        int place = random.Next(FractionBits);
        bits = random.Next(7) switch
        {
            0 => 0,
            1 => bits >> place << place,
            2 => bits | ((s_one << place) - 1),
            3 => (s_one << FractionBits) - (s_one << place),
            4 => s_one << place,
            _ => bits,
        };
        int exponent = random.Next(12) switch
        {
            0 => 0,
            1 => random.Next(1, 120),
            2 => 0x7ffe - random.Next(120),
            3 => random.Next(1, 0x7fff),
            4 => Bias + random.Next(-3, 4),
            5 => Bias / 2 + random.Next(-70, 70),
            _ => Bias + random.Next(-130, 130),
        };
        if (random.Next(60) == 0)
        {
            exponent = random.Next(2) * 0x7fff;
            bits = random.Next(2) == 0 ? 0 : bits | 1;
        }

        return bits | ((UInt128)(uint)exponent << FractionBits) | (random.Next(2) == 0 ? s_sign : 0);
    }

    private static void AssertSame(UInt128 expected, UInt128 actual, string what)
    {
        if (expected != actual)
        {
            Assert.Fail($"{what}: expected 0x{expected:x32}, and got 0x{actual:x32}");
        }
    }

    private static (BigInteger Digits, int Exponent) SumOf((BigInteger Digits, int Exponent) a, (BigInteger Digits, int Exponent) b)
    {
        int common = Math.Min(a.Exponent, b.Exponent);
        return ((a.Digits << (a.Exponent - common)) + (b.Digits << (b.Exponent - common)), common);
    }

    [Fact]
    public void ComputesTheNearestNumberToTheExactResult()
    {
        var random = new Random(20261228);
        for (int round = 0; round < 60_000; round++)
        {
            UInt128 left = Any(random), right = Any(random), third = Any(random);
            if (random.Next(8) == 0)
            {
                // Two that all but cancel
                right = (left ^ s_sign) + (uint)random.Next(3);
            }

            if (!IsFinite(left) || !IsFinite(right) || !IsFinite(third))
            {
                continue;
            }

            string what = $"0x{left:x32}, 0x{right:x32}, 0x{third:x32}";
            var (a, b, c) = (Exact(left), Exact(right), Exact(third));
            var sum = SumOf(a, b);
            var difference = SumOf(a, (-b.Digits, b.Exponent));
            (BigInteger Digits, int Exponent) product = (a.Digits * b.Digits, a.Exponent + b.Exponent);
            AssertSame(sum.Digits.IsZero ? left & right & s_sign : Nearest(sum), Ops.AddF128(left, right), $"sum {what}");
            AssertSame(difference.Digits.IsZero ? left & ~right & s_sign : Nearest(difference), Ops.SubtractF128(left, right), $"difference {what}");

            UInt128 sign = (left ^ right) & s_sign;
            AssertSame(product.Digits.IsZero ? sign : Nearest(product), Ops.MultiplyF128(left, right), $"product {what}");
            if (!product.Digits.IsZero && !c.Digits.IsZero)
            {
                var both = SumOf(product, c);
                AssertSame(both.Digits.IsZero ? 0 : Nearest(both), Ops.MultiplyAddF128(left, right, third), $"product and sum {what}");
            }

            if (!b.Digits.IsZero)
            {
                AssertSame(a.Digits.IsZero ? sign : Nearest(a.Digits, a.Exponent - b.Exponent, b.Digits), Ops.DivideF128(left, right), $"quotient {what}");
                if (Math.Abs(a.Exponent - b.Exponent) < 400 || round % 100 == 0)
                {
                    int common = Math.Min(a.Exponent, b.Exponent);
                    var rest = BigInteger.Remainder(a.Digits << (a.Exponent - common), b.Digits << (b.Exponent - common));
                    AssertSame(rest.IsZero ? left & s_sign : Nearest(rest, common, 1), Ops.RemainderF128(left, right), $"remainder {what}");
                }
            }

            int order = difference.Digits.Sign;
            Assert.Equal(order < 0 ? SoftFloat.Less : order > 0 ? SoftFloat.Greater : SoftFloat.Equal, SoftFloat.Compare<QuadFormat>(left, right));
        }
    }

    [Fact]
    public void ConvertsToTheNearestNumberOfAnotherFormatAndToIntegers()
    {
        var random = new Random(20261229);
        for (int round = 0; round < 60_000; round++)
        {
            UInt128 value = Any(random);
            if (!IsFinite(value))
            {
                continue;
            }

            string what = $"0x{value:x32}";
            var (digits, exponent) = Exact(value);
            AssertSame(To(53, 11), BitConverter.DoubleToUInt64Bits(Ops.F128ToF64(value)), $"double {what}");
            AssertSame(To(24, 8), BitConverter.SingleToUInt32Bits(Ops.F128ToF32(value)), $"float {what}");
            AssertSame(To(11, 5), (UInt128)(uint)Ops.F128ToHalf(value), $"half {what}");
            UInt128 To(int precision, int exponentBits) => digits.IsZero ? (value >> 127) << (precision + exponentBits - 1) : Nearest(digits, exponent, 1, precision, exponentBits);

            var integer = exponent > 200 ? digits << 200 : exponent < 0 ? digits / (BigInteger.One << -exponent) : digits << exponent;
            Assert.Equal((long)Within(64, true), Ops.F128ToInt64(value));
            Assert.Equal((ulong)Within(64, false), (ulong)Ops.F128ToUInt64(value));
            Assert.Equal((long)Within(32, true), Ops.SaturateF128(value, 32, 1));
            Assert.Equal((long)Within(32, false), Ops.SaturateF128(value, 32, 0));
            Assert.Equal((long)Within(8, true), Ops.SaturateF128(value, 8, 1));
            Assert.Equal((Int128)Within(128, true), (Int128)Ops.F128ToInt128(value));
            Assert.Equal((UInt128)Within(128, false), Ops.F128ToUInt128(value));
            BigInteger Within(int bits, bool isSigned) => BigInteger.Clamp(
                integer, isSigned ? -(BigInteger.One << (bits - 1)) : 0, (BigInteger.One << (isSigned ? bits - 1 : bits)) - 1);

            // Of the integers around it, the one that each way of rounding asks for
            if (exponent < 0)
            {
                var one = BigInteger.One << -exponent;
                var below = BigInteger.DivRem(digits, one, out var rest);
                below -= rest.Sign < 0 ? 1 : 0;
                bool isWhole = rest.IsZero;
                int toHalf = (((digits - (below * one)) * 2) - one).Sign;
                AssertInteger(below, Ops.FloorF128(value), "floor");
                AssertInteger(isWhole ? below : below + 1, Ops.CeilingF128(value), "ceil");
                AssertInteger(isWhole || digits.Sign > 0 ? below : below + 1, Ops.TruncateF128(value), "trunc");
                AssertInteger(toHalf < 0 || (toHalf == 0 && below.IsEven) ? below : below + 1, Ops.RoundToEvenF128(value), "rint");
                AssertInteger(toHalf < 0 || (toHalf == 0 && digits.Sign < 0) ? below : below + 1, Ops.RoundAwayFromZeroF128(value), "round");
                void AssertInteger(BigInteger expected, UInt128 actual, string way) =>
                    AssertSame(expected.IsZero ? value & s_sign : Nearest(expected, 0, 1), actual, $"{way} {what}");
            }
            else
            {
                AssertSame(value, Ops.FloorF128(value), what);
                AssertSame(value, Ops.RoundToEvenF128(value), what);
            }

            int power = random.Next(4) == 0 ? random.Next(-40_000, 40_000) : random.Next(-200, 200);
            AssertSame(digits.IsZero ? value : Nearest(digits, exponent + power, 1), Ops.ScaleF128(value, power), $"{what} * 2^{power}");

            // The root is within half of its last digit: the squares of the numbers half a digit from it are around the number
            // (below a power of two the numbers are twice as near to each other)
            if (digits.Sign > 0)
            {
                var (root, last) = Exact(Ops.SqrtF128(value));
                BigInteger under = (root * 4) - (root.IsPowerOfTwo ? 1 : 2), over = (root * 4) + 2;
                Assert.True(SumOf((under * under, (2 * last) - 4), (-digits, exponent)).Digits.Sign <= 0, $"root {what}");
                Assert.True(SumOf((over * over, (2 * last) - 4), (-digits, exponent)).Digits.Sign >= 0, $"root {what}");
            }
        }

        // The root of the number before 1 is that number
        UInt128 beforeOne = ((UInt128)Bias << FractionBits) - 1;
        Assert.Equal(beforeOne, Ops.SqrtF128(beforeOne));
    }

    [Fact]
    public void ConvertsIntegersAndDoublesToTheNearestNumber()
    {
        var random = new Random(20261230);
        for (int round = 0; round < 60_000; round++)
        {
            UInt128 bits = Any(random) << random.Next(16) >> random.Next(128);
            bits = random.Next(2) == 0 ? bits : UInt128.Zero - bits;
            AssertSame(From(bits, 113, 15), Ops.UInt128ToF128(bits), $"{bits}");
            AssertSame(From((Int128)bits, 113, 15), Ops.Int128ToF128(bits), $"{(Int128)bits}");
            AssertSame(From((ulong)bits, 113, 15), Ops.UInt64ToF128((long)bits), $"{(ulong)bits}");
            AssertSame(From((long)bits, 113, 15), Ops.Int64ToF128((long)bits), $"{(long)bits}");
            AssertSame(From(bits, 53, 11), BitConverter.DoubleToUInt64Bits(Ops.UInt128ToF64(bits)), $"{bits}");
            AssertSame(From((Int128)bits, 53, 11), BitConverter.DoubleToUInt64Bits(Ops.Int128ToF64(bits)), $"{(Int128)bits}");
            AssertSame(From(bits, 24, 8), BitConverter.SingleToUInt32Bits(Ops.UInt128ToF32(bits)), $"{bits}");
            AssertSame(From((Int128)bits, 24, 8), BitConverter.SingleToUInt32Bits(Ops.Int128ToF32(bits)), $"{(Int128)bits}");

            double number = BitConverter.UInt64BitsToDouble((ulong)bits);
            if (double.IsFinite(number))
            {
                // (there and back is the same number, and in between it is the number itself)
                UInt128 wide = Ops.F64ToF128(number);
                Assert.Equal((ulong)bits, BitConverter.DoubleToUInt64Bits(Ops.F128ToF64(wide)));
                var (digits, exponent) = Exact(wide);
                Assert.Equal(number, Math.ScaleB((double)(digits >> 60), exponent + 60));
            }
        }

        static UInt128 From(BigInteger integer, int precision, int exponentBits) => integer.IsZero ? 0 : Nearest(integer, 0, 1, precision, exponentBits);
    }

    [Fact]
    public void WhatIsNotFiniteIsKept()
    {
        UInt128 one = Ops.Int64ToF128(1), zero = 0, minusZero = s_sign, infinity = s_infinity, minusInfinity = s_infinity | s_sign, signaling = s_infinity | 1;
        foreach (UInt128 nan in new[] { s_nan, s_nan | s_sign, signaling })
        {
            foreach (UInt128 other in new[] { one, zero, infinity, nan })
            {
                Assert.All(
                    [
                        Ops.AddF128(nan, other), Ops.AddF128(other, nan), Ops.SubtractF128(nan, other), Ops.MultiplyF128(nan, other), Ops.MultiplyF128(other, nan), Ops.DivideF128(nan, other),
                        Ops.DivideF128(other, nan), Ops.RemainderF128(nan, other), Ops.RemainderF128(other, nan), Ops.MultiplyAddF128(nan, one, other), Ops.MultiplyAddF128(one, other, nan),
                    ],
                    static result => Assert.Equal(s_nan, result));
                Assert.Equal(SoftFloat.Unordered, SoftFloat.Compare<QuadFormat>(nan, other));
                Assert.Equal(SoftFloat.Unordered, SoftFloat.Compare<QuadFormat>(other, nan));
            }

            Assert.True(double.IsNaN(Ops.F128ToF64(nan)));
            Assert.Equal(0, Ops.F128ToInt64(nan));
        }

        Assert.All(
            [
                Ops.SubtractF128(infinity, infinity), Ops.AddF128(minusInfinity, infinity), Ops.MultiplyF128(infinity, zero), Ops.MultiplyF128(minusZero, infinity), Ops.DivideF128(zero, minusZero),
                Ops.DivideF128(infinity, minusInfinity), Ops.RemainderF128(infinity, one), Ops.RemainderF128(one, zero), Ops.SqrtF128(minusInfinity), Ops.MultiplyAddF128(infinity, one, minusInfinity),
                Ops.MultiplyAddF128(infinity, zero, one),
            ],
            static result => Assert.Equal(s_nan, result));
        UInt128 least = 1, most = infinity - 1, minusOne = one | s_sign;
        Assert.Equal(infinity, Ops.AddF128(infinity, minusOne));
        Assert.Equal(minusInfinity, Ops.MultiplyF128(infinity, minusOne));
        Assert.Equal(minusInfinity, Ops.DivideF128(one, minusZero));
        Assert.Equal(minusZero, Ops.DivideF128(minusOne, infinity));
        Assert.Equal(minusOne, Ops.RemainderF128(minusOne, infinity));
        Assert.Equal(infinity, Ops.AddF128(most, most));
        Assert.Equal(minusInfinity, Ops.MultiplyAddF128(most, most, minusInfinity));
        Assert.Equal(minusZero, Ops.MultiplyF128(least | s_sign, least));
        Assert.Equal(minusZero, Ops.MultiplyAddF128(least | s_sign, least, zero));
        Assert.Equal(zero, Ops.MultiplyAddF128(minusZero, one, zero));
        Assert.Equal(minusZero, Ops.MultiplyAddF128(minusZero, one, minusZero));
        Assert.Equal(minusZero, Ops.AddF128(minusZero, minusZero));
        Assert.Equal(zero, Ops.AddF128(minusZero, zero));
        Assert.Equal(SoftFloat.Equal, SoftFloat.Compare<QuadFormat>(minusZero, zero));
        Assert.Equal(long.MaxValue, Ops.F128ToInt64(infinity));
        Assert.Equal(long.MinValue, Ops.F128ToInt64(minusInfinity));
        Assert.Equal(minusZero, Ops.SqrtF128(minusZero));
        Assert.Equal(minusInfinity, Ops.FloorF128(minusInfinity));
    }

    [Fact]
    public void NothingIsAllocated()
    {
        UInt128 value = Ops.F64ToF128(1.1), sum = value;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i < 1000; i++)
        {
            sum = Ops.DivideF128(Ops.MultiplyF128(Ops.AddF128(sum, Ops.Int64ToF128(i)), value), Ops.SubtractF128(value, Ops.Int64ToF128(-i)));
            sum = Ops.CompareF128(sum, value, SoftFloat.Less) != 0 ? sum : Ops.RemainderF128(sum, value);
            sum = Ops.AddF128(sum, Ops.F64ToF128(Ops.F128ToF64(sum) + Ops.F128ToInt64(sum)));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
