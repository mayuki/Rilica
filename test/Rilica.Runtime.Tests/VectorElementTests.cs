using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Rilica.Runtime.Tests;

/// <summary>What the runtime does with each element of a vector, against the same done with numbers.</summary>
public class VectorElementTests
{
    [Fact]
    public void EveryElementOf8BitsIsAsANumber() => Check<byte>();

    [Fact]
    public void EveryElementOf16BitsIsAsANumber() => Check<ushort>();

    [Fact]
    public void EveryElementOf32BitsIsAsANumber() => Check<uint>();

    [Fact]
    public void EveryElementOf64BitsIsAsANumber() => Check<ulong>();

    private static void Check<T>() where T : unmanaged, IBinaryInteger<T>
    {
        var random = new Random(20261226);
        for (int round = 0; round < 500; round++)
        {
            var (value, counts) = (Vector<T>(random, isCount: false), Vector<T>(random, isCount: true));
            Check2(value, counts, "left", Ops.VectorShiftLeft, Ops.VectorShiftLeft, Ops.VectorShiftLeft, static (v, by, bits) => by < bits ? v << by : T.Zero);
            Check2(value, counts, "right", Ops.VectorShiftRight, Ops.VectorShiftRight, Ops.VectorShiftRight, static (v, by, bits) => by < bits ? v >>> by : T.Zero);
            Check2(
                value, counts, "right with the sign",
                Ops.VectorShiftRightArithmetic, Ops.VectorShiftRightArithmetic, Ops.VectorShiftRightArithmetic,
                static (v, by, bits) =>
                {
                    bool isNegative = v >>> (bits - 1) != T.Zero;
                    var shifted = by < bits ? v >>> by : T.Zero;
                    return isNegative ? shifted | ~(by < bits ? T.AllBitsSet >>> by : T.Zero) : shifted;
                });
            CheckByOneCount(value, random);
            Check1(value, "bits", Ops.VectorPopCount, Ops.VectorPopCount, Ops.VectorPopCount, T.PopCount);
            Check1(value, "leading", Ops.VectorLeadingZeroCount, Ops.VectorLeadingZeroCount, Ops.VectorLeadingZeroCount, T.LeadingZeroCount);
            Check1(value, "trailing", Ops.VectorTrailingZeroCount, Ops.VectorTrailingZeroCount, Ops.VectorTrailingZeroCount, T.TrailingZeroCount);
        }
    }

    /// <summary>Shifts by a count that is less than the bits, which each element of a vector holds.</summary>
    private static void CheckByOneCount<T>(Vector512<T> value, Random random) where T : unmanaged, IBinaryInteger<T>
    {
        int count = random.Next(8 * Marshal.SizeOf<T>());
        var (counts, negated) = (Vector512.Create(T.CreateTruncating(count)), Vector512.Create(T.CreateTruncating(-count)));
        var (half, quarter) = (negated.GetLower(), negated.GetLower().GetLower());
        Check2(value, counts, "left by one", Ops.VectorShiftLeftByOne, Ops.VectorShiftLeftByOne, Ops.VectorShiftLeftByOne, static (v, by, _) => v << by);
        Check2(
            value, counts, "right by one",
            (v, by) => Ops.VectorShiftRightByOne(v, by, quarter), (v, by) => Ops.VectorShiftRightByOne(v, by, half), (v, by) => Ops.VectorShiftRightByOne(v, by, negated),
            static (v, by, _) => v >>> by);
        Check2(
            value, counts, "right by one with the sign",
            (v, by) => Ops.VectorShiftRightArithmeticByOne(v, by, quarter),
            (v, by) => Ops.VectorShiftRightArithmeticByOne(v, by, half),
            (v, by) => Ops.VectorShiftRightArithmeticByOne(v, by, negated),
            static (v, by, bits) => v >>> (bits - 1) != T.Zero ? ~(~v >>> by) : v >>> by);
    }

    /// <summary>Elements of any value, with few bits, and the ends; as counts, most of them of no more than the bits.</summary>
    private static Vector512<T> Vector<T>(Random random, bool isCount) where T : unmanaged, IBinaryInteger<T>
    {
        Span<T> elements = stackalloc T[Vector512<T>.Count];
        random.NextBytes(MemoryMarshal.AsBytes(elements));
        int bits = 8 * Marshal.SizeOf<T>();
        foreach (ref var element in elements)
        {
            element = random.Next(6) switch
            {
                0 => element,
                1 => T.Zero,
                2 => isCount ? T.CreateTruncating(bits) : T.AllBitsSet,
                3 => isCount ? T.CreateTruncating(bits - 1) : T.One << random.Next(bits),
                _ => isCount ? T.CreateTruncating(random.Next(bits + 2)) : element >>> random.Next(bits),
            };
        }

        return Vector512.Create<T>(elements);
    }

    private static void Check2<T>(
        Vector512<T> value,
        Vector512<T> counts,
        string name,
        Func<Vector128<T>, Vector128<T>, Vector128<T>> of128,
        Func<Vector256<T>, Vector256<T>, Vector256<T>> of256,
        Func<Vector512<T>, Vector512<T>, Vector512<T>> of512,
        Func<T, int, int, T> ofNumber) where T : unmanaged, IBinaryInteger<T>
    {
        int bits = 8 * Marshal.SizeOf<T>();
        T[] expected = [.. Enumerable.Range(0, Vector512<T>.Count).Select(i => ofNumber(value[i], int.CreateSaturating(counts[i]), bits))];
        string given = $"{name}: {value} by {counts}";
        Assert.True(Vector512.Create(expected) == of512(value, counts), given);
        Assert.True(Vector512.Create(expected).GetLower() == of256(value.GetLower(), counts.GetLower()), given);
        Assert.True(Vector512.Create(expected).GetLower().GetLower() == of128(value.GetLower().GetLower(), counts.GetLower().GetLower()), given);
    }

    private static void Check1<T>(
        Vector512<T> value,
        string name,
        Func<Vector128<T>, Vector128<T>> of128,
        Func<Vector256<T>, Vector256<T>> of256,
        Func<Vector512<T>, Vector512<T>> of512,
        Func<T, T> ofNumber) where T : unmanaged, IBinaryInteger<T> =>
        Check2(value, value, name, (v, _) => of128(v), (v, _) => of256(v), (v, _) => of512(v), (v, _, _) => ofNumber(v));
}
