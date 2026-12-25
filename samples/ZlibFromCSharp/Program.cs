// Calls zlib, a library of C that knows nothing of .NET, as an ordinary C# program calls a library: zlib is compiled
// for Linux on AArch64 and by `rilica compile` to the assembly ZLib.dll, which this project refers to like any other.
//
//   eng/musl/build.sh                       # once: the C library that zlib is linked with
//   samples/ZlibFromCSharp/build.sh         # makes ZLib.dll
//   dotnet run --project samples/ZlibFromCSharp [-- FILE]
//
// It compresses the file (or a text of its own), and has both the C library and .NET restore it. The exit code is 1
// if one of them restores something else.
//
// The project is not in Rilica.slnx: it does not build before build.sh has made ZLib.dll, and the solution is to
// build from a fresh clone.
using System.IO.Compression;
using System.Text;
using Rilica.LinuxSyscalls;
using Rilica.Runtime;
using Rilica.Samples.ZlibFromCSharp;

if (args.Length > 1)
{
    Console.Error.WriteLine("usage: ZlibFromCSharp [FILE]");
    return 2;
}

byte[] data = args is [var file]
    ? File.ReadAllBytes(file)
    : Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(1, 1000).Select(static i => $"{i}: C compiled to CIL, called from C#.\n")));

// The library's memory, which its malloc makes larger as it needs it, and the host of its system calls. It is given
// no RootDirectory, so it has no files.
using var memory = LinearMemory.Allocate(ZLib.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;
ZLib.Module.Initialize(memory);

using var linux = new LinuxSyscallHost(memory, ZLib.Module.MemoryMinimum);
linux.Initialize(ZLib.Exports._initialize);

using (linux.Enter())
{
    var zlib = new Zlib(memory);
    byte[] compressed = zlib.Compress(data, level: 9);
    byte[] restored = zlib.Uncompress(compressed, data.Length);
    byte[] restoredByDotNet = Inflate(compressed);

    bool same = restored.AsSpan().SequenceEqual(data);
    bool sameByDotNet = restoredByDotNet.AsSpan().SequenceEqual(data);
    Console.WriteLine($"zlib {zlib.Version}, compiled from C");
    Console.WriteLine($"data:        {data.Length:N0} bytes, CRC-32 {zlib.Crc32(data):x8}");
    Console.WriteLine($"compressed:  {compressed.Length:N0} bytes");
    Console.WriteLine($"uncompress:  {restored.Length:N0} bytes, {(same ? "the same" : "DIFFERENT")}");
    Console.WriteLine($"ZLibStream:  {restoredByDotNet.Length:N0} bytes, {(sameByDotNet ? "the same" : "DIFFERENT")}");
    return same && sameByDotNet ? 0 : 1;
}

// .NET's own zlib
static byte[] Inflate(byte[] compressed)
{
    using var inflater = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
    using var restored = new MemoryStream();
    inflater.CopyTo(restored);
    return restored.ToArray();
}
