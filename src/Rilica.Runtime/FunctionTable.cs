using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// The table a program's function pointers are numbers into. An entry is 16 bytes: the address of the method, the
/// number of its type, which a call through a pointer compares with the type it calls, and another number by which code
/// that was machine code calls it, which knows no types. After the program's own functions there may be entries for
/// callbacks: methods of its caller's, which are given one while the program runs.
/// </summary>
public sealed unsafe class FunctionTable : IDisposable
{
    /// <summary>The size of an entry in bytes, and the shift that multiplies by it.</summary>
    public const int EntrySize = 16, EntryShift = 4;

    /// <summary>The offset of an entry's type within the entry.</summary>
    public const int TypeOffset = 8;

    /// <summary>The offset of the number that machine code calls the entry's function by.</summary>
    public const int ShapeOffset = 12;

    /// <summary>The type of an entry that holds no function.</summary>
    public const int NoType = -1;

    private byte* _entries;

    // The callbacks: an entry that never had one is taken first, and then those that were freed, in the order in which
    // they were, so that a number that is called by mistake after it was freed is of an empty entry for long
    private readonly Lock _lock = new();
    private readonly Queue<int> _freed = [];
    private readonly int _firstCallback;
    private int _nextCallback;

    public FunctionTable(int size)
        : this(size, callbacks: 0)
    {
    }

    /// <param name="functions">The number of entries of the program's own functions, entry 0 included.</param>
    /// <param name="callbacks">The number of entries after them that are for callbacks.</param>
    public FunctionTable(int functions, int callbacks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(functions);
        ArgumentOutOfRangeException.ThrowIfNegative(callbacks);
        int size = checked(functions + callbacks);
        Size = size;
        _firstCallback = _nextCallback = functions;
        _entries = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(size, 1) * EntrySize, EntrySize);
        for (int i = 0; i < size; i++)
        {
            Set(i, 0, NoType);
        }
    }

    public int Size { get; }

    /// <summary>The address of entry 0.</summary>
    public nint Address => (nint)_entries;

    public void Set(int index, nint function, int type) => Set(index, function, type, shape: 0);

    /// <param name="shape">What machine code that calls the function goes by, or 0 where it cannot call it.</param>
    public void Set(int index, nint function, int type, int shape)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Size);
        byte* entry = _entries + ((long)index << EntryShift);
        *(nint*)entry = function;
        *(int*)(entry + TypeOffset) = type;
        *(int*)(entry + ShapeOffset) = shape;

        // (whoever reads the number of an entry that is set while the program runs finds the entry behind it, also on
        // another thread that was given it by a plain store, as it would with a pointer to a function of a native library)
        Volatile.WriteBarrier();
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

    /// <summary>What machine code that calls a pointer goes by: 0 also for a pointer that is no function.</summary>
    public int GetShape(long index) =>
        (ulong)index < (ulong)Size ? *(int*)(_entries + (index << EntryShift) + ShapeOffset) : 0;

    /// <summary>
    /// Gives a method of the program's caller a number that the program calls it by. Several threads may do so at once.
    /// </summary>
    /// <param name="function">The method, by its address (<c>&amp;Method</c>).</param>
    /// <param name="type">The number of its type.</param>
    /// <exception cref="InvalidOperationException">Every entry for callbacks has one.</exception>
    public int AddCallback(nint function, int type)
    {
        ArgumentNullException.ThrowIfNull((void*)function);
        lock (_lock)
        {
            int index = _nextCallback < Size
                ? _nextCallback++
                : _freed.TryDequeue(out int freed)
                    ? freed
                    : throw new InvalidOperationException(
                        $"The program has no room for another callback: all {Size - _firstCallback} are in use. Free those that are not called any more, or compile it with more (rilica compile --callback-slots).");
            Set(index, function, type);
            return index;
        }
    }

    /// <summary>Takes a callback's number back: a call of it is an error until another callback has it. 0 is none.</summary>
    /// <exception cref="ArgumentException">The number is not one of a callback that is there.</exception>
    public void RemoveCallback(long index)
    {
        if (index == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (index < _firstCallback || index >= Size || GetType((int)index) == NoType)
            {
                throw new ArgumentException($"{index} is not the number of a callback, or it was freed already.", nameof(index));
            }

            // (the address stays: a thread that has just seen the type goes there, and not to 0)
            *(int*)(_entries + (index << EntryShift) + TypeOffset) = NoType;
            _freed.Enqueue((int)index);
        }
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
