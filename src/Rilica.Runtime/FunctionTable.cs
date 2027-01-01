using System.Numerics;
using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// The table a program's function pointers are numbers into. An entry is 16 bytes: the address of the method, the
/// number of its type, which a call through a pointer compares with the type it calls, and another number by which code
/// that was machine code calls it, which knows no types. After the program's own functions there may be entries for
/// callbacks: methods of its caller's, which are given one while the program runs.
/// </summary>
/// <remarks>
/// Where the program's pointers are addresses of the host, a pointer to a function is the address of its entry. The entries are
/// before the program's data then, the first next to it: how far one is from the data does not depend on how many there are.
/// </remarks>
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

    // Entry 0, how far the next is from each, and the memory of the entries where that is not the program's
    private readonly byte* _first;
    private readonly int _step = EntrySize;
    private byte* _entries;

    // The callbacks: an entry that never had one is taken first, and then those that were freed, in the order in which
    // they were, so that a number that is called by mistake after it was freed is of an empty entry for long
    private readonly Lock _lock = new();
    private readonly Queue<int> _freed = [];
    private readonly int _firstCallback;
    private int _nextCallback;

    // The entries of the callbacks that are shared, each where its method and its type lead (a hash table whose free places have 0, which
    // is no callback's entry). It is read without the lock, so that a place is written last and never again
    private int[]? _shared;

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
        _first = _entries = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(size, 1) * EntrySize, EntrySize);
        Clear();
    }

    /// <summary>A table whose entries' addresses are the program's pointers to its functions.</summary>
    /// <param name="data">Where the program's data begins, before which there is room for the entries.</param>
    public FunctionTable(nint data, int functions, int callbacks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(functions);
        ArgumentOutOfRangeException.ThrowIfNegative(callbacks);
        Size = checked(functions + callbacks);
        _firstCallback = _nextCallback = functions;
        _first = (byte*)data - EntrySize;
        _step = -EntrySize;
        Clear();
    }

    private void Clear()
    {
        for (int i = 0; i < Size; i++)
        {
            Set(i, 0, NoType);
        }
    }

    private byte* EntryAt(long index) => _first + (index * _step);

    /// <summary>The number of the entry that a pointer of the program's is of, or -1 for a pointer to nothing of the table.</summary>
    private long NumberOf(long pointer)
    {
        if (_step < 0)
        {
            long distance = (nint)_first - pointer;
            pointer = distance % EntrySize == 0 ? distance / EntrySize : -1;
        }

        return (ulong)pointer < (ulong)Size ? pointer : -1;
    }

    /// <summary>What a pointer of the program's to the function of an entry is.</summary>
    private long PointerTo(int index) => _step < 0 ? (nint)EntryAt(index) : index;

    public int Size { get; }

    /// <summary>The address of entry 0.</summary>
    public nint Address => (nint)_first;

    public void Set(int index, nint function, int type) => Set(index, function, type, shape: 0);

    /// <param name="shape">What machine code that calls the function goes by, or 0 where it cannot call it.</param>
    public void Set(int index, nint function, int type, int shape)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Size);
        byte* entry = EntryAt(index);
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
        return *(nint*)EntryAt(index);
    }

    public int GetType(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Size);
        return *(int*)(EntryAt(index) + TypeOffset);
    }

    /// <summary>What machine code that calls a pointer goes by: 0 also for a pointer that is no function.</summary>
    public int GetShape(long pointer) => NumberOf(pointer) is >= 0 and var index ? *(int*)(EntryAt(index) + ShapeOffset) : 0;

    /// <summary>
    /// Gives a method of the program's caller a pointer that the program calls it by. Several threads may do so at once.
    /// </summary>
    /// <param name="function">The method, by its address (<c>&amp;Method</c>).</param>
    /// <param name="type">The number of its type.</param>
    /// <exception cref="InvalidOperationException">Every entry for callbacks has one.</exception>
    public long CreateCallback(nint function, int type) => PointerTo(AddCallback(function, type));

    /// <summary>The same as the number of the entry.</summary>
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
                        $"The program has no room for another callback: all {Size - _firstCallback} are in use. Free those of Callbacks.Create that are not called any more (those of new(&Method) stay), or compile it with more (rilica compile --callback-slots).");
            Set(index, function, type);
            return index;
        }
    }

    /// <summary>
    /// Gives a method the pointer that it has had before, if there is one for it, so that a pointer can be made wherever one is needed,
    /// and there are never more than methods. It is nobody's to free.
    /// </summary>
    /// <param name="function">The method, or 0, whose pointer is 0.</param>
    /// <param name="type">The number of its type.</param>
    /// <exception cref="InvalidOperationException">Every entry for callbacks has one.</exception>
    public long ShareCallback(nint function, int type)
    {
        if (function == 0)
        {
            return 0;
        }

        if (Volatile.Read(ref _shared) is { } known && FindShared(known, function, type, out _) is > 0 and var index)
        {
            return PointerTo(index);
        }

        lock (_lock)
        {
            // (twice as many places as there can be entries, so that a search always ends at a free one)
            int[] shared = _shared ?? new int[BitOperations.RoundUpToPowerOf2((uint)(Size - _firstCallback + 1) * 2)];
            int entry = FindShared(shared, function, type, out int place);
            if (entry == 0)
            {
                entry = AddCallback(function, type);
                Volatile.Write(ref shared[place], entry);
                Volatile.Write(ref _shared, shared);
            }

            return PointerTo(entry);
        }
    }

    /// <summary>
    /// Takes a pointer of which the program is told that it is one to a function, or does not take it: an address of code of .NET or of a native
    /// library would otherwise be found out where the program calls it, if it does so at all.
    /// </summary>
    /// <param name="pointer">
    /// The pointer, of a function or of a callback that was not freed. It can also be a number that C gives a meaning of its own (<c>(sqlite3_destructor_type)-1</c>): the operating systems have
    /// no memory at the first and the last of all addresses.
    /// </param>
    /// <returns>The same pointer.</returns>
    /// <exception cref="ArgumentException">It is none of the program's.</exception>
    public long CheckPointer(long pointer)
    {
        const int WithoutMemory = 4096;
        return (NumberOf(pointer) is >= 0 and var index && GetType((int)index) != NoType) || pointer is > -WithoutMemory and < WithoutMemory
            ? pointer
            : throw new ArgumentException($"0x{pointer:x} is not the pointer to a function that the library can call: for a method of C#, write new(&Method).", nameof(pointer));
    }

    /// <summary>Finds the entry of a method in <see cref="_shared"/>.</summary>
    /// <param name="place">Where the entry is, or the free place where it would be. Without the lock, another method can have that by now.</param>
    /// <returns>The number of the entry, or 0 if there is none.</returns>
    private int FindShared(int[] shared, nint function, int type, out int place)
    {
        for (place = HashCode.Combine(function, type);; place++)
        {
            place &= shared.Length - 1;
            int index = Volatile.Read(ref shared[place]);
            if (index == 0 || (*(nint*)EntryAt(index) == function && *(int*)(EntryAt(index) + TypeOffset) == type))
            {
                return index;
            }
        }
    }

    /// <summary>Takes a callback's pointer back: a call of it is an error until another callback has it. 0 is none.</summary>
    /// <exception cref="ArgumentException">The pointer is not one to a callback that is there, or others may have it too.</exception>
    public void RemoveCallback(long pointer)
    {
        if (pointer == 0)
        {
            return;
        }

        lock (_lock)
        {
            long index = NumberOf(pointer);
            if (index < _firstCallback || GetType((int)index) == NoType)
            {
                throw new ArgumentException($"{(_step < 0 ? $"0x{pointer:x}" : pointer)} is not the pointer to a callback, or it was freed already.", nameof(pointer));
            }

            if (_shared is { } shared && FindShared(shared, GetFunction((int)index), GetType((int)index), out _) == index)
            {
                throw new ArgumentException("The pointer is shared by all that the same method is given to, and is not freed.", nameof(pointer));
            }

            // (the address stays: a thread that has just seen the type goes there, and not to 0)
            *(int*)(EntryAt(index) + TypeOffset) = NoType;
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
