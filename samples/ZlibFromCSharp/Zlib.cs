using Rilica.Runtime;
using ZLib;

namespace Rilica.Samples.ZlibFromCSharp;

/// <summary>
/// zlib as a C# program would like to call it. The functions of the assembly are C's: they take addresses in the
/// library's own memory, so what goes in and comes out is copied, through blocks of the library's <c>malloc</c>.
/// </summary>
/// <remarks>
/// It is called inside <c>LinuxSyscallHost.Enter</c>, since <c>malloc</c> asks the host for memory, and by one thread
/// at a time.
/// </remarks>
/// <param name="memory">The memory that the library was initialized with.</param>
internal sealed class Zlib(LinearMemory memory)
{
    /// <summary>zlib's version, as the library says it.</summary>
    public string Version => memory.ReadCString(Exports.zlibVersion());

    /// <summary>Compresses data to the format of zlib (RFC 1950).</summary>
    /// <param name="level">From 0 (stored) to 9 (smallest), or -1 for zlib's default.</param>
    public byte[] Compress(ReadOnlySpan<byte> data, int level)
    {
        using var source = Copy(data);
        long bound = Exports.compressBound(data.Length);
        using var target = Allocate(bound);
        using var length = Allocate(sizeof(long));

        // C's uLongf *destLen: the room there is, and then what was written
        memory.WriteInt64(length.Address, bound);
        Check(Exports.compress2(target.Address, length.Address, source.Address, data.Length, level));
        return Read(target, length);
    }

    /// <summary>Restores data that was compressed.</summary>
    /// <param name="size">The most bytes the data may have: the format does not say how many there are.</param>
    public byte[] Uncompress(ReadOnlySpan<byte> data, int size)
    {
        using var source = Copy(data);
        using var target = Allocate(size);
        using var length = Allocate(sizeof(long));

        memory.WriteInt64(length.Address, size);
        Check(Exports.uncompress(target.Address, length.Address, source.Address, data.Length));
        return Read(target, length);
    }

    /// <summary>The CRC-32 of data.</summary>
    public uint Crc32(ReadOnlySpan<byte> data)
    {
        using var source = Copy(data);
        return (uint)Exports.crc32(0, source.Address, data.Length);
    }

    private Block Copy(ReadOnlySpan<byte> data)
    {
        var block = Allocate(data.Length);
        data.CopyTo(memory.GetSpan(block.Address, data.Length));
        return block;
    }

    private byte[] Read(Block block, Block length) =>
        memory.GetSpan(block.Address, checked((int)memory.ReadInt64(length.Address))).ToArray();

    private static Block Allocate(long size) =>
        Exports.malloc(size) is not 0 and var address
            ? new Block(address)
            : throw new OutOfMemoryException($"The library's malloc has no {size} bytes.");

    private static void Check(int result)
    {
        if (result != 0)
        {
            throw new InvalidDataException($"zlib failed with the error {result} (zlib.h names them, Z_DATA_ERROR is -3).");
        }
    }

    /// <summary>A block of the library's memory, freed when it is disposed.</summary>
    private readonly record struct Block(long Address) : IDisposable
    {
        public void Dispose() => Exports.free(Address);
    }
}
