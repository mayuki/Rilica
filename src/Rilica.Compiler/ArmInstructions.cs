using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// What Arm64 computes by one instruction, and other processors by several steps: an intrinsic that only the function
/// compiler knows, whose name has the method of .NET that is the instruction (<c>AdvSimd</c>), and whose last operand is the
/// value that the steps give. The code asks whether there are Arm's instructions and does one or the other. The JIT knows
/// that and compiles one: on Arm64 it drops the steps, whose value nothing takes, and elsewhere nothing but the steps is left.
/// </summary>
/// <remarks>
/// <para>The method is called where it stands, and not through one of the runtime's (<see cref="FusedOperations"/>): it needs no
/// steps written in C# as well, and the JIT, which inlines no more than so much into a method, has nothing to inline.</para>
/// <para>A name is <c>s.ShiftLogical</c>: elements without a sign (<c>u</c>), with one (<c>s</c>) or of floating point
/// (<c>f</c>) that the first operand has, and the method, with <c>Arm64.</c> in front of it where one of <c>AdvSimd</c> by the
/// same name does something else. The other types follow from the operands, but where the method takes elements of other
/// bits the letter has those behind it (<c>u32.ReverseElement8</c>). A method for vectors of 64 bits is taken where there is
/// one for no others, or where the letter has a <c>d</c> behind it.</para>
/// <para>A number that is part of the instruction is a constant of 8 bits (<see cref="IsInInstruction"/>). Any other constant is
/// a value that the program computes with, which goes to a register.</para>
/// </remarks>
internal static class ArmInstructions
{
    internal const string Prefix = VectorIdioms.Prefix + "arm.";

    private const string InArm64 = "Arm64.";

    private static readonly ConcurrentDictionary<string, Method> s_found = new(StringComparer.Ordinal);

    /// <summary>What a method takes or gives: a vector, several that follow each other, or a number that is part of the instruction.</summary>
    /// <param name="Width">The bits of a vector, and 0 for a number.</param>
    /// <param name="Vectors">How many vectors it is, which are more than one for a table.</param>
    internal readonly record struct Parameter(int Width, Lane Lane, bool IsSigned, int Vectors);

    internal sealed record Method(bool IsOfArm64, string Name, Parameter[] Parameters, Parameter Result);

    /// <summary>Whether an operand is part of the instruction: a count, or the place of an element. No number of 8 bits is computed with by itself.</summary>
    public static bool IsInInstruction(Value operand) => operand is ConstantInt { Bits: 8 };

    public static bool Is(string intrinsic) => intrinsic.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The name of the method in the name of such an intrinsic, or null for any other.</summary>
    public static string? MethodIn(string intrinsic) =>
        FunctionCompiler.BaseName(intrinsic) is var name && Is(name) ? name[(name.IndexOf('.', Prefix.Length) + 1)..] : null;

    /// <summary>The method for an intrinsic (its name without LLVM's suffix) with these operands, the last of which is the steps' value.</summary>
    public static Method Of(string intrinsic, CallInst call)
    {
        string key = intrinsic + "(" + string.Join(",", call.Operands[..^1].Select(static operand => IsInInstruction(operand) ? "n" : KindOf(operand.Type).ToString())) + ")" + KindOf(call.Type);
        return s_found.GetOrAdd(key, _ => Find(intrinsic[Prefix.Length..], call) ?? throw new CompileException($".NET has no method {key}"));
    }

    private static Lane KindOf(IRType type) => CilTypes.LaneOf(type is VectorType vector ? vector.Element : type) ?? throw new CompileException($"an instruction of Arm64's with {type}");

    private static Method? Find(string name, CallInst call)
    {
        string[] parts = name.Split('.', 2);
        bool isOfArm64 = parts[1].StartsWith(InArm64, StringComparison.Ordinal);
        string method = isOfArm64 ? parts[1][InArm64.Length..] : parts[1];
        int wanted = parts[0][^1] == 'd' ? 64 : 128, elements = int.TryParse(parts[0].AsSpan(1).TrimEnd('d'), out int given) ? given : 0;
        const BindingFlags Static = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = new List<Method>();
        Add(typeof(AdvSimd.Arm64).GetMethods(Static), true);
        if (!isOfArm64)
        {
            Add(typeof(AdvSimd).GetMethods(Static), false);
        }

        // (an element of a vector is taken from one of 128 bits where that is a choice: it has the elements of the other too)
        return found.MaxBy(found => (2 * (found.Parameters[0].Width == wanted ? found.Parameters.Length : 0)) + found.Parameters.Count(static parameter => parameter.Width == 128));

        void Add(MethodInfo[] methods, bool isOfArm64)
        {
            foreach (var info in methods)
            {
                if (info.Name == method && ParameterOf(info.ReturnType) is { Width: > 0, Vectors: 1 } result && CilTypes.BitsOf(result.Lane) == (elements > 0 ? elements : CilTypes.BitsOf(KindOf(call.Type))) &&
                    Array.ConvertAll(info.GetParameters(), static parameter => ParameterOf(parameter.ParameterType)) is var parameters && Takes(parameters))
                {
                    found.Add(new Method(isOfArm64, method, Array.ConvertAll(parameters, static parameter => parameter!.Value), result));
                }
            }
        }

        bool Takes(Parameter?[] parameters)
        {
            if (parameters[0] is not { Width: > 0 } first || (parts[0][0] != 'f' && first.IsSigned != (parts[0][0] == 's')))
            {
                return false;
            }

            int operand = 0;
            foreach (var parameter in parameters)
            {
                if (parameter is not { } taken)
                {
                    return false;
                }

                for (int i = 0; i < taken.Vectors; i++, operand++)
                {
                    if (operand >= call.Operands.Length - 1 || IsInInstruction(call.Operands[operand]) != (taken.Width == 0) ||
                        (taken.Width > 0 && (elements > 0 ? CilTypes.BitsOf(taken.Lane) != elements : KindOf(call.Operands[operand].Type) != taken.Lane)))
                    {
                        return false;
                    }
                }
            }

            return operand == call.Operands.Length - 1;
        }
    }

    private static Parameter? ParameterOf(Type type)
    {
        if (type == typeof(byte))
        {
            return new Parameter(0, Lane.U8, false, 1);
        }

        if (!type.IsGenericType)
        {
            return null;
        }

        var (kind, arguments) = (type.GetGenericTypeDefinition(), type.GetGenericArguments());
        return kind == typeof(Vector128<>) || kind == typeof(Vector64<>) ? Type.GetTypeCode(arguments[0]) switch
        {
            TypeCode.SByte => Of(Lane.U8, true),
            TypeCode.Byte => Of(Lane.U8, false),
            TypeCode.Int16 => Of(Lane.U16, true),
            TypeCode.UInt16 => Of(Lane.U16, false),
            TypeCode.Int32 => Of(Lane.U32, true),
            TypeCode.UInt32 => Of(Lane.U32, false),
            TypeCode.Int64 => Of(Lane.U64, true),
            TypeCode.UInt64 => Of(Lane.U64, false),
            TypeCode.Single => Of(Lane.F32, false),
            _ => Of(Lane.F64, false),
        }
        : (arguments.Length is >= 2 and <= 4) && ParameterOf(arguments[0]) is { Vectors: 1 } first && Array.TrueForAll(arguments, each => each == arguments[0]) ? first with { Vectors = arguments.Length }
        : null;

        Parameter Of(Lane lane, bool isSigned) => new(kind == typeof(Vector128<>) ? 128 : 64, lane, isSigned, 1);
    }
}
