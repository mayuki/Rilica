using System.Runtime.ExceptionServices;

namespace Rilica.LinuxSyscalls;

// The streams of an application that a program has as its standard streams, which the application runs in its own process
// (HostedProgram).
//
// They are read and written by their asynchronous methods alone: some have no others (the bodies of a request and of its
// response in ASP.NET Core), and a thread of the program that waits for one can be brought back, which nothing does from
// Stream.Read. What a signal or the program's end has left behind goes on reading into, or writing from, a buffer that is
// the host's.
public sealed partial class LinuxSyscallHost
{
    /// <summary>The most that is read from a stream, or written to it, at a time: as much as a pipe of Linux holds.</summary>
    private const int LargestPiece = 1 << 16;

    /// <summary>The streams of the application that the program was given, also those that it has closed since.</summary>
    private readonly List<StreamChannel> _channels = [];

    /// <summary>Has the program read or write a stream of the application's as one of its standard streams.</summary>
    private void SetStream(int number, Stream stream)
    {
        // (one that is two of them is like a pipe that is: what the program writes to either comes one after the other)
        var channel = _channels.Find(channel => channel.IsOf(stream));
        if (channel is null)
        {
            channel = new StreamChannel(this, stream);
            _channels.Add(channel);
        }

        _descriptors[number] = new StreamDescriptor(number, stream, isTerminal: false) { Channel = channel };
    }

    /// <summary>Has the streams leave off what they do for the program, whose owner goes on with them.</summary>
    /// <param name="patience">For how long they are waited for: one may not know how to leave off.</param>
    private void EndStreams(TimeSpan patience)
    {
        foreach (var channel in _channels)
        {
            channel.End(patience);
        }
    }

    /// <summary>What the program reads from a stream and writes to it, and how it waits for that.</summary>
    /// <remarks>
    /// No more is taken from the stream than the program has asked for, since the rest is its owner's to read. Only where the
    /// program waits for something to read (<c>poll</c>, <c>epoll</c>), a piece is read to know of it, and kept for the
    /// program. Those that the program starts have the streams too, and so any of them may be the one that reads or writes.
    /// </remarks>
    /// <param name="host">That of the program which the application has started.</param>
    private sealed class StreamChannel(LinuxSyscallHost host, Stream stream)
    {
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _hasEnded = new();

        // What was read and the program has not taken yet
        private byte[] _incoming = [];
        private int _start, _count;
        private ExceptionDispatchInfo? _error;

        /// <summary>Whether a read is over whose result the program has not seen: bytes, the end of the stream, or an error.</summary>
        private bool _hasResult;

        /// <summary>
        /// Who waits for something to read all the time: an epoll, and the program's descriptor that it was told. While there is one,
        /// the stream is read ahead of the program.
        /// </summary>
        private readonly HashSet<(HostDescriptor Epoll, StreamDescriptor Descriptor)> _watches = [];

        /// <summary>
        /// For each of the program's descriptors that is waited for beside others, one that has something for as long as
        /// <see cref="_hasResult"/> says so. An epoll tells by these which descriptor it is, and that it was closed.
        /// </summary>
        private readonly Dictionary<StreamDescriptor, HostDescriptor> _counters = [];

        private Task _reading = Task.CompletedTask, _writing = Task.CompletedTask;

        /// <summary>
        /// Whether a thread writes, until the stream has taken what it writes, and what is done then if others wait for their turn. (It is no
        /// lock, out of which nothing would bring a thread whose program ends.)
        /// </summary>
        private readonly Lock _writers = new();
        private bool _isWriting;
        private TaskCompletionSource? _turn;
        private byte[] _outgoing = [];

        public bool IsOf(Stream other) => other == stream;

        /// <summary>Whether the program would not wait for something to read, by any of its descriptors of the stream.</summary>
        public bool IsNonBlocking { get; set; }

        // ---- Reading ----

        /// <summary>Reads what the stream has, and waits for that if the program would.</summary>
        public long Read(ReadOnlySpan<HostKernel.Buffer> buffers, bool mayWait)
        {
            long room = 0;
            foreach (var buffer in buffers)
            {
                room += (long)buffer.Length;
            }

            while (room > 0)
            {
                if (TryTake(buffers, out long taken))
                {
                    return taken;
                }

                var reading = ReadAhead((int)Math.Min(room, LargestPiece));
                if (reading.IsCompleted)
                {
                    continue;
                }

                if (!mayWait)
                {
                    return Error(LinuxErrno.Again);
                }

                if (!Current.WaitFor(reading))
                {
                    return Error(LinuxErrno.Interrupted);
                }
            }

            return 0;
        }

        private unsafe bool TryTake(ReadOnlySpan<HostKernel.Buffer> buffers, out long taken)
        {
            taken = 0;
            ExceptionDispatchInfo? error;
            bool readsAhead;
            lock (_lock)
            {
                if (!_hasResult)
                {
                    return false;
                }

                foreach (var buffer in buffers)
                {
                    int size = (int)Math.Min(buffer.Length, (nuint)_count);
                    _incoming.AsSpan(_start, size).CopyTo(new Span<byte>(buffer.Start, size));
                    (_start, _count, taken) = (_start + size, _count - size, taken + size);
                }

                if (_count > 0)
                {
                    return true;
                }

                (error, _error) = (_error, null);
                readsAhead = _watches.Count > 0;
                SetHasResult(false);
            }

            if (readsAhead)
            {
                ReadAhead(LargestPiece);
            }

            error?.Throw();
            return true;
        }

        /// <summary>Has the stream be read if it is not yet, and nothing is there that was.</summary>
        /// <returns>The read, which is over when there is a result.</returns>
        private Task ReadAhead(int size)
        {
            // (the stream is called without the lock, for it may do anything)
            var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (_hasResult)
                {
                    return Task.CompletedTask;
                }

                if (!_reading.IsCompleted)
                {
                    return _reading;
                }

                _reading = begun.Task;
                if (_incoming.Length < size)
                {
                    _incoming = new byte[size];
                }
            }

            _ = ReadAsync(size, begun);
            return begun.Task;
        }

        private async Task ReadAsync(int size, TaskCompletionSource ended)
        {
            int count = 0;
            ExceptionDispatchInfo? error = null;
            try
            {
                ValueTask<int> reading;
                using (new NoContext())
                {
                    reading = stream.ReadAsync(_incoming.AsMemory(0, size), _hasEnded.Token);
                }

                count = await reading.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                error = ExceptionDispatchInfo.Capture(exception);
            }

            lock (_lock)
            {
                // (the read is over before anybody knows of the result: who takes that at once begins the next one)
                (_start, _count, _error) = (0, count, error);
                ended.SetResult();
                SetHasResult(true);
            }
        }

        // ---- Waiting for one of several ----

        /// <summary>
        /// What the system waits for in place of a descriptor of the stream. It has room at all times, and so the program is told that
        /// it may write: the write then waits, as one to a pipe does that has not room for all.
        /// </summary>
        /// <param name="counter">A descriptor that has something once something can be read.</param>
        /// <returns>0, or an error.</returns>
        public long GetCounter(StreamDescriptor descriptor, out HostDescriptor? counter)
        {
            lock (_lock)
            {
                if (descriptor.IsClosed)
                {
                    counter = null;
                    return Error(LinuxErrno.BadDescriptor);
                }

                if (_counters.TryGetValue(descriptor, out counter))
                {
                    return 0;
                }

                long result = host.SystemDescriptors.CreateCounter(_hasResult ? 1u : 0, 0, out counter);
                if (result >= 0)
                {
                    _counters.Add(descriptor, counter!);
                }

                return Math.Min(result, 0);
            }
        }

        private unsafe void SetHasResult(bool hasResult)
        {
            _hasResult = hasResult;
            ulong value = 1;
            HostKernel.Buffer buffer = new(&value, sizeof(ulong));
            foreach (var counter in _counters.Values)
            {
                _ = hasResult ? counter.Write([buffer]) : counter.Read([buffer]);
            }
        }

        /// <summary>Has the counters say whether something can be read, for one that waits for it now.</summary>
        public void Look()
        {
            if (stream.CanRead)
            {
                ReadAhead(LargestPiece);
            }
        }

        /// <summary>Has the counters say so from now on, for an epoll, or no more.</summary>
        public void Watch(HostDescriptor epoll, StreamDescriptor descriptor, bool watches)
        {
            lock (_lock)
            {
                if (!watches || descriptor.IsClosed)
                {
                    _watches.Remove((epoll, descriptor));
                    return;
                }

                _watches.Add((epoll, descriptor));
            }

            Look();
        }

        /// <summary>The program has closed all of its epolls, which watched one of its descriptors.</summary>
        public void EndWatches(StreamDescriptor descriptor)
        {
            lock (_lock)
            {
                _watches.RemoveWhere(watch => watch.Descriptor == descriptor);
            }
        }

        /// <summary>The program has closed one of its descriptors of the stream, which itself stays open.</summary>
        public void Close(StreamDescriptor descriptor)
        {
            lock (_lock)
            {
                descriptor.IsClosed = true;
                _watches.RemoveWhere(watch => watch.Descriptor == descriptor);
                if (_counters.Remove(descriptor, out var counter))
                {
                    counter.Close();
                }
            }
        }

        // ---- Writing ----

        /// <summary>
        /// Writes to the stream, and returns when it has taken all. Only what ends the program ends the wait for that: how much
        /// of it was written would not be known.
        /// </summary>
        public unsafe long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            if (!TakeTurn())
            {
                return Error(LinuxErrno.Interrupted);
            }

            try
            {
                // (one that has ended in its write has left that to the stream, and most take one after the other only)
                if (!WaitUntilDone(_writing))
                {
                    return Error(LinuxErrno.Interrupted);
                }

                long total = 0;
                foreach (var buffer in buffers)
                {
                    for (long done = 0; done < (long)buffer.Length;)
                    {
                        int size = (int)Math.Min((long)buffer.Length - done, LargestPiece);
                        if (_outgoing.Length < size)
                        {
                            _outgoing = new byte[size];
                        }

                        new ReadOnlySpan<byte>((byte*)buffer.Start + done, size).CopyTo(_outgoing);
                        try
                        {
                            if (!Finish(WriteAsync(size)))
                            {
                                return Error(LinuxErrno.Interrupted);
                            }
                        }
                        catch (Exception exception) when (total > 0 && ErrnoOf(exception) is not null)
                        {
                            // (as on Linux: what was written before counts, and the next write has the error)
                            return total;
                        }

                        done += size;
                        total += size;
                    }
                }

                // What the program says is seen when it says it: its C library has done the buffering
                return Finish(FlushAsync()) ? total : Error(LinuxErrno.Interrupted);
            }
            finally
            {
                lock (_writers)
                {
                    _isWriting = false;
                    _turn?.SetResult();
                    _turn = null;
                }
            }
        }

        /// <summary>Has the thread be the only one that writes: false where its program has ended before that.</summary>
        private bool TakeTurn()
        {
            while (true)
            {
                Task turn;
                lock (_writers)
                {
                    if (!_isWriting)
                    {
                        return _isWriting = !Current.CurrentSignals.Group.HasEnded;
                    }

                    _turn ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    turn = _turn.Task;
                }

                if (!WaitUntilDone(turn))
                {
                    return false;
                }
            }
        }

        /// <summary>Waits until something is done, or has failed: false where the program has ended before.</summary>
        private static bool WaitUntilDone(Task task)
        {
            var program = Current;
            while (!program.WaitFor(task))
            {
                if (program.CurrentSignals.Group.HasEnded)
                {
                    return false;
                }
            }

            return true;
        }

        private Task WriteAsync(int size)
        {
            using var context = new NoContext();
            return stream.WriteAsync(_outgoing.AsMemory(0, size), _hasEnded.Token).AsTask();
        }

        private Task FlushAsync()
        {
            using var context = new NoContext();
            return stream.FlushAsync(_hasEnded.Token);
        }

        /// <summary>Waits until the stream has done something: false where the program has ended before.</summary>
        private bool Finish(Task task)
        {
            _writing = task;
            try
            {
                if (!WaitUntilDone(task))
                {
                    return false;
                }
            }
            finally
            {
                if (!task.IsCompleted)
                {
                    _outgoing = [];
                }
            }

            task.GetAwaiter().GetResult();
            return true;
        }

        // ---- The end ----

        /// <summary>Has the stream leave off what it does for the program, and waits for a time until it has: its owner goes on with it.</summary>
        public void End(TimeSpan patience)
        {
            // (what the stream does as it is told may take long as well, or fail)
            var cancelling = _hasEnded.CancelAsync();
            try
            {
                Task.WaitAll([cancelling, _reading, _writing], patience);
            }
            catch (AggregateException)
            {
                // (that it was cancelled, or an error that nobody asks for any more)
            }

            lock (_lock)
            {
                foreach (var counter in _counters.Values)
                {
                    counter.Close();
                }

                _counters.Clear();
                _watches.Clear();
            }
        }
    }

    /// <summary>
    /// The time in which a stream is asked for something by a thread that then waits for it. What the stream awaits is not to go on on
    /// that very thread, as it would in the event loop of a user interface that calls a library.
    /// </summary>
    private readonly struct NoContext : IDisposable
    {
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;

        public NoContext()
        {
            if (_previous is not null)
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }

        public void Dispose()
        {
            if (_previous is not null)
            {
                SynchronizationContext.SetSynchronizationContext(_previous);
            }
        }
    }

    /// <summary>Has the thread wait until something is done: false where a signal has ended the wait before that.</summary>
    private bool WaitFor(Task task)
    {
        if (task.IsCompleted)
        {
            return true;
        }

        var isOver = new ManualResetEventSlim();
        task.ContinueWith(static (_, state) => ((ManualResetEventSlim)state!).Set(), isOver, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        using var scope = CurrentSignals.Enter();
        SystemWait.WokenBy(isOver.Set);
        try
        {
            while (true)
            {
                // (looked at anew after the event is as if nothing had happened, so that nothing is missed)
                isOver.Reset();
                if (task.IsCompleted)
                {
                    return true;
                }

                if (!SystemWait.GoesOn)
                {
                    return false;
                }

                isOver.Wait();
            }
        }
        finally
        {
            SystemWait.WokenBy(null);
        }
    }
}
