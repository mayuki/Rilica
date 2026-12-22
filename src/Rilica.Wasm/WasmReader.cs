using System.Text;

namespace Rilica.Wasm;

/// <summary>Thrown when a WebAssembly object cannot be read or has what the reader does not translate.</summary>
public sealed class WasmObjectException(string message) : Exception(message);

/// <summary>Reads the encodings of the WebAssembly binary format from a span of bytes.</summary>
internal ref struct WasmReader(ReadOnlySpan<byte> data, int position = 0)
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Position { get; set; } = position;

    public readonly bool AtEnd => Position >= _data.Length;

    public readonly int Length => _data.Length;

    public byte ReadByte() => Position < _data.Length ? _data[Position++] : throw new WasmObjectException("the object ends in the middle of a value");

    /// <summary>An unsigned integer in LEB128.</summary>
    public ulong ReadUnsigned()
    {
        ulong result = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            byte b = ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }

        throw new WasmObjectException("an integer is longer than its encoding allows");
    }

    public int ReadIndex() => checked((int)ReadUnsigned());

    /// <summary>A signed integer in LEB128.</summary>
    public long ReadSigned()
    {
        long result = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
            if ((b & 0x80) == 0)
            {
                // The sign is the second highest bit of the last byte
                if (shift < 64 && (b & 0x40) != 0)
                {
                    result |= -1L << shift;
                }

                return result;
            }

            if (shift >= 70)
            {
                throw new WasmObjectException("an integer is longer than its encoding allows");
            }
        }
    }

    public string ReadName()
    {
        int length = ReadIndex();
        string name = Encoding.UTF8.GetString(ReadBytes(length));
        return name;
    }

    public ReadOnlySpan<byte> ReadBytes(int length)
    {
        if (length < 0 || Position + length > _data.Length)
        {
            throw new WasmObjectException("the object ends in the middle of a section");
        }

        var bytes = _data.Slice(Position, length);
        Position += length;
        return bytes;
    }

    public void Skip(int length) => ReadBytes(length);
}
