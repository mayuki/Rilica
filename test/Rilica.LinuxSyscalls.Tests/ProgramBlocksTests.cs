namespace Rilica.LinuxSyscalls.Tests;

/// <summary>The <c>malloc</c> of a program that an application runs (<see cref="ProgramBlocks"/>).</summary>
public sealed unsafe class ProgramBlocksTests : IDisposable
{
    private readonly ProgramBlocks _blocks = new();

    public void Dispose() => _blocks.FreeAll();

    private static Span<byte> At(long block, int size) => new((void*)block, size);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100_000)]
    public void GivesBlocksOfTheSizeThatWasAskedFor(int size)
    {
        long block = _blocks.Allocate(size, isZeroed: false), zeroed = _blocks.Allocate(size, isZeroed: true);
        Assert.True(block != 0 && zeroed != 0 && block != zeroed);
        Assert.Equal((0, 0), (block % 16, zeroed % 16));
        Assert.Equal((size, size), (ProgramBlocks.SizeOf(block), ProgramBlocks.SizeOf(zeroed)));
        Assert.False(At(zeroed, size).ContainsAnyExcept((byte)0));
        At(block, size).Fill(1);
        ProgramBlocks.Free(block);
        ProgramBlocks.Free(zeroed);
        ProgramBlocks.Free(0);
        Assert.Equal(0, ProgramBlocks.SizeOf(0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(4096)]
    public void AlignsABlock(long alignment)
    {
        for (int size = 0; size < 200; size += 7)
        {
            long block = _blocks.AllocateAligned(alignment, size);
            Assert.Equal((0, size), (block % alignment, ProgramBlocks.SizeOf(block)));
            At(block, size).Fill(2);
            if (size % 2 == 0)
            {
                ProgramBlocks.Free(block);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void KeepsWhatIsInABlockThatBecomesAnother(long alignment)
    {
        // (with neighbours before and after it in the list, which are to find it at its new place)
        long before = _blocks.Allocate(1, isZeroed: false), block = _blocks.AllocateAligned(alignment, 1000), after = _blocks.Allocate(1, isZeroed: false);
        At(block, 1000).Fill(7);
        block = _blocks.Reallocate(block, 1_000_000);
        Assert.Equal(1_000_000, ProgramBlocks.SizeOf(block));
        Assert.False(At(block, 1000).ContainsAnyExcept((byte)7));
        block = _blocks.Reallocate(block, 10);
        Assert.False(At(block, 10).ContainsAnyExcept((byte)7));
        ProgramBlocks.Free(before);
        ProgramBlocks.Free(after);
        ProgramBlocks.Free(block);
        Assert.Equal(5, ProgramBlocks.SizeOf(_blocks.Reallocate(0, 5)));
    }

    [Fact]
    public void HasNoBlockOfASizeThatThereIsNot()
    {
        long block = _blocks.Allocate(10, isZeroed: false);
        At(block, 10).Fill(3);
        foreach (long size in (long[])[-1, long.MinValue, long.MaxValue, long.MaxValue - 40, 1L << 61])
        {
            Assert.Equal(0, _blocks.Allocate(size, isZeroed: false));
            Assert.Equal(0, _blocks.Allocate(size, isZeroed: true));
            Assert.Equal(0, _blocks.AllocateAligned(4096, size));
            Assert.Equal(0, _blocks.Reallocate(block, size));
        }

        Assert.Equal(0, _blocks.AllocateAligned(long.MinValue, 1));
        Assert.Equal(10, ProgramBlocks.SizeOf(block));
        Assert.False(At(block, 10).ContainsAnyExcept((byte)3));
        ProgramBlocks.Free(block);
    }

    [Fact]
    public void ServesSeveralThreadsThatFreeTheBlocksOfOneAnother()
    {
        const int Threads = 4, Slots = 64, Turns = 50_000;
        long[] slots = new long[Slots];
        var threads = Enumerable.Range(1, Threads).Select(seed => new Thread(() =>
        {
            var random = new Random(seed);
            for (int i = 0; i < Turns; i++)
            {
                int size = random.Next(1, 300);
                long block = i % 5 == 0 ? _blocks.AllocateAligned(64, size) : _blocks.Allocate(size, isZeroed: false);
                At(block, size).Fill((byte)size);
                long other = Interlocked.Exchange(ref slots[random.Next(Slots)], block);
                if (other != 0)
                {
                    int itsSize = (int)ProgramBlocks.SizeOf(other);
                    if (At(other, itsSize).ContainsAnyExcept((byte)itsSize))
                    {
                        throw new InvalidOperationException("a block was given to two");
                    }

                    ProgramBlocks.Free(i % 3 == 0 ? _blocks.Reallocate(other, 2 * itsSize) : other);
                }
            }
        })).ToList();
        threads.ForEach(static thread => thread.Start());
        threads.ForEach(static thread => thread.Join());
    }

    [Fact]
    public void FreesWhatWasNotFreed()
    {
        // (each time more than a process of a test may keep in all)
        long before = Environment.WorkingSet;
        for (int i = 0; i < 40; i++)
        {
            var blocks = new ProgramBlocks();
            for (int j = 0; j < 4; j++)
            {
                At(j % 2 == 0 ? blocks.Allocate(16 << 20, isZeroed: false) : blocks.AllocateAligned(4096, 16 << 20), 16 << 20).Fill(1);
            }

            blocks.FreeAll();
            blocks.FreeAll();
        }

        Assert.InRange(Environment.WorkingSet - before, long.MinValue, 500 << 20);
    }
}
