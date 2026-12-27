using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Rilica.Runtime.Tests;

/// <summary>Shifts by a count that has a sign, with every count that a byte can be, against the same done with numbers.</summary>
public class VectorSignedShiftTests
{
    [Fact]
    public void NumbersOf8BitsAreShiftedToBothSides() => Check<byte>();

    [Fact]
    public void NumbersOf16BitsAreShiftedToBothSides() => Check<ushort>();

    [Fact]
    public void NumbersOf32BitsAreShiftedToBothSides() => Check<uint>();

    [Fact]
    public void NumbersOf64BitsAreShiftedToBothSides() => Check<ulong>();

    [Fact]
    public void SignedNumbersOf8BitsAreShiftedToBothSides() => Check<sbyte>();

    [Fact]
    public void SignedNumbersOf16BitsAreShiftedToBothSides() => Check<short>();

    [Fact]
    public void SignedNumbersOf32BitsAreShiftedToBothSides() => Check<int>();

    [Fact]
    public void SignedNumbersOf64BitsAreShiftedToBothSides() => Check<long>();

    private static void Check<T>() where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        var random = new Random(20261227);
        for (int round = 0; round < 16; round++)
        {
            for (int by = sbyte.MinValue; by <= sbyte.MaxValue; by++)
            {
                var value = Any<T>(random);

                // (what is above the lowest byte of a count says nothing)
                var each = CountsOf<T>(random, _ => random.Next(4) == 0 ? random.Next(-128, 128) : random.Next(-8 * Marshal.SizeOf<T>() - 2, 8 * Marshal.SizeOf<T>() + 2));
                var all = Vector128.Create(CountsOf<T>(random, _ => by).ToScalar());
                foreach (bool rounds in (bool[])[false, true])
                {
                    foreach (bool saturates in (bool[])[false, true])
                    {
                        Same(value, each, rounds, saturates, (rounds, saturates) switch
                        {
                            (false, false) => Ops.VectorShiftBySigned(value, each),
                            (true, false) => Ops.VectorShiftBySignedRounded(value, each),
                            (false, true) => Ops.VectorShiftBySignedSaturated(value, each),
                            (true, true) => Ops.VectorShiftBySignedRoundedSaturated(value, each),
                        });
                        Same(value, all, rounds, saturates, (rounds, saturates) switch
                        {
                            (false, false) => Ops.VectorShiftAllBySigned(value, all),
                            (true, false) => Ops.VectorShiftAllBySignedRounded(value, all),
                            (false, true) => Ops.VectorShiftAllBySignedSaturated(value, all),
                            (true, true) => Ops.VectorShiftAllBySignedRoundedSaturated(value, all),
                        });
                    }
                }
            }
        }
    }

    private static void Same<T>(Vector128<T> value, Vector128<T> counts, bool rounds, bool saturates, Vector128<T> result) where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        for (int i = 0; i < Vector128<T>.Count; i++)
        {
            int by = sbyte.CreateTruncating(counts[i]);
            var number = BigInteger.CreateChecked(value[i]);
            var shifted = by >= 0 ? number << by : (number + (rounds ? BigInteger.One << (-by - 1) : 0)) >> -by;
            var expected = saturates ? T.CreateSaturating(shifted) : T.CreateTruncating(shifted);
            Assert.True(expected == result[i], $"{value[i]} by {by}, {(rounds ? "to the nearest" : "down")}{(saturates ? ", saturated" : "")}: {result[i]} and not {expected}");
        }
    }

    private static Vector128<T> CountsOf<T>(Random random, Func<int, int> by) where T : unmanaged, IBinaryInteger<T> => Vector128.Create<T>(
        [.. Enumerable.Range(0, Vector128<T>.Count).Select(i => (T.CreateTruncating(random.NextInt64()) & ~T.CreateTruncating(0xFF)) | T.CreateTruncating(by(i) & 0xFF))]);

    private static Vector128<T> Any<T>(Random random) where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T> => Vector128.Create<T>(
    [
        .. Enumerable.Range(0, Vector128<T>.Count).Select(_ => random.Next(6) switch
        {
            0 => T.MinValue,
            1 => T.MaxValue,
            2 => T.CreateTruncating(random.Next(-2, 3)),
            3 => T.CreateTruncating(random.NextInt64()) >> random.Next(8 * Marshal.SizeOf<T>()),
            _ => T.CreateTruncating(random.NextInt64() ^ (random.NextInt64() << 1)),
        }),
    ]);
}
