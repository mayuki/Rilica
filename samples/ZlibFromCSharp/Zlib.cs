using System.Runtime.InteropServices;
using ZLib;

namespace Rilica.Samples.ZlibFromCSharp;

/// <summary>
/// zlib as a C# program would like to call it. The functions of the assembly are C's: they take pointers, and what goes
/// in and comes out is where the caller has it. A pointer that C is given is one to memory that does not move, which
/// <c>fixed</c> sees to for as long as the call lasts.
/// </summary>
/// <remarks>Any threads may call these, and at once: what zlib works on is the caller's in each call.</remarks>
internal static unsafe class Zlib
{
    /// <summary>zlib's version, as the library says it.</summary>
    public static string Version => Marshal.PtrToStringUTF8((nint)Exports.zlibVersion())!;

    /// <summary>The most bytes that <see cref="Compress"/> makes of so many.</summary>
    public static int CompressBound(int length) => checked((int)Exports.compressBound(length));

    /// <summary>Compresses data to the format of zlib (RFC 1950), and returns how many bytes that is.</summary>
    /// <param name="destination">Where the compressed data goes; <see cref="CompressBound"/> says how much room is enough.</param>
    /// <param name="level">From 0 (stored) to 9 (smallest), or -1 for zlib's default.</param>
    public static int Compress(ReadOnlySpan<byte> data, Span<byte> destination, int level)
    {
        // C's uLongf *destLen: the room there is, and then what was written
        long length = destination.Length;
        fixed (byte* source = data, target = destination)
        {
            Check(Exports.compress2(target, &length, source, data.Length, level));
        }

        return (int)length;
    }

    /// <summary>Restores data that was compressed, and returns how many bytes it is.</summary>
    /// <param name="destination">Where the data goes, with room for all of it: the format does not say how much there is.</param>
    public static int Uncompress(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        long length = destination.Length;
        fixed (byte* source = data, target = destination)
        {
            Check(Exports.uncompress(target, &length, source, data.Length));
        }

        return (int)length;
    }

    /// <summary>The CRC-32 of data.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        fixed (byte* source = data)
        {
            return (uint)Exports.crc32(0, source, data.Length);
        }
    }

    private static void Check(int result)
    {
        if (result != 0)
        {
            throw new InvalidDataException($"zlib failed with the error {result} (zlib.h names them, Z_DATA_ERROR is -3).");
        }
    }
}
