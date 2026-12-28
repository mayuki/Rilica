using System.Numerics;

namespace Rilica.Runtime.Tests;

/// <summary>
/// The arithmetic in software is written for a format that is a parameter, and the processor has two of the formats:
/// so its doubles and floats say what the right answer is, to the last bit, for numbers of every kind. The numbers
/// of 128 bits go through the same code (the compiler's conformance tests compare those with a C library's).
/// </summary>
public class SoftFloatTests
{
    private static readonly double[] s_special =
    [
        0.0, -0.0, 1.0, -1.0, 2.0, 0.5, 1.5, -2.5, 3.0, 10.0, 0.1, double.Epsilon, -double.Epsilon, 3 * double.Epsilon,
        2.2250738585072014e-308, 2.2250738585072009e-308, double.MaxValue, -double.MaxValue, double.PositiveInfinity,
        double.NegativeInfinity, double.NaN, Math.BitDecrement(1.0), Math.BitIncrement(1.0), 4503599627370496.0, 9007199254740993.0,
        1e300, 1e-300, -1e-320, 0.49999999999999994, 2.5, 3.5, -0.5, 1e22, 123456789.125,
    ];

    /// <summary>Numbers of every kind: the ones where something changes, and bits at random, which are of every size.</summary>
    private static List<double> Doubles(int count, int seed)
    {
        var random = new Random(seed);
        var values = new List<double>(s_special);
        while (values.Count < count)
        {
            double value = BitConverter.Int64BitsToDouble(random.NextInt64());
            values.Add(value);

            // And one near it, which is where a sum cancels and a rounding is a tie
            values.Add(BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(value) + random.Next(-3, 4)));
            values.Add(value * (1 << random.Next(0, 6)) * (random.Next(2) == 0 ? -1 : 1));
        }

        return values;
    }

    private static List<float> Singles(int count, int seed)
    {
        var random = new Random(seed);
        var values = new List<float>();
        foreach (double special in s_special)
        {
            values.Add((float)special);
        }

        values.AddRange([float.Epsilon, float.MaxValue, 1.17549435e-38f, MathF.BitDecrement(1f), 16777217f]);
        while (values.Count < count)
        {
            float value = BitConverter.Int32BitsToSingle(random.Next(int.MinValue, int.MaxValue));
            values.Add(value);
            values.Add(BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(value) + random.Next(-3, 4)));
        }

        return values;
    }

    private static UInt128 Bits(double value) => BitConverter.DoubleToUInt64Bits(value);

    private static UInt128 Bits(float value) => BitConverter.SingleToUInt32Bits(value);

    /// <summary>The same number, bit for bit; what is not a number is any that is not.</summary>
    private static void AssertSame(double expected, UInt128 actual, string what)
    {
        if (double.IsNaN(expected))
        {
            Assert.True(SoftFloat.IsNaN<DoubleFormat>(actual), what);
        }
        else if (Bits(expected) != actual)
        {
            Assert.Fail($"{what}: expected {expected:R} (0x{Bits(expected):x16}), and got 0x{actual:x16}");
        }
    }

    private static void AssertSame(float expected, UInt128 actual, string what)
    {
        if (float.IsNaN(expected))
        {
            Assert.True(SoftFloat.IsNaN<SingleFormat>(actual), what);
        }
        else if (Bits(expected) != actual)
        {
            Assert.Fail($"{what}: expected {expected:R} (0x{Bits(expected):x8}), and got 0x{actual:x8}");
        }
    }

    [Fact]
    public void AddsSubtractsMultipliesAndDividesAsTheProcessorDoesItsDoubles()
    {
        var values = Doubles(1500, seed: 1);
        var random = new Random(2);
        for (int i = 0; i < 60_000; i++)
        {
            double a = values[random.Next(values.Count)], b = values[random.Next(values.Count)];
            AssertSame(a + b, SoftFloat.Add<DoubleFormat>(Bits(a), Bits(b)), $"{a:R} + {b:R}");
            AssertSame(a - b, SoftFloat.Subtract<DoubleFormat>(Bits(a), Bits(b)), $"{a:R} - {b:R}");
            AssertSame(a * b, SoftFloat.Multiply<DoubleFormat>(Bits(a), Bits(b)), $"{a:R} * {b:R}");
            AssertSame(a / b, SoftFloat.Divide<DoubleFormat>(Bits(a), Bits(b)), $"{a:R} / {b:R}");
            AssertSame(a % b, SoftFloat.Remainder<DoubleFormat>(Bits(a), Bits(b)), $"{a:R} % {b:R}");
        }
    }

    [Fact]
    public void AddsSubtractsMultipliesAndDividesAsTheProcessorDoesItsFloats()
    {
        var values = Singles(1500, seed: 3);
        var random = new Random(4);
        for (int i = 0; i < 60_000; i++)
        {
            float a = values[random.Next(values.Count)], b = values[random.Next(values.Count)];
            AssertSame(a + b, SoftFloat.Add<SingleFormat>(Bits(a), Bits(b)), $"{a:R} + {b:R}");
            AssertSame(a - b, SoftFloat.Subtract<SingleFormat>(Bits(a), Bits(b)), $"{a:R} - {b:R}");
            AssertSame(a * b, SoftFloat.Multiply<SingleFormat>(Bits(a), Bits(b)), $"{a:R} * {b:R}");
            AssertSame(a / b, SoftFloat.Divide<SingleFormat>(Bits(a), Bits(b)), $"{a:R} / {b:R}");
            AssertSame(a % b, SoftFloat.Remainder<SingleFormat>(Bits(a), Bits(b)), $"{a:R} % {b:R}");
        }
    }

    [Fact]
    public void RoundsAProductAndASumOnce()
    {
        var values = Doubles(900, seed: 5);
        var random = new Random(6);
        for (int i = 0; i < 40_000; i++)
        {
            double a = values[random.Next(values.Count)], b = values[random.Next(values.Count)];

            // A third that is of any size, and one that all but cancels the product: where rounding it first shows
            double c = random.Next(3) == 0
                ? values[random.Next(values.Count)]
                : BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(-(a * b)) + random.Next(-2, 3));
            AssertSame(Math.FusedMultiplyAdd(a, b, c), SoftFloat.MultiplyAdd<DoubleFormat>(Bits(a), Bits(b), Bits(c)), $"{a:R} * {b:R} + {c:R}");

            float x = (float)a, y = (float)b, z = (float)c;
            AssertSame(MathF.FusedMultiplyAdd(x, y, z), SoftFloat.MultiplyAdd<SingleFormat>(Bits(x), Bits(y), Bits(z)), $"{x:R} * {y:R} + {z:R}");
        }
    }

    [Fact]
    public void TakesTheSquareRootAndRoundsToAnIntegerEachWayThereIs()
    {
        foreach (double a in Doubles(30_000, seed: 7))
        {
            AssertSame(Math.Sqrt(a), SoftFloat.Sqrt<DoubleFormat>(Bits(a)), $"sqrt({a:R})");
            AssertSame(Math.Floor(a), SoftFloat.RoundToIntegral<DoubleFormat>(Bits(a), Rounding.Down), $"floor({a:R})");
            AssertSame(Math.Ceiling(a), SoftFloat.RoundToIntegral<DoubleFormat>(Bits(a), Rounding.Up), $"ceil({a:R})");
            AssertSame(Math.Truncate(a), SoftFloat.RoundToIntegral<DoubleFormat>(Bits(a), Rounding.TowardZero), $"trunc({a:R})");
            AssertSame(Math.Round(a, MidpointRounding.ToEven), SoftFloat.RoundToIntegral<DoubleFormat>(Bits(a), Rounding.ToEven), $"rint({a:R})");
            AssertSame(
                Math.Round(a, MidpointRounding.AwayFromZero), SoftFloat.RoundToIntegral<DoubleFormat>(Bits(a), Rounding.AwayFromZero), $"round({a:R})");
        }

        foreach (float a in Singles(30_000, seed: 8))
        {
            AssertSame(MathF.Sqrt(a), SoftFloat.Sqrt<SingleFormat>(Bits(a)), $"sqrt({a:R})");
            AssertSame(MathF.Floor(a), SoftFloat.RoundToIntegral<SingleFormat>(Bits(a), Rounding.Down), $"floor({a:R})");
            AssertSame(MathF.Round(a, MidpointRounding.ToEven), SoftFloat.RoundToIntegral<SingleFormat>(Bits(a), Rounding.ToEven), $"rint({a:R})");
        }
    }

    [Fact]
    public void ComparesAndTellsTheKindOfANumber()
    {
        var values = Doubles(600, seed: 9);
        var random = new Random(10);
        for (int i = 0; i < 40_000; i++)
        {
            double a = values[random.Next(values.Count)], b = random.Next(8) == 0 ? a : values[random.Next(values.Count)];
            int expected = double.IsNaN(a) || double.IsNaN(b) ? SoftFloat.Unordered
                : a < b ? SoftFloat.Less
                : a > b ? SoftFloat.Greater
                : SoftFloat.Equal;
            Assert.Equal(expected, SoftFloat.Compare<DoubleFormat>(Bits(a), Bits(b)));
        }

        foreach (double a in values)
        {
            int kind = SoftFloat.ClassOf<DoubleFormat>(Bits(a));
            Assert.Equal(double.IsNaN(a), (kind & 3) != 0);
            Assert.Equal(double.IsNegativeInfinity(a), kind == 4);
            Assert.Equal(double.IsPositiveInfinity(a), kind == 512);
            Assert.Equal(double.IsNormal(a), kind is 8 or 256);
            Assert.Equal(double.IsSubnormal(a), kind is 16 or 128);
            Assert.Equal(a == 0, kind is 32 or 64);
            Assert.Equal(double.IsNegative(a) && !double.IsNaN(a), kind is 4 or 8 or 16 or 32);
        }

        // A quiet "not a number" has the first bit of its fraction, and a signaling one has not
        Assert.Equal(2, SoftFloat.ClassOf<DoubleFormat>(0x7ff8_0000_0000_0000));
        Assert.Equal(1, SoftFloat.ClassOf<DoubleFormat>(0x7ff0_0000_0000_0001));
        Assert.Equal(1, SoftFloat.ClassOf<DoubleFormat>(0xfff4_0000_0000_0000));
    }

    [Fact]
    public void ConvertsBetweenFormatsAndIntegers()
    {
        var random = new Random(11);
        foreach (double a in Doubles(30_000, seed: 12))
        {
            AssertSame((float)a, SoftFloat.Convert<DoubleFormat, SingleFormat>(Bits(a)), $"(float){a:R}");
            AssertSame((double)(float)a, SoftFloat.Convert<SingleFormat, DoubleFormat>(Bits((float)a)), $"(double)(float){a:R}");

            // Through the widest format and back, a number is itself
            UInt128 quad = SoftFloat.Convert<DoubleFormat, QuadFormat>(Bits(a));
            AssertSame(a, SoftFloat.Convert<QuadFormat, DoubleFormat>(quad), $"{a:R} by way of 128 bits");

            Assert.Equal((UInt128)(ulong)double.ConvertToInteger<long>(a), SoftFloat.ToInteger<DoubleFormat>(Bits(a), 64, isSigned: true) & ulong.MaxValue);
            Assert.Equal((UInt128)double.ConvertToInteger<ulong>(a), SoftFloat.ToInteger<DoubleFormat>(Bits(a), 64, isSigned: false));
            Assert.Equal((UInt128)(uint)double.ConvertToInteger<int>(a), SoftFloat.ToInteger<DoubleFormat>(Bits(a), 32, isSigned: true) & uint.MaxValue);
            Assert.Equal((UInt128)double.ConvertToInteger<uint>(a), SoftFloat.ToInteger<DoubleFormat>(Bits(a), 32, isSigned: false));

            int scale = random.Next(-2200, 2200);
            AssertSame(Math.ScaleB(a, scale), SoftFloat.Scale<DoubleFormat>(Bits(a), scale), $"{a:R} * 2^{scale}");
        }

        for (int i = 0; i < 30_000; i++)
        {
            // Integers of every length, and many with more digits than a number has room for
            long integer = random.NextInt64() >> random.Next(0, 64);
            integer = random.Next(2) == 0 ? integer : -integer;
            ulong magnitude = (ulong)Math.Abs(integer);
            AssertSame((double)integer, SoftFloat.FromInteger<DoubleFormat>(integer < 0, magnitude), $"(double){integer}");
            AssertSame((float)integer, SoftFloat.FromInteger<SingleFormat>(integer < 0, magnitude), $"(float){integer}");
            AssertSame((double)(ulong)integer, SoftFloat.FromInteger<DoubleFormat>(false, (ulong)integer), $"(double){(ulong)integer}");
        }

        Assert.Equal(UInt128.Zero, SoftFloat.FromInteger<DoubleFormat>(false, 0));
        Assert.Equal(UInt128.MaxValue, SoftFloat.ToInteger<DoubleFormat>(Bits(1e40), 128, isSigned: false));
        Assert.Equal(UInt128.One << 127, SoftFloat.ToInteger<DoubleFormat>(Bits(-1e40), 128, isSigned: true));
        Assert.Equal((UInt128.One << 127) - 1, SoftFloat.ToInteger<DoubleFormat>(Bits(double.PositiveInfinity), 128, isSigned: true));
        Assert.Equal(UInt128.Zero, SoftFloat.ToInteger<DoubleFormat>(Bits(double.NaN), 128, isSigned: true));
        Assert.Equal(UInt128.MaxValue, SoftFloat.ToInteger<DoubleFormat>(Bits(-1.5), 128, isSigned: true));
        Assert.Equal(UInt128.One << 100, SoftFloat.ToInteger<DoubleFormat>(Bits(Math.ScaleB(1.0, 100)), 128, isSigned: false));
    }

    [Fact]
    public void ANumberOf128BitsHasTheDigitsThatAreKnownOfIt()
    {
        UInt128 one = Ops.Int64ToF128(1), two = Ops.Int64ToF128(2), three = Ops.Int64ToF128(3);
        Assert.Equal(new UInt128(0x3fff_0000_0000_0000, 0), one);
        Assert.Equal(new UInt128(0x3ffd_5555_5555_5555, 0x5555_5555_5555_5555), SoftFloat.Divide<QuadFormat>(one, three));
        Assert.Equal(new UInt128(0x3fff_6a09_e667_f3bc, 0xc908_b2fb_1366_ea95), SoftFloat.Sqrt<QuadFormat>(two));
        Assert.Equal(two, SoftFloat.Sqrt<QuadFormat>(SoftFloat.Multiply<QuadFormat>(two, two)));

        // The last place of one is 2^-112: half of it is lost in a sum, and kept by a product and a sum rounded once
        UInt128 half = Ops.ScaleF128(one, -113);
        Assert.Equal(one, SoftFloat.Add<QuadFormat>(one, half));
        Assert.Equal(one + 2, SoftFloat.Add<QuadFormat>(one + 1, half));
        UInt128 above = one + 1;
        UInt128 square = SoftFloat.Multiply<QuadFormat>(above, above);
        Assert.Equal(one + 2, square);
        Assert.Equal(Ops.ScaleF128(one, -224), SoftFloat.MultiplyAdd<QuadFormat>(above, above, Ops.NegateF128(square)));

        Assert.Equal(1, Ops.CompareF128(one, two, SoftFloat.Less));
        Assert.Equal(0, Ops.CompareF128(one, BinaryFormat<QuadFormat>.NaN, SoftFloat.Less | SoftFloat.Equal | SoftFloat.Greater));
        Assert.Equal(1, Ops.CompareF128(BinaryFormat<QuadFormat>.NaN, BinaryFormat<QuadFormat>.NaN, SoftFloat.Unordered | SoftFloat.Equal));
        Assert.Equal(0.1, Ops.F128ToF64(Ops.F64ToF128(0.1)));
        Assert.Equal(long.MinValue, Ops.F128ToInt64(Ops.Int64ToF128(long.MinValue)));
        Assert.Equal(UInt128.MaxValue >> 15 << 15, Ops.F128ToUInt128(Ops.UInt128ToF128(UInt128.MaxValue - (UInt128.One << 15))));
    }
}
