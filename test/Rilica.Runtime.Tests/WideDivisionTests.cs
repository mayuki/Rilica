using System.Numerics;

namespace Rilica.Runtime.Tests;

public class WideDivisionTests
{
    /// <summary>Numbers where something changes, and numbers of every length at random.</summary>
    private static List<ulong> Numbers(int count)
    {
        List<ulong> numbers = [0, 1, 2, 3, 10, uint.MaxValue - 1, uint.MaxValue, 1UL << 32, (1UL << 32) + 1, 0xFFFF_FFFF_0000_0000, long.MaxValue, 1UL << 63, (1UL << 63) + 1,
            0x8000_0000_FFFF_FFFF, 10_000_000_000_000_000_000, ulong.MaxValue - 1, ulong.MaxValue];
        var random = new Random(293);
        while (numbers.Count < count)
        {
            numbers.Add((ulong)random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64));
        }

        return numbers;
    }

    [Fact]
    public void AQuotientOfOneWordIsRight()
    {
        var numbers = Numbers(120);
        foreach (ulong divisor in numbers)
        {
            foreach (ulong high in numbers.Where(high => high < divisor))
            {
                foreach (ulong low in numbers)
                {
                    var quotient = BigInteger.DivRem(((BigInteger)high << 64) | low, divisor, out var rest);
                    var expected = ((ulong)quotient, (ulong)rest);
                    Assert.Equal(expected, (WideDivision.DivideInSteps(high, low, divisor, out ulong left), left));
                    Assert.Equal(expected, (WideDivision.Divide(high, low, divisor, out left), left));
                    if (divisor >> 63 != 0)
                    {
                        Assert.Equal(expected, (WideDivision.DivideInSteps(high, low, divisor, out left, isNormalized: true), left));
                    }
                }
            }
        }
    }

    /// <summary>A quotient of two words too, and by a divisor of two.</summary>
    [Fact]
    public void NumbersOf128BitsAreDivided()
    {
        var numbers = Numbers(24);
        UInt128[] wide = [.. numbers.SelectMany(high => numbers.Select(low => new UInt128(high, low)))];
        foreach (var left in wide)
        {
            foreach (var right in wide.Where(static right => right != 0))
            {
                var quotient = BigInteger.DivRem(left, right, out var rest);
                Assert.Equal((UInt128)quotient, Ops.Divide128(left, right));
                Assert.Equal((UInt128)rest, Ops.Remainder128(left, right));
            }

            Assert.Throws<DivideByZeroException>(() => Ops.Divide128(left, 0));
            Assert.Throws<DivideByZeroException>(() => Ops.Remainder128(left, 0));
        }
    }
}
