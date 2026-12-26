using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Rilica.Runtime.Tests;

/// <summary>
/// The conversions of numbers of 16 bits: each number by itself and in vectors of each width, against the software's, which
/// takes any format, and for what is no number against what AArch64's <c>fcvt</c> makes of it.
/// </summary>
public class HalfTests
{
    [Fact]
    public void EveryHalfIsTheFloatThatItIs()
    {
        for (int first = 0; first < 1 << 16; first += Vector512<uint>.Count)
        {
            var halves = Vector512.Create((uint)first) + Vector512<uint>.Indices;

            // (the bits above the number are any)
            var dirty = Vector512.Create(0xABCD0000) | halves;
            AssertSame(halves, SingleOf, Ops.HalvesToSingles(halves).AsUInt32(), "512");
            AssertSame(halves, SingleOf, Vector512.Create(Ops.HalvesToSingles(halves.GetLower()), Ops.HalvesToSingles(halves.GetUpper())).AsUInt32(), "256");
            AssertSame(
                halves,
                SingleOf,
                Vector512.Create(
                    Vector256.Create(Ops.HalvesToSingles(halves.GetLower().GetLower()), Ops.HalvesToSingles(halves.GetLower().GetUpper())),
                    Vector256.Create(Ops.HalvesToSingles(halves.GetUpper().GetLower()), Ops.HalvesToSingles(halves.GetUpper().GetUpper()))).AsUInt32(),
                "128");
            AssertSame(halves, SingleOf, Each(dirty, static bits => BitConverter.SingleToUInt32Bits(Ops.HalfToSingle((int)bits))), "one");
        }
    }

    [Fact]
    public void AFloatIsTheNearestHalf()
    {
        // Each half, the middle of it and the next one, and the floats next to both; those with one bit; and any
        var singles = new List<uint>();
        for (uint half = 0; half <= 0x7C00; half++)
        {
            uint at = SingleOf(half), next = SingleOf(Math.Min(half + 1, 0x7C00)), middle = at + ((next - at) / 2);
            singles.AddRange([at - 1, at, at + 1, middle - 1, middle, middle + 1]);
        }

        for (int bit = 0; bit < 32; bit++)
        {
            singles.AddRange([1u << bit, 0x7F800000 | (1u << bit), 0x3F800000 | (1u << bit), (1u << bit) - 1]);
        }

        var random = new Random(20261226);
        for (int i = 0; i < 200_000; i++)
        {
            singles.Add((uint)random.NextInt64());
        }

        singles.AddRange(singles.ToArray().Select(static bits => bits ^ 0x80000000));
        singles.AddRange(new uint[Vector512<uint>.Count - (singles.Count % Vector512<uint>.Count)]);
        for (int first = 0; first < singles.Count; first += Vector512<uint>.Count)
        {
            var bits = Vector512.Create(CollectionsMarshal.AsSpan(singles)[first..]);
            var values = bits.AsSingle();
            AssertSame(bits, HalfOf, Ops.SinglesToHalves(values), "512");
            AssertSame(bits, HalfOf, Vector512.Create(Ops.SinglesToHalves(values.GetLower()), Ops.SinglesToHalves(values.GetUpper())), "256");
            AssertSame(
                bits,
                HalfOf,
                Vector512.Create(
                    Vector256.Create(Ops.SinglesToHalves(values.GetLower().GetLower()), Ops.SinglesToHalves(values.GetLower().GetUpper())),
                    Vector256.Create(Ops.SinglesToHalves(values.GetUpper().GetLower()), Ops.SinglesToHalves(values.GetUpper().GetUpper()))),
                "128");
            AssertSame(bits, HalfOf, Each(bits, static each => (uint)Ops.SingleToHalf(BitConverter.UInt32BitsToSingle(each))), "one");
        }
    }

    /// <summary>A double and a number of 128 bits are rounded once: the float nearest to them can be the middle of two halves.</summary>
    [Fact]
    public void ADoubleIsTheNearestHalf()
    {
        for (uint half = 0; half < 0x7C00; half++)
        {
            double at = BitConverter.UInt32BitsToSingle(SingleOf(half)), next = half == 0x7BFF ? 65536 : BitConverter.UInt32BitsToSingle(SingleOf(half + 1));
            double middle = (at + next) / 2;
            foreach (double value in (double[])[at, middle, Math.BitIncrement(middle), Math.BitDecrement(middle), Math.BitIncrement(at)])
            {
                uint expected = (uint)SoftFloat.Convert(BitConverter.DoubleToUInt64Bits(value), BinaryFormat.Double, BinaryFormat.Half);
                Assert.Equal(expected, (uint)Ops.DoubleToHalf(value));
                Assert.Equal(expected | 0x8000, (uint)Ops.DoubleToHalf(-value));
                Assert.Equal(expected, (uint)Ops.F128ToHalf(Ops.F64ToF128(value)));
            }
        }

        // What is no number keeps its first digits, and is a quiet one
        Assert.Equal(0x7E01, Ops.DoubleToHalf(BitConverter.UInt64BitsToDouble(0x7FF0040000000001)));
        Assert.Equal(0xFF55, Ops.DoubleToHalf(BitConverter.UInt64BitsToDouble(0xFFFD540000000000)));
    }

    [Theory]
    [InlineData(0x7D00, 1)]
    [InlineData(0x7E00, 2)]
    [InlineData(0xFC00, 4)]
    [InlineData(0xBC00, 8)]
    [InlineData(0x8001, 16)]
    [InlineData(0x8000, 32)]
    [InlineData(0x0000, 64)]
    [InlineData(0x03FF, 128)]
    [InlineData(0x0400, 256)]
    [InlineData(0x7C00, 512)]
    public void AHalfIsOfOneKind(int half, int kind)
    {
        Assert.Equal(1, Ops.IsClassF16(half | 0x5A0000, kind));
        Assert.Equal(0, Ops.IsClassF16(half | 0x5A0000, 1023 & ~kind));
    }

    /// <summary>The bits of the float that a half is.</summary>
    private static uint SingleOf(uint half) => (half & 0x7FFF) > 0x7C00
        ? ((half & 0x8000) << 16) | 0x7FC00000 | ((half & 0x3FF) << 13)
        : (uint)SoftFloat.Convert(half, BinaryFormat.Half, BinaryFormat.Single);

    /// <summary>The bits of the half that is nearest to a float.</summary>
    private static uint HalfOf(uint single) => (single & 0x7FFFFFFF) > 0x7F800000
        ? ((single >> 16) & 0x8000) | 0x7E00 | ((single >> 13) & 0x3FF)
        : (uint)SoftFloat.Convert(single, BinaryFormat.Single, BinaryFormat.Half);

    private static Vector512<uint> Each(Vector512<uint> values, Func<uint, uint> function)
    {
        for (int i = 0; i < Vector512<uint>.Count; i++)
        {
            values = values.WithElement(i, function(values[i]));
        }

        return values;
    }

    private static void AssertSame(Vector512<uint> of, Func<uint, uint> expected, Vector512<uint> actual, string width)
    {
        for (int i = 0; i < Vector512<uint>.Count; i++)
        {
            uint right = expected(of[i]);
            if (actual[i] != right)
            {
                Assert.Fail($"0x{of[i]:X} is 0x{right:X}, and by {width} 0x{actual[i]:X}");
            }
        }
    }
}
