namespace Rilica.LinuxSyscalls;

/// <summary>Pages of a program that are a file's, or that several processes have: what is done with them the system does.</summary>
/// <remarks>All addresses are the system's, whatever the program knows the pages by.</remarks>
/// <param name="start">Where they begin.</param>
/// <param name="end">Where they end.</param>
/// <param name="protection">What the program asked to do with them.</param>
/// <param name="shared">Whether what is written to them is written to the file, and is there for other processes.</param>
/// <param name="isFile">Whether there is a file behind them.</param>
/// <param name="systemPageSize">The size of the system's pages, or 0 for what it is here.</param>
internal sealed class SystemPages(long start, long end, int protection, bool shared, bool isFile, long systemPageSize = 0)
{
    private const long PageSize = ProgramMemory.PageSize;

    private readonly long _systemPage = systemPageSize > 0 ? systemPageSize : Environment.SystemPageSize;

    /// <summary>What the program may do with each of its pages, once that is not the same for all.</summary>
    private byte[]? _protections;

    public bool IsShared => shared;
    public bool IsFile => isFile;

    /// <summary>
    /// Has the operating system let the program do no more than this with a range of the pages. Where the system's
    /// pages are larger than the program's, one that the range has a part of is for what any of the program's pages
    /// in it is for: less would keep the program from what it may do beside the range.
    /// </summary>
    public long Protect(long from, long to, int asked)
    {
        long systemPage = _systemPage;
        if (systemPage == PageSize)
        {
            return HostKernel.Protect(from, to - from, asked);
        }

        if (_protections is null)
        {
            _protections = new byte[(end - start) / PageSize];
            Array.Fill(_protections, (byte)protection);
        }

        var range = _protections.AsSpan((int)((from - start) / PageSize), (int)((to - from) / PageSize));
        byte[] previous = range.ToArray();
        range.Fill((byte)asked);

        // (all but the first and the last of the system's pages are the range's alone)
        long inner = Math.Min((from + systemPage - 1) / systemPage * systemPage, to), innerEnd = Math.Max(to / systemPage * systemPage, inner);
        long result = 0;
        if (inner > from)
        {
            result = ProtectPage(from / systemPage * systemPage, systemPage);
        }

        if (result >= 0 && innerEnd > inner)
        {
            result = HostKernel.Protect(inner, innerEnd - inner, asked);
        }

        if (result >= 0 && to > innerEnd)
        {
            result = ProtectPage(innerEnd, systemPage);
        }

        if (result < 0)
        {
            previous.CopyTo(range);
        }

        return result;
    }

    /// <summary>Has one page of the system's be for what the program's pages in it are for.</summary>
    private long ProtectPage(long address, long length)
    {
        int all = 0;
        for (long page = Math.Max(address, start); page < Math.Min(address + length, end); page += PageSize)
        {
            all |= _protections![(int)((page - start) / PageSize)];
        }

        return HostKernel.Protect(address, length, all);
    }

    /// <summary>
    /// Has the pages of a range be what the file has once more (<c>MADV_DONTNEED</c>). The system does that for its whole
    /// pages. Where they are larger than the program's, a range that has only a part of one, beside others of the program's,
    /// is refused: they would lose what was written to them.
    /// </summary>
    public long Drop(long from, long to)
    {
        // (beside the first and the last of the program's pages there are none of it)
        long first = from == start ? from / _systemPage * _systemPage : from;
        long last = to == end ? (to + _systemPage - 1) / _systemPage * _systemPage : to;
        return shared || (first | last) % _systemPage == 0 ? HostKernel.DropPages(first, last - first, shared) : -(long)LinuxErrno.Invalid;
    }

    /// <summary>Has what was written to a range of the pages written to where the file is kept, if there is one.</summary>
    /// <param name="flags">Those of <c>msync</c>.</param>
    public long Synchronize(long from, long to, int flags)
    {
        // (from the start of a page of the system's: what is before the range is the same file)
        long before = from % _systemPage;
        return isFile ? HostKernel.Synchronize(from - before, to - from + before, flags) : 0;
    }
}
