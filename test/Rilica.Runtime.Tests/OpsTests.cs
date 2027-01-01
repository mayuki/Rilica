using System.Runtime.InteropServices;

namespace Rilica.Runtime.Tests;

public unsafe class OpsTests
{
    [Fact]
    public void AMemoryIsCheckedAgainstWhatThePointersOfItsProgramReach()
    {
        // A guarded memory can grow as far as its addresses reach, which is 4 GiB for one of 64 KiB
        using var guarded = LinearMemory.TryAllocateGuarded(65536) ?? throw new InvalidOperationException("no guarded memory on this host");
        Ops.CheckMemoryReach(guarded, 1L << 32);
        var error = Assert.Throws<ArgumentException>(() => Ops.CheckMemoryReach(guarded, 1L << 31));
        Assert.Contains("2048 MiB", error.Message);

        // One that is not guarded is as large as it will ever be
        using var unguarded = LinearMemory.AllocateUnguarded(2 << 20);
        Ops.CheckMemoryReach(unguarded, 2 << 20);
        Assert.Throws<ArgumentException>(() => Ops.CheckMemoryReach(unguarded, 1 << 20));
    }

    [Fact]
    public void TheFirstInstanceOfASharedMemoryPutsItsImageThere()
    {
        int* flag = (int*)NativeMemory.AllocZeroed(sizeof(int));
        try
        {
            // The first to ask is told to copy, and says when it has
            Assert.True(Ops.BeginSharedImage((nint)flag));
            Assert.Equal(1, *flag);
            Ops.EndSharedImage((nint)flag);
            Assert.Equal(2, *flag);

            // Whoever asks afterwards finds the image there
            Assert.False(Ops.BeginSharedImage((nint)flag));
            Assert.Equal(2, *flag);
        }
        finally
        {
            NativeMemory.Free(flag);
        }
    }

    [Fact]
    public void AnInstanceThatStartsWhileTheImageIsCopiedWaitsForIt()
    {
        int* flag = (int*)NativeMemory.AllocZeroed(sizeof(int));
        try
        {
            Assert.True(Ops.BeginSharedImage((nint)flag));
            nint address = (nint)flag;
            bool? copies = null;
            var second = new Thread(() => copies = Ops.BeginSharedImage(address));
            second.Start();
            Assert.False(second.Join(TimeSpan.FromMilliseconds(100)));
            Ops.EndSharedImage(address);
            second.Join();
            Assert.False(copies);
        }
        finally
        {
            NativeMemory.Free(flag);
        }
    }

    [Fact]
    public void CopiesASegmentAndTakesNoneForAnEmptyOne()
    {
        byte* memory = (byte*)NativeMemory.AllocZeroed(16);
        try
        {
            Ops.CopySegment([1, 2, 3], (nint)(memory + 4));
            Ops.CopySegment(null, (nint)memory);
            Assert.Equal<byte>([0, 0, 0, 0, 1, 2, 3, 0], new ReadOnlySpan<byte>(memory, 8).ToArray());
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }

    [Fact]
    public void ACopyOrAFillLongerThanTheGuardBehindAMemoryStopsTheProgram()
    {
        byte* memory = (byte*)NativeMemory.AllocZeroed(16);
        try
        {
            // A length that no memory's guard covers is a wild one: nothing is written
            Assert.Throws<TrapException>(() => Ops.MemoryCopy((nint)memory, (nint)memory + 8, (1L << 32) + 1));
            Assert.Throws<TrapException>(() => Ops.MemoryFill((nint)memory, 1, -1));
            Assert.Equal(0, memory[0]);

            Ops.MemoryFill((nint)memory, 7, 4);
            Ops.MemoryCopy((nint)memory + 2, (nint)memory, 4);
            Assert.Equal<byte>([7, 7, 7, 7, 7, 7, 0, 0], new ReadOnlySpan<byte>(memory, 8).ToArray());
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }

    [Fact]
    public unsafe void TakesAsManyOfTheLowestBitsAsANumberSays()
    {
        const int Most = 32;
        uint* masks = stackalloc uint[Most + 1];
        ulong* wideMasks = stackalloc ulong[Most + 1];
        for (int count = 0; count <= Most; count++)
        {
            (masks[count], wideMasks[count]) = ((uint)((1UL << count) - 1), (1UL << count) - 1);
        }

        foreach (long value in (long[])[-1, 0, 0x123456789ABCDEF0, -0x7654321012345678])
        {
            for (int count = 0; count < 64; count++)
            {
                ulong mask = (1UL << count) - 1;
                Assert.Equal((long)((ulong)value & mask), Ops.LowestBits(value, count, (long)mask));
                if (count < 32)
                {
                    Assert.Equal((int)((uint)value & (uint)mask), Ops.LowestBits((int)value, count, (int)mask));
                }

                if (count <= Most)
                {
                    foreach (var (table, size) in ((nint, int)[])[((nint)masks, sizeof(uint)), ((nint)wideMasks, sizeof(ulong))])
                    {
                        Assert.Equal((long)((ulong)value & mask), Ops.LowestBits(value, count, table, size));
                        Assert.Equal((int)((uint)value & (uint)mask), Ops.LowestBits((int)value, count, table, size));
                    }
                }
            }
        }
    }

    [Fact]
    public void RotatesByAnAmountTakenByTheWidth()
    {
        Assert.Equal(0x23456781, Ops.RotateLeft32(0x12345678, 4));
        Assert.Equal(unchecked((int)0x81234567), Ops.RotateRight32(0x12345678, 4));
        Assert.Equal(0x12345678, Ops.RotateLeft32(0x12345678, 0));
        Assert.Equal(0x12345678, Ops.RotateRight32(0x12345678, 32));
        Assert.Equal(0x2468ACF0, Ops.RotateLeft32(0x12345678, 33));
        Assert.Equal(1, Ops.RotateLeft32(int.MinValue, 1));

        Assert.Equal(0x23456789ABCDEF01, Ops.RotateLeft64(0x123456789ABCDEF0, 4));
        Assert.Equal(0x0123456789ABCDEF, Ops.RotateRight64(0x123456789ABCDEF0, 4));
        Assert.Equal(0x123456789ABCDEF0, Ops.RotateLeft64(0x123456789ABCDEF0, 64));
        Assert.Equal(1L, Ops.RotateLeft64(long.MinValue, 65 - 64));
        Assert.Equal(long.MinValue, Ops.RotateRight64(1, 1L << 32 | 1));
    }

    [Fact]
    public void MakesTheDataOfAProgramWithAddressesOfTheHost()
    {
        // Two segments, whose words at 16 and (unaligned) at 27 are addresses, and nothing else is changed
        byte[] first = [.. BitConverter.GetBytes(0x40L), 1, 2, 3, .. BitConverter.GetBytes(-8L)], second = [9];
        byte[] image =
        [
            .. BitConverter.GetBytes(16L), .. BitConverter.GetBytes((long)first.Length), .. first,
            .. BitConverter.GetBytes(199_999L), .. BitConverter.GetBytes(1L), .. second,
        ];
        long[] relocations = [16, 27];
        fixed (byte* p = image)
        fixed (long* r = relocations)
        {
            const int Size = 200_000;
            byte* made = (byte*)Ops.CreateImage((nint)p, image.Length, (nint)r, relocations.Length, Size, 1 << 20);
            Assert.Equal(0, (nint)made % (1 << 20));
            Assert.Equal((long)made + 0x40, *(long*)(made + 16));
            Assert.Equal<byte>([1, 2, 3], new ReadOnlySpan<byte>(made + 24, 3).ToArray());
            Assert.Equal((long)made - 8, BitConverter.ToInt64(new ReadOnlySpan<byte>(made + 27, 8)));
            Assert.Equal(9, made[199_999]);
            Assert.False(new ReadOnlySpan<byte>(made, 16).ContainsAnyExcept((byte)0));
            Assert.False(new ReadOnlySpan<byte>(made + 35, 199_999 - 35).ContainsAnyExcept((byte)0));

            // Each call makes its own, a page's multiple whatever is asked for
            nint other = Ops.CreateImage((nint)p, image.Length, (nint)r, 0, Size, 1);
            Assert.NotEqual((nint)made, other);
            Assert.Equal(0, other % 4096);
            Assert.Equal(0x40, *(long*)(other + 16));

            Assert.Throws<TrapException>(() => MakeSmall(image));
        }

        static void MakeSmall(byte[] image)
        {
            fixed (byte* p = image)
            {
                Ops.CreateImage((nint)p, image.Length, 0, 0, 199_999, 1);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1 << 20)]
    public void AProgramWithoutDataHasAnAddressOfItsOwn(long alignment)
    {
        nint made = Ops.CreateImage(0, 0, 0, 0, 0, alignment), other = Ops.CreateImage(0, 0, 0, 0, 0, alignment);
        Assert.All([made, other], address => Assert.True(address != 0 && address % alignment == 0));
        Assert.NotEqual(made, other);
        Ops.ReleaseImage(made, 0);
        Ops.ReleaseImage(other, 0);
    }

    [Fact]
    public void GivesTheDataOfAProgramBack()
    {
        // In all more than a process has addresses for, if any of it stayed. (Windows takes milliseconds for each, by how large it
        // is, and counts it as memory in use before any of it is touched: so there it is more than a machine has memory for)
        const long Size = 1L << 30;
        int count = OperatingSystem.IsWindows() ? 1000 : 150_000;
        for (int i = 0; i < count; i++)
        {
            byte* made = (byte*)Ops.CreateImage(0, 0, 0, 0, Size, i % 2 == 0 ? 1 : 1 << 20);
            made[Size - 1] = 1;
            Ops.ReleaseImage((nint)made, Size);
        }
    }

    [Fact]
    public void CopiesAndFillsBlocksAtAddressesOfTheHost()
    {
        // Short and past where the first byte is copied before the others, and overlapping either way
        foreach (int length in new[] { 0, 1, 40, 5000, 300_000 })
        {
            byte[] bytes = [.. Enumerable.Range(0, length + 8).Select(static i => (byte)(i * 31))];
            byte[] up = [.. bytes[..3], .. bytes[..length], .. bytes[(length + 3)..]];
            byte[] down = [.. bytes[3..(length + 3)], .. bytes[length..]];
            byte[] filled = [bytes[0], .. Enumerable.Repeat((byte)0xFE, length), .. bytes[(length + 1)..]];
            byte* memory = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
            var span = new Span<byte>(memory, bytes.Length);
            try
            {
                bytes.CopyTo(span);
                Ops.CopyBlock((nint)memory + 3, (nint)memory, length);
                Assert.True(span.SequenceEqual(up));
                bytes.CopyTo(span);
                Ops.CopyBlock((nint)memory, (nint)memory + 3, length);
                Assert.True(span.SequenceEqual(down));
                bytes.CopyTo(span);
                Ops.FillBlock((nint)memory + 1, 0x1FE, length);
                Assert.True(span.SequenceEqual(filled));
            }
            finally
            {
                NativeMemory.Free(memory);
            }
        }
    }

    [Fact]
    public void ComparesBlocksAsMemcmpDoes()
    {
        // At the end of a memory, behind which a byte that is read is a fault. (The runs are at other places of a word.)
        using var memory = LinearMemory.TryAllocateGuarded(65536) ?? throw new InvalidOperationException("no guarded memory on this host");
        byte* end = (byte*)memory.Pointer + 65536, other = end - 20_000;
        foreach (int count in Enumerable.Range(0, 100).Concat([255, 256, 257, 5000]))
        {
            byte* left = end - count, right = other - count;
            for (int i = 0; i < count; i++)
            {
                left[i] = right[i] = (byte)(i * 37);
            }

            Assert.Equal(0, Ops.CompareBlocks((nint)left, (nint)right, count));
            Assert.Equal(0, Ops.MemoryCompare((nint)right, (nint)left, count));
            foreach (int at in count < 100 ? Enumerable.Range(0, count) : [0, 7, 8, 63, count - 9, count - 1])
            {
                // The byte is greater without a sign and less with one, and what comes after it says the other
                (byte byteThere, byte last) = (right[at], right[count - 1]);
                right[count - 1] = (byte)(last - 1);
                (left[at], right[at]) = (0x7F, 0x80);
                Assert.InRange(Ops.CompareBlocks((nint)left, (nint)right, count), int.MinValue, -1);
                Assert.InRange(Ops.MemoryCompare((nint)right, (nint)left, count), 1, int.MaxValue);
                (left[at], right[at]) = (byteThere, byteThere);
                right[count - 1] = last;
            }
        }

        Assert.Throws<TrapException>(() => Ops.MemoryCompare(memory.Pointer, memory.Pointer, (1L << 32) + 1));
    }
}
