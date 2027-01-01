namespace Rilica.Runtime.Tests;

/// <summary>The conversions, roots and roundings of one floating point number, against those of .NET: of every kind of number, to the last bit (of a NaN as well).</summary>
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

    // (code that is not optimized calls the C library, and that of Windows hands a signaling NaN on as it is)
    private static void IsSameButForSignals(double expected, double actual) => IsSame(Quiet(expected), Quiet(actual));

    private static void IsSameButForSignals(float expected, float actual) => IsSame(Quiet(expected), Quiet(actual));

    private static double Quiet(double number) => double.IsNaN(number) ? BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(number) | 1L << 51) : number;

    private static float Quiet(float number) => float.IsNaN(number) ? BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(number) | 1 << 22) : number;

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
            IsSameButForSignals(Math.Sqrt(number), Ops.SqrtF64(number));
            IsSameButForSignals(Math.Floor(number), Ops.FloorF64(number));
            IsSameButForSignals(Math.Ceiling(number), Ops.CeilingF64(number));
            IsSameButForSignals(Math.Truncate(number), Ops.TruncateF64(number));
            IsSameButForSignals(Math.Round(number, MidpointRounding.ToEven), Ops.RoundToEvenF64(number));
            foreach (float single in (float[])[(float)number, BitConverter.Int32BitsToSingle((int)(BitConverter.DoubleToInt64Bits(number) >> 29))])
            {
                IsSameButForSignals(MathF.Sqrt(single), Ops.SqrtF32(single));
                IsSameButForSignals(MathF.Floor(single), Ops.FloorF32(single));
                IsSameButForSignals(MathF.Ceiling(single), Ops.CeilingF32(single));
                IsSameButForSignals(MathF.Truncate(single), Ops.TruncateF32(single));
                IsSameButForSignals(MathF.Round(single, MidpointRounding.ToEven), Ops.RoundToEvenF32(single));
            }
        }
    }
}
