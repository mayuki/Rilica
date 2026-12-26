using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// Products of which a vector has other elements than what is multiplied, and elements cut in half without a wrap. A
/// program says them with elements twice as wide, which every target has. A processor of x64 takes several instructions
/// for the product of those, and has one for some of what is meant. Where only vectors of 128 bits are accelerated, wider
/// ones are done in halves.
/// </content>
public static unsafe partial class Ops
{
    // ---- The higher halves of the products ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHigh(Vector128<short> left, Vector128<short> right) =>
        Sse2.IsSupported ? Sse2.MultiplyHigh(left, right)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(
            AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()).AsInt16(), AdvSimd.MultiplyWideningUpper(left, right).AsInt16())
        : Vector128.Narrow(
            (Vector128.WidenLower(left) * Vector128.WidenLower(right)) >> 16, (Vector128.WidenUpper(left) * Vector128.WidenUpper(right)) >> 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyHigh(Vector128<ushort> left, Vector128<ushort> right) =>
        Sse2.IsSupported ? Sse2.MultiplyHigh(left, right)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(
            AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()).AsUInt16(), AdvSimd.MultiplyWideningUpper(left, right).AsUInt16())
        : Vector128.Narrow(
            (Vector128.WidenLower(left) * Vector128.WidenLower(right)) >>> 16, (Vector128.WidenUpper(left) * Vector128.WidenUpper(right)) >>> 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> VectorMultiplyHigh(Vector256<short> left, Vector256<short> right) =>
        Avx2.IsSupported ? Avx2.MultiplyHigh(left, right)
        : Vector256.Create(VectorMultiplyHigh(left.GetLower(), right.GetLower()), VectorMultiplyHigh(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorMultiplyHigh(Vector256<ushort> left, Vector256<ushort> right) =>
        Avx2.IsSupported ? Avx2.MultiplyHigh(left, right)
        : Vector256.Create(VectorMultiplyHigh(left.GetLower(), right.GetLower()), VectorMultiplyHigh(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<short> VectorMultiplyHigh(Vector512<short> left, Vector512<short> right) =>
        Avx512BW.IsSupported ? Avx512BW.MultiplyHigh(left, right)
        : Vector512.Create(VectorMultiplyHigh(left.GetLower(), right.GetLower()), VectorMultiplyHigh(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<ushort> VectorMultiplyHigh(Vector512<ushort> left, Vector512<ushort> right) =>
        Avx512BW.IsSupported ? Avx512BW.MultiplyHigh(left, right)
        : Vector512.Create(VectorMultiplyHigh(left.GetLower(), right.GetLower()), VectorMultiplyHigh(left.GetUpper(), right.GetUpper()));

    /// <summary>The first four higher halves, where there are no others.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHighOfFour(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()), 16).ToVector128Unsafe()
        : VectorMultiplyHigh(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMultiplyHighOfFour(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()), 16).ToVector128Unsafe()
        : VectorMultiplyHigh(left, right);

    // ---- Those of a product of which one factor is never the least number, which Arm64 has only for twice the product ----

    /// <summary>The higher halves of products with a number that is twice another, which is given as well.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHighByTwice(Vector128<short> value, Vector128<short> number, Vector128<short> twice) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyDoublingSaturateHigh(value, number) : VectorMultiplyHigh(value, twice);

    /// <summary>The same where twice the number is 65536 too much for 16 bits: that is the value once more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHighByTwiceAndAdd(Vector128<short> value, Vector128<short> number, Vector128<short> twice) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyDoublingSaturateHigh(value, number) : VectorMultiplyHigh(value, twice) + value;

    /// <summary>The same where twice the number is 65536 too little.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHighByTwiceAndSubtract(Vector128<short> value, Vector128<short> number, Vector128<short> twice) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyDoublingSaturateHigh(value, number) : VectorMultiplyHigh(value, twice) - value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHighOfOthers(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmetic(AdvSimd.MultiplyDoublingSaturateHigh(left, right), 1) : VectorMultiplyHigh(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyHighOfOthersAndAdd(Vector128<short> sum, Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightArithmeticAdd(sum, AdvSimd.MultiplyDoublingSaturateHigh(left, right), 1)
        : sum + VectorMultiplyHigh(left, right);

    // ---- Those of twice the products: sqdmulh and sqrdmulh of AArch64 ----

    /// <summary>
    /// The higher halves of twice the products: of the least number with itself the greatest one, since twice that product
    /// is one more than there is.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyDoubledHigh(Vector128<short> left, Vector128<short> right)
    {
        if (AdvSimd.IsSupported)
        {
            return AdvSimd.MultiplyDoublingSaturateHigh(left, right);
        }

        var high = VectorMultiplyHigh(left, right);
        return Greatest(high + high + ((left * right).AsUInt16() >>> 15).AsInt16());
    }

    /// <summary>The same with a half added before the lower halves are cut off.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyRoundedHigh(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyRoundedDoublingSaturateHigh(left, right) : Greatest(VectorMultiplyRounded(left, right));

    /// <summary>The same where not both numbers are the least there is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMultiplyRounded(Vector128<short> left, Vector128<short> right)
    {
        if (Ssse3.IsSupported)
        {
            return Ssse3.MultiplyHighRoundScale(left, right);
        }

        if (AdvSimd.IsSupported)
        {
            return AdvSimd.MultiplyRoundedDoublingSaturateHigh(left, right);
        }

        var half = Vector128.Create(1 << 14);
        return Vector128.Narrow(
            ((Vector128.WidenLower(left) * Vector128.WidenLower(right)) + half) >> 15,
            ((Vector128.WidenUpper(left) * Vector128.WidenUpper(right)) + half) >> 15);
    }

    /// <summary>What was one more than the greatest number, and so is the least one, made the greatest.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Greatest(Vector128<short> high) => high ^ Vector128.Equals(high, Vector128.Create(short.MinValue));

    // ---- The whole products, as elements twice as wide ----

    /// <summary>
    /// The products of the first halves. Of two numbers of 16 bits, each as 32, the one without its sign, the sum of the
    /// products of both halves is that of the lower ones: an instruction that is faster than the product of 32 bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidened(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(Vector128.WidenLower(left).AsInt16(), Vector128.WidenLower(right.AsUInt16()).AsInt16())
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    /// <summary>The same for constants, which are given in both widths: the wider ones without their signs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidened(Vector128<short> left, Vector128<short> right, Vector128<int> wide) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(Vector128.WidenLower(left).AsInt16(), wide.AsInt16())
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyWidened(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Sse2.IsSupported ? Sse2.UnpackLow(left * right, Sse2.MultiplyHigh(left, right)).AsUInt32()
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorMultiplyWidened(Vector128<int> left, Vector128<int> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Sse41.IsSupported ? Sse41.Multiply(Sse2.UnpackLow(left, left), Sse2.UnpackLow(right, right))
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorMultiplyWidened(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower())
        : Sse2.IsSupported ? Sse2.Multiply(Sse2.UnpackLow(left, left), Sse2.UnpackLow(right, right))
        : Vector128.WidenLower(left) * Vector128.WidenLower(right);

    /// <summary>The products of all elements, in a vector of twice the bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyWidened256(Vector128<short> left, Vector128<short> right) =>
        Avx2.IsSupported ? Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int32(left).AsInt16(), Avx2.ConvertToVector256Int32(right.AsUInt16()).AsInt16())
        : Vector256.Create(VectorMultiplyWidened(left, right), VectorMultiplyWidenedUpper(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyWidened256(Vector128<short> left, Vector128<short> right, Vector256<int> wide) =>
        Avx2.IsSupported ? Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int32(left).AsInt16(), wide.AsInt16())
        : Vector256.Create(VectorMultiplyWidened(left, right), VectorMultiplyWidenedUpper(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyWidened256(Vector128<ushort> left, Vector128<ushort> right) =>
        Avx2.IsSupported ? (Avx2.ConvertToVector256Int32(left) * Avx2.ConvertToVector256Int32(right)).AsUInt32()
        : Vector256.Create(VectorMultiplyWidened(left, right), VectorMultiplyWidenedUpper(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<long> VectorMultiplyWidened256(Vector128<int> left, Vector128<int> right) =>
        Avx2.IsSupported ? Avx2.Multiply(Avx2.ConvertToVector256Int64(left).AsInt32(), Avx2.ConvertToVector256Int64(right).AsInt32())
        : Vector256.Create(VectorMultiplyWidened(left, right), VectorMultiplyWidenedUpper(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ulong> VectorMultiplyWidened256(Vector128<uint> left, Vector128<uint> right) =>
        Avx2.IsSupported ? Avx2.Multiply(Avx2.ConvertToVector256Int64(left).AsUInt32(), Avx2.ConvertToVector256Int64(right).AsUInt32())
        : Vector256.Create(VectorMultiplyWidened(left, right), VectorMultiplyWidenedUpper(left, right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> VectorMultiplyWidened512(Vector256<short> left, Vector256<short> right) =>
        Avx512BW.IsSupported
        ? Avx512BW.MultiplyAddAdjacent(Avx512F.ConvertToVector512Int32(left).AsInt16(), Avx512F.ConvertToVector512Int32(right.AsUInt16()).AsInt16())
        : Vector512.Create(VectorMultiplyWidened256(left.GetLower(), right.GetLower()), VectorMultiplyWidened256(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> VectorMultiplyWidened512(Vector256<short> left, Vector256<short> right, Vector512<int> wide) =>
        Avx512BW.IsSupported ? Avx512BW.MultiplyAddAdjacent(Avx512F.ConvertToVector512Int32(left).AsInt16(), wide.AsInt16())
        : Vector512.Create(
            VectorMultiplyWidened256(left.GetLower(), right.GetLower(), wide.GetLower()), VectorMultiplyWidened256(left.GetUpper(), right.GetUpper(), wide.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> VectorMultiplyWidened512(Vector256<ushort> left, Vector256<ushort> right) =>
        Avx512F.IsSupported ? Avx512F.ConvertToVector512UInt32(left) * Avx512F.ConvertToVector512UInt32(right)
        : Vector512.Create(VectorMultiplyWidened256(left.GetLower(), right.GetLower()), VectorMultiplyWidened256(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<long> VectorMultiplyWidened512(Vector256<int> left, Vector256<int> right) =>
        Avx512F.IsSupported ? Avx512F.Multiply(Avx512F.ConvertToVector512Int64(left).AsInt32(), Avx512F.ConvertToVector512Int64(right).AsInt32())
        : Vector512.Create(VectorMultiplyWidened256(left.GetLower(), right.GetLower()), VectorMultiplyWidened256(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<ulong> VectorMultiplyWidened512(Vector256<uint> left, Vector256<uint> right) =>
        Avx512F.IsSupported ? Avx512F.Multiply(Avx512F.ConvertToVector512Int64(left).AsUInt32(), Avx512F.ConvertToVector512Int64(right).AsUInt32())
        : Vector512.Create(VectorMultiplyWidened256(left.GetLower(), right.GetLower()), VectorMultiplyWidened256(left.GetUpper(), right.GetUpper()));

    // ---- The higher halves of products of 32 bits by one number, which are made of every other element ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyHigh(Vector128<uint> left, uint right) =>
        Sse2.IsSupported ? HigherHalves(Sse2.Multiply(left, Vector128.Create(right)), Sse2.Multiply((left.AsUInt64() >>> 32).AsUInt32(), Vector128.Create(right)))
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(
            AdvSimd.MultiplyWideningLower(left.GetLower(), Vector64.Create(right)).AsUInt32(), AdvSimd.MultiplyWideningUpper(left, Vector128.Create(right)).AsUInt32())
        : Vector128.Create(High(left[0], right), High(left[1], right), High(left[2], right), High(left[3], right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyHigh(Vector128<int> left, int right) =>
        Sse41.IsSupported ? HigherHalves(
            Sse41.Multiply(left, Vector128.Create(right)).AsUInt64(), Sse41.Multiply((left.AsUInt64() >>> 32).AsInt32(), Vector128.Create(right)).AsUInt64()).AsInt32()
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(
            AdvSimd.MultiplyWideningLower(left.GetLower(), Vector64.Create(right)).AsInt32(), AdvSimd.MultiplyWideningUpper(left, Vector128.Create(right)).AsInt32())
        : Vector128.Create(High(left[0], right), High(left[1], right), High(left[2], right), High(left[3], right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorMultiplyHigh(Vector256<uint> left, uint right) =>
        Avx2.IsSupported ? HigherHalves(Avx2.Multiply(left, Vector256.Create(right)), Avx2.Multiply((left.AsUInt64() >>> 32).AsUInt32(), Vector256.Create(right)))
        : Vector256.Create(VectorMultiplyHigh(left.GetLower(), right), VectorMultiplyHigh(left.GetUpper(), right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> VectorMultiplyHigh(Vector256<int> left, int right) =>
        Avx2.IsSupported ? HigherHalves(
            Avx2.Multiply(left, Vector256.Create(right)).AsUInt64(), Avx2.Multiply((left.AsUInt64() >>> 32).AsInt32(), Vector256.Create(right)).AsUInt64()).AsInt32()
        : Vector256.Create(VectorMultiplyHigh(left.GetLower(), right), VectorMultiplyHigh(left.GetUpper(), right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> VectorMultiplyHigh(Vector512<uint> left, uint right) =>
        Avx512F.IsSupported ? HigherHalves(Avx512F.Multiply(left, Vector512.Create(right)), Avx512F.Multiply((left.AsUInt64() >>> 32).AsUInt32(), Vector512.Create(right)))
        : Vector512.Create(VectorMultiplyHigh(left.GetLower(), right), VectorMultiplyHigh(left.GetUpper(), right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> VectorMultiplyHigh(Vector512<int> left, int right) =>
        Avx512F.IsSupported ? HigherHalves(
            Avx512F.Multiply(left, Vector512.Create(right)).AsUInt64(), Avx512F.Multiply((left.AsUInt64() >>> 32).AsInt32(), Vector512.Create(right)).AsUInt64()).AsInt32()
        : Vector512.Create(VectorMultiplyHigh(left.GetLower(), right), VectorMultiplyHigh(left.GetUpper(), right));

    private static uint High(uint left, uint right) => (uint)(((ulong)left * right) >> 32);

    private static int High(int left, int right) => (int)(((long)left * right) >> 32);

    /// <summary>The higher halves of the products of even elements and of odd ones, where the elements were.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> HigherHalves(Vector128<ulong> even, Vector128<ulong> odd) => ((even >>> 32) | (odd & Vector128.Create(0xFFFFFFFF_00000000))).AsUInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> HigherHalves(Vector256<ulong> even, Vector256<ulong> odd) => ((even >>> 32) | (odd & Vector256.Create(0xFFFFFFFF_00000000))).AsUInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> HigherHalves(Vector512<ulong> even, Vector512<ulong> odd) => ((even >>> 32) | (odd & Vector512.Create(0xFFFFFFFF_00000000))).AsUInt32();

    // ---- The products of the last halves, and of the first ones where those of the last are wanted too ----

    // x64 has the lower and the higher halves of eight products of 16 bits as two instructions, of which both are made

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedLower(Vector128<short> left, Vector128<short> right) =>
        Sse2.IsSupported ? Sse2.UnpackLow(left * right, Sse2.MultiplyHigh(left, right)).AsInt32() : VectorMultiplyWidened(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMultiplyWidenedUpper(Vector128<short> left, Vector128<short> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpper(left, right)
        : Sse2.IsSupported ? Sse2.UnpackHigh(left * right, Sse2.MultiplyHigh(left, right)).AsInt32()
        : Vector128.WidenUpper(left) * Vector128.WidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMultiplyWidenedUpper(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpper(left, right)
        : Sse2.IsSupported ? Sse2.UnpackHigh(left * right, Sse2.MultiplyHigh(left, right)).AsUInt32()
        : Vector128.WidenUpper(left) * Vector128.WidenUpper(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorMultiplyWidenedUpper(Vector128<int> left, Vector128<int> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpper(left, right) : VectorMultiplyWidened(Upper(left), Upper(right));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorMultiplyWidenedUpper(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpper(left, right) : VectorMultiplyWidened(Upper(left), Upper(right));

    // ---- The sums of two products: of the first two vectors, and of the last two ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProducts(Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndAdd(
            AdvSimd.MultiplyWideningLower(left.GetLower(), right.GetLower()), otherLeft.GetLower(), otherRight.GetLower())
        : Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(left, otherLeft), Sse2.UnpackLow(right, otherRight))
        : (Vector128.WidenLower(left) * Vector128.WidenLower(right)) + (Vector128.WidenLower(otherLeft) * Vector128.WidenLower(otherRight));

    /// <summary>With constants on the right, which are given in turns as well.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProducts(
        Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight, Vector128<short> rights) =>
        Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(left, otherLeft), rights) : VectorSumOfProducts(left, right, otherLeft, otherRight);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductsUpper(Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningUpper(left, right), otherLeft, otherRight)
        : Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(left, otherLeft), Sse2.UnpackHigh(right, otherRight))
        : (Vector128.WidenUpper(left) * Vector128.WidenUpper(right)) + (Vector128.WidenUpper(otherLeft) * Vector128.WidenUpper(otherRight));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductsUpper(
        Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight, Vector128<short> rights) =>
        Sse2.IsSupported ? Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(left, otherLeft), rights) : VectorSumOfProductsUpper(left, right, otherLeft, otherRight);

    // (added to others: that is one instruction less for Arm64)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductsAndAdd(
        Vector128<int> sum, Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningLowerAndAdd(
            AdvSimd.MultiplyWideningLowerAndAdd(sum, left.GetLower(), right.GetLower()), otherLeft.GetLower(), otherRight.GetLower())
        : sum + VectorSumOfProducts(left, right, otherLeft, otherRight);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductsAndAdd(
        Vector128<int> sum, Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight, Vector128<short> rights) =>
        Sse2.IsSupported ? sum + Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(left, otherLeft), rights)
        : VectorSumOfProductsAndAdd(sum, left, right, otherLeft, otherRight);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductsUpperAndAdd(
        Vector128<int> sum, Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight) =>
        AdvSimd.IsSupported ? AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningUpperAndAdd(sum, left, right), otherLeft, otherRight)
        : sum + VectorSumOfProductsUpper(left, right, otherLeft, otherRight);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorSumOfProductsUpperAndAdd(
        Vector128<int> sum, Vector128<short> left, Vector128<short> right, Vector128<short> otherLeft, Vector128<short> otherRight, Vector128<short> rights) =>
        Sse2.IsSupported ? sum + Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(left, otherLeft), rights)
        : VectorSumOfProductsUpperAndAdd(sum, left, right, otherLeft, otherRight);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> Upper<T>(Vector128<T> value) => value.GetUpper().ToVector128Unsafe();

    // ---- Elements of half the bits, the furthest there is for a number that is further ----

    /// <summary>The elements of the first, and then those of the second.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorNarrowSaturated(Vector128<short> first, Vector128<short> second) =>
        Sse2.IsSupported ? Sse2.PackSignedSaturate(first, second)
        : AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(first), second)
        : Vector128.NarrowWithSaturation(first, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorNarrowSaturated(Vector128<int> first, Vector128<int> second) =>
        Sse2.IsSupported ? Sse2.PackSignedSaturate(first, second)
        : AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(first), second)
        : Vector128.NarrowWithSaturation(first, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorNarrowSaturated(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(first), second)
        : VectorNarrowToUnsigned(
            Vector128.Min(first, Vector128.Create((ushort)byte.MaxValue)).AsInt16(), Vector128.Min(second, Vector128.Create((ushort)byte.MaxValue)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorNarrowSaturated(Vector128<uint> first, Vector128<uint> second) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(first), second)
        : VectorNarrowToUnsigned(
            Vector128.Min(first, Vector128.Create((uint)ushort.MaxValue)).AsInt32(), Vector128.Min(second, Vector128.Create((uint)ushort.MaxValue)).AsInt32());

    /// <summary>Of numbers with a sign to such without one: zero for those below it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorNarrowToUnsigned(Vector128<short> first, Vector128<short> second) =>
        Sse2.IsSupported ? Sse2.PackUnsignedSaturate(first, second)
        : AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUnsignedUpper(AdvSimd.ExtractNarrowingSaturateUnsignedLower(first), second)
        : Vector128.Narrow(
            Vector128.Min(Vector128.Max(first, Vector128<short>.Zero), Vector128.Create((short)byte.MaxValue)).AsUInt16(),
            Vector128.Min(Vector128.Max(second, Vector128<short>.Zero), Vector128.Create((short)byte.MaxValue)).AsUInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorNarrowToUnsigned(Vector128<int> first, Vector128<int> second) =>
        Sse41.IsSupported ? Sse41.PackUnsignedSaturate(first, second)
        : AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUnsignedUpper(AdvSimd.ExtractNarrowingSaturateUnsignedLower(first), second)
        : Vector128.Narrow(
            Vector128.Min(Vector128.Max(first, Vector128<int>.Zero), Vector128.Create((int)ushort.MaxValue)).AsUInt32(),
            Vector128.Min(Vector128.Max(second, Vector128<int>.Zero), Vector128.Create((int)ushort.MaxValue)).AsUInt32());

    // (of one vector, whose elements are the lower half of what there is then: the upper one is not looked at)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorNarrowSaturated(Vector128<short> value) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateLower(value).ToVector128Unsafe() : VectorNarrowSaturated(value, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorNarrowSaturated(Vector128<int> value) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateLower(value).ToVector128Unsafe() : VectorNarrowSaturated(value, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorNarrowSaturated(Vector128<ushort> value) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateLower(value).ToVector128Unsafe() : VectorNarrowSaturated(value, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorNarrowSaturated(Vector128<uint> value) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateLower(value).ToVector128Unsafe() : VectorNarrowSaturated(value, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorNarrowToUnsigned(Vector128<short> value) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUnsignedLower(value).ToVector128Unsafe() : VectorNarrowToUnsigned(value, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorNarrowToUnsigned(Vector128<int> value) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractNarrowingSaturateUnsignedLower(value).ToVector128Unsafe() : VectorNarrowToUnsigned(value, value);

    // ---- The elements of the upper half, twice as wide ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorWidenUpper(Vector128<byte> value) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(value, Vector128<byte>.Zero).AsUInt16() : Vector128.WidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorWidenUpper(Vector128<ushort> value) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(value, Vector128<ushort>.Zero).AsUInt32() : Vector128.WidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorWidenUpper(Vector128<uint> value) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(value, Vector128<uint>.Zero).AsUInt64() : Vector128.WidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorWidenUpper(Vector128<sbyte> value) => Vector128.WidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorWidenUpper(Vector128<short> value) => Vector128.WidenUpper(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<long> VectorWidenUpper(Vector128<int> value) => Vector128.WidenUpper(value);

    // ---- Half a sum, with one added before and without ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorAverageRounded(Vector128<byte> left, Vector128<byte> right) =>
        Sse2.IsSupported ? Sse2.Average(left, right) : AdvSimd.IsSupported ? AdvSimd.FusedAddRoundedHalving(left, right)
        : (left | right) - ((left ^ right) >>> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAverageRounded(Vector128<ushort> left, Vector128<ushort> right) =>
        Sse2.IsSupported ? Sse2.Average(left, right) : AdvSimd.IsSupported ? AdvSimd.FusedAddRoundedHalving(left, right)
        : (left | right) - ((left ^ right) >>> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> VectorAverageRounded(Vector256<byte> left, Vector256<byte> right) =>
        Avx2.IsSupported ? Avx2.Average(left, right)
        : Vector256.Create(VectorAverageRounded(left.GetLower(), right.GetLower()), VectorAverageRounded(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorAverageRounded(Vector256<ushort> left, Vector256<ushort> right) =>
        Avx2.IsSupported ? Avx2.Average(left, right)
        : Vector256.Create(VectorAverageRounded(left.GetLower(), right.GetLower()), VectorAverageRounded(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> VectorAverageRounded(Vector512<byte> left, Vector512<byte> right) =>
        Avx512BW.IsSupported ? Avx512BW.Average(left, right)
        : Vector512.Create(VectorAverageRounded(left.GetLower(), right.GetLower()), VectorAverageRounded(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<ushort> VectorAverageRounded(Vector512<ushort> left, Vector512<ushort> right) =>
        Avx512BW.IsSupported ? Avx512BW.Average(left, right)
        : Vector512.Create(VectorAverageRounded(left.GetLower(), right.GetLower()), VectorAverageRounded(left.GetUpper(), right.GetUpper()));

    // (one less where the rounding came to something: where the numbers differ in their last bit)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorAverage(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddHalving(left, right) : VectorAverageRounded(left, right) - ((left ^ right) & Vector128<byte>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorAverage(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.FusedAddHalving(left, right) : VectorAverageRounded(left, right) - ((left ^ right) & Vector128<ushort>.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> VectorAverage(Vector256<byte> left, Vector256<byte> right) =>
        Avx2.IsSupported ? Avx2.Average(left, right) - ((left ^ right) & Vector256<byte>.One)
        : Vector256.Create(VectorAverage(left.GetLower(), right.GetLower()), VectorAverage(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorAverage(Vector256<ushort> left, Vector256<ushort> right) =>
        Avx2.IsSupported ? Avx2.Average(left, right) - ((left ^ right) & Vector256<ushort>.One)
        : Vector256.Create(VectorAverage(left.GetLower(), right.GetLower()), VectorAverage(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<byte> VectorAverage(Vector512<byte> left, Vector512<byte> right) =>
        Avx512BW.IsSupported ? Avx512BW.Average(left, right) - ((left ^ right) & Vector512<byte>.One)
        : Vector512.Create(VectorAverage(left.GetLower(), right.GetLower()), VectorAverage(left.GetUpper(), right.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<ushort> VectorAverage(Vector512<ushort> left, Vector512<ushort> right) =>
        Avx512BW.IsSupported ? Avx512BW.Average(left, right) - ((left ^ right) & Vector512<ushort>.One)
        : Vector512.Create(VectorAverage(left.GetLower(), right.GetLower()), VectorAverage(left.GetUpper(), right.GetUpper()));
}
