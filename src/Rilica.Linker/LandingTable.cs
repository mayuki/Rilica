using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// The table by which a language's personality finds what the landing pads of a function take: what a compiler for a machine
/// puts beside a function's code (the "LSDA" of the Itanium C++ ABI, in <c>.gcc_except_table</c>), and what the personalities
/// of C++ and of Rust read.
/// </summary>
/// <remarks>
/// Such a table is about addresses in the code: which calls lead to which pad. There are none here. So a pad has a number,
/// from 1, and the table's own address is given for where the function begins: an exception came out of the call at
/// <c>table + number</c>, and the pad for that is at <c>table + number</c> too.
/// </remarks>
internal sealed class LandingTable(PointerType pointer)
{
    private const byte Omitted = 0xFF, AbsolutePointer = 0x00, UnsignedLeb128 = 0x01;

    private readonly int _size = pointer.Bits / 8;

    // The types that the function's pads ask for, by their numbers from 1. (Null is one too: it stands for any exception)
    private readonly List<Constant> _types = [];

    // The lists of types that a function lets pass (exception specifications), one after the other, each ended by a 0
    private readonly List<byte> _lists = [];

    // What the pads take: for each a chain of records, of a type or a list and of how far the next one is
    private readonly List<byte> _actions = [];
    private readonly List<int> _firstActions = [];

    /// <summary>Whether there is a pad that a personality is asked about.</summary>
    public bool HasPads => _firstActions.Count > 0;

    /// <summary>The number of a type among those of the function, by which a pad is told which one took the exception.</summary>
    public int NumberOf(Constant type)
    {
        int index = _types.FindIndex(known => ReferenceEquals(known, type) || (IsNull(known) && IsNull(type)));
        if (index < 0)
        {
            index = _types.Count;
            _types.Add(type);
        }

        return index + 1;

        static bool IsNull(Constant type) => type is ConstantNull or ConstantZero;
    }

    /// <summary>Adds a landing pad with clauses, and returns its number.</summary>
    public int Add(LandingPadInst pad)
    {
        _firstActions.Add(_actions.Count + 1);
        for (int i = 0; i < pad.Operands.Length; i++)
        {
            WriteSigned(_actions, pad.Operands[i] is { Type: ArrayType passed } list ? AddList((Constant)list, passed) : NumberOf((Constant)pad.Operands[i]));

            // (the next record is behind this byte)
            _actions.Add((byte)(i + 1 < pad.Operands.Length || pad.IsCleanup ? 1 : 0));
        }

        if (pad.IsCleanup)
        {
            _actions.AddRange([0, 0]);
        }

        return _firstActions.Count;
    }

    /// <summary>Adds a list of types that pass, and returns the number that stands for it: where it begins, below zero.</summary>
    private int AddList(Constant list, ArrayType type)
    {
        int number = -(_lists.Count + 1);
        for (int i = 0; i < type.Count; i++)
        {
            WriteUnsigned(_lists, (uint)NumberOf(list is ConstantAggregate { Elements: var types } ? types[i] : new ConstantNull { Type = pointer }));
        }

        _lists.Add(0);
        return number;
    }

    public GlobalVariable Build(string name)
    {
        var calls = new List<byte>();
        for (int i = 0; i < _firstActions.Count; i++)
        {
            // Where the call begins and its length, the pad, and the first of its actions. What is looked for is the
            // address before the one that the exception came out at, since that is behind a call
            WriteUnsigned(calls, (uint)i);
            WriteUnsigned(calls, 1);
            WriteUnsigned(calls, (uint)i + 1);
            WriteUnsigned(calls, (uint)_firstActions[i]);
        }

        var rest = new List<byte> { UnsignedLeb128 };
        WriteUnsigned(rest, (uint)calls.Count);
        rest.AddRange(calls);
        rest.AddRange(_actions);

        // The types are pointers, and lie at addresses for such. How far their end is from the byte after that number is
        // written in four bytes whatever it is, so that the number does not move what it measures
        const int Before = 2 + 4;
        int padding = (_size - (Before + rest.Count) % _size) % _size;
        int distance = rest.Count + padding + _types.Count * _size;
        byte[] head =
        [
            Omitted, AbsolutePointer,
            (byte)(distance | 0x80), (byte)(distance >> 7 | 0x80), (byte)(distance >> 14 | 0x80), (byte)(distance >> 21 & 0x7F),
            .. rest, .. new byte[padding],
        ];

        List<Constant> parts = [BytesOf(head)];
        if (_types.Count > 0)
        {
            // (they are counted back from their end)
            long length = (long)_types.Count * _size;
            parts.Add(new ConstantAggregate
            {
                Type = new ArrayType { Element = pointer, Count = _types.Count, Size = length, StoreSize = length, Align = _size },
                Elements = [.. Enumerable.Reverse(_types)],
            });
        }

        if (_lists.Count > 0)
        {
            parts.Add(BytesOf([.. _lists]));
        }

        var offsets = new long[parts.Count];
        long end = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = end;
            end += parts[i].Type.Size;
        }

        long size = (end + _size - 1) / _size * _size;
        var type = new StructType { Elements = [.. parts.Select(static part => part.Type)], Offsets = offsets, Size = size, StoreSize = size, Align = _size };
        return new GlobalVariable
        {
            Type = pointer,
            Name = name,
            ValueType = type,
            Initializer = new ConstantAggregate { Type = type, Elements = [.. parts] },
            IsConstant = true,
            Align = _size,
            Linkage = Linkage.Private,
        };

        static ConstantBytes BytesOf(byte[] data) => new()
        {
            Type = new ArrayType { Element = BlockWriter.Byte, Count = data.Length, Size = data.Length, StoreSize = data.Length, Align = 1 },
            Data = data,
        };
    }

    private static void WriteUnsigned(List<byte> to, uint value)
    {
        for (; value > 0x7F; value >>= 7)
        {
            to.Add((byte)(value | 0x80));
        }

        to.Add((byte)value);
    }

    private static void WriteSigned(List<byte> to, int value)
    {
        // (the last byte has the sign in its bit 6)
        for (; value is < -0x40 or > 0x3F; value >>= 7)
        {
            to.Add((byte)(value | 0x80));
        }

        to.Add((byte)(value & 0x7F));
    }
}
