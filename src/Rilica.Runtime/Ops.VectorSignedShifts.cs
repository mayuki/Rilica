using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// Shifts by a count that has a sign, as NEON has them (<c>sshl</c> and its kin): to the left by the lowest byte of an
/// element of another vector, and to the right where that is negative. Whether the elements have a sign is that of their
/// type. For each there is a method for counts that may differ, and one for counts that are all the same, which x64 has an
/// instruction for with every type.
/// </content>
public static unsafe partial class Ops
{
    // ---- By the count that each element has ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftBySigned<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: false, saturates: false) : ShiftBySigned(value, counts, areSame: false, rounds: false, saturates: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftBySignedRounded<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: true, saturates: false) : ShiftBySigned(value, counts, areSame: false, rounds: true, saturates: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftBySignedSaturated<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: false, saturates: true) : ShiftBySigned(value, counts, areSame: false, rounds: false, saturates: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftBySignedRoundedSaturated<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: true, saturates: true) : ShiftBySigned(value, counts, areSame: false, rounds: true, saturates: true);

    // ---- By one count, which is in all elements ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftAllBySigned<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: false, saturates: false) : ShiftBySigned(value, counts, areSame: true, rounds: false, saturates: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftAllBySignedRounded<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: true, saturates: false) : ShiftBySigned(value, counts, areSame: true, rounds: true, saturates: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftAllBySignedSaturated<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: false, saturates: true) : ShiftBySigned(value, counts, areSame: true, rounds: false, saturates: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftAllBySignedRoundedSaturated<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftBySignedWithAdvSimd(value, counts, rounds: true, saturates: true) : ShiftBySigned(value, counts, areSame: true, rounds: true, saturates: true);

    // ---- The one instruction ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftBySignedWithAdvSimd<T>(Vector128<T> value, Vector128<T> counts, bool rounds, bool saturates) where T : unmanaged, IBinaryInteger<T>
    {
        if (HasSign<T>())
        {
            return sizeof(T) switch
            {
                1 => (rounds
                    ? saturates ? AdvSimd.ShiftArithmeticRoundedSaturate(value.AsSByte(), counts.AsSByte()) : AdvSimd.ShiftArithmeticRounded(value.AsSByte(), counts.AsSByte())
                    : saturates ? AdvSimd.ShiftArithmeticSaturate(value.AsSByte(), counts.AsSByte()) : AdvSimd.ShiftArithmetic(value.AsSByte(), counts.AsSByte())).As<sbyte, T>(),
                2 => (rounds
                    ? saturates ? AdvSimd.ShiftArithmeticRoundedSaturate(value.AsInt16(), counts.AsInt16()) : AdvSimd.ShiftArithmeticRounded(value.AsInt16(), counts.AsInt16())
                    : saturates ? AdvSimd.ShiftArithmeticSaturate(value.AsInt16(), counts.AsInt16()) : AdvSimd.ShiftArithmetic(value.AsInt16(), counts.AsInt16())).As<short, T>(),
                4 => (rounds
                    ? saturates ? AdvSimd.ShiftArithmeticRoundedSaturate(value.AsInt32(), counts.AsInt32()) : AdvSimd.ShiftArithmeticRounded(value.AsInt32(), counts.AsInt32())
                    : saturates ? AdvSimd.ShiftArithmeticSaturate(value.AsInt32(), counts.AsInt32()) : AdvSimd.ShiftArithmetic(value.AsInt32(), counts.AsInt32())).As<int, T>(),
                _ => (rounds
                    ? saturates ? AdvSimd.ShiftArithmeticRoundedSaturate(value.AsInt64(), counts.AsInt64()) : AdvSimd.ShiftArithmeticRounded(value.AsInt64(), counts.AsInt64())
                    : saturates ? AdvSimd.ShiftArithmeticSaturate(value.AsInt64(), counts.AsInt64()) : AdvSimd.ShiftArithmetic(value.AsInt64(), counts.AsInt64())).As<long, T>(),
            };
        }

        return sizeof(T) switch
        {
            1 => (rounds
                ? saturates ? AdvSimd.ShiftLogicalRoundedSaturate(value.AsByte(), counts.AsSByte()) : AdvSimd.ShiftLogicalRounded(value.AsByte(), counts.AsSByte())
                : saturates ? AdvSimd.ShiftLogicalSaturate(value.AsByte(), counts.AsSByte()) : AdvSimd.ShiftLogical(value.AsByte(), counts.AsSByte())).As<byte, T>(),
            2 => (rounds
                ? saturates ? AdvSimd.ShiftLogicalRoundedSaturate(value.AsUInt16(), counts.AsInt16()) : AdvSimd.ShiftLogicalRounded(value.AsUInt16(), counts.AsInt16())
                : saturates ? AdvSimd.ShiftLogicalSaturate(value.AsUInt16(), counts.AsInt16()) : AdvSimd.ShiftLogical(value.AsUInt16(), counts.AsInt16())).As<ushort, T>(),
            4 => (rounds
                ? saturates ? AdvSimd.ShiftLogicalRoundedSaturate(value.AsUInt32(), counts.AsInt32()) : AdvSimd.ShiftLogicalRounded(value.AsUInt32(), counts.AsInt32())
                : saturates ? AdvSimd.ShiftLogicalSaturate(value.AsUInt32(), counts.AsInt32()) : AdvSimd.ShiftLogical(value.AsUInt32(), counts.AsInt32())).As<uint, T>(),
            _ => (rounds
                ? saturates ? AdvSimd.ShiftLogicalRoundedSaturate(value.AsUInt64(), counts.AsInt64()) : AdvSimd.ShiftLogicalRounded(value.AsUInt64(), counts.AsInt64())
                : saturates ? AdvSimd.ShiftLogicalSaturate(value.AsUInt64(), counts.AsInt64()) : AdvSimd.ShiftLogical(value.AsUInt64(), counts.AsInt64())).As<ulong, T>(),
        };
    }

    // ---- Elsewhere ----

    /// <remarks>
    /// To these shifts a count is a number without a sign, and one of all bits or more leaves nothing, or the sign of the
    /// element. So a negative count needs no care to the left, nor its opposite to the right: the one or the other leaves
    /// nothing, and both are the element itself where the count is 0.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftBySigned<T>(Vector128<T> value, Vector128<T> counts, bool areSame, bool rounds, bool saturates) where T : unmanaged, IBinaryInteger<T>
    {
        // (the count is the lowest byte alone, also of what is computed from it)
        var byteOfEach = sizeof(T) == 1 ? Vector128<T>.AllBitsSet : Vector128.Create(T.CreateTruncating(0xFF));
        areSame &= Sse2.IsSupported;
        var byLeft = counts & byteOfEach;
        var left = areSame ? ShiftAllLeft(value, byLeft) : ShiftEachLeft(value, byLeft);

        // To the nearest number: with one bit less, and then what is not lost of the last one. Where the count is not negative,
        // its complement is of more than all bits, and what that leaves is 0 or -1, of which this makes 0
        Vector128<T> right;
        if (rounds)
        {
            var byRight = Vector128.AndNot(byteOfEach, counts);
            right = areSame ? ShiftAllRight(value, byRight) : ShiftEachRight(value, byRight);
            right -= right >> 1;
        }
        else
        {
            var byRight = (Vector128<T>.Zero - counts) & byteOfEach;
            right = areSame ? ShiftAllRight(value, byRight) : ShiftEachRight(value, byRight);
        }

        if (!saturates && (rounds || !HasSign<T>()))
        {
            return left | right;
        }

        if (saturates)
        {
            // (what comes back is what there was where nothing was lost)
            var back = areSame ? ShiftAllRight(left, byLeft) : ShiftEachRight(left, byLeft);
            var furthest = HasSign<T>() ? (value >> ((8 * sizeof(T)) - 1)) ^ (Vector128<T>.AllBitsSet >>> 1) : Vector128<T>.AllBitsSet;
            left = Vector128.ConditionalSelect(Vector128.Equals(back, value), left, furthest);
        }

        return Vector128.ConditionalSelect(IsLowestByteNegative(counts), right, left);
    }

    /// <summary>Whether elements have a sign, which the JIT knows without a call to inline.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasSign<T>() => typeof(T) == typeof(sbyte) || typeof(T) == typeof(short) || typeof(T) == typeof(int) || typeof(T) == typeof(long);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> IsLowestByteNegative<T>(Vector128<T> value) where T : unmanaged, IBinaryInteger<T> => sizeof(T) switch
    {
        1 => Vector128.LessThan(value.AsSByte(), Vector128<sbyte>.Zero).As<sbyte, T>(),
        2 => Vector128.LessThan(value.AsInt16() << 8, Vector128<short>.Zero).As<short, T>(),
        4 => Vector128.LessThan(value.AsInt32() << 24, Vector128<int>.Zero).As<int, T>(),
        _ => Vector128.LessThan(value.AsInt64() << 56, Vector128<long>.Zero).As<long, T>(),
    };

    // (counts of eight bits that are more than all of them have no sign to VectorShiftLeft either)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftEachLeft<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        sizeof(T) == 1 ? VectorShiftLeft(value.AsByte(), counts.AsByte()).As<byte, T>() : VectorShiftLeft(value, counts);

    /// <summary>With the sign, where the elements have one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftEachRight<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> => HasSign<T>()
        ? sizeof(T) == 1 ? VectorShiftRightArithmetic(value.AsByte(), counts.AsByte()).As<byte, T>() : VectorShiftRightArithmetic(value, counts)
        : VectorShiftRight(value, counts);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftAllLeft<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        var count = counts.AsUInt64() & Vector128.Create(0xFFul);
        if (sizeof(T) == 1)
        {
            // (there is none of bytes: by those of both halves of 16 bits)
            Vector128<ushort> upper = Vector128.Create((ushort)0xFF00), pairs = value.AsUInt16();
            return (Vector128.AndNot(Sse2.ShiftLeftLogical(pairs, count.AsUInt16()), upper) | Sse2.ShiftLeftLogical(pairs & upper, count.AsUInt16())).As<ushort, T>();
        }

        return sizeof(T) switch
        {
            2 => Sse2.ShiftLeftLogical(value.AsUInt16(), count.AsUInt16()).As<ushort, T>(),
            4 => Sse2.ShiftLeftLogical(value.AsUInt32(), count.AsUInt32()).As<uint, T>(),
            _ => Sse2.ShiftLeftLogical(value.AsUInt64(), count).As<ulong, T>(),
        };
    }

    /// <summary>With the sign, where the elements have one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftAllRight<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        var count = counts.AsUInt64() & Vector128.Create(0xFFul);
        if (sizeof(T) == 1)
        {
            var upper = Vector128.Create((ushort)0xFF00);
            if (HasSign<T>())
            {
                var pairs = value.AsInt16();
                return ((Sse2.ShiftRightArithmetic(pairs << 8, count.AsInt16()).AsUInt16() >>> 8) | (Sse2.ShiftRightArithmetic(pairs, count.AsInt16()).AsUInt16() & upper)).As<ushort, T>();
            }

            var numbers = value.AsUInt16();
            return (Sse2.ShiftRightLogical(Vector128.AndNot(numbers, upper), count.AsUInt16()) | (Sse2.ShiftRightLogical(numbers, count.AsUInt16()) & upper)).As<ushort, T>();
        }

        if (!HasSign<T>())
        {
            return sizeof(T) switch
            {
                2 => Sse2.ShiftRightLogical(value.AsUInt16(), count.AsUInt16()).As<ushort, T>(),
                4 => Sse2.ShiftRightLogical(value.AsUInt32(), count.AsUInt32()).As<uint, T>(),
                _ => Sse2.ShiftRightLogical(value.AsUInt64(), count).As<ulong, T>(),
            };
        }

        if (sizeof(T) < 8)
        {
            return sizeof(T) == 2
                ? Sse2.ShiftRightArithmetic(value.AsInt16(), count.AsInt16()).As<short, T>()
                : Sse2.ShiftRightArithmetic(value.AsInt32(), count.AsInt32()).As<int, T>();
        }

        if (Avx512F.VL.IsSupported)
        {
            return Avx512F.VL.ShiftRightArithmetic(value.AsInt64(), count.AsInt64()).As<long, T>();
        }

        // (as a number that is not negative, and its sign put back)
        var signs = Vector128.LessThan(value.AsInt64(), Vector128<long>.Zero).AsUInt64();
        return (Sse2.ShiftRightLogical(value.AsUInt64() ^ signs, count) ^ signs).As<ulong, T>();
    }
}
