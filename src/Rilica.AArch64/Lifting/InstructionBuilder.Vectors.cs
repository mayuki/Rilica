using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <remarks>
/// <para>
/// Vectors are written as clang writes them for <c>arm_neon.h</c>, since that is what the compiler knows: the halves of a
/// vector are shuffles, an element for all is one that is put in and shuffled, and one of 64 bits is a vector of half the
/// elements, not one of 128 bits.
/// </para>
/// <para>
/// A constant vector is a <see cref="ConstantZero"/> or a <see cref="ConstantBytes"/>, never one given by its elements.
/// </para>
/// </remarks>
internal sealed partial class InstructionBuilder
{
    // ---- Constant vectors ----

    public static IR.Constant Zero(IRType type) => type switch
    {
        IntType => Constant(type, 0),
        FloatType number => PointOf(number, 0)!,
        _ => new ConstantZero { Type = type },
    };

    /// <summary>A vector that has a number in each of its elements.</summary>
    public static IR.Constant Repeated(VectorType type, UInt128 element)
    {
        var bytes = new byte[type.Size];
        int size = (int)type.Element.Size;
        Span<byte> number = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(number, element);
        for (int at = 0; at < bytes.Length; at += size)
        {
            number[..size].CopyTo(bytes.AsSpan(at));
        }

        return OfBytes(type, bytes);
    }

    public static IR.Constant OfBytes(VectorType type, byte[] bytes) =>
        bytes.AsSpan().ContainsAnyExcept((byte)0) ? new ConstantBytes { Type = type, Data = bytes } : Zero(type);

    /// <summary>A number in the type's form: of a vector, in each element.</summary>
    private static IR.Constant NumberFor(IRType type, UInt128 number) => type is VectorType vector ? Repeated(vector, number) : Constant(type, number);

    /// <summary>The bytes of a constant whose bits are known, or null.</summary>
    private static byte[]? BytesOf(Value value)
    {
        switch (value)
        {
            case ConstantZero:
                return new byte[value.Type.Size];
            case ConstantBytes bytes:
                return bytes.Data;
            case ConstantInt or ConstantFloat:
            {
                var result = new byte[16];
                BinaryPrimitives.WriteUInt128LittleEndian(result, value is ConstantInt number ? number.Value : BitsOf((ConstantFloat)value));
                return result[..(int)value.Type.Size];
            }

            default:
                return null;
        }
    }

    /// <summary>What is computed bit by bit of two constants, or null where the bits of one are not known.</summary>
    private static IR.Constant? Known(Value left, Value right, Func<UInt128, UInt128, UInt128> compute)
    {
        if (AreConstants(left, right, out var one, out var other))
        {
            return Constant(left.Type, compute(one.Value, other.Value));
        }

        if (left.Type is not VectorType type || BytesOf(left) is not { } first || BytesOf(right) is not { } second)
        {
            return null;
        }

        var result = new byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(result, compute(NumberIn(first), NumberIn(second)));
        return OfBytes(type, result[..first.Length]);
    }

    // ---- The same bits as something else ----

    /// <summary>The same bits as another type of the size. What is taken for several things one after another is one step.</summary>
    public Value Reinterpret(Value value, IRType type)
    {
        value = Origin(value);
        return IRTypes.AreSame(value.Type, type) ? value : value switch
        {
            ConstantUndef => Undefined(type),
            _ when BytesOf(value) is { } bytes && type is VectorType vector => OfBytes(vector, bytes),
            _ when BytesOf(value) is { } bytes && ScalarOf(type, bytes) is { } scalar => scalar,
            _ => Append(Opcode.BitCast, type, value),
        };
    }

    /// <summary>A number of a type that has the bits, or null where it cannot be a constant.</summary>
    private static IR.Constant? ScalarOf(IRType type, ReadOnlySpan<byte> bytes) => type switch
    {
        IntType => Constant(type, NumberIn(bytes)),
        FloatType number => PointOf(number, NumberIn(bytes)),
        _ => null,
    };

    /// <summary>The value that others are only the same bits of.</summary>
    public static Value Origin(Value value)
    {
        while (value is Instruction { Op: Opcode.BitCast, Operands: [var before] })
        {
            value = before;
        }

        return value;
    }

    private static UInt128 NumberIn(ReadOnlySpan<byte> bytes)
    {
        Span<byte> all = stackalloc byte[16];
        all.Clear();
        bytes.CopyTo(all);
        return BinaryPrimitives.ReadUInt128LittleEndian(all);
    }

    // ---- Elements ----

    /// <summary>Elements of two vectors of one type, by their numbers, in which the second's follow those of the first.</summary>
    /// <param name="second">Null where nothing is taken of a second.</param>
    public Value Shuffle(Value first, Value? second, int[] mask)
    {
        var vector = (VectorType)first.Type;
        bool isInOrder = mask.Length == vector.Count;
        for (int i = 0; i < mask.Length && isInOrder; i++)
        {
            isInOrder = mask[i] == i;
        }

        if (isInOrder)
        {
            return first;
        }

        var type = IRTypes.Vector(vector.Element, mask.Length);
        second ??= Undefined(vector);
        if (first is ConstantUndef && second is ConstantUndef)
        {
            return Undefined(type);
        }

        if (BytesOf(first) is { } one && (second is ConstantUndef ? new byte[one.Length] : BytesOf(second)) is { } other)
        {
            int size = (int)vector.Element.Size;
            byte[] all = [.. one, .. other];
            return OfBytes(type, [.. mask.SelectMany(place => all[(place * size)..((place + 1) * size)])]);
        }

        return Append(new ShuffleVectorInst { Op = Opcode.ShuffleVector, Type = type, Operands = [first, second], Mask = mask });
    }

    /// <summary>An element of a vector.</summary>
    public Value Extract(Value vector, int index)
    {
        // What was put there, or what each element was given
        for (var at = vector; ; at = ((Instruction)at).Operands[0])
        {
            if (at is Instruction { Op: Opcode.InsertElement, Operands: [_, var put, ConstantInt place] })
            {
                if (place.Value == (UInt128)index)
                {
                    return put;
                }
            }
            else if (at is ShuffleVectorInst { Operands: [Instruction { Op: Opcode.InsertElement, Operands: [ConstantUndef, var all, ConstantInt { IsZero: true }] }, _] } same &&
                Array.TrueForAll(same.Mask, static place => place == 0))
            {
                return all;
            }
            else
            {
                vector = at;
                break;
            }
        }

        var type = ((VectorType)vector.Type).Element;
        int size = (int)type.Size;
        return vector is ConstantUndef ? Undefined(type)
            : BytesOf(vector) is { } bytes && ScalarOf(type, bytes.AsSpan(index * size, size)) is { } known ? known
            : Append(Opcode.ExtractElement, type, vector, Constant(IRTypes.I64, index));
    }

    /// <summary>A vector with another element in one place.</summary>
    public Value Insert(Value vector, Value element, int index)
    {
        if (BytesOf(vector) is { } bytes && BytesOf(element) is { } number)
        {
            byte[] all = [.. bytes];
            number.CopyTo(all, index * number.Length);
            return OfBytes((VectorType)vector.Type, all);
        }

        return Append(Opcode.InsertElement, vector.Type, vector, element, Constant(IRTypes.I64, index));
    }

    /// <summary>A vector with the same in all its elements.</summary>
    public Value Repeat(Value element, VectorType type) => BytesOf(element) is { } bytes
        ? Repeated(type, NumberIn(bytes))
        : Shuffle(Insert(Undefined(type), element, 0), null, new int[type.Count]);

    // ---- Halves ----

    /// <summary>A vector of 64 bits, or a scalar of any size, as the lowest bits of one of 128 bits that is zero above.</summary>
    public Value Widen(Value value)
    {
        if (value.Type is VectorType half)
        {
            return Shuffle(value, Zero(half), [.. Enumerable.Range(0, half.Count * 2)]);
        }

        // (above a value that is anything the register is zero all the same, which a register that is anything is not)
        return value is ConstantUndef ? Zero(IRTypes.Whole) : Insert(Zero(IRTypes.Vector(value.Type, (int)(16 / value.Type.Size))), value, 0);
    }

    /// <summary>The lower half of a vector of 128 bits, as a vector of a type.</summary>
    public Value LowerHalf(Value all, VectorType type)
    {
        // What was made one of 128 bits has it
        return Origin(all) switch
        {
            ShuffleVectorInst { Operands: [{ Type: VectorType { Size: 8 } } half, ConstantZero] } => Reinterpret(half, type),
            Instruction { Op: Opcode.InsertElement, Operands: [_, { Type.Size: 8 } lowest, ConstantInt { IsZero: true }] } => Reinterpret(lowest, type),
            _ => Shuffle(Reinterpret(all, IRTypes.Vector(type.Element, type.Count * 2)), null, [.. Enumerable.Range(0, type.Count)]),
        };
    }

    /// <summary>The upper half of a vector of 128 bits, as a vector of a type.</summary>
    public Value UpperHalf(Value all, VectorType type) =>
        Shuffle(Reinterpret(all, IRTypes.Vector(type.Element, type.Count * 2)), null, [.. Enumerable.Range(type.Count, type.Count)]);

    /// <summary>The lowest bits of a vector of 128 bits, as a number of a type.</summary>
    public Value Lowest(Value all, IRType type)
    {
        var origin = Origin(all);
        if (origin is Instruction { Op: Opcode.InsertElement, Operands: [_, var lowest, ConstantInt { IsZero: true }] } && lowest.Type.Size == type.Size)
        {
            return Reinterpret(lowest, type);
        }

        // (of a vector of 64 bits there need be no other)
        return origin is ShuffleVectorInst { Operands: [{ Type: VectorType { Size: 8 } } half, ConstantZero] }
            ? Extract(Reinterpret(half, IRTypes.Vector(type, (int)(8 / type.Size))), 0)
            : Extract(Reinterpret(all, IRTypes.Vector(type, (int)(16 / type.Size))), 0);
    }

    // ---- Comparisons ----

    /// <summary>Compares element by element: all bits of one are set where it is so.</summary>
    public Value CompareElements(IntPredicate predicate, Value left, Value right)
    {
        var type = (VectorType)left.Type;
        var truth = Append(new ICmpInst { Op = Opcode.ICmp, Type = IRTypes.Vector(IRTypes.I1, type.Count), Operands = [left, right], Predicate = predicate });
        return Append(Opcode.SExt, type, truth);
    }
}
