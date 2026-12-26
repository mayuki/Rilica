using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// The steps in which vectors of points of three or four elements are taken apart, and those of three put together. Each
/// step alone is not the same on every processor; one after the other they are. On Arm64 the first does nothing, and the
/// two that follow take every other element of two vectors. Elsewhere the first puts the elements that belong together next
/// to each other, in the order in which the others find them as numbers of 32 bits and of 64.
/// </content>
public static unsafe partial class Ops
{
    /// <summary>The bytes of a vector in other places, but for Arm64, whose next step takes them where they are.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorArrange(Vector128<byte> value, Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? value : Vector128.Shuffle(value, places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPairsLow(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : VectorZipLow(first.AsUInt32(), second.AsUInt32()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPairsLow(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : VectorZipLow(first.AsUInt32(), second.AsUInt32()).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorPairsHigh(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : VectorZipHigh(first.AsUInt32(), second.AsUInt32()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorPairsHigh(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : VectorZipHigh(first.AsUInt32(), second.AsUInt32()).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorHalvesLow(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : VectorZipLow(first.AsUInt64(), second.AsUInt64()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorHalvesLow(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second) : VectorZipLow(first.AsUInt64(), second.AsUInt64()).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorHalvesHigh(Vector128<byte> first, Vector128<byte> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : VectorZipHigh(first.AsUInt64(), second.AsUInt64()).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorHalvesHigh(Vector128<ushort> first, Vector128<ushort> second) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second) : VectorZipHigh(first.AsUInt64(), second.AsUInt64()).AsUInt16();

    /// <summary>
    /// Elements of three vectors, by their places among the bytes of all. Where there is no instruction for that, those
    /// of the first and of the second are chosen by masks, the others are of the third, and all are put in their places.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorOneOfThree(
        Vector128<byte> first,
        Vector128<byte> second,
        Vector128<byte> third,
        Vector128<byte> ofFirst,
        Vector128<byte> ofSecond,
        Vector128<byte> places,
        Vector128<byte> placesOfChosen) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup((first, second, third), places)
        : Vector128.Shuffle(Vector128.ConditionalSelect(ofFirst, first, Vector128.ConditionalSelect(ofSecond, second, third)), placesOfChosen);

    /// <summary>The same of vectors that <see cref="VectorArrange"/> was called for, after which all are in their places.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorJoinOfThree(
        Vector128<byte> first,
        Vector128<byte> second,
        Vector128<byte> third,
        Vector128<byte> ofFirst,
        Vector128<byte> ofSecond,
        Vector128<byte> places) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup((first, second, third), places)
        : Vector128.ConditionalSelect(ofFirst, first, Vector128.ConditionalSelect(ofSecond, second, third));
}
