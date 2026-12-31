using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The sockets, the pipes, the counters, the epolls and the terminals of a program on Linux, which are the system's as they are. Each
/// descriptor of the program's has one of the system's of its own, also where several are of one thing (<c>dup</c>):
/// what the system knows by descriptors, as an epoll does what it watches, is so the program's.
/// </summary>
/// <remarks>One that is closed while a call works on it is closed for the system when the call is done.</remarks>
internal sealed class KernelDescriptors : HostDescriptors
{
    public override long CreateCounter(uint value, int flags, out HostDescriptor? counter) =>
        Take(HostKernel.CreateCounter(value, flags, out var handle), handle, SystemKind.Counter, out counter);

    public override HostDescriptor TakeTerminal(SafeFileHandle terminal) => new KernelDescriptor(terminal, SystemKind.Terminal);

    public override long CreatePipe(bool nonBlocking, out HostDescriptor? read, out HostDescriptor? write) =>
        TakePair(HostKernel.CreatePipe(nonBlocking, out var one, out var other), one, other, SystemKind.Pipe, out read, out write);

    public override long CreateEpoll(out HostDescriptor? epoll) =>
        Take(HostKernel.CreateEpoll(out var handle), handle, SystemKind.Epoll, out epoll);

    public override long CreateTimer(bool isOfTheDay, bool nonBlocking, out HostDescriptor? timer)
    {
        long result = HostKernel.CreateTimer(isOfTheDay, nonBlocking, out var handle);
        timer = result < 0 ? null : new KernelDescriptor(handle, SystemKind.Timer, isOfTheDay);
        return result;
    }

    public override bool HasFileWatchers => true;

    public override long CreateFileWatcher(bool nonBlocking, out HostDescriptor? watcher) =>
        Take(HostKernel.CreateFileWatcher(nonBlocking, out var handle), handle, SystemKind.FileWatcher, out watcher);

    public override long OpenSocket(int family, int type, int protocol, out HostDescriptor? socket) =>
        Take(HostKernel.OpenSocket(family, type, protocol, out var handle), handle, SystemKind.Socket, out socket);

    public override long OpenSocketPair(int family, int type, int protocol, out HostDescriptor? first, out HostDescriptor? second) =>
        TakePair(HostKernel.OpenSocketPair(family, type, protocol, out var one, out var other), one, other, SystemKind.Socket, out first, out second);

    private static long Take(long result, SafeFileHandle handle, SystemKind kind, out HostDescriptor? made)
    {
        made = result < 0 ? null : new KernelDescriptor(handle, kind);
        return result;
    }

    private static long TakePair(long result, SafeFileHandle one, SafeFileHandle other, SystemKind kind, out HostDescriptor? first, out HostDescriptor? second)
    {
        (first, second) = result < 0 ? (null, null) : (new KernelDescriptor(one, kind), new KernelDescriptor(other, kind));
        return result;
    }

    public override long Poll(Span<HostKernel.PollEntry> entries, ReadOnlySpan<HostDescriptor?> descriptors, TimeSpan? time)
    {
        // (one that another thread has closed since the program named it is told as such, and the others are asked for)
        const int Closed = -1;
        int held = 0, closed = 0;
        try
        {
            for (; held < entries.Length; held++)
            {
                if (descriptors[held] is KernelDescriptor descriptor)
                {
                    entries[held].Descriptor = descriptor.TryHold() ? (int)descriptor.Handle.DangerousGetHandle() : Closed;
                    closed += entries[held].Descriptor == Closed ? 1 : 0;
                }
            }

            long result = HostKernel.Poll(entries, closed > 0 ? TimeSpan.Zero : time);
            for (int i = 0; closed > 0 && result >= 0 && i < entries.Length; i++)
            {
                if (entries[i].Descriptor == Closed)
                {
                    entries[i].Found = HostKernel.PollInvalid;
                    result++;
                }
            }

            return result;
        }
        finally
        {
            for (int i = 0; i < held; i++)
            {
                if (descriptors[i] is KernelDescriptor descriptor && entries[i].Descriptor != Closed)
                {
                    descriptor.Handle.DangerousRelease();
                }
            }
        }
    }

    private sealed unsafe class KernelDescriptor(SafeFileHandle handle, SystemKind kind, bool isOfTheDay = false) : HostDescriptor(kind)
    {
        // EPOLL_CTL_ADD, EPOLL_CTL_DEL
        private const int Watches = 1, NoLongerWatches = 2;

        public SafeFileHandle Handle { get; } = handle;
        public override SafeHandle SystemHandle => Handle;

        /// <summary>How many descriptors of the program's are of the same, all of which have this, or null where there was never another.</summary>
        private StrongBox<int>? _count;

        /// <summary>The epolls that watch this one, by its number.</summary>
        private List<KernelDescriptor>? _epolls;

        /// <summary>Closes the system's descriptor, which no epoll watches any more if it was the last one of the same.</summary>
        /// <remarks>
        /// An epoll of Linux's leaves off by itself when nobody has what it watches. But whoever starts a process has it have a copy of
        /// all descriptors until that runs its program, which may be the application or another program in it. The epoll
        /// would tell the program of what it has closed, by a pointer to what it has freed.
        /// </remarks>
        public override void Close()
        {
            if (Handle.IsClosed)
            {
                return;
            }

            if ((_count is null || Interlocked.Decrement(ref _count.Value) == 0) && _epolls is { } epolls)
            {
                foreach (var epoll in epolls)
                {
                    epoll.Forget(Handle);
                }
            }

            Handle.Dispose();
        }

        private void Forget(SafeFileHandle watched)
        {
            // (another thread may have closed this one)
            if (TryHold())
            {
                _ = HostKernel.ChangeEpoll(Handle, NoLongerWatches, (int)watched.DangerousGetHandle(), 0, 0);
                Handle.DangerousRelease();
            }
        }

        /// <summary>Keeps the system's descriptor from being closed (<see cref="SafeHandle.DangerousAddRef"/>): false where it is by now.</summary>
        public bool TryHold()
        {
            bool isHeld = false;
            try
            {
                Handle.DangerousAddRef(ref isHeld);
            }
            catch (ObjectDisposedException)
            {
            }

            return isHeld;
        }

        public override long Duplicate(out HostDescriptor another)
        {
            long result = HostKernel.Duplicate(Handle, out var made);
            var descriptor = new KernelDescriptor(made, Kind, isOfTheDay);
            if (result >= 0)
            {
                descriptor._count = _count ??= new(1);
                Interlocked.Increment(ref _count.Value);
            }

            another = descriptor;
            return result;
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) => HostKernel.Read(Handle, buffers);

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            if (Kind != SystemKind.Socket)
            {
                return HostKernel.Write(Handle, buffers);
            }

            fixed (HostKernel.Buffer* first = buffers)
            {
                var message = new HostKernel.Message { Buffers = first, BufferCount = (nuint)buffers.Length };
                return HostKernel.Send(Handle, ref message, 0);
            }
        }

        public override long GetFlags() => HostKernel.GetFlags(Handle);

        public override long SetNonBlocking(bool nonBlocking) => HostKernel.SetNonBlocking(Handle, nonBlocking);

        public override long Control(uint request, void* argument) => HostKernel.Control(Handle, request, argument);

        public override long GetStatus(out HostKernel.FileStatus status)
        {
            if (HostKernel.HasStatus)
            {
                return HostKernel.GetStatus(Handle, out status);
            }

            status = StatusOf(Kind, Handle.DangerousGetHandle());
            return 0;
        }

        public override long Bind(ReadOnlySpan<byte> address) => HostKernel.Bind(Handle, address);

        public override long Listen(int backlog) => HostKernel.Listen(Handle, backlog);

        public override long Accept(Span<byte> address, out int length, bool nonBlocking, out HostDescriptor? accepted) =>
            Take(HostKernel.Accept(Handle, address, out length, nonBlocking, out var made), made, SystemKind.Socket, out accepted);

        public override long Connect(ReadOnlySpan<byte> address) => HostKernel.Connect(Handle, address);

        public override long Shutdown(int how) => HostKernel.Shutdown(Handle, how);

        public override long GetName(bool ofPeer, Span<byte> address, out int length) => HostKernel.GetName(Handle, ofPeer, address, out length);

        public override long Send(ref HostKernel.Message message, int flags) => HostKernel.Send(Handle, ref message, flags);

        public override long Receive(ref HostKernel.Message message, int flags) => HostKernel.Receive(Handle, ref message, flags);

        public override long GetOption(int level, int name, void* value, ref int length) => HostKernel.GetOption(Handle, level, name, value, ref length);

        public override long SetOption(int level, int name, void* value, int length) => HostKernel.SetOption(Handle, level, name, value, length);

        public override long ChangeWatched(int operation, object key, HostDescriptor? watched, int standard, uint events, long data)
        {
            if (watched is not KernelDescriptor { Handle: var handle } descriptor)
            {
                return HostKernel.ChangeEpoll(Handle, operation, standard, events, data);
            }

            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                long result = HostKernel.ChangeEpoll(Handle, operation, (int)handle.DangerousGetHandle(), events, data);
                if (result >= 0 && operation == Watches)
                {
                    // (a program may make an epoll for each wait, and only close it)
                    descriptor._epolls ??= [];
                    descriptor._epolls.RemoveAll(static epoll => epoll.Handle.IsClosed);
                    descriptor._epolls.Add(this);
                }
                else if (result >= 0 && operation == NoLongerWatches)
                {
                    descriptor._epolls?.Remove(this);
                }

                return result;
            }
            finally
            {
                if (added)
                {
                    handle.DangerousRelease();
                }
            }
        }

        public override long WaitForEvents(byte* events, int maximum, int milliseconds) => HostKernel.WaitForEpoll(Handle, events, maximum, milliseconds);

        public override bool IsOfTheDay => isOfTheDay;

        public override long SetTimer(HostTimerSetting setting, out HostTimerSetting before) => HostKernel.SetTimer(Handle, isOfTheDay, setting, out before);

        public override long GetTimer(out HostTimerSetting setting) => HostKernel.GetTimer(Handle, out setting);

        public override long WatchFile(string path, uint events) => HostKernel.WatchFile(Handle, path, events);

        public override long NoLongerWatchFile(int watch) => HostKernel.NoLongerWatchFile(Handle, watch);
    }
}
