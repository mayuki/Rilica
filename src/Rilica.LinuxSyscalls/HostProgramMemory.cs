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
    /// <param name="isFile">Whether the pages are a file's.</param>
    /// <param name="before">How much the operating system mapped before it: its pages may be larger than the program's.</param>
    private sealed class Mapping(long start, long end, bool isFile = false, long before = 0)
    {
        public long Start => start;
        public long End => end;
        public bool IsFile => isFile;

        /// <summary>The ranges that are still the program's, by address.</summary>
        public List<(long Start, long End)> Mapped { get; } = [(start, end)];

        /// <summary>Gives all of it back to the operating system.</summary>
        public void Release() => VirtualMemory.Release((byte*)(start - before), (nuint)(end - start + before));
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
    /// The pages are the operating system's own mapping of the file, so that another process sees at once what the
    /// program writes. An access after the page that the file's end is in ends the process (<c>SIGBUS</c>), until the
    /// file has grown: a program knows how long its file is.
    /// </summary>
    public override long MapFile(SafeFileHandle file, long length, int protection, bool shared, long offset)
    {
        if (!HostKernel.IsLinux)
        {
            return -(long)LinuxErrno.NoDevice;
        }

        long before = offset % Environment.SystemPageSize;
        long mapped = HostKernel.Map(file, length + before, protection, shared, offset - before);
        if (mapped < 0)
        {
            return mapped;
        }

        long start = mapped + before;
        _mappings.Insert(FirstAfter(start), new Mapping(start, start + length, isFile: true, before));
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
            Remove(mapping.Mapped, start, end);
            if (mapping.Mapped.Count > 0)
            {
                i++;
                continue;
            }

            _mappings.RemoveAt(i);
            mapping.Release();
        }
    }

    private static void Remove(List<(long Start, long End)> ranges, long start, long end)
    {
        for (int i = ranges.Count - 1; i >= 0; i--)
        {
            var range = ranges[i];
            if (range.End <= start || range.Start >= end)
            {
                continue;
            }

            ranges.RemoveAt(i);
            if (range.End > end)
            {
                ranges.Insert(i, (end, range.End));
            }

            if (range.Start < start)
            {
                ranges.Insert(i, (range.Start, start));
            }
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
            if (!range.Mapping.IsFile)
            {
                NativeMemory.Clear((void*)range.Start, (nuint)(range.End - range.Start));
            }
            else if (HostKernel.DropPages(range.Start, range.End - range.Start) is < 0 and var error)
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
            if (range.Mapping.IsFile && HostKernel.Protect(range.Start, range.End - range.Start, protection) is < 0 and var error)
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
            if (range.Mapping.IsFile && HostKernel.Synchronize(range.Start - before, range.End - range.Start + before, flags) is < 0 and var error)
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
