using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

/// <content>
/// Two or three steps on vectors that Arm64 has one instruction for: elements that are widened for a sum or a product, and
/// a product that is added. A processor of x64 has none for them, and does here what the JIT makes of the steps by
/// themselves. The JIT does not put them together for Arm64 (<c>FusedOperations</c> of the compiler finds them).
/// </content>
public static unsafe partial class Ops
{
    // ---- Elements that are widened, and added to others or taken from them ----
    // (of two that are both widened, the lower ones take two instructions and not one: for AddWideningLower and
    // SubtractWideningLower of two Vector64 the JIT of .NET 11.0 takes away their GetLower and then, by the operands' type,
    // the instruction of AddWideningLower(Vector128, Vector64): LowerHWIntrinsic of lowerarmarch.cpp, genHWIntrinsic. The other
    // way round a Vector64 that is made a Vector128 only for the sum of VectorAddWidened gives that of two Vector64: the
    // compiler does not call it for such, FusedOperations.IsOfHalf)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddWidened(Vector128<ushort> sum, Vector128<byte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(sum, value.GetLower())
        : sum + Vector128.WidenLower(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddWidened(Vector128<uint> sum, Vector128<ushort> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(sum, value.GetLower())
        : sum + Vector128.WidenLower(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorAddWidened(Vector128<ulong> sum, Vector128<uint> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(sum, value.GetLower())
        : sum + Vector128.WidenLower(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAddWidened(Vector128<short> sum, Vector128<sbyte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(sum, value.GetLower())
        : sum + Vector128.WidenLower(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAddWidened(Vector128<int> sum, Vector128<short> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(sum, value.GetLower())
        : sum + Vector128.WidenLower(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorAddWidened(Vector128<long> sum, Vector128<int> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(sum, value.GetLower())
        : sum + Vector128.WidenLower(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddWidenedUpper(Vector128<ushort> sum, Vector128<byte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(sum, value)
        : sum + VectorWidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddWidenedUpper(Vector128<uint> sum, Vector128<ushort> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(sum, value)
        : sum + VectorWidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorAddWidenedUpper(Vector128<ulong> sum, Vector128<uint> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(sum, value)
        : sum + VectorWidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAddWidenedUpper(Vector128<short> sum, Vector128<sbyte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(sum, value)
        : sum + VectorWidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAddWidenedUpper(Vector128<int> sum, Vector128<short> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(sum, value)
        : sum + VectorWidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorAddWidenedUpper(Vector128<long> sum, Vector128<int> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(sum, value)
        : sum + VectorWidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorAddWidened(Vector256<ushort> sum, Vector128<byte> value) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(sum.GetLower(), value.GetLower()),
            AdvSimd.AddWideningUpper(sum.GetUpper(), value))
        : sum + Vector256.WidenLower(value.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorAddWidened(Vector256<uint> sum, Vector128<ushort> value) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(sum.GetLower(), value.GetLower()),
            AdvSimd.AddWideningUpper(sum.GetUpper(), value))
        : sum + Vector256.WidenLower(value.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ulong> VectorAddWidened(Vector256<ulong> sum, Vector128<uint> value) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(sum.GetLower(), value.GetLower()),
            AdvSimd.AddWideningUpper(sum.GetUpper(), value))
        : sum + Vector256.WidenLower(value.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorAddWidened(Vector256<short> sum, Vector128<sbyte> value) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(sum.GetLower(), value.GetLower()),
            AdvSimd.AddWideningUpper(sum.GetUpper(), value))
        : sum + Vector256.WidenLower(value.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorAddWidened(Vector256<int> sum, Vector128<short> value) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(sum.GetLower(), value.GetLower()),
            AdvSimd.AddWideningUpper(sum.GetUpper(), value))
        : sum + Vector256.WidenLower(value.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<long> VectorAddWidened(Vector256<long> sum, Vector128<int> value) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(sum.GetLower(), value.GetLower()),
            AdvSimd.AddWideningUpper(sum.GetUpper(), value))
        : sum + Vector256.WidenLower(value.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddBothWidened(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) + Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddBothWidened(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) + Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAddBothWidened(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) + Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAddBothWidened(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) + Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddBothWidenedUpper(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(left, right)
        : VectorWidenUpper(left) + VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddBothWidenedUpper(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(left, right)
        : VectorWidenUpper(left) + VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAddBothWidenedUpper(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(left, right)
        : VectorWidenUpper(left) + VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAddBothWidenedUpper(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.AddWideningUpper(left, right)
        : VectorWidenUpper(left) + VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorAddBothWidened256(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.AddWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) + Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorAddBothWidened256(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.AddWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) + Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorAddBothWidened256(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.AddWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) + Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorAddBothWidened256(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.AddWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.AddWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) + Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSubtractBothWidened(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) - Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSubtractBothWidened(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) - Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorSubtractBothWidened(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) - Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSubtractBothWidened(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower())
        : Vector128.WidenLower(left) - Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSubtractBothWidenedUpper(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningUpper(left, right)
        : VectorWidenUpper(left) - VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSubtractBothWidenedUpper(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningUpper(left, right)
        : VectorWidenUpper(left) - VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorSubtractBothWidenedUpper(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningUpper(left, right)
        : VectorWidenUpper(left) - VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSubtractBothWidenedUpper(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.SubtractWideningUpper(left, right)
        : VectorWidenUpper(left) - VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorSubtractBothWidened256(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.SubtractWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) - Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorSubtractBothWidened256(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.SubtractWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) - Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorSubtractBothWidened256(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.SubtractWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) - Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorSubtractBothWidened256(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.SubtractWideningLower(Vector128.WidenLower(left), right.GetLower()),
            AdvSimd.SubtractWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) - Vector256.WidenLower(right.ToVector256Unsafe());

    // ---- Elements that are widened and shifted to the left, by less than they had bits ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftLeftWidened(Vector128<byte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningLower(value.GetLower(), count)
        : Vector128.WidenLower(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftLeftWidened(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningLower(value.GetLower(), count)
        : Vector128.WidenLower(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorShiftLeftWidened(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningLower(value.GetLower(), count)
        : Vector128.WidenLower(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftLeftWidened(Vector128<sbyte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningLower(value.GetLower(), count)
        : Vector128.WidenLower(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorShiftLeftWidened(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningLower(value.GetLower(), count)
        : Vector128.WidenLower(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorShiftLeftWidened(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningLower(value.GetLower(), count)
        : Vector128.WidenLower(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftLeftWidenedUpper(Vector128<byte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningUpper(value, count)
        : VectorWidenUpper(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftLeftWidenedUpper(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningUpper(value, count)
        : VectorWidenUpper(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorShiftLeftWidenedUpper(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningUpper(value, count)
        : VectorWidenUpper(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftLeftWidenedUpper(Vector128<sbyte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningUpper(value, count)
        : VectorWidenUpper(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorShiftLeftWidenedUpper(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningUpper(value, count)
        : VectorWidenUpper(value) << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorShiftLeftWidenedUpper(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftLeftLogicalWideningUpper(value, count)
        : VectorWidenUpper(value) << count;

    // ---- Products twice as wide ----
    // (a constant is given in both widths, since the JIT does not widen one by itself; those of 16 bits: Ops.VectorProducts.cs)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidened(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidened(Vector128<byte> left, Vector128<byte> right, Vector128<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidened(left, right)
        : Vector128.WidenLower(left) * wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidened(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidened(Vector128<sbyte> left, Vector128<sbyte> right, Vector128<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidened(left, right)
        : Vector128.WidenLower(left) * wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedUpper(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpper(left, right)
        : VectorWidenUpper(left) * VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedUpper(Vector128<byte> left, Vector128<byte> right, Vector128<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedUpper(left, right)
        : VectorWidenUpper(left) * wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedUpper(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpper(left, right)
        : VectorWidenUpper(left) * VectorWidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedUpper(Vector128<sbyte> left, Vector128<sbyte> right, Vector128<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedUpper(left, right)
        : VectorWidenUpper(left) * wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyWidened256(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) * Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyWidened256(Vector128<byte> left, Vector128<byte> right, Vector256<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidened256(left, right)
        : Vector256.WidenLower(left.ToVector256Unsafe()) * wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyWidened256(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpper(left, right))
        : Vector256.WidenLower(left.ToVector256Unsafe()) * Vector256.WidenLower(right.ToVector256Unsafe());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyWidened256(Vector128<sbyte> left, Vector128<sbyte> right, Vector256<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidened256(left, right)
        : Vector256.WidenLower(left.ToVector256Unsafe()) * wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyWidened256(Vector128<ushort> left, Vector128<ushort> right, Vector256<uint> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidened256(left, right)
        : Vector256.WidenLower(left.ToVector256Unsafe()) * wide;

    // ---- Products that are added to a sum or taken from it ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedAndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndAdd(sum, left.GetLower(), right.GetLower())
        : sum + VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedAndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right, Vector128<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyWidenedAndAdd(Vector128<uint> sum, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndAdd(sum, left.GetLower(), right.GetLower())
        : sum + VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedAndAdd(Vector128<short> sum, Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndAdd(sum, left.GetLower(), right.GetLower())
        : sum + VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedAndAdd(Vector128<short> sum, Vector128<sbyte> left, Vector128<sbyte> right, Vector128<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedAndAdd(Vector128<int> sum, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndAdd(sum, left.GetLower(), right.GetLower())
        : sum + VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedAndAdd(Vector128<int> sum, Vector128<short> left, Vector128<short> right, Vector128<int> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedUpperAndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(sum, left, right)
        : sum + VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedUpperAndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right, Vector128<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedUpperAndAdd(sum, left, right)
        : sum + VectorMultiplyWidenedUpper(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyWidenedUpperAndAdd(Vector128<uint> sum, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(sum, left, right)
        : sum + VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedUpperAndAdd(Vector128<short> sum, Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(sum, left, right)
        : sum + VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedUpperAndAdd(Vector128<short> sum, Vector128<sbyte> left, Vector128<sbyte> right, Vector128<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedUpperAndAdd(sum, left, right)
        : sum + VectorMultiplyWidenedUpper(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedUpperAndAdd(Vector128<int> sum, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(sum, left, right)
        : sum + VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyWidenedAndAdd(Vector256<ushort> sum, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndAdd(sum.GetUpper(), left, right))
        : sum + VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyWidenedAndAdd(Vector256<ushort> sum, Vector128<byte> left, Vector128<byte> right, Vector256<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyWidenedAndAdd(Vector256<uint> sum, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndAdd(sum.GetUpper(), left, right))
        : sum + VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyWidenedAndAdd(Vector256<uint> sum, Vector128<ushort> left, Vector128<ushort> right, Vector256<uint> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyWidenedAndAdd(Vector256<short> sum, Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndAdd(sum.GetUpper(), left, right))
        : sum + VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyWidenedAndAdd(Vector256<short> sum, Vector128<sbyte> left, Vector128<sbyte> right, Vector256<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyWidenedAndAdd(Vector256<int> sum, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndAdd(sum.GetUpper(), left, right))
        : sum + VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyWidenedAndAdd(Vector256<int> sum, Vector128<short> left, Vector128<short> right, Vector256<int> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndAdd(sum, left, right)
        : sum + VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedAndSubtract(Vector128<ushort> number, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndSubtract(number, left.GetLower(), right.GetLower())
        : number - VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedAndSubtract(Vector128<ushort> number, Vector128<byte> left, Vector128<byte> right, Vector128<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyWidenedAndSubtract(Vector128<uint> number, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndSubtract(number, left.GetLower(), right.GetLower())
        : number - VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedAndSubtract(Vector128<short> number, Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndSubtract(number, left.GetLower(), right.GetLower())
        : number - VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedAndSubtract(Vector128<short> number, Vector128<sbyte> left, Vector128<sbyte> right, Vector128<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedAndSubtract(Vector128<int> number, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndSubtract(number, left.GetLower(), right.GetLower())
        : number - VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedAndSubtract(Vector128<int> number, Vector128<short> left, Vector128<short> right, Vector128<int> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedUpperAndSubtract(Vector128<ushort> number, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndSubtract(number, left, right)
        : number - VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyWidenedUpperAndSubtract(Vector128<ushort> number, Vector128<byte> left, Vector128<byte> right, Vector128<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedUpperAndSubtract(number, left, right)
        : number - VectorMultiplyWidenedUpper(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyWidenedUpperAndSubtract(Vector128<uint> number, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndSubtract(number, left, right)
        : number - VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedUpperAndSubtract(Vector128<short> number, Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndSubtract(number, left, right)
        : number - VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyWidenedUpperAndSubtract(Vector128<short> number, Vector128<sbyte> left, Vector128<sbyte> right, Vector128<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedUpperAndSubtract(number, left, right)
        : number - VectorMultiplyWidenedUpper(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedUpperAndSubtract(Vector128<int> number, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndSubtract(number, left, right)
        : number - VectorMultiplyWidenedUpper(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyWidenedAndSubtract(Vector256<ushort> number, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndSubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndSubtract(number.GetUpper(), left, right))
        : number - VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyWidenedAndSubtract(Vector256<ushort> number, Vector128<byte> left, Vector128<byte> right, Vector256<ushort> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyWidenedAndSubtract(Vector256<uint> number, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndSubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndSubtract(number.GetUpper(), left, right))
        : number - VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyWidenedAndSubtract(Vector256<uint> number, Vector128<ushort> left, Vector128<ushort> right, Vector256<uint> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyWidenedAndSubtract(Vector256<short> number, Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndSubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndSubtract(number.GetUpper(), left, right))
        : number - VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyWidenedAndSubtract(Vector256<short> number, Vector128<sbyte> left, Vector128<sbyte> right, Vector256<short> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyWidenedAndSubtract(Vector256<int> number, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyWideningLowerAndSubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyWideningUpperAndSubtract(number.GetUpper(), left, right))
        : number - VectorMultiplyWidened256(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyWidenedAndSubtract(Vector256<int> number, Vector128<short> left, Vector128<short> right, Vector256<int> wide) =>
        AdvSimd.IsSupported ? VectorMultiplyWidenedAndSubtract(number, left, right)
        : number - VectorMultiplyWidened256(left, right, wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorMultiplyAndAdd(Vector128<byte> sum, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyAdd(sum, left, right)
        : sum + (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> VectorMultiplyAndAdd(Vector256<byte> sum, Vector256<byte> left, Vector256<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyAdd(sum.GetUpper(), left.GetUpper(), right.GetUpper()))
        : sum + (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyAndAdd(Vector128<ushort> sum, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyAdd(sum, left, right)
        : sum + (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyAndAdd(Vector256<ushort> sum, Vector256<ushort> left, Vector256<ushort> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyAdd(sum.GetUpper(), left.GetUpper(), right.GetUpper()))
        : sum + (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyAndAdd(Vector128<uint> sum, Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyAdd(sum, left, right)
        : sum + (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyAndAdd(Vector256<uint> sum, Vector256<uint> left, Vector256<uint> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplyAdd(sum.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplyAdd(sum.GetUpper(), left.GetUpper(), right.GetUpper()))
        : sum + (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorMultiplyAndSubtract(Vector128<byte> number, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplySubtract(number, left, right)
        : number - (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> VectorMultiplyAndSubtract(Vector256<byte> number, Vector256<byte> left, Vector256<byte> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplySubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplySubtract(number.GetUpper(), left.GetUpper(), right.GetUpper()))
        : number - (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyAndSubtract(Vector128<ushort> number, Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplySubtract(number, left, right)
        : number - (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyAndSubtract(Vector256<ushort> number, Vector256<ushort> left, Vector256<ushort> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplySubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplySubtract(number.GetUpper(), left.GetUpper(), right.GetUpper()))
        : number - (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyAndSubtract(Vector128<uint> number, Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplySubtract(number, left, right)
        : number - (left * right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyAndSubtract(Vector256<uint> number, Vector256<uint> left, Vector256<uint> right) =>
        AdvSimd.IsSupported ? Vector256.Create(
            AdvSimd.MultiplySubtract(number.GetLower(), left.GetLower(), right.GetLower()),
            AdvSimd.MultiplySubtract(number.GetUpper(), left.GetUpper(), right.GetUpper()))
        : number - (left * right);
}
