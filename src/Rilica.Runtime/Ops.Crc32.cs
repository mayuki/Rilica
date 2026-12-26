using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Arm = System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

// The checksum instructions of AArch64 (its extension CRC32), by the names they have there: "crc32" is of the polynomial
// 0x04C11DB7 (zlib, PNG, Ethernet), "crc32c" of Castagnoli's, 0x1EDC6F41; and the last letter is the size of the data: 8, 16
// or 32 bits, of which the upper ones of the argument say nothing, or 64 (x). They compute on numbers whose bits are in
// reverse, and neither begins nor ends with the complement that such a checksum has: what is around them does.
public static unsafe partial class Ops
{
    /// <summary>
    /// A byte is looked up on x64, where the two products of <see cref="Reduce"/> take twice the time of a table's one
    /// element. The bytes are what a loop of words leaves at its ends, one after another.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32B(int crc, int data) =>
        Arm.Crc32.IsSupported
            ? (int)Arm.Crc32.ComputeCrc32((uint)crc, (byte)data)
            : (int)NextByte((uint)crc, (uint)data);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32H(int crc, int data) =>
        Arm.Crc32.IsSupported
            ? (int)Arm.Crc32.ComputeCrc32((uint)crc, (ushort)data)
            : (int)NextByte(NextByte((uint)crc, (uint)data), (uint)data >> 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32W(int crc, int data)
    {
        if (Arm.Crc32.IsSupported)
        {
            return (int)Arm.Crc32.ComputeCrc32((uint)crc, (uint)data);
        }

        return Pclmulqdq.IsSupported ? (int)Reduce((ulong)(uint)(crc ^ data) << 32) : (int)NextBytes((uint)crc, (uint)data, 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32X(int crc, long data)
    {
        if (Arm.Crc32.Arm64.IsSupported)
        {
            return (int)Arm.Crc32.Arm64.ComputeCrc32((uint)crc, (ulong)data);
        }

        return Pclmulqdq.IsSupported ? (int)Reduce((uint)crc ^ (ulong)data) : (int)NextBytes((uint)crc, (ulong)data, 8);
    }

    // ---- Many words in one sum, for a loop that is nothing but this (ChecksumLoops of the compiler) ----

    /// <summary>The fewest words that <see cref="Crc32Words"/> has in less time than the loop.</summary>
    private const int LeastWords = 4;

    /// <summary>
    /// How many of a loop's next turns <see cref="Crc32Words"/> is to do, of those that are certain to come. It is none
    /// where a processor has the instruction, which a loop is as fast with as it can be.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Crc32Turns(long turns) =>
        !Arm.Crc32.IsSupported && Pclmulqdq.IsSupported && (ulong)turns >= LeastWords ? turns & ~1 : 0;

    /// <summary>As <see cref="Crc32X"/> for each of so many words beside each other: what <see cref="Crc32Turns"/> gave.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32Words(int crc, nint address, long count) => count == 0 ? crc : (int)Fold((uint)crc, (ulong*)address, count);

    /// <summary>
    /// The remainder of an even number of words. One after another, each would wait for the two products of the one before
    /// it. Instead 16 bytes are taken by a product each to where they are 16 or 64 bytes further on, and added to what is
    /// there: the remainder is the same, and four such run beside each other. The last 16 bytes are two words.
    /// </summary>
    private static uint Fold(uint crc, ulong* words, long count)
    {
        var sum = Vector128.Load(words) ^ Vector128.CreateScalar((ulong)crc);
        ulong* end = words + count;
        words += 2;
        if (count >= 16)
        {
            // The remainders of x^(512 + 32) and x^(512 - 32)
            var further = Vector128.Create(0x154442BD4ul, 0x1C6E41596ul);
            var (second, third, fourth) = (Vector128.Load(words), Vector128.Load(words + 2), Vector128.Load(words + 4));
            for (words += 6; end - words >= 8; words += 8)
            {
                sum = Further(sum, further) ^ Vector128.Load(words);
                second = Further(second, further) ^ Vector128.Load(words + 2);
                third = Further(third, further) ^ Vector128.Load(words + 4);
                fourth = Further(fourth, further) ^ Vector128.Load(words + 6);
            }

            sum = Further(sum, Next) ^ second;
            sum = Further(sum, Next) ^ third;
            sum = Further(sum, Next) ^ fourth;
        }

        for (; words < end; words += 2)
        {
            sum = Further(sum, Next) ^ Vector128.Load(words);
        }

        return Reduce(Reduce(sum.ToScalar()) ^ sum.GetElement(1));
    }

    /// <summary>The remainders of x^(128 + 32) and x^(128 - 32), which take 16 bytes to the next 16.</summary>
    private static Vector128<ulong> Next => Vector128.Create(0x1751997D0ul, 0xCCAA009Eul);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Further(Vector128<ulong> sum, Vector128<ulong> distance) =>
        Pclmulqdq.CarrylessMultiply(sum, distance, 0x00) ^ Pclmulqdq.CarrylessMultiply(sum, distance, 0x11);

    // (.NET has these for any processor: by the instruction of AArch64 or of SSE4.2, or by a table)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32CB(int crc, int data) => (int)BitOperations.Crc32C((uint)crc, (byte)data);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32CH(int crc, int data) => (int)BitOperations.Crc32C((uint)crc, (ushort)data);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32CW(int crc, int data) => (int)BitOperations.Crc32C((uint)crc, (uint)data);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Crc32CX(int crc, long data) => (int)BitOperations.Crc32C((uint)crc, (ulong)data);

    /// <summary>
    /// The remainder of 64 bits by the polynomial of "crc32", by two products without carries: one with the polynomial's
    /// inverse gives the quotient, and the product of that with the polynomial has the 64 bits again, and above them the
    /// remainder.
    /// </summary>
    /// <remarks>
    /// With P = 0x1DB710641 (the polynomial with its bits in reverse and the leading one) and I its inverse modulo x^64,
    /// the quotient is the low half of value * I, and the remainder is bits 64 to 95 of quotient * P. No bit of the
    /// quotient below 32 reaches those, since P has 33 bits. So its upper half is enough, and leaves the remainder in the
    /// lower half of a register, which is the one that a processor moves to a general register at once.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Reduce(ulong value)
    {
        var constants = Vector128.Create(0xB4E5B025F7011641ul, 0x1DB710641ul);
        var quotient = Pclmulqdq.CarrylessMultiply(Vector128.CreateScalarUnsafe(value), constants, 0x00);
        return (uint)(Pclmulqdq.CarrylessMultiply(quotient >>> 32, constants, 0x10).ToScalar() >> 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NextByte(uint crc, uint data) => RemaindersOfBytes[(byte)(crc ^ data)] ^ (crc >> 8);

    /// <summary>For a processor that has neither instruction.</summary>
    private static uint NextBytes(uint crc, ulong data, int count)
    {
        for (; count > 0; count--, data >>= 8)
        {
            crc = NextByte(crc, (uint)data);
        }

        return crc;
    }

    /// <summary>The remainder of each byte by the polynomial of "crc32". (It is data of the assembly: nothing makes it.)</summary>
    private static ReadOnlySpan<uint> RemaindersOfBytes =>
    [
        0x00000000, 0x77073096, 0xEE0E612C, 0x990951BA, 0x076DC419, 0x706AF48F, 0xE963A535, 0x9E6495A3,
        0x0EDB8832, 0x79DCB8A4, 0xE0D5E91E, 0x97D2D988, 0x09B64C2B, 0x7EB17CBD, 0xE7B82D07, 0x90BF1D91,
        0x1DB71064, 0x6AB020F2, 0xF3B97148, 0x84BE41DE, 0x1ADAD47D, 0x6DDDE4EB, 0xF4D4B551, 0x83D385C7,
        0x136C9856, 0x646BA8C0, 0xFD62F97A, 0x8A65C9EC, 0x14015C4F, 0x63066CD9, 0xFA0F3D63, 0x8D080DF5,
        0x3B6E20C8, 0x4C69105E, 0xD56041E4, 0xA2677172, 0x3C03E4D1, 0x4B04D447, 0xD20D85FD, 0xA50AB56B,
        0x35B5A8FA, 0x42B2986C, 0xDBBBC9D6, 0xACBCF940, 0x32D86CE3, 0x45DF5C75, 0xDCD60DCF, 0xABD13D59,
        0x26D930AC, 0x51DE003A, 0xC8D75180, 0xBFD06116, 0x21B4F4B5, 0x56B3C423, 0xCFBA9599, 0xB8BDA50F,
        0x2802B89E, 0x5F058808, 0xC60CD9B2, 0xB10BE924, 0x2F6F7C87, 0x58684C11, 0xC1611DAB, 0xB6662D3D,
        0x76DC4190, 0x01DB7106, 0x98D220BC, 0xEFD5102A, 0x71B18589, 0x06B6B51F, 0x9FBFE4A5, 0xE8B8D433,
        0x7807C9A2, 0x0F00F934, 0x9609A88E, 0xE10E9818, 0x7F6A0DBB, 0x086D3D2D, 0x91646C97, 0xE6635C01,
        0x6B6B51F4, 0x1C6C6162, 0x856530D8, 0xF262004E, 0x6C0695ED, 0x1B01A57B, 0x8208F4C1, 0xF50FC457,
        0x65B0D9C6, 0x12B7E950, 0x8BBEB8EA, 0xFCB9887C, 0x62DD1DDF, 0x15DA2D49, 0x8CD37CF3, 0xFBD44C65,
        0x4DB26158, 0x3AB551CE, 0xA3BC0074, 0xD4BB30E2, 0x4ADFA541, 0x3DD895D7, 0xA4D1C46D, 0xD3D6F4FB,
        0x4369E96A, 0x346ED9FC, 0xAD678846, 0xDA60B8D0, 0x44042D73, 0x33031DE5, 0xAA0A4C5F, 0xDD0D7CC9,
        0x5005713C, 0x270241AA, 0xBE0B1010, 0xC90C2086, 0x5768B525, 0x206F85B3, 0xB966D409, 0xCE61E49F,
        0x5EDEF90E, 0x29D9C998, 0xB0D09822, 0xC7D7A8B4, 0x59B33D17, 0x2EB40D81, 0xB7BD5C3B, 0xC0BA6CAD,
        0xEDB88320, 0x9ABFB3B6, 0x03B6E20C, 0x74B1D29A, 0xEAD54739, 0x9DD277AF, 0x04DB2615, 0x73DC1683,
        0xE3630B12, 0x94643B84, 0x0D6D6A3E, 0x7A6A5AA8, 0xE40ECF0B, 0x9309FF9D, 0x0A00AE27, 0x7D079EB1,
        0xF00F9344, 0x8708A3D2, 0x1E01F268, 0x6906C2FE, 0xF762575D, 0x806567CB, 0x196C3671, 0x6E6B06E7,
        0xFED41B76, 0x89D32BE0, 0x10DA7A5A, 0x67DD4ACC, 0xF9B9DF6F, 0x8EBEEFF9, 0x17B7BE43, 0x60B08ED5,
        0xD6D6A3E8, 0xA1D1937E, 0x38D8C2C4, 0x4FDFF252, 0xD1BB67F1, 0xA6BC5767, 0x3FB506DD, 0x48B2364B,
        0xD80D2BDA, 0xAF0A1B4C, 0x36034AF6, 0x41047A60, 0xDF60EFC3, 0xA867DF55, 0x316E8EEF, 0x4669BE79,
        0xCB61B38C, 0xBC66831A, 0x256FD2A0, 0x5268E236, 0xCC0C7795, 0xBB0B4703, 0x220216B9, 0x5505262F,
        0xC5BA3BBE, 0xB2BD0B28, 0x2BB45A92, 0x5CB36A04, 0xC2D7FFA7, 0xB5D0CF31, 0x2CD99E8B, 0x5BDEAE1D,
        0x9B64C2B0, 0xEC63F226, 0x756AA39C, 0x026D930A, 0x9C0906A9, 0xEB0E363F, 0x72076785, 0x05005713,
        0x95BF4A82, 0xE2B87A14, 0x7BB12BAE, 0x0CB61B38, 0x92D28E9B, 0xE5D5BE0D, 0x7CDCEFB7, 0x0BDBDF21,
        0x86D3D2D4, 0xF1D4E242, 0x68DDB3F8, 0x1FDA836E, 0x81BE16CD, 0xF6B9265B, 0x6FB077E1, 0x18B74777,
        0x88085AE6, 0xFF0F6A70, 0x66063BCA, 0x11010B5C, 0x8F659EFF, 0xF862AE69, 0x616BFFD3, 0x166CCF45,
        0xA00AE278, 0xD70DD2EE, 0x4E048354, 0x3903B3C2, 0xA7672661, 0xD06016F7, 0x4969474D, 0x3E6E77DB,
        0xAED16A4A, 0xD9D65ADC, 0x40DF0B66, 0x37D83BF0, 0xA9BCAE53, 0xDEBB9EC5, 0x47B2CF7F, 0x30B5FFE9,
        0xBDBDF21C, 0xCABAC28A, 0x53B39330, 0x24B4A3A6, 0xBAD03605, 0xCDD70693, 0x54DE5729, 0x23D967BF,
        0xB3667A2E, 0xC4614AB8, 0x5D681B02, 0x2A6F2B94, 0xB40BBE37, 0xC30C8EA1, 0x5A05DF1B, 0x2D02EF8D,
    ];
}
