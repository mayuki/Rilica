using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

/// <content>What a C library's functions for strings look for in memory, by vectors: the end of a string, a byte, and where two strings differ.</content>
/// <remarks>
/// C says how long a run of bytes is that may be read by what is in it: it ends with what is looked for, and the next byte may be on a page that is not there. So whole vectors
/// are only read where they lie on one page, and the longer ones at addresses that are multiples of their size. Where nothing is found they go on to the end of the memory, and
/// there to the same trap as any code.
/// </remarks>
public static unsafe partial class Ops
{
    // (the smallest page of any system. It need not be the real one, which is a multiple)
    private const int PageSize = 4096;

    // How many bits of a mask are a byte's (BitsOf)
    private static int BitsOfAByte => AdvSimd.IsSupported ? 4 : 1;

    /// <summary>What is looked for, as a 0 in a vector of bytes made from those of memory.</summary>
    private interface ISought
    {
        static abstract Vector128<byte> Zeros(Vector128<byte> bytes, Vector128<byte> sought);

        static abstract Vector256<byte> Zeros(Vector256<byte> bytes, Vector256<byte> sought);
    }

    /// <summary>The 0 at the end of a string.</summary>
    private readonly struct End : ISought
    {
        public static Vector128<byte> Zeros(Vector128<byte> bytes, Vector128<byte> sought) => bytes;

        public static Vector256<byte> Zeros(Vector256<byte> bytes, Vector256<byte> sought) => bytes;
    }

    /// <summary>A byte.</summary>
    private readonly struct Byte : ISought
    {
        public static Vector128<byte> Zeros(Vector128<byte> bytes, Vector128<byte> sought) => bytes ^ sought;

        public static Vector256<byte> Zeros(Vector256<byte> bytes, Vector256<byte> sought) => bytes ^ sought;
    }

    /// <summary>A byte, or the end of the string that it is looked for in.</summary>
    private readonly struct ByteOrEnd : ISought
    {
        public static Vector128<byte> Zeros(Vector128<byte> bytes, Vector128<byte> sought) => Vector128.Min(bytes, bytes ^ sought);

        public static Vector256<byte> Zeros(Vector256<byte> bytes, Vector256<byte> sought) => Vector256.Min(bytes, bytes ^ sought);
    }

    /// <summary>How long a string is, as C's <c>strlen</c> says.</summary>
    public static long StringLength(nint text) => Find<End>((byte*)text, 0, ulong.MaxValue);

    /// <summary>How far into a string the first of a byte is, or how long it is where there is none (<c>strchrnul</c>).</summary>
    public static long StringFind(nint text, int sought) => Find<ByteOrEnd>((byte*)text, (byte)sought, ulong.MaxValue);

    /// <summary>How far into a run of bytes the first of a byte is, or -1 (<c>memchr</c>). The run may be said to be longer than it is if the byte is in it.</summary>
    public static long MemoryFind(nint memory, int sought, long count) => count == 0 ? -1 : Find<Byte>((byte*)memory, (byte)sought, (ulong)count);

    /// <summary>How far into a run of bytes the last of a byte is, or -1 (<c>memrchr</c>).</summary>
    public static long MemoryFindLast(nint memory, int sought, long count)
    {
        while (count > 0)
        {
            int part = (int)Math.Min(count, int.MaxValue);
            count -= part;
            if (new ReadOnlySpan<byte>((byte*)memory + count, part).LastIndexOf((byte)sought) is >= 0 and var at)
            {
                return count + at;
            }
        }

        return -1;
    }

    /// <summary>Compares two strings, or as many bytes of them at most, as C's <c>strncmp</c> does: by the first that differs, as numbers without a sign.</summary>
    /// <remarks>The first byte is compared in the caller, as in <see cref="CompareBlocks"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int StringCompare(nint left, nint right, long most)
    {
        if (most == 0)
        {
            return 0;
        }

        int first = *(byte*)left, apart = first - *(byte*)right;
        return apart != 0 || first == 0 ? apart : CompareStrings((byte*)left, (byte*)right, (ulong)most);
    }

    /// <summary>Copies a string with the 0 at its end, and says how long it is without that. The two places do not overlap.</summary>
    public static long StringCopy(nint to, nint from)
    {
        if ((from & (PageSize - 1)) <= PageSize - 16)
        {
            ulong found = BitsOf(Vector128.IsZero(Vector128.Load((byte*)from)));
            if (found != 0)
            {
                int last = FirstOf(found);
                CopyFew((byte*)to, (byte*)from, last + 1);
                return last;
            }
        }

        return CopyLongString(to, from);

        // (16 at most: the first and the last of them, which may be some of the same)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void CopyFew(byte* to, byte* from, int count)
        {
            if (count >= sizeof(ulong))
            {
                ulong first = Unsafe.ReadUnaligned<ulong>(from), last = Unsafe.ReadUnaligned<ulong>(from + count - sizeof(ulong));
                Unsafe.WriteUnaligned(to, first);
                Unsafe.WriteUnaligned(to + count - sizeof(ulong), last);
            }
            else if (count >= sizeof(uint))
            {
                uint first = Unsafe.ReadUnaligned<uint>(from), last = Unsafe.ReadUnaligned<uint>(from + count - sizeof(uint));
                Unsafe.WriteUnaligned(to, first);
                Unsafe.WriteUnaligned(to + count - sizeof(uint), last);
            }
            else
            {
                byte first = from[0], second = from[count >> 1];
                to[0] = first;
                to[count >> 1] = second;
                to[count - 1] = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CopyLongString(nint to, nint from)
    {
        long length = StringLength(from);
        MemoryCopy(to, from, length + 1);
        return length;
    }

    /// <summary>How far from a place the first byte is that is looked for, or -1 if it is not in the first <paramref name="count"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Find<T>(byte* from, byte sought, ulong count) where T : struct, ISought
    {
        var all = Vector128.Create(sought);

        // The first 16 bytes, or those up to where the next 16 begin if they are on two pages
        int into = (int)((nuint)from & 15);
        ulong found = ((nuint)from & (PageSize - 1)) <= PageSize - 16
            ? BitsOf(Vector128.IsZero(T.Zeros(Vector128.Load(from), all)))
            : BitsOf(Vector128.IsZero(T.Zeros(Vector128.Load(from - into), all))) >> (into * BitsOfAByte);
        if (found != 0)
        {
            int at = FirstOf(found);
            return (ulong)at < count ? at : -1;
        }

        return count <= (ulong)(16 - into) ? -1 : FindFurther<T>(from, from - into + 16, sought, count);
    }

    /// <summary>Looks from an address on that is a multiple of 16.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long FindFurther<T>(byte* from, byte* at, byte sought, ulong count) where T : struct, ISought
    {
        byte* end = count > ulong.MaxValue - (ulong)from ? (byte*)ulong.MaxValue : from + count;
        var all = Vector128.Create(sought);
        ulong found;
        if (Vector256.IsHardwareAccelerated)
        {
            var allWide = Vector256.Create(sought);
            if (((nuint)at & 16) != 0)
            {
                found = BitsOf(Vector128.IsZero(Of16(at)));
                if (found != 0)
                {
                    return Of(at + FirstOf(found));
                }

                at += 16;
            }

            while (at < end)
            {
                // (four at once from where they are on one page)
                if (((nuint)at & 127) == 0)
                {
                    while ((ulong)(end - at) > 128 && !Vector256.EqualsAny(
                        Vector256.Min(Vector256.Min(Of32(at), Of32(at + 32)), Vector256.Min(Of32(at + 64), Of32(at + 96))), Vector256<byte>.Zero))
                    {
                        at += 128;
                    }
                }

                uint places = Vector256.IsZero(Of32(at)).ExtractMostSignificantBits();
                if (places != 0)
                {
                    return Of(at + BitOperations.TrailingZeroCount(places));
                }

                at += 32;
            }

            return -1;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Vector256<byte> Of32(byte* place) => T.Zeros(Vector256.Load(place), allWide);
        }

        while (at < end)
        {
            if (((nuint)at & 63) == 0)
            {
                while ((ulong)(end - at) > 64 && !Vector128.EqualsAny(
                    Vector128.Min(Vector128.Min(Of16(at), Of16(at + 16)), Vector128.Min(Of16(at + 32), Of16(at + 48))), Vector128<byte>.Zero))
                {
                    at += 64;
                }
            }

            found = BitsOf(Vector128.IsZero(Of16(at)));
            if (found != 0)
            {
                return Of(at + FirstOf(found));
            }

            at += 16;
        }

        return -1;

        long Of(byte* place) => place < end ? place - from : -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector128<byte> Of16(byte* place) => T.Zeros(Vector128.Load(place), all);
    }

    /// <summary>Compares strings of which the first bytes are the same and not 0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CompareStrings(byte* left, byte* right, ulong most)
    {
        while (true)
        {
            // As far as both are on one page
            int together = PageSize - (int)Math.Max((nuint)left & (PageSize - 1), (nuint)right & (PageSize - 1));
            if (Vector256.IsHardwareAccelerated)
            {
                for (; together >= 32; together -= 32)
                {
                    var wide = Vector256.Load(left);
                    uint places = Vector256.IsZero(Vector256.Min(Vector256.Equals(wide, Vector256.Load(right)), wide)).ExtractMostSignificantBits();
                    if (places != 0)
                    {
                        int at = BitOperations.TrailingZeroCount(places);
                        return (ulong)at < most ? left[at] - right[at] : 0;
                    }

                    if (most <= 32)
                    {
                        return 0;
                    }

                    left += 32;
                    right += 32;
                    most -= 32;
                }
            }

            for (; together >= 16; together -= 16)
            {
                var bytes = Vector128.Load(left);
                ulong found = BitsOf(Vector128.IsZero(Vector128.Min(Vector128.Equals(bytes, Vector128.Load(right)), bytes)));
                if (found != 0)
                {
                    int at = FirstOf(found);
                    return (ulong)at < most ? left[at] - right[at] : 0;
                }

                if (most <= 16)
                {
                    return 0;
                }

                left += 16;
                right += 16;
                most -= 16;
            }

            for (; together > 0; together--)
            {
                int apart = *left - *right;
                if (apart != 0 || *left == 0 || --most == 0)
                {
                    return apart;
                }

                left++;
                right++;
            }
        }
    }

    /// <summary>Which bytes of a vector are all ones, those of the others being 0: <see cref="BitsOfAByte"/> bits for each, from the lowest.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BitsOf(Vector128<byte> mask) =>
        AdvSimd.IsSupported ? AdvSimd.ShiftRightLogicalNarrowingLower(mask.AsUInt16(), 4).AsUInt64().ToScalar() : mask.ExtractMostSignificantBits();

    /// <summary>The first byte of a mask (<see cref="BitsOf"/>) that is not 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FirstOf(ulong bits) => BitOperations.TrailingZeroCount(bits) / BitsOfAByte;
}
