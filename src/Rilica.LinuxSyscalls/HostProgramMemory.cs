using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The memory of a program whose pointers are addresses of the host. A pointer points at whatever the process has
/// there, and the pages the program asks for are ones of the operating system's.
/// </summary>
/// <remarks>
/// Whether an address is one that the program may access cannot be told: only an address no process has anything at is
/// refused, a null pointer with an offset among them. With another wrong one a system call reads and writes memory
/// that is not the program's or ends the process, as C code with such a pointer does.
/// </remarks>
internal sealed unsafe class HostProgramMemory : ProgramMemory
{
    /// <summary>An address below this is a null pointer with an offset: a process is given no memory there, and .NET counts on it too.</summary>
    private const long LowestAddress = 65536;

    /// <summary>What one request was given, and what of it the program has not given back.</summary>
    /// <param name="start">Where it begins.</param>
    /// <param name="end">Where it ends.</param>
    /// <param name="pages">What there is to know of the pages where not only the program has them, or a file is behind them.</param>
    /// <param name="before">How much the operating system mapped before it (<see cref="HostKernel.Map"/>).</param>
    private sealed class Mapping(long start, long end, SystemPages? pages = null, long before = 0)
    {
        public long Start => start;
        public long End => end;
        public SystemPages? Pages => pages;

        /// <summary>Whether what is written to the pages is another process's as well, or may be.</summary>
        public bool IsShared { get; init; } = pages is { IsShared: true };

        /// <summary>Whether they are a segment of the system's (<c>shmget</c>).</summary>
        public bool IsSegment { get; init; }

        /// <summary>The ranges that are still the program's, by address.</summary>
        public List<(long Start, long End)> Mapped { get; } = [(start, end)];

        /// <summary>Gives all of it back to the operating system.</summary>
        public void Release()
        {
            if (pages is not null)
            {
                HostKernel.Unmap(start - before, end - start + before);
            }
            else
            {
                VirtualMemory.Release((byte*)start, (nuint)(end - start));
            }
        }
    }

    /// <summary>Pages that are a file's, or that several processes have: what is done with them the system does.</summary>
    /// <param name="start">Where they begin.</param>
    /// <param name="end">Where they end.</param>
    /// <param name="protection">What the program asked to do with them.</param>
    /// <param name="shared">Whether what is written to them is written to the file, and is there for other processes.</param>
    /// <param name="isFile">Whether there is a file behind them.</param>
    private sealed class SystemPages(long start, long end, int protection, bool shared, bool isFile)
    {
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
            long systemPage = Environment.SystemPageSize;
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
    }

    /// <summary>What the program was given and has not given back as a whole, by address.</summary>
    private readonly List<Mapping> _mappings = [];

    private static bool IsAddress(long address) => address >= LowestAddress;

    public override Span<byte> GetSpan(long address, int length)
    {
        if (length < 0 || (length > 0 && !IsAddress(address)))
        {
            throw new TrapException($"an access of {length} bytes at 0x{address:x} is outside the memory of the process");
        }

        return new Span<byte>((void*)address, length);
    }

    /// <summary>
    /// (Looked for only where the system needs it. The pages that another library of the process has mapped are not known
    /// here.)
    /// </summary>
    public override bool MustBeCopied(void* bytes, int length) =>
        HostKernel.HangsOnMappedBuffers && Within((long)bytes, (long)bytes + length).Any(static range => range.Mapping.Pages is { IsFile: true });

    public override string ReadCString(long address, int maximumLength)
    {
        if (!IsAddress(address))
        {
            throw new TrapException($"a string at 0x{address:x} is outside the memory of the process");
        }

        // (found by looking for its end, which reads no page after the one that the end is in)
        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)address);
        return Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, maximumLength)]);
    }

    /// <summary>
    /// There is no break to move. It would be one range of addresses for all that the host answers, and each of several
    /// libraries of one host would take it for its own; an allocator that is refused the break asks for pages.
    /// </summary>
    public override long Break(long address) => 0;

    public override long? Map(long length)
    {
        byte* pages = VirtualMemory.Allocate((nuint)length);
        if (pages is null)
        {
            return null;
        }

        long start = (long)pages;
        _mappings.Insert(FirstAfter(start), new Mapping(start, start + length));
        return start;
    }

    /// <summary>
    /// The pages are the operating system's own, which a process that it makes of this one has too. Where it makes none, they
    /// are as those of <see cref="Map"/>, but for what the program is told of them.
    /// </summary>
    public override long MapShared(long length, int protection, int? segment = null)
    {
        if (!HostKernel.HasSharedPages)
        {
            byte* pages = VirtualMemory.Allocate((nuint)length);
            if (pages is null)
            {
                return -(long)LinuxErrno.NoMemory;
            }

            _mappings.Insert(FirstAfter((long)pages), new Mapping((long)pages, (long)pages + length) { IsShared = true });
            return (long)pages;
        }

        long start = segment is { } number
            ? HostKernel.MapSegment(number, 0, readOnly: (protection & 2) == 0)
            : HostKernel.MapShared(0, length, protection);
        if (start >= 0)
        {
            var pages = new SystemPages(start, start + length, protection, shared: true, isFile: false);
            _mappings.Insert(FirstAfter(start), new Mapping(start, start + length, pages) { IsSegment = segment is not null });
        }

        return start;
    }

    public override bool UnmapSegment(long address)
    {
        int i = FirstAfter(address);
        if (i == _mappings.Count || _mappings[i] is not { IsSegment: true } mapping || mapping.Start != address)
        {
            return false;
        }

        Unmap(mapping.Start, mapping.End);
        return true;
    }

    public override bool IsShared(long address) => Within(address, address + 1).Any(static range => range.Mapping.IsShared);

    /// <summary>
    /// The pages are the operating system's own mapping of the file, so that another process sees at once what the
    /// program writes. An access after the page that the file's end is in ends the process (<c>SIGBUS</c>), until the
    /// file has grown: a program knows how long its file is.
    /// </summary>
    public override long MapFile(SafeFileHandle file, long length, int protection, bool shared, long offset)
    {
        if (!HostKernel.HasMappings)
        {
            return -(long)LinuxErrno.NoDevice;
        }

        long start = HostKernel.Map(file, ref length, protection, shared, offset, out long before);
        if (start < 0)
        {
            return start;
        }

        _mappings.Insert(FirstAfter(start), new Mapping(start, start + length, new SystemPages(start, start + length, protection, shared, isFile: true), before));
        return start;
    }

    /// <summary>The first of <see cref="_mappings"/> that ends after an address.</summary>
    private int FirstAfter(long address)
    {
        int low = 0, high = _mappings.Count;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (_mappings[middle].End <= address)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>
    /// The operating system gets back what it gave for a request once the program has given back all of it. A part stays
    /// unused until then: Windows takes back no part of what it gave, and elsewhere the part need not be whole pages of
    /// the system's, which may be larger than the program's.
    /// </summary>
    public override void Unmap(long start, long end)
    {
        for (int i = FirstAfter(start); i < _mappings.Count && _mappings[i].Start < end;)
        {
            var mapping = _mappings[i];
            PageRanges.Remove(mapping.Mapped, start, end);
            if (mapping.Mapped.Count > 0)
            {
                i++;
                continue;
            }

            _mappings.RemoveAt(i);
            mapping.Release();
        }
    }

    /// <summary>What the program has between two addresses, range by range.</summary>
    private IEnumerable<(Mapping Mapping, long Start, long End)> Within(long start, long end)
    {
        for (int i = FirstAfter(start); i < _mappings.Count && _mappings[i].Start < end; i++)
        {
            foreach (var range in _mappings[i].Mapped)
            {
                if (range.Start < end && range.End > start)
                {
                    yield return (_mappings[i], Math.Max(range.Start, start), Math.Min(range.End, end));
                }
            }
        }
    }

    public override LinuxErrno Clear(long start, long end)
    {
        long cleared = 0;
        foreach (var range in Within(start, end))
        {
            if (range.Mapping.Pages is not { } pages)
            {
                if (!range.Mapping.IsShared)
                {
                    NativeMemory.Clear((void*)range.Start, (nuint)(range.End - range.Start));
                }
            }
            else if (HostKernel.DropPages(range.Start, range.End - range.Start, pages.IsShared) is < 0 and var error)
            {
                return (LinuxErrno)(-error);
            }

            cleared += range.End - range.Start;
        }

        return cleared == end - start ? LinuxErrno.None : LinuxErrno.NoMemory;
    }

    public override LinuxErrno Protect(long start, long end, int protection)
    {
        foreach (var range in Within(start, end))
        {
            if (range.Mapping.Pages?.Protect(range.Start, range.End, protection) is < 0 and var error)
            {
                return (LinuxErrno)(-error);
            }
        }

        return LinuxErrno.None;
    }

    public override LinuxErrno Synchronize(long start, long end, int flags)
    {
        long done = 0;
        foreach (var range in Within(start, end))
        {
            // (from the start of a page of the system's: what is before the range is the same file)
            long before = range.Start % Environment.SystemPageSize;
            if (range.Mapping.Pages is { IsFile: true } && HostKernel.Synchronize(range.Start - before, range.End - range.Start + before, flags) is < 0 and var error)
            {
                return (LinuxErrno)(-error);
            }

            done += range.End - range.Start;
        }

        return done == end - start ? LinuxErrno.None : LinuxErrno.NoMemory;
    }

    /// <summary>Gives the operating system back what the program still has: it is not to run after that.</summary>
    public override void Dispose()
    {
        foreach (var mapping in _mappings)
        {
            mapping.Release();
        }

        _mappings.Clear();
    }
}
