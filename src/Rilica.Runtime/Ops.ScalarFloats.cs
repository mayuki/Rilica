using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// Operations on one floating point number whose instruction on x64 leaves the upper part of a register as it was.
/// </content>
/// <remarks>
/// <c>cvtss2sd</c>, <c>cvtsd2ss</c>, <c>sqrtss</c>, <c>sqrtsd</c>, <c>roundss</c> and <c>roundsd</c> take that part from an operand of their own. The JIT names the register of the
/// result there (<c>genFloatToFloatCast</c>, <c>genIntrinsic</c> and <c>genIntrinsicRoundOp</c> of <c>codegenxarch.cpp</c>), and so they may wait for what was in it before, in a loop
/// often for the round before. Which of them do is the processor's. Here it is the register of the number itself, as clang has it. Whole vectors are rounded, which is the same work.
/// </remarks>
public static unsafe partial class Ops
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double SingleToDouble(float value)
    {
        if (!Sse2.IsSupported)
        {
            return value;
        }

        var vector = Vector128.CreateScalarUnsafe(value);
        return Sse2.ConvertScalarToVector128Double(vector.AsDouble(), vector).ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DoubleToSingle(double value)
    {
        if (!Sse2.IsSupported)
        {
            return (float)value;
        }

        var vector = Vector128.CreateScalarUnsafe(value);
        return Sse2.ConvertScalarToVector128Single(vector.AsSingle(), vector).ToScalar();
    }

    // (not of whole vectors: a root takes longer than a move, and what is above the number may be anything)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SqrtF32(float value)
    {
        if (!Sse.IsSupported)
        {
            return MathF.Sqrt(value);
        }

        var vector = Vector128.CreateScalarUnsafe(value);
        return Sse.SqrtScalar(vector, vector).ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double SqrtF64(double value)
    {
        if (!Sse2.IsSupported)
        {
            return Math.Sqrt(value);
        }

        var vector = Vector128.CreateScalarUnsafe(value);
        return Sse2.SqrtScalar(vector, vector).ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FloorF32(float value) =>
        Sse41.IsSupported ? Vector128.Floor(Vector128.CreateScalarUnsafe(value)).ToScalar() : MathF.Floor(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double FloorF64(double value) =>
        Sse41.IsSupported ? Vector128.Floor(Vector128.CreateScalarUnsafe(value)).ToScalar() : Math.Floor(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float CeilingF32(float value) =>
        Sse41.IsSupported ? Vector128.Ceiling(Vector128.CreateScalarUnsafe(value)).ToScalar() : MathF.Ceiling(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CeilingF64(double value) =>
        Sse41.IsSupported ? Vector128.Ceiling(Vector128.CreateScalarUnsafe(value)).ToScalar() : Math.Ceiling(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float TruncateF32(float value) =>
        Sse41.IsSupported ? Vector128.Truncate(Vector128.CreateScalarUnsafe(value)).ToScalar() : MathF.Truncate(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double TruncateF64(double value) =>
        Sse41.IsSupported ? Vector128.Truncate(Vector128.CreateScalarUnsafe(value)).ToScalar() : Math.Truncate(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float RoundToEvenF32(float value) =>
        Sse41.IsSupported ? Vector128.Round(Vector128.CreateScalarUnsafe(value), MidpointRounding.ToEven).ToScalar() : MathF.Round(value, MidpointRounding.ToEven);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double RoundToEvenF64(double value) =>
        Sse41.IsSupported ? Vector128.Round(Vector128.CreateScalarUnsafe(value), MidpointRounding.ToEven).ToScalar() : Math.Round(value, MidpointRounding.ToEven);
}
