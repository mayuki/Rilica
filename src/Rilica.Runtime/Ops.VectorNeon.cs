using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// What Arm64 computes by one instruction and .NET has no method for on all processors: programs ask for these by the
/// intrinsics of <c>arm_neon.h</c>, or are found to compute them (<c>FusedOperations</c> of the compiler). Other processors
/// do them by the steps of Arm's manual.
/// </content>
public static unsafe partial class Ops
{
    // ---- Halves of sums and of differences, which are computed with one more bit ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAverage(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddHalving(left, right)
        : (left & right) + ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorAverage(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddHalving(left, right)
        : (left & right) + ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAverage(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddHalving(left, right)
        : (left & right) + ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAverage(Vector128<int> left, Vector128<int> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddHalving(left, right)
        : (left & right) + ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAverageRounded(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddRoundedHalving(left, right)
        : (left | right) - ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorAverageRounded(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddRoundedHalving(left, right)
        : (left | right) - ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAverageRounded(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddRoundedHalving(left, right)
        : (left | right) - ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAverageRounded(Vector128<int> left, Vector128<int> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddRoundedHalving(left, right)
        : (left | right) - ((left ^ right) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorHalfOfDifference(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedSubtractHalving(left, right)
        : ((left ^ right) >> 1) - (~left & right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorHalfOfDifference(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedSubtractHalving(left, right)
        : ((left ^ right) >> 1) - (~left & right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorHalfOfDifference(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedSubtractHalving(left, right)
        : ((left ^ right) >> 1) - (~left & right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorHalfOfDifference(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedSubtractHalving(left, right)
        : ((left ^ right) >> 1) - (~left & right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorHalfOfDifference(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedSubtractHalving(left, right)
        : ((left ^ right) >> 1) - (~left & right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorHalfOfDifference(Vector128<int> left, Vector128<int> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedSubtractHalving(left, right)
        : ((left ^ right) >> 1) - (~left & right);

    // ---- Differences without their sign ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorAbsoluteDifference(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(left, right)
        : Vector128.Max(left, right) - Vector128.Min(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAbsoluteDifference(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(left, right)
        : Vector128.Max(left, right) - Vector128.Min(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAbsoluteDifference(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(left, right)
        : Vector128.Max(left, right) - Vector128.Min(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorAbsoluteDifference(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(left, right)
        : (Vector128.Max(left, right) - Vector128.Min(left, right)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAbsoluteDifference(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(left, right)
        : (Vector128.Max(left, right) - Vector128.Min(left, right)).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAbsoluteDifference(Vector128<int> left, Vector128<int> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(left, right)
        : (Vector128.Max(left, right) - Vector128.Min(left, right)).AsUInt32();

    // ---- Sums of two elements that follow each other, twice as wide ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddPairsWidened(Vector128<byte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWidening(value)
        : Ssse3.IsSupported ? Ssse3.MultiplyAddAdjacent(value, Vector128<sbyte>.One).AsUInt16()
        : (value.AsUInt16() >> 8) + (value.AsUInt16() & Vector128.Create((ushort)0xFF));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddPairsWidened(Vector128<ushort> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWidening(value)
        : (value.AsUInt32() >> 16) + (value.AsUInt32() & Vector128.Create(0xFFFFu));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorAddPairsWidened(Vector128<uint> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWidening(value)
        : (value.AsUInt64() >> 32) + (value.AsUInt64() & Vector128.Create(0xFFFFFFFFul));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAddPairsWidened(Vector128<sbyte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWidening(value)
        : Ssse3.IsSupported ? Ssse3.MultiplyAddAdjacent(Vector128<byte>.One, value)
        : (value.AsInt16() >> 8) + ((value.AsInt16() << 8) >> 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAddPairsWidened(Vector128<short> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWidening(value)
        : Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(value, Vector128<short>.One)
        : (value.AsInt32() >> 16) + ((value.AsInt32() << 16) >> 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorAddPairsWidened(Vector128<int> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWidening(value)
        : (value.AsInt64() >> 32) + ((value.AsInt64() << 32) >> 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddPairsWidenedAndAdd(Vector128<ushort> sum, Vector128<byte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(sum, value)
        : sum + VectorAddPairsWidened(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddPairsWidenedAndAdd(Vector128<uint> sum, Vector128<ushort> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(sum, value)
        : sum + VectorAddPairsWidened(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorAddPairsWidenedAndAdd(Vector128<ulong> sum, Vector128<uint> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(sum, value)
        : sum + VectorAddPairsWidened(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorAddPairsWidenedAndAdd(Vector128<short> sum, Vector128<sbyte> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(sum, value)
        : sum + VectorAddPairsWidened(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorAddPairsWidenedAndAdd(Vector128<int> sum, Vector128<short> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(sum, value)
        : sum + VectorAddPairsWidened(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorAddPairsWidenedAndAdd(Vector128<long> sum, Vector128<int> value) =>
        AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(sum, value)
        : sum + VectorAddPairsWidened(value);

    // ---- Sums of two elements that follow each other, in the first vector and then in the second ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorAddPairs(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.IsSupported ? AdvSimd.Arm64.AddPairwise(first, second)
        : VectorUnzipEven(first, second) + VectorUnzipOdd(first, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAddPairs(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.IsSupported ? AdvSimd.Arm64.AddPairwise(first, second)
        : VectorUnzipEven(first, second) + VectorUnzipOdd(first, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorAddPairs(Vector128<uint> first, Vector128<uint> second) =>
        AdvSimd.IsSupported ? AdvSimd.Arm64.AddPairwise(first, second)
        : VectorUnzipEven(first, second) + VectorUnzipOdd(first, second);

    // ---- Elements shifted to the right by the same number, to the nearest or for a sum ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRounded(Vector128<byte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<byte>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRounded(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<ushort>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftRightRounded(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<uint>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorShiftRightRounded(Vector128<ulong> value, [ConstantExpected(Min = 1, Max = (byte)63)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<ulong>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorShiftRightRounded(Vector128<sbyte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<sbyte>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftRightRounded(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<short>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorShiftRightRounded(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<int>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorShiftRightRounded(Vector128<long> value, [ConstantExpected(Min = 1, Max = (byte)63)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRounded(value, count)
        : (value >> count) + ((value >> (count - 1)) & Vector128<long>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightAndAdd(Vector128<byte> sum, Vector128<byte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightAndAdd(Vector128<ushort> sum, Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftRightAndAdd(Vector128<uint> sum, Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorShiftRightAndAdd(Vector128<ulong> sum, Vector128<ulong> value, [ConstantExpected(Min = 1, Max = (byte)63)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorShiftRightAndAdd(Vector128<sbyte> sum, Vector128<sbyte> value, [ConstantExpected(Min = 1, Max = (byte)7)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftRightAndAdd(Vector128<short> sum, Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)15)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorShiftRightAndAdd(Vector128<int> sum, Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)31)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticAdd(sum, value, count)
        : sum + (value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorShiftRightAndAdd(Vector128<long> sum, Vector128<long> value, [ConstantExpected(Min = 1, Max = (byte)63)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticAdd(sum, value, count)
        : sum + (value >> count);

    // ---- Elements shifted to the right by the same number, no more than half of their bits, and cut to half of those: of one vector to the lower half, and of two ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightNarrowed(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(value, count).ToVector128Unsafe()
        : Vector128.Narrow(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightNarrowed(Vector128<ushort> first, Vector128<ushort> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingUpper(AdvSimd.ShiftRightLogicalNarrowingLower(first, count), second, count)
        : Vector128.Narrow(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightNarrowed(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(value, count).ToVector128Unsafe()
        : Vector128.Narrow(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightNarrowed(Vector128<uint> first, Vector128<uint> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingUpper(AdvSimd.ShiftRightLogicalNarrowingLower(first, count), second, count)
        : Vector128.Narrow(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftRightNarrowed(Vector128<ulong> value, [ConstantExpected(Min = 1, Max = (byte)32)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(value, count).ToVector128Unsafe()
        : Vector128.Narrow(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftRightNarrowed(Vector128<ulong> first, Vector128<ulong> second, [ConstantExpected(Min = 1, Max = (byte)32)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingUpper(AdvSimd.ShiftRightLogicalNarrowingLower(first, count), second, count)
        : Vector128.Narrow(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRoundedNarrowed(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingLower(value, count).ToVector128Unsafe()
        : VectorShiftRightNarrowed(value + (Vector128<ushort>.One << (count - 1)), count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRoundedNarrowed(Vector128<ushort> first, Vector128<ushort> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingUpper(AdvSimd.ShiftRightLogicalRoundedNarrowingLower(first, count), second, count)
        : VectorShiftRightNarrowed(first + (Vector128<ushort>.One << (count - 1)), second + (Vector128<ushort>.One << (count - 1)), count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRoundedNarrowed(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingLower(value, count).ToVector128Unsafe()
        : VectorShiftRightNarrowed(value + (Vector128<uint>.One << (count - 1)), count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRoundedNarrowed(Vector128<uint> first, Vector128<uint> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingUpper(AdvSimd.ShiftRightLogicalRoundedNarrowingLower(first, count), second, count)
        : VectorShiftRightNarrowed(first + (Vector128<uint>.One << (count - 1)), second + (Vector128<uint>.One << (count - 1)), count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftRightRoundedNarrowed(Vector128<ulong> value, [ConstantExpected(Min = 1, Max = (byte)32)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingLower(value, count).ToVector128Unsafe()
        : VectorShiftRightNarrowed(value + (Vector128<ulong>.One << (count - 1)), count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorShiftRightRoundedNarrowed(Vector128<ulong> first, Vector128<ulong> second, [ConstantExpected(Min = 1, Max = (byte)32)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingUpper(AdvSimd.ShiftRightLogicalRoundedNarrowingLower(first, count), second, count)
        : VectorShiftRightNarrowed(first + (Vector128<ulong>.One << (count - 1)), second + (Vector128<ulong>.One << (count - 1)), count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorShiftRightAndNarrowSaturated(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorShiftRightAndNarrowSaturated(Vector128<short> first, Vector128<short> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateUpper(AdvSimd.ShiftRightArithmeticNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorShiftRightRoundedAndNarrowSaturated(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(VectorShiftRightRounded(value, count), VectorShiftRightRounded(value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorShiftRightRoundedAndNarrowSaturated(Vector128<short> first, Vector128<short> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUpper(AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(VectorShiftRightRounded(first, count), VectorShiftRightRounded(second, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftRightAndNarrowSaturated(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftRightAndNarrowSaturated(Vector128<int> first, Vector128<int> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateUpper(AdvSimd.ShiftRightArithmeticNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftRightRoundedAndNarrowSaturated(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(VectorShiftRightRounded(value, count), VectorShiftRightRounded(value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorShiftRightRoundedAndNarrowSaturated(Vector128<int> first, Vector128<int> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUpper(AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(VectorShiftRightRounded(first, count), VectorShiftRightRounded(second, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightAndNarrowSaturated(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightAndNarrowSaturated(Vector128<ushort> first, Vector128<ushort> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingSaturateUpper(AdvSimd.ShiftRightLogicalNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRoundedAndNarrowSaturated(Vector128<ushort> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(VectorShiftRightRounded(value, count), VectorShiftRightRounded(value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRoundedAndNarrowSaturated(Vector128<ushort> first, Vector128<ushort> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingSaturateUpper(AdvSimd.ShiftRightLogicalRoundedNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(VectorShiftRightRounded(first, count), VectorShiftRightRounded(second, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightAndNarrowSaturated(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightAndNarrowSaturated(Vector128<uint> first, Vector128<uint> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingSaturateUpper(AdvSimd.ShiftRightLogicalNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRoundedAndNarrowSaturated(Vector128<uint> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingSaturateLower(value, count).ToVector128Unsafe()
        : VectorNarrowSaturated(VectorShiftRightRounded(value, count), VectorShiftRightRounded(value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRoundedAndNarrowSaturated(Vector128<uint> first, Vector128<uint> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalRoundedNarrowingSaturateUpper(AdvSimd.ShiftRightLogicalRoundedNarrowingSaturateLower(first, count), second, count)
        : VectorNarrowSaturated(VectorShiftRightRounded(first, count), VectorShiftRightRounded(second, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightAndNarrowToUnsigned(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedLower(value, count).ToVector128Unsafe()
        : VectorNarrowToUnsigned(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightAndNarrowToUnsigned(Vector128<short> first, Vector128<short> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedUpper(AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedLower(first, count), second, count)
        : VectorNarrowToUnsigned(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRoundedAndNarrowToUnsigned(Vector128<short> value, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUnsignedLower(value, count).ToVector128Unsafe()
        : VectorNarrowToUnsigned(VectorShiftRightRounded(value, count), VectorShiftRightRounded(value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorShiftRightRoundedAndNarrowToUnsigned(Vector128<short> first, Vector128<short> second, [ConstantExpected(Min = 1, Max = (byte)8)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUnsignedUpper(AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUnsignedLower(first, count), second, count)
        : VectorNarrowToUnsigned(VectorShiftRightRounded(first, count), VectorShiftRightRounded(second, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightAndNarrowToUnsigned(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedLower(value, count).ToVector128Unsafe()
        : VectorNarrowToUnsigned(value >> count, value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightAndNarrowToUnsigned(Vector128<int> first, Vector128<int> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedUpper(AdvSimd.ShiftRightArithmeticNarrowingSaturateUnsignedLower(first, count), second, count)
        : VectorNarrowToUnsigned(first >> count, second >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRoundedAndNarrowToUnsigned(Vector128<int> value, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUnsignedLower(value, count).ToVector128Unsafe()
        : VectorNarrowToUnsigned(VectorShiftRightRounded(value, count), VectorShiftRightRounded(value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorShiftRightRoundedAndNarrowToUnsigned(Vector128<int> first, Vector128<int> second, [ConstantExpected(Min = 1, Max = (byte)16)] byte count) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUnsignedUpper(AdvSimd.ShiftRightArithmeticRoundedNarrowingSaturateUnsignedLower(first, count), second, count)
        : VectorNarrowToUnsigned(VectorShiftRightRounded(first, count), VectorShiftRightRounded(second, count));

    // ---- Sums of four products of bytes, each group of four to the element in its place ----

    // x64 has one of these with AVX-VNNI: a byte without a sign by one with. The others are that one with a factor moved by
    // 128, and what the move added or took is taken back. Without it every second product is made and then the rest, so that
    // the products of one element are together from the start

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorDotProductAndAdd(Vector128<int> sum, Vector128<sbyte> left, Vector128<sbyte> right) =>
        Dp.IsSupported ? Dp.DotProduct(sum, left, right)
        : AvxVnni.IsSupported
            ? AvxVnni.MultiplyWideningAndAdd(sum, left.AsByte() ^ Vector128.Create((byte)0x80), right) -
                AvxVnni.MultiplyWideningAndAdd(Vector128<int>.Zero, Vector128.Create((byte)0x80), right)
        : Sse2.IsSupported
            ? sum + Sse2.MultiplyAddAdjacent((left.AsInt16() << 8) >> 8, (right.AsInt16() << 8) >> 8) + Sse2.MultiplyAddAdjacent(left.AsInt16() >> 8, right.AsInt16() >> 8)
        : sum + SumOfFour(VectorMultiplyWidened(left, right), VectorMultiplyWidenedUpper(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorDotProductAndAdd(Vector128<uint> sum, Vector128<byte> left, Vector128<byte> right) =>
        Dp.IsSupported ? Dp.DotProduct(sum, left, right)
        : AvxVnni.IsSupported
            ? (AvxVnni.MultiplyWideningAndAdd(sum.AsInt32(), left, (right ^ Vector128.Create((byte)0x80)).AsSByte()) -
                AvxVnni.MultiplyWideningAndAdd(Vector128<int>.Zero, left, Vector128.Create(sbyte.MinValue))).AsUInt32()
        : Sse2.IsSupported
            ? sum + (Sse2.MultiplyAddAdjacent(left.AsInt16() & Vector128.Create((short)0xFF), right.AsInt16() & Vector128.Create((short)0xFF)) +
                Sse2.MultiplyAddAdjacent(left.AsInt16() >>> 8, right.AsInt16() >>> 8)).AsUInt32()
        : sum + VectorAddPairs(VectorAddPairsWidened(VectorMultiplyWidened(left, right)), VectorAddPairsWidened(VectorMultiplyWidenedUpper(left, right)));

    /// <summary>The same of bytes without a sign on the left (which are given as the others are) and with one on the right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMixedDotProductAndAdd(Vector128<int> sum, Vector128<sbyte> left, Vector128<sbyte> right) =>
        Dp.IsSupported ? Dp.DotProduct(sum, left ^ Vector128.Create(sbyte.MinValue), right) - Dp.DotProduct(Vector128<int>.Zero, Vector128.Create(sbyte.MinValue), right)
        : AvxVnni.IsSupported ? AvxVnni.MultiplyWideningAndAdd(sum, left.AsByte(), right)
        : Sse2.IsSupported
            ? sum + Sse2.MultiplyAddAdjacent(left.AsInt16() & Vector128.Create((short)0xFF), (right.AsInt16() << 8) >> 8) +
                Sse2.MultiplyAddAdjacent(left.AsInt16() >>> 8, right.AsInt16() >> 8)
        : sum + SumOfFour(
            Vector128.WidenLower(left.AsByte()).AsInt16() * Vector128.WidenLower(right), Vector128.WidenUpper(left.AsByte()).AsInt16() * Vector128.WidenUpper(right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> SumOfFour(Vector128<short> lower, Vector128<short> upper) =>
        VectorAddPairs(VectorAddPairsWidened(lower).AsUInt32(), VectorAddPairsWidened(upper).AsUInt32()).AsInt32();

    // ---- The higher halves of twice the products, rounded, added to others or taken from them before anything is cut off ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyRoundedHighAndAdd(Vector128<short> sum, Vector128<short> left, Vector128<short> right)
    {
        if (Rdm.IsSupported)
        {
            return Rdm.MultiplyRoundedDoublingAndAddSaturateHigh(sum, left, right);
        }

        var half = Vector128.Create(1 << 14);
        return Vector128.NarrowWithSaturation(
            ((Vector128.WidenLower(sum) << 15) + VectorMultiplyWidened(left, right) + half) >> 15,
            ((Vector128.WidenUpper(sum) << 15) + VectorMultiplyWidenedUpper(left, right) + half) >> 15);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyRoundedHighAndAdd(Vector128<int> sum, Vector128<int> left, Vector128<int> right)
    {
        if (Rdm.IsSupported)
        {
            return Rdm.MultiplyRoundedDoublingAndAddSaturateHigh(sum, left, right);
        }

        var half = Vector128.Create(1L << 30);
        return Vector128.NarrowWithSaturation(
            ((Vector128.WidenLower(sum) << 31) + VectorMultiplyWidened(left, right) + half) >> 31,
            ((Vector128.WidenUpper(sum) << 31) + VectorMultiplyWidenedUpper(left, right) + half) >> 31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyRoundedHighAndSubtract(Vector128<short> sum, Vector128<short> left, Vector128<short> right)
    {
        if (Rdm.IsSupported)
        {
            return Rdm.MultiplyRoundedDoublingAndSubtractSaturateHigh(sum, left, right);
        }

        var half = Vector128.Create(1 << 14);
        return Vector128.NarrowWithSaturation(
            ((Vector128.WidenLower(sum) << 15) - VectorMultiplyWidened(left, right) + half) >> 15,
            ((Vector128.WidenUpper(sum) << 15) - VectorMultiplyWidenedUpper(left, right) + half) >> 15);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyRoundedHighAndSubtract(Vector128<int> sum, Vector128<int> left, Vector128<int> right)
    {
        if (Rdm.IsSupported)
        {
            return Rdm.MultiplyRoundedDoublingAndSubtractSaturateHigh(sum, left, right);
        }

        var half = Vector128.Create(1L << 30);
        return Vector128.NarrowWithSaturation(
            ((Vector128.WidenLower(sum) << 31) - VectorMultiplyWidened(left, right) + half) >> 31,
            ((Vector128.WidenUpper(sum) << 31) - VectorMultiplyWidenedUpper(left, right) + half) >> 31);
    }

    // ---- Tables of two vectors ----

    /// <summary>The bytes of two vectors that others give the numbers of, and zero for a number that there is not.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorLookUp(Vector128<byte> first, Vector128<byte> second, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup((first, second), places)
        : Vector128.Shuffle(first, places) | Vector128.Shuffle(second, places - Vector128.Create((byte)16));

    /// <summary>The same with places that are constants: with those of each vector by itself as well, where all ones are no place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorLookUp(
        Vector128<byte> first, Vector128<byte> second, Vector128<byte> places, Vector128<byte> inFirst, Vector128<byte> inSecond) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup((first, second), places)
        : Ssse3.IsSupported ? Ssse3.Shuffle(first, inFirst) | Ssse3.Shuffle(second, inSecond)
        : Vector128.Shuffle(first, inFirst) | Vector128.Shuffle(second, inSecond);
}
