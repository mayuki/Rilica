using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>A scalar of an argument or of a result, and the registers that it is in.</summary>
/// <param name="Path">Where it is in the value that the IR has, from the outermost element in; empty for one that is a scalar itself.</param>
/// <param name="Register">A general register, or a vector register. A number of 128 bits is in the general one and the next.</param>
internal readonly record struct PassedScalar(int[] Path, IRType Type, bool IsInVector, int Register);

/// <summary>
/// Where functions of C take their arguments and leave their results (AAPCS64, the "Procedure Call Standard for the Arm
/// 64-bit Architecture"). clang has done the part of it that depends on the types of C (small structures are numbers or
/// arrays of them, large ones pointers), and what is left goes by the types of the IR.
/// </summary>
internal static class CallingConvention
{
    /// <summary>The numbers of the registers that arguments are in, of either kind.</summary>
    private const int ArgumentRegisters = 8;

    /// <summary>The register with the address of a structure that is the function's result.</summary>
    private const int StructResultRegister = 8;

    /// <summary>Finds the registers of each argument.</summary>
    /// <param name="attributes">What is said of the parameters, or nothing of the last ones.</param>
    /// <param name="problem">What is not supported, or null.</param>
    public static List<PassedScalar>[] Arguments(FunctionType type, ReadOnlySpan<ParameterAttributes> attributes, out string? problem)
    {
        problem = null;
        var result = new List<PassedScalar>[type.Params.Length];
        int general = 0, vectors = 0;
        for (int i = 0; i < result.Length; i++)
        {
            var parameter = type.Params[i];
            result[i] = [];
            var attribute = i < attributes.Length ? attributes[i] : default;
            if (attribute.IsStructReturn)
            {
                result[i].Add(new PassedScalar([], parameter, IsInVector: false, StructResultRegister));
                continue;
            }

            if (attribute.ByValType is not null || LeavesOf(parameter) is not { } leaves)
            {
                problem ??= $"an argument of type {attribute.ByValType ?? parameter} for machine code";
                continue;
            }

            // All of one argument is in registers, or none of it is, and then nothing that follows is either
            bool isInVector = IsVector(leaves[0].Type), isPair = leaves[0].Type is IntType { Bits: 128 };
            ref int next = ref isInVector ? ref vectors : ref general;
            if (isPair)
            {
                next += next % 2;
            }

            int each = isPair ? 2 : 1;
            if (next + (leaves.Count * each) > ArgumentRegisters)
            {
                next = ArgumentRegisters;
                problem ??= "arguments of machine code on the stack";
                continue;
            }

            foreach (var (path, leaf) in leaves)
            {
                result[i].Add(new PassedScalar(path, leaf, isInVector, next));
                next += each;
            }
        }

        return result;
    }

    /// <summary>Finds the registers of the result; null for a type that no function of C returns.</summary>
    public static List<PassedScalar>? Result(IRType type)
    {
        var result = new List<PassedScalar>();
        if (type.IsVoid)
        {
            return result;
        }

        if (LeavesOf(type) is not { } leaves)
        {
            return null;
        }

        int next = 0;
        foreach (var (path, leaf) in leaves)
        {
            result.Add(new PassedScalar(path, leaf, IsVector(leaf), next));
            next += leaf is IntType { Bits: 128 } ? 2 : 1;
        }

        return next <= ArgumentRegisters ? result : null;
    }

    private static bool IsVector(IRType type) => type is FloatType or VectorType;

    /// <summary>The scalars of a type, which are all of one kind of register; null for a type that is passed in none.</summary>
    private static List<(int[] Path, IRType Type)>? LeavesOf(IRType type)
    {
        var leaves = new List<(int[] Path, IRType Type)>();
        return Add(type, []) && leaves.Count > 0 && leaves.TrueForAll(leaf => IsVector(leaf.Type) == IsVector(leaves[0].Type)) ? leaves : null;

        bool Add(IRType of, int[] path)
        {
            switch (of)
            {
                case IntType { Bits: <= 64 or 128 } or PointerType or FloatType or VectorType { Size: 8 or 16 }:
                    leaves.Add((path, of));
                    return true;
                case ArrayType { Count: <= ArgumentRegisters } array:
                    return Enumerable.Range(0, (int)array.Count).All(i => Add(array.Element, [.. path, i]));
                case StructType { Elements.Length: <= ArgumentRegisters } structure:
                    return Enumerable.Range(0, structure.Elements.Length).All(i => Add(structure.Elements[i], [.. path, i]));
                default:
                    return false;
            }
        }
    }
}
