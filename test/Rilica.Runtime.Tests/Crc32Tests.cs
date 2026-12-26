using System.Runtime.Intrinsics.X86;
using System.Text;

namespace Rilica.Runtime.Tests;

/// <summary>The checksum instructions of AArch64, against the division that they are, a bit at a time.</summary>
public class Crc32Tests
{
    private const uint Ethernet = 0xEDB88320, Castagnoli = 0x82F63B78;

    private static int Expected(int sum, long data, int bytes, uint polynomial)
    {
        uint remainder = (uint)sum;
        for (int i = 0; i < bytes; i++)
        {
            remainder ^= (byte)(data >> (8 * i));
            for (int bit = 0; bit < 8; bit++)
            {
                remainder = (remainder >> 1) ^ ((remainder & 1) != 0 ? polynomial : 0);
            }
        }

        return (int)remainder;
    }

    private static void Check(int sum, long data)
    {
        Assert.Equal(Expected(sum, data, 1, Ethernet), Ops.Crc32B(sum, (int)data));
        Assert.Equal(Expected(sum, data, 2, Ethernet), Ops.Crc32H(sum, (int)data));
        Assert.Equal(Expected(sum, data, 4, Ethernet), Ops.Crc32W(sum, (int)data));
        Assert.Equal(Expected(sum, data, 8, Ethernet), Ops.Crc32X(sum, data));
        Assert.Equal(Expected(sum, data, 1, Castagnoli), Ops.Crc32CB(sum, (int)data));
        Assert.Equal(Expected(sum, data, 2, Castagnoli), Ops.Crc32CH(sum, (int)data));
        Assert.Equal(Expected(sum, data, 4, Castagnoli), Ops.Crc32CW(sum, (int)data));
        Assert.Equal(Expected(sum, data, 8, Castagnoli), Ops.Crc32CX(sum, data));
    }

    [Fact]
    public void AnyDataGivesTheRemainder()
    {
        // (the upper bits of the data are any as well, and the instruction reads none of them)
        var random = new Random(20261226);
        for (int i = 0; i < 100_000; i++)
        {
            Check((int)random.NextInt64(), random.NextInt64(long.MinValue, long.MaxValue));
        }
    }

    [Fact]
    public void EachBitGivesTheRemainder()
    {
        int[] sums = [0, -1, 1, int.MinValue];
        foreach (int sum in sums)
        {
            Check(sum, 0);
            Check(sum, -1);
            for (int bit = 0; bit < 64; bit++)
            {
                Check(sum, 1L << bit);
                Check(1 << bit, sum);
            }
        }
    }

    /// <summary>What does many words at once, or leaves them to the loop, against one after another.</summary>
    [Fact]
    public unsafe void ManyWordsGiveTheRemainderOfEach()
    {
        var random = new Random(20261226);
        byte[] bytes = new byte[8 * 300 + 8];
        random.NextBytes(bytes);
        fixed (byte* start = bytes)
        {
            for (int turns = 0; turns < 300; turns++)
            {
                long count = Ops.Crc32Turns(turns);
                Assert.InRange(count, 0, turns);

                byte* address = start + turns % 8;
                int sum = random.Next(int.MinValue, int.MaxValue), expected = sum;
                for (int i = 0; i < count; i++)
                {
                    expected = Expected(expected, ((long*)address)[i], 8, Ethernet);
                }

                Assert.Equal(expected, Ops.Crc32Words(sum, (nint)address, count));
            }
        }

        Assert.Equal(0, Ops.Crc32Turns(0));
        Assert.Equal(Pclmulqdq.IsSupported ? 298 : 0, Ops.Crc32Turns(299));
    }

    /// <summary>The value that a list of checksums has for each of them.</summary>
    [Fact]
    public void TheDigitsHaveTheChecksumsThatAreKnown()
    {
        byte[] digits = Encoding.ASCII.GetBytes("123456789");
        long word = BitConverter.ToInt64(digits);
        Assert.Equal(0xCBF43926, ~(uint)Ops.Crc32B(Ops.Crc32X(-1, word), '9'));
        Assert.Equal(0xE3069283, ~(uint)Ops.Crc32CB(Ops.Crc32CX(-1, word), '9'));
        Assert.Equal(0xCBF43926, ~(uint)digits.Aggregate(-1, static (sum, b) => Ops.Crc32B(sum, b)));
        Assert.Equal(0xE3069283, ~(uint)digits.Aggregate(-1, static (sum, b) => Ops.Crc32CB(sum, b)));
    }
}
