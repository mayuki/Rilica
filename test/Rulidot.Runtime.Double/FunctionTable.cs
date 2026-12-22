using System.Runtime.InteropServices;

namespace Rulidot.Runtime.Execution;

/// <summary>
/// An instance's function table: for each entry a function's entry point and the number of its type, 16 bytes
/// side by side at an address that does not move, which compiled code reads.
/// </summary>
public sealed unsafe class FunctionTable
{
    public const int EntrySize = 1 << EntryShift;
    public const int EntryShift = 4;
    public const int TypeIdOffset = 8;
    public const int NoType = -1;

    private readonly byte* _entries;

    public FunctionTable(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;

        // (never freed: a test's table lives as long as the test's process)
        _entries = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(length, 1) * EntrySize, EntrySize);
        for (int i = 0; i < length; i++)
        {
            Set(i, 0, NoType);
        }
    }

    public int Length { get; }

    public nint Address => (nint)_entries;

    public int TypeId(int index) => *(int*)(At(index) + TypeIdOffset);

    public nint Function(int index) => *(nint*)At(index);

    public void Set(int index, nint function, int typeId)
    {
        byte* entry = At(index);
        *(int*)(entry + TypeIdOffset) = typeId;
        *(nint*)entry = function;
    }

    private byte* At(int index) =>
        (uint)index < (uint)Length ? _entries + ((long)index << EntryShift) : throw new IndexOutOfRangeException($"table index {index} is outside the table's {Length} entries");
}
