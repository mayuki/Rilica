using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>The types of the IR that machine code is translated with, laid out as they are on AArch64.</summary>
internal static class IRTypes
{
    public static VoidType Void { get; } = new();
    public static LabelType Label { get; } = new();
    public static IntType I1 { get; } = Integer(1);
    public static IntType I8 { get; } = Integer(8);
    public static IntType I16 { get; } = Integer(16);
    public static IntType I32 { get; } = Integer(32);
    public static IntType I64 { get; } = Integer(64);
    public static IntType I128 { get; } = Integer(128);
    public static FloatType Half { get; } = Float(16);
    public static FloatType Single { get; } = Float(32);
    public static FloatType Double { get; } = Float(64);

    /// <summary>All of a vector register, for which any vector of 128 bits is taken.</summary>
    public static VectorType Whole { get; } = Vector(I64, 2);

    public static PointerType Pointer { get; } = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };

    /// <summary>The integer of a number of bits that a register, a part of it or a pair has.</summary>
    public static IntType OfBits(int bits) => bits switch
    {
        1 => I1,
        8 => I8,
        16 => I16,
        32 => I32,
        64 => I64,
        128 => I128,
        _ => Integer(bits),
    };

    /// <summary>A vector, of elements side by side; the truths of a comparison are a bit each.</summary>
    public static VectorType Vector(IRType element, int count)
    {
        long size = element is IntType { Bits: 1 } ? (count + 7) / 8 : element.Size * count;
        return new VectorType { Element = element, Count = count, Size = size, StoreSize = size, Align = (int)size };
    }

    /// <summary>The vector of a size in bytes with integers of a number of bits.</summary>
    public static VectorType VectorOf(int bits, long size) => Vector(OfBits(bits), (int)(size * 8 / bits));

    /// <summary>A vector's type as names of intrinsics have it (<c>v16i8</c>), or a number's.</summary>
    public static string NameOf(IRType type) => type switch
    {
        VectorType vector => $"v{vector.Count}{NameOf(vector.Element)}",
        FloatType { Bits: var bits } => $"f{bits}",
        _ => $"i{type.IntegerBits}",
    };

    public static bool AreSame(IRType one, IRType other) => ReferenceEquals(one, other) || (one, other) switch
    {
        (IntType left, IntType right) => left.Bits == right.Bits,
        (FloatType left, FloatType right) => left.Bits == right.Bits,
        (VectorType left, VectorType right) => left.Count == right.Count && AreSame(left.Element, right.Element),
        _ => one is PointerType && other is PointerType,
    };

    public static ArrayType Bytes(long length) => new() { Element = I8, Count = length, Size = length, StoreSize = length, Align = 1 };

    /// <summary>A structure whose elements lie one after another.</summary>
    public static StructType Packed(IRType[] elements)
    {
        var offsets = new long[elements.Length];
        long offset = 0;
        for (int i = 0; i < elements.Length; i++)
        {
            offsets[i] = offset;
            offset += elements[i].Size;
        }

        return new StructType { Elements = elements, Offsets = offsets, IsPacked = true, Size = offset, StoreSize = offset, Align = 1 };
    }

    public static ConstantInt Constant(IntType type, UInt128 value) =>
        new() { Type = type, Value = type.Bits >= 128 ? value : value & ((UInt128.One << type.Bits) - 1) };

    /// <summary>A place some bytes after another, or before it.</summary>
    public static Constant Place(Constant pointer, long offset) => offset == 0
        ? pointer
        : new ConstantExpr
        {
            Type = Pointer,
            Op = Opcode.GetElementPtr,
            SourceElementType = I8,
            Operands = [pointer, Constant(I64, (ulong)offset)],
        };

    /// <summary>An address as the number that a register has.</summary>
    public static Constant Number(Constant pointer) => new ConstantExpr { Type = I64, Op = Opcode.PtrToInt, Operands = [pointer] };

    private static FloatType Float(int bits) => new() { Bits = bits, Size = bits / 8, StoreSize = bits / 8, Align = bits / 8 };

    private static IntType Integer(int bits)
    {
        int size = bits <= 8 ? 1 : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)bits) / 8;
        return new IntType { Bits = bits, Size = size, StoreSize = (bits + 7) / 8, Align = size };
    }
}
