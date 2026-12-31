using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// The sockets that are the system's, which never wait themselves.
internal sealed unsafe partial class EmulatedDescriptors
{
    private const short All = HostKernel.PollInput | HostKernel.PollPriority | HostKernel.PollOutput | HostKernel.PollError
        | HostKernel.PollHangUp | SystemSockets.PollEnd;

    /// <summary>How many bytes are on their way between two sockets of this machine's, as Linux has it.</summary>
    private const int UnixCapacity = 212992;

    /// <summary>What is wrong with a kind of socket, as far as that does not need the system.</summary>
    /// <param name="type">The type, with the flags that are given with it.</param>
    private static LinuxErrno CheckKind(int family, int type, int protocol, out int kind)
    {
        const int KindMask = 0xf, CloseOnExecute = 0x80000, LargestKind = 10, Raw = 3;
        const int ProtocolTcp = 6;
        kind = type & KindMask;
        if ((type & ~(KindMask | NonBlocking | CloseOnExecute)) != 0 || kind > LargestKind)
        {
            return LinuxErrno.Invalid;
        }

        switch (family)
        {
            case SystemSockets.FamilyUnix:
                // (a raw one is one of messages there)
                kind = kind == Raw ? SystemSockets.Datagram : kind;
                return protocol is not (0 or SystemSockets.FamilyUnix) ? LinuxErrno.ProtocolNotSupported
                    : kind is SystemSockets.Stream or SystemSockets.Datagram or SystemSockets.Records ? LinuxErrno.None : LinuxErrno.SocketTypeNotSupported;

            case SystemSockets.FamilyInternet or SystemSockets.FamilyInternet6:
                return kind is not (SystemSockets.Stream or SystemSockets.Datagram or Raw) ? LinuxErrno.SocketTypeNotSupported
                    : (kind, protocol) is (SystemSockets.Stream, not (0 or ProtocolTcp)) or (SystemSockets.Datagram, ProtocolTcp) ? LinuxErrno.ProtocolNotSupported
                    : LinuxErrno.None;

            default:
                return LinuxErrno.FamilyNotSupported;
        }
    }

    public override long OpenSocket(int family, int type, int protocol, out HostDescriptor? socket)
    {
        socket = null;
        var errno = CheckKind(family, type, protocol, out int kind);
        if (errno != LinuxErrno.None)
        {
            return -(long)errno;
        }

        bool nonBlocking = (type & NonBlocking) != 0;
        if (_network is { } network && family != SystemSockets.FamilyUnix)
        {
            if (kind == SystemSockets.Stream)
            {
                socket = new NetworkSocket(this, network, family, protocol) { IsNonBlocking = nonBlocking };
                return 0;
            }

            if (RefuseSystem is { } refuse)
            {
                socket = kind == SystemSockets.Datagram ? new SilentSocket(this, refuse, family, protocol) { IsNonBlocking = nonBlocking } : null;
                return socket is null ? refuse() : 0;
            }
        }

        long result = OpenSystemSocket(family, kind, protocol, out var made);
        socket = made;
        made?.IsNonBlocking = nonBlocking;
        return result;
    }

    private long OpenSystemSocket(int family, int kind, int protocol, out SystemSocket? socket)
    {
        socket = null;
        if (sockets is null || kind == SystemSockets.Records)
        {
            return -(long)(sockets is null ? LinuxErrno.FamilyNotSupported : LinuxErrno.SocketTypeNotSupported);
        }

        // (the system knows no protocol for the sockets of files)
        long result = sockets.Open(family, kind, family == SystemSockets.FamilyUnix ? 0 : protocol, out var made);
        if (result >= 0)
        {
            socket = new SystemSocket(this, sockets, made, family, kind, protocol);
        }

        return result;
    }

    /// <summary>A socket: what it is, and those of its options that nobody but who uses it here knows.</summary>
    private abstract class SocketFile(EmulatedDescriptors owner, int family, int type, int protocol) : OpenFile(owner, SystemKind.Socket)
    {
        private const int SocketLevel = 1, OfType = 3, OfError = 4, ReceiveTimeout = 20, SendTimeout = 21, OfListening = 30, OfProtocol = 38, OfFamily = 39;

        /// <summary>What was set and changes nothing here, for who asks what it is.</summary>
        protected Dictionary<(int Level, int Name), byte[]> Remembered { get; init; } = [];

        protected int Family => family;
        protected int Type => type;
        protected int Protocol => protocol;

        /// <summary>How long a call waits at most, or null for one that waits as long as it takes.</summary>
        public TimeSpan? ReceiveTime { get; set; }
        public TimeSpan? SendTime { get; set; }

        protected virtual bool IsListening => false;

        /// <summary>Why the socket is broken, which is told once.</summary>
        public abstract LinuxErrno TakeError();

        public override short Expand(short found) =>
            (short)((ushort)base.Expand(found) | ((found & HostKernel.PollOutput) != 0 && (family == SystemSockets.FamilyUnix || type != SystemSockets.Stream) ? HostKernel.PollBandOutput : 0));

        /// <summary>What is wrong with an address that the program names, as far as its length and its family tell.</summary>
        protected LinuxErrno CheckAddress(ReadOnlySpan<byte> address)
        {
            // (an address of IPv6 may end before the interface that it is of)
            const int InternetSize = 16, LeastInternet6Size = 24;
            int least = family switch
            {
                SystemSockets.FamilyInternet => InternetSize,
                SystemSockets.FamilyInternet6 => LeastInternet6Size,
                _ => sizeof(ushort),
            };
            return address.Length < least ? LinuxErrno.Invalid
                : BinaryPrimitives.ReadUInt16LittleEndian(address) == family ? LinuxErrno.None
                : family == SystemSockets.FamilyUnix ? LinuxErrno.Invalid : LinuxErrno.FamilyNotSupported;
        }

        /// <summary>Writes the address of a socket that has none, which is its family.</summary>
        protected long GiveNone(Span<byte> address, out int length)
        {
            const int InternetSize = 16, Internet6Size = 28;
            length = family switch
            {
                SystemSockets.FamilyInternet => InternetSize,
                SystemSockets.FamilyInternet6 => Internet6Size,
                _ => sizeof(ushort),
            };
            address.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(address, (ushort)family);
            return 0;
        }

        /// <summary>
        /// Whether an option of a socket of files changes nothing on Linux either, or how fast it is at most: SO_DEBUG,
        /// _REUSEADDR, _DONTROUTE, _BROADCAST, _SNDBUF, _RCVBUF, _KEEPALIVE, _OOBINLINE, _PRIORITY, _LINGER and _REUSEPORT.
        /// </summary>
        private bool HasNoEffect(int level, int name) =>
            family == SystemSockets.FamilyUnix && level == SocketLevel && name is 1 or 2 or (>= 5 and <= 10) or 12 or 13 or 15;

        /// <summary>Asks the system for what is not known here.</summary>
        protected virtual long GetSystemOption(int level, int name, void* value, ref int length) => -(long)LinuxErrno.NoSuchOption;

        protected virtual long SetSystemOption(int level, int name, void* value, int length) => -(long)LinuxErrno.NoSuchOption;

        /// <summary>Whether one that the system does not have may be said to be set.</summary>
        protected virtual bool IsHint(int level, int name) => false;

        public override long GetOption(int level, int name, void* value, ref int length)
        {
            const int BufferSizes = 7, BufferSizeOfReceiving = 8;
            const int ProtocolTcp = 6, ProtocolUdp = 17;
            var room = new Span<byte>(value, length);
            if (level == SocketLevel)
            {
                switch (name)
                {
                    case OfType:
                        return GiveNumber(type, room, ref length);
                    case OfFamily:
                        return GiveNumber(family, room, ref length);
                    case OfProtocol:
                        return GiveNumber(
                            protocol != 0 || family == SystemSockets.FamilyUnix ? protocol : type == SystemSockets.Stream ? ProtocolTcp : ProtocolUdp, room, ref length);
                    case OfListening:
                        return GiveNumber(IsListening ? 1 : 0, room, ref length);
                    case OfError:
                        lock (Lock)
                        {
                            return GiveNumber((int)TakeError(), room, ref length);
                        }

                    case ReceiveTimeout or SendTimeout:
                        long ticks = ((name == ReceiveTimeout ? ReceiveTime : SendTime) ?? TimeSpan.Zero).Ticks;
                        ReadOnlySpan<long> time = [ticks / TimeSpan.TicksPerSecond, ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond];
                        return Give(MemoryMarshal.AsBytes(time), room, ref length);
                }
            }

            lock (Lock)
            {
                if (Remembered.TryGetValue((level, name), out byte[]? remembered))
                {
                    return Give(remembered, room, ref length);
                }
            }

            if (HasNoEffect(level, name))
            {
                return GiveNumber(name is BufferSizes or BufferSizeOfReceiving ? UnixCapacity : 0, room, ref length);
            }

            long result = GetSystemOption(level, name, value, ref length);
            return result == -(long)LinuxErrno.NoSuchOption && IsHint(level, name) ? GiveNumber(0, room, ref length) : result;

            static long Give(ReadOnlySpan<byte> bytes, Span<byte> room, ref int length)
            {
                length = Math.Min(length, bytes.Length);
                bytes[..length].CopyTo(room);
                return 0;
            }
        }

        protected static long GiveNumber(int number, Span<byte> room, ref int length)
        {
            length = Math.Min(length, sizeof(int));
            MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in number))[..length].CopyTo(room);
            return 0;
        }

        public override long SetOption(int level, int name, void* value, int length)
        {
            var given = new ReadOnlySpan<byte>(value, length);
            if (level == SocketLevel && name is ReceiveTimeout or SendTimeout)
            {
                const int MicrosecondsPerSecond = 1_000_000, OutOfDomain = 33;
                if (length < 2 * sizeof(long))
                {
                    return -(long)LinuxErrno.Invalid;
                }

                long seconds = BinaryPrimitives.ReadInt64LittleEndian(given), microseconds = BinaryPrimitives.ReadInt64LittleEndian(given[sizeof(long)..]);
                if (microseconds is < 0 or >= MicrosecondsPerSecond)
                {
                    return -OutOfDomain;
                }

                // (none at all is one without an end, and one before now is over)
                TimeSpan? time = seconds < 0 ? TimeSpan.Zero : (seconds, microseconds) == (0, 0) || seconds > int.MaxValue ? null
                    : new TimeSpan(seconds * TimeSpan.TicksPerSecond + microseconds * TimeSpan.TicksPerMicrosecond);
                (ReceiveTime, SendTime) = name == ReceiveTimeout ? (time, SendTime) : (ReceiveTime, time);
                return 0;
            }

            if (level == SocketLevel && name is OfType or OfError or OfListening or OfProtocol or OfFamily)
            {
                return -(long)LinuxErrno.NoSuchOption;
            }

            bool isRemembered = HasNoEffect(level, name);
            long result = isRemembered ? 0 : SetSystemOption(level, name, value, length);
            if (result == -(long)LinuxErrno.NoSuchOption && IsHint(level, name))
            {
                (isRemembered, result) = (true, 0);
            }

            if (isRemembered)
            {
                if (length < sizeof(int))
                {
                    return -(long)LinuxErrno.Invalid;
                }

                lock (Lock)
                {
                    Remembered[(level, name)] = given[..Math.Min(length, 2 * sizeof(int))].ToArray();
                }
            }

            return result;
        }

        public override long Control(uint request, void* argument)
        {
            // (what is asked of an interface of the network, by a name or a number that Linux would give it)
            const uint FirstOfInterfaces = 0x8910, LastOfInterfaces = 0x8933;
            return request is >= FirstOfInterfaces and <= LastOfInterfaces ? -(long)LinuxErrno.NoDevice : base.Control(request, argument);
        }

        // What reads and writes a socket is a message without an address

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            fixed (HostKernel.Buffer* first = buffers)
            {
                var message = new HostKernel.Message { Buffers = first, BufferCount = (nuint)buffers.Length };
                return Receive(ref message, 0);
            }
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            fixed (HostKernel.Buffer* first = buffers)
            {
                var message = new HostKernel.Message { Buffers = first, BufferCount = (nuint)buffers.Length };
                return Send(ref message, 0);
            }
        }
    }

    /// <summary>What a connection of a socket has come to.</summary>
    private enum Connection
    {
        None,

        /// <summary>It is being made.</summary>
        Begun,

        /// <summary>It is there: a program that began it and asks again is told so once, and then that it is there already.</summary>
        MadeUntold,
        Made,

        /// <summary>It was not to be had, which the program may not know yet.</summary>
        Failed,
    }

    /// <summary>One of the system's sockets.</summary>
    private sealed class SystemSocket(EmulatedDescriptors owner, SystemSockets sockets, SafeHandle handle, int family, int type, int protocol)
        : SocketFile(owner, family, type, protocol)
    {
        private bool _isListening, _isBound, _endedReading, _endedWriting;
        private Connection _connection;

        /// <summary>Why the connection is broken, until the program is told, and whether it was.</summary>
        private LinuxErrno _error;
        private bool _wasBroken;

        private bool IsStream => Type == SystemSockets.Stream;
        public bool IsConnected => _connection is Connection.Made or Connection.MadeUntold;
        public bool IsConnecting => _connection == Connection.Begun;

        protected override bool IsListening => _isListening;

        protected override void Release() => handle.Dispose();

        // ---- Waiting ----

        // (one of a connection that is not begun is known, and has nothing that the systems agree on)
        public override int SystemNumber => IsStream && !_isListening && !IsConnected && _connection != Connection.Begun ? -1 : (int)handle.DangerousGetHandle();

        public override short Look() => (short)(HostKernel.PollOutput | HostKernel.PollHangUp
            | (_connection == Connection.Failed ? HostKernel.PollInput | SystemSockets.PollEnd : 0)
            | (_error != LinuxErrno.None ? HostKernel.PollError : 0));

        public override short Find(short found)
        {
            const int Known = HostKernel.PollInput | HostKernel.PollPriority | HostKernel.PollOutput | SystemSockets.PollEnd;
            if (IsStream && !_isListening && (found & Always) != 0)
            {
                found = sockets.GetEnd(handle, found, _endedWriting, out var error);
                Break(error);
                found |= error != LinuxErrno.None ? HostKernel.PollError : (short)0;
            }
            else
            {
                // (an error of one without a connection is what the next call says)
                found = (short)((found & Known) | ((found & HostKernel.PollError) != 0 ? HostKernel.PollInput : 0));
            }

            if (_connection == Connection.Begun && found != 0)
            {
                _connection = (found & HostKernel.PollError) != 0 ? Connection.Failed : Connection.MadeUntold;
            }

            if (_connection == Connection.Failed)
            {
                return Look();
            }

            int result = found & ~HostKernel.PollError;
            result |= _endedReading ? HostKernel.PollInput | SystemSockets.PollEnd : 0;
            result |= _endedWriting ? HostKernel.PollOutput : 0;
            result |= _endedWriting && (result & SystemSockets.PollEnd) != 0 ? HostKernel.PollHangUp : 0;
            result |= _error != LinuxErrno.None ? HostKernel.PollError : 0;
            return (short)result;
        }

        /// <summary>Remembers what the system says is wrong with the connection, which it may say again and again, and a program is told once.</summary>
        private void Break(LinuxErrno error)
        {
            if (error != LinuxErrno.None && !_wasBroken)
            {
                (_error, _wasBroken) = (error, true);
            }
        }

        public override LinuxErrno TakeError()
        {
            if (IsStream && SystemNumber is >= 0 and var number)
            {
                var entry = new HostKernel.PollEntry { Descriptor = number, Asked = HostKernel.PollInput | HostKernel.PollOutput };
                if (sockets.Poll(new Span<HostKernel.PollEntry>(ref entry), TimeSpan.Zero) > 0)
                {
                    Find(entry.Found);
                }
            }

            var error = _error;
            _error = LinuxErrno.None;
            return error;
        }

        // ---- Addresses and connections ----

        /// <summary>Has a socket have a name that the system chooses, which Linux gives where one is needed.</summary>
        private bool BindToAny()
        {
            Span<byte> address = stackalloc byte[SystemSockets.MaximumAddress];
            GiveNone(address, out int length);
            _isBound = _isBound || (Family != SystemSockets.FamilyUnix && sockets.Bind(handle, address[..length]) >= 0);
            return _isBound;
        }

        public override long Bind(ReadOnlySpan<byte> address)
        {
            var errno = CheckAddress(address);
            if (errno != LinuxErrno.None)
            {
                return -(long)errno;
            }

            long result = sockets.Bind(handle, address);
            _isBound |= result >= 0;
            return result;
        }

        public override long Listen(int backlog)
        {
            if (!IsStream || IsConnected)
            {
                return -(long)(IsStream ? LinuxErrno.Invalid : LinuxErrno.NotSupported);
            }

            if (!_isBound && !BindToAny())
            {
                return -(long)LinuxErrno.Invalid;
            }

            long result = sockets.Listen(handle, backlog);
            if (result >= 0)
            {
                lock (Lock)
                {
                    _isListening = true;
                    Changed(All);
                }
            }

            return result;
        }

        public override long Accept(Span<byte> address, out int length, bool nonBlocking, out HostDescriptor? accepted)
        {
            accepted = null;
            length = 0;
            var deadline = new Deadline(ReceiveTime);
            while (true)
            {
                if (!_isListening)
                {
                    return -(long)(IsStream ? LinuxErrno.Invalid : LinuxErrno.NotSupported);
                }

                long result = sockets.Accept(handle, address, out length, out var made);
                lock (Lock)
                {
                    HasUsed(HostKernel.PollInput);
                }

                if (result >= 0)
                {
                    accepted = new SystemSocket(Owner, sockets, made, Family, Type, Protocol) { IsNonBlocking = nonBlocking, _connection = Connection.Made, _isBound = true };
                    length = Named(address, length);
                    return 0;
                }

                if (result != -(long)LinuxErrno.Again || IsNonBlocking)
                {
                    return result;
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, deadline.Left);
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }

        /// <summary>How long an address is that the system gave, which has its family at least.</summary>
        private int Named(Span<byte> address, int length)
        {
            if (length < sizeof(ushort) || MemoryMarshal.Read<ushort>(address) == SystemSockets.FamilyUnspecified)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(address, (ushort)Family);
            }

            return Math.Max(length, sizeof(ushort));
        }

        public override long Connect(ReadOnlySpan<byte> address)
        {
            int family = address.Length < sizeof(ushort) ? -1 : BinaryPrimitives.ReadUInt16LittleEndian(address);
            if (family < 0)
            {
                return -(long)LinuxErrno.Invalid;
            }

            var errno = family == SystemSockets.FamilyUnspecified ? LinuxErrno.None : CheckAddress(address);
            long result;
            if (!IsStream)
            {
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }

                result = sockets.Connect(handle, address);
                if (family == SystemSockets.FamilyUnspecified)
                {
                    // (some systems call this an error, and it is done)
                    _connection = Connection.None;
                    return 0;
                }

                if (result >= 0)
                {
                    (_connection, _isBound) = (Connection.Made, true);
                }

                return result;
            }

            // Who asks while it is being made, or was, is told how it went
            bool wasBegun = _connection == Connection.Begun;
            if (IsConnected || _isListening)
            {
                lock (Lock)
                {
                    bool isTold = _connection == Connection.MadeUntold;
                    _connection = isTold ? Connection.Made : _connection;
                    return isTold ? 0 : -(long)LinuxErrno.IsConnected;
                }
            }

            if (!wasBegun)
            {
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }

                lock (Lock)
                {
                    if (_error != LinuxErrno.None)
                    {
                        return -(long)TakeError();
                    }

                    (_connection, _wasBroken) = (Connection.Begun, false);
                }

                result = sockets.Connect(handle, address);
                lock (Lock)
                {
                    _isBound |= result >= 0 || result == -(long)LinuxErrno.InProgress;
                    if (result != -(long)LinuxErrno.InProgress)
                    {
                        _connection = result >= 0 ? Connection.Made : Connection.None;
                    }

                    Changed(All);
                }

                // (a socket of files has nothing to wait for on Linux, and does not say that it does)
                if (result != -(long)LinuxErrno.InProgress || (IsNonBlocking && Family != SystemSockets.FamilyUnix))
                {
                    return result;
                }
            }

            errno = Owner.WaitFor(this, HostKernel.PollOutput, IsNonBlocking && wasBegun ? TimeSpan.Zero : SendTime);
            if (errno != LinuxErrno.None)
            {
                return -(long)(errno != LinuxErrno.Again ? errno : wasBegun && IsNonBlocking ? LinuxErrno.Already : LinuxErrno.InProgress);
            }

            lock (Lock)
            {
                // (another thread may have asked meanwhile and been told so: Linux tells it to each that waited)
                if (IsConnected)
                {
                    _connection = Connection.Made;
                    return 0;
                }

                var error = _error;
                (_connection, _error) = (Connection.None, LinuxErrno.None);
                return -(long)(error != LinuxErrno.None ? error : LinuxErrno.ConnectionAborted);
            }
        }

        public override long Shutdown(int how)
        {
            const int Reading = 0, Writing = 1, Both = 2;
            if (how is < Reading or > Both)
            {
                return -(long)LinuxErrno.Invalid;
            }

            if (_isListening)
            {
                if (how != Writing)
                {
                    // Nobody is taken from here on, and who waits for a connection does not get one
                    lock (Lock)
                    {
                        _isListening = false;
                        Changed(All);
                    }

                    // (Linux alone has the port be closed by this, and the others call it an error)
                    _ = sockets.Shutdown(handle, how);
                }

                return 0;
            }

            if (!IsConnected)
            {
                return -(long)LinuxErrno.NotConnected;
            }

            long result = sockets.Shutdown(handle, how);
            if (result >= 0)
            {
                lock (Lock)
                {
                    _endedReading |= how != Writing;
                    _endedWriting |= how != Reading;
                    Changed(All);
                }
            }

            return result;
        }

        public override long GetName(bool ofPeer, Span<byte> address, out int length)
        {
            length = 0;
            if (ofPeer && !IsConnected)
            {
                return -(long)LinuxErrno.NotConnected;
            }

            if (!ofPeer && !_isBound)
            {
                return GiveNone(address, out length);
            }

            long result = sockets.GetName(handle, ofPeer, address, out length);
            length = result < 0 ? 0 : Named(address, length);
            return ofPeer && result == -(long)LinuxErrno.Invalid ? -(long)LinuxErrno.NotConnected : result;
        }

        // ---- Options ----

        protected override long GetSystemOption(int level, int name, void* value, ref int length) => sockets.GetOption(handle, level, name, value, ref length);

        protected override long SetSystemOption(int level, int name, void* value, int length) => sockets.SetOption(handle, level, name, value, length);

        protected override bool IsHint(int level, int name) => sockets.IsHint(Type, level, name);

        public override long Control(uint request, void* argument)
        {
            const uint Readable = 0x541b, NotYetSent = 0x5411, AtMark = 0x8905;
            return request is Readable or NotYetSent or AtMark ? sockets.Control(handle, request, (int*)argument) : base.Control(request, argument);
        }

        // ---- Messages ----

        public override long Send(ref HostKernel.Message message, int flags)
        {
            if (message.ControlLength > 0)
            {
                // (what is beside a message says how it is to be sent, which would not be so)
                return -(long)LinuxErrno.Invalid;
            }

            bool waits = !IsNonBlocking && (flags & SystemSockets.DoNotWait) == 0;
            var deadline = new Deadline(SendTime);
            if (!IsStream)
            {
                return SendMessage(ref message, flags, waits, deadline);
            }

            long size = SizeOf(BuffersOf(in message)), sent = 0;
            Span<HostKernel.Buffer> rest = BuffersOf(in message).ToArray();
            while (true)
            {
                long result = -(long)LinuxErrno.Again;
                if (_connection != Connection.Begun)
                {
                    if (_endedWriting || !IsConnected)
                    {
                        return sent > 0 ? sent : -(long)(IsConnected || Family != SystemSockets.FamilyUnix ? LinuxErrno.BrokenPipe : LinuxErrno.NotConnected);
                    }

                    if (sent == size)
                    {
                        return sent;
                    }

                    fixed (HostKernel.Buffer* first = rest)
                    {
                        var part = new HostKernel.Message { Buffers = first, BufferCount = (nuint)rest.Length };
                        result = sockets.Send(handle, ref part, flags);
                    }
                }

                if (result >= 0)
                {
                    sent += result;
                    rest = Skip(rest, result);
                    if (sent == size)
                    {
                        return sent;
                    }
                }
                else if (result != -(long)LinuxErrno.Again)
                {
                    return sent > 0 ? sent : TellOfEnd((LinuxErrno)(-result), LinuxErrno.BrokenPipe);
                }

                lock (Lock)
                {
                    HasUsed(HostKernel.PollOutput);
                }

                if (!waits)
                {
                    return sent > 0 ? sent : result;
                }

                var errno = result >= 0 ? LinuxErrno.None : Owner.WaitFor(this, HostKernel.PollOutput, deadline.Left);
                if (errno != LinuxErrno.None)
                {
                    return sent > 0 ? sent : -(long)errno;
                }
            }
        }

        /// <summary>
        /// What a call answers when the system says that the connection is broken: why, if the program was not told, and else
        /// what Linux says from then on.
        /// </summary>
        private long TellOfEnd(LinuxErrno error, LinuxErrno then)
        {
            if (error is not (LinuxErrno.ConnectionReset or LinuxErrno.TimedOut or LinuxErrno.ConnectionAborted or LinuxErrno.BrokenPipe))
            {
                return -(long)error;
            }

            lock (Lock)
            {
                Break(error == LinuxErrno.BrokenPipe ? LinuxErrno.None : error);
                error = _error != LinuxErrno.None ? _error : then;
                _error = LinuxErrno.None;
                return -(long)error;
            }
        }

        private long SendMessage(ref HostKernel.Message message, int flags, bool waits, Deadline deadline)
        {
            if (_endedWriting)
            {
                return -(long)LinuxErrno.BrokenPipe;
            }

            if (message.NameLength > 0 && CheckAddress(new ReadOnlySpan<byte>(message.Name, message.NameLength)) is not LinuxErrno.None and var wrong)
            {
                return -(long)wrong;
            }

            while (true)
            {
                long result = sockets.Send(handle, ref message, flags);
                switch ((LinuxErrno)Math.Max(-result, 0))
                {
                    case LinuxErrno.None:
                        _isBound = true;
                        return result;
                    case LinuxErrno.NotConnected when Family != SystemSockets.FamilyUnix:
                        return -(long)LinuxErrno.DestinationNeeded;
                    case LinuxErrno.ConnectionReset:
                        return -(long)LinuxErrno.ConnectionRefused;

                    // (one of files whose receiver has no room says so on macOS, and can be written to all the same)
                    case LinuxErrno.NoBufferSpace when Family == SystemSockets.FamilyUnix && waits && deadline.Left != TimeSpan.Zero:
                        if (!SystemWait.GoesOn)
                        {
                            return -(long)LinuxErrno.Interrupted;
                        }

                        Thread.Sleep(1);
                        continue;
                    case LinuxErrno.NoBufferSpace when Family == SystemSockets.FamilyUnix:
                    case LinuxErrno.Again:
                        lock (Lock)
                        {
                            HasUsed(HostKernel.PollOutput);
                        }

                        break;
                    default:
                        return result;
                }

                var errno = waits ? Owner.WaitFor(this, HostKernel.PollOutput, deadline.Left) : LinuxErrno.Again;
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }

        public override long Receive(ref HostKernel.Message message, int flags)
        {
            message.ControlLength = 0;
            message.Flags = 0;
            if ((flags & SystemSockets.ErrorQueue) != 0)
            {
                // (there is none)
                return -(long)LinuxErrno.Again;
            }

            bool waits = !IsNonBlocking && (flags & SystemSockets.DoNotWait) == 0;
            var deadline = new Deadline(ReceiveTime);
            if (!IsStream)
            {
                return ReceiveMessage(ref message, flags, waits, deadline);
            }

            message.NameLength = 0;
            if (!IsConnected && _connection != Connection.Begun)
            {
                lock (Lock)
                {
                    var error = _error;
                    _error = LinuxErrno.None;
                    return -(long)(error != LinuxErrno.None ? error : Family == SystemSockets.FamilyUnix ? LinuxErrno.Invalid : LinuxErrno.NotConnected);
                }
            }

            long size = SizeOf(BuffersOf(in message)), received = 0;
            bool waitsForAll = (flags & (SystemSockets.WaitForAll | SystemSockets.Peek | SystemSockets.OutOfBand)) == SystemSockets.WaitForAll;
            Span<HostKernel.Buffer> rest = BuffersOf(in message).ToArray();
            if (size == 0)
            {
                return 0;
            }

            while (true)
            {
                long result = -(long)LinuxErrno.Again;
                if (_connection != Connection.Begun)
                {
                    fixed (HostKernel.Buffer* first = rest)
                    {
                        var part = new HostKernel.Message { Buffers = first, BufferCount = (nuint)rest.Length };
                        result = sockets.Receive(handle, ref part, flags);
                        message.Flags = part.Flags;
                    }
                }

                if (result != 0)
                {
                    lock (Lock)
                    {
                        HasUsed((flags & SystemSockets.OutOfBand) != 0 ? HostKernel.PollPriority : HostKernel.PollInput);
                    }
                }

                if (result > 0)
                {
                    received += result;
                    rest = Skip(rest, result);
                    if (!waitsForAll || received == size)
                    {
                        return received;
                    }

                    continue;
                }

                if (result != -(long)LinuxErrno.Again)
                {
                    // (one that is broken has nothing any more, when the program knows why)
                    return received > 0 || result == 0 ? received : TellOfEnd((LinuxErrno)(-result), LinuxErrno.None);
                }

                if (!waits)
                {
                    return received > 0 ? received : result;
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, deadline.Left);
                if (errno != LinuxErrno.None)
                {
                    return received > 0 ? received : -(long)errno;
                }
            }
        }

        private long ReceiveMessage(ref HostKernel.Message message, int flags, bool waits, Deadline deadline)
        {
            if ((flags & SystemSockets.Truncated) == 0)
            {
                return ReceivePart(ref message, flags, waits, deadline);
            }

            // How long the message is, and not how much there was room for: no other system tells it, but it can be had
            int largest = Family == SystemSockets.FamilyUnix ? UnixCapacity : 1 << 16;
            byte[] whole = ArrayPool<byte>.Shared.Rent(largest);
            try
            {
                fixed (byte* start = whole)
                {
                    var buffer = new HostKernel.Buffer(start, (nuint)largest);
                    var all = message with { Buffers = &buffer, BufferCount = 1 };
                    long result = ReceivePart(ref all, flags, waits, deadline);
                    if (result < 0)
                    {
                        return result;
                    }

                    long size = Math.Min(result, SizeOf(BuffersOf(in message)));
                    var queue = new ByteQueue(largest);
                    queue.Write(whole.AsSpan(0, (int)size));
                    queue.Peek(BuffersOf(in message), size);
                    (message.NameLength, message.Flags) = (all.NameLength, all.Flags | (size < result ? SystemSockets.Truncated : 0));
                    return result;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(whole);
            }
        }

        private long ReceivePart(ref HostKernel.Message message, int flags, bool waits, Deadline deadline)
        {
            while (true)
            {
                var asked = message;
                long result = sockets.Receive(handle, ref asked, flags);
                if (result == -(long)LinuxErrno.Invalid && !_isBound && BindToAny())
                {
                    // (Windows receives nothing for one that has no name, where Linux waits)
                    continue;
                }

                lock (Lock)
                {
                    HasUsed(HostKernel.PollInput);
                }

                if (result != -(long)LinuxErrno.Again)
                {
                    if (result >= 0)
                    {
                        message.NameLength = message.Name is null ? 0 : asked.NameLength;
                        message.Flags = asked.Flags;
                    }

                    return result == -(long)LinuxErrno.ConnectionReset ? -(long)LinuxErrno.ConnectionRefused : result;
                }

                if (_endedReading)
                {
                    return 0;
                }

                var errno = waits ? Owner.WaitFor(this, HostKernel.PollInput, deadline.Left) : LinuxErrno.Again;
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }
    }
}
