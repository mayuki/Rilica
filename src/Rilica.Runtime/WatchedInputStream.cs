namespace Rilica.Runtime;

/// <summary>What there is for a read of an input.</summary>
internal enum InputState
{
    /// <summary>Nothing yet: a read waits.</summary>
    Nothing,

    /// <summary>Something, or a read says at once what is wrong.</summary>
    Something,

    /// <summary>The end: who wrote it has closed it.</summary>
    End,
}

/// <summary>
/// The standard input of a process that can be asked whether a read of it would wait, on a system where nothing else says
/// so of what it is: a console or a pipe of Windows, of which <c>WSAPoll</c> knows neither.
/// </summary>
/// <param name="input">What is read.</param>
/// <param name="look">What a read would find.</param>
internal sealed class WatchedInputStream(Stream input, Func<InputState> look) : Stream
{
    private readonly Lock _lock = new();
    private bool _isBeingRead;

    /// <summary>
    /// What a read would find. While another thread reads, what comes is that one's, and there is nothing: Windows is not
    /// asked then, which would have the question wait until the read of the same pipe is over.
    /// </summary>
    public InputState State
    {
        get
        {
            lock (_lock)
            {
                return _isBeingRead ? InputState.Nothing : look();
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
