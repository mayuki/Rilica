using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// <para>
/// Products and sums that are rounded once (<c>llvm.fma</c>). .NET's own methods are one instruction where the processor has it and the compiler
/// of the CIL knows. Native AOT compiles for every x64 processor unless it is told otherwise (<c>IlcInstructionSet</c>), and has
/// <c>Fma.IsSupported</c> for a constant <c>false</c> then, on every machine. What .NET's methods do there is a call of the C library for each
/// element, and the elements go to it and come back through memory, in pieces of another size than they are read in: FLAC's and Opus's functions
/// with <c>vfmaq_f32</c> took 4 to 8 times as long as by the JIT.
/// </para>
/// <para>
/// So floats are computed as doubles there, the products of doubles that are floats (<c>OfFloats</c>) are added as any others, and other
/// doubles go to the C library in registers.
/// </para>
/// </content>
public static unsafe partial class Ops
{
    /// <summary>Whether the processor may be asked for a product and a sum rounded once. An x64 processor without it is one that Native AOT compiles for.</summary>
    private static bool FusesProducts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Fma.IsSupported || !Sse2.IsSupported;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float MultiplyAddF32(float left, float right, float addend) =>
        FusesProducts ? MathF.FusedMultiplyAdd(left, right, addend) : MultiplyAddByDoubles(left, right, addend);

    public static double MultiplyAddF64(double left, double right, double addend) => Math.FusedMultiplyAdd(left, right, addend);

    /// <summary>The same where both factors are floats: their product has all its digits, so that only the sum is rounded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double MultiplyAddOfFloatsF64(double left, double right, double addend) =>
        FusesProducts ? Math.FusedMultiplyAdd(left, right, addend) : (left * right) + addend;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> VectorMultiplyAdd(Vector128<float> left, Vector128<float> right, Vector128<float> addend) =>
        FusesProducts ? Vector128.FusedMultiplyAdd(left, right, addend) : MultiplyAddByDoubles(left, right, addend);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<double> VectorMultiplyAdd(Vector128<double> left, Vector128<double> right, Vector128<double> addend) =>
        FusesProducts ? Vector128.FusedMultiplyAdd(left, right, addend)
        : Vector128.Create(
            Math.FusedMultiplyAdd(left.ToScalar(), right.ToScalar(), addend.ToScalar()),
            Math.FusedMultiplyAdd(left.GetElement(1), right.GetElement(1), addend.GetElement(1)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<double> VectorMultiplyAddOfFloats(Vector128<double> left, Vector128<double> right, Vector128<double> addend) =>
        FusesProducts ? Vector128.FusedMultiplyAdd(left, right, addend) : (left * right) + addend;

    // (wider ones are done in halves where the compiler of the CIL has no such vectors)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> VectorMultiplyAdd(Vector256<float> left, Vector256<float> right, Vector256<float> addend) =>
        Vector256.IsHardwareAccelerated ? Vector256.FusedMultiplyAdd(left, right, addend)
        : Vector256.Create(
            VectorMultiplyAdd(left.GetLower(), right.GetLower(), addend.GetLower()),
            VectorMultiplyAdd(left.GetUpper(), right.GetUpper(), addend.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<double> VectorMultiplyAdd(Vector256<double> left, Vector256<double> right, Vector256<double> addend) =>
        Vector256.IsHardwareAccelerated ? Vector256.FusedMultiplyAdd(left, right, addend)
        : Vector256.Create(
            VectorMultiplyAdd(left.GetLower(), right.GetLower(), addend.GetLower()),
            VectorMultiplyAdd(left.GetUpper(), right.GetUpper(), addend.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> VectorMultiplyAdd(Vector512<float> left, Vector512<float> right, Vector512<float> addend) =>
        Vector512.IsHardwareAccelerated ? Vector512.FusedMultiplyAdd(left, right, addend)
        : Vector512.Create(
            VectorMultiplyAdd(left.GetLower(), right.GetLower(), addend.GetLower()),
            VectorMultiplyAdd(left.GetUpper(), right.GetUpper(), addend.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> VectorMultiplyAdd(Vector512<double> left, Vector512<double> right, Vector512<double> addend) =>
        Vector512.IsHardwareAccelerated ? Vector512.FusedMultiplyAdd(left, right, addend)
        : Vector512.Create(
            VectorMultiplyAdd(left.GetLower(), right.GetLower(), addend.GetLower()),
            VectorMultiplyAdd(left.GetUpper(), right.GetUpper(), addend.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<double> VectorMultiplyAddOfFloats(Vector256<double> left, Vector256<double> right, Vector256<double> addend) =>
        FusesProducts ? VectorMultiplyAdd(left, right, addend) : (left * right) + addend;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> VectorMultiplyAddOfFloats(Vector512<double> left, Vector512<double> right, Vector512<double> addend) =>
        FusesProducts ? VectorMultiplyAdd(left, right, addend) : (left * right) + addend;

    /// <summary>The products and sums of floats, computed as doubles.</summary>
    /// <remarks>
    /// A double has all digits of the product of two floats, so only the sum is rounded: to a double, and that to a float. This is another number
    /// than the sum rounded at once only where the double is just between two floats, which its digits beyond those of a float say, or
    /// where the float has fewer digits than others, near zero. Those are left to the C library.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<float> MultiplyAddByDoubles(Vector128<float> left, Vector128<float> right, Vector128<float> addend)
    {
        var lower = (Vector128.WidenLower(left) * Vector128.WidenLower(right)) + Vector128.WidenLower(addend);
        var upper = (Vector128.WidenUpper(left) * Vector128.WidenUpper(right)) + Vector128.WidenUpper(addend);
        var lastDigits = Sse.Shuffle(lower.AsSingle(), upper.AsSingle(), 0b10_00_10_00).AsInt32();
        var sizes = Sse.Shuffle(lower.AsSingle(), upper.AsSingle(), 0b11_01_11_01).AsInt32() & Vector128.Create(int.MaxValue);
        var isBetween = Vector128.Equals(lastDigits & Vector128.Create(0x1FFFFFFF), Vector128.Create(0x10000000));

        // (2 to the power of -126, the least float with all digits. A sum that is zero is so without being rounded)
        var isSmall = Vector128.GreaterThan(Vector128.Create(0x38100000), sizes) & Vector128.GreaterThan(sizes, Vector128<int>.Zero);
        return (isBetween | isSmall) == Vector128<int>.Zero ? Vector128.Narrow(lower, upper) : MultiplyAddEach(left, right, addend);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<float> MultiplyAddEach(Vector128<float> left, Vector128<float> right, Vector128<float> addend) =>
        Vector128.Create(
            MathF.FusedMultiplyAdd(left.ToScalar(), right.ToScalar(), addend.ToScalar()),
            MathF.FusedMultiplyAdd(left.GetElement(1), right.GetElement(1), addend.GetElement(1)),
            MathF.FusedMultiplyAdd(left.GetElement(2), right.GetElement(2), addend.GetElement(2)),
            MathF.FusedMultiplyAdd(left.GetElement(3), right.GetElement(3), addend.GetElement(3)));

    /// <summary>The same of one product.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float MultiplyAddByDoubles(float left, float right, float addend)
    {
        double sum = ((double)left * right) + addend;
        return (BitConverter.DoubleToUInt64Bits(sum) & 0x1FFFFFFF) != 0x10000000 && (Math.Abs(sum) >= 1.1754943508222875e-38 || sum == 0)
            ? (float)sum : MathF.FusedMultiplyAdd(left, right, addend);
    }
}
