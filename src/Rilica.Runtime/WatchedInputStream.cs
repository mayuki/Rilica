namespace Rilica.Runtime;

/// <summary>
/// The standard input of a process that can be asked whether a read of it would wait, on a system where nothing else says
/// so of what it is: a console or a pipe of Windows, of which <c>WSAPoll</c> knows neither.
/// </summary>
/// <param name="input">What is read.</param>
/// <param name="hasInput">Whether a read would give something, or the end, at once.</param>
internal sealed class WatchedInputStream(Stream input, Func<bool> hasInput) : Stream
{
    private readonly Lock _lock = new();
    private bool _isBeingRead;

    /// <summary>
    /// Whether a read would not wait. While another thread reads, what comes is that one's, and there is nothing: Windows is
    /// not asked then, which would have the question wait until the read of the same pipe is over.
    /// </summary>
    public bool HasInput
    {
        get
        {
            lock (_lock)
            {
                return !_isBeingRead && hasInput();
            }
        }
    }

    /// <summary>Reads. (One thread at a time does so: whoever has the stream sees to that.)</summary>
    public override int Read(Span<byte> buffer)
    {
        SetBeingRead(true);
        try
        {
            return input.Read(buffer);
        }
        finally
        {
            SetBeingRead(false);
        }
    }

    private void SetBeingRead(bool value)
    {
        lock (_lock)
        {
            _isBeingRead = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override void Flush()
    {
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
