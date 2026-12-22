using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// The table a program's function pointers are numbers into. An entry is 16 bytes: the address of the method, and
/// the number of its type, which a call through a pointer compares with the type it calls.
/// </summary>
public sealed unsafe class FunctionTable : IDisposable
{
    /// <summary>The size of an entry in bytes, and the shift that multiplies by it.</summary>
    public const int EntrySize = 16, EntryShift = 4;

    /// <summary>The offset of an entry's type within the entry.</summary>
    public const int TypeOffset = 8;

    /// <summary>The type of an entry that holds no function.</summary>
    public const int NoType = -1;

    private byte* _entries;

    public FunctionTable(int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        Size = size;
        _entries = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(size, 1) * EntrySize, EntrySize);
        for (int i = 0; i < size; i++)
        {
            Set(i, 0, NoType);
        }
    }

    public int Size { get; }

    /// <summary>The address of entry 0.</summary>
    public nint Address => (nint)_entries;

    public void Set(int index, nint function, int type)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Size);
        byte* entry = _entries + ((long)index << EntryShift);
        *(nint*)entry = function;
        *(int*)(entry + TypeOffset) = type;
    }

    public nint GetFunction(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Size);
        return *(nint*)(_entries + ((long)index << EntryShift));
    }

    public int GetType(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Size);
        return *(int*)(_entries + ((long)index << EntryShift) + TypeOffset);
    }

    public void Dispose()
    {
        if (_entries is not null)
        {
            NativeMemory.AlignedFree(_entries);
            _entries = null;
        }
    }
}
