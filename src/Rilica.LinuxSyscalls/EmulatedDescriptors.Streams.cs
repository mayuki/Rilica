using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// (apart from the other sockets, since nothing that is unsafe can wait for a task)
internal sealed partial class EmulatedDescriptors
{
    /// <summary>A connection as the application has it.</summary>
    private sealed class ConnectionStream(ApplicationSocket socket) : Stream
    {
        private bool _isDisposed;

        public override bool CanRead => !Volatile.Read(ref _isDisposed);
        public override bool CanWrite => !Volatile.Read(ref _isDisposed);
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryTransfer(buffer.Span, sends: false, out var hasChanged) is { } count)
                {
                    return count;
                }

                await hasChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var rest = MemoryMarshal.AsMemory(buffer);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryTransfer(rest.Span, sends: true, out var hasChanged) is { } count)
                {
                    rest = rest[count..];
                    if (rest.IsEmpty)
                    {
                        return;
                    }

                    continue;
                }

                await hasChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(Span<byte> buffer) => Transfer(buffer, sends: false);

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            // (where the other side closes the connection meanwhile, it is told first how much was written, and then what is wrong)
            var rest = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(buffer), buffer.Length);
            do
            {
                rest = rest[Transfer(rest, sends: true)..];
            }
            while (!rest.IsEmpty);
        }

        // (who only reads to the end may have no other use of this, whose finalizer closes the socket)
        private int? TryTransfer(Span<byte> buffer, bool sends, out Task hasChanged)
        {
            int? count = socket.TryTransfer(buffer, sends, out hasChanged);
            GC.KeepAlive(this);
            return count;
        }

        private int Transfer(Span<byte> buffer, bool sends)
        {
            int count = socket.Transfer(buffer, sends);
            GC.KeepAlive(this);
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) =>
            TaskToAsyncResult.Begin(ReadAsync(buffer, offset, count, CancellationToken.None), callback, state);

        public override int EndRead(IAsyncResult asyncResult) => TaskToAsyncResult.End<int>(asyncResult);

        public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) =>
            TaskToAsyncResult.Begin(WriteAsync(buffer, offset, count, CancellationToken.None), callback, state);

        public override void EndWrite(IAsyncResult asyncResult) => TaskToAsyncResult.End(asyncResult);

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        // (as a socket's: the other side is to hear of it, too, where nobody has disposed this)
        ~ConnectionStream() => Dispose(false);

        protected override void Dispose(bool disposing)
        {
            if (!Interlocked.Exchange(ref _isDisposed, true))
            {
                socket.Close();
            }

            base.Dispose(disposing);
        }
    }
}
