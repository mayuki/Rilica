using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The memory of a program that has one of its own (<see cref="LinearMemory"/>). What the program asks for is in it
/// after what the linker laid out, and it grows as that is asked for: first the room of the break (<c>brk</c>), then
/// the pages (<c>mmap</c>).
/// </summary>
internal sealed class LinearProgramMemory : ProgramMemory
{
    private const long GrowthUnit = 65536;

    /// <summary>
    /// The room the break has to grow in. musl's allocator keeps its records there and asks for pages when there is
    /// no more, as an allocator does where something was mapped after the break.
    /// </summary>
    private const long BreakRoom = 1 << 20;

    private readonly LinearMemory _memory;
    private readonly long _breakStart, _pagesStart;

    /// <summary>
    /// What the program was given that other processes may have as well, by address: whole pages of the system's, which lie
    /// over those of the memory.
    /// </summary>
    /// <param name="start">Where they begin.</param>
    /// <param name="end">Where they end.</param>
    /// <param name="length">How much the program asked for, which may be less.</param>
    /// <param name="isSegment">Whether they are a segment of the system's (<c>shmget</c>).</param>
    private sealed class SharedPages(long start, long end, long length, bool isSegment)
    {
        public long Start => start;
        public long End => end;
        public bool IsSegment => isSegment;

        /// <summary>The ranges that the program has not given back, by address.</summary>
        public List<(long Start, long End)> Mapped { get; } = length == 0 ? [] : [(start, start + length)];
    }

    private readonly List<SharedPages> _shared = [];

    /// <summary>The runs of pages between <see cref="_pagesStart"/> and <see cref="_pagesEnd"/> that are not mapped, by address.</summary>
    private readonly List<(long Start, long End)> _free = [];
    private long _break, _pagesEnd;

    public LinearProgramMemory(LinearMemory memory, long programEnd)
    {
        _memory = memory;
        _breakStart = _break = PageUp(programEnd);
        _pagesStart = _pagesEnd = _breakStart + BreakRoom;
    }

    public override Span<byte> GetSpan(long address, int length) => _memory.GetSpan(address, length);

    public override string ReadCString(long address, int maximumLength) => _memory.ReadCString(address, maximumLength);

    /// <summary>Makes the memory at least as long as an address says; false where it cannot be.</summary>
    private bool GrowTo(long end)
    {
        long missing = end - _memory.Size;
        return missing <= 0 || _memory.Grow((missing + GrowthUnit - 1) / GrowthUnit) >= 0;
    }

    private void Zero(long start, long end)
    {
        while (start < end)
        {
            int length = (int)Math.Min(end - start, 1 << 30);
            _memory.GetSpan(start, length).Clear();
            start += length;
        }
    }

    public override long Break(long address)
    {
        if (address < _breakStart || address > _breakStart + BreakRoom || !GrowTo(address))
        {
            return _break;
        }

        // (what is given up is zero when it is asked for again)
        Zero(address, _break);
        return _break = address;
    }

    public override long? Map(long length) => Take(length, PageSize);

    /// <summary>Gives out zeroed pages that begin at a multiple of a number (a power of two): where, or null when there are none.</summary>
    private long? Take(long length, long alignment)
    {
        if (length > _memory.Maximum)
        {
            return null;
        }

        for (int i = 0; i < _free.Count; i++)
        {
            var (start, end) = _free[i];
            long from = Up(start, alignment);
            if (end - from < length)
            {
                continue;
            }

            _free.RemoveAt(i);
            if (from + length < end)
            {
                _free.Insert(i, (from + length, end));
            }

            if (start < from)
            {
                _free.Insert(i, (start, from));
            }

            Zero(from, from + length);
            return from;
        }

        // (what is after the last page is zero: it never was the program's, or was cleared when it was unmapped)
        long address = Up(_pagesEnd, alignment);
        if (!GrowTo(address + length))
        {
            return null;
        }

        if (_pagesEnd < address)
        {
            _free.Add((_pagesEnd, address));
        }

        _pagesEnd = address + length;
        return address;

        static long Up(long value, long alignment) => (value + alignment - 1) & -alignment;
    }

    /// <summary>
    /// Whether pages of the system's can be put into the memory. (One that is not guarded is a block of .NET's native
    /// memory, which is no matter of pages.)
    /// </summary>
    private bool TakesSystemPages => HostKernel.HasSharedPages && _memory.IsGuarded;

    /// <summary>
    /// The pages are the system's own, in place of those that the memory has there. What the program may do with them is
    /// not asked for: it may do all with all of its memory (<see cref="ProgramMemory.Protect"/>). A segment that is only to
    /// be read cannot be had otherwise, though.
    /// </summary>
    public override long MapShared(long length, int protection, int? segment = null)
    {
        const int ReadWrite = 3;
        if (length > _memory.Maximum || (segment is not null && !TakesSystemPages))
        {
            return -(long)LinuxErrno.NoMemory;
        }

        long page = Environment.SystemPageSize, size = (length + page - 1) & -page;
        if (Take(size, page) is not { } start)
        {
            return -(long)LinuxErrno.NoMemory;
        }

        if (TakesSystemPages)
        {
            long at = _memory.Pointer + start;
            long result = segment is { } number
                ? HostKernel.MapSegment(number, at, readOnly: (protection & 2) == 0)
                : HostKernel.MapShared(at, size, ReadWrite);
            if (result < 0)
            {
                Uncover(new SharedPages(start, start + size, 0, isSegment: false));
                return result;
            }
        }

        _shared.Insert(FirstSharedAfter(start), new SharedPages(start, start + size, length, segment is not null));
        return start;
    }

    /// <summary>
    /// Has the memory's own pages be there again in place of shared ones, which <see cref="_shared"/> does not have any more,
    /// and be given out again. Where the system has none to put there, the others stay noted, and are looked at again when
    /// the program unmaps something there.
    /// </summary>
    private bool Uncover(SharedPages pages)
    {
        if (TakesSystemPages && HostKernel.MapOwn(_memory.Pointer + pages.Start, pages.End - pages.Start) < 0)
        {
            _shared.Insert(FirstSharedAfter(pages.Start), pages);
            return false;
        }

        Free(pages.Start, pages.End);
        return true;
    }

    /// <summary>The first of <see cref="_shared"/> that ends after an address.</summary>
    private int FirstSharedAfter(long address)
    {
        int i = 0;
        while (i < _shared.Count && _shared[i].End <= address)
        {
            i++;
        }

        return i;
    }

    public override bool UnmapSegment(long address)
    {
        if (_shared.Find(pages => pages.Start == address) is not { IsSegment: true } segment)
        {
            return false;
        }

        Unmap(segment.Start, segment.End);
        return true;
    }

    public override bool IsShared(long address)
    {
        int i = FirstSharedAfter(address);
        return i < _shared.Count && _shared[i].Mapped.Exists(range => range.Start <= address && address < range.End);
    }

    public override void Unmap(long start, long end)
    {
        start = Math.Max(start, _pagesStart);
        end = Math.Min(end, _pagesEnd);

        // Shared pages are free when the program has given back all that it was given at once: a page of the system's may be
        // several of the program's, and is one process's or several's as a whole
        for (int i = FirstSharedAfter(start); i < _shared.Count && _shared[i].Start < end;)
        {
            var pages = _shared[i];
            Free(start, pages.Start);
            PageRanges.Remove(pages.Mapped, start, end);
            start = pages.End;
            if (pages.Mapped.Count > 0)
            {
                i++;
                continue;
            }

            _shared.RemoveAt(i);
            i += Uncover(pages) ? 0 : 1;
        }

        Free(start, end);
    }

    /// <summary>Has the pages from one address to before another, which are the memory's own, be given out again.</summary>
    private void Free(long start, long end)
    {
        if (start >= end)
        {
            return;
        }

        int first = 0;
        while (first < _free.Count && _free[first].End < start)
        {
            first++;
        }

        int last = first;
        for (; last < _free.Count && _free[last].Start <= end; last++)
        {
            start = Math.Min(start, _free[last].Start);
            end = Math.Max(end, _free[last].End);
        }

        _free.RemoveRange(first, last - first);
        if (end == _pagesEnd)
        {
            // The last pages: a request of any length begins where they did
            Zero(start, end);
            _pagesEnd = start;
        }
        else
        {
            _free.Insert(first, (start, end));
        }
    }

    public override LinuxErrno Clear(long start, long end)
    {
        if (end > _memory.Size)
        {
            return LinuxErrno.Invalid;
        }

        for (int i = FirstSharedAfter(start); i < _shared.Count && _shared[i].Start < end; i++)
        {
            Zero(start, _shared[i].Start);
            start = _shared[i].End;
        }

        Zero(start, end);
        return LinuxErrno.None;
    }

    /// <summary>The memory itself is its owner's, who has it without the pages of the system's then.</summary>
    public override void Dispose()
    {
        // (not in place of what is there once the memory is no more: its addresses may be others' by now)
        if (TakesSystemPages && _memory.Pointer != 0)
        {
            foreach (var pages in _shared)
            {
                HostKernel.MapOwn(_memory.Pointer + pages.Start, pages.End - pages.Start);
            }
        }

        _shared.Clear();
    }
}
