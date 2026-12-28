using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The memory of a program whose <c>malloc</c> is the host's (<c>eng/musl/src/host</c>): blocks of
/// <see cref="NativeMemory"/>, for any number of threads at once, with no lock of the host's.
/// </summary>
/// <remarks>
/// C has one <c>free</c> for all blocks, and <see cref="NativeMemory"/> one for those that are aligned
/// (<see cref="NativeMemory.AlignedFree"/>) and one for the others. So the aligned ones are written down. Nothing is written
/// into or before a block, which .NET code may give back by itself; and as few blocks as possible are looked up, since
/// few programs align any: an aligned block begins at a multiple of <see cref="LeastAlignment"/>, and until there is a
/// first one, nothing is looked up at all. A program that aligns a few (Rust's runtime does) has them counted by some bits
/// of their addresses, so that of the many others hardly one is looked up.
/// </remarks>
internal static unsafe class HostAllocator
{
    /// <summary>What an aligned block is aligned to at least. Of the other blocks, which are at multiples of 16, one in four is as well.</summary>
    private const int LeastAlignment = 64;

    // (apart from the counts, so that to read those initializes nothing)
    private static class Aligned
    {
        /// <summary>The aligned blocks that the programs have not given back, with their sizes.</summary>
        public static readonly ConcurrentDictionary<long, nuint> Blocks = new();
    }

    /// <summary>How many of the aligned blocks there are at addresses with the same bits: where there are none, a block is no aligned one.</summary>
    [InlineArray(Length)]
    private struct Counts
    {
        public const int Length = 1024;

        private int _first;

        /// <summary>The place of an address.</summary>
        public static int Of(long block) => (int)(((ulong)block / LeastAlignment * 0x9E37_79B9) >> 16) & (Length - 1);
    }

    private static Counts s_counts;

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

            // (whoever gives the block back has it from this thread, and so sees that it is counted)
            Interlocked.Increment(ref s_counts[Counts.Of(block)]);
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
            Interlocked.Decrement(ref s_counts[Counts.Of(block)]);
            NativeMemory.AlignedFree((void*)block);
            return;
        }

        NativeMemory.Free((void*)block);
    }

    /// <summary>
    /// How many bytes of a block are the program's: what it asked for where that is written down, and what the C library
    /// says of the others.
    /// </summary>
    /// <remarks>
    /// <para>Linux's function reads a few words beside the block. A program that keeps count of its memory (QuickJS) asks at each malloc and
    /// free, and to tell the garbage collector each time that this thread is away takes longer than the answer. Windows' and macOS' may
    /// wait for a lock of the heap, and a thread that is not away must not: the collector would wait for it.</para>
    /// <para>So there are two calls, and they are in methods of their own. The JIT prepares the frame of a method for a call that tells the
    /// collector when the method is entered, whether the call is made or not.</para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The C library has no function that says it.</exception>
    public static long UsableSizeOf(long block) => OperatingSystem.IsLinux() ? UsableSizeOnLinux(block) : UsableSizeElsewhere(block);

    private static long UsableSizeOnLinux(long block)
    {
        if (MayBeAligned(block) && Aligned.Blocks.TryGetValue(block, out nuint size))
        {
            return (long)size;
        }

        nint usableSize = SystemAllocator.UsableSize;
        return usableSize != 0 ? (long)((delegate* unmanaged[Cdecl, SuppressGCTransition]<void*, nuint>)usableSize)((void*)block) : throw NoUsableSize();
    }

    private static long UsableSizeElsewhere(long block)
    {
        if (MayBeAligned(block) && Aligned.Blocks.TryGetValue(block, out nuint size))
        {
            return (long)size;
        }

        nint usableSize = SystemAllocator.UsableSize;
        return usableSize != 0 ? (long)((delegate* unmanaged[Cdecl]<void*, nuint>)usableSize)((void*)block) : throw NoUsableSize();
    }

    private static NotSupportedException NoUsableSize() => new(
        "The program calls malloc_usable_size, and there is no such function in this system's C library, whose malloc gives .NET its memory: link the program with malloc-musl.o (musl's own malloc), or have it not ask.");

    /// <summary>
    /// The allocator that <see cref="NativeMemory"/> takes its memory from, which .NET has no other question for. It is the
    /// <c>malloc</c> of the C library: on Windows that of <c>ucrtbase.dll</c>, elsewhere the one that a library of .NET's
    /// is bound to when it is loaded (and that library asks the same functions, to make an aligned block larger).
    /// </summary>
    private static class SystemAllocator
    {
        /// <summary>The address of the function that says how large a block is, or 0 where there is none.</summary>
        public static readonly nint UsableSize = Find();

        private static nint Find()
        {
            if (OperatingSystem.IsWindows())
            {
                return NativeLibrary.TryLoad("ucrtbase.dll", typeof(HostAllocator).Assembly, DllImportSearchPath.System32, out nint library) &&
                    NativeLibrary.TryGetExport(library, "_msize", out nint size) ? size : 0;
            }

            // Not of the C library by its name, but of the process: another allocator may be in the place of the library's
            // own (LD_PRELOAD), and .NET has its memory from that then
            string name = OperatingSystem.IsMacOS() ? "malloc_size" : "malloc_usable_size";
            return NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), name, out nint found) ? found : 0;
        }
    }

    // (each free asks this, and a program that keeps count of its memory at each malloc too. By itself the JIT leaves it a call)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MayBeAligned(long block) => (block & (LeastAlignment - 1)) == 0 && s_counts[Counts.Of(block)] != 0;
}
