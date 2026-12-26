using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

/// <content>
/// Elements of one vector in another order, where Arm64 has an instruction that does it with the vector as both of its
/// operands. The JIT looks the bytes up in a table there, whose places it loads each time; a processor of x64 takes the
/// elements of one vector in any order as fast.
/// </content>
public static unsafe partial class Ops
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteZipLow(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteZipLow(Vector128<ushort> value, Vector128<ushort> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteZipLow(Vector128<uint> value, Vector128<uint> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorPermuteZipLow(Vector128<ulong> value, Vector128<ulong> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteZipHigh(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteZipHigh(Vector128<ushort> value, Vector128<ushort> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteZipHigh(Vector128<uint> value, Vector128<uint> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorPermuteZipHigh(Vector128<ulong> value, Vector128<ulong> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteUnzipEven(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteUnzipEven(Vector128<ushort> value, Vector128<ushort> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteUnzipEven(Vector128<uint> value, Vector128<uint> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteUnzipOdd(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteUnzipOdd(Vector128<ushort> value, Vector128<ushort> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteUnzipOdd(Vector128<uint> value, Vector128<uint> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteTransposeEven(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeEven(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteTransposeEven(Vector128<ushort> value, Vector128<ushort> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeEven(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteTransposeEven(Vector128<uint> value, Vector128<uint> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeEven(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteTransposeOdd(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeOdd(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteTransposeOdd(Vector128<ushort> value, Vector128<ushort> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeOdd(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteTransposeOdd(Vector128<uint> value, Vector128<uint> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.TransposeOdd(value, value) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPermuteExtract(Vector128<byte> value, Vector128<byte> places, [ConstantExpected(Max = (byte)15)] byte start) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractVector128(value, value, start) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPermuteExtract(Vector128<ushort> value, Vector128<ushort> places, [ConstantExpected(Max = (byte)7)] byte start) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractVector128(value, value, start) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorPermuteExtract(Vector128<uint> value, Vector128<uint> places, [ConstantExpected(Max = (byte)3)] byte start) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractVector128(value, value, start) : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorPermuteExtract(Vector128<ulong> value, Vector128<ulong> places, [ConstantExpected(Max = (byte)1)] byte start) =>
        AdvSimd.IsSupported ? AdvSimd.ExtractVector128(value, value, start) : Vector128.Shuffle(value, places);
}
