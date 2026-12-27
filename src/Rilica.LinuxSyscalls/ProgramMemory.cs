using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
    /// The bytes a pointer points at. One that points at no memory of the program's is a
    /// <see cref="Runtime.TrapException"/>, as far as that can be told.
    /// </summary>
    public abstract Span<byte> GetSpan(long address, int length);

    /// <summary>Where the bytes are for the system, which may write them while the host does something else.</summary>
    /// <inheritdoc cref="GetSpan"/>
    public unsafe void* PointerTo(long address, int length) => Unsafe.AsPointer(ref MemoryMarshal.GetReference(GetSpan(address, length)));

    /// <summary>
    /// Whether a file is not to be read into these bytes, or written from them, by the operating system itself: another
    /// buffer goes between.
    /// </summary>
    public virtual unsafe bool MustBeCopied(void* bytes, int length) => false;

    /// <summary>Reads a string that a zero byte ends, as UTF-8, and no more than so many bytes of it.</summary>
    public abstract string ReadCString(long address, int maximumLength);

    /// <summary>Moves the break, and answers where it is: where it was, when it cannot be moved.</summary>
    public abstract long Break(long address);

    /// <summary>Gives the program zeroed pages, and answers where they are, or null when there are none to give.</summary>
    /// <param name="length">How many bytes, a multiple of <see cref="PageSize"/>.</param>
    public abstract long? Map(long length);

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
    /// Gives the program pages that are a file's, and answers where they are, or an error's number as its negative. A
    /// memory that a file cannot be mapped into has none.
    /// </summary>
    /// <param name="file">The file, which may be closed after that.</param>
    /// <param name="length">How many bytes, a multiple of <see cref="PageSize"/>: they may go beyond the file's end.</param>
    /// <param name="protection">Whether the program reads (1) and writes (2) them.</param>
    /// <param name="shared">Whether what the program writes is written to the file, or is its own.</param>
    /// <param name="offset">Where in the file they begin, a multiple of <see cref="PageSize"/>.</param>
    public virtual long MapFile(SafeFileHandle file, long length, int protection, bool shared, long offset) => -(long)LinuxErrno.NoDevice;

    /// <summary>Takes the pages from one address to before another back. What of them was not given stays as it is.</summary>
    public abstract void Unmap(long start, long end);

    /// <summary>
    /// Makes the pages from one address to before another what they were when they were given: zero, or what the file
    /// has. Those that are shared stay as they are. Says what is wrong where some of them are not the program's.
    /// </summary>
    public abstract LinuxErrno Clear(long start, long end);

    /// <summary>Has what the program may do with the pages of a file from one address to before another change.</summary>
    public virtual LinuxErrno Protect(long start, long end, int protection) => LinuxErrno.None;

    /// <summary>Has what was written to the pages of a file from one address to before another written to where the file is kept.</summary>
    /// <param name="flags">Those of <c>msync</c>.</param>
    public virtual LinuxErrno Synchronize(long start, long end, int flags) => LinuxErrno.None;

    public virtual void Dispose()
    {
    }

    public int ReadInt32(long address) => MemoryMarshal.Read<int>(GetSpan(address, sizeof(int)));

    public long ReadInt64(long address) => MemoryMarshal.Read<long>(GetSpan(address, sizeof(long)));

    public void WriteInt64(long address, long value) => MemoryMarshal.Write(GetSpan(address, sizeof(long)), in value);

    public void Write(long address, ReadOnlySpan<byte> bytes) => bytes.CopyTo(GetSpan(address, bytes.Length));
}
