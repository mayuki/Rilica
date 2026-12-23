namespace Rilica.Runtime.Tests;

public class LinearMemoryTests
{
    private const long Page = 65536;

    [Fact]
    public void AMemoryDoesNotGrowUnlessItsHostLetsIt()
    {
        using var memory = LinearMemory.Allocate(4 * Page);
        Assert.Equal(4 * Page, memory.Maximum);

        // Asking for nothing asks how large the memory is
        Assert.Equal(4, memory.Grow(0));
        Assert.Equal(-1, memory.Grow(1));
        Assert.Equal(4 * Page, memory.Size);
    }

    [Fact]
    public void GrowsInPlaceUpToItsMaximum()
    {
        using var memory = LinearMemory.TryAllocateGuarded(4 * Page) ?? throw new InvalidOperationException("no guarded memory on this host");
        nint pointer = memory.Pointer;
        memory.WriteInt32(100, 42);
        Assert.Throws<TrapException>(() => memory.WriteInt32(5 * Page, 1));

        memory.Maximum = 8 * Page;
        Assert.Equal(4, memory.Grow(2));
        Assert.Equal(6 * Page, memory.Size);
        Assert.Equal(pointer, memory.Pointer);
        Assert.Equal(42, memory.ReadInt32(100));

        // What was added is there, and is zero
        Assert.Equal(0, memory.ReadInt64(6 * Page - 8));
        memory.WriteInt32(5 * Page, 7);
        Assert.Equal(7, memory.ReadInt32(5 * Page));

        Assert.Equal(-1, memory.Grow(3));
        Assert.Equal(-1, memory.Grow(-1));
        Assert.Equal(-1, memory.Grow(long.MaxValue >> 8));
        Assert.Equal(6, memory.Grow(2));
        Assert.Equal(8 * Page, memory.Size);
    }

    [Fact]
    public void AMemoryThatIsNotGuardedCannotGrow()
    {
        using var memory = LinearMemory.AllocateUnguarded(2 * Page);
        Assert.Equal(2 * Page, memory.Capacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => memory.Maximum = 3 * Page);
    }

    [Fact]
    public void AGuardedMemoryCanGrowAsFarAsItsAddressesReach()
    {
        using var memory = LinearMemory.TryAllocateGuarded(Page) ?? throw new InvalidOperationException("no guarded memory on this host");
        Assert.Equal(1L << 32, memory.Capacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => memory.Maximum = memory.Capacity + Page);
        Assert.Throws<ArgumentOutOfRangeException>(() => memory.Maximum = 0);
        memory.Maximum = memory.Capacity;
    }
}
