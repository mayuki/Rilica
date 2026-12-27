using System.Text;

namespace Rilica.Runtime;

/// <summary>
/// A console of Windows as a terminal is to a program of any other system: a stream of UTF-8, whose lines end with a line
/// feed. The console's own text is UTF-16. Its bytes are of a code page, which is seldom that of UTF-8, and which is
/// the console's: to set it would change it for every program that is in the same window, and after this one's end.
/// </summary>
/// <param name="read">Reads characters of the console: how many, and none at its end. Null for one that is written.</param>
/// <param name="write">Shows characters, and tells how many of them it took. Null for one that is read.</param>
internal sealed class ConsoleStream(ConsoleStream.Reader? read, ConsoleStream.Writer? write) : Stream
{
    private const char EndOfInput = '\u001a';

    private readonly char[] _characters = new char[4096];

    // (either keeps the part of a character that has come, until the rest does)
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly Encoder _encoder = Encoding.UTF8.GetEncoder();

    /// <summary>What was typed and not asked for yet.</summary>
    private ReadOnlyMemory<byte> _typed;
    private bool _isAtLineStart = true, _isAfterReturn;

    /// <summary>Whether something was typed that was not asked for yet, so that a read asks the console for nothing.</summary>
    public bool HasTyped => !_typed.IsEmpty;

    /// <summary>Whether the console has given a part of a line, and not its end.</summary>
    public bool IsInLine => !_isAtLineStart;

    internal delegate int Reader(Span<char> characters);

    internal delegate int Writer(ReadOnlySpan<char> characters);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            _decoder.Convert(buffer, _characters, flush: false, out int used, out int made, out _);
            buffer = buffer[used..];
            for (var shown = _characters.AsSpan(0, made); !shown.IsEmpty;)
            {
                shown = shown[write!(shown)..];
            }
        }
    }

    public override int Read(Span<byte> buffer)
    {
        while (_typed.IsEmpty && !buffer.IsEmpty)
        {
            var characters = _characters.AsSpan(0, read!(_characters));

            // Ctrl+Z is what ends the input here, as Ctrl+D does elsewhere: at the beginning of a line, with Enter after it
            if (characters.IsEmpty || (_isAtLineStart && characters[0] == EndOfInput))
            {
                return 0;
            }

            _typed = BytesOf(characters);
        }

        int count = Math.Min(buffer.Length, _typed.Length);
        _typed.Span[..count].CopyTo(buffer);
        _typed = _typed[count..];
        return count;
    }

    /// <summary>What was typed as a terminal has it. Enter is two characters to a console, and one to a program.</summary>
    private byte[] BytesOf(Span<char> characters)
    {
        int kept = 0;
        foreach (char character in characters)
        {
            if (character != '\n' || !_isAfterReturn)
            {
                characters[kept++] = character == '\r' ? '\n' : character;
            }

            _isAfterReturn = character == '\r';
            _isAtLineStart = character is '\r' or '\n';
        }

        byte[] bytes = new byte[_encoder.GetByteCount(characters[..kept], flush: false)];
        _encoder.GetBytes(characters[..kept], bytes, flush: false);
        return bytes;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override void Flush()
    {
    }

    public override bool CanRead => read is not null;
    public override bool CanSeek => false;
    public override bool CanWrite => write is not null;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
