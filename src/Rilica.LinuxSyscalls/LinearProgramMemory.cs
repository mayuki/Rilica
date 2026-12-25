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

    public override long? Map(long length)
    {
        if (length > _memory.Maximum)
        {
            return null;
        }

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

            Zero(start, start + length);
            return start;
        }

        // (what is after the last page is zero: it never was the program's, or was cleared when it was unmapped)
        long address = _pagesEnd;
        if (!GrowTo(address + length))
        {
            return null;
        }

        _pagesEnd = address + length;
        return address;
    }

    public override void Unmap(long start, long end)
    {
        start = Math.Max(start, _pagesStart);
        end = Math.Min(end, _pagesEnd);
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

        Zero(start, end);
        return LinuxErrno.None;
    }
}
