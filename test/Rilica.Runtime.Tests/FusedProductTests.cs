using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime.Tests;

/// <summary>Products and sums that are rounded once, as the runtime computes them where the processor has no instruction for it, or may have none.</summary>
public class FusedProductTests
{
    /// <summary>Numbers of which the sum is just between two floats as a double, or has fewer digits, and ones at the ends.</summary>
    private static (float Left, float Right, float Addend) Numbers(Random random)
    {
        switch (random.Next(6))
        {
            case 0:
            {
                // The product is a float and half of the next digit; what is added is less than a double has of the sum
                float scale = MathF.ScaleB(1, random.Next(-60, 60));
                int digits = random.Next(1, 23);
                float left = 1 + MathF.ScaleB(1, -digits), right = 1 + MathF.ScaleB(1, digits - 24);
                float little = random.Next(3) switch { 0 => 0, 1 => MathF.ScaleB(1 + random.NextSingle(), -random.Next(20, 60)), _ => -MathF.ScaleB(1 + random.NextSingle(), -random.Next(20, 60)) };
                return (random.Next(2) == 0 ? left : -left, right * scale, little * scale);
            }

            case 1:
            {
                // Near the least floats, and below
                float left = MathF.ScaleB(1 + random.NextSingle(), random.Next(-80, -50)), right = MathF.ScaleB(1 + random.NextSingle(), random.Next(-90, -50));
                return (left, right, random.Next(3) switch { 0 => 0, 1 => MathF.ScaleB(random.NextSingle() - 0.5f, random.Next(-149, -120)), _ => float.Epsilon * random.Next(-9, 9) });
            }

            case 2:
            {
                float[] ends = [0, -0.0f, float.PositiveInfinity, float.NegativeInfinity, float.NaN, float.MaxValue, float.MinValue, float.Epsilon, -float.Epsilon, 1, -1, 1.17549435e-38f];
                return (ends[random.Next(ends.Length)], ends[random.Next(ends.Length)], ends[random.Next(ends.Length)]);
            }

            case 3:
            {
                // (a sum of zero, or of what the product's rounding would lose)
                float left = random.Next(-5000, 5000), right = random.NextSingle();
                return (left, right, -(left * right));
            }

            default:
                return (Any(), Any(), Any());
        }

        float Any() => BitConverter.Int32BitsToSingle((int)random.NextInt64(1L << 32));
    }

    private static int BitsOf(float number) => float.IsNaN(number) ? BitConverter.SingleToInt32Bits(float.NaN) : BitConverter.SingleToInt32Bits(number);

    [Fact]
    public void FloatsAreRoundedOnceByDoubles()
    {
        var random = new Random(20261228);
        int others = 0;
        for (int round = 0; round < 200_000; round++)
        {
            var numbers = new[] { Numbers(random), Numbers(random), Numbers(random), Numbers(random) };
            var (left, right, addend) = (
                Vector128.Create([.. numbers.Select(static n => n.Left)]), Vector128.Create([.. numbers.Select(static n => n.Right)]), Vector128.Create([.. numbers.Select(static n => n.Addend)]));
            int[] expected = [.. numbers.Select(static n => BitsOf(MathF.FusedMultiplyAdd(n.Left, n.Right, n.Addend)))];
            others += numbers.Count(static n => BitsOf((float)(((double)n.Left * n.Right) + n.Addend)) != BitsOf(MathF.FusedMultiplyAdd(n.Left, n.Right, n.Addend)));
            Assert.Equal(expected, Ops.VectorMultiplyAdd(left, right, addend).BitsOfAll());
            Assert.Equal(expected, numbers.Select(static n => BitsOf(Ops.MultiplyAddByDoubles(n.Left, n.Right, n.Addend))));
            if (Sse2.IsSupported)
            {
                Assert.Equal(expected, Ops.MultiplyAddByDoubles(left, right, addend).BitsOfAll());
            }
        }

        // (the test has numbers in it that two roundings make something else of)
        Assert.True(others > 1000);
    }

    [Fact]
    public void EveryWidthIsRoundedOnce()
    {
        var random = new Random(20261229);
        for (int round = 0; round < 2_000; round++)
        {
            double[] left = Doubles(), right = Doubles(), addend = Doubles();
            double[] expected = [.. Enumerable.Range(0, 8).Select(i => Math.FusedMultiplyAdd(left[i], right[i], addend[i]))];
            var (a, b, c) = (Vector512.Create(left), Vector512.Create(right), Vector512.Create(addend));
            Assert.Equal(Vector512.Create(expected), Ops.VectorMultiplyAdd(a, b, c));
            Assert.Equal(Vector512.Create(expected).GetLower(), Ops.VectorMultiplyAdd(a.GetLower(), b.GetLower(), c.GetLower()));
            Assert.Equal(Vector512.Create(expected).GetLower().GetLower(), Ops.VectorMultiplyAdd(a.GetLower().GetLower(), b.GetLower().GetLower(), c.GetLower().GetLower()));

            // Factors that are floats: the product and the sum are the same as rounded once
            left = Array.ConvertAll(left, static x => (double)(float)x);
            right = Array.ConvertAll(right, static x => (double)(float)x);
            expected = [.. Enumerable.Range(0, 8).Select(i => Math.FusedMultiplyAdd(left[i], right[i], addend[i]))];
            Assert.Equal(expected, Enumerable.Range(0, 8).Select(i => (left[i] * right[i]) + addend[i]));
            (a, b) = (Vector512.Create(left), Vector512.Create(right));
            Assert.Equal(Vector512.Create(expected), Ops.VectorMultiplyAddOfFloats(a, b, c));
            Assert.Equal(Vector512.Create(expected).GetLower(), Ops.VectorMultiplyAddOfFloats(a.GetLower(), b.GetLower(), c.GetLower()));
            Assert.Equal(Vector512.Create(expected).GetLower().GetLower(), Ops.VectorMultiplyAddOfFloats(a.GetLower().GetLower(), b.GetLower().GetLower(), c.GetLower().GetLower()));
            Assert.Equal(expected[0], Ops.MultiplyAddOfFloatsF64(left[0], right[0], addend[0]));

            float[] x = [.. Enumerable.Range(0, 16).Select(_ => random.NextSingle() - 0.5f)], y = [.. x.Reverse()], z = [.. x.Select(static f => f * f)];
            float[] sums = [.. Enumerable.Range(0, 16).Select(i => MathF.FusedMultiplyAdd(x[i], y[i], z[i]))];
            Assert.Equal(Vector512.Create(sums), Ops.VectorMultiplyAdd(Vector512.Create(x), Vector512.Create(y), Vector512.Create(z)));
            Assert.Equal(Vector256.Create(sums), Ops.VectorMultiplyAdd(Vector256.Create(x), Vector256.Create(y), Vector256.Create(z)));
        }

        double[] Doubles() => [.. Enumerable.Range(0, 8).Select(_ => Math.ScaleB(random.NextDouble() - 0.5, random.Next(-30, 30)))];
    }

    [Fact]
    public void ShortNumbersAreShiftedByProducts()
    {
        Assert.SkipUnless(Ssse3.IsSupported, "for x64 only");
        var random = new Random(20261230);
        foreach (int count in (int[])[.. Enumerable.Range(0, 300), 0x0FFF, 0x1000, 0x7FFF, 0x8000, 0xFFF0, 0xFFFF])
        {
            for (int round = 0; round < 20; round++)
            {
                ushort[] values = [.. Enumerable.Range(0, 8).Select(i => (ushort)(i == 0 ? 0xFFFF : random.Next(1 << 16)))];
                ushort[] counts = [.. Enumerable.Range(0, 8).Select(i => (ushort)(i % 2 == 0 ? count : random.Next(18)))];
                Assert.Equal(
                    Vector128.Create([.. values.Zip(counts, static (value, by) => by < 16 ? (ushort)(value << by) : (ushort)0)]),
                    Ops.ShiftLeftByProducts(Vector128.Create(values), Vector128.Create(counts)));
                Assert.Equal(
                    Vector128.Create([.. values.Zip(counts, static (value, by) => by < 16 ? (ushort)(value >> by) : (ushort)0)]),
                    Ops.ShiftRightByProducts(Vector128.Create(values), Vector128.Create(counts)));
            }
        }
    }
}

file static class Vectors
{
    public static int[] BitsOfAll(this Vector128<float> vector) =>
        [.. Enumerable.Range(0, 4).Select(i => BitConverter.SingleToInt32Bits(float.IsNaN(vector.GetElement(i)) ? float.NaN : vector.GetElement(i)))];
}
