using System.Runtime.InteropServices;
using ZLib;
using static ZLib.Constants;

namespace Rilica.Samples.ZlibFromCSharp;

/// <summary>
/// zlib as a C# program would like to call it. The functions of the assembly are C's, with the types that zlib.h gives them: they take
/// pointers, and what goes in and comes out is where the caller has it. A pointer that C is given is one to memory that does not move,
/// which <c>fixed</c> sees to for as long as the call lasts.
/// </summary>
/// <remarks>Any threads may call these, and at once: what zlib works on is the caller's in each call.</remarks>
internal static unsafe class Zlib
{
    /// <summary>zlib's version, as the library says it.</summary>
    public static string Version => TextOf(Exports.zlibVersion());

    /// <summary>The most bytes that <see cref="Compress(ReadOnlySpan{byte}, Span{byte}, int)"/> makes of so many.</summary>
    public static int CompressBound(int length) => checked((int)Exports.compressBound((ulong)length));

    /// <summary>Compresses data to the format of zlib (RFC 1950), and returns how many bytes that is.</summary>
    /// <param name="destination">Where the compressed data goes; <see cref="CompressBound"/> says how much room is enough.</param>
    /// <param name="level">From 0 (stored) to 9 (smallest), or -1 for zlib's default.</param>
    public static int Compress(ReadOnlySpan<byte> data, Span<byte> destination, int level = Z_DEFAULT_COMPRESSION)
    {
        // The room there is, and then what was written
        ulong length = (ulong)destination.Length;
        fixed (byte* source = data, target = destination)
        {
            Check(Exports.compress2(target, &length, source, (ulong)data.Length, level));
        }

        return (int)length;
    }

    /// <summary>Compresses all that a stream still has to the format of zlib, without having it in memory at once.</summary>
    /// <param name="level">From 0 (stored) to 9 (smallest), or -1 for zlib's default.</param>
    public static void Compress(Stream source, Stream destination, int level = Z_DEFAULT_COMPRESSION)
    {
        byte[] input = new byte[16 * 1024], output = new byte[16 * 1024];

        // zlib's own structure, which has to stay where it is: a local does. (deflateInit is a macro in C, which calls this)
        z_stream stream = default;
        Check(Exports.deflateInit_(&stream, level, Exports.zlibVersion(), sizeof(z_stream)));
        try
        {
            int read;
            do
            {
                read = source.Read(input);
                fixed (byte* from = input, to = output)
                {
                    stream.next_in = from;
                    stream.avail_in = (uint)read;
                    do
                    {
                        stream.next_out = to;
                        stream.avail_out = (uint)output.Length;
                        if (Exports.deflate(&stream, read == 0 ? Z_FINISH : Z_NO_FLUSH) is var result and not (Z_STREAM_END or Z_BUF_ERROR))
                        {
                            // (the other two: it has written the end, or had nothing left to do)
                            Check(result);
                        }

                        destination.Write(output, 0, output.Length - (int)stream.avail_out);
                    }
                    while (stream.avail_out == 0);
                }
            }
            while (read > 0);
        }
        finally
        {
            Exports.deflateEnd(&stream);
        }
    }

    /// <summary>Restores data that was compressed, and returns how many bytes it is.</summary>
    /// <param name="destination">Where the data goes, with room for all of it: the format does not say how much there is.</param>
    public static int Uncompress(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        ulong length = (ulong)destination.Length;
        fixed (byte* source = data, target = destination)
        {
            Check(Exports.uncompress(target, &length, source, (ulong)data.Length));
        }

        return (int)length;
    }

    /// <summary>The CRC-32 of data.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        fixed (byte* source = data)
        {
            return (uint)Exports.crc32(0, source, (uint)data.Length);
        }
    }

    private static void Check(int result)
    {
        if (result != Z_OK)
        {
            throw new InvalidDataException($"zlib failed: {TextOf(Exports.zError(result))}");
        }
    }

    private static string TextOf(byte* text) => Marshal.PtrToStringUTF8((nint)text)!;
}
