using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// The integers of a vector cut to their lower bits, in a vector of half the width or less. The runtime's own
/// <c>Narrow</c> takes two vectors and gives one as wide, so that the halves of one are taken apart and put together
/// again for it. AVX-512 has an instruction for each of these.
/// </content>
public static unsafe partial class Ops
{
    // ---- To a half ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> VectorCutToU8(Vector512<ushort> value) =>
        Avx512BW.IsSupported ? Avx512BW.ConvertToVector256Byte(value) : Vector256.Narrow(value.GetLower(), value.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> VectorCutToU16(Vector512<uint> value) =>
        Avx512F.IsSupported ? Avx512F.ConvertToVector256UInt16(value) : Vector256.Narrow(value.GetLower(), value.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> VectorCutToU32(Vector512<ulong> value) =>
        Avx512F.IsSupported ? Avx512F.ConvertToVector256UInt32(value) : Vector256.Narrow(value.GetLower(), value.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorCutToU8(Vector256<ushort> value) =>
        Avx512BW.VL.IsSupported ? Avx512BW.VL.ConvertToVector128Byte(value) : Vector128.Narrow(value.GetLower(), value.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorCutToU16(Vector256<uint> value) =>
        Avx512F.VL.IsSupported ? Avx512F.VL.ConvertToVector128UInt16(value) : Vector128.Narrow(value.GetLower(), value.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorCutToU32(Vector256<ulong> value) =>
        Avx512F.VL.IsSupported ? Avx512F.VL.ConvertToVector128UInt32(value) : Vector128.Narrow(value.GetLower(), value.GetUpper());

    // ---- To a quarter ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorCutToU8(Vector512<uint> value) =>
        Avx512F.IsSupported ? Avx512F.ConvertToVector128Byte(value)
        : Vector128.Narrow(VectorCutToU16(value.GetLower()), VectorCutToU16(value.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorCutToU16(Vector512<ulong> value) =>
        Avx512F.IsSupported ? Avx512F.ConvertToVector128UInt16(value)
        : Vector128.Narrow(VectorCutToU32(value.GetLower()), VectorCutToU32(value.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorCutToU8(Vector256<uint> value) =>
        Avx512F.VL.IsSupported ? Avx512F.VL.ConvertToVector128Byte(value) : CutToLower(VectorCutToU16(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorCutToU16(Vector256<ulong> value) =>
        Avx512F.VL.IsSupported ? Avx512F.VL.ConvertToVector128UInt16(value) : CutToLower(VectorCutToU32(value));

    // ---- To an eighth ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorCutToU8(Vector512<ulong> value) =>
        Avx512F.IsSupported ? Avx512F.ConvertToVector128Byte(value) : CutToLower(VectorCutToU16(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorCutToU8(Vector256<ulong> value) =>
        Avx512F.VL.IsSupported ? Avx512F.VL.ConvertToVector128Byte(value) : CutToLower(VectorCutToU16(value));

    /// <summary>The elements cut to a half as the lower half of a vector, whose upper half has any bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> CutToLower(Vector128<ushort> value) => Vector128.Narrow(value, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> CutToLower(Vector128<uint> value) => Vector128.Narrow(value, value);
}
