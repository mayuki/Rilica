using System.Runtime.InteropServices;

namespace Rilica.Runtime.Tests;

public unsafe class OpsTests
{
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
}
