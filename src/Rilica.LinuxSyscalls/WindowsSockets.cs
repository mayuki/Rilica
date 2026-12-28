using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>The sockets of Windows (Winsock).</summary>
internal sealed unsafe partial class WindowsSockets : BsdSockets
{
    private const int SocketLevel = 0xffff, FirstError = 10000;

    private sealed partial class SocketHandle : SafeHandleMinusOneIsInvalid
    {
        public SocketHandle(nint socket)
            : base(ownsHandle: true) => SetHandle(socket);

        protected override bool ReleaseHandle()
        {
            const int WouldWait = FirstError + 35;
            if (closesocket(handle) == 0)
            {
                return true;
            }

            // One whose close is to wait for what is not sent yet (SO_LINGER with a time) and which never waits is still open now. Without
            // that option Windows sends it after the close
            int off = 0;
            return Marshal.GetLastPInvokeError() == WouldWait && setsockopt(handle, SocketLevel, Linger, &off, sizeof(int)) == 0 && closesocket(handle) == 0;
        }

        [LibraryImport("ws2_32", SetLastError = true)]
        private static partial int closesocket(nint socket);

        // (it is closed already for one that takes it as such)
        [LibraryImport("ws2_32")]
        private static partial int setsockopt(nint socket, int level, int name, void* value, int length);
    }

    /// <summary><c>WSABUF</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemBuffer
    {
        public uint Length;
        public void* Start;
    }

    /// <summary><c>WSAPOLLFD</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPollEntry
    {
        public nint Socket;
        public short Asked, Found;
    }

    public WindowsSockets()
    {
        // (it is not ended: the process has sockets of .NET's as well)
        const ushort Version = 0x202;
        byte* data = stackalloc byte[512];
        _ = WSAStartup(Version, data);
    }

    /// <summary>What Windows has of files at an address (<c>AF_UNIX</c>) is of connections alone.</summary>
    protected override int SystemFamilyInternet6 => 23;

    // (a console and a pipe of the process's are no sockets)
    public override bool WaitsForOthers => false;

    private static LinuxErrno LastError() => ErrnoOfSystem(Marshal.GetLastPInvokeError());

    private static LinuxErrno ErrnoOfSystem(int error)
    {
        int number = error - FirstError;
        return number switch
        {
            // (WSAEINTR, WSAEBADF, WSAEACCES, WSAEFAULT, WSAEINVAL and WSAEMFILE are at the numbers of both)
            > 0 and < 35 => (LinuxErrno)number,
            <= 65 => ErrnoOf(number),
            _ => LinuxErrno.IO,
        };
    }

    private static long Answer(int result) => result == -1 ? -(long)LastError() : result;

    /// <summary>Has a new socket be as all are here: one that never waits, and that no other program gets.</summary>
    private static long Take(nint result, out SafeHandle socket)
    {
        const int NonBlocking = unchecked((int)0x8004667e);
        const uint Inherited = 1;
        long answer = result == -1 ? -(long)LastError() : 0;
        socket = new SocketHandle(result);
        if (answer < 0)
        {
            return answer;
        }

        uint on = 1;
        _ = ioctlsocket(socket, NonBlocking, &on);
        SetHandleInformation(socket, Inherited, 0);
        return 0;
    }

    public override long Open(int family, int type, int protocol, out SafeHandle socket)
    {
        const uint Overlapped = 1, NotInherited = 0x80;
        int systemFamily = SystemFamilyOf(family);
        if (systemFamily < 0)
        {
            socket = new SocketHandle(-1);
            return -(long)LinuxErrno.FamilyNotSupported;
        }

        if (family == FamilyUnix && type != Stream)
        {
            socket = new SocketHandle(-1);
            return -(long)LinuxErrno.SocketTypeNotSupported;
        }

        long result = Take(WSASocket(systemFamily, type, protocol, 0, 0, Overlapped | NotInherited), out socket);
        if (result < 0)
        {
            return result;
        }

        if (family == FamilyInternet6)
        {
            // One for IPv6 has the older addresses too on Linux
            const int Internet6Level = 41, SixAlone = 27;
            int off = 0;
            _ = setsockopt(socket, Internet6Level, SixAlone, &off, sizeof(int));
        }

        if (type == Datagram)
        {
            TellOfLostMessages(socket, false);
        }

        return 0;
    }

    /// <summary>
    /// Has the next call say that nobody was there for a message (<c>SIO_UDP_CONNRESET</c>), which Linux does where a
    /// socket sends to one address only. Nothing for a socket of another kind.
    /// </summary>
    private static void TellOfLostMessages(SafeHandle socket, bool whether)
    {
        const uint WithNumber = 0x9800000c;
        int value = whether ? 1 : 0;
        _ = WSAIoctl(socket, WithNumber, &value, sizeof(int), null, 0, out _, 0, 0);
    }

    // ---- Addresses ----

    /// <summary>Makes an address of Linux' one of the system's, whose families have other numbers, and answers its length.</summary>
    /// <param name="ofPeer">
    /// Whether it is one to send to: the address of no interface (0.0.0.0) is that of this machine there, and refused by
    /// Windows.
    /// </param>
    private int ToSystem(ReadOnlySpan<byte> address, Span<byte> room, bool ofPeer)
    {
        const int AddressAt = 4, Address6At = 8, Address6Size = 16;
        int size = CopyAddress(address, room);
        if (size < sizeof(ushort))
        {
            return size;
        }

        int family = MemoryMarshal.Read<ushort>(address);
        MemoryMarshal.Write(room, (ushort)SystemFamilyOf(family));
        if (ofPeer && family == FamilyInternet && MemoryMarshal.Read<int>(room[AddressAt..]) == 0)
        {
            (room[AddressAt], room[AddressAt + 3]) = (127, 1);
        }
        else if (ofPeer && family == FamilyInternet6 && !room.Slice(Address6At, Address6Size).ContainsAnyExcept((byte)0))
        {
            room[Address6At + Address6Size - 1] = 1;
        }

        return size;
    }

    private int ToLinux(Span<byte> address, int length) =>
        ToLinux(address, length, address.Length >= sizeof(ushort) ? MemoryMarshal.Read<ushort>(address) : 0);

    public override long Bind(SafeHandle socket, ReadOnlySpan<byte> address)
    {
        if (HasHiddenName(address))
        {
            return -(long)LinuxErrno.AddressNotAvailable;
        }

        Span<byte> room = stackalloc byte[MaximumAddress];
        int size = ToSystem(address, room, ofPeer: false);
        fixed (byte* start = room)
        {
            long answer = Answer(bind(socket, start, size));
            return answer < 0 && PathOf(address) is { } path && !Directory.Exists(Path.GetDirectoryName(path)) ? -(long)LinuxErrno.NoEntry : answer;
        }
    }

    /// <summary>
    /// The path of an address that is one, or null. A path that leads nowhere is an address like others that nobody is at
    /// for Windows, and Linux tells the two apart. (As it is: .NET would look for the long names of short ones in it, which is not
    /// for threads to do at once, <see cref="HostKernel.TemporaryDirectory"/>.)
    /// </summary>
    private static string? PathOf(ReadOnlySpan<byte> address)
    {
        const int PathAt = 2;
        if (address.Length <= PathAt || MemoryMarshal.Read<ushort>(address) != FamilyUnix || address[PathAt] == 0)
        {
            return null;
        }

        address = address[PathAt..];
        int end = address.IndexOf((byte)0);
        return WindowsPaths.AsItIs(Encoding.UTF8.GetString(end < 0 ? address : address[..end]));
    }

    public override long Listen(SafeHandle socket, int backlog) => Answer(listen(socket, backlog));

    public override long Accept(SafeHandle socket, Span<byte> address, out int length, out SafeHandle accepted)
    {
        nint result;
        length = address.Length;
        fixed (byte* start = address)
        {
            result = accept(socket, start, ref length);
        }

        long answer = Take(result, out accepted);
        length = answer < 0 ? 0 : ToLinux(address, length);
        return answer;
    }

    public override long Connect(SafeHandle socket, ReadOnlySpan<byte> address)
    {
        if (HasHiddenName(address))
        {
            return -(long)LinuxErrno.ConnectionRefused;
        }

        Span<byte> room = stackalloc byte[MaximumAddress];
        int size = ToSystem(address, room, ofPeer: true);
        fixed (byte* start = room)
        {
            long result = Answer(connect(socket, start, size));
            if (result >= 0)
            {
                TellOfLostMessages(socket, MemoryMarshal.Read<ushort>(address) is FamilyInternet or FamilyInternet6);
            }

            return result switch
            {
                -(long)LinuxErrno.Again => -(long)LinuxErrno.InProgress,
                < 0 when PathOf(address) is { } path && !File.Exists(path) => -(long)LinuxErrno.NoEntry,
                var answer => answer,
            };
        }
    }

    public override long Shutdown(SafeHandle socket, int how) => Answer(shutdown(socket, how));

    public override long GetName(SafeHandle socket, bool ofPeer, Span<byte> address, out int length)
    {
        length = address.Length;
        fixed (byte* start = address)
        {
            long answer = Answer(ofPeer ? getpeername(socket, start, ref length) : getsockname(socket, start, ref length));
            length = answer < 0 ? 0 : ToLinux(address, length);
            return answer;
        }
    }

    // ---- Messages ----

    /// <summary>Puts the buffers of a message as Windows has them, and answers how many bytes they have room for.</summary>
    /// <param name="most">How many bytes there is to be room for at most.</param>
    private static long Convert(ref HostKernel.Message message, Span<SystemBuffer> buffers, long most = long.MaxValue)
    {
        long size = 0;
        for (int i = 0; i < (int)message.BufferCount; i++)
        {
            ref readonly var buffer = ref message.Buffers[i];
            long length = Math.Min((long)buffer.Length, most - size);
            buffers[i] = new() { Start = buffer.Start, Length = (uint)length };
            size += length;
        }

        return size;
    }

    public override long Send(SafeHandle socket, ref HostKernel.Message message, int flags)
    {
        int count = Math.Max((int)message.BufferCount, 1);
        Span<SystemBuffer> buffers = count <= 16 ? stackalloc SystemBuffer[16] : new SystemBuffer[count];
        buffers = buffers[..count];
        buffers[0] = default;

        // (all that it is given is taken by a socket that has sent what it had, however much that is, and kept in memory; no
        // datagram is as long)
        const long Most = 1 << 20;
        Convert(ref message, buffers, Most);
        Span<byte> room = stackalloc byte[MaximumAddress];
        int size = ToSystem(new ReadOnlySpan<byte>(message.Name, message.NameLength), room, ofPeer: true);
        fixed (SystemBuffer* first = buffers)
        {
            fixed (byte* name = room[..size])
            {
                if (WSASendTo(socket, first, (uint)count, out uint sent, (uint)flags & (OutOfBand | DoNotRoute), name, size, 0, 0) == 0)
                {
                    return sent;
                }
            }
        }

        // (one that this machine has given up, for the other side has, and one that was shut)
        var error = LastError();
        return -(long)(error is LinuxErrno.ConnectionAborted or LinuxErrno.ShutDown ? LinuxErrno.BrokenPipe : error);
    }

    public override long Receive(SafeHandle socket, ref HostKernel.Message message, int flags)
    {
        int count = Math.Max((int)message.BufferCount, 1);
        Span<SystemBuffer> buffers = count <= 16 ? stackalloc SystemBuffer[16] : new SystemBuffer[count];
        buffers = buffers[..count];
        buffers[0] = default;
        long size = Convert(ref message, buffers);
        uint asked = (uint)flags & (OutOfBand | Peek | DoNotRoute);
        int room = message.NameLength, length = room;
        message.ControlLength = 0;
        message.Flags = 0;
        long answer;
        fixed (SystemBuffer* first = buffers)
        {
            answer = WSARecvFrom(socket, first, (uint)count, out uint received, ref asked, message.Name, room == 0 ? null : &length, 0, 0) == 0
                ? received : -(long)LastError();
        }

        switch (-answer)
        {
            case (long)LinuxErrno.MessageTooLong:
                // (what there is room for of a message is there all the same)
                answer = size;
                message.Flags = Truncated;
                break;
            case (long)LinuxErrno.ShutDown:
                answer = 0;
                break;
            case (long)LinuxErrno.ConnectionAborted:
                answer = -(long)LinuxErrno.ConnectionReset;
                break;
        }

        if (answer >= 0)
        {
            message.Flags |= (int)(asked & OutOfBand);
            message.NameLength = room == 0 ? 0 : ToLinux(new Span<byte>(message.Name, room), length);
        }

        return answer;
    }

    // ---- Options ----

    protected override Option? SpecialOptionOf(int level, int name) => (level, name) switch
    {
        (6, 2) => new(6, 4, OptionKind.Number), // TCP_MAXSEG
        (6, 4) => new(6, 3, OptionKind.Number), // TCP_KEEPIDLE
        (6, 5) => new(6, 17, OptionKind.Number), // TCP_KEEPINTVL
        (6, 6) => new(6, 16, OptionKind.Number), // TCP_KEEPCNT
        (41, 67) => new(41, 39, OptionKind.Number), // IPV6_TCLASS
        _ => null,
    };

    /// <summary>
    /// SO_REUSEADDR is one of them for a connection: that a port can be bound again whose old connections are not quite
    /// over is so here without it, and with it several could listen at one.
    /// </summary>
    public override bool IsHint(int type, int level, int name) => (type == Stream && level == 1 && name == 2) || base.IsHint(type, level, name);

    protected override long GetLinger(SafeHandle socket, out (int Whether, int Seconds) linger)
    {
        ushort* value = stackalloc ushort[2];
        int length = 2 * sizeof(ushort);
        long answer = GetSystemOption(socket, SocketLevel, Linger, value, ref length);
        linger = (value[0] != 0 ? 1 : 0, value[1]);
        return answer;
    }

    protected override long SetLinger(SafeHandle socket, (int Whether, int Seconds) linger)
    {
        ushort* value = stackalloc ushort[] { linger.Whether != 0 ? (ushort)1 : (ushort)0, (ushort)Math.Clamp(linger.Seconds, 0, ushort.MaxValue) };
        return SetSystemOption(socket, SocketLevel, Linger, value, 2 * sizeof(ushort));
    }

    private const int Linger = 0x80;

    protected override long GetSystemOption(SafeHandle socket, int level, int name, void* value, ref int length) =>
        Answer(getsockopt(socket, level, name, value, ref length));

    protected override long SetSystemOption(SafeHandle socket, int level, int name, void* value, int length) =>
        Answer(setsockopt(socket, level, name, value, length));

    public override long Control(SafeHandle socket, uint request, int* argument)
    {
        const int Readable = 0x4004667f, AtMark = 0x40047307;
        return request switch
        {
            0x541b => Answer(ioctlsocket(socket, Readable, (uint*)argument)), // FIONREAD
            0x8905 => Answer(ioctlsocket(socket, AtMark, (uint*)argument)), // SIOCATMARK
            _ => -(long)LinuxErrno.NotTerminal,
        };
    }

    // ---- Waiting ----

    private const short SystemError = 1, SystemHangUp = 2, SystemInvalid = 4, SystemOutput = 0x10, SystemInput = 0x100, SystemPriority = 0x200;

    public override long Poll(Span<HostKernel.PollEntry> entries, TimeSpan? time)
    {
        Span<SystemPollEntry> asked = entries.Length <= 16 ? stackalloc SystemPollEntry[16] : new SystemPollEntry[entries.Length];
        asked = asked[..entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            // (who asks for the end alone, which is always told, has to ask for something: for urgent bytes)
            short flags = entries[i].Asked;
            asked[i] = new()
            {
                Socket = entries[i].Descriptor,
                Asked = (short)(((flags & HostKernel.PollInput) != 0 ? SystemInput : 0) | ((flags & HostKernel.PollOutput) != 0 ? SystemOutput : 0)
                    | ((flags & (HostKernel.PollInput | HostKernel.PollOutput)) == 0 || (flags & HostKernel.PollPriority) != 0 ? SystemPriority : 0)),
            };
        }

        int result;
        double left = Math.Ceiling(time?.TotalMilliseconds ?? -1);
        fixed (SystemPollEntry* first = asked)
        {
            result = WSAPoll(first, (uint)entries.Length, (int)Math.Min(left, int.MaxValue));
        }

        if (result < 0)
        {
            return Answer(result);
        }

        for (int i = 0; i < entries.Length; i++)
        {
            short found = asked[i].Found;
            entries[i].Found = (short)(((found & SystemInput) != 0 ? HostKernel.PollInput : 0)
                | ((found & SystemPriority) != 0 ? HostKernel.PollPriority : 0)
                | ((found & SystemOutput) != 0 ? HostKernel.PollOutput : 0)
                | ((found & SystemHangUp) != 0 ? HostKernel.PollHangUp : 0)
                | ((found & (SystemError | SystemInvalid)) != 0 ? HostKernel.PollError : 0));
        }

        return result;
    }

    public override short GetEnd(SafeHandle socket, short found, bool isShut, out LinuxErrno error) => GetEndByReading(socket, found, isShut, out error);

    protected override LinuxErrno TakeError(SafeHandle socket)
    {
        const int SocketError = 0x1007;
        int number = 0, length = sizeof(int);
        return GetSystemOption(socket, SocketLevel, SocketError, &number, ref length) < 0 || number == 0 ? LinuxErrno.None : ErrnoOfSystem(number);
    }

    /// <summary>A socket that sends to itself: Windows has no pair of them, and waits for nothing else here.</summary>
    public override long OpenWakeUp(out SafeHandle waits, out SafeHandle wakes)
    {
        const int AddressSize = 16, AddressIsItsOwn = ~4;
        long result = Open(FamilyInternet, Datagram, 0, out var socket);
        waits = wakes = socket;
        if (result < 0)
        {
            return result;
        }

        // (SO_EXCLUSIVEADDRUSE: no other process is to get what is sent to it)
        int on = 1;
        _ = setsockopt(socket, SocketLevel, AddressIsItsOwn, &on, sizeof(int));

        Span<byte> address = stackalloc byte[AddressSize];
        address.Clear();
        (address[0], address[4], address[7]) = (FamilyInternet, 127, 1);
        result = Bind(socket, address);
        result = result < 0 ? result : GetName(socket, ofPeer: false, address, out _);
        result = result < 0 ? result : Connect(socket, address);
        if (result < 0)
        {
            socket.Dispose();
        }

        return result;
    }

    [LibraryImport("ws2_32")]
    private static partial int WSAStartup(ushort version, void* data);

    [LibraryImport("ws2_32", EntryPoint = "WSASocketW", SetLastError = true)]
    private static partial nint WSASocket(int family, int type, int protocol, nint information, uint group, uint flags);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int ioctlsocket(SafeHandle socket, int request, uint* argument);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int WSAIoctl(
        SafeHandle socket, uint request, void* input, uint inputSize, void* output, uint outputSize, out uint returned, nint overlapped, nint completion);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int bind(SafeHandle socket, byte* address, int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int listen(SafeHandle socket, int backlog);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial nint accept(SafeHandle socket, byte* address, ref int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int connect(SafeHandle socket, byte* address, int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int shutdown(SafeHandle socket, int how);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int getsockname(SafeHandle socket, byte* address, ref int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int getpeername(SafeHandle socket, byte* address, ref int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int WSASendTo(
        SafeHandle socket, SystemBuffer* buffers, uint count, out uint sent, uint flags, byte* address, int length, nint overlapped, nint completion);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int WSARecvFrom(
        SafeHandle socket, SystemBuffer* buffers, uint count, out uint received, ref uint flags, byte* address, int* length, nint overlapped, nint completion);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int getsockopt(SafeHandle socket, int level, int name, void* value, ref int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int setsockopt(SafeHandle socket, int level, int name, void* value, int length);

    [LibraryImport("ws2_32", SetLastError = true)]
    private static partial int WSAPoll(SystemPollEntry* entries, uint count, int milliseconds);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);
}
