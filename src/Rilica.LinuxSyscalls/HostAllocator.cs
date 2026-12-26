using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The memory of a program whose <c>malloc</c> is the host's (<c>eng/musl/src/crt/malloc-host.c</c>): blocks of
/// <see cref="NativeMemory"/>, for any number of threads at once, with no lock of the host's.
/// </summary>
/// <remarks>
/// C has one <c>free</c> for all blocks, and <see cref="NativeMemory"/> one for those that are aligned
/// (<see cref="NativeMemory.AlignedFree"/>) and one for the others. So the aligned ones are written down. Nothing is written
/// into or before a block, which .NET code may give back by itself; and as few blocks as possible are looked up, since
/// few programs align any: an aligned block begins at a multiple of <see cref="LeastAlignment"/>, and until there is a
/// first one, nothing is looked up at all.
/// </remarks>
internal static unsafe class HostAllocator
{
    /// <summary>What an aligned block is aligned to at least. Of the other blocks, which are at multiples of 16, one in four is as well.</summary>
    private const int LeastAlignment = 64;

    /// <summary>
    /// Whether there has been an aligned block. (Not how many there are, which all threads would have to write; and apart
    /// from their table, so that to read it initializes nothing.)
    /// </summary>
    private static bool s_hasAligned;

    private static class Aligned
    {
        /// <summary>The aligned blocks that the programs have not given back, with their sizes.</summary>
        public static readonly ConcurrentDictionary<long, nuint> Blocks = new();
    }

    // (An error is an exception with .NET, and a null pointer for a program)

    public static long Allocate(long size)
    {
        try
        {
            return (long)NativeMemory.Alloc((nuint)size);
        }
        catch (OutOfMemoryException)
        {
            return 0;
        }
    }

    public static long AllocateZeroed(long size)
    {
        try
        {
            return (long)NativeMemory.AllocZeroed((nuint)size);
        }
        catch (OutOfMemoryException)
        {
            return 0;
        }
    }

    public static long AllocateAligned(long alignment, long size)
    {
        try
        {
            long block = (long)NativeMemory.AlignedAlloc((nuint)size, (nuint)Math.Max((ulong)alignment, LeastAlignment));
            Aligned.Blocks[block] = (nuint)size;
            if (!s_hasAligned)
            {
                Volatile.Write(ref s_hasAligned, true);
            }

            return block;
        }
        catch (OutOfMemoryException)
        {
            return 0;
        }
    }

    public static long Reallocate(long block, long size)
    {
        if (MayBeAligned(block) && Aligned.Blocks.TryGetValue(block, out nuint before))
        {
            // What becomes of it need not be aligned (C has it so)
            long moved = Allocate(size);
            if (moved != 0)
            {
                NativeMemory.Copy((void*)block, (void*)moved, nuint.Min(before, (nuint)size));
                Free(block);
            }

            return moved;
        }

        try
        {
            return (long)NativeMemory.Realloc((void*)block, (nuint)size);
        }
        catch (OutOfMemoryException)
        {
            return 0;
        }
    }

    public static void Free(long block)
    {
        // (it is written off before it is free, when another thread may be given the same address)
        if (MayBeAligned(block) && Aligned.Blocks.TryRemove(block, out _))
        {
            NativeMemory.AlignedFree((void*)block);
            return;
        }

        NativeMemory.Free((void*)block);
    }

    private static bool MayBeAligned(long block) => (block & (LeastAlignment - 1)) == 0 && s_hasAligned;
}
