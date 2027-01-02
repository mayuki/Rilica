using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Rilica.Runtime;

/// <summary>
/// The steps of AES (FIPS 197), of SHA-1, SHA-256 and SHA-512 (FIPS 180-4) and of GCM's products for a processor without
/// instructions for them. No time and no address depends on what is computed on: there are keys in it. So there are no tables,
/// and it is slow.
/// </summary>
internal static class SoftCiphers
{
    // ---- AES: a state's columns are one after another in the vector ----

    /// <summary>The first two steps of a round: bytes are replaced, and rows shifted (in either order).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<byte> SubstituteAndShift(Vector128<byte> state)
    {
        var inverse = Inverse(Vector128.Shuffle(state, Vector128.Create((byte)0, 5, 10, 15, 4, 9, 14, 3, 8, 13, 2, 7, 12, 1, 6, 11)));
        return inverse ^ Rotate(inverse, 1) ^ Rotate(inverse, 2) ^ Rotate(inverse, 3) ^ Rotate(inverse, 4) ^ Vector128.Create((byte)0x63);
    }

    /// <summary>What undoes these steps.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<byte> SubstituteAndShiftBack(Vector128<byte> state)
    {
        var shifted = Vector128.Shuffle(state, Vector128.Create((byte)0, 13, 10, 7, 4, 1, 14, 11, 8, 5, 2, 15, 12, 9, 6, 3));
        return Inverse(Rotate(shifted, 1) ^ Rotate(shifted, 3) ^ Rotate(shifted, 6) ^ Vector128.Create((byte)0x05));
    }

    /// <summary>Of each byte twice it, three times the next in its column, and the other two.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<byte> MixColumns(Vector128<byte> state)
    {
        var next = InColumn(state, 1);
        return Double(state ^ next) ^ next ^ InColumn(state, 2) ^ InColumn(state, 3);
    }

    /// <summary>
    /// What undoes it. The factors 14, 11, 13 and 9 are 2, 3, 1 and 1 once four times a byte and the second after it are added.
    /// </summary>
    public static Vector128<byte> MixColumnsBack(Vector128<byte> state) => MixColumns(state ^ Double(Double(state ^ InColumn(state, 2))));

    /// <summary>A round but for its key, and one of the way back.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<byte> Round(Vector128<byte> state) => MixColumns(SubstituteAndShift(state));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<byte> RoundBack(Vector128<byte> state) => MixColumnsBack(SubstituteAndShiftBack(state));

    // (the same in place)

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Round(ref Vector128<byte> state) => state = Round(state);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RoundBack(ref Vector128<byte> state) => state = RoundBack(state);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SubstituteAndShift(ref Vector128<byte> state) => state = SubstituteAndShift(state);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SubstituteAndShiftBack(ref Vector128<byte> state) => state = SubstituteAndShiftBack(state);

    /// <summary>For each byte the one that is some places after it in its column.</summary>
    private static Vector128<byte> InColumn(Vector128<byte> state, int places) =>
        ((state.AsUInt32() >>> (8 * places)) | (state.AsUInt32() << (32 - (8 * places)))).AsByte();

    private static Vector128<byte> Rotate(Vector128<byte> value, int by) => (value << by) | (value >>> (8 - by));

    // (the elements of the field are polynomials modulo x^8 + x^4 + x^3 + x + 1)

    private static Vector128<byte> Double(Vector128<byte> value) =>
        (value + value) ^ (Vector128.LessThan(value.AsSByte(), Vector128<sbyte>.Zero).AsByte() & Vector128.Create((byte)0x1B));

    private static Vector128<byte> Multiply(Vector128<byte> left, Vector128<byte> right)
    {
        var product = Vector128<byte>.Zero;
        for (int bit = 0; bit < 8; bit++)
        {
            product ^= left & (Vector128<byte>.Zero - (right & Vector128<byte>.One));
            left = Double(left);
            right >>>= 1;
        }

        return product;
    }

    /// <summary>The inverse of each element, and zero of zero: the power of 254.</summary>
    private static Vector128<byte> Inverse(Vector128<byte> value)
    {
        var of2 = Square(value);
        var of3 = Multiply(of2, value);
        var of12 = Square(Square(of3));
        var of240 = Square(Square(Square(Square(Multiply(of12, of3)))));
        return Multiply(Multiply(of240, of12), of2);

        static Vector128<byte> Square(Vector128<byte> of) => Multiply(of, of);
    }

    // ---- Products of polynomials ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MultiplyWithoutCarry(ulong left, ulong right, out Vector128<ulong> product) => product = MultiplyWithoutCarry(left, right);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Vector128<ulong> MultiplyWithoutCarry(ulong left, ulong right)
    {
        ulong lower = left & (0 - (right & 1)), upper = 0;
        for (int bit = 1; bit < 64; bit++)
        {
            ulong isSet = 0 - ((right >> bit) & 1);
            lower ^= (left << bit) & isSet;
            upper ^= (left >> (64 - bit)) & isSet;
        }

        return Vector128.Create(lower, upper);
    }

    // ---- SHA-1 ----

    public enum Mixing
    {
        Choose,
        Parity,
        Majority,
    }

    /// <summary>Four rounds. (What e is after them is what a was before, rotated.)</summary>
    /// <param name="words">Four words of the message, with the constant of the rounds added.</param>
    public static Vector128<uint> Sha1Rounds(Vector128<uint> abcd, uint e, Vector128<uint> words, Mixing mixing)
    {
        uint a = abcd.GetElement(0), b = abcd.GetElement(1), c = abcd.GetElement(2), d = abcd.GetElement(3);
        for (int i = 0; i < Vector128<uint>.Count; i++)
        {
            uint mixed = mixing switch
            {
                Mixing.Choose => Choose(b, c, d),
                Mixing.Parity => b ^ c ^ d,
                _ => Majority(b, c, d),
            };
            (a, b, c, d, e) = (BitOperations.RotateLeft(a, 5) + mixed + e + words.GetElement(i), a, BitOperations.RotateLeft(b, 30), c, d);
        }

        return Vector128.Create(a, b, c, d);
    }

    /// <summary>The next four words of a message from the sixteen before them: first of the words 0 to 3, 4 to 7 and 8 to 11.</summary>
    public static Vector128<uint> Sha1Schedule0(Vector128<uint> first, Vector128<uint> second, Vector128<uint> third) =>
        first ^ Vector128.Create(first.GetUpper(), second.GetLower()) ^ third;

    /// <summary>Then of the words 12 to 15 as well, for which the last of the four needs the first of them.</summary>
    public static Vector128<uint> Sha1Schedule1(Vector128<uint> half, Vector128<uint> fourth)
    {
        var words = half ^ AfterFirst(fourth, Vector128<uint>.Zero);
        return RotateRight(words, 31) ^ RotateRight(AfterFirst(Vector128<uint>.Zero, words), 30);
    }

    // ---- SHA-256 ----

    /// <summary>Four rounds.</summary>
    /// <param name="words">Four words of the message, with the constants of the rounds added.</param>
    public static (Vector128<uint> Abcd, Vector128<uint> Efgh) Sha256Rounds(Vector128<uint> abcd, Vector128<uint> efgh, Vector128<uint> words)
    {
        uint a = abcd.GetElement(0), b = abcd.GetElement(1), c = abcd.GetElement(2), d = abcd.GetElement(3);
        uint e = efgh.GetElement(0), f = efgh.GetElement(1), g = efgh.GetElement(2), h = efgh.GetElement(3);
        for (int i = 0; i < Vector128<uint>.Count; i++)
        {
            uint ofE = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
            uint ofA = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
            uint first = h + ofE + Choose(e, f, g) + words.GetElement(i), second = ofA + Majority(a, b, c);
            (a, b, c, d, e, f, g, h) = (first + second, a, b, c, d + first, e, f, g);
        }

        return (Vector128.Create(a, b, c, d), Vector128.Create(e, f, g, h));
    }

    /// <summary>The next four words of a message from the sixteen before them: first of the words 0 to 3 and 4 to 7.</summary>
    public static Vector128<uint> Sha256Schedule0(Vector128<uint> first, Vector128<uint> second)
    {
        var words = AfterFirst(first, second);
        return first + (RotateRight(words, 7) ^ RotateRight(words, 18) ^ (words >>> 3));
    }

    /// <summary>Then of the words 8 to 11 and 12 to 15 as well, for which the last two of the four need the first two of them.</summary>
    public static Vector128<uint> Sha256Schedule1(Vector128<uint> half, Vector128<uint> third, Vector128<uint> fourth)
    {
        var words = half + AfterFirst(third, fourth);
        words += Mixed(Vector128.Create(fourth.GetUpper(), Vector64<uint>.Zero));
        return words + Mixed(Vector128.Create(Vector64<uint>.Zero, words.GetLower()));

        // (zero of zero)
        static Vector128<uint> Mixed(Vector128<uint> of) => RotateRight(of, 17) ^ RotateRight(of, 19) ^ (of >>> 10);
    }

    // ---- SHA-512: two rounds in two halves, and the elements of each vector are in the order of the message ----

    /// <summary>What two rounds add to d and c, and what a and b are made of after them. The first round's is the upper element.</summary>
    /// <param name="words">h and g, each with its word of the message and the constant of its round added: that of the first round above.</param>
    public static Vector128<ulong> Sha512Sums(Vector128<ulong> words, Vector128<ulong> fg, Vector128<ulong> de)
    {
        ulong d = de.GetElement(0), e = de.GetElement(1), f = fg.GetElement(0), g = fg.GetElement(1);
        ulong first = words.GetElement(1) + MixedOfE(e) + Choose(e, f, g);
        ulong next = d + first;
        return Vector128.Create(words.GetElement(0) + MixedOfE(next) + Choose(next, e, f), first);

        static ulong MixedOfE(ulong e) => BitOperations.RotateRight(e, 14) ^ BitOperations.RotateRight(e, 18) ^ BitOperations.RotateRight(e, 41);
    }

    /// <summary>a and b after two rounds.</summary>
    /// <param name="cd">Of which the rounds need c alone.</param>
    public static Vector128<ulong> Sha512Rounds(Vector128<ulong> sums, Vector128<ulong> cd, Vector128<ulong> ab)
    {
        ulong a = ab.GetElement(0), b = ab.GetElement(1), c = cd.GetElement(0);
        ulong first = sums.GetElement(1) + MixedOfA(a) + Majority(a, b, c);
        return Vector128.Create(sums.GetElement(0) + MixedOfA(first) + Majority(first, a, b), first);

        static ulong MixedOfA(ulong a) => BitOperations.RotateRight(a, 28) ^ BitOperations.RotateRight(a, 34) ^ BitOperations.RotateRight(a, 39);
    }

    /// <summary>The next two words of a message from the sixteen before them: first of the words 0 and 1, and 2 and 3.</summary>
    public static Vector128<ulong> Sha512Schedule0(Vector128<ulong> first, Vector128<ulong> second)
    {
        var words = Vector128.Create(first.GetUpper(), second.GetLower());
        return first + (RotateRight(words, 1) ^ RotateRight(words, 8) ^ (words >>> 7));
    }

    /// <summary>Then of the words 14 and 15, and 9 and 10.</summary>
    public static Vector128<ulong> Sha512Schedule1(Vector128<ulong> half, Vector128<ulong> last, Vector128<ulong> between) =>
        half + between + (RotateRight(last, 19) ^ RotateRight(last, 61) ^ (last >>> 6));

    private static T Choose<T>(T which, T one, T other) where T : IBinaryInteger<T> => (which & one) | (~which & other);

    private static T Majority<T>(T one, T two, T three) where T : IBinaryInteger<T> => (one & two) | (one & three) | (two & three);

    /// <summary>The last three elements of the first vector, and the first of the second.</summary>
    private static Vector128<uint> AfterFirst(Vector128<uint> first, Vector128<uint> second) =>
        Vector128.Shuffle(first, Vector128.Create(1u, 2, 3, uint.MaxValue)) | Vector128.Shuffle(second, Vector128.Create(uint.MaxValue, uint.MaxValue, uint.MaxValue, 0));

    private static Vector128<uint> RotateRight(Vector128<uint> value, int by) => (value >>> by) | (value << (32 - by));

    private static Vector128<ulong> RotateRight(Vector128<ulong> value, int by) => (value >>> by) | (value << (64 - by));
}
