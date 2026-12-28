using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// The sockets of a program that has a network inside of the application (ProgramNetwork), and the application's own ends of the
// connections there.
internal sealed unsafe partial class EmulatedDescriptors
{
    private readonly ProgramNetwork? _network = network;

    /// <summary>
    /// What tells of it that the program has asked for the system's network, and what the program is told then, or null where it
    /// has that. It is not called with the lock.
    /// </summary>
    public Func<long>? RefuseSystem { get; init; }

    /// <summary>
    /// A socket for connections (TCP). Which kind it is shows when the program says to whom it connects, or where it is: it
    /// becomes an end of a connection inside of the application then (<see cref="LocalSocket"/>), or one of the system's.
    /// Until then nothing is asked of the system.
    /// </summary>
    private sealed class NetworkSocket(EmulatedDescriptors owner, ProgramNetwork network, int family, int protocol)
        : SocketFile(owner, family, SystemSockets.Stream, protocol)
    {
        private const int SocketLevel = 1, InternetLevel = 0, Internet6Level = 41, TcpLevel = 6;
        private const int ReusesAddress = 2, Linger = 13, SharesPort = 15, Internet6Only = 26;

        /// <summary>What this one has become, whose watches are its own.</summary>
        private volatile SocketFile? _become;

        /// <summary>
        /// Whether a thread is about to have it be one of the system's, for which that is asked without the lock: nobody else has it be
        /// bound, listen or connect until that has gone well or not.
        /// </summary>
        private volatile bool _isBecoming;

        /// <summary>The address that it is bound to, and whether the program has left the port to others.</summary>
        private NetworkPlace? _place;
        private bool _hasAnyPort;

        /// <summary>The two addresses of a connection inside of the application, this one's first.</summary>
        private (NetworkAddress Own, NetworkAddress Other) _connection;

        private bool IsInternet => Family == SystemSockets.FamilyInternet;

        protected override bool IsListening => _place is { IsListening: true };

        // ---- Waiting ----

        public override int SystemNumber => _become?.SystemNumber ?? -1;

        public override short Look() => _become is { } become ? become.Look()
            : _place is not { IsListening: true } place ? (short)(HostKernel.PollOutput | HostKernel.PollHangUp)
            : place.Arrivals.Count > 0 ? HostKernel.PollInput : (short)0;

        public override short Find(short found) => _become!.Find(found);

        public override LinuxErrno TakeError() => _become?.TakeError() ?? LinuxErrno.None;

        public override long SetNonBlocking(bool nonBlocking)
        {
            lock (Lock)
            {
                IsNonBlocking = nonBlocking;
                _become?.IsNonBlocking = nonBlocking;
                return 0;
            }
        }

        /// <summary>Is another socket from now on, with the lock.</summary>
        private void Become(SocketFile other)
        {
            other.Watches = Watches;
            (other.IsNonBlocking, other.ReceiveTime, other.SendTime) = (IsNonBlocking, ReceiveTime, SendTime);
            _become = other;
            Changed(All);
        }

        protected override void End()
        {
            if (_become is LocalSocket end && Remembered.TryGetValue((SocketLevel, Linger), out byte[]? linger))
            {
                // (whether to linger, and for how many seconds)
                end.EndsWithReset = linger.Length == 2 * sizeof(int) && BinaryPrimitives.ReadInt32LittleEndian(linger) != 0
                    && BinaryPrimitives.ReadInt32LittleEndian(linger.AsSpan(sizeof(int))) == 0;
            }

            Leave();
            (_become as LocalSocket)?.Close();
        }

        protected override void Release() => (_become as SystemSocket)?.Close();

        // ---- Addresses ----

        public override long Bind(ReadOnlySpan<byte> address)
        {
            var errno = CheckAddress(address);
            if (errno != LinuxErrno.None)
            {
                return -(long)errno;
            }

            var at = NetworkAddress.Read(address);
            bool isOfSystem = network.IsOfSystem(at.Port);
            lock (Lock)
            {
                errno = at.IsInternet && !IsInternet && IsSet(Internet6Level, Internet6Only) ? LinuxErrno.Invalid : Take(at, isOfSystem);
                if (errno != LinuxErrno.None || !isOfSystem)
                {
                    return -(long)errno;
                }

                _isBecoming = true;
            }

            long result = BecomeSystemSocket(address);
            lock (Lock)
            {
                _isBecoming = false;
                if (result < 0)
                {
                    Leave();
                }
            }

            return result;
        }

        /// <summary>Has the socket have an address, with the lock.</summary>
        private LinuxErrno Take(NetworkAddress address, bool isOfSystem = false)
        {
            if (_place is not null || _become is not null || _isBecoming || IsClosed)
            {
                return IsClosed ? LinuxErrno.BadDescriptor : LinuxErrno.Invalid;
            }

            var place = new NetworkPlace(Owner, () => Changed(HostKernel.PollInput))
            {
                Address = address,
                IsInternet6Only = IsSet(Internet6Level, Internet6Only),
                IsShared = IsSet(SocketLevel, SharesPort),
                IsReused = IsSet(SocketLevel, ReusesAddress),
                IsOfSystem = isOfSystem,
            };
            if (!network.TryAdd(place))
            {
                return LinuxErrno.AddressInUse;
            }

            (_place, _hasAnyPort) = (place, address.Port == 0);
            return LinuxErrno.None;
        }

        /// <summary>Whether the program has set an option, with the lock.</summary>
        private bool IsSet(int level, int name) =>
            Remembered.TryGetValue((level, name), out byte[]? value) && BinaryPrimitives.ReadInt32LittleEndian(value) != 0;

        /// <summary>Gives the address back, with the lock. Who has connected to it and was not taken finds that the connection is broken.</summary>
        private void Leave()
        {
            if (_place is not { } place)
            {
                return;
            }

            _place = null;
            network.Remove(place);
            BreakArrivals(place);
        }

        private static void BreakArrivals(NetworkPlace place)
        {
            while (place.Arrivals.TryDequeue(out var arrival))
            {
                ((LocalSocket)arrival.End).EndsWithReset = true;
                arrival.End.Close();
            }
        }

        public override long GetName(bool ofPeer, Span<byte> address, out int length)
        {
            if (_become is SystemSocket socket)
            {
                return socket.GetName(ofPeer, address, out length);
            }

            lock (Lock)
            {
                length = 0;
                if (ofPeer && _become is null)
                {
                    return -(long)LinuxErrno.NotConnected;
                }

                NetworkAddress? name = _become is not null ? ofPeer ? _connection.Other : _connection.Own : _place?.Address;
                if (name is not { } known)
                {
                    return GiveNone(address, out length);
                }

                length = known.Write(address, Family);
                return 0;
            }
        }

        // ---- Connections ----

        /// <summary>Has the socket be one of the system's from now on, with all that the program has said of it.</summary>
        /// <param name="address">The address that it is to have there, or none.</param>
        private long BecomeSystemSocket(ReadOnlySpan<byte> address)
        {
            if (Owner.RefuseSystem is { } refuse)
            {
                return refuse();
            }

            long result = Owner.OpenSystemSocket(Family, Type, Protocol, out var socket);
            if (result < 0)
            {
                return result;
            }

            // (another thread may set an option meanwhile, which is told too)
            KeyValuePair<(int Level, int Name), byte[]>[] told = [], options;
            bool isBound = address.IsEmpty;
            while (true)
            {
                lock (Lock)
                {
                    options = [.. Remembered.Except(told)];
                    if (IsClosed)
                    {
                        result = -(long)LinuxErrno.BadDescriptor;
                    }
                    else if (options.Length == 0 && isBound)
                    {
                        Become(socket!);
                        return 0;
                    }
                }

                foreach (var ((level, name), value) in options)
                {
                    // (the program was told that they are set, and what one does that the system does not have is seen by nobody)
                    fixed (byte* start = value)
                    {
                        socket!.SetOption(level, name, start, value.Length);
                    }
                }

                told = [.. told, .. options];
                if (result >= 0 && !isBound)
                {
                    result = socket!.Bind(address);
                    isBound = true;
                }

                if (result < 0)
                {
                    socket!.Close();
                    return result;
                }
            }
        }

        public override long Connect(ReadOnlySpan<byte> address)
        {
            bool isOfNone = address.Length >= sizeof(ushort) && BinaryPrimitives.ReadUInt16LittleEndian(address) == SystemSockets.FamilyUnspecified;
            var errno = isOfNone ? LinuxErrno.None : CheckAddress(address);
            bool isNamed = errno == LinuxErrno.None && !isOfNone;
            var to = isNamed ? NetworkAddress.Read(address) : default;
            bool isInside = isNamed && to.Reached.IsLoopback && !network.IsOfSystem(to.Port);
            if (_become is SystemSocket socket)
            {
                // (one that has tried another address before does not reach what is inside. Whether that is under way is looked at
                // first: the thread that connects it may be done before this one asks whether it is connected)
                bool isUnderWay = _isBecoming || socket.IsConnecting;
                return !isInside || socket.IsConnected ? socket.Connect(address)
                    : -(long)(isUnderWay ? LinuxErrno.Already : LinuxErrno.ConnectionRefused);
            }

            NetworkAddress? own;
            lock (Lock)
            {
                if (_become is not null || IsListening || IsClosed)
                {
                    return -(long)(IsClosed ? LinuxErrno.BadDescriptor : LinuxErrno.IsConnected);
                }

                if (_isBecoming)
                {
                    return -(long)LinuxErrno.Already;
                }

                if (errno != LinuxErrno.None || !isNamed)
                {
                    return -(long)errno;
                }

                if (to.IsInternet && !IsInternet && IsSet(Internet6Level, Internet6Only))
                {
                    return -(long)LinuxErrno.NetworkUnreachable;
                }

                if (network.TryFind(to, out var place) && !place.IsOfSystem)
                {
                    if (place.IsFull)
                    {
                        return -(long)LinuxErrno.ConnectionRefused;
                    }

                    var reached = to.Reached;
                    var from = _place is not { } bound ? NetworkAddress.LoopbackOf(reached.IsInternet, network.ChoosePort())
                        : bound.Address.IsAny ? NetworkAddress.LoopbackOf(reached.IsInternet, bound.Address.Port) : bound.Address;
                    _connection = (from, reached);
                    Become(Owner.ConnectTo(place, from, reached));
                    return 0;
                }

                if (isInside)
                {
                    return -(long)LinuxErrno.ConnectionRefused;
                }

                // (the system chooses a port of its own where the program has left that open)
                own = _place is not { } mine ? null : _hasAnyPort ? mine.Address with { Port = 0 } : mine.Address;
                _isBecoming = true;
            }

            Span<byte> name = stackalloc byte[SystemSockets.MaximumAddress];
            long result = BecomeSystemSocket(name[..(own?.Write(name, Family) ?? 0)]);
            if (result >= 0)
            {
                lock (Lock)
                {
                    Leave();
                }

                result = _become!.Connect(address);
            }

            _isBecoming = false;
            return result;
        }

        public override long Listen(int backlog)
        {
            SystemSocket? socket;
            lock (Lock)
            {
                // (one of the system's listens where it was bound to a port that is the system's, and not where it has connected)
                socket = _become as SystemSocket;
                if (_isBecoming || _become is LocalSocket || (socket is not null && _place is not { IsOfSystem: true }))
                {
                    return -(long)LinuxErrno.Invalid;
                }

                if (socket is null)
                {
                    return -(long)ListenHere();
                }
            }

            long result = socket.Listen(backlog);
            lock (Lock)
            {
                return result < 0 ? result : -(long)ListenHere();
            }
        }

        private LinuxErrno ListenHere()
        {
            var errno = _place is null ? Take(NetworkAddress.AnyOf(IsInternet, 0)) : LinuxErrno.None;
            if (errno == LinuxErrno.None && !IsListening)
            {
                errno = network.TryListen(_place!) ? LinuxErrno.None : LinuxErrno.AddressInUse;
                Changed(All);
            }

            return errno;
        }

        public override long Accept(Span<byte> address, out int length, bool nonBlocking, out HostDescriptor? accepted)
        {
            if (_become is SystemSocket socket)
            {
                return socket.Accept(address, out length, nonBlocking, out accepted);
            }

            (length, accepted) = (0, null);
            var deadline = new Deadline(ReceiveTime);
            while (true)
            {
                lock (Lock)
                {
                    if (_place is not { IsListening: true } place)
                    {
                        return -(long)LinuxErrno.Invalid;
                    }

                    if (place.Arrivals.TryDequeue(out var arrival))
                    {
                        // (it has the options of the one that listens)
                        var taken = new NetworkSocket(Owner, network, Family, Protocol)
                        {
                            IsNonBlocking = nonBlocking,
                            ReceiveTime = ReceiveTime,
                            SendTime = SendTime,
                            Remembered = new(Remembered),
                        };
                        taken._connection = (arrival.To, arrival.From);
                        taken.Become((LocalSocket)arrival.End);
                        length = arrival.From.Write(address, Family);
                        accepted = taken;
                        return 0;
                    }

                    if (IsNonBlocking)
                    {
                        return -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, deadline.Left);
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }

        public override long Shutdown(int how)
        {
            const int Reading = 0, Writing = 1, Both = 2;
            if (how is < Reading or > Both)
            {
                return -(long)LinuxErrno.Invalid;
            }

            if (_become is LocalSocket end)
            {
                return end.Shutdown(how);
            }

            long result = _become?.Shutdown(how) ?? 0;
            lock (Lock)
            {
                if (IsListening && how != Writing)
                {
                    // (who waits for a connection does not get one, and the port is still this one's, to listen at again)
                    _place!.IsListening = false;
                    BreakArrivals(_place);
                    Changed(All);
                }
                else if (!IsListening && _become is null)
                {
                    return -(long)LinuxErrno.NotConnected;
                }

                return result;
            }
        }

        // ---- Options ----

        /// <summary>
        /// What an option is that the program has not set, or null for one that it is told there is none of. They change nothing of a
        /// connection that has no network under it, but for the time that a program waits, and are kept for a socket of the system's. What
        /// is not here would promise something: that the system encrypts what is sent, or tells when it is done with a buffer.
        /// </summary>
        private int? DefaultOf(int level, int name) => (level, name) switch
        {
            (SocketLevel, 7 or 8) => UnixCapacity, // SO_SNDBUF, SO_RCVBUF
            (SocketLevel, 18) => 1, // SO_RCVLOWAT

            // SO_DEBUG, _REUSEADDR, _DONTROUTE, _BROADCAST, _KEEPALIVE, _OOBINLINE, _PRIORITY, _LINGER, _REUSEPORT, _TIMESTAMP and _BUSY_POLL
            (SocketLevel, 1 or ReusesAddress or 5 or 6 or 9 or 10 or 12 or Linger or SharesPort or 29 or 46) => 0,

            (InternetLevel, 1 or 15 or 24) => 0, // IP_TOS, IP_FREEBIND, IP_BIND_ADDRESS_NO_PORT
            (InternetLevel, 2) => 64, // IP_TTL
            (Internet6Level, Internet6Only or 67) when !IsInternet => 0, // IPV6_V6ONLY, IPV6_TCLASS
            (Internet6Level, 16) when !IsInternet => 64, // IPV6_UNICAST_HOPS

            (TcpLevel, 2) => 32768, // TCP_MAXSEG
            (TcpLevel, 4) => 7200, // TCP_KEEPIDLE
            (TcpLevel, 5) => 75, // TCP_KEEPINTVL
            (TcpLevel, 6) => 9, // TCP_KEEPCNT
            (TcpLevel, 7) => 6, // TCP_SYNCNT
            (TcpLevel, 12) => 1, // TCP_QUICKACK

            // TCP_NODELAY, _CORK, _LINGER2, _DEFER_ACCEPT, _USER_TIMEOUT, _FASTOPEN, _NOTSENT_LOWAT and _FASTOPEN_CONNECT
            (TcpLevel, 1 or 3 or 8 or 9 or 18 or 23 or 25 or 30) => 0,
            _ => null,
        };

        protected override bool IsHint(int level, int name) => DefaultOf(level, name) is not null;

        protected override long GetSystemOption(int level, int name, void* value, ref int length)
        {
            if (DefaultOf(level, name) is not { } known)
            {
                return -(long)LinuxErrno.NoSuchOption;
            }

            var room = new Span<byte>(value, length);
            if ((level, name) == (SocketLevel, Linger))
            {
                room = room[..Math.Min(length, 2 * sizeof(int))];
                length = room.Length;
                room.Clear();
                return 0;
            }

            return GiveNumber(known, room, ref length);
        }

        public override long GetOption(int level, int name, void* value, ref int length) =>
            _become is SystemSocket socket ? socket.GetOption(level, name, value, ref length) : base.GetOption(level, name, value, ref length);

        public override long SetOption(int level, int name, void* value, int length)
        {
            if (_become is SystemSocket socket)
            {
                return socket.SetOption(level, name, value, length);
            }

            if ((level, name) == (Internet6Level, Internet6Only) && (_place is not null || _become is not null))
            {
                return -(long)LinuxErrno.Invalid;
            }

            long result = base.SetOption(level, name, value, length);
            if (_become is SystemSocket made)
            {
                // (another thread has had it be one meanwhile)
                return made.SetOption(level, name, value, length);
            }

            if (_become is { } become)
            {
                (become.ReceiveTime, become.SendTime) = (ReceiveTime, SendTime);
            }

            return result;
        }

        public override long Control(uint request, void* argument)
        {
            const uint Readable = 0x541b, NotYetSent = 0x5411, AtMark = 0x8905;
            if (request is not (Readable or NotYetSent or AtMark))
            {
                return base.Control(request, argument);
            }

            if (_become is SystemSocket || (_become is not null && request != AtMark))
            {
                return _become.Control(request, argument);
            }

            *(int*)argument = 0;
            return IsListening && request != AtMark ? -(long)LinuxErrno.Invalid : 0;
        }

        // ---- Messages ----

        public override long Send(ref HostKernel.Message message, int flags)
        {
            const int FastOpen = 0x20000000;
            if ((flags & FastOpen) != 0 && message.Name is not null)
            {
                // (it connects with the first bytes that it sends)
                long result = Connect(new ReadOnlySpan<byte>(message.Name, message.NameLength));
                if (result < 0)
                {
                    return result;
                }
            }

            // (where there is a connection, nobody looks at an address)
            message.Name = null;
            message.NameLength = 0;
            return _become is { } become ? become.Send(ref message, flags & ~FastOpen) : -(long)LinuxErrno.BrokenPipe;
        }

        public override long Receive(ref HostKernel.Message message, int flags) =>
            _become is { } become ? become.Receive(ref message, flags) : -(long)LinuxErrno.NotConnected;
    }

    /// <summary>
    /// A socket for messages (UDP) of a program that has not the system's network. A C library asks by one whether the machine has
    /// addresses of a kind (<c>AI_ADDRCONFIG</c>), and those of this machine there are. Nothing comes to it, and nothing leaves it.
    /// </summary>
    private sealed class SilentSocket(EmulatedDescriptors owner, Func<long> refuse, int family, int protocol)
        : SocketFile(owner, family, SystemSockets.Datagram, protocol)
    {
        public override short Look() => HostKernel.PollOutput;

        public override LinuxErrno TakeError() => LinuxErrno.None;

        public override long Bind(ReadOnlySpan<byte> address) => refuse();

        public override long Listen(int backlog) => -(long)LinuxErrno.NotSupported;

        public override long Accept(Span<byte> address, out int length, bool nonBlocking, out HostDescriptor? accepted)
        {
            (length, accepted) = (0, null);
            return -(long)LinuxErrno.NotSupported;
        }

        public override long Connect(ReadOnlySpan<byte> address)
        {
            var errno = CheckAddress(address);
            return errno != LinuxErrno.None ? -(long)errno : NetworkAddress.Read(address).Reached.IsLoopback ? 0 : refuse();
        }

        public override long Shutdown(int how) => -(long)LinuxErrno.NotConnected;

        public override long GetName(bool ofPeer, Span<byte> address, out int length)
        {
            length = 0;
            return ofPeer ? -(long)LinuxErrno.NotConnected : GiveNone(address, out length);
        }

        public override long Send(ref HostKernel.Message message, int flags) => refuse();

        public override long Receive(ref HostKernel.Message message, int flags) => refuse();
    }

    // ---- The application's ends ----

    /// <summary>Makes a connection to whoever listens at a place, with the lock, and answers the end of who asks.</summary>
    private LocalSocket ConnectTo(NetworkPlace place, NetworkAddress from, NetworkAddress to)
    {
        LocalSocket one = NewEnd(), other = place.Ends.NewEnd();
        (one.Peer, other.Peer) = (other, one);
        place.Arrivals.Enqueue(new(other, from, to));
        _network!.EndTurn(place);
        place.HasArrived();
        return one;
    }

    private LocalSocket NewEnd() => _network!.Ends == this ? new ApplicationSocket(this) : new LocalSocket(this, SystemSockets.Stream, isOfNetwork: true);

    /// <summary>Connects the application to whoever listens at a place, or answers null where nobody does any more.</summary>
    /// <exception cref="SocketException">Too many have connected there whom nobody takes.</exception>
    public Stream? TryConnect(NetworkPlace place)
    {
        lock (_lock)
        {
            return !place.IsListening ? null
                : place.IsFull ? throw new SocketException((int)SocketError.ConnectionRefused)
                : StreamOf(ConnectTo(place, NetworkAddress.LoopbackOf(place.Address.IsInternet, _network!.ChoosePort()), place.Address.Reached));
        }
    }

    /// <summary>What the application reads and writes a connection by, for an end that is the application's.</summary>
    public static Stream StreamOf(HostDescriptor end) => new ConnectionStream((ApplicationSocket)end);

    /// <summary>An end of a connection that the application has, which waits for it without a thread.</summary>
    private sealed class ApplicationSocket(EmulatedDescriptors owner) : LocalSocket(owner, SystemSockets.Stream, isOfNetwork: true)
    {
        /// <summary>What ends when there is something to read, or room to write to, or null where nobody waits for it.</summary>
        private TaskCompletionSource? _input, _output;

        /// <summary>Does what can be done at once, or answers null and what is to be waited for.</summary>
        /// <param name="buffer">What is read into, or written. Where it is empty, a read is there to wait for something to read.</param>
        public int? TryTransfer(Span<byte> buffer, bool sends, out Task hasChanged)
        {
            lock (Lock)
            {
                ObjectDisposedException.ThrowIf(IsClosed, typeof(NetworkStream));
                hasChanged = Task.CompletedTask;
                long result = -(long)LinuxErrno.Again;
                if (!buffer.IsEmpty)
                {
                    result = Transfer(buffer, sends, SystemSockets.DoNotWait);
                }
                else if (sends || (Look() & HostKernel.PollInput) != 0)
                {
                    return 0;
                }

                if (result != -(long)LinuxErrno.Again)
                {
                    return CheckResult(result);
                }

                ref var changed = ref sends ? ref _output : ref _input;
                hasChanged = (changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return null;
            }
        }

        /// <summary>Reads or writes, and keeps the thread for as long as that takes.</summary>
        public int Transfer(Span<byte> buffer, bool sends)
        {
            ObjectDisposedException.ThrowIf(IsClosed, typeof(NetworkStream));
            return CheckResult(Transfer(buffer, sends, flags: 0));
        }

        private long Transfer(Span<byte> bytes, bool sends, int flags)
        {
            fixed (byte* start = bytes)
            {
                var buffer = new HostKernel.Buffer(start, (nuint)bytes.Length);
                var message = new HostKernel.Message { Buffers = &buffer, BufferCount = 1 };
                return sends ? Send(ref message, flags) : Receive(ref message, flags);
            }
        }

        /// <summary>Throws what a stream of a socket throws (<see cref="NetworkStream"/>) where something went wrong.</summary>
        private static int CheckResult(long result)
        {
            if (result >= 0)
            {
                return (int)result;
            }

            var errno = (LinuxErrno)(-result);
            ObjectDisposedException.ThrowIf(errno == LinuxErrno.BadDescriptor, typeof(NetworkStream));
            var error = new SocketException((int)(errno == LinuxErrno.ConnectionReset ? SocketError.ConnectionReset : SocketError.Shutdown));
            throw new IOException($"The connection to the program is broken: {error.Message}", error);
        }

        public override void Changed(short what)
        {
            base.Changed(what);
            if (_input is not null || _output is not null)
            {
                Tell(Look());
            }
        }

        protected override void End()
        {
            base.End();
            Tell(All);
        }

        private void Tell(short found)
        {
            if ((found & HostKernel.PollInput) != 0)
            {
                _input?.SetResult();
                _input = null;
            }

            if ((found & HostKernel.PollOutput) != 0)
            {
                _output?.SetResult();
                _output = null;
            }
        }
    }
}
