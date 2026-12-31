using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What needs no system, a counter, a pipe, and the two sockets of a socketpair; and a pipe and a terminal of the system's.
internal sealed unsafe partial class EmulatedDescriptors
{
    /// <summary>
    /// Bytes that one end has written and the other has not read, first come first served. It has memory only as long as there are
    /// some: many connections have nothing under way most of the time.
    /// </summary>
    /// <param name="capacity">How many there should be at most.</param>
    private sealed class ByteQueue(int capacity)
    {
        private byte[] _bytes = [];
        private int _start;

        public int Count { get; private set; }

        /// <summary>For how many more there is room, which is less than none where more was written all the same.</summary>
        public int Room => capacity - Count;

        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (Count + bytes.Length > _bytes.Length)
            {
                byte[] smaller = _bytes;
                byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(Math.Min(smaller.Length * 2, capacity), Math.Max(Count + bytes.Length, 1024)));
                Peek(larger.AsSpan(0, Count), 0);
                (_bytes, _start) = (larger, 0);
                ArrayPool<byte>.Shared.Return(smaller);
            }

            int end = (_start + Count) % Math.Max(_bytes.Length, 1), first = Math.Min(bytes.Length, _bytes.Length - end);
            bytes[..first].CopyTo(_bytes.AsSpan(end));
            bytes[first..].CopyTo(_bytes);
            Count += bytes.Length;
        }

        /// <summary>Copies bytes from some place on, and leaves them there.</summary>
        public void Peek(Span<byte> to, int from)
        {
            if (to.IsEmpty)
            {
                return;
            }

            int start = (_start + from) % _bytes.Length, first = Math.Min(to.Length, _bytes.Length - start);
            _bytes.AsSpan(start, first).CopyTo(to);
            _bytes.AsSpan(0, to.Length - first).CopyTo(to[first..]);
        }

        public void Skip(int count)
        {
            Count -= count;
            if (Count > 0)
            {
                _start = (_start + count) % _bytes.Length;
                return;
            }

            byte[] empty = _bytes;
            (_bytes, _start) = ([], 0);
            ArrayPool<byte>.Shared.Return(empty);
        }

        /// <summary>Writes the first <paramref name="count"/> bytes of some buffers.</summary>
        public void Write(ReadOnlySpan<HostKernel.Buffer> buffers, long count)
        {
            foreach (ref readonly var buffer in buffers)
            {
                int size = (int)Math.Min((long)buffer.Length, count);
                Write(new ReadOnlySpan<byte>(buffer.Start, size));
                count -= size;
            }
        }

        /// <summary>Copies the first <paramref name="count"/> bytes to some buffers.</summary>
        public void Peek(ReadOnlySpan<HostKernel.Buffer> buffers, long count)
        {
            int from = 0;
            foreach (ref readonly var buffer in buffers)
            {
                int size = (int)Math.Min((long)buffer.Length, count - from);
                Peek(new Span<byte>(buffer.Start, size), from);
                from += size;
            }
        }
    }

    // ---- A counter ----

    private sealed class Counter(EmulatedDescriptors owner, ulong value, bool isSemaphore) : OpenFile(owner, SystemKind.Counter)
    {
        /// <summary>The largest that a program can make it.</summary>
        private const ulong Maximum = ulong.MaxValue - 1;

        private ulong _value = value;

        public override short Look() => (short)((_value > 0 ? HostKernel.PollInput : 0) | (_value < Maximum ? HostKernel.PollOutput : 0));

        public override short Expand(short found) => found;

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            if (SizeOf(buffers) < sizeof(ulong))
            {
                return -(long)LinuxErrno.Invalid;
            }

            while (true)
            {
                lock (Lock)
                {
                    if (_value > 0)
                    {
                        ulong taken = isSemaphore ? 1 : _value;
                        _value -= taken;
                        Changed(HostKernel.PollOutput);
                        var bytes = new ByteQueue(sizeof(ulong));
                        bytes.Write(BitConverter.GetBytes(taken));
                        bytes.Peek(buffers, sizeof(ulong));
                        return sizeof(ulong);
                    }

                    if (IsNonBlocking)
                    {
                        return -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, null);
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            if (SizeOf(buffers) < sizeof(ulong))
            {
                return -(long)LinuxErrno.Invalid;
            }

            Span<byte> bytes = stackalloc byte[sizeof(ulong)];
            var queue = new ByteQueue(sizeof(ulong));
            queue.Write(buffers, sizeof(ulong));
            queue.Peek(bytes, 0);
            ulong added = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            if (added > Maximum)
            {
                return -(long)LinuxErrno.Invalid;
            }

            while (true)
            {
                lock (Lock)
                {
                    if (added <= Maximum - _value)
                    {
                        _value += added;
                        Changed(HostKernel.PollInput);
                        return sizeof(ulong);
                    }

                    if (IsNonBlocking)
                    {
                        return -(long)LinuxErrno.Again;
                    }
                }

                // (there may be room for some, and not for this until somebody reads)
                var errno = Owner.WaitFor(this, HostKernel.PollOutput, null, () => added <= Maximum - _value);
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }
    }

    // ---- A pipe ----

    private sealed class Pipe
    {
        public const int Capacity = 1 << 16;

        /// <summary>The most bytes that come together, whoever else writes (<c>PIPE_BUF</c>).</summary>
        public const int Together = 4096;

        public ByteQueue Bytes { get; } = new(Capacity);

        /// <summary>The ends, until each is closed.</summary>
        public PipeEnd? Reader { get; set; }
        public PipeEnd? Writer { get; set; }
    }

    private sealed class PipeEnd(EmulatedDescriptors owner, Pipe pipe, bool writes) : OpenFile(owner, SystemKind.Pipe)
    {
        protected override int AccessMode => writes ? 1 : 0;

        public override short Look() => (short)(writes
            ? (pipe.Bytes.Room >= Pipe.Together ? HostKernel.PollOutput : 0) | (pipe.Reader is null ? HostKernel.PollError : 0)
            : (pipe.Bytes.Count > 0 ? HostKernel.PollInput : 0) | (pipe.Writer is null ? HostKernel.PollHangUp : 0));

        protected override void End()
        {
            if (writes)
            {
                pipe.Writer = null;
                pipe.Reader?.Changed(HostKernel.PollHangUp);
            }
            else
            {
                pipe.Reader = null;
                pipe.Writer?.Changed(HostKernel.PollError);
            }
        }

        public override long Control(uint request, void* argument)
        {
            const uint Readable = 0x541b;
            if (request != Readable)
            {
                return base.Control(request, argument);
            }

            lock (Lock)
            {
                *(int*)argument = pipe.Bytes.Count;
                return 0;
            }
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            long size = SizeOf(buffers);
            if (writes || size == 0)
            {
                return writes ? -(long)LinuxErrno.BadDescriptor : 0;
            }

            while (true)
            {
                lock (Lock)
                {
                    if (pipe.Bytes.Count > 0)
                    {
                        int count = (int)Math.Min(size, pipe.Bytes.Count);
                        pipe.Bytes.Peek(buffers, count);
                        pipe.Bytes.Skip(count);
                        pipe.Writer?.Changed(HostKernel.PollOutput);
                        return count;
                    }

                    if (pipe.Writer is null)
                    {
                        return 0;
                    }

                    if (IsNonBlocking)
                    {
                        return -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, null);
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            long size = SizeOf(buffers), written = 0;
            if (!writes || size == 0)
            {
                return writes ? 0 : -(long)LinuxErrno.BadDescriptor;
            }

            Span<HostKernel.Buffer> rest = buffers.ToArray();
            while (true)
            {
                lock (Lock)
                {
                    if (pipe.Reader is not { } reader)
                    {
                        return written > 0 ? written : -(long)LinuxErrno.BrokenPipe;
                    }

                    int count = (int)Math.Min(size - written, pipe.Bytes.Room);
                    if (count > 0 && (size > Pipe.Together || count == size))
                    {
                        pipe.Bytes.Write(rest, count);
                        rest = Skip(rest, count);
                        written += count;
                        reader.Changed(HostKernel.PollInput);
                        if (written == size)
                        {
                            return written;
                        }
                    }

                    if (IsNonBlocking)
                    {
                        return written > 0 ? written : -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollOutput, null);
                if (errno != LinuxErrno.None)
                {
                    return written > 0 ? written : -(long)errno;
                }
            }
        }
    }

    /// <summary>
    /// An end of a pipe that is the system's. A program that is started may have it as well, and what it reads and
    /// writes nobody tells here: so all is the system's to know, also whether it waits.
    /// </summary>
    private sealed class SystemPipeEnd(EmulatedDescriptors owner, SafeFileHandle handle, bool writes) : OpenFile(owner, SystemKind.Pipe)
    {
        private bool _isShared;

        protected override int AccessMode => writes ? 1 : 0;
        public override int SystemNumber => (int)handle.DangerousGetHandle();
        public override bool IsUsedHereAlone => !_isShared;

        public override SafeHandle SystemHandle
        {
            get
            {
                _isShared = true;
                return handle;
            }
        }

        public override short Look() => 0;

        public override short Find(short found)
        {
            bool isOver = (found & Always) != 0;
            if (writes)
            {
                return (short)((found & HostKernel.PollOutput) | (isOver ? HostKernel.PollOutput | HostKernel.PollError : 0));
            }

            // (macOS says that there is something to read when nothing comes any more)
            return !isOver ? (short)(found & HostKernel.PollInput)
                : HostKernel.CountOf(handle, out int count) == 0 && count > 0 ? (short)(HostKernel.PollInput | HostKernel.PollHangUp)
                : HostKernel.PollHangUp;
        }

        protected override void Release() => handle.Dispose();

        public override long GetFlags()
        {
            long result = HostKernel.GetFileFlags(handle, out _, out bool nonBlocking);
            return result < 0 ? result : (uint)AccessMode | (nonBlocking ? (uint)NonBlocking : 0);
        }

        public override long SetNonBlocking(bool nonBlocking) => HostKernel.SetFileFlags(handle, append: false, nonBlocking);

        public override long Control(uint request, void* argument)
        {
            const uint Readable = 0x541b;
            return request == Readable ? HostKernel.CountOf(handle, out *(int*)argument) : base.Control(request, argument);
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) => HasUsed(HostKernel.PollInput, HostKernel.ReadFile(handle, buffers));

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) => HasUsed(HostKernel.PollOutput, HostKernel.WriteFile(handle, buffers, append: false));
    }

    // ---- Terminals ----

    public override HostDescriptor TakeTerminal(SafeFileHandle terminal) => new Terminal(this, HostKernel.OpenToWaitFor(terminal));

    /// <summary>A terminal, which is the system's and which others use too.</summary>
    private sealed class Terminal(EmulatedDescriptors owner, SafeFileHandle handle) : OpenFile(owner, SystemKind.Terminal)
    {
        private readonly bool _isOnlyLookedAt = HostKernel.IsNotWaitedFor((int)handle.DangerousGetHandle());

        public override SafeHandle SystemHandle => handle;
        public override int SystemNumber => _isOnlyLookedAt ? -1 : (int)handle.DangerousGetHandle();
        public override bool TellsWhenAsked => _isOnlyLookedAt;
        public override bool IsUsedHereAlone => false;

        public override short Look() => LookAtTerminal(handle);

        protected override void Release() => handle.Dispose();

        public override long GetFlags()
        {
            long result = HostKernel.GetFileFlags(handle, out _, out bool nonBlocking);
            return result < 0 ? result : (HostKernel.GetAccess(handle) switch { FileAccess.Read => 0, FileAccess.Write => 1, _ => 2 }) | (nonBlocking ? NonBlocking : 0);
        }

        public override long SetNonBlocking(bool nonBlocking) => HostKernel.SetFileFlags(handle, append: false, nonBlocking);

        public override long GetStatus(out HostKernel.FileStatus status) => HostKernel.GetStatus(handle, out status);

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) => HasUsed(HostKernel.PollInput, HostKernel.ReadFile(handle, buffers));

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) => HasUsed(HostKernel.PollOutput, HostKernel.WriteFile(handle, buffers, append: false));
    }

    // ---- socketpair ----

    public override long OpenSocketPair(int family, int type, int protocol, out HostDescriptor? first, out HostDescriptor? second)
    {
        (first, second) = (null, null);
        var errno = CheckKind(family, type, protocol, out int kind);
        if (errno != LinuxErrno.None || family != SystemSockets.FamilyUnix)
        {
            return -(long)(errno != LinuxErrno.None ? errno : LinuxErrno.NotSupported);
        }

        bool nonBlocking = (type & NonBlocking) != 0;
        LocalSocket one = new(this, kind) { IsNonBlocking = nonBlocking }, other = new(this, kind) { IsNonBlocking = nonBlocking };
        (one.Peer, other.Peer) = (other, one);
        (first, second) = (one, other);
        return 0;
    }

    /// <summary>One of two sockets that are connected with each other from the beginning, and with nothing else.</summary>
    /// <param name="isOfNetwork">Whether the two are the ends of a connection of the internet, which differs in how it ends.</param>
    private class LocalSocket(EmulatedDescriptors owner, int type, bool isOfNetwork = false) : SocketFile(owner, SystemSockets.FamilyUnix, type, 0)
    {
        private readonly ByteQueue _bytes = new(UnixCapacity);

        /// <summary>How long each message is, where the bytes are of messages.</summary>
        private readonly Queue<int> _messages = [];

        private LinuxErrno _error;
        private bool _endedReading, _endedWriting, _wasReset;

        /// <summary>The other one, until it is closed.</summary>
        public LocalSocket? Peer { get; set; }

        /// <summary>Whether to close it is an error for the other one, and no end (<c>SO_LINGER</c> with no time).</summary>
        public bool EndsWithReset { get; set; }

        private bool HasMessages => Type != SystemSockets.Stream;

        /// <summary>Whether the two are of one connection, so that one knows of the other's end.</summary>
        private bool IsConnection => Type != SystemSockets.Datagram;

        private bool HasInput => HasMessages ? _messages.Count > 0 : _bytes.Count > 0;

        /// <summary>Whether there is room for what the other one sends: for a message as large as may be, if it is for a small one.</summary>
        private bool HasRoom => _bytes.Room >= UnixCapacity / 2 && _messages.Count < 512;

        public override short Look()
        {
            // (who is told that a connection hangs may not read what is there yet: TCP says so when both sides have ended)
            bool isOver = _endedReading || (IsConnection && Peer is null);
            return (short)((HasInput || isOver ? HostKernel.PollInput : 0)
                | (Peer is null || _endedWriting || Peer.HasRoom ? HostKernel.PollOutput : 0)
                | (isOver ? SystemSockets.PollEnd : 0)
                | ((isOver && _endedWriting) || (IsConnection && Peer is null && (!isOfNetwork || _wasReset)) ? HostKernel.PollHangUp : 0)
                | (_error != LinuxErrno.None ? HostKernel.PollError : 0));
        }

        protected override void End()
        {
            if (Peer is not { } peer)
            {
                return;
            }

            peer.Peer = null;
            if (IsConnection && (HasInput || EndsWithReset))
            {
                // (what was not read is lost, which who sent it is told)
                (peer._error, peer._wasReset) = (LinuxErrno.ConnectionReset, true);
            }

            peer.Changed(All);
        }

        public override LinuxErrno TakeError()
        {
            var error = _error;
            _error = LinuxErrno.None;
            return error;
        }

        public override long Control(uint request, void* argument)
        {
            const uint Readable = 0x541b, NotYetRead = 0x5411;
            lock (Lock)
            {
                switch (request)
                {
                    case Readable:
                        *(int*)argument = !HasMessages ? _bytes.Count : _messages.TryPeek(out int first) ? first : 0;
                        return 0;
                    case NotYetRead:
                        *(int*)argument = Peer?._bytes.Count ?? 0;
                        return 0;
                    default:
                        return base.Control(request, argument);
                }
            }
        }

        // (neither has a name, and Linux says no more of it than the family)

        public override long GetName(bool ofPeer, Span<byte> address, out int length)
        {
            lock (Lock)
            {
                length = 0;
                return ofPeer && Peer is null ? -(long)LinuxErrno.NotConnected : GiveNone(address, out length);
            }
        }

        public override long Bind(ReadOnlySpan<byte> address) => -(long)LinuxErrno.Invalid;

        public override long Listen(int backlog) => -(long)(HasMessages && !IsConnection ? LinuxErrno.NotSupported : LinuxErrno.Invalid);

        public override long Connect(ReadOnlySpan<byte> address) => -(long)LinuxErrno.IsConnected;

        public override long Shutdown(int how)
        {
            const int Reading = 0, Writing = 1, Both = 2;
            if (how is < Reading or > Both)
            {
                return -(long)LinuxErrno.Invalid;
            }

            lock (Lock)
            {
                _endedReading |= how != Writing;
                _endedWriting |= how != Reading;
                Changed(All);
                if (IsConnection && Peer is { } peer)
                {
                    // (over a network the other side is not told that nobody reads)
                    peer._endedWriting |= how != Writing && !isOfNetwork;
                    peer._endedReading |= how != Reading;
                    peer.Changed(All);
                }

                return 0;
            }
        }

        public override long Send(ref HostKernel.Message message, int flags)
        {
            var buffers = BuffersOf(in message);
            long size = SizeOf(buffers), sent = 0;
            if ((flags & SystemSockets.OutOfBand) != 0)
            {
                return -(long)LinuxErrno.NotSupported;
            }

            if (message.ControlLength > 0 || (message.Name is not null && Type == SystemSockets.Datagram))
            {
                return -(long)LinuxErrno.Invalid;
            }

            if (message.Name is not null && !HasMessages)
            {
                return -(long)LinuxErrno.IsConnected;
            }

            if (HasMessages && size > UnixCapacity)
            {
                return -(long)LinuxErrno.MessageTooLong;
            }

            var deadline = new Deadline(SendTime);
            Span<HostKernel.Buffer> rest = buffers.ToArray();
            while (true)
            {
                lock (Lock)
                {
                    if (_endedWriting || Peer is null)
                    {
                        if (sent > 0)
                        {
                            // (what is wrong is told to the next call)
                            return sent;
                        }

                        // (who sends messages is told once that nobody is there any more)
                        bool wasRefused = _wasRefused;
                        _wasRefused = true;
                        return -(long)(isOfNetwork && _error != LinuxErrno.None ? TakeError()
                            : _endedWriting || IsConnection ? LinuxErrno.BrokenPipe : wasRefused ? LinuxErrno.NotConnected : LinuxErrno.ConnectionRefused);
                    }

                    if (HasMessages && Peer!.HasRoom)
                    {
                        Peer._bytes.Write(buffers, size);
                        Peer._messages.Enqueue((int)size);
                        Peer.Changed(HostKernel.PollInput);
                        return size;
                    }

                    int count = HasMessages ? 0 : (int)Math.Min(size - sent, Peer!._bytes.Room);
                    if (count > 0)
                    {
                        Peer!._bytes.Write(rest, count);
                        rest = Skip(rest, count);
                        sent += count;
                        Peer.Changed(HostKernel.PollInput);
                    }

                    if (!HasMessages && sent == size)
                    {
                        return sent;
                    }

                    if (IsNonBlocking || (flags & SystemSockets.DoNotWait) != 0)
                    {
                        return sent > 0 ? sent : -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollOutput, deadline.Left);
                if (errno != LinuxErrno.None)
                {
                    return sent > 0 ? sent : -(long)errno;
                }
            }
        }

        private bool _wasRefused;

        public override long Receive(ref HostKernel.Message message, int flags)
        {
            var buffers = BuffersOf(in message);
            long size = SizeOf(buffers), received = 0;
            message.NameLength = 0;
            message.ControlLength = 0;
            message.Flags = 0;
            if ((flags & (SystemSockets.OutOfBand | SystemSockets.ErrorQueue)) != 0)
            {
                return -(long)((flags & SystemSockets.OutOfBand) != 0 ? LinuxErrno.NotSupported : LinuxErrno.Again);
            }

            var deadline = new Deadline(ReceiveTime);
            bool peeks = (flags & SystemSockets.Peek) != 0, waitsForAll = (flags & SystemSockets.WaitForAll) != 0 && !peeks;
            Span<HostKernel.Buffer> rest = buffers.ToArray();
            while (true)
            {
                lock (Lock)
                {
                    if (HasMessages && _messages.TryPeek(out int length))
                    {
                        long count = Math.Min(length, size);
                        _bytes.Peek(buffers, count);
                        if (!peeks)
                        {
                            _messages.Dequeue();
                            _bytes.Skip(length);
                            Peer?.Changed(HostKernel.PollOutput);
                        }

                        message.Flags = count < length ? SystemSockets.Truncated : 0;
                        return (flags & SystemSockets.Truncated) != 0 ? length : count;
                    }

                    if (!HasMessages && _bytes.Count > 0)
                    {
                        int count = (int)Math.Min(size - received, _bytes.Count);
                        _bytes.Peek(rest, count);
                        if (!peeks)
                        {
                            // (over a network the other side hears of room only if there was too little)
                            bool hadRoom = isOfNetwork && HasRoom;
                            _bytes.Skip(count);
                            if (!hadRoom && HasRoom)
                            {
                                Peer?.Changed(HostKernel.PollOutput);
                            }
                        }

                        rest = Skip(rest, count);
                        received += count;
                        if (!waitsForAll || received == size)
                        {
                            return received;
                        }
                    }

                    if (received > 0 && (_error != LinuxErrno.None || _endedReading || Peer is null))
                    {
                        return received;
                    }

                    var error = TakeError();
                    if (error != LinuxErrno.None)
                    {
                        return -(long)error;
                    }

                    if (_endedReading || (IsConnection && Peer is null) || (!HasMessages && size == 0))
                    {
                        return 0;
                    }

                    if (IsNonBlocking || (flags & SystemSockets.DoNotWait) != 0)
                    {
                        return received > 0 ? received : -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, deadline.Left);
                if (errno != LinuxErrno.None)
                {
                    return received > 0 ? received : -(long)errno;
                }
            }
        }
    }
}
