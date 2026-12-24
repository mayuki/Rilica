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
}
