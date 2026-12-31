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

    /// <summary>
    /// The frame of a function: so many bytes (<see cref="ModuleCompiler.FrameType"/>). It is for the one local that
    /// is it, of which nothing but its address is taken.
    /// </summary>
    Frame,

    /// <summary>
    /// An exception of the program's language, as the runtime's object (<see cref="ModuleCompiler.UnwindExceptionType"/>). It is
    /// for the local that holds one that was caught.
    /// </summary>
    Exception,

    // A vector, as System.Runtime.Intrinsics.Vector128<T>, Vector256<T> or Vector512<T>: the width, then what its
    // elements are (Lane), in that order, so that the number of a type says both (CilTypes.Vector)
    V128U8 = CilTypes.FirstVector,
    V128U16,
    V128U32,
    V128U64,
    V128F32,
    V128F64,
    V256U8,
    V256U16,
    V256U32,
    V256U64,
    V256F32,
    V256F64,
    V512U8,
    V512U16,
    V512U32,
    V512U64,
    V512F32,
    V512F64,
}

/// <summary>
/// What the elements of a vector are. An integer is unsigned whatever the IR does with it: an operation that takes
/// it as signed says so where it is emitted, as it does for a scalar.
/// </summary>
internal enum Lane : byte
{
    U8,
    U16,
    U32,
    U64,
    F32,
    F64,
}

/// <summary>The signature a function has as a method: the types of CIL, with nothing left of the IR's.</summary>
/// <param name="TakesRegisters">Whether it is that of functions that are called as machine code is (<see cref="Function.TakesRegisters"/>).</param>
internal sealed record FunctionSignature(CilType Return, CilType[] Parameters, bool TakesRegisters = false)
{
    /// <summary>A text that is the same for equal signatures and for no others.</summary>
    public string Key { get; } = (TakesRegisters ? "registers:" : "") + Return + "(" + string.Join(",", Parameters) + ")";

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

        // A number of 16 bits is its bits, and is computed with as a float (FunctionLowering.HalfPromotion). One of 128 is its
        // bits as well, and its arithmetic is the runtime's: CIL has neither
        FloatType { Bits: 16 } => CilType.I4,
        FloatType { Bits: 128 } => CilType.I128,
        VectorType vector when LaneOf(vector.Element) is { } lane && WidthFor(vector.Count * BitsOf(lane)) is > 0 and var width =>
            Vector(width, lane),
        UnsupportedType { IsScalable: true } => throw new CompileException($"a value of type {type} is not supported: how long it is, the processor says (SVE)"),
        _ => throw new CompileException($"a value of type {type} is not supported"),
    };

    public const int FirstVector = 16;

    private const int Lanes = 6;

    public static bool IsVector(CilType type) => (int)type >= FirstVector;

    /// <summary>The vector type of a width in bits (128, 256 or 512) with elements of a kind.</summary>
    public static CilType Vector(int width, Lane lane) =>
        (CilType)(FirstVector + (width switch { 128 => 0, 256 => 1, _ => 2 } * Lanes) + (int)lane);

    /// <summary>The width of a vector type in bits.</summary>
    public static int WidthOf(CilType vector) => 128 << (((int)vector - FirstVector) / Lanes);

    public static Lane LaneOf(CilType vector) => (Lane)(((int)vector - FirstVector) % Lanes);

    /// <summary>The number of elements a vector type has.</summary>
    public static int LaneCount(CilType vector) => WidthOf(vector) / BitsOf(LaneOf(vector));

    public static int BitsOf(Lane lane) => lane switch
    {
        Lane.U8 => 8,
        Lane.U16 => 16,
        Lane.U32 or Lane.F32 => 32,
        _ => 64,
    };

    public static bool IsFloat(Lane lane) => lane is Lane.F32 or Lane.F64;

    /// <summary>The unsigned integer as wide as a lane.</summary>
    public static Lane IntegerOf(int bits) => bits switch
    {
        8 => Lane.U8,
        16 => Lane.U16,
        32 => Lane.U32,
        64 => Lane.U64,
        _ => throw new CompileException($"a vector of elements of {bits} bits"),
    };

    /// <summary>
    /// What a vector's elements of a type of the IR are held as, or null for a type that no vector here has. A truth
    /// value (i1) is a byte of all ones or all zeros where nothing says more (FunctionCompiler.PlanMaskLanes).
    /// </summary>
    public static Lane? LaneOf(IRType element) => element switch
    {
        IntType { Bits: 1 or 8 } => Lane.U8,
        IntType { Bits: 16 } or FloatType { Bits: 16 } => Lane.U16,
        IntType { Bits: 32 } or PointerType { Bits: 32 } => Lane.U32,
        IntType { Bits: 64 } or PointerType { Bits: 64 } => Lane.U64,
        FloatType { Bits: 32 } => Lane.F32,
        FloatType { Bits: 64 } => Lane.F64,
        _ => null,
    };

    /// <summary>
    /// The width of the vector type that holds a number of bits: the least of 128, 256 and 512 that has room, or 0.
    /// A vector of the IR that is narrower than its type here leaves the upper elements unused, with any bits.
    /// </summary>
    public static int WidthFor(int bits) => bits switch
    {
        <= 0 => 0,
        <= 128 => 128,
        <= 256 => 256,
        <= 512 => 512,
        _ => 0,
    };

    /// <summary>The number of bytes a value of a type takes where it is kept in memory by the compiler itself.</summary>
    public static int SizeOf(CilType type) => IsVector(type) ? WidthOf(type) / 8 : type == CilType.I128 ? 16 : 8;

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
