using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// Elements of two vectors put together in the ways that a processor has an instruction for, or two or three without a
/// constant. <see cref="Vector128"/> has no more than <c>Shuffle</c>, which takes those of one vector in any order: of
/// two it is one with a constant for each, and an instruction that joins them. Each method is for one type of elements,
/// so that there is little of it for the JIT to inline.
/// </content>
public static unsafe partial class Ops
{
    // ---- An element of each in turn: of their first halves, or of their last ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorZipLow(Vector128<byte> first, Vector128<byte> second) =>
        Sse2.IsSupported ? Sse2.UnpackLow(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(first, second) : Zip(first, second, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorZipLow(Vector128<ushort> first, Vector128<ushort> second) =>
        Sse2.IsSupported ? Sse2.UnpackLow(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(first, second) : Zip(first, second, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorZipLow(Vector128<uint> first, Vector128<uint> second) =>
        Sse2.IsSupported ? Sse2.UnpackLow(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(first, second) : Zip(first, second, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorZipLow(Vector128<ulong> first, Vector128<ulong> second) =>
        Sse2.IsSupported ? Sse2.UnpackLow(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(first, second) : Zip(first, second, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorZipHigh(Vector128<byte> first, Vector128<byte> second) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(first, second) : Zip(first, second, 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorZipHigh(Vector128<ushort> first, Vector128<ushort> second) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(first, second) : Zip(first, second, 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorZipHigh(Vector128<uint> first, Vector128<uint> second) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(first, second) : Zip(first, second, 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorZipHigh(Vector128<ulong> first, Vector128<ulong> second) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(first, second) : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(first, second) : Zip(first, second, 1);

    // ---- Halves in their places ----

    /// <summary>The lower half of one vector and the upper one of another.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorLowerAndUpper(Vector128<ulong> lower, Vector128<ulong> upper) =>
        Sse41.IsSupported ? Sse41.Blend(lower.AsDouble(), upper.AsDouble(), 0b10).AsUInt64()
        : Sse2.IsSupported ? Sse2.MoveScalar(upper.AsDouble(), lower.AsDouble()).AsUInt64()
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.InsertSelectedScalar(lower, 1, upper, 1)
        : Vector128.Create(lower.GetElement(0), upper.GetElement(1));

    /// <summary>The lower half of a vector, and zeros above it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorLower(Vector128<ulong> value) =>
        Sse2.IsSupported ? Sse2.MoveScalar(value) : value.GetLower().ToVector128();

    // ---- Every other element of the first, and then of the second ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorUnzipEven(Vector128<byte> first, Vector128<byte> second)
    {
        if (Sse2.IsSupported)
        {
            var low = Vector128.Create((short)0xFF);
            return Sse2.PackUnsignedSaturate(first.AsInt16() & low, second.AsInt16() & low);
        }

        return AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : Unzip(first, second, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorUnzipEven(Vector128<ushort> first, Vector128<ushort> second)
    {
        if (Sse41.IsSupported)
        {
            var low = Vector128.Create(0xFFFF);
            return Sse41.PackUnsignedSaturate(first.AsInt32() & low, second.AsInt32() & low);
        }

        return AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : Unzip(first, second, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorUnzipEven(Vector128<uint> first, Vector128<uint> second) =>
        Sse.IsSupported ? Sse.Shuffle(first.AsSingle(), second.AsSingle(), 0b10_00_10_00).AsUInt32()
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : Unzip(first, second, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorUnzipOdd(Vector128<byte> first, Vector128<byte> second) =>
        Sse2.IsSupported ? Sse2.PackUnsignedSaturate((first.AsUInt16() >>> 8).AsInt16(), (second.AsUInt16() >>> 8).AsInt16())
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : Unzip(first, second, 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorUnzipOdd(Vector128<ushort> first, Vector128<ushort> second) =>
        Sse41.IsSupported ? Sse41.PackUnsignedSaturate((first.AsUInt32() >>> 16).AsInt32(), (second.AsUInt32() >>> 16).AsInt32())
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : Unzip(first, second, 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorUnzipOdd(Vector128<uint> first, Vector128<uint> second) =>
        Sse.IsSupported ? Sse.Shuffle(first.AsSingle(), second.AsSingle(), 0b11_01_11_01).AsUInt32()
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : Unzip(first, second, 1);

    // ---- Of each pair of elements the first one of both, or the second one ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorTransposeEven(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeEven(first, second)
        : Vector128.ConditionalSelect(Vector128.Create((ushort)0xFF).AsByte(), first, (second.AsUInt16() << 8).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorTransposeEven(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeEven(first, second)
        : Vector128.ConditionalSelect(Vector128.Create(0xFFFFu).AsUInt16(), first, (second.AsUInt32() << 16).AsUInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorTransposeEven(Vector128<uint> first, Vector128<uint> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeEven(first, second)
        : Vector128.ConditionalSelect(Vector128.Create(0xFFFF_FFFFuL).AsUInt32(), first, (second.AsUInt64() << 32).AsUInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorTransposeOdd(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeOdd(first, second)
        : Vector128.ConditionalSelect(Vector128.Create((ushort)0xFF).AsByte(), (first.AsUInt16() >>> 8).AsByte(), second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorTransposeOdd(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeOdd(first, second)
        : Vector128.ConditionalSelect(Vector128.Create(0xFFFFu).AsUInt16(), (first.AsUInt32() >>> 16).AsUInt16(), second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorTransposeOdd(Vector128<uint> first, Vector128<uint> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeOdd(first, second)
        : Vector128.ConditionalSelect(Vector128.Create(0xFFFF_FFFFuL).AsUInt32(), (first.AsUInt64() >>> 32).AsUInt32(), second);

    // ---- Where a number says which ones ----

    /// <summary>The bytes from a place in the first on, 1 to 15, and as many of the second as are missing then.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorExtract(Vector128<byte> first, Vector128<byte> second, [ConstantExpected(Max = (byte)15)] byte start) =>
        Ssse3.IsSupported ? Ssse3.AlignRight(second, first, start)
        : AdvSimd.IsSupported ? AdvSimd.ExtractVector128(first, second, start) : Extract(first, second, start);

    /// <summary>
    /// Two elements of the first, and two of the second: by two bits each of a number, or by their places, which are
    /// outside the vectors for those of the other.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorHalves(
        Vector128<uint> first,
        Vector128<uint> second,
        [ConstantExpected] byte control,
        Vector128<uint> ofFirst,
        Vector128<uint> ofSecond) =>
        Sse.IsSupported ? Sse.Shuffle(first.AsSingle(), second.AsSingle(), control).AsUInt32()
        : Vector128.Shuffle(first, ofFirst) | Vector128.Shuffle(second, ofSecond);

    // ---- One by one, for a processor of another kind ----

    private static Vector128<T> Zip<T>(Vector128<T> first, Vector128<T> second, int start) where T : unmanaged
    {
        var result = Vector128<T>.Zero;
        for (int i = 0; i < Vector128<T>.Count; i++)
        {
            result = result.WithElement(i, ((i & 1) == 0 ? first : second).GetElement(start + (i / 2)));
        }

        return result;
    }

    private static Vector128<T> Unzip<T>(Vector128<T> first, Vector128<T> second, int start) where T : unmanaged
    {
        var result = Vector128<T>.Zero;
        for (int i = 0; i < Vector128<T>.Count; i++)
        {
            int place = (2 * i) + start;
            result = result.WithElement(i, (place < Vector128<T>.Count ? first : second).GetElement(place & (Vector128<T>.Count - 1)));
        }

        return result;
    }

    private static Vector128<byte> Extract(Vector128<byte> first, Vector128<byte> second, int start)
    {
        var result = Vector128<byte>.Zero;
        for (int i = 0; i < 16; i++)
        {
            result = result.WithElement(i, (start + i < 16 ? first : second).GetElement((start + i) & 15));
        }

        return result;
    }
}
