namespace Rilica.Runtime.Tests;

/// <summary>The conversions, roots and roundings of one floating point number, against those of .NET: to the last bit, and of every kind of number.</summary>
public class ScalarFloatTests
{
    private static IEnumerable<double> Numbers()
    {
        double[] some = [0, double.Epsilon, 1e-320, 2.2250738585072014E-308, 1e-46, 1.5e-45, 1e-39, 0.3, 0.49999999999999994, 0.5, 1, 1.5, 2.5, 1e9 + 0.5, 4503599627370495.5, 3.4028235677973366e38, 1e300, double.PositiveInfinity];
        foreach (double number in some)
        {
            yield return number;
            yield return -number;
        }

        // Not a number, quiet and signaling, with bits of its own
        foreach (ulong bits in (ulong[])[0x7FF8000000000000, 0xFFF8000012345678, 0x7FF0000000000001, 0xFFF4567812345678])
        {
            yield return BitConverter.UInt64BitsToDouble(bits);
        }

        var random = new Random(20270101);
        for (int i = 0; i < 20000; i++)
        {
            yield return i % 2 == 0 ? BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue)) : (random.NextDouble() - 0.5) * Math.Pow(2, random.Next(60));
        }
    }

    private static void IsSame(double expected, double actual) => Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));

    private static void IsSame(float expected, float actual) => Assert.Equal(BitConverter.SingleToInt32Bits(expected), BitConverter.SingleToInt32Bits(actual));

    [Fact]
    public void Conversions()
    {
        foreach (double number in Numbers())
        {
            float single = BitConverter.Int32BitsToSingle((int)(BitConverter.DoubleToInt64Bits(number) >> 29));
            IsSame((float)number, Ops.DoubleToSingle(number));
            IsSame(single, Ops.SingleToDouble(single));
        }
    }

    [Fact]
    public void RootsAndRoundings()
    {
        foreach (double number in Numbers())
        {
            IsSame(Math.Sqrt(number), Ops.SqrtF64(number));
            IsSame(Math.Floor(number), Ops.FloorF64(number));
            IsSame(Math.Ceiling(number), Ops.CeilingF64(number));
            IsSame(Math.Truncate(number), Ops.TruncateF64(number));
            IsSame(Math.Round(number, MidpointRounding.ToEven), Ops.RoundToEvenF64(number));
            foreach (float single in (float[])[(float)number, BitConverter.Int32BitsToSingle((int)(BitConverter.DoubleToInt64Bits(number) >> 29))])
            {
                IsSame(MathF.Sqrt(single), Ops.SqrtF32(single));
                IsSame(MathF.Floor(single), Ops.FloorF32(single));
                IsSame(MathF.Ceiling(single), Ops.CeilingF32(single));
                IsSame(MathF.Truncate(single), Ops.TruncateF32(single));
                IsSame(MathF.Round(single, MidpointRounding.ToEven), Ops.RoundToEvenF32(single));
            }
        }
    }
}
