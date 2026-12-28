using Microsoft.Win32.SafeHandles;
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
    private const int ReadWrite = 3;

    /// <summary>
    /// The room the break has to grow in. musl's allocator keeps its records there and asks for pages when there is
    /// no more, as an allocator does where something was mapped after the break.
    /// </summary>
    private const long BreakRoom = 1 << 20;

    private readonly LinearMemory _memory;
    private readonly long _breakStart, _pagesStart;

    /// <summary>
    /// What the program was given at once that is not simply some of the memory: pages of the system's, which lie over those
    /// of the memory, or pages that the program takes for shared.
    /// </summary>
    /// <param name="start">Where they begin, which with the system's is where one of its pages does.</param>
    /// <param name="end">Where they end.</param>
    /// <param name="given">What of them the program was given, which may be less.</param>
    /// <param name="pages">The system's, or null where they are the memory's.</param>
    private sealed class Overlay(long start, long end, (long Start, long End) given, SystemPages? pages)
    {
        public long Start => start;
        public long End => end;
        public SystemPages? Pages => pages;
        public bool IsShared { get; init; } = pages is { IsShared: true };

        /// <summary>Where a segment of the system's (<c>shmget</c>) begins, or null where it is none.</summary>
        public long? Segment { get; init; }

        /// <summary>The ranges that the program has not given back, by address.</summary>
        public List<(long Start, long End)> Mapped { get; } = given.Start < given.End ? [given] : [];
    }

    /// <summary>All of them, by address.</summary>
    private readonly List<Overlay> _overlays = [];

    /// <summary>The runs of pages between <see cref="_pagesStart"/> and <see cref="_pagesEnd"/> that are not mapped, by address.</summary>
    private readonly List<(long Start, long End)> _free = [];
    private long _break, _pagesEnd;

    public LinearProgramMemory(LinearMemory memory, long programEnd)
    {
        _memory = memory;
        _breakStart = _break = PageUp(programEnd);
        _pagesStart = _pagesEnd = _breakStart + BreakRoom;
    }

    protected override Span<byte> At(long address, int length) => _memory.GetSpan(address, length);

    public override (long Size, long Maximum)? Own => (_memory.Size, _memory.Maximum);

    protected override long CountFrom(long address) => address < 0 ? 0 : Math.Max(_memory.Size - address, 0);

    protected override string ReadString(long address, int maximumLength) => _memory.ReadCString(address, maximumLength);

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

    public override unsafe bool AreOfFile(void* bytes, int length)
    {
        long address = (long)bytes - _memory.Pointer;
        return Within(address, address + length).Any(static range => range.Overlay.Pages is { IsFile: true });
    }

    public override long? Map(long length) => Take(length, PageSize);

    /// <summary>Gives out pages that begin at a multiple of a number (a power of two): where, or null when there are none.</summary>
    /// <param name="isCovered">Whether others are put over them. If not, they are zeroed.</param>
    private long? Take(long length, long alignment, bool isCovered = false)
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

            if (!isCovered)
            {
                Zero(from, from + length);
            }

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

    /// <summary>The pages are the system's own, in place of those that the memory has there, where it has such.</summary>
    public override long MapShared(long length, int protection, int? segment = null)
    {
        if (TakesSystemPages)
        {
            return segment is { } number
                ? Cover(length, 0, protection, shared: true, isFile: false, (at, _) => HostKernel.MapSegment(number, at, readOnly: (protection & 2) == 0), isSegment: true)
                : Cover(length, 0, protection, shared: true, isFile: false, (at, size) => HostKernel.MapShared(at, size, protection));
        }

        if (segment is not null || Take(length, PageSize) is not { } start)
        {
            return -(long)LinuxErrno.NoMemory;
        }

        _overlays.Insert(FirstAfter(start), new Overlay(start, start + length, (start, start + length), null) { IsShared = true });
        return start;
    }

    /// <summary>
    /// The pages are the system's own mapping of the file, as they are for a program without a memory of its own
    /// (<see cref="HostProgramMemory.MapFile"/>). Windows puts none of them in place of others.
    /// </summary>
    public override long MapFile(SafeFileHandle file, long length, int protection, bool shared, long offset)
    {
        long before = offset % Environment.SystemPageSize;
        return !TakesSystemPages
            ? -(long)LinuxErrno.NoDevice
            : Cover(length, before, protection, shared, isFile: true, (at, _) => HostKernel.MapAt(at, file, before + length, protection, shared, offset - before));
    }

    /// <summary>Puts pages of the system's in place of some of the memory's: where the program has what it asked for, or an error.</summary>
    /// <param name="before">How much is mapped before that, since the system's pages may be larger than the program's.</param>
    /// <param name="map">Has the system do it at one of its addresses, for so many bytes, and answers what it says.</param>
    private long Cover(long length, long before, int protection, bool shared, bool isFile, Func<long, long, long> map, bool isSegment = false)
    {
        // (the length alone first: the sum of them may be too large for a number)
        long page = Environment.SystemPageSize;
        if (length > _memory.Maximum || Take((before + length + page - 1) & -page, page, isCovered: true) is not { } start)
        {
            return -(long)LinuxErrno.NoMemory;
        }

        long end = start + ((before + length + page - 1) & -page), given = start + before;
        long result = map(_memory.Pointer + start, end - start);
        var pages = new SystemPages(_memory.Pointer + given, _memory.Pointer + given + length, protection, shared, isFile);
        if (result < 0)
        {
            Uncover(new Overlay(start, end, (start, start), pages));
            return result;
        }

        _overlays.Insert(FirstAfter(start), new Overlay(start, end, (given, given + length), pages) { Segment = isSegment ? given : null });
        SetProtection(given, given + length, protection);
        return given;
    }

    /// <summary>
    /// Has the memory's own pages be there again in place of an overlay, which <see cref="_overlays"/> does not have any more,
    /// and be given out again. Where the system has none to put there, the overlay stays noted, and is looked at again when
    /// the program unmaps something there.
    /// </summary>
    private bool Uncover(Overlay overlay)
    {
        if (overlay.Pages is not null && HostKernel.MapOwn(_memory.Pointer + overlay.Start, overlay.End - overlay.Start) < 0)
        {
            _overlays.Insert(FirstAfter(overlay.Start), overlay);
            return false;
        }

        Free(overlay.Start, overlay.End, areZero: overlay.Pages is not null);
        SetProtection(overlay.Start, overlay.End, ReadWrite);
        return true;
    }

    /// <summary>The first of <see cref="_overlays"/> that ends after an address.</summary>
    private int FirstAfter(long address)
    {
        int i = 0;
        while (i < _overlays.Count && _overlays[i].End <= address)
        {
            i++;
        }

        return i;
    }

    /// <summary>What the program has of <see cref="_overlays"/> between two addresses, range by range.</summary>
    private IEnumerable<(Overlay Overlay, long Start, long End)> Within(long start, long end)
    {
        for (int i = FirstAfter(start); i < _overlays.Count && _overlays[i].Start < end; i++)
        {
            foreach (var range in PageRanges.Within(_overlays[i].Mapped, start, end))
            {
                yield return (_overlays[i], range.Start, range.End);
            }
        }
    }

    public override bool UnmapSegment(long address)
    {
        if (_overlays.Find(overlay => overlay.Segment == address) is not { } segment)
        {
            return false;
        }

        Unmap(segment.Start, segment.End);
        return true;
    }

    public override bool IsShared(long address) => Within(address, address + 1).Any(static range => range.Overlay.IsShared);

    public override void Unmap(long start, long end)
    {
        start = Math.Max(start, _pagesStart);
        end = Math.Min(end, _pagesEnd);

        // An overlay is free when the program has given back all that it was given at once: a page of the system's may be
        // several of the program's, and is of one kind as a whole
        for (int i = FirstAfter(start); i < _overlays.Count && _overlays[i].Start < end;)
        {
            var overlay = _overlays[i];
            Free(start, overlay.Start);
            PageRanges.Remove(overlay.Mapped, start, end);
            start = overlay.End;
            if (overlay.Mapped.Count > 0)
            {
                i++;
                continue;
            }

            _overlays.RemoveAt(i);
            i += Uncover(overlay) ? 0 : 1;
        }

        Free(start, end);
    }

    /// <summary>Has the pages from one address to before another, which are the memory's own, be given out again.</summary>
    /// <param name="areZero">Whether there is nothing in them: to write that would have the system find a place for each.</param>
    private void Free(long start, long end, bool areZero = false)
    {
        if (start >= end)
        {
            return;
        }

        var (zeroStart, zeroEnd) = areZero ? (start, end) : (start, start);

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
            Zero(start, zeroStart);
            Zero(zeroEnd, end);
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

        foreach (var range in Within(start, end))
        {
            if (range.Overlay.Pages?.Drop(range.Start + _memory.Pointer, range.End + _memory.Pointer) is < 0 and var error)
            {
                return (LinuxErrno)(-error);
            }
        }

        for (int i = FirstAfter(start); i < _overlays.Count && _overlays[i].Start < end; i++)
        {
            Zero(start, _overlays[i].Start);
            start = _overlays[i].End;
        }

        Zero(start, end);
        return LinuxErrno.None;
    }

    /// <summary>It counts for the system's pages. With what is the memory's own the program may do all.</summary>
    public override LinuxErrno Protect(long start, long end, int protection)
    {
        foreach (var range in Within(start, end))
        {
            if (range.Overlay.Pages is { } pages)
            {
                if (pages.Protect(range.Start + _memory.Pointer, range.End + _memory.Pointer, protection) is < 0 and var error)
                {
                    return (LinuxErrno)(-error);
                }

                SetProtection(range.Start, range.End, protection);
            }
        }

        return HasHoles(start, end) ? LinuxErrno.NoMemory : LinuxErrno.None;
    }

    /// <summary>Whether some of the pages between two addresses are not the program's.</summary>
    private bool HasHoles(long start, long end)
    {
        for (int i = FirstAfter(start); i < _overlays.Count && _overlays[i].Start < end; i++)
        {
            var overlay = _overlays[i];
            if (!PageRanges.Cover(overlay.Mapped, Math.Max(overlay.Start, start), Math.Min(overlay.End, end)))
            {
                return true;
            }
        }

        return end > Math.Max(_pagesEnd, _pagesStart) || PageRanges.Within(_free, start, end).Any();
    }

    public override LinuxErrno Synchronize(long start, long end, int flags)
    {
        foreach (var range in Within(start, end))
        {
            if (range.Overlay.Pages?.Synchronize(range.Start + _memory.Pointer, range.End + _memory.Pointer, flags) is < 0 and var error)
            {
                return (LinuxErrno)(-error);
            }
        }

        return HasHoles(start, end) ? LinuxErrno.NoMemory : LinuxErrno.None;
    }

    /// <summary>The memory itself is its owner's, who has it without the pages of the system's then.</summary>
    public override void Dispose()
    {
        // (not in place of what is there once the memory is no more: its addresses may be others' by now)
        if (_memory.Pointer != 0)
        {
            foreach (var overlay in _overlays.Where(static overlay => overlay.Pages is not null))
            {
                HostKernel.MapOwn(_memory.Pointer + overlay.Start, overlay.End - overlay.Start);
            }
        }

        _overlays.Clear();
    }
}
