using System.Runtime.InteropServices;
using System.Text;

namespace Rilica.Runtime;

/// <summary>
/// The memory of a compiled program: one run of bytes that the program's pointers are offsets into. Generated code
/// reaches a byte as <c>Pointer + (address &amp; AddressMask) + displacement</c> and checks nothing.
/// </summary>
/// <remarks>
/// A guarded memory reserves the address space that such an access can reach: a power of two that holds the memory,
/// and 4 GiB after it for the displacement. Only the memory itself is committed, so an access outside it faults
/// instead of reaching anything else of the process. An unguarded memory has no mask and no reservation: a wild
/// pointer of the program then reads and writes the host's memory.
/// <para>
/// A guarded memory can grow where it is, since the address space is its own already: a program asks for more
/// (<c>memory.grow</c>, which a C library's allocator is built on) and gets it up to <see cref="Maximum"/>, which is
/// the memory's size until the host says more. A kernel is given all of its memory at once and manages it itself.
/// </para>
/// </remarks>
public sealed unsafe class LinearMemory : IDisposable
{
    private const ulong GuardSize = 1UL << 32;

    private const int PageShift = 16;

    private readonly Lock _growing = new();
    private byte* _pointer;
    private readonly nuint _reserved;
    private long _size, _maximum;

    private LinearMemory(byte* pointer, long size, long mask, nuint reserved)
    {
        _pointer = pointer;
        _reserved = reserved;
        _size = _maximum = size;
        AddressMask = mask;
    }

    /// <summary>The address of the memory's first byte in the host.</summary>
    public nint Pointer => (nint)_pointer;

    /// <summary>The size of the memory in bytes.</summary>
    public long Size => Volatile.Read(ref _size);

    /// <summary>The most bytes the memory can be made to have: what its addresses reach if it is guarded, and its size if not.</summary>
    public long Capacity => _reserved != 0 ? AddressMask + 1 : Size;

    /// <summary>
    /// The size up to which the program may grow the memory. It is the memory's size, so that nothing grows, until
    /// the host sets it; it cannot be more than <see cref="Capacity"/>.
    /// </summary>
    public long Maximum
    {
        get => Volatile.Read(ref _maximum);
        set
        {
            lock (_growing)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(value, _size);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Capacity);
                Volatile.Write(ref _maximum, value);
            }
        }
    }

    /// <summary>The mask generated code applies to an address before it adds the memory's address to it.</summary>
    public long AddressMask { get; }

    /// <summary>True when an access outside the memory faults instead of reaching the host's memory.</summary>
    public bool IsGuarded => _reserved != 0;

    /// <summary>Allocates a zeroed memory, guarded where the platform can reserve address space for it.</summary>
    public static LinearMemory Allocate(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return TryAllocateGuarded(size) ?? AllocateUnguarded(size);
    }

    /// <summary>Allocates a zeroed memory that is not guarded.</summary>
    public static LinearMemory AllocateUnguarded(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return new LinearMemory((byte*)NativeMemory.AllocZeroed((nuint)size), size, -1, 0);
    }

    /// <summary>Allocates a guarded memory, or returns null where the address space cannot be reserved.</summary>
    public static LinearMemory? TryAllocateGuarded(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        ulong span = Math.Max(System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)size), 1UL << 32);
        nuint reservation = checked((nuint)(span + GuardSize + 65536));
        nuint committed = (nuint)(((ulong)size + 65535) & ~65535UL);

        byte* pointer = VirtualMemory.Reserve(reservation);
        if (pointer is null)
        {
            return null;
        }

        if (!VirtualMemory.Commit(pointer, committed))
        {
            VirtualMemory.Release(pointer, reservation);
            return null;
        }

        return new LinearMemory(pointer, size, (long)(span - 1), reservation);
    }

    /// <summary>
    /// Adds pages of 64 KiB, zeroed, after the memory's last (WebAssembly's <c>memory.grow</c>). Returns the size
    /// before in pages, or -1 where the memory may not or cannot grow by so much. The memory stays where it is.
    /// </summary>
    public long Grow(long pages)
    {
        lock (_growing)
        {
            ObjectDisposedException.ThrowIf(_pointer is null, this);
            long previous = _size >> PageShift;
            if (pages == 0)
            {
                return previous;
            }

            if (pages < 0 || pages > (_maximum - _size) >> PageShift)
            {
                return -1;
            }

            // (only what is new: a host may have put pages of its own over some of what is there, which are for reading)
            long size = _size + (pages << PageShift), before = (_size + 65535) & ~65535L, after = (size + 65535) & ~65535L;
            if (after > before && !VirtualMemory.Commit(_pointer + before, (nuint)(after - before)))
            {
                return -1;
            }

            Volatile.Write(ref _size, size);
            return previous;
        }
    }

    /// <summary>The bytes of a range of the memory, checked against its size.</summary>
    public Span<byte> GetSpan(long address, int length)
    {
        ObjectDisposedException.ThrowIf(_pointer is null, this);
        if (address < 0 || length < 0 || address > Size - length)
        {
            throw new TrapException($"an access of {length} bytes at 0x{address:x} is outside the memory of 0x{Size:x} bytes");
        }

        return new Span<byte>(_pointer + address, length);
    }

    public int ReadInt32(long address) => MemoryMarshal.Read<int>(GetSpan(address, 4));

    public long ReadInt64(long address) => MemoryMarshal.Read<long>(GetSpan(address, 8));

    public void WriteInt32(long address, int value) => MemoryMarshal.Write(GetSpan(address, 4), in value);

    public void WriteInt64(long address, long value) => MemoryMarshal.Write(GetSpan(address, 8), in value);

    public void Write(long address, ReadOnlySpan<byte> bytes) => bytes.CopyTo(GetSpan(address, bytes.Length));

    /// <summary>Reads a string that a zero byte ends, as UTF-8.</summary>
    public string ReadCString(long address, int maximumLength = 1 << 20)
    {
        long available = Math.Min(maximumLength, Size - address);
        if (address < 0 || available <= 0)
        {
            throw new TrapException($"a string at 0x{address:x} is outside the memory");
        }

        var bytes = new ReadOnlySpan<byte>(_pointer + address, (int)available);
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    public void Dispose()
    {
        if (_pointer is null)
        {
            return;
        }

        if (_reserved != 0)
        {
            VirtualMemory.Release(_pointer, _reserved);
        }
        else
        {
            NativeMemory.Free(_pointer);
        }

        _pointer = null;
    }
}
