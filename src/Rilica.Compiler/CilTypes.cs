using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>The type a value of the IR has on CIL's evaluation stack and in a local.</summary>
internal enum CilType : byte
{
    Void,

    /// <summary>An integer of up to 32 bits, or a pointer of 32. The bits above the IR type's width are not defined.</summary>
    I4,

    /// <summary>An integer of 33 to 64 bits, or a pointer of 64.</summary>
    I8,
    R4,
    R8,

    /// <summary>An integer of 65 to 128 bits, as <c>System.UInt128</c>.</summary>
    I128,

    /// <summary>An address of the host (a native integer). No value of the IR has it: it is for locals.</summary>
    Ptr,
}

/// <summary>The signature a function has as a method: the types of CIL, with nothing left of the IR's.</summary>
internal sealed record FunctionSignature(CilType Return, CilType[] Parameters)
{
    /// <summary>A text that is the same for equal signatures and for no others.</summary>
    public string Key { get; } = Return + "(" + string.Join(",", Parameters) + ")";

    public bool Equals(FunctionSignature? other) => other is not null && Key == other.Key;

    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);
}

internal static class CilTypes
{
    /// <summary>The type of CIL that holds a value of a type of the IR.</summary>
    public static CilType Of(IRType type) => type switch
    {
        VoidType => CilType.Void,
        IntType { Bits: <= 32 } => CilType.I4,
        IntType { Bits: <= 64 } => CilType.I8,
        IntType { Bits: <= 128 } => CilType.I128,
        PointerType { Bits: <= 32 } => CilType.I4,
        PointerType => CilType.I8,
        FloatType { Bits: 32 } => CilType.R4,
        FloatType { Bits: 64 } => CilType.R8,

        // A number of 128 bits is its bits, and its arithmetic is the runtime's: CIL has no such number
        FloatType { Bits: 128 } => CilType.I128,
        _ => throw new CompileException($"a value of type {type} is not supported"),
    };

    /// <summary>The number of bits of a CIL integer type.</summary>
    public static int BitsOf(CilType type) => type switch
    {
        CilType.I4 => 32,
        CilType.I8 => 64,
        CilType.I128 => 128,
        _ => 0,
    };

    /// <summary>
    /// The method signature of a function type. A variadic function has one more parameter: the address of the
    /// arguments that its caller stored for it, of the type of the program's pointers.
    /// </summary>
    public static FunctionSignature Lower(FunctionType type, CilType pointer)
    {
        var parameters = new CilType[type.Params.Length + (type.IsVarArg ? 1 : 0)];
        for (int i = 0; i < type.Params.Length; i++)
        {
            parameters[i] = Of(type.Params[i]);
        }

        if (type.IsVarArg)
        {
            parameters[^1] = pointer;
        }

        return new FunctionSignature(Of(type.Return), parameters);
    }

    /// <summary>
    /// The scalar values a value of a type is held as: one for a scalar, the elements for a structure such as the
    /// pair an overflow intrinsic or a <c>cmpxchg</c> results in.
    /// </summary>
    public static IRType[] Leaves(IRType type)
    {
        if (type is StructType structure)
        {
            var leaves = new List<IRType>();
            foreach (var element in structure.Elements)
            {
                leaves.AddRange(Leaves(element));
            }

            return [.. leaves];
        }

        return type.IsVoid ? [] : [type];
    }
}
