using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// The memory a program asks for: the break (brk), and pages of its own (mmap). Both are the program's linear memory
// after what the linker laid out, which grows as they are asked for.
public sealed partial class LinuxSyscallHost
{
    private const long PageSize = 4096, GrowthUnit = 65536;

    /// <summary>
    /// The room the break has to grow in. musl's allocator keeps its records there and asks for pages when there is
    /// no more, as an allocator does where something was mapped after the break.
    /// </summary>
    private const long BreakRoom = 1 << 20;

    private const long MapShared = 1, MapPrivate = 2, MapFixed = 0x10, MapAnonymous = 0x20, MapFixedNoReplace = 0x100000;
    private const long AdviceDontNeed = 4;

    private readonly long _breakStart, _pagesStart;

    /// <summary>The runs of pages between <see cref="_pagesStart"/> and <see cref="_pagesEnd"/> that are not mapped, by address.</summary>
    private readonly List<(long Start, long End)> _free = [];
    private long _break, _pagesEnd;

    private static long PageUp(long value) => (value + PageSize - 1) & -PageSize;

    /// <summary>Makes the memory at least as long as an address says; false where it cannot be.</summary>
    private bool GrowTo(long end)
    {
        long missing = end - _memory.Size;
        return missing <= 0 || _memory.Grow((missing + GrowthUnit - 1) / GrowthUnit) >= 0;
    }

    private void Clear(long start, long end)
    {
        while (start < end)
        {
            int length = (int)Math.Min(end - start, 1 << 30);
            _memory.GetSpan(start, length).Clear();
            start += length;
        }
    }

    /// <summary>Moves the break, and answers where it is: where it was, when it cannot be moved.</summary>
    private long Break(long address)
    {
        if (address < _breakStart || address > _breakStart + BreakRoom || !GrowTo(address))
        {
            return _break;
        }

        // (what is given up is zero when it is asked for again)
        Clear(address, _break);
        return _break = address;
    }

    private long Map(long length, long flags)
    {
        if (length <= 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if ((flags & MapAnonymous) == 0 || (flags & (MapShared | MapPrivate)) != MapPrivate)
        {
            // Memory that is a file's, or another process's too
            return Error(LinuxErrno.NoDevice);
        }

        if ((flags & (MapFixed | MapFixedNoReplace)) != 0)
        {
            return Error(LinuxErrno.NotSupported);
        }

        if (length > _memory.Maximum)
        {
            return Error(LinuxErrno.NoMemory);
        }

        length = PageUp(length);
        for (int i = 0; i < _free.Count; i++)
        {
            var (start, end) = _free[i];
            if (end - start < length)
            {
                continue;
            }

            if (end - start == length)
            {
                _free.RemoveAt(i);
            }
            else
            {
                _free[i] = (start + length, end);
            }

            Clear(start, start + length);
            return start;
        }

        // (what is after the last page is zero: it never was the program's, or was cleared when it was unmapped)
        long address = _pagesEnd;
        if (!GrowTo(address + length))
        {
            return Error(LinuxErrno.NoMemory);
        }

        _pagesEnd = address + length;
        return address;
    }

    private long Unmap(long address, long length)
    {
        if ((address & (PageSize - 1)) != 0 || address < 0 || length <= 0 || length > long.MaxValue - address - PageSize)
        {
            return Error(LinuxErrno.Invalid);
        }

        // (a range may hold pages that are not mapped; what is not this allocator's stays as it is)
        long start = Math.Max(address, _pagesStart), end = Math.Min(PageUp(address + length), _pagesEnd);
        if (start >= end)
        {
            return 0;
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
            Clear(start, end);
            _pagesEnd = start;
        }
        else
        {
            _free.Insert(first, (start, end));
        }

        return 0;
    }

    private long Advise(long address, long length, long advice)
    {
        if (advice == AdviceDontNeed)
        {
            // The one advice that a program sees the effect of: its pages are zero when it reads them again
            if ((address & (PageSize - 1)) != 0 || address < 0 || length < 0 || PageUp(length) > _memory.Size - address)
            {
                return Error(LinuxErrno.Invalid);
            }

            Clear(address, address + PageUp(length));
        }

        return 0;
    }
}
