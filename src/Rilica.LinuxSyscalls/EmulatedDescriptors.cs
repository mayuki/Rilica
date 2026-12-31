using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The sockets, the pipes, the counters, the epolls, the timers and the terminals of a program where the system is not Linux. Counters,
/// timers and the two ends of a <c>socketpair</c> are objects of .NET alone, and on Windows pipes are too; any other socket is one of the
/// system's (<see cref="SystemSockets"/>), but for those that a <see cref="ProgramNetwork"/> connects; an epoll, and
/// <c>poll</c>, asks the system for what it has and looks at the rest.
/// </summary>
/// <remarks>
/// One lock is for all that is here, and nobody waits with it. All who wait do so in <see cref="Wait"/>, a program that
/// reads from an empty pipe as well as one in <c>epoll_wait</c>: for the system, or for an event of their own. What one
/// thread changes that another waits for ends its wait (<see cref="OpenFile.Changed"/>).
/// </remarks>
/// <param name="sockets">The system's sockets, or null where it has none that are known: a program has no other then.</param>
/// <param name="network">What the program has in place of the system's for connections of the internet, or null.</param>
internal sealed unsafe partial class EmulatedDescriptors(SystemSockets? sockets, ProgramNetwork? network = null) : HostDescriptors
{
    private const int NonBlocking = 0x800;

    // (all that have one network have one lock)
    private readonly Lock _lock = network?.Lock ?? new();

    /// <summary>What descriptors are of: all that are of the same (<c>dup</c>) are one object.</summary>
    private abstract class OpenFile(EmulatedDescriptors owner, SystemKind kind) : HostDescriptor(kind)
    {
        public const int ReadWrite = 2;

        private static long s_lastNumber;

        private readonly long _number = Interlocked.Increment(ref s_lastNumber);
        private int _descriptors = 1;

        protected EmulatedDescriptors Owner { get; } = owner;
        protected Lock Lock => Owner._lock;

        /// <summary>The epolls that watch it, one of which is that of each who waits for it alone.</summary>
        public List<Watch> Watches { get; set; } = [];

        /// <summary>Whether no descriptor of it is left.</summary>
        public bool IsClosed => _descriptors == 0;

        public bool IsNonBlocking { get; set; }

        protected virtual int AccessMode => ReadWrite;

        // ---- What there is to wait for, all with the lock ----

        /// <summary>
        /// What the system knows it by, where the system is to be asked what it has (<see cref="Find"/>), or less than 0
        /// where that is known here (<see cref="Look"/>).
        /// </summary>
        public virtual int SystemNumber => -1;

        /// <summary>
        /// Where the system is asked for it in the look of a number, among what is quiet and among what is noisy: for all
        /// that watch it at once, since macOS answers but one of several entries with the same descriptor.
        /// </summary>
        public (long Look, int Entry) Quiet { get; set; }
        public (long Look, int Entry) Noisy { get; set; }

        /// <summary>
        /// What it has now, by <see cref="HostKernel.PollInput"/>, <see cref="HostKernel.PollPriority"/>,
        /// <see cref="HostKernel.PollOutput"/>, <see cref="HostKernel.PollError"/>, <see cref="HostKernel.PollHangUp"/>
        /// and <see cref="SystemSockets.PollEnd"/>.
        /// </summary>
        public abstract short Look();

        /// <summary>
        /// Whether that is known only by a look at it: nobody says when it changes (<see cref="Changed"/>), and who waits for it looks
        /// now and then.
        /// </summary>
        public virtual bool TellsWhenAsked => false;

        /// <summary>The same, of what the system has found.</summary>
        public virtual short Find(short found) => found;

        /// <summary>
        /// Whether all that is read from it and written to it is so here, so that what an epoll has told of it is so until
        /// then, and is not to be asked for again (<c>EPOLLET</c>).
        /// </summary>
        public virtual bool IsUsedHereAlone => true;

        /// <summary>The names that Linux has for the same besides (<c>POLLRDNORM</c> and so on).</summary>
        public virtual short Expand(short found) => (short)((ushort)found
            | ((found & HostKernel.PollInput) != 0 ? HostKernel.PollNormalInput : 0)
            | ((found & HostKernel.PollOutput) != 0 ? HostKernel.PollNormalOutput : 0));

        /// <summary>
        /// Has all who wait for it look at it, and an epoll tell of it that has done so (<c>EPOLLET</c>): something came to
        /// it, or it was made to be otherwise.
        /// </summary>
        /// <param name="what">What there may be now.</param>
        public virtual void Changed(short what)
        {
            what = Expand(what);
            foreach (var watch in Watches)
            {
                if ((watch.Asked & what) != 0)
                {
                    watch.Told = 0;
                    watch.Epoll.Wake();
                }
            }
        }

        /// <summary>
        /// Has an epoll tell once more of what it has told of (<c>EPOLLET</c>), if the system finds that it is so again:
        /// the program has used what there was.
        /// </summary>
        public void HasUsed(short what)
        {
            what = Expand(what);
            foreach (var watch in Watches)
            {
                if ((watch.Told & what) != 0)
                {
                    // (another thread may be in a wait that does not ask for it)
                    watch.Told &= (short)~what;
                    watch.Epoll.Wake();
                }
            }
        }

        /// <summary>The same after a call that has read or written, and what that answers.</summary>
        protected long HasUsed(short what, long result)
        {
            lock (Lock)
            {
                HasUsed(what);
            }

            return result;
        }

        /// <summary>What is to be done when no descriptor is left, with the lock.</summary>
        protected virtual void End()
        {
        }

        /// <summary>
        /// Gives back what the system has for it, after that and without the lock: a socket that still has something to send may take its
        /// time (<c>SO_LINGER</c>), and all who have the lock are others then.
        /// </summary>
        protected virtual void Release()
        {
        }

        // ---- What all have in common ----

        public override void Close()
        {
            lock (Lock)
            {
                if (--_descriptors > 0)
                {
                    return;
                }

                foreach (var watch in Watches)
                {
                    watch.IsOver = true;
                    watch.Epoll.Forget(watch);
                }

                Watches.Clear();
                End();
            }

            Release();
        }

        public override long Duplicate(out HostDescriptor another)
        {
            another = this;
            lock (Lock)
            {
                if (IsClosed)
                {
                    return -(long)LinuxErrno.BadDescriptor;
                }

                _descriptors++;
                return 0;
            }
        }

        public override long GetFlags() => (uint)AccessMode | (IsNonBlocking ? (uint)NonBlocking : 0);

        public override long SetNonBlocking(bool nonBlocking)
        {
            IsNonBlocking = nonBlocking;
            return 0;
        }

        public override long Control(uint request, void* argument)
        {
            const uint FileNonBlocking = 0x5421;
            return request == FileNonBlocking ? SetNonBlocking(*(int*)argument != 0) : -(long)LinuxErrno.NotTerminal;
        }

        public override long GetStatus(out HostKernel.FileStatus status)
        {
            status = StatusOf(Kind, _number);
            return 0;
        }
    }

    /// <summary>A standard stream of the process's, which is waited for here and read by others.</summary>
    private sealed class StandardStream(EmulatedDescriptors owner, int number) : OpenFile(owner, SystemKind.Pipe)
    {
        private readonly bool _isOnlyLookedAt = HostKernel.IsNotWaitedFor(number);

        public override int SystemNumber => !_isOnlyLookedAt && Owner.Sockets is { WaitsForOthers: true } ? number : -1;
        public override bool IsUsedHereAlone => false;

        // (as a file has, unless it is an input that knows better)
        public override short Look() => _isOnlyLookedAt ? LookAtTerminal(new SafeFileHandle(number, ownsHandle: false)) : (short)(HostKernel.PollOutput | Input?.State switch
        {
            InputState.Nothing => 0,
            InputState.End => HostKernel.PollHangUp,
            _ => HostKernel.PollInput,
        });

        public override bool TellsWhenAsked => _isOnlyLookedAt || Input is not null;

        private WatchedInputStream? Input => number == 0 ? Owner.StandardInput as WatchedInputStream : null;

        // (macOS has devices that it does not wait for, /dev/null for one)
        public override short Find(short found) => (found & HostKernel.PollInvalid) != 0 ? Look() : found;

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) => -(long)LinuxErrno.BadDescriptor;

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) => -(long)LinuxErrno.BadDescriptor;
    }

    /// <summary>What a terminal has that the system does not wait for (<see cref="HostKernel.IsNotWaitedFor"/>).</summary>
    private static short LookAtTerminal(SafeFileHandle terminal) =>
        (short)(HostKernel.PollOutput | (HostKernel.CountOf(terminal, out int count) < 0 || count > 0 ? HostKernel.PollInput : 0));

    private readonly OpenFile?[] _standardStreams = new OpenFile?[3];

    public override void HasReadStandardInput()
    {
        lock (_lock)
        {
            // (of a terminal a program reads what comes by any of them)
            foreach (var stream in _standardStreams)
            {
                stream?.HasUsed(HostKernel.PollInput);
            }
        }
    }

    private SystemSockets? Sockets => sockets;

    /// <summary>The object of a descriptor, or of a standard stream of the process's.</summary>
    private OpenFile FileOf(HostDescriptor? descriptor, int standard) =>
        descriptor as OpenFile ?? (_standardStreams[standard] ??= Console is var (terminal, streams) && (streams >> standard & 1) != 0
            ? new ConsoleFile(this, terminal, OpenFile.ReadWrite) : new StandardStream(this, standard));

    // ---- What a program makes ----

    public override long CreateCounter(uint value, int flags, out HostDescriptor? counter)
    {
        const int Semaphore = 1;
        counter = new Counter(this, value, (flags & Semaphore) != 0) { IsNonBlocking = (flags & NonBlocking) != 0 };
        return 0;
    }

    public override long CreatePipe(bool nonBlocking, out HostDescriptor? read, out HostDescriptor? write)
    {
        if (Sockets is { WaitsForOthers: true })
        {
            // The system's own, which other programs can be given
            long result = HostKernel.CreatePipe(nonBlocking, out var one, out var other);
            (read, write) = result < 0 ? (null, null) : (new SystemPipeEnd(this, one, writes: false), new SystemPipeEnd(this, other, writes: true));
            return result;
        }

        var pipe = new Pipe();
        read = pipe.Reader = new PipeEnd(this, pipe, writes: false) { IsNonBlocking = nonBlocking };
        write = pipe.Writer = new PipeEnd(this, pipe, writes: true) { IsNonBlocking = nonBlocking };
        return 0;
    }

    public override long CreateEpoll(out HostDescriptor? epoll)
    {
        epoll = new Epoll(this);
        return 0;
    }

    public override long CreateTimer(bool isOfTheDay, bool nonBlocking, out HostDescriptor? timer)
    {
        timer = new TimerFile(this, isOfTheDay) { IsNonBlocking = nonBlocking };
        return 0;
    }

    public override bool HasFileWatchers => HostKernel.HasFileWatchers && Sockets is { WaitsForOthers: true };

    public override long CreateFileWatcher(bool nonBlocking, out HostDescriptor? watcher)
    {
        long result = HostKernel.CreateFileWatcher(nonBlocking, out var handle);
        watcher = result < 0 ? null : new SystemFileWatcher(this, handle);
        return result;
    }

    // ---- The buffers of a call ----

    public static long SizeOf(ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        long size = 0;
        foreach (ref readonly var buffer in buffers)
        {
            size += (long)buffer.Length;
        }

        return size;
    }

    /// <summary>What is left of some buffers when a part of them has been used.</summary>
    private static Span<HostKernel.Buffer> Skip(Span<HostKernel.Buffer> buffers, long count)
    {
        while (!buffers.IsEmpty && count >= (long)buffers[0].Length)
        {
            count -= (long)buffers[0].Length;
            buffers = buffers[1..];
        }

        if (count > 0)
        {
            buffers[0] = new((byte*)buffers[0].Start + count, buffers[0].Length - (nuint)count);
        }

        return buffers;
    }

    private static ReadOnlySpan<HostKernel.Buffer> BuffersOf(in HostKernel.Message message) => new(message.Buffers, (int)message.BufferCount);
}
