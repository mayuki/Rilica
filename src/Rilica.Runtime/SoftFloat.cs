using System.Numerics;
using System.Runtime.CompilerServices;

namespace Rilica.Runtime;

/// <summary>
/// A binary floating point format of IEEE 754: the digits of its significand (the one before the point among them)
/// and the bits of its exponent. A number of it is a sign, the exponent and the digits after the first, in that
/// order from the highest bit.
/// </summary>
/// <remarks>A format is a type and no value, so that the JIT compiles the arithmetic for each with its numbers as constants.</remarks>
internal interface IBinaryFormat
{
    static abstract int Precision { get; }

    static abstract int ExponentBits { get; }
}

internal readonly struct HalfFormat : IBinaryFormat
{
    public static int Precision => 11;

    public static int ExponentBits => 5;
}

internal readonly struct SingleFormat : IBinaryFormat
{
    public static int Precision => 24;

    public static int ExponentBits => 8;
}

internal readonly struct DoubleFormat : IBinaryFormat
{
    public static int Precision => 53;

    public static int ExponentBits => 11;
}

internal readonly struct QuadFormat : IBinaryFormat
{
    public static int Precision => 113;

    public static int ExponentBits => 15;
}

/// <summary>What follows from the two numbers of a format.</summary>
internal static class BinaryFormat<TFormat>
    where TFormat : struct, IBinaryFormat
{
    public static int Bits
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => TFormat.Precision + TFormat.ExponentBits;
    }

    public static int FractionBits
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => TFormat.Precision - 1;
    }

    /// <summary>The exponent's field of an infinity and of what is not a number.</summary>
    public static int MaxExponentField
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (1 << TFormat.ExponentBits) - 1;
    }

    /// <summary>What the exponent's field has more than the exponent.</summary>
    public static int Bias
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (1 << (TFormat.ExponentBits - 1)) - 1;
    }

    public static UInt128 SignBit
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => UInt128.One << (Bits - 1);
    }

    public static UInt128 Infinity
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (UInt128)(uint)MaxExponentField << FractionBits;
    }

    /// <summary>What is not a number, with the first bit of its fraction set: the quiet one.</summary>
    public static UInt128 NaN
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Infinity | (UInt128.One << (FractionBits - 1));
    }
}

/// <summary>How a number with a fraction becomes an integer.</summary>
internal enum Rounding
{
    ToEven,
    AwayFromZero,
    TowardZero,
    Down,
    Up,
}

/// <summary>
/// The arithmetic of IEEE 754 in software, for a format that the processor has none of: binary128, which is the
/// <c>long double</c> of a C program for WebAssembly or AArch64 and LLVM's <c>fp128</c>. A number is its bits in an integer.
/// </summary>
/// <remarks>
/// <para>musl's <c>printf</c> and <c>strtod</c> compute with a <c>long double</c> for every number with a fraction, so what a program
/// writes and reads depends on this, both on its last digit and on its time.</para>
/// <para>A number is taken apart into the digits of its significand in 128 bits (as two halves, which the JIT keeps in registers), the
/// first of them in the highest bit, and the exponent of that one. A result is made in the same form, with more digits than any format
/// has, and with one in the lowest bit where there is anything below: that decides between two numbers as a longer row of digits
/// would. It is rounded once, by <see cref="Round{TFormat}"/>. The format is a type parameter, so the same code is checked against
/// the processor's own doubles and floats.</para>
/// </remarks>
internal static class SoftFloat
{
    // The bits a comparison answers with: those of LLVM's predicates, so that one is true where it has the bit
    public const int Equal = 1;
    public const int Greater = 2;
    public const int Less = 4;
    public const int Unordered = 8;

    private const ulong First = 1UL << 63;

    private enum Kind
    {
        Zero,
        Finite,
        Infinity,
        NaN,
    }

    /// <summary>A number taken apart. A finite one is <c>High:Low</c> × 2^(<c>Exponent</c> − 127), with the highest bit set.</summary>
    private readonly record struct Number(Kind Kind, ulong High, ulong Low, int Exponent);

    // ---- Apart and together ----

    /// <summary>A number's bits from the highest on, so that its sign is there in each format.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (ulong High, ulong Low) Align<TFormat>(UInt128 value)
        where TFormat : struct, IBinaryFormat
    {
        if (BinaryFormat<TFormat>.Bits > 64)
        {
            value <<= 128 - BinaryFormat<TFormat>.Bits;
            return ((ulong)(value >> 64), (ulong)value);
        }

        return ((ulong)value << (64 - BinaryFormat<TFormat>.Bits), 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNegative<TFormat>(UInt128 value)
        where TFormat : struct, IBinaryFormat =>
        (long)Align<TFormat>(value).High < 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExponentField<TFormat>(ulong high)
        where TFormat : struct, IBinaryFormat =>
        (int)(high << 1 >> (64 - TFormat.ExponentBits));

    /// <summary>
    /// Whether a number is a normal one, and if so its digits and its exponent. Most are, and each operation is there for two of
    /// them in place; for others it asks <see cref="Unpack{TFormat}"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNormal<TFormat>(UInt128 value, out ulong high, out ulong low, out int exponent)
        where TFormat : struct, IBinaryFormat
    {
        (high, low) = Align<TFormat>(value);
        int field = ExponentField<TFormat>(high);

        // The digits after the first move up to where the exponent's last bit is, which the first one takes
        high = (high << TFormat.ExponentBits) | (low >> (64 - TFormat.ExponentBits)) | First;
        low <<= TFormat.ExponentBits;
        exponent = field - BinaryFormat<TFormat>.Bias;
        return (uint)(field - 1) < (uint)(BinaryFormat<TFormat>.MaxExponentField - 1);
    }

    private static Number Unpack<TFormat>(UInt128 value)
        where TFormat : struct, IBinaryFormat
    {
        if (IsNormal<TFormat>(value, out ulong high, out ulong low, out int exponent))
        {
            return new Number(Kind.Finite, high, low, exponent);
        }

        high &= ~First;
        if (exponent > 0)
        {
            return new Number((high | low) == 0 ? Kind.Infinity : Kind.NaN, 0, 0, 0);
        }

        if ((high | low) == 0)
        {
            return new Number(Kind.Zero, 0, 0, 0);
        }

        // Below the least normal number: no digit before the point, and the least exponent
        (high, low, int places) = Normalize(high, low);
        return new Number(Kind.Finite, high, low, 1 - BinaryFormat<TFormat>.Bias - places);
    }

    /// <summary>Digits moved up until the first is in the highest bit, and by how many places. One of them is not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (ulong High, ulong Low, int Places) Normalize(ulong high, ulong low)
    {
        if (high == 0)
        {
            int more = BitOperations.LeadingZeroCount(low);
            return (low << more, 0, 64 + more);
        }

        int places = BitOperations.LeadingZeroCount(high);
        return ((high << places) | (low >> 1 >> (63 - places)), low << places, places);
    }

    /// <summary>Digits moved down by one place or more. Where any that is not zero is lost, the lowest bit is set for it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (ulong High, ulong Low) MoveDown(ulong high, ulong low, int places)
    {
        if (places < 64)
        {
            return (high >> places, (high << (64 - places)) | (low >> places) | (low << (64 - places) != 0 ? 1UL : 0));
        }

        if (places < 128)
        {
            return (0, (high >> (places - 64)) | (((high << 1 << (127 - places)) | low) != 0 ? 1UL : 0));
        }

        return (0, 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static UInt128 Zero<TFormat>(bool isNegative)
        where TFormat : struct, IBinaryFormat => isNegative ? BinaryFormat<TFormat>.SignBit : UInt128.Zero;

    private static UInt128 Infinity<TFormat>(bool isNegative)
        where TFormat : struct, IBinaryFormat => BinaryFormat<TFormat>.Infinity | Zero<TFormat>(isNegative);

    /// <summary>
    /// The number of the format nearest to <c>high:low</c> × 2^(<paramref name="exponent"/> − 127), whose highest bit is set; of two
    /// as near, the one whose last digit is even.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static UInt128 Round<TFormat>(bool isNegative, ulong high, ulong low, int exponent)
        where TFormat : struct, IBinaryFormat
    {
        int field = exponent + BinaryFormat<TFormat>.Bias;
        if ((uint)(field - 1) >= (uint)(BinaryFormat<TFormat>.MaxExponentField - 1))
        {
            if (field > 0)
            {
                return Infinity<TFormat>(isNegative);
            }

            // Fewer digits, and none before the point
            (high, low) = MoveDown(high, low, 1 - field);
            field = 1;
        }

        // The digits under the exponent's field. The first digit of a normal number is one more of the field, which counts from
        // the least normal exponent; so is a carry out of the digits, of either kind of number.
        if (TFormat.Precision > 64)
        {
            int dropped = 128 - TFormat.Precision;
            ulong digits = (low >> dropped) | (high << (64 - dropped)), rounded = digits + RoundsUp(low << (64 - dropped), digits);
            high = (high >> dropped) + ((ulong)(uint)(field - 1) << (BinaryFormat<TFormat>.FractionBits - 64)) + (rounded < digits ? 1UL : 0);
            return new UInt128(high | (isNegative ? First >> (128 - BinaryFormat<TFormat>.Bits) : 0), rounded);
        }
        else
        {
            int dropped = 64 - TFormat.Precision;
            ulong digits = high >> dropped, rounded = digits + RoundsUp((high << (64 - dropped)) | (low != 0 ? 1UL : 0), digits);
            return (rounded + ((ulong)(uint)(field - 1) << BinaryFormat<TFormat>.FractionBits)) | (isNegative ? First >> (64 - BinaryFormat<TFormat>.Bits) : 0);
        }

        // (what is dropped, from the highest bit on; it has zeros below, so that one more is no carry)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong RoundsUp(ulong rest, ulong digits) => rest + (digits & 1) > First ? 1UL : 0;
    }

    // ---- Arithmetic ----

    public static UInt128 Add<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        if (IsNormal<TFormat>(left, out ulong high, out ulong low, out int exponent) &
            IsNormal<TFormat>(right, out ulong otherHigh, out ulong otherLow, out int otherExponent))
        {
            return Sum<TFormat>(IsNegative<TFormat>(left), high, low, exponent, IsNegative<TFormat>(right), otherHigh, otherLow, otherExponent);
        }

        return AddOthers<TFormat>(left, right);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UInt128 AddOthers<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(left);
        var b = Unpack<TFormat>(right);
        bool aIsNegative = IsNegative<TFormat>(left), bIsNegative = IsNegative<TFormat>(right);
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN)
        {
            return BinaryFormat<TFormat>.NaN;
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            // An infinity and its opposite have no sum
            return a.Kind == b.Kind && aIsNegative != bIsNegative ? BinaryFormat<TFormat>.NaN : a.Kind == Kind.Infinity ? left : right;
        }

        if (a.Kind == Kind.Zero)
        {
            return b.Kind == Kind.Zero ? Zero<TFormat>(aIsNegative && bIsNegative) : right;
        }

        return b.Kind == Kind.Zero ? left : Sum<TFormat>(aIsNegative, a.High, a.Low, a.Exponent, bIsNegative, b.High, b.Low, b.Exponent);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static UInt128 Sum<TFormat>(
        bool isNegative, ulong high, ulong low, int exponent, bool otherIsNegative, ulong otherHigh, ulong otherLow, int otherExponent)
        where TFormat : struct, IBinaryFormat
    {
        if (exponent < otherExponent || (exponent == otherExponent && (high < otherHigh || (high == otherHigh && low < otherLow))))
        {
            (isNegative, otherIsNegative) = (otherIsNegative, isNegative);
            (high, otherHigh) = (otherHigh, high);
            (low, otherLow) = (otherLow, low);
            (exponent, otherExponent) = (otherExponent, exponent);
        }

        // One place down, for a carry: no format has as many digits as would lose one. The lesser number goes to its place below the
        // greater, and what it loses there is far below what the result is rounded at
        low = (low >> 1) | (high << 63);
        high >>= 1;
        (otherHigh, otherLow) = MoveDown(otherHigh, otherLow, exponent - otherExponent + 1);
        if (isNegative == otherIsNegative)
        {
            low += otherLow;
            high += otherHigh + (low < otherLow ? 1UL : 0);
        }
        else
        {
            high -= otherHigh + (low < otherLow ? 1UL : 0);
            low -= otherLow;
            if ((high | low) == 0)
            {
                // Two that cancel: zero, and not the negative one
                return UInt128.Zero;
            }
        }

        (high, low, int places) = Normalize(high, low);
        return Round<TFormat>(isNegative, high, low, exponent + 1 - places);
    }

    public static UInt128 Subtract<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat => Add<TFormat>(left, right ^ BinaryFormat<TFormat>.SignBit);

    public static UInt128 Multiply<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        if (IsNormal<TFormat>(left, out ulong high, out ulong low, out int exponent) &
            IsNormal<TFormat>(right, out ulong otherHigh, out ulong otherLow, out int otherExponent))
        {
            return Product<TFormat>(IsNegative<TFormat>(left ^ right), high, low, exponent, otherHigh, otherLow, otherExponent);
        }

        return MultiplyOthers<TFormat>(left, right);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UInt128 MultiplyOthers<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(left);
        var b = Unpack<TFormat>(right);
        bool isNegative = IsNegative<TFormat>(left ^ right);
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN)
        {
            return BinaryFormat<TFormat>.NaN;
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            return a.Kind == Kind.Zero || b.Kind == Kind.Zero ? BinaryFormat<TFormat>.NaN : Infinity<TFormat>(isNegative);
        }

        return a.Kind == Kind.Zero || b.Kind == Kind.Zero
            ? Zero<TFormat>(isNegative)
            : Product<TFormat>(isNegative, a.High, a.Low, a.Exponent, b.High, b.Low, b.Exponent);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static UInt128 Product<TFormat>(
        bool isNegative, ulong high, ulong low, int exponent, ulong otherHigh, ulong otherLow, int otherExponent)
        where TFormat : struct, IBinaryFormat
    {
        // All 256 bits of it, from the lowest quarter on; of the lower two all that counts is whether they are zero
        ulong second = Math.BigMul(low, otherLow, out ulong lowest);
        ulong third = Math.BigMul(high, otherLow, out ulong part), alsoThird = Math.BigMul(low, otherHigh, out ulong alsoPart);
        ulong highest = Math.BigMul(high, otherHigh, out ulong product);
        second += part;
        ulong carry = second < part ? 1UL : 0;
        second += alsoPart;
        carry += second < alsoPart ? 1UL : 0;
        product += third;
        highest += product < third ? 1UL : 0;
        product += alsoThird;
        highest += product < alsoThird ? 1UL : 0;
        product += carry;
        highest += product < carry ? 1UL : 0;
        product |= (second | lowest) != 0 ? 1UL : 0;

        // Two numbers from one to two: the product is below four, and below two has its first digit one place lower
        exponent += otherExponent + 1;
        if ((highest & First) == 0)
        {
            highest = (highest << 1) | (product >> 63);
            product <<= 1;
            exponent--;
        }

        return Round<TFormat>(isNegative, highest, product, exponent);
    }

    public static UInt128 Divide<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(left);
        var b = Unpack<TFormat>(right);
        bool isNegative = IsNegative<TFormat>(left ^ right);
        if (a.Kind != Kind.Finite || b.Kind != Kind.Finite)
        {
            return a.Kind == Kind.NaN || b.Kind == Kind.NaN || a.Kind == b.Kind ? BinaryFormat<TFormat>.NaN
                : a.Kind == Kind.Infinity || b.Kind == Kind.Zero ? Infinity<TFormat>(isNegative)
                : Zero<TFormat>(isNegative);
        }

        // The dividend is made less than the divisor, so that the quotient of it with 128 zeros after it has 128 digits. No format has
        // so many that one is lost by it
        ulong high = a.High, low = a.Low;
        int exponent = a.Exponent - b.Exponent;
        if (high > b.High || (high == b.High && low >= b.Low))
        {
            low = (low >> 1) | (high << 63);
            high >>= 1;
        }
        else
        {
            exponent--;
        }

        ulong upper = DivideOnce(ref high, ref low, 0, b.High, b.Low), lower = DivideOnce(ref high, ref low, 0, b.High, b.Low);
        return Round<TFormat>(isNegative, upper, lower | ((high | low) != 0 ? 1UL : 0), exponent);
    }

    /// <summary>
    /// One step of a division as on paper, with digits of 64 bits: <c>high:low:next</c> by a divisor of two digits that is above
    /// <c>high:low</c> and has its highest bit set. <c>high:low</c> becomes what is left.
    /// </summary>
    private static ulong DivideOnce(ref ulong high, ref ulong low, ulong next, ulong divisorHigh, ulong divisorLow)
    {
        // By the divisor's first digit: it is as much, or one or two more
        ulong quotient, rest;
        bool isMore = true;
        if (high == divisorHigh)
        {
            quotient = ulong.MaxValue;
            rest = low + divisorHigh;
            isMore = rest >= divisorHigh;
        }
        else
        {
            quotient = Divide(high, low, divisorHigh, out rest);
        }

        ulong productHigh = Math.BigMul(quotient, divisorLow, out ulong productLow);
        while (isMore && (productHigh > rest || (productHigh == rest && productLow > next)))
        {
            quotient--;
            productHigh -= productLow < divisorLow ? 1UL : 0;
            productLow -= divisorLow;
            rest += divisorHigh;
            isMore = rest >= divisorHigh;
        }

        low = next - productLow;
        high = rest - productHigh - (next < productLow ? 1UL : 0);
        return quotient;
    }

    /// <summary>128 bits by 64: a divisor above <paramref name="high"/> whose highest bit is set. As on paper, with digits of 32 bits.</summary>
    private static ulong Divide(ulong high, ulong low, ulong divisor, out ulong rest)
    {
        ulong upper = Step(high, low >> 32, divisor, out high), lower = Step(high, (uint)low, divisor, out rest);
        return (upper << 32) + lower;

        static ulong Step(ulong high, ulong next, ulong divisor, out ulong rest)
        {
            ulong first = divisor >> 32, second = (uint)divisor, quotient = high / first, left = high - (quotient * first);
            while (quotient >> 32 != 0 || quotient * second > ((left << 32) | next))
            {
                quotient--;
                left += first;
                if (left >> 32 != 0)
                {
                    break;
                }
            }

            rest = ((high << 32) | next) - (quotient * divisor);
            return quotient;
        }
    }

    /// <summary>What is left of a division whose quotient is cut to an integer (C's <c>fmod</c>): exact.</summary>
    public static UInt128 Remainder<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(left);
        var b = Unpack<TFormat>(right);
        if (a.Kind is Kind.NaN or Kind.Infinity || b.Kind is Kind.NaN or Kind.Zero)
        {
            return BinaryFormat<TFormat>.NaN;
        }

        if (a.Kind == Kind.Zero || b.Kind == Kind.Infinity || a.Exponent < b.Exponent)
        {
            return left;
        }

        ulong high = a.High, low = a.Low;
        if (high > b.High || (high == b.High && low >= b.Low))
        {
            high -= b.High + (low < b.Low ? 1UL : 0);
            low -= b.Low;
        }

        // What is left is below the divisor now: 64 places at a time, and the rest of them before the last step
        int places = a.Exponent - b.Exponent;
        for (; places >= 64; places -= 64)
        {
            DivideOnce(ref high, ref low, 0, b.High, b.Low);
        }

        if (places > 0)
        {
            ulong next = low << places;
            low = (low >> (64 - places)) | (high << places);
            high >>= 64 - places;
            DivideOnce(ref high, ref low, next, b.High, b.Low);
        }

        if ((high | low) == 0)
        {
            return Zero<TFormat>(IsNegative<TFormat>(left));
        }

        (high, low, int up) = Normalize(high, low);
        return Round<TFormat>(IsNegative<TFormat>(left), high, low, b.Exponent - up);
    }

    /// <summary>The integer a number is rounded to, as a number of the format (<c>floor</c>, <c>trunc</c>, <c>rint</c>, ...).</summary>
    public static UInt128 RoundToIntegral<TFormat>(UInt128 value, Rounding rounding)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(value);
        if (a.Kind == Kind.NaN)
        {
            return BinaryFormat<TFormat>.NaN;
        }

        if (a.Kind != Kind.Finite || a.Exponent >= BinaryFormat<TFormat>.FractionBits)
        {
            return value;
        }

        // The integer, and the fraction from the highest bit on, which is a half
        var digits = new UInt128(a.High, a.Low);
        UInt128 integer = a.Exponent < 0 ? 0 : digits >> (127 - a.Exponent), fraction = a.Exponent < -1 ? 1 : digits << (a.Exponent + 1);
        UInt128 half = new(First, 0);
        bool isNegative = IsNegative<TFormat>(value), up = rounding switch
        {
            Rounding.ToEven => fraction > half || (fraction == half && UInt128.IsOddInteger(integer)),
            Rounding.AwayFromZero => fraction >= half,
            Rounding.Down => isNegative && fraction != 0,
            Rounding.Up => !isNegative && fraction != 0,
            _ => false,
        };
        return FromInteger<TFormat>(isNegative, integer + (up ? 1u : 0u));
    }

    /// <summary>A number times a power of two (<c>ldexp</c>).</summary>
    public static UInt128 Scale<TFormat>(UInt128 value, int exponent)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(value);

        // Past where every number is an infinity or a zero, the power says no more
        int limit = 2 * ((1 << TFormat.ExponentBits) + TFormat.Precision);
        return a.Kind switch
        {
            Kind.NaN => BinaryFormat<TFormat>.NaN,
            Kind.Finite => Round<TFormat>(IsNegative<TFormat>(value), a.High, a.Low, a.Exponent + Math.Clamp(exponent, -limit, limit)),
            _ => value,
        };
    }

    // ---- Seldom used, and by integers of any length ----

    /// <summary>A product and a sum, rounded once (<c>fma</c>).</summary>
    public static UInt128 MultiplyAdd<TFormat>(UInt128 left, UInt128 right, UInt128 addend)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(left);
        var b = Unpack<TFormat>(right);
        var c = Unpack<TFormat>(addend);
        if (a.Kind != Kind.Finite || b.Kind != Kind.Finite || c.Kind != Kind.Finite)
        {
            // Nothing is rounded twice here: either there is no product to round, or its sum is with a zero, an infinity or what is not a number
            return a.Kind != Kind.Finite || b.Kind != Kind.Finite || c.Kind == Kind.NaN ? Add<TFormat>(Multiply<TFormat>(left, right), addend)
                : c.Kind == Kind.Infinity ? addend
                : Multiply<TFormat>(left, right);
        }

        bool isNegative = IsNegative<TFormat>(left ^ right), addendIsNegative = IsNegative<TFormat>(addend);
        BigInteger product = (BigInteger)new UInt128(a.High, a.Low) * new UInt128(b.High, b.Low), other = new UInt128(c.High, c.Low);
        int exponent = a.Exponent + b.Exponent - 254, otherExponent = c.Exponent - 127;

        // Where one is far below the other it is not added digit by digit: all it decides is on which side of the other the sum is
        if (otherExponent + 130 < exponent)
        {
            (other, otherExponent) = (BigInteger.One, exponent - 2);
        }
        else if (exponent + 258 < otherExponent)
        {
            (product, exponent) = (BigInteger.One, otherExponent - 2);
        }

        int common = Math.Min(exponent, otherExponent);
        BigInteger sum = (isNegative ? -product : product) << (exponent - common);
        sum += (addendIsNegative ? -other : other) << (otherExponent - common);
        return sum.IsZero ? UInt128.Zero : RoundInteger<TFormat>(sum.Sign < 0, BigInteger.Abs(sum), common);
    }

    /// <summary>The number nearest to <paramref name="significand"/> × 2^<paramref name="exponent"/>, which is above zero.</summary>
    private static UInt128 RoundInteger<TFormat>(bool isNegative, BigInteger significand, int exponent)
        where TFormat : struct, IBinaryFormat
    {
        int dropped = (int)significand.GetBitLength() - 128;
        BigInteger digits = dropped > 0 ? significand >> dropped : significand << -dropped;
        if (dropped > 0 && digits << dropped != significand)
        {
            digits |= BigInteger.One;
        }

        var bits = (UInt128)digits;
        return Round<TFormat>(isNegative, (ulong)(bits >> 64), (ulong)bits, exponent + dropped + 127);
    }

    public static UInt128 Sqrt<TFormat>(UInt128 value)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(value);
        if (a.Kind == Kind.NaN || (IsNegative<TFormat>(value) && a.Kind != Kind.Zero))
        {
            return BinaryFormat<TFormat>.NaN;
        }

        if (a.Kind != Kind.Finite)
        {
            return value;
        }

        // An even exponent, and digits enough that the root has more than the format; then one for what is left over
        int exponent = a.Exponent - 127, shift = 128 + (exponent & 1);
        BigInteger square = (BigInteger)new UInt128(a.High, a.Low) << shift, root = IntegerSqrt(square);
        exponent = (exponent - shift) / 2;
        if (root * root != square)
        {
            root = (root << 1) | BigInteger.One;
            exponent--;
        }

        return RoundInteger<TFormat>(false, root, exponent);
    }

    /// <summary>The greatest integer whose square is not above a number (Newton's iteration from above).</summary>
    private static BigInteger IntegerSqrt(BigInteger number)
    {
        var root = BigInteger.One << (int)((number.GetBitLength() + 1) / 2);
        while (true)
        {
            var next = (root + (number / root)) >> 1;
            if (next >= root)
            {
                return root;
            }

            root = next;
        }
    }

    // ---- What a number is ----

    /// <summary>How two numbers compare: one of <see cref="Equal"/>, <see cref="Greater"/>, <see cref="Less"/>, <see cref="Unordered"/>.</summary>
    public static int Compare<TFormat>(UInt128 left, UInt128 right)
        where TFormat : struct, IBinaryFormat
    {
        var (high, low) = Align<TFormat>(left);
        var (otherHigh, otherLow) = Align<TFormat>(right);
        ulong magnitude = high & ~First, otherMagnitude = otherHigh & ~First;
        ulong infinity = (ulong)(uint)BinaryFormat<TFormat>.MaxExponentField << (63 - TFormat.ExponentBits);
        if (magnitude > infinity || (magnitude == infinity && low != 0) || otherMagnitude > infinity || (otherMagnitude == infinity && otherLow != 0))
        {
            return Unordered;
        }

        if ((high == otherHigh && low == otherLow) || (magnitude | low | otherMagnitude | otherLow) == 0)
        {
            // (the two zeros are equal)
            return Equal;
        }

        bool isNegative = (long)high < 0;
        if ((long)(high ^ otherHigh) < 0)
        {
            return isNegative ? Less : Greater;
        }

        // The bits of a number without its sign are in the order of the numbers
        return (magnitude < otherMagnitude || (magnitude == otherMagnitude && low < otherLow)) != isNegative ? Less : Greater;
    }

    public static bool IsNaN<TFormat>(UInt128 value)
        where TFormat : struct, IBinaryFormat => (value & (BinaryFormat<TFormat>.SignBit - 1)) > BinaryFormat<TFormat>.Infinity;

    /// <summary>
    /// The kind of a number, as the bit that LLVM's <c>is.fpclass</c> has for it: 1 and 2 for what is not a number
    /// (signaling, quiet), then from negative infinity to positive a bit each for infinite, normal, subnormal and
    /// zero (4, 8, 16, 32, and 64, 128, 256, 512 for the same in the other order).
    /// </summary>
    public static int ClassOf<TFormat>(UInt128 value)
        where TFormat : struct, IBinaryFormat
    {
        var (high, _) = Align<TFormat>(value);
        int exponent = ExponentField<TFormat>(high);
        bool isNegative = (long)high < 0;
        bool isWhole = (value & ((UInt128.One << BinaryFormat<TFormat>.FractionBits) - 1)) == 0;
        if (exponent == BinaryFormat<TFormat>.MaxExponentField)
        {
            return isWhole ? (isNegative ? 4 : 512) : (value & (UInt128.One << (BinaryFormat<TFormat>.FractionBits - 1))) != 0 ? 2 : 1;
        }

        if (exponent == 0)
        {
            return isWhole ? (isNegative ? 32 : 64) : isNegative ? 16 : 128;
        }

        return isNegative ? 8 : 256;
    }

    // ---- Of another format, and integers ----

    /// <summary>The number of another format nearest to a number.</summary>
    public static UInt128 Convert<TFrom, TTo>(UInt128 value)
        where TFrom : struct, IBinaryFormat
        where TTo : struct, IBinaryFormat
    {
        bool isNegative = IsNegative<TFrom>(value);
        if (IsNormal<TFrom>(value, out ulong high, out ulong low, out int exponent))
        {
            return Round<TTo>(isNegative, high, low, exponent);
        }

        var other = Unpack<TFrom>(value);
        return other.Kind switch
        {
            Kind.NaN => BinaryFormat<TTo>.NaN | Zero<TTo>(isNegative),
            Kind.Infinity => Infinity<TTo>(isNegative),
            Kind.Zero => Zero<TTo>(isNegative),
            _ => Round<TTo>(isNegative, other.High, other.Low, other.Exponent),
        };
    }

    public static UInt128 FromInteger<TFormat>(bool isNegative, UInt128 magnitude)
        where TFormat : struct, IBinaryFormat
    {
        ulong high = (ulong)(magnitude >> 64), low = (ulong)magnitude;
        if ((high | low) == 0)
        {
            return Zero<TFormat>(isNegative);
        }

        (high, low, int places) = Normalize(high, low);
        return Round<TFormat>(isNegative, high, low, 127 - places);
    }

    /// <summary>
    /// A number cut to an integer of a width, in two's complement. A number the integer has no room for is the
    /// nearest one it has, and what is not a number is zero: what C leaves open, and what LLVM's saturating
    /// conversions say.
    /// </summary>
    public static UInt128 ToInteger<TFormat>(UInt128 value, int bits, bool isSigned)
        where TFormat : struct, IBinaryFormat
    {
        var a = Unpack<TFormat>(value);
        if (a.Kind is Kind.NaN or Kind.Zero || (a.Kind == Kind.Finite && a.Exponent < 0))
        {
            return UInt128.Zero;
        }

        bool isNegative = IsNegative<TFormat>(value);
        UInt128 most = isSigned ? (UInt128.One << (bits - 1)) - (isNegative ? 0u : 1u) : isNegative ? 0 : UInt128.MaxValue >> (128 - bits);
        UInt128 magnitude = a.Kind == Kind.Infinity || a.Exponent > 127 ? most : UInt128.Min(new UInt128(a.High, a.Low) >> (127 - a.Exponent), most);
        return isNegative ? UInt128.Zero - magnitude : magnitude;
    }

    /// <summary>The same for an integer of 64 bits at most.</summary>
    public static long ToInt64<TFormat>(UInt128 value, int bits, bool isSigned)
        where TFormat : struct, IBinaryFormat
    {
        if (!IsNormal<TFormat>(value, out ulong high, out _, out int exponent) || exponent > 62)
        {
            return (long)(ulong)ToInteger<TFormat>(value, bits, isSigned);
        }

        if (exponent < 0)
        {
            return 0;
        }

        bool isNegative = IsNegative<TFormat>(value);
        ulong magnitude = high >> (63 - exponent);
        magnitude = Math.Min(magnitude, isSigned ? (1UL << (bits - 1)) - (isNegative ? 0UL : 1UL) : isNegative ? 0 : ulong.MaxValue >> (64 - bits));
        return isNegative ? -(long)magnitude : (long)magnitude;
    }
}
