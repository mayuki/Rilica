using System.Runtime.InteropServices;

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

    /// <summary>Reads a string that a zero byte ends, as UTF-8, and no more than so many bytes of it.</summary>
    public abstract string ReadCString(long address, int maximumLength);

    /// <summary>Moves the break, and answers where it is: where it was, when it cannot be moved.</summary>
    public abstract long Break(long address);

    /// <summary>Gives the program zeroed pages, and answers where they are, or null when there are none to give.</summary>
    /// <param name="length">How many bytes, a multiple of <see cref="PageSize"/>.</param>
    public abstract long? Map(long length);

    /// <summary>Takes the pages from one address to before another back. What of them was not given stays as it is.</summary>
    public abstract void Unmap(long start, long end);

    /// <summary>Makes the pages from one address to before another zero; what is wrong where some of them are not the program's.</summary>
    public abstract LinuxErrno Clear(long start, long end);

    public virtual void Dispose()
    {
    }

    public int ReadInt32(long address) => MemoryMarshal.Read<int>(GetSpan(address, sizeof(int)));

    public long ReadInt64(long address) => MemoryMarshal.Read<long>(GetSpan(address, sizeof(long)));

    public void WriteInt64(long address, long value) => MemoryMarshal.Write(GetSpan(address, sizeof(long)), in value);

    public void Write(long address, ReadOnlySpan<byte> bytes) => bytes.CopyTo(GetSpan(address, bytes.Length));
}
