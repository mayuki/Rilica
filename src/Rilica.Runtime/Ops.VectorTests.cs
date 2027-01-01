using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

// What is asked of all elements of a vector, and of all their bits, that Arm64 has one instruction for
public static partial class Ops
{
    // ---- The greatest and the least element, as the first of a vector ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorMaxAcross(Vector128<byte> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MaxAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsByte());
        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsByte());
        value = Vector128.Max(value, (value.AsUInt32() >>> 16).AsByte());
        return Vector128.Max(value, (value.AsUInt16() >>> 8).AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorMaxAcross(Vector128<sbyte> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MaxAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsSByte());
        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsSByte());
        value = Vector128.Max(value, (value.AsUInt32() >>> 16).AsSByte());
        return Vector128.Max(value, (value.AsUInt16() >>> 8).AsSByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMaxAcross(Vector128<ushort> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MaxAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsUInt16());
        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsUInt16());
        return Vector128.Max(value, (value.AsUInt32() >>> 16).AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMaxAcross(Vector128<short> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MaxAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsInt16());
        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsInt16());
        return Vector128.Max(value, (value.AsUInt32() >>> 16).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMaxAcross(Vector128<uint> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MaxAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsUInt32());
        return Vector128.Max(value, Vector128.Shuffle(value, Vector128.Create(1u, 1u, 2u, 3u)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMaxAcross(Vector128<int> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MaxAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Max(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsInt32());
        return Vector128.Max(value, Vector128.Shuffle(value, Vector128.Create(1, 1, 2, 3)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorMinAcross(Vector128<byte> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MinAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsByte());
        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsByte());
        value = Vector128.Min(value, (value.AsUInt32() >>> 16).AsByte());
        return Vector128.Min(value, (value.AsUInt16() >>> 8).AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<sbyte> VectorMinAcross(Vector128<sbyte> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MinAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsSByte());
        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsSByte());
        value = Vector128.Min(value, (value.AsUInt32() >>> 16).AsSByte());
        return Vector128.Min(value, (value.AsUInt16() >>> 8).AsSByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorMinAcross(Vector128<ushort> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MinAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsUInt16());
        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsUInt16());
        return Vector128.Min(value, (value.AsUInt32() >>> 16).AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> VectorMinAcross(Vector128<short> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MinAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsInt16());
        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(1u, 1u, 2u, 3u)).AsInt16());
        return Vector128.Min(value, (value.AsUInt32() >>> 16).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorMinAcross(Vector128<uint> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MinAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsUInt32());
        return Vector128.Min(value, Vector128.Shuffle(value, Vector128.Create(1u, 1u, 2u, 3u)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> VectorMinAcross(Vector128<int> value)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.MinAcross(value).ToVector128Unsafe();
        }

        value = Vector128.Min(value, Vector128.Shuffle(value.AsUInt32(), Vector128.Create(2u, 3u, 2u, 3u)).AsInt32());
        return Vector128.Min(value, Vector128.Shuffle(value, Vector128.Create(1, 1, 2, 3)));
    }

    // ---- Whether an element is other than zero, and whether two have a bit in common: all ones or none ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorIsNotZero(Vector128<byte> value) =>
        AdvSimd.IsSupported ? AdvSimd.CompareTest(value, value) : ~Vector128.Equals(value, Vector128<byte>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorHasCommonBits(Vector128<byte> left, Vector128<byte> right) =>
        AdvSimd.IsSupported ? AdvSimd.CompareTest(left, right) : ~Vector128.Equals(left & right, Vector128<byte>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorIsNotZero(Vector128<ushort> value) =>
        AdvSimd.IsSupported ? AdvSimd.CompareTest(value, value) : ~Vector128.Equals(value, Vector128<ushort>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorHasCommonBits(Vector128<ushort> left, Vector128<ushort> right) =>
        AdvSimd.IsSupported ? AdvSimd.CompareTest(left, right) : ~Vector128.Equals(left & right, Vector128<ushort>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorIsNotZero(Vector128<uint> value) =>
        AdvSimd.IsSupported ? AdvSimd.CompareTest(value, value) : ~Vector128.Equals(value, Vector128<uint>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorHasCommonBits(Vector128<uint> left, Vector128<uint> right) =>
        AdvSimd.IsSupported ? AdvSimd.CompareTest(left, right) : ~Vector128.Equals(left & right, Vector128<uint>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorIsNotZero(Vector128<ulong> value) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.CompareTest(value, value) : ~Vector128.Equals(value, Vector128<ulong>.Zero);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorHasCommonBits(Vector128<ulong> left, Vector128<ulong> right) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.CompareTest(left, right) : ~Vector128.Equals(left & right, Vector128<ulong>.Zero);

    // ---- Which bytes of a vector were found, as an integer: four bits for each on Arm64, one on others (BitsOfFoundBytes of the compiler) ----

    /// <summary>The integer of a comparison's result, whose bytes are all ones or 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong FoundBytes(Vector128<byte> mask) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(mask.AsUInt16(), 4).AsUInt64().ToScalar() : mask.ExtractMostSignificantBits();

    /// <summary>It turned to the right, by four times as many bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FoundBytesTurned(long found, long by)
    {
        if (AdvSimd.IsSupported)
        {
            return (long)BitOperations.RotateRight((ulong)found, (int)by);
        }

        // (what leaves the lower end comes in at the upper one, by way of 32 bits: no upper bits have to be cut off then, which would take longer)
        int bytes = ((int)by >> 2) & 15;
        return ((uint)found >> bytes) | (((uint)found << -bytes) >> 16);
    }

    /// <summary>It with one of the four bits that Arm64 has for each byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FoundBytesByOneBit(long found, long bits) => AdvSimd.IsSupported ? found & bits : found;

    /// <summary>The place that the first byte of some has in the integer of Arm64: of its lowest bit there.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FirstFoundByte(long found, long lowest) =>
        AdvSimd.IsSupported ? BitOperations.TrailingZeroCount(found) : (4L * BitOperations.TrailingZeroCount((uint)found)) + lowest;
}
