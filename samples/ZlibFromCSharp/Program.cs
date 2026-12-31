// Calls zlib, a library of C that knows nothing of .NET, as an ordinary C# program calls a library: zlib is compiled
// for Linux on AArch64 and by `rilica library` to the assembly ZLib.dll, which this project refers to like any other. The
// types and constants of zlib.h are in it too.
//
//   eng/musl/build.sh                       # once: the C library that zlib is linked with
//   samples/ZlibFromCSharp/build.sh         # makes ZLib.dll
//   dotnet run --project samples/ZlibFromCSharp [-- FILE]
//
// It compresses the file (or a text of its own) at once and in pieces, and has the C library restore the one and .NET the
// other. The exit code is 1 if one of them restores something else.
//
// Nothing here is Rilica's but in ZLib.dll itself, which is all that the project refers to: the library's functions are
// called (Zlib.cs), and the first call starts the library and its C library. A pointer they take is one of this
// process, so nothing is copied for them.
//
// The project is not in Rilica.slnx: it does not build before build.sh has made ZLib.dll, and the solution is to
// build from a fresh clone.
using System.IO.Compression;
using System.Text;
using Rilica.Samples.ZlibFromCSharp;

if (args.Length > 1)
{
    Console.Error.WriteLine("usage: ZlibFromCSharp [FILE]");
    return 2;
}

byte[] data = args is [var file]
    ? File.ReadAllBytes(file)
    : Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(1, 1000).Select(static i => $"{i}: C compiled to CIL, called from C#.\n")));

byte[] buffer = new byte[Zlib.CompressBound(data.Length)];
var compressed = buffer.AsMemory(0, Zlib.Compress(data, buffer, level: 9));

byte[] restored = new byte[data.Length];
int restoredLength = Zlib.Uncompress(compressed.Span, restored);

var inPieces = new MemoryStream();
Zlib.Compress(new MemoryStream(data), inPieces, level: 9);
byte[] restoredByDotNet = Inflate(inPieces.ToArray());

bool same = restored.AsSpan(0, restoredLength).SequenceEqual(data);
bool sameByDotNet = restoredByDotNet.AsSpan().SequenceEqual(data);
Console.WriteLine($"zlib {Zlib.Version}, compiled from C");
Console.WriteLine($"data:        {data.Length:N0} bytes, CRC-32 {Zlib.Crc32(data):x8}");
Console.WriteLine($"compressed:  {compressed.Length:N0} bytes, and {inPieces.Length:N0} in pieces");
Console.WriteLine($"uncompress:  {restoredLength:N0} bytes, {(same ? "the same" : "DIFFERENT")}");
Console.WriteLine($"ZLibStream:  {restoredByDotNet.Length:N0} bytes, {(sameByDotNet ? "the same" : "DIFFERENT")}");
return same && sameByDotNet ? 0 : 1;

// .NET's own zlib
static byte[] Inflate(byte[] compressed)
{
    using var inflater = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
    using var restored = new MemoryStream();
    inflater.CopyTo(restored);
    return restored.ToArray();
}
