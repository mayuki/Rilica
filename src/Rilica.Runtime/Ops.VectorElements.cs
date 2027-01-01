using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// What is done with each element of a vector and <c>System.Runtime.Intrinsics</c> has for some processors only: the
/// shifts by a count that each element has of its own, the counts of its bits and their opposite order, and the nearest
/// integer. The elements of the others are integers without a sign. A shift by all the bits or more shifts every bit out, as the instructions have it: zero is left, or the sign of
/// each element.
/// </content>
public static unsafe partial class Ops
{
    // ---- To the left ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftLeft<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx2.IsSupported && sizeof(T) == 4)
        {
            return Avx2.ShiftLeftLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>();
        }

        if (Avx2.IsSupported && sizeof(T) == 8)
        {
            return Avx2.ShiftLeftLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Avx512BW.VL.IsSupported && sizeof(T) == 2)
        {
            return Avx512BW.VL.ShiftLeftLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>();
        }

        if (AdvSimd.IsSupported)
        {
            return ShiftWithAdvSimd(value, Vector128.Min(counts, Vector128.Create(T.CreateTruncating(8 * sizeof(T)))));
        }

        if (Sse41.IsSupported && sizeof(T) >= 4)
        {
            return sizeof(T) == 4 ? ShiftLeftEach(value.AsUInt32(), counts.AsUInt32()).As<uint, T>() : ShiftLeftEach(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Ssse3.IsSupported && sizeof(T) == 2)
        {
            return (Avx2.IsSupported ? ShiftLeftWidened(value.AsUInt16(), counts.AsUInt16()) : ShiftLeftByProducts(value.AsUInt16(), counts.AsUInt16())).As<ushort, T>();
        }

        return ShiftLeftByBits(value, counts);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorShiftLeft<T>(Vector256<T> value, Vector256<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx2.IsSupported && sizeof(T) == 4)
        {
            return Avx2.ShiftLeftLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>();
        }

        if (Avx2.IsSupported && sizeof(T) == 8)
        {
            return Avx2.ShiftLeftLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Avx512BW.VL.IsSupported && sizeof(T) == 2)
        {
            return Avx512BW.VL.ShiftLeftLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>();
        }

        return Vector256.Create(VectorShiftLeft(value.GetLower(), counts.GetLower()), VectorShiftLeft(value.GetUpper(), counts.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorShiftLeft<T>(Vector512<T> value, Vector512<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx512F.IsSupported && sizeof(T) == 4)
        {
            return Avx512F.ShiftLeftLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>();
        }

        if (Avx512F.IsSupported && sizeof(T) == 8)
        {
            return Avx512F.ShiftLeftLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Avx512BW.IsSupported && sizeof(T) == 2)
        {
            return Avx512BW.ShiftLeftLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>();
        }

        return Vector512.Create(VectorShiftLeft(value.GetLower(), counts.GetLower()), VectorShiftLeft(value.GetUpper(), counts.GetUpper()));
    }

    // ---- To the right ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftRight<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx2.IsSupported && sizeof(T) == 4)
        {
            return Avx2.ShiftRightLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>();
        }

        if (Avx2.IsSupported && sizeof(T) == 8)
        {
            return Avx2.ShiftRightLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Avx512BW.VL.IsSupported && sizeof(T) == 2)
        {
            return Avx512BW.VL.ShiftRightLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>();
        }

        if (AdvSimd.IsSupported)
        {
            return ShiftWithAdvSimd(value, Vector128<T>.Zero - Vector128.Min(counts, Vector128.Create(T.CreateTruncating(8 * sizeof(T)))));
        }

        if (Sse41.IsSupported && sizeof(T) >= 4)
        {
            return sizeof(T) == 4 ? ShiftRightEach(value.AsUInt32(), counts.AsUInt32()).As<uint, T>() : ShiftRightEach(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Ssse3.IsSupported && sizeof(T) == 2)
        {
            return (Avx2.IsSupported ? ShiftRightWidened(value.AsUInt16(), counts.AsUInt16()) : ShiftRightByProducts(value.AsUInt16(), counts.AsUInt16())).As<ushort, T>();
        }

        return ShiftRightByBits(value, counts);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorShiftRight<T>(Vector256<T> value, Vector256<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx2.IsSupported && sizeof(T) == 4)
        {
            return Avx2.ShiftRightLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>();
        }

        if (Avx2.IsSupported && sizeof(T) == 8)
        {
            return Avx2.ShiftRightLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Avx512BW.VL.IsSupported && sizeof(T) == 2)
        {
            return Avx512BW.VL.ShiftRightLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>();
        }

        return Vector256.Create(VectorShiftRight(value.GetLower(), counts.GetLower()), VectorShiftRight(value.GetUpper(), counts.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorShiftRight<T>(Vector512<T> value, Vector512<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx512F.IsSupported && sizeof(T) == 4)
        {
            return Avx512F.ShiftRightLogicalVariable(value.AsUInt32(), counts.AsUInt32()).As<uint, T>();
        }

        if (Avx512F.IsSupported && sizeof(T) == 8)
        {
            return Avx512F.ShiftRightLogicalVariable(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>();
        }

        if (Avx512BW.IsSupported && sizeof(T) == 2)
        {
            return Avx512BW.ShiftRightLogicalVariable(value.AsUInt16(), counts.AsUInt16()).As<ushort, T>();
        }

        return Vector512.Create(VectorShiftRight(value.GetLower(), counts.GetLower()), VectorShiftRight(value.GetUpper(), counts.GetUpper()));
    }

    // ---- To the right, with the sign: what a number without one is shifted to, and the sign put back ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftRightArithmetic<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx2.IsSupported && sizeof(T) == 4)
        {
            return Avx2.ShiftRightArithmeticVariable(value.AsInt32(), counts.AsUInt32()).As<int, T>();
        }

        if (Sse41.IsSupported && sizeof(T) == 4)
        {
            var (first, second, third, fourth) = EachCount(counts.AsUInt32());
            var signed = value.AsInt32();
            return OfEach(
                Sse2.ShiftRightArithmetic(signed, first.AsInt32()).AsUInt32(), Sse2.ShiftRightArithmetic(signed, second.AsInt32()).AsUInt32(),
                Sse2.ShiftRightArithmetic(signed, third.AsInt32()).AsUInt32(), Sse2.ShiftRightArithmetic(signed, fourth.AsInt32()).AsUInt32()).As<uint, T>();
        }

        if (AdvSimd.IsSupported)
        {
            var right = Vector128<T>.Zero - Vector128.Min(counts, Vector128.Create(T.CreateTruncating(8 * sizeof(T))));
            return sizeof(T) switch
            {
                1 => AdvSimd.ShiftArithmetic(value.AsSByte(), right.AsSByte()).As<sbyte, T>(),
                2 => AdvSimd.ShiftArithmetic(value.AsInt16(), right.AsInt16()).As<short, T>(),
                4 => AdvSimd.ShiftArithmetic(value.AsInt32(), right.AsInt32()).As<int, T>(),
                _ => AdvSimd.ShiftArithmetic(value.AsInt64(), right.AsInt64()).As<long, T>(),
            };
        }

        var signs = Vector128<T>.Zero - (value >>> ((8 * sizeof(T)) - 1));
        return VectorShiftRight(value ^ signs, counts) ^ signs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorShiftRightArithmetic<T>(Vector256<T> value, Vector256<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx2.IsSupported && sizeof(T) == 4)
        {
            return Avx2.ShiftRightArithmeticVariable(value.AsInt32(), counts.AsUInt32()).As<int, T>();
        }

        if (AdvSimd.IsSupported)
        {
            return Vector256.Create(VectorShiftRightArithmetic(value.GetLower(), counts.GetLower()), VectorShiftRightArithmetic(value.GetUpper(), counts.GetUpper()));
        }

        var signs = Vector256<T>.Zero - (value >>> ((8 * sizeof(T)) - 1));
        return VectorShiftRight(value ^ signs, counts) ^ signs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorShiftRightArithmetic<T>(Vector512<T> value, Vector512<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx512F.IsSupported && sizeof(T) == 4)
        {
            return Avx512F.ShiftRightArithmeticVariable(value.AsInt32(), counts.AsUInt32()).As<int, T>();
        }

        if (AdvSimd.IsSupported)
        {
            return Vector512.Create(VectorShiftRightArithmetic(value.GetLower(), counts.GetLower()), VectorShiftRightArithmetic(value.GetUpper(), counts.GetUpper()));
        }

        var signs = Vector512<T>.Zero - (value >>> ((8 * sizeof(T)) - 1));
        return VectorShiftRight(value ^ signs, counts) ^ signs;
    }

    // ---- All elements by one count, which each element of the second vector holds, and which is less than an element has bits. It stays in a register for
    // vectors, where the instructions take it from: but for x64's shifts of 8 bits, and of 64 with the sign, which are made of others ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftLeftByOne<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftWithAdvSimd(value, counts)
        : Avx2.IsSupported && sizeof(T) >= 4 ? VectorShiftLeft(value, counts)
        : Sse41.IsSupported && sizeof(T) == 2 ? Sse2.ShiftLeftLogical(value.AsUInt16(), CountOf(counts).AsUInt16()).As<ushort, T>()
        : Sse41.IsSupported && sizeof(T) == 4 ? Sse2.ShiftLeftLogical(value.AsUInt32(), CountOf(counts).AsUInt32()).As<uint, T>()
        : Sse41.IsSupported && sizeof(T) == 8 ? Sse2.ShiftLeftLogical(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>()
        : value << FirstCount(counts);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorShiftLeftByOne<T>(Vector256<T> value, Vector256<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        !Avx2.IsSupported ? Vector256.Create(VectorShiftLeftByOne(value.GetLower(), counts.GetLower()), VectorShiftLeftByOne(value.GetUpper(), counts.GetLower()))
        : sizeof(T) >= 4 ? VectorShiftLeft(value, counts)
        : sizeof(T) == 2 ? Avx2.ShiftLeftLogical(value.AsUInt16(), CountOf(counts.GetLower()).AsUInt16()).As<ushort, T>()
        : value << FirstCount(counts.GetLower());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorShiftLeftByOne<T>(Vector512<T> value, Vector512<T> counts) where T : unmanaged, IBinaryInteger<T> =>
        Avx512BW.IsSupported && sizeof(T) >= 4 ? VectorShiftLeft(value, counts)
        : Avx512BW.IsSupported && sizeof(T) == 2 ? Avx512BW.ShiftLeftLogical(value.AsUInt16(), CountOf(counts.GetLower().GetLower()).AsUInt16()).As<ushort, T>()
        : Vector512.Create(VectorShiftLeftByOne(value.GetLower(), counts.GetLower()), VectorShiftLeftByOne(value.GetUpper(), counts.GetLower()));

    // (Arm64 shifts to the right by a count below 0)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftRightByOne<T>(Vector128<T> value, Vector128<T> counts, Vector128<T> negated) where T : unmanaged, IBinaryInteger<T> =>
        AdvSimd.IsSupported ? ShiftWithAdvSimd(value, negated)
        : Avx2.IsSupported && sizeof(T) >= 4 ? VectorShiftRight(value, counts)
        : Sse41.IsSupported && sizeof(T) == 2 ? Sse2.ShiftRightLogical(value.AsUInt16(), CountOf(counts).AsUInt16()).As<ushort, T>()
        : Sse41.IsSupported && sizeof(T) == 4 ? Sse2.ShiftRightLogical(value.AsUInt32(), CountOf(counts).AsUInt32()).As<uint, T>()
        : Sse41.IsSupported && sizeof(T) == 8 ? Sse2.ShiftRightLogical(value.AsUInt64(), counts.AsUInt64()).As<ulong, T>()
        : value >>> FirstCount(counts);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorShiftRightByOne<T>(Vector256<T> value, Vector256<T> counts, Vector256<T> negated) where T : unmanaged, IBinaryInteger<T> =>
        !Avx2.IsSupported ? Vector256.Create(
            VectorShiftRightByOne(value.GetLower(), counts.GetLower(), negated.GetLower()),
            VectorShiftRightByOne(value.GetUpper(), counts.GetLower(), negated.GetLower()))
        : sizeof(T) >= 4 ? VectorShiftRight(value, counts)
        : sizeof(T) == 2 ? Avx2.ShiftRightLogical(value.AsUInt16(), CountOf(counts.GetLower()).AsUInt16()).As<ushort, T>()
        : value >>> FirstCount(counts.GetLower());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorShiftRightByOne<T>(Vector512<T> value, Vector512<T> counts, Vector512<T> negated) where T : unmanaged, IBinaryInteger<T> =>
        Avx512BW.IsSupported && sizeof(T) >= 4 ? VectorShiftRight(value, counts)
        : Avx512BW.IsSupported && sizeof(T) == 2 ? Avx512BW.ShiftRightLogical(value.AsUInt16(), CountOf(counts.GetLower().GetLower()).AsUInt16()).As<ushort, T>()
        : Vector512.Create(
            VectorShiftRightByOne(value.GetLower(), counts.GetLower(), negated.GetLower()),
            VectorShiftRightByOne(value.GetUpper(), counts.GetLower(), negated.GetLower()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorShiftRightArithmeticByOne<T>(Vector128<T> value, Vector128<T> counts, Vector128<T> negated) where T : unmanaged, IBinaryInteger<T>
    {
        if (AdvSimd.IsSupported)
        {
            return sizeof(T) switch
            {
                1 => AdvSimd.ShiftArithmetic(value.AsSByte(), negated.AsSByte()).As<sbyte, T>(),
                2 => AdvSimd.ShiftArithmetic(value.AsInt16(), negated.AsInt16()).As<short, T>(),
                4 => AdvSimd.ShiftArithmetic(value.AsInt32(), negated.AsInt32()).As<int, T>(),
                _ => AdvSimd.ShiftArithmetic(value.AsInt64(), negated.AsInt64()).As<long, T>(),
            };
        }

        return Avx2.IsSupported && sizeof(T) == 4 ? VectorShiftRightArithmetic(value, counts)
            : Sse41.IsSupported && sizeof(T) == 2 ? Sse2.ShiftRightArithmetic(value.AsInt16(), CountOf(counts).AsInt16()).As<short, T>()
            : Sse41.IsSupported && sizeof(T) == 4 ? Sse2.ShiftRightArithmetic(value.AsInt32(), CountOf(counts).AsInt32()).As<int, T>()
            : sizeof(T) switch
            {
                1 => (value.AsSByte() >> FirstCount(counts)).As<sbyte, T>(),
                2 => (value.AsInt16() >> FirstCount(counts)).As<short, T>(),
                4 => (value.AsInt32() >> FirstCount(counts)).As<int, T>(),
                _ => (value.AsInt64() >> FirstCount(counts)).As<long, T>(),
            };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorShiftRightArithmeticByOne<T>(Vector256<T> value, Vector256<T> counts, Vector256<T> negated) where T : unmanaged, IBinaryInteger<T> =>
        !Avx2.IsSupported ? Vector256.Create(
            VectorShiftRightArithmeticByOne(value.GetLower(), counts.GetLower(), negated.GetLower()),
            VectorShiftRightArithmeticByOne(value.GetUpper(), counts.GetLower(), negated.GetLower()))
        : sizeof(T) switch
        {
            1 => (value.AsSByte() >> FirstCount(counts.GetLower())).As<sbyte, T>(),
            2 => Avx2.ShiftRightArithmetic(value.AsInt16(), CountOf(counts.GetLower()).AsInt16()).As<short, T>(),
            4 => VectorShiftRightArithmetic(value, counts),
            _ => (value.AsInt64() >> FirstCount(counts.GetLower())).As<long, T>(),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorShiftRightArithmeticByOne<T>(Vector512<T> value, Vector512<T> counts, Vector512<T> negated) where T : unmanaged, IBinaryInteger<T> =>
        Avx512BW.IsSupported && sizeof(T) >= 4 ? VectorShiftRightArithmetic(value, counts)
        : Avx512BW.IsSupported && sizeof(T) == 2 ? Avx512BW.ShiftRightArithmetic(value.AsInt16(), CountOf(counts.GetLower().GetLower()).AsInt16()).As<short, T>()
        : Vector512.Create(
            VectorShiftRightArithmeticByOne(value.GetLower(), counts.GetLower(), negated.GetLower()),
            VectorShiftRightArithmeticByOne(value.GetUpper(), counts.GetLower(), negated.GetLower()));

    // (what x64 shifts all elements by is the lower half of a vector)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> CountOf<T>(Vector128<T> counts) where T : unmanaged =>
        sizeof(T) == 2 ? Sse41.ConvertToVector128Int64(counts.AsUInt16()) : Sse41.ConvertToVector128Int64(counts.AsUInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FirstCount<T>(Vector128<T> counts) where T : unmanaged => (int)VectorFirst(counts.AsUInt32()) & ((8 * sizeof(T)) - 1);

    // ---- What there is no instruction for ----

    /// <summary>To the left by a count, or to the right by a negative one, of no more than all the bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> ShiftWithAdvSimd<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged => sizeof(T) switch
    {
        1 => AdvSimd.ShiftLogical(value.AsByte(), counts.AsSByte()).As<byte, T>(),
        2 => AdvSimd.ShiftLogical(value.AsUInt16(), counts.AsInt16()).As<ushort, T>(),
        4 => AdvSimd.ShiftLogical(value.AsUInt32(), counts.AsInt32()).As<uint, T>(),
        _ => AdvSimd.ShiftLogical(value.AsUInt64(), counts.AsInt64()).As<ulong, T>(),
    };

    // (as numbers of 32 bits, whose counts are the same: what is shifted past the 16 is cut)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ShiftLeftWidened(Vector128<ushort> value, Vector128<ushort> counts)
    {
        var shifted = Avx2.ShiftLeftLogicalVariable(Avx2.ConvertToVector256Int32(value).AsUInt32(), Avx2.ConvertToVector256Int32(counts).AsUInt32());
        return Vector128.Narrow(shifted.GetLower(), shifted.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ShiftRightWidened(Vector128<ushort> value, Vector128<ushort> counts)
    {
        var shifted = Avx2.ShiftRightLogicalVariable(Avx2.ConvertToVector256Int32(value).AsUInt32(), Avx2.ConvertToVector256Int32(counts).AsUInt32());
        return Vector128.Narrow(shifted.GetLower(), shifted.GetUpper());
    }

    // (without AVX2 a processor shifts all by one count, the lower 64 bits of a vector: by each in turn, and of each the element
    // whose count it was)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ShiftLeftEach(Vector128<uint> value, Vector128<uint> counts)
    {
        var (first, second, third, fourth) = EachCount(counts);
        return OfEach(
            Sse2.ShiftLeftLogical(value, first), Sse2.ShiftLeftLogical(value, second), Sse2.ShiftLeftLogical(value, third), Sse2.ShiftLeftLogical(value, fourth));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftLeftEach(Vector128<ulong> value, Vector128<ulong> counts) => Sse41.Blend(
        Sse2.ShiftLeftLogical(value, counts).AsUInt16(), Sse2.ShiftLeftLogical(value, Sse2.UnpackHigh(counts, counts)).AsUInt16(), 0b1111_0000).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ShiftRightEach(Vector128<uint> value, Vector128<uint> counts)
    {
        var (first, second, third, fourth) = EachCount(counts);
        return OfEach(
            Sse2.ShiftRightLogical(value, first), Sse2.ShiftRightLogical(value, second), Sse2.ShiftRightLogical(value, third), Sse2.ShiftRightLogical(value, fourth));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ShiftRightEach(Vector128<ulong> value, Vector128<ulong> counts) => Sse41.Blend(
        Sse2.ShiftRightLogical(value, counts).AsUInt16(), Sse2.ShiftRightLogical(value, Sse2.UnpackHigh(counts, counts)).AsUInt16(), 0b1111_0000).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<uint> First, Vector128<uint> Second, Vector128<uint> Third, Vector128<uint> Fourth) EachCount(Vector128<uint> counts)
    {
        var lower = Sse2.UnpackLow(counts, Vector128<uint>.Zero).AsUInt64();
        var upper = Sse2.UnpackHigh(counts, Vector128<uint>.Zero).AsUInt64();
        return (lower.AsUInt32(), Sse2.UnpackHigh(lower, lower).AsUInt32(), upper.AsUInt32(), Sse2.UnpackHigh(upper, upper).AsUInt32());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> OfEach(Vector128<uint> first, Vector128<uint> second, Vector128<uint> third, Vector128<uint> fourth)
    {
        var lower = Sse41.Blend(first.AsUInt16(), second.AsUInt16(), 0b0000_1100);
        var upper = Sse41.Blend(third.AsUInt16(), fourth.AsUInt16(), 0b1100_0000);
        return Sse41.Blend(lower, upper, 0b1111_0000).AsUInt32();
    }

    // (nor does one without AVX2 widen eight elements at once. It multiplies them by numbers of their own, though: a shift to the left is a product with a
    // power of two, and one to the right the higher half of a product with the power that shifts the other bits out)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<ushort> ShiftLeftByProducts(Vector128<ushort> value, Vector128<ushort> counts) =>
        value * PowersOfTwo(Vector128.Min(counts, Vector128.Create((ushort)16)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<ushort> ShiftRightByProducts(Vector128<ushort> value, Vector128<ushort> counts) =>
        Sse2.MultiplyHigh(value, PowersOfTwo(Sse2.SubtractSaturate(Vector128.Create((ushort)16), counts))) | (value & Vector128.Equals(counts, Vector128<ushort>.Zero));

    /// <summary>Two to the power of each element, which is 16 at most, where it is zero.</summary>
    /// <remarks>
    /// Each byte of a power is looked up in a table by the exponent, in which the exponents from 8 on have none in the lower byte: the higher has them,
    /// and is looked up with that bit the other way round. A byte whose highest bit is set, as only an exponent of 16 has it after the sum, gives zero.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> PowersOfTwo(Vector128<ushort> exponents) => Ssse3.Shuffle(
        Vector128.Create(1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0),
        (((exponents | (exponents << 8)) ^ Vector128.Create((ushort)0x0800)) + Vector128.Create((ushort)0x7070)).AsByte()).AsUInt16();

    /// <summary>For each bit of the counts, shifts the elements whose count has it by what the bit is worth.</summary>
    private static Vector128<T> ShiftLeftByBits<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        int bits = 8 * sizeof(T);
        for (int by = 1; by < bits; by <<= 1)
        {
            value = Vector128.ConditionalSelect(Vector128.Equals(counts & Vector128.Create(T.CreateTruncating(by)), Vector128<T>.Zero), value, value << by);
        }

        return value & Vector128.LessThan(counts, Vector128.Create(T.CreateTruncating(bits)));
    }

    private static Vector128<T> ShiftRightByBits<T>(Vector128<T> value, Vector128<T> counts) where T : unmanaged, IBinaryInteger<T>
    {
        int bits = 8 * sizeof(T);
        for (int by = 1; by < bits; by <<= 1)
        {
            value = Vector128.ConditionalSelect(Vector128.Equals(counts & Vector128.Create(T.CreateTruncating(by)), Vector128<T>.Zero), value, value >>> by);
        }

        return value & Vector128.LessThan(counts, Vector128.Create(T.CreateTruncating(bits)));
    }

    // ---- Counts of bits ----

    /// <summary>How many bits of each element are set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorPopCount<T>(Vector128<T> value) where T : unmanaged, IBinaryInteger<T>
    {
        // Of each byte: of its halves, by a table. Then the sums of two bytes, of two of those, and so on
        var bytes = value.AsByte();
        Vector128<byte> counts;
        if (AdvSimd.IsSupported)
        {
            counts = AdvSimd.PopCount(bytes);
        }
        else
        {
            var table = Vector128.Create((byte)0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4);
            var low = Vector128.Create((byte)0x0F);
            counts = Vector128.ShuffleNative(table, bytes & low) + Vector128.ShuffleNative(table, (bytes >>> 4) & low);
        }

        if (sizeof(T) == 1)
        {
            return counts.As<byte, T>();
        }

        var pairs = (counts.AsUInt16() & Vector128.Create((ushort)0x00FF)) + (counts.AsUInt16() >>> 8);
        if (sizeof(T) == 2)
        {
            return pairs.As<ushort, T>();
        }

        var words = (pairs.AsUInt32() & Vector128.Create(0x0000FFFFu)) + (pairs.AsUInt32() >>> 16);
        return sizeof(T) == 4
            ? words.As<uint, T>()
            : ((words.AsUInt64() & Vector128.Create(0x00000000FFFFFFFFul)) + (words.AsUInt64() >>> 32)).As<ulong, T>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorPopCount<T>(Vector256<T> value) where T : unmanaged, IBinaryInteger<T> =>
        Vector256.Create(VectorPopCount(value.GetLower()), VectorPopCount(value.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorPopCount<T>(Vector512<T> value) where T : unmanaged, IBinaryInteger<T> =>
        Vector512.Create(VectorPopCount(value.GetLower()), VectorPopCount(value.GetUpper()));

    /// <summary>How many zeros are above the highest bit of each element that is set: all of them where none is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorLeadingZeroCount<T>(Vector128<T> value) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx512CD.VL.IsSupported && sizeof(T) == 8)
        {
            return Avx512CD.VL.LeadingZeroCount(value.AsUInt64()).As<ulong, T>();
        }

        if (Avx512CD.VL.IsSupported && sizeof(T) == 4)
        {
            return Avx512CD.VL.LeadingZeroCount(value.AsUInt32()).As<uint, T>();
        }

        if (Avx512CD.VL.IsSupported && sizeof(T) == 2)
        {
            // (as numbers of 32 bits, which have 16 zeros more)
            var counts = Avx512CD.VL.LeadingZeroCount(Avx2.ConvertToVector256Int32(value.AsUInt16()));
            return (Avx512F.VL.ConvertToVector128UInt16(counts.AsUInt32()) - Vector128.Create((ushort)16)).As<ushort, T>();
        }

        if (AdvSimd.IsSupported && sizeof(T) < 8)
        {
            return sizeof(T) switch
            {
                1 => AdvSimd.LeadingZeroCount(value.AsByte()).As<byte, T>(),
                2 => AdvSimd.LeadingZeroCount(value.AsUInt16()).As<ushort, T>(),
                _ => AdvSimd.LeadingZeroCount(value.AsUInt32()).As<uint, T>(),
            };
        }

        // Every bit below the highest is set as well: then those that are not are the zeros
        value |= value >>> 1;
        value |= value >>> 2;
        value |= value >>> 4;
        value |= sizeof(T) > 1 ? value >>> 8 : default;
        value |= sizeof(T) > 2 ? value >>> 16 : default;
        value |= sizeof(T) > 4 ? value >>> 32 : default;
        return VectorPopCount(~value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorLeadingZeroCount<T>(Vector256<T> value) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx512CD.VL.IsSupported && sizeof(T) == 8)
        {
            return Avx512CD.VL.LeadingZeroCount(value.AsUInt64()).As<ulong, T>();
        }

        return Avx512CD.VL.IsSupported && sizeof(T) == 4
            ? Avx512CD.VL.LeadingZeroCount(value.AsUInt32()).As<uint, T>()
            : Vector256.Create(VectorLeadingZeroCount(value.GetLower()), VectorLeadingZeroCount(value.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorLeadingZeroCount<T>(Vector512<T> value) where T : unmanaged, IBinaryInteger<T>
    {
        if (Avx512CD.IsSupported && sizeof(T) == 8)
        {
            return Avx512CD.LeadingZeroCount(value.AsUInt64()).As<ulong, T>();
        }

        return Avx512CD.IsSupported && sizeof(T) == 4
            ? Avx512CD.LeadingZeroCount(value.AsUInt32()).As<uint, T>()
            : Vector512.Create(VectorLeadingZeroCount(value.GetLower()), VectorLeadingZeroCount(value.GetUpper()));
    }

    /// <summary>How many zeros are below the lowest bit of each element that is set: all of them where none is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorTrailingZeroCount<T>(Vector128<T> value) where T : unmanaged, IBinaryInteger<T> =>
        VectorPopCount(~value & (value - Vector128<T>.One));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorTrailingZeroCount<T>(Vector256<T> value) where T : unmanaged, IBinaryInteger<T> =>
        VectorPopCount(~value & (value - Vector256<T>.One));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorTrailingZeroCount<T>(Vector512<T> value) where T : unmanaged, IBinaryInteger<T> =>
        VectorPopCount(~value & (value - Vector512<T>.One));

    /// <summary>The bits of each element in the opposite order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorBitReverse<T>(Vector128<T> value) where T : unmanaged, IBinaryInteger<T>
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            var reversed = AdvSimd.Arm64.ReverseElementBits(value.AsByte());
            return sizeof(T) switch
            {
                1 => reversed.As<byte, T>(),
                2 => AdvSimd.ReverseElement8(reversed.AsUInt16()).As<ushort, T>(),
                4 => AdvSimd.ReverseElement8(reversed.AsUInt32()).As<uint, T>(),
                _ => AdvSimd.ReverseElement8(reversed.AsUInt64()).As<ulong, T>(),
            };
        }

        // The bytes in the opposite order, and then the halves of each by a table
        var bytes = value.AsByte();
        bytes = sizeof(T) switch
        {
            1 => bytes,
            2 => Vector128.Shuffle(bytes, Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14)),
            4 => Vector128.Shuffle(bytes, Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12)),
            _ => Vector128.Shuffle(bytes, Vector128.Create((byte)7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8)),
        };
        var ofUpper = Vector128.Create((byte)0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15);
        var ofLower = Vector128.Create((byte)0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0, 0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0);
        return (Vector128.ShuffleNative(ofUpper, bytes >>> 4) | Vector128.ShuffleNative(ofLower, bytes & Vector128.Create((byte)0x0F))).As<byte, T>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<T> VectorBitReverse<T>(Vector256<T> value) where T : unmanaged, IBinaryInteger<T> =>
        Vector256.Create(VectorBitReverse(value.GetLower()), VectorBitReverse(value.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<T> VectorBitReverse<T>(Vector512<T> value) where T : unmanaged, IBinaryInteger<T> =>
        Vector512.Create(VectorBitReverse(value.GetLower()), VectorBitReverse(value.GetUpper()));

    // ---- The nearest integer, of two that are as near the one farther from zero (round) ----
    //
    // Half of one is added and the rest cut off. It is the number before a half, since the number before a half and a half are
    // one after they are rounded; what is a half already is still made one by that.

    private const float BeforeHalfF32 = 0.49999997f;

    private const double BeforeHalfF64 = 0.49999999999999994;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> VectorRoundAwayFromZero(Vector128<float> value) => AdvSimd.IsSupported
        ? AdvSimd.RoundAwayFromZero(value)
        : Vector128.Truncate(value + Vector128.CopySign(Vector128.Create(BeforeHalfF32), value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<double> VectorRoundAwayFromZero(Vector128<double> value) => AdvSimd.Arm64.IsSupported
        ? AdvSimd.Arm64.RoundAwayFromZero(value)
        : Vector128.Truncate(value + Vector128.CopySign(Vector128.Create(BeforeHalfF64), value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> VectorRoundAwayFromZero(Vector256<float> value) =>
        Vector256.Truncate(value + Vector256.CopySign(Vector256.Create(BeforeHalfF32), value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<double> VectorRoundAwayFromZero(Vector256<double> value) =>
        Vector256.Truncate(value + Vector256.CopySign(Vector256.Create(BeforeHalfF64), value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> VectorRoundAwayFromZero(Vector512<float> value) =>
        Vector512.Truncate(value + Vector512.CopySign(Vector512.Create(BeforeHalfF32), value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<double> VectorRoundAwayFromZero(Vector512<double> value) =>
        Vector512.Truncate(value + Vector512.CopySign(Vector512.Create(BeforeHalfF64), value));
}
