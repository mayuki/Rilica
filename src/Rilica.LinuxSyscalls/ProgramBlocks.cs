using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The <c>malloc</c> of a program that an application runs inside of its own process: blocks of <see cref="NativeMemory"/>, each
/// of which is in a list, so that those can be freed at the end which the program has left to its process to free.
/// </summary>
/// <remarks>
/// The lists cost 13 ns for a <c>malloc</c> and its <c>free</c>, measured on x64 beside 20 ns without them. What they need is
/// before each block, where the allocator of the system has its own notes: a program that writes past the end of a block destroys
/// those as well, as it does natively.
/// </remarks>
internal sealed unsafe class ProgramBlocks
{
    /// <summary>What is before each block. Its size is a multiple of 16, as the addresses of blocks are.</summary>
    private struct Header
    {
        public Header* Previous, Next;

        /// <summary>What the program asked for.</summary>
        public long Size;

        /// <summary>
        /// The list that the block is in, and in its lowest bit whether the header is not at the beginning of what the system gave: the
        /// block is aligned to more than 16 bytes then, and that beginning is written before the header.
        /// </summary>
        public nint List;
    }

    /// <summary>A list of blocks and its lock, apart from the next ones for the caches of several processors.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct BlockList
    {
        [FieldOffset(0)]
        public Header* First;

        [FieldOffset(8)]
        public int IsTaken;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Take()
        {
            if (Interlocked.CompareExchange(ref IsTaken, 1, 0) != 0)
            {
                Wait();
            }
        }

        // (what is done with it is a few writes: a lock of .NET's costs more than those)
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Wait()
        {
            var spin = new SpinWait();
            do
            {
                spin.SpinOnce();
            }
            while (Volatile.Read(ref IsTaken) != 0 || Interlocked.CompareExchange(ref IsTaken, 1, 0) != 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Leave() => Volatile.Write(ref IsTaken, 0);
    }

    /// <summary>How many lists there are, so that threads seldom wait for one another: a power of two.</summary>
    private const int ListCount = 16;

    /// <summary>The alignment that all blocks have, and what is before an aligned one: its header, and where the whole of it begins.</summary>
    private const long LeastAlignment = 16;
    private static readonly long s_beforeAligned = sizeof(Header) + LeastAlignment;

    /// <summary>More than any program gets, so that no sum of a size and what is added to it overflows.</summary>
    private const long LargestSize = 1L << 62;

    private BlockList* _lists;

    public ProgramBlocks()
    {
        nuint size = (nuint)(ListCount * sizeof(BlockList));
        _lists = (BlockList*)NativeMemory.AlignedAlloc(size, (nuint)sizeof(BlockList));
        NativeMemory.Clear(_lists, size);
    }

    /// <summary>A block of so many bytes, or 0 where there is no memory.</summary>
    public long Allocate(long size, bool isZeroed)
    {
        void* whole = AskSystem(size, sizeof(Header), isZeroed);
        return whole is null ? 0 : Add((Header*)whole, size, ListOfThread());
    }

    /// <summary>A block at a multiple of a power of two.</summary>
    public long AllocateAligned(long alignment, long size)
    {
        if (alignment is >= 0 and <= LeastAlignment)
        {
            return Allocate(size, isZeroed: false);
        }

        void* whole = alignment is < 0 or > LargestSize ? null : AskSystem(size, alignment + s_beforeAligned, isZeroed: false);
        if (whole is null)
        {
            return 0;
        }

        var header = (Header*)(((long)whole + s_beforeAligned + alignment - 1) & -alignment) - 1;
        ((void**)header)[-1] = whole;
        return Add(header, size, ListOfThread() | 1);
    }

    /// <summary>A block with what was in another one, which is given back; or 0, and the other one is as it was.</summary>
    public long Reallocate(long block, long size)
    {
        if (block == 0)
        {
            return Allocate(size, isZeroed: false);
        }

        var header = (Header*)block - 1;
        if ((header->List & 1) != 0)
        {
            // What becomes of it need not be aligned (C has it so)
            long copy = Allocate(size, isZeroed: false);
            if (copy != 0)
            {
                NativeMemory.Copy((void*)block, (void*)copy, (nuint)Math.Min(header->Size, size));
                Free(block);
            }

            return copy;
        }

        // (it is in no list while the system moves it, for its neighbours write into it)
        Remove(header);
        var moved = (Header*)AskSystem(size, sizeof(Header), isZeroed: false, header);
        if (moved is null)
        {
            Add(header, header->Size, header->List);
            return 0;
        }

        return Add(moved, size, moved->List);
    }

    /// <summary>Takes a block back that any of the others gave, of whichever run of a program.</summary>
    public static void Free(long block)
    {
        if (block != 0)
        {
            var header = (Header*)block - 1;
            Remove(header);
            NativeMemory.Free(WholeOf(header));
        }
    }

    /// <summary>How many bytes of a block are the program's.</summary>
    public static long SizeOf(long block) => block == 0 ? 0 : ((Header*)block - 1)->Size;

    /// <summary>Takes back all that the program has not freed. It allocates nothing after that.</summary>
    public void FreeAll()
    {
        for (int i = 0; _lists is not null && i < ListCount; i++)
        {
            for (var header = _lists[i].First; header is not null;)
            {
                var next = header->Next;
                NativeMemory.Free(WholeOf(header));
                header = next;
            }
        }

        NativeMemory.AlignedFree(_lists);
        _lists = null;
    }

    private static void* WholeOf(Header* header) => (header->List & 1) != 0 ? ((void**)header)[-1] : header;

    // (an error is an exception with .NET, and a null pointer for a program, which may ask for any size)
    private static void* AskSystem(long size, long more, bool isZeroed, void* before = null)
    {
        if (size is < 0 or > LargestSize)
        {
            return null;
        }

        nuint all = (nuint)(size + more);
        try
        {
            return before is not null ? NativeMemory.Realloc(before, all) : isZeroed ? NativeMemory.AllocZeroed(all) : NativeMemory.Alloc(all);
        }
        catch (OutOfMemoryException)
        {
            return null;
        }
    }

    private nint ListOfThread() => (nint)(_lists + (Environment.CurrentManagedThreadId & (ListCount - 1)));

    private static long Add(Header* header, long size, nint list)
    {
        var to = (BlockList*)(list & ~1);
        header->Previous = null;
        (header->Size, header->List) = (size, list);
        to->Take();
        var next = to->First;
        header->Next = next;
        if (next is not null)
        {
            next->Previous = header;
        }

        to->First = header;
        to->Leave();
        return (long)(header + 1);
    }

    private static void Remove(Header* header)
    {
        var from = (BlockList*)(header->List & ~1);
        from->Take();
        Header* previous = header->Previous, next = header->Next;
        if (previous is not null)
        {
            previous->Next = next;
        }
        else
        {
            from->First = next;
        }

        if (next is not null)
        {
            next->Previous = previous;
        }

        from->Leave();
    }
}
