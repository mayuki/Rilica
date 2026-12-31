using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// A program's memory as its system calls see it: what a pointer of the program's points at, and the memory that the
/// program asks for.
/// </summary>
internal abstract class ProgramMemory : IDisposable
{
    public const long PageSize = 4096;

    public static long PageUp(long value) => (value + PageSize - 1) & -PageSize;

    /// <summary>
    /// The pages with which the program may not do all, by address, and what it may: read (1) them or nothing (0). They are
    /// the system's, for which that holds as it does for the program: what the host does there unasked ends the process.
    /// </summary>
    /// <remarks>
    /// Never changed but replaced, since some calls look at the memory while another thread's call changes what there is of
    /// it. Of those that the program has given back a part of, all stay in it that the system still has.
    /// </remarks>
    private volatile (long Start, long End, int Protection)[] _protected = [];

    /// <summary>How much the program's own memory has now, and may have at most, or null for a program that has the process's.</summary>
    public virtual (long Size, long Maximum)? Own => null;

    /// <summary>The bytes a pointer points at. One that points at no memory of the program's is a <see cref="TrapException"/>, as far as that can be told.</summary>
    protected abstract Span<byte> At(long address, int length);

    /// <summary>
    /// The bytes that a pointer points at, for the host to read. One that points at no memory that the program may read is a
    /// <see cref="TrapException"/>, as far as that can be told.
    /// </summary>
    public ReadOnlySpan<byte> GetSpan(long address, int length)
    {
        var bytes = At(address, length);
        CheckProtection(address, length, writes: false);
        return bytes;
    }

    /// <summary>
    /// The bytes that a pointer points at, for the host to write. One that points at no memory that the program may write is
    /// a <see cref="TrapException"/>, as far as that can be told.
    /// </summary>
    public Span<byte> GetWritableSpan(long address, int length)
    {
        var bytes = At(address, length);
        CheckProtection(address, length, writes: true);
        return bytes;
    }

    /// <summary>
    /// Where the bytes are for the system, which may write them while the host does something else. Linux itself says what
    /// the program may not do with them, and does what it may before that.
    /// </summary>
    /// <param name="writes">Whether they are written.</param>
    /// <inheritdoc cref="GetSpan"/>
    public unsafe void* PointerTo(long address, int length, bool writes)
    {
        var bytes = At(address, length);
        if (!OperatingSystem.IsLinux())
        {
            CheckProtection(address, length, writes);
        }

        return Unsafe.AsPointer(ref MemoryMarshal.GetReference(bytes));
    }

    /// <summary>
    /// How many of the bytes that a pointer points at the program may read, or write, from the first on: a call that reads
    /// or writes as many as it can does so with those.
    /// </summary>
    /// <param name="mayBeNone">
    /// Whether the call has done something before that, with which it ends then. If not, a pointer to nothing that the program
    /// may access is a <see cref="TrapException"/>.
    /// </param>
    public int CountAccessible(long address, int length, bool writes, bool mayBeNone)
    {
        int count = (int)Math.Min(length, CountFrom(address));
        if (FindProtected(address, address + count, writes) is { } start)
        {
            count = (int)(Math.Max(start, address) - address);
        }

        return count > 0 || length <= 0 || mayBeNone ? count : throw Refusal(address, length);
    }

    /// <summary>How many bytes the program may have from an address on, as far as that can be told.</summary>
    protected abstract long CountFrom(long address);

    private void CheckProtection(long address, int length, bool writes)
    {
        if (FindProtected(address, address + length, writes) is not null)
        {
            throw Refusal(address, length);
        }
    }

    private static TrapException Refusal(long address, int length) =>
        new($"an access of {length} bytes at 0x{address:x} is not one that the program may do itself");

    /// <summary>Where the first pages between two addresses begin that the program may not read, or write; null where there are none.</summary>
    private long? FindProtected(long start, long end, bool writes)
    {
        foreach (var pages in _protected)
        {
            if (pages.Start < end && pages.End > start && (writes || pages.Protection == 0))
            {
                return pages.Start;
            }
        }

        return null;
    }

    /// <summary>Notes what the program may do with pages of the system's.</summary>
    /// <param name="protection">Reading (1) and writing (2), or both, where the second is both.</param>
    protected void SetProtection(long start, long end, int protection)
    {
        bool isProtected = (protection & 2) == 0;
        var before = _protected;
        if (!isProtected && !before.Any(pages => pages.Start < end && pages.End > start))
        {
            return;
        }

        var after = new List<(long Start, long End, int Protection)>(before.Length + 2);
        foreach (var pages in before)
        {
            if (pages.Start < Math.Min(pages.End, start))
            {
                after.Add(pages with { End = Math.Min(pages.End, start) });
            }

            if (Math.Max(pages.Start, end) < pages.End)
            {
                after.Add(pages with { Start = Math.Max(pages.Start, end) });
            }
        }

        if (isProtected)
        {
            after.Insert(after.FindIndex(pages => pages.Start >= end) is >= 0 and var next ? next : after.Count, (start, end, protection));
        }

        _protected = [.. after];
    }

    /// <summary>
    /// Whether some of these bytes are pages of a file, as far as that is known. (Such a buffer goes to the system as a copy
    /// where it needs that: <see cref="LinuxSyscallHost.CopiesPagesOfFiles"/>.)
    /// </summary>
    public abstract unsafe bool AreOfFile(void* bytes, int length);

    /// <summary>Reads a string that a zero byte ends, as UTF-8, and no more than so many bytes of it.</summary>
    public string ReadCString(long address, int maximumLength)
    {
        if (_protected.Length > 0)
        {
            // (page by page, since the one after the string's end may well be one that the program may not read)
            for (long page = address, limit = address + maximumLength; page < limit;)
            {
                long next = Math.Min((page & -PageSize) + PageSize, limit);
                int length = (int)Math.Min(next - page, CountFrom(page));
                if (length <= 0 || GetSpan(page, length).Contains((byte)0))
                {
                    maximumLength = (int)(next - address);
                    break;
                }

                page = next;
            }
        }

        return ReadString(address, maximumLength);
    }

    /// <inheritdoc cref="ReadCString"/>
    protected abstract string ReadString(long address, int maximumLength);

    /// <summary>Moves the break, and answers where it is: where it was, when it cannot be moved.</summary>
    public abstract long Break(long address);

    /// <summary>Gives the program zeroed pages, and answers where they are, or null when there are none to give.</summary>
    /// <param name="length">How many bytes, a multiple of <see cref="PageSize"/>.</param>
    public abstract long? Map(long length);

    /// <summary>The same for a copy of what is in a file. The program is told that the pages do not become the file's once more (<see cref="Clear"/>).</summary>
    public virtual long? MapCopy(long length) => Map(length);

    /// <summary>
    /// Gives the program pages that a process which it makes has in common with it, where the system has such, and answers
    /// where they are, or an error's number as its negative. They are zero, or those of a segment of the system's.
    /// </summary>
    /// <param name="length">How many bytes, a multiple of <see cref="PageSize"/>.</param>
    /// <param name="protection">Whether the program reads (1) and writes (2) them.</param>
    /// <param name="segment">The number of the segment (<c>shmget</c>), or null for pages that have no other name.</param>
    public abstract long MapShared(long length, int protection, int? segment = null);

    /// <summary>Takes the pages of a segment back by where they begin: false where none do.</summary>
    public abstract bool UnmapSegment(long address);

    /// <summary>Whether other processes may have the page that an address is in as well: one of a file, or from <see cref="MapShared"/>.</summary>
    public abstract bool IsShared(long address);

    /// <summary>
    /// Gives the program pages that are a file's, and answers where they are, or an error's number as its negative.
    /// </summary>
    /// <param name="file">The file, which may be closed after that.</param>
    /// <param name="length">How many bytes, a multiple of <see cref="PageSize"/>: they may go beyond the file's end.</param>
    /// <param name="protection">Whether the program reads (1) and writes (2) them.</param>
    /// <param name="shared">Whether what the program writes is written to the file, or is its own.</param>
    /// <param name="offset">Where in the file they begin, a multiple of <see cref="PageSize"/>.</param>
    public abstract long MapFile(SafeFileHandle file, long length, int protection, bool shared, long offset);

    /// <summary>Takes the pages from one address to before another back. What of them was not given stays as it is.</summary>
    public abstract void Unmap(long start, long end);

    /// <summary>
    /// Makes the pages from one address to before another what they were when they were given: zero, or what the file
    /// has. Those that are shared stay as they are. Says what is wrong where some of them are not the program's.
    /// </summary>
    public abstract LinuxErrno Clear(long start, long end);

    /// <summary>Has what the program may do with the pages of a file from one address to before another change.</summary>
    public abstract LinuxErrno Protect(long start, long end, int protection);

    /// <summary>Has what was written to the pages of a file from one address to before another written to where the file is kept.</summary>
    /// <param name="flags">Those of <c>msync</c>.</param>
    public abstract LinuxErrno Synchronize(long start, long end, int flags);

    /// <summary>Gives the operating system back what the program still has of its own: it is not to run after that.</summary>
    public abstract void Dispose();

    public int ReadInt32(long address) => MemoryMarshal.Read<int>(GetSpan(address, sizeof(int)));

    public long ReadInt64(long address) => MemoryMarshal.Read<long>(GetSpan(address, sizeof(long)));

    public void WriteInt64(long address, long value) => MemoryMarshal.Write(GetWritableSpan(address, sizeof(long)), in value);

    public void Write(long address, ReadOnlySpan<byte> bytes) => bytes.CopyTo(GetWritableSpan(address, bytes.Length));
}
