using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>One of the scalar values (or vectors) that an aggregate is made of, and where in the aggregate it lies.</summary>
internal readonly record struct AggregateLeaf(IRType Type, long Offset);

/// <summary>
/// Arrays and structures as values. The IR has them where a calling convention passes a structure in registers
/// (<c>[2 x i64]</c>, <c>[4 x float]</c>, <c>{ double, double }</c>); here such a value is its leaves, each a value
/// of its own. So is a vector of more bits than the program is compiled to have (<c>&lt;16 x i64></c>;
/// <see cref="CompilerOptions.WidestVector"/>), whose leaves are vectors of so many, and one of elements that no vector of
/// the runtime has (<c>&lt;4 x fp128></c>), whose leaves are its elements. And so is an integer of more than 128 bits (<c>i1024</c>), whose leaves are integers of 64 bits, the
/// lowest first, and of the rest.
/// </summary>
/// <param name="widestVector">The number of bits of the widest vector that is one value.</param>
internal sealed class Aggregates(int widestVector)
{
    public int WidestVector => widestVector;

    /// <summary>
    /// True for a type whose values are leaves: an aggregate, or a vector or an integer that is no type of the runtime.
    /// </summary>
    public bool IsSplit(IRType type) => type.IsAggregate || IsWideInteger(type) || type is VectorType vector && IsSplit(vector);

    /// <summary>True for an integer of more bits than the runtime has a type for.</summary>
    public static bool IsWideInteger(IRType type) => type is IntType { Bits: > 128 };

    private bool IsSplit(VectorType vector) => MostElements(vector.Element) is var most && (most == 1 || vector.Count > most);

    /// <summary>
    /// The number of elements of each leaf of a vector that is split, but for the last, which has the rest: what the
    /// widest vector holds, a truth value being a byte. It is a power of two. With 1, a leaf is the element and no vector.
    /// </summary>
    public int MostElements(IRType element) => element switch
    {
        _ when CilTypes.LaneOf(element) is { } lane => widestVector / CilTypes.BitsOf(lane),
        FloatType { Bits: 128 } or IntType { Bits: <= 128 } => 1,
        IntType integer when integer.Bits % 8 == 0 => 1,

        // (one that is not compiled, as wide or as narrow as it may be)
        _ => int.MaxValue,
    };

    /// <summary>
    /// True for a type with a vector of integers that are no whole bytes: in memory they follow each other within a byte, so
    /// that they have no addresses. No C loads or stores such.
    /// </summary>
    public static bool IsPacked(IRType type) => type switch
    {
        VectorType { Element: IntType { Bits: not 1 and var bits } } => bits % 8 != 0,
        ArrayType array => IsPacked(array.Element),
        StructType structure => Array.Exists(structure.Elements, IsPacked),
        _ => false,
    };

    public static VectorType VectorOf(IRType element, int count)
    {
        long size = (((long)count * FunctionCompiler.ElementBits(element)) + 7) / 8;
        return new VectorType { Element = element, Count = count, Size = size, StoreSize = size, Align = element.Align };
    }

    /// <summary>
    /// The type of so many elements of a vector that is taken apart in stretches of a length: a vector of them, or
    /// with a length of 1 the element itself.
    /// </summary>
    public static IRType StretchOf(IRType element, int count, int length) => length == 1 ? element : VectorOf(element, count);

    /// <summary>How many stretches of a length a vector is, where the last may be shorter.</summary>
    public static int CountOfStretches(VectorType vector, int length) => (int)(((long)vector.Count + length - 1) / length);

    /// <summary>The leaves of a type in the order of their addresses: the type itself where it is not split.</summary>
    public List<AggregateLeaf> LeavesOf(IRType type)
    {
        var leaves = new List<AggregateLeaf>();
        Add(type, 0, leaves);
        return leaves;
    }

    private void Add(IRType type, long offset, List<AggregateLeaf> leaves)
    {
        switch (type)
        {
            case StructType structure:
                for (int i = 0; i < structure.Elements.Length; i++)
                {
                    Add(structure.Elements[i], offset + structure.Offsets[i], leaves);
                }

                break;

            case ArrayType array:
                for (long i = 0; i < array.Count; i++)
                {
                    Add(array.Element, offset + (i * array.Element.Size), leaves);
                }

                break;

            case VoidType:
                break;

            case VectorType vector when IsSplit(vector):
            {
                int most = MostElements(vector.Element);
                for (int first = 0; first < vector.Count; first += most)
                {
                    var leaf = StretchOf(vector.Element, Math.Min(most, vector.Count - first), most);
                    Add(leaf, offset + ((long)first * FunctionCompiler.ElementBits(vector.Element) / 8), leaves);
                }

                break;
            }

            case IntType integer when IsWideInteger(integer):
                for (int bit = 0; bit < integer.Bits; bit += 64)
                {
                    leaves.Add(new AggregateLeaf(FunctionLowering.IntegerOf(Math.Min(integer.Bits - bit, 64)), offset + (bit / 8)));
                }

                break;

            default:
                leaves.Add(new AggregateLeaf(type, offset));
                break;
        }
    }

    /// <summary>The number of leaves of a type.</summary>
    public int CountOf(IRType type) => type switch
    {
        StructType structure => structure.Elements.Sum(CountOf),
        ArrayType array => checked((int)(array.Count * CountOf(array.Element))),
        VectorType vector when IsSplit(vector) => IsWideInteger(vector.Element)
            ? checked(vector.Count * CountOf(vector.Element))
            : CountOfStretches(vector, MostElements(vector.Element)),
        IntType integer when IsWideInteger(integer) => (integer.Bits + 63) / 64,
        VoidType => 0,
        _ => 1,
    };

    /// <summary>Which leaves of a type the element is that a path of indices leads to: the first of them, and how many.</summary>
    public (int First, int Count, IRType Type) Element(IRType type, ReadOnlySpan<int> indices)
    {
        int first = 0;
        foreach (int index in indices)
        {
            switch (type)
            {
                case StructType structure:
                    for (int i = 0; i < index; i++)
                    {
                        first += CountOf(structure.Elements[i]);
                    }

                    type = structure.Elements[index];
                    break;

                case ArrayType array:
                    first += index * CountOf(array.Element);
                    type = array.Element;
                    break;

                default:
                    throw new CompileException($"an index into {type}, which has no elements");
            }
        }

        return (first, CountOf(type), type);
    }

    /// <summary>
    /// True for a function whose result is in memory: at an address that its caller passes before the other arguments.
    /// One whose result is a single leaf returns that.
    /// </summary>
    public bool ReturnsInMemory(FunctionType type) => IsSplit(type.Return) && CountOf(type.Return) > 1;

    /// <summary>True for a function whose variable arguments are passed as a parameter more that is not in its type.</summary>
    public static bool HasListParameter(FunctionType type, ProgramTarget target) => type.IsVarArg && target == ProgramTarget.AArch64Linux;

    /// <summary>
    /// The type a function has once what is split of it is leaves (<see cref="FunctionLowering"/>): a parameter for each
    /// leaf, the address of the result before them where that is in memory, and, for a target whose variable
    /// arguments are lowered as well, their address after them. The type itself where nothing of it changes, so
    /// that the type of a function that is lowered already stays what it is.
    /// </summary>
    public FunctionType Lower(FunctionType type, ProgramTarget target, IRType pointer)
    {
        bool hasList = HasListParameter(type, target);
        if (!hasList && !IsSplit(type.Return) && !Array.Exists(type.Params, IsSplit))
        {
            return type;
        }

        var parameters = new List<IRType>();
        var returned = type.Return;
        if (IsSplit(returned))
        {
            var leaves = LeavesOf(returned);
            returned = leaves.Count == 1 ? leaves[0].Type : new VoidType();
            if (leaves.Count > 1)
            {
                parameters.Add(pointer);
            }
        }

        foreach (var parameter in type.Params)
        {
            parameters.AddRange(LeavesOf(parameter).Select(static leaf => leaf.Type));
        }

        if (hasList)
        {
            parameters.Add(pointer);
        }

        return new FunctionType { Return = returned, Params = [.. parameters], IsVarArg = type.IsVarArg && !hasList };
    }

    /// <summary>The leaves of a constant, as constants of their own.</summary>
    public Constant[] LeavesOf(Constant constant)
    {
        var leaves = new List<Constant>();
        Add(constant, leaves);
        return [.. leaves];
    }

    private void Add(Constant constant, List<Constant> leaves)
    {
        if (!IsSplit(constant.Type))
        {
            leaves.Add(constant);
            return;
        }

        if (constant.Type is VectorType vector)
        {
            foreach (var stretch in StretchesOf(constant, MostElements(vector.Element)))
            {
                Add(stretch, leaves);
            }

            return;
        }

        switch (constant)
        {
            case ConstantAggregate aggregate:
                foreach (var element in aggregate.Elements)
                {
                    Add(element, leaves);
                }

                break;

            case ConstantBytes { Type: IntType } bytes:
                foreach (var leaf in LeavesOf(constant.Type))
                {
                    leaves.Add(Scalar(leaf.Type, bytes.Data.AsSpan((int)leaf.Offset, (int)leaf.Type.StoreSize)));
                }

                break;

            case ConstantBytes bytes:
            {
                var element = ((ArrayType)constant.Type).Element;
                int size = (int)element.Size;
                for (int offset = 0; offset < bytes.Data.Length; offset += size)
                {
                    leaves.Add(Scalar(element, bytes.Data.AsSpan(offset, size)));
                }

                break;
            }

            case ConstantUndef undefined:
                foreach (var leaf in LeavesOf(constant.Type))
                {
                    leaves.Add(new ConstantUndef { Type = leaf.Type, IsPoison = undefined.IsPoison });
                }

                break;

            case ConstantZero:
                foreach (var leaf in LeavesOf(constant.Type))
                {
                    leaves.Add(Zero(leaf.Type));
                }

                break;

            default:
                throw new CompileException($"a constant of type {constant.Type} that is a {constant.GetType().Name} is not supported");
        }
    }

    /// <summary>A constant vector in stretches of a length, of which the last may be shorter.</summary>
    public static Constant[] StretchesOf(Constant constant, int length)
    {
        var vector = (VectorType)constant.Type;
        var stretches = new Constant[CountOfStretches(vector, length)];
        for (int i = 0; i < stretches.Length; i++)
        {
            int first = i * length, count = Math.Min(length, vector.Count - first);
            var type = StretchOf(vector.Element, count, length);
            stretches[i] = constant switch
            {
                ConstantZero => Zero(type),
                ConstantUndef undefined => new ConstantUndef { Type = type, IsPoison = undefined.IsPoison },
                ConstantAggregate aggregate when length == 1 => aggregate.Elements[first],
                ConstantAggregate aggregate => new ConstantAggregate { Type = type, Elements = aggregate.Elements[first..(first + count)] },
                ConstantBytes bytes when bytes.Data.Length / vector.Count is var size => length == 1
                    ? Scalar(vector.Element, bytes.Data.AsSpan(first * size, size))
                    : new ConstantBytes { Type = type, Data = bytes.Data[(first * size)..((first + count) * size)] },
                _ => throw new CompileException($"a constant of type {vector} that is computed ({constant.GetType().Name}) is not supported"),
            };
        }

        return stretches;
    }

    public static Constant Zero(IRType type) => type switch
    {
        _ when IsWideInteger(type) => new ConstantZero { Type = type },
        IntType => new ConstantInt { Type = type, Value = UInt128.Zero },
        FloatType => new ConstantFloat { Type = type, Value = 0 },
        PointerType => new ConstantNull { Type = type },
        _ => new ConstantZero { Type = type },
    };

    /// <summary>An element of a constant array that the IR has as bytes: an integer, or a number of floating point of up to 64 bits.</summary>
    private static Constant Scalar(IRType type, ReadOnlySpan<byte> bytes)
    {
        ulong bits = 0;
        for (int i = bytes.Length - 1; i >= 0; i--)
        {
            bits = (bits << 8) | bytes[i];
        }

        return type switch
        {
            IntType => new ConstantInt { Type = type, Value = bits },
            FloatType { Bits: 16 } => new ConstantFloat { Type = type, Value = (double)BitConverter.UInt16BitsToHalf((ushort)bits) },
            FloatType { Bits: 32 } => new ConstantFloat { Type = type, Value = BitConverter.UInt32BitsToSingle((uint)bits) },
            FloatType { Bits: 64 } => new ConstantFloat { Type = type, Value = BitConverter.UInt64BitsToDouble(bits) },
            _ => throw new CompileException($"a constant array of {type} is not supported"),
        };
    }
}
