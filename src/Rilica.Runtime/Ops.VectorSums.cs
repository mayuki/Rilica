using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// Sums of the elements of a vector, or of the products of two vectors' elements, in fewer elements that are wider: for loops
/// that add up all there is (<c>ElementSums</c> of the compiler), which do not say which of them an element is added to. What
/// is right in any way of putting them together is done in the one that the processor has.
/// </content>
public static unsafe partial class Ops
{
    // ---- Bytes ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSumOfBytes(Vector128<byte> value) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(value, Vector128<byte>.Zero).AsUInt32()
        : VectorAddPairsWidened(VectorAddPairsWidened(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSumOfBytesAndAdd(Vector128<uint> sum, Vector128<byte> value) =>
        Dp.IsSupported ? Dp.DotProduct(sum, value, Vector128<byte>.One)
        : Sse2.IsSupported ? sum + VectorSumOfBytes(value)
        : VectorAddPairsWidenedAndAdd(sum, VectorAddPairsWidened(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfBytes(Vector128<sbyte> value) => VectorAddPairsWidened(VectorAddPairsWidened(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfBytesAndAdd(Vector128<int> sum, Vector128<sbyte> value) =>
        Dp.IsSupported ? Dp.DotProduct(sum, value, Vector128<sbyte>.One)
        : VectorAddPairsWidenedAndAdd(sum, VectorAddPairsWidened(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorSumOfBytesTo64(Vector128<byte> value) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(value, Vector128<byte>.Zero).AsUInt64()
        : VectorAddPairsWidened(VectorSumOfBytes(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorSumOfBytesTo64AndAdd(Vector128<ulong> sum, Vector128<byte> value) =>
        Sse2.IsSupported ? sum + VectorSumOfBytesTo64(value)
        : VectorAddPairsWidenedAndAdd(sum, VectorSumOfBytes(value));

    // ---- How far bytes are from others ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSumOfDifferences(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(left, right).AsUInt32()
        : VectorSumOfBytes(VectorAbsoluteDifference(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSumOfDifferencesAndAdd(Vector128<uint> sum, Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? sum + VectorSumOfDifferences(left, right)
        : VectorSumOfBytesAndAdd(sum, VectorAbsoluteDifference(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorSumOfDifferencesTo64(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(left, right).AsUInt64()
        : VectorSumOfBytesTo64(VectorAbsoluteDifference(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorSumOfDifferencesTo64AndAdd(Vector128<ulong> sum, Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? sum + VectorSumOfDifferencesTo64(left, right)
        : VectorSumOfBytesTo64AndAdd(sum, VectorAbsoluteDifference(left, right));

    // The same in eight sums of 16 bits, and all of those as one number: of 16 bytes, of the lower 8, or of the lower 4, where it does not matter
    // what the vectors have above them. x64 has one sum for 8 bytes, which is in the lowest of four elements

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSumOfDifferencesTo16(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(left, right)
        : AdvSimd.IsSupported ? AdvSimd.AbsoluteDifferenceWideningUpperAndAdd(VectorSumOfDifferencesOf8To16(left, right), left, right)
        : VectorAddPairsWidened(VectorAbsoluteDifference(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSumOfDifferencesTo16AndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifferenceWideningUpperAndAdd(VectorSumOfDifferencesOf8To16AndAdd(sum, left, right), left, right)
        : sum + VectorSumOfDifferencesTo16(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSumOfDifferencesOf8To16(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(left, right)
        : AdvSimd.IsSupported ? AdvSimd.AbsoluteDifferenceWideningLower(left.GetLower(), right.GetLower())
        : Vector128.WidenLower(VectorAbsoluteDifference(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSumOfDifferencesOf8To16AndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.AbsoluteDifferenceWideningLowerAndAdd(sum, left.GetLower(), right.GetLower())
        : sum + VectorSumOfDifferencesOf8To16(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSumOfDifferencesOf4To16(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.SumAbsoluteDifferences(FourAndFour(left, left), FourAndFour(right, left))
        : VectorSumOfDifferencesOf8To16(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorSumOfDifferencesOf4To16AndAdd(Vector128<ushort> sum, Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? sum + VectorSumOfDifferencesOf4To16(left, right)
        : VectorSumOfDifferencesOf8To16AndAdd(sum, left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorSumOfAll(Vector128<ushort> sums) =>
        Sse2.IsSupported ? Sse2.ConvertToUInt32(sums.AsUInt32() + Sse2.UnpackHigh(sums.AsUInt64(), sums.AsUInt64()).AsUInt32())
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.AddAcrossWidening(sums).ToScalar()
        : Vector128.Sum(Vector128.WidenLower(sums) + Vector128.WidenUpper(sums));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorSumOfAllOf8(Vector128<ushort> sums) =>
        Sse2.IsSupported ? Sse2.ConvertToUInt32(sums.AsUInt32()) : VectorSumOfAll(sums);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorSumOfAllOf4(Vector128<ushort> sums) =>
        Sse2.IsSupported ? Sse2.ConvertToUInt32(sums.AsUInt32())
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.AddAcrossWidening(sums.GetLower()).ToScalar()
        : Vector128.Sum(Vector128.WidenLower(sums));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorSumOfAllDifferences(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.AddAcrossWidening(AdvSimd.AbsoluteDifference(left, right)).ToScalar()
        : VectorSumOfAll(VectorSumOfDifferencesTo16(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorSumOfAllDifferencesOf8(Vector128<byte> left, Vector128<byte> right) => VectorSumOfAllOf8(VectorSumOfDifferencesOf8To16(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorSumOfAllDifferencesOf4(Vector128<byte> left, Vector128<byte> right) => VectorSumOfAllOf4(VectorSumOfDifferencesOf4To16(left, right));

    /// <summary>The lower four bytes of two vectors after each other.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> FourAndFour(Vector128<byte> first, Vector128<byte> second) =>
        Sse2.UnpackLow(first.AsUInt32(), second.AsUInt32()).AsByte();

    // ---- Products of bytes ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSumOfByteProducts(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? VectorSumOfByteProductsAndAdd(Vector128<uint>.Zero, left, right)
        : Avx2.IsSupported ? BothHalves(Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(left), Avx2.ConvertToVector256Int16(right))).AsUInt32()
        : (VectorSumOfProductPairs(Vector128.WidenLower(left).AsInt16(), Vector128.WidenLower(right).AsInt16()) +
            VectorSumOfProductPairs(Vector128.WidenUpper(left).AsInt16(), Vector128.WidenUpper(right).AsInt16())).AsUInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorSumOfByteProductsAndAdd(Vector128<uint> sum, Vector128<byte> left, Vector128<byte> right) =>
        Dp.IsSupported ? Dp.DotProduct(sum, left, right)
        : AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(
            AdvSimd.AddPairwiseWideningAndAdd(sum, AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())), AdvSimd.MultiplyWideningUpper(left, right))
        : sum + VectorSumOfByteProducts(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfByteProducts(Vector128<sbyte> left, Vector128<sbyte> right) =>
        AdvSimd.IsSupported ? VectorSumOfByteProductsAndAdd(Vector128<int>.Zero, left, right)
        : Avx2.IsSupported ? BothHalves(Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(left), Avx2.ConvertToVector256Int16(right)))
        : VectorSumOfProductPairs(Vector128.WidenLower(left), Vector128.WidenLower(right)) +
            VectorSumOfProductPairs(Vector128.WidenUpper(left), Vector128.WidenUpper(right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfByteProductsAndAdd(Vector128<int> sum, Vector128<sbyte> left, Vector128<sbyte> right) =>
        Dp.IsSupported ? Dp.DotProduct(sum, left, right)
        : AdvSimd.IsSupported ? AdvSimd.AddPairwiseWideningAndAdd(
            AdvSimd.AddPairwiseWideningAndAdd(sum, AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())), AdvSimd.MultiplyWideningUpper(left, right))
        : sum + VectorSumOfByteProducts(left, right);

    // ---- Products of 16 bits with a sign ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductPairs(Vector128<short> left, Vector128<short> right) =>
        Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(left, right)
        : AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()), left, right)
        : (Vector128.WidenLower(left) * Vector128.WidenLower(right)) + (Vector128.WidenUpper(left) * Vector128.WidenUpper(right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductPairsAndAdd(Vector128<int> sum, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(sum, left.GetLower(), right.GetLower()), left, right)
        : sum + VectorSumOfProductPairs(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> BothHalves(Vector256<int> value) => value.GetLower() + value.GetUpper();
}
