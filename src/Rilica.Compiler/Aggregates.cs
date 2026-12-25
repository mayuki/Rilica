using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>One of the scalar values (or vectors) that an aggregate is made of, and where in the aggregate it lies.</summary>
internal readonly record struct AggregateLeaf(IRType Type, long Offset);

/// <summary>
/// Arrays and structures as values. The IR has them where a calling convention passes a structure in registers
/// (<c>[2 x i64]</c>, <c>[4 x float]</c>, <c>{ double, double }</c>); here such a value is its leaves, each a value
/// of its own.
/// </summary>
internal static class Aggregates
{
    /// <summary>The leaves of a type in the order of their addresses: the type itself where it is no aggregate.</summary>
    public static List<AggregateLeaf> LeavesOf(IRType type)
    {
        var leaves = new List<AggregateLeaf>();
        Add(type, 0, leaves);
        return leaves;
    }

    private static void Add(IRType type, long offset, List<AggregateLeaf> leaves)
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

            default:
                leaves.Add(new AggregateLeaf(type, offset));
                break;
        }
    }

    /// <summary>The number of leaves of a type.</summary>
    public static int CountOf(IRType type) => type switch
    {
        StructType structure => structure.Elements.Sum(CountOf),
        ArrayType array => checked((int)(array.Count * CountOf(array.Element))),
        VoidType => 0,
        _ => 1,
    };

    /// <summary>Which leaves of a type the element is that a path of indices leads to: the first of them, and how many.</summary>
    public static (int First, int Count, IRType Type) Element(IRType type, ReadOnlySpan<int> indices)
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
    /// True for a function that returns an aggregate in memory: at an address that its caller passes before the other
    /// arguments. One of a single leaf returns that.
    /// </summary>
    public static bool ReturnsInMemory(FunctionType type) => type.Return.IsAggregate && CountOf(type.Return) > 1;

    /// <summary>True for a function whose variable arguments are passed as a parameter more that is not in its type.</summary>
    public static bool HasListParameter(FunctionType type, ProgramTarget target) => type.IsVarArg && target == ProgramTarget.AArch64Linux;

    /// <summary>
    /// The type a function has once its aggregates are leaves (<see cref="FunctionLowering"/>): a parameter for each
    /// leaf, the address of the result before them where that is in memory, and, for a target whose variable
    /// arguments are lowered as well, their address after them. The type itself where nothing of it changes, so
    /// that the type of a function that is lowered already stays what it is.
    /// </summary>
    public static FunctionType Lower(FunctionType type, ProgramTarget target, IRType pointer)
    {
        bool hasList = HasListParameter(type, target);
        if (!hasList && !type.Return.IsAggregate && !Array.Exists(type.Params, static p => p.IsAggregate))
        {
            return type;
        }

        var parameters = new List<IRType>();
        var returned = type.Return;
        if (returned.IsAggregate)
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

    /// <summary>The leaves of a constant aggregate, as constants of their own.</summary>
    public static Constant[] LeavesOf(Constant constant)
    {
        var leaves = new List<Constant>();
        Add(constant, leaves);
        return [.. leaves];
    }

    private static void Add(Constant constant, List<Constant> leaves)
    {
        if (!constant.Type.IsAggregate)
        {
            leaves.Add(constant);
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

    public static Constant Zero(IRType type) => type switch
    {
        IntType => new ConstantInt { Type = type, Value = UInt128.Zero },
        FloatType => new ConstantFloat { Type = type, Value = 0 },
        PointerType => new ConstantNull { Type = type },
        _ => new ConstantZero { Type = type },
    };

    /// <summary>An element of a constant array that the IR has as bytes: an integer, a <c>float</c> or a <c>double</c>.</summary>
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
            FloatType { Bits: 32 } => new ConstantFloat { Type = type, Value = BitConverter.UInt32BitsToSingle((uint)bits) },
            FloatType { Bits: 64 } => new ConstantFloat { Type = type, Value = BitConverter.UInt64BitsToDouble(bits) },
            _ => throw new CompileException($"a constant array of {type} is not supported"),
        };
    }
}
