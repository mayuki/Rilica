using System.Numerics;

namespace Rilica.Runtime;

/// <summary>
/// A binary floating point format of IEEE 754: the digits of its significand (the one before the point among them)
/// and the bits of its exponent. A number of it is a sign, the exponent and the digits after the first, in that
/// order from the highest bit.
/// </summary>
internal readonly record struct BinaryFormat(int Precision, int ExponentBits)
{
    public static readonly BinaryFormat Half = new(11, 5);
    public static readonly BinaryFormat Single = new(24, 8);
    public static readonly BinaryFormat Double = new(53, 11);
    public static readonly BinaryFormat Quad = new(113, 15);

    public int Bits => Precision + ExponentBits;

    public int FractionBits => Precision - 1;

    /// <summary>The exponent's field of an infinity and of what is not a number.</summary>
    public int MaxExponentField => (1 << ExponentBits) - 1;

    public int Bias => (1 << (ExponentBits - 1)) - 1;

    /// <summary>The exponent of the least normal number; below it a number has fewer digits.</summary>
    public int MinExponent => 1 - Bias;

    public UInt128 SignBit => UInt128.One << (Bits - 1);

    public UInt128 Infinity => (UInt128)MaxExponentField << FractionBits;

    /// <summary>What is not a number, with the first bit of its fraction set: the quiet one.</summary>
    public UInt128 NaN => Infinity | (UInt128.One << (FractionBits - 1));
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
/// <c>long double</c> of a C program for WebAssembly and LLVM's <c>fp128</c>. A number is its bits in an integer.
/// </summary>
/// <remarks>
/// Every operation computes its exact result as an integer of any length and an exponent of two, and rounds it once
/// to the nearest number of the format, to the even one of two as near. That is slow and plain: a program for which
/// the time of its long doubles matters is rare, and a wrong last digit in a C library's conversion of a number is
/// not. The format is a parameter, so the same code is checked against the processor's own doubles and floats.
/// </remarks>
internal static class SoftFloat
{
    // The bits a comparison answers with: those of LLVM's predicates, so that one is true where it has the bit
    public const int Equal = 1;
    public const int Greater = 2;
    public const int Less = 4;
    public const int Unordered = 8;

    private enum Kind
    {
        Zero,
        Finite,
        Infinity,
        NaN,
    }

    /// <summary>A number taken apart: a finite one is <c>Significand</c> × 2^<c>Exponent</c>, with its sign apart.</summary>
    private readonly record struct Number(Kind Kind, bool IsNegative, BigInteger Significand, int Exponent);

    private static Number Unpack(UInt128 bits, in BinaryFormat format)
    {
        UInt128 fraction = bits & ((UInt128.One << format.FractionBits) - 1);
        int exponent = (int)(uint)(bits >> format.FractionBits) & format.MaxExponentField;
        bool isNegative = (bits & format.SignBit) != 0;
        if (exponent == format.MaxExponentField)
        {
            return new Number(fraction == 0 ? Kind.Infinity : Kind.NaN, isNegative, BigInteger.Zero, 0);
        }

        if (exponent == 0)
        {
            // Below the least normal number: no digit before the point, and the least exponent
            return fraction == 0
                ? new Number(Kind.Zero, isNegative, BigInteger.Zero, 0)
                : new Number(Kind.Finite, isNegative, fraction, format.MinExponent - format.FractionBits);
        }

        return new Number(
            Kind.Finite, isNegative, fraction | (UInt128.One << format.FractionBits), exponent - format.Bias - format.FractionBits);
    }

    private static UInt128 Zero(bool isNegative, in BinaryFormat format) => isNegative ? format.SignBit : UInt128.Zero;

    private static UInt128 Infinity(bool isNegative, in BinaryFormat format) => format.Infinity | Zero(isNegative, format);

    /// <summary>
    /// The number of the format nearest to <paramref name="significand"/> × 2^<paramref name="exponent"/>, which is
    /// above zero; of two as near, the one whose last digit is even.
    /// </summary>
    private static UInt128 Round(bool isNegative, BigInteger significand, int exponent, in BinaryFormat format)
    {
        int length = (int)significand.GetBitLength();
        long leading = (long)exponent + length - 1;

        // The digits there is room for: the format's, or fewer where the number is below the least normal one
        long kept = leading >= format.MinExponent ? format.Precision : format.Precision - (format.MinExponent - leading);
        if (kept < 0)
        {
            return Zero(isNegative, format);
        }

        int dropped = (int)(length - kept);
        BigInteger digits;
        if (dropped <= 0)
        {
            digits = significand << -dropped;
        }
        else
        {
            digits = significand >> dropped;
            BigInteger rest = significand & ((BigInteger.One << dropped) - 1);
            int toHalf = rest.CompareTo(BigInteger.One << (dropped - 1));
            if (toHalf > 0 || (toHalf == 0 && !digits.IsEven))
            {
                digits += BigInteger.One;
            }
        }

        // The digits under the exponent's field. The first digit of a normal number is one more of the field, which
        // counts from the least normal exponent; so is a carry out of the digits, of either kind of number.
        BigInteger encoding = ((BigInteger)Math.Max(leading - format.MinExponent, 0) << format.FractionBits) + digits;
        if (encoding >= (BigInteger)format.Infinity)
        {
            return Infinity(isNegative, format);
        }

        return (UInt128)encoding | Zero(isNegative, format);
    }

    /// <summary>
    /// The sum of two numbers that are not zero, each a significand of any length. Where one is far below the other
    /// it is not added digit by digit: all it decides is on which side of the other the sum is.
    /// </summary>
    private static UInt128 Sum(
        bool isNegative, BigInteger significand, int exponent, bool otherIsNegative, BigInteger other, int otherExponent, in BinaryFormat format)
    {
        long leading = exponent + significand.GetBitLength() - 1, otherLeading = otherExponent + other.GetBitLength() - 1;
        if (leading < otherLeading)
        {
            (isNegative, otherIsNegative) = (otherIsNegative, isNegative);
            (significand, other) = (other, significand);
            (exponent, otherExponent) = (otherExponent, exponent);
            otherLeading = leading;
        }

        // The greater one's last digit is put below where a result is rounded; what is below that digit is small
        int more = format.Precision + 3 - (int)significand.GetBitLength();
        if (more > 0)
        {
            significand <<= more;
            exponent -= more;
        }

        if (otherLeading < exponent - 3)
        {
            other = BigInteger.One;
            otherExponent = exponent - 4;
        }

        int common = Math.Min(exponent, otherExponent);
        BigInteger left = significand << (exponent - common), right = other << (otherExponent - common);
        BigInteger sum = (isNegative ? -left : left) + (otherIsNegative ? -right : right);

        // Two that cancel: zero, and not the negative one
        return sum.IsZero ? UInt128.Zero : Round(sum.Sign < 0, BigInteger.Abs(sum), common, format);
    }

    public static UInt128 Add(UInt128 left, UInt128 right, in BinaryFormat format)
    {
        var a = Unpack(left, format);
        var b = Unpack(right, format);
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN)
        {
            return format.NaN;
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            // An infinity and its opposite have no sum
            return a.Kind == b.Kind && a.IsNegative != b.IsNegative ? format.NaN : a.Kind == Kind.Infinity ? left : right;
        }

        if (a.Kind == Kind.Zero)
        {
            return b.Kind == Kind.Zero ? Zero(a.IsNegative && b.IsNegative, format) : right;
        }

        if (b.Kind == Kind.Zero)
        {
            return left;
        }

        return Sum(a.IsNegative, a.Significand, a.Exponent, b.IsNegative, b.Significand, b.Exponent, format);
    }

    public static UInt128 Subtract(UInt128 left, UInt128 right, in BinaryFormat format) => Add(left, right ^ format.SignBit, format);

    public static UInt128 Multiply(UInt128 left, UInt128 right, in BinaryFormat format)
    {
        var a = Unpack(left, format);
        var b = Unpack(right, format);
        bool isNegative = a.IsNegative != b.IsNegative;
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN)
        {
            return format.NaN;
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            return a.Kind == Kind.Zero || b.Kind == Kind.Zero ? format.NaN : Infinity(isNegative, format);
        }

        if (a.Kind == Kind.Zero || b.Kind == Kind.Zero)
        {
            return Zero(isNegative, format);
        }

        return Round(isNegative, a.Significand * b.Significand, a.Exponent + b.Exponent, format);
    }

    public static UInt128 Divide(UInt128 left, UInt128 right, in BinaryFormat format)
    {
        var a = Unpack(left, format);
        var b = Unpack(right, format);
        bool isNegative = a.IsNegative != b.IsNegative;
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN)
        {
            return format.NaN;
        }

        if (a.Kind == Kind.Infinity)
        {
            return b.Kind == Kind.Infinity ? format.NaN : Infinity(isNegative, format);
        }

        if (b.Kind == Kind.Infinity)
        {
            return Zero(isNegative, format);
        }

        if (b.Kind == Kind.Zero)
        {
            return a.Kind == Kind.Zero ? format.NaN : Infinity(isNegative, format);
        }

        if (a.Kind == Kind.Zero)
        {
            return Zero(isNegative, format);
        }

        // A quotient of more digits than the format has, and one more that says whether anything is left over
        int shift = 2 * format.Precision + 2;
        var quotient = BigInteger.DivRem(a.Significand << shift, b.Significand, out var remainder);
        int exponent = a.Exponent - b.Exponent - shift;
        if (!remainder.IsZero)
        {
            quotient = (quotient << 1) | BigInteger.One;
            exponent--;
        }

        return Round(isNegative, quotient, exponent, format);
    }

    /// <summary>What is left of a division whose quotient is cut to an integer (C's <c>fmod</c>): exact.</summary>
    public static UInt128 Remainder(UInt128 left, UInt128 right, in BinaryFormat format)
    {
        var a = Unpack(left, format);
        var b = Unpack(right, format);
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN || a.Kind == Kind.Infinity || b.Kind == Kind.Zero)
        {
            return format.NaN;
        }

        if (b.Kind == Kind.Infinity || a.Kind == Kind.Zero)
        {
            return left;
        }

        BigInteger rest;
        int exponent;
        if (a.Exponent >= b.Exponent)
        {
            rest = BigInteger.Remainder(a.Significand << (a.Exponent - b.Exponent), b.Significand);
            exponent = b.Exponent;
        }
        else if (b.Exponent - a.Exponent > format.Precision)
        {
            // The divisor is above every digit of the dividend
            return left;
        }
        else
        {
            rest = BigInteger.Remainder(a.Significand, b.Significand << (b.Exponent - a.Exponent));
            exponent = a.Exponent;
        }

        return rest.IsZero ? Zero(a.IsNegative, format) : Round(a.IsNegative, rest, exponent, format);
    }

    /// <summary>A product and a sum, rounded once (<c>fma</c>).</summary>
    public static UInt128 MultiplyAdd(UInt128 left, UInt128 right, UInt128 addend, in BinaryFormat format)
    {
        var a = Unpack(left, format);
        var b = Unpack(right, format);
        var c = Unpack(addend, format);
        bool isNegative = a.IsNegative != b.IsNegative;
        if (a.Kind == Kind.NaN || b.Kind == Kind.NaN || c.Kind == Kind.NaN)
        {
            return format.NaN;
        }

        if (a.Kind == Kind.Infinity || b.Kind == Kind.Infinity)
        {
            if (a.Kind == Kind.Zero || b.Kind == Kind.Zero || (c.Kind == Kind.Infinity && c.IsNegative != isNegative))
            {
                return format.NaN;
            }

            return Infinity(isNegative, format);
        }

        if (c.Kind == Kind.Infinity)
        {
            return addend;
        }

        if (a.Kind == Kind.Zero || b.Kind == Kind.Zero)
        {
            return c.Kind == Kind.Zero ? Zero(isNegative && c.IsNegative, format) : addend;
        }

        var product = a.Significand * b.Significand;
        int exponent = a.Exponent + b.Exponent;
        return c.Kind == Kind.Zero
            ? Round(isNegative, product, exponent, format)
            : Sum(isNegative, product, exponent, c.IsNegative, c.Significand, c.Exponent, format);
    }

    public static UInt128 Sqrt(UInt128 value, in BinaryFormat format)
    {
        var a = Unpack(value, format);
        if (a.Kind == Kind.NaN || (a.IsNegative && a.Kind != Kind.Zero))
        {
            return format.NaN;
        }

        if (a.Kind != Kind.Finite)
        {
            return value;
        }

        // An even exponent, and digits enough that the root has more than the format; then one for what is left over
        int shift = Math.Max(2 * (format.Precision + 2) - (int)a.Significand.GetBitLength(), 0);
        shift += (a.Exponent - shift) & 1;
        var square = a.Significand << shift;
        var root = IntegerSqrt(square);
        int exponent = (a.Exponent - shift) / 2;
        if (root * root != square)
        {
            root = (root << 1) | BigInteger.One;
            exponent--;
        }

        return Round(false, root, exponent, format);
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

    /// <summary>The integer a number is rounded to, as a number of the format (<c>floor</c>, <c>trunc</c>, <c>rint</c>, ...).</summary>
    public static UInt128 RoundToIntegral(UInt128 value, Rounding rounding, in BinaryFormat format)
    {
        var a = Unpack(value, format);
        if (a.Kind == Kind.NaN)
        {
            return format.NaN;
        }

        if (a.Kind != Kind.Finite || a.Exponent >= 0)
        {
            return value;
        }

        var integer = RoundToInteger(a, rounding);
        return integer.IsZero ? Zero(a.IsNegative, format) : Round(a.IsNegative, integer, 0, format);
    }

    /// <summary>The magnitude of a finite number as an integer, its fraction rounded away.</summary>
    private static BigInteger RoundToInteger(in Number number, Rounding rounding)
    {
        if (number.Exponent >= 0)
        {
            return number.Significand << number.Exponent;
        }

        // The fraction against a half: -1, 0 or 1; and whether there is one
        int dropped = -number.Exponent;
        BigInteger integer;
        int toHalf;
        bool isExact = false;
        if (dropped > number.Significand.GetBitLength())
        {
            integer = BigInteger.Zero;
            toHalf = -1;
        }
        else
        {
            integer = number.Significand >> dropped;
            var fraction = number.Significand & ((BigInteger.One << dropped) - 1);
            toHalf = fraction.CompareTo(BigInteger.One << (dropped - 1));
            isExact = fraction.IsZero;
        }

        bool up = rounding switch
        {
            Rounding.ToEven => toHalf > 0 || (toHalf == 0 && !integer.IsEven),
            Rounding.AwayFromZero => toHalf >= 0,
            Rounding.Down => number.IsNegative && !isExact,
            Rounding.Up => !number.IsNegative && !isExact,
            _ => false,
        };
        return up ? integer + BigInteger.One : integer;
    }

    /// <summary>How two numbers compare: one of <see cref="Equal"/>, <see cref="Greater"/>, <see cref="Less"/>, <see cref="Unordered"/>.</summary>
    public static int Compare(UInt128 left, UInt128 right, in BinaryFormat format)
    {
        UInt128 magnitudeOf = format.SignBit - 1;
        UInt128 a = left & magnitudeOf, b = right & magnitudeOf;
        if (a > format.Infinity || b > format.Infinity)
        {
            return Unordered;
        }

        if ((a | b) == 0)
        {
            // The two zeros are equal
            return Equal;
        }

        bool aIsNegative = (left & format.SignBit) != 0, bIsNegative = (right & format.SignBit) != 0;
        if (aIsNegative != bIsNegative)
        {
            return aIsNegative ? Less : Greater;
        }

        // The bits of a number without its sign are in the order of the numbers
        return a == b ? Equal : (a < b) != aIsNegative ? Less : Greater;
    }

    public static bool IsNaN(UInt128 value, in BinaryFormat format) => (value & (format.SignBit - 1)) > format.Infinity;

    /// <summary>
    /// The kind of a number, as the bit that LLVM's <c>is.fpclass</c> has for it: 1 and 2 for what is not a number
    /// (signaling, quiet), then from negative infinity to positive a bit each for infinite, normal, subnormal and
    /// zero (4, 8, 16, 32, and 64, 128, 256, 512 for the same in the other order).
    /// </summary>
    public static int ClassOf(UInt128 value, in BinaryFormat format)
    {
        UInt128 fraction = value & ((UInt128.One << format.FractionBits) - 1);
        int exponent = (int)(uint)(value >> format.FractionBits) & format.MaxExponentField;
        bool isNegative = (value & format.SignBit) != 0;
        if (exponent == format.MaxExponentField)
        {
            return fraction == 0 ? (isNegative ? 4 : 512) : (fraction >> (format.FractionBits - 1)) != 0 ? 2 : 1;
        }

        if (exponent == 0)
        {
            return fraction == 0 ? (isNegative ? 32 : 64) : isNegative ? 16 : 128;
        }

        return isNegative ? 8 : 256;
    }

    /// <summary>A number times a power of two (<c>ldexp</c>).</summary>
    public static UInt128 Scale(UInt128 value, int exponent, in BinaryFormat format)
    {
        var a = Unpack(value, format);
        if (a.Kind == Kind.NaN)
        {
            return format.NaN;
        }

        if (a.Kind != Kind.Finite)
        {
            return value;
        }

        // Past where every number is an infinity or a zero, the power says no more
        int limit = 2 * ((1 << format.ExponentBits) + format.Precision);
        return Round(a.IsNegative, a.Significand, a.Exponent + Math.Clamp(exponent, -limit, limit), format);
    }

    /// <summary>The number of another format nearest to a number.</summary>
    public static UInt128 Convert(UInt128 value, in BinaryFormat from, in BinaryFormat to)
    {
        var a = Unpack(value, from);
        return a.Kind switch
        {
            Kind.NaN => to.NaN | Zero(a.IsNegative, to),
            Kind.Infinity => Infinity(a.IsNegative, to),
            Kind.Zero => Zero(a.IsNegative, to),
            _ => Round(a.IsNegative, a.Significand, a.Exponent, to),
        };
    }

    public static UInt128 FromInteger(BigInteger value, in BinaryFormat format) =>
        value.IsZero ? UInt128.Zero : Round(value.Sign < 0, BigInteger.Abs(value), 0, format);

    /// <summary>
    /// A number cut to an integer of a width, in two's complement. A number the integer has no room for is the
    /// nearest one it has, and what is not a number is zero: what C leaves open, and what LLVM's saturating
    /// conversions say.
    /// </summary>
    public static UInt128 ToInteger(UInt128 value, int bits, bool isSigned, in BinaryFormat format)
    {
        var a = Unpack(value, format);
        BigInteger maximum = (BigInteger.One << (isSigned ? bits - 1 : bits)) - 1;
        BigInteger minimum = isSigned ? -maximum - 1 : BigInteger.Zero;
        BigInteger integer;
        switch (a.Kind)
        {
            case Kind.NaN or Kind.Zero:
                return UInt128.Zero;

            case Kind.Finite when a.Exponent + a.Significand.GetBitLength() <= 128:
                integer = RoundToInteger(a, Rounding.TowardZero);
                integer = BigInteger.Clamp(a.IsNegative ? -integer : integer, minimum, maximum);
                break;

            default:
                integer = a.IsNegative ? minimum : maximum;
                break;
        }

        if (integer.Sign < 0)
        {
            integer += BigInteger.One << 128;
        }

        return (UInt128)integer;
    }
}
