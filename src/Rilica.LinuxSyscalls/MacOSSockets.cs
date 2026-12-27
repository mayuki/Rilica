using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>The sockets of macOS on Arm64.</summary>
internal sealed unsafe partial class MacOSSockets : BsdSockets
{
    private const int SocketLevel = 0xffff, Interrupted = 4;

    /// <summary><c>struct msghdr</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MessageHeader
    {
        public byte* Name;
        public int NameLength;
        public HostKernel.Buffer* Buffers;
        public int BufferCount;
        public byte* Control;
        public int ControlLength, Flags;
    }

    protected override int SystemFamilyInternet6 => 30;

    private static bool IsInterrupted(nint result) => result == -1 && Marshal.GetLastPInvokeError() == Interrupted;

    private static long Answer(nint result) => result == -1 ? -(long)HostKernel.ErrnoOf(Marshal.GetLastPInvokeError())! : result;

    /// <summary>Has a new socket be as all are here: one that never waits, that no other program gets, and that sends no signal.</summary>
    private static long Take(int result, out SafeHandle socket)
    {
        const int SetDescriptorFlags = 2, SetStatusFlags = 4, CloseOnExecute = 1, NonBlocking = 4, NoSignal = 0x1022;
        long answer = Answer(result);
        socket = new SafeFileHandle(result, ownsHandle: true);
        if (answer < 0)
        {
            return answer;
        }

        int on = 1;
        _ = fcntl(socket, SetDescriptorFlags, 0, 0, 0, 0, 0, 0, CloseOnExecute);
        _ = fcntl(socket, SetStatusFlags, 0, 0, 0, 0, 0, 0, NonBlocking);
        _ = setsockopt(socket, SocketLevel, NoSignal, &on, sizeof(int));
        return 0;
    }

    public override long Open(int family, int type, int protocol, out SafeHandle socket)
    {
        int systemFamily = SystemFamilyOf(family);
        if (systemFamily < 0)
        {
            socket = new SafeFileHandle();
            return -(long)LinuxErrno.FamilyNotSupported;
        }

        long answer;
        lock (HostKernel.Starting)
        {
            answer = Take(MacOSSockets.socket(systemFamily, type, protocol), out socket);
        }

        if (answer >= 0 && family == FamilyUnix)
        {
            // As much as Linux has: a message can be no longer than what there is room for, which is 2 KiB here
            const int SendBuffer = 0x1001, ReceiveBuffer = 0x1002;
            int size = 212992;
            _ = setsockopt(socket, SocketLevel, SendBuffer, &size, sizeof(int));
            _ = setsockopt(socket, SocketLevel, ReceiveBuffer, &size, sizeof(int));
        }

        return answer;
    }

    // ---- Addresses ----

    /// <summary>Makes an address of Linux' one of the system's, whose family is one byte, after one for the length, and answers its length.</summary>
    private int ToSystem(ReadOnlySpan<byte> address, Span<byte> room)
    {
        int size = CopyAddress(address, room);
        if (size >= sizeof(ushort))
        {
            int family = SystemFamilyOf(MemoryMarshal.Read<ushort>(address));
            room[0] = (byte)size;
            room[1] = family < 0 ? byte.MaxValue : (byte)family;
        }

        return size;
    }

    private int ToLinux(Span<byte> address, int length) => ToLinux(address, length, address.Length > 1 ? address[1] : 0);

    public override long Bind(SafeHandle socket, ReadOnlySpan<byte> address)
    {
        if (HasHiddenName(address))
        {
            return -(long)LinuxErrno.AddressNotAvailable;
        }

        Span<byte> room = stackalloc byte[MaximumAddress];
        int size = ToSystem(address, room);
        fixed (byte* start = room)
        {
            return Answer(bind(socket, start, size));
        }
    }

    public override long Listen(SafeHandle socket, int backlog) => Answer(listen(socket, backlog));

    public override long Accept(SafeHandle socket, Span<byte> address, out int length, out SafeHandle accepted)
    {
        long answer;
        fixed (byte* start = address)
        {
            // (none of these sockets waits)
            lock (HostKernel.Starting)
            {
                int result;
                do
                {
                    length = address.Length;
                    result = accept(socket, start, ref length);
                }
                while (IsInterrupted(result));

                answer = Take(result, out accepted);
            }
        }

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
        int size = ToSystem(address, room);
        fixed (byte* start = room)
        {
            int result = connect(socket, start, size);

            // (the attempt goes on)
            return IsInterrupted(result) ? -(long)LinuxErrno.InProgress : Answer(result);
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

    public override long Send(SafeHandle socket, ref HostKernel.Message message, int flags)
    {
        const int WrongType = 41;
        var to = new ReadOnlySpan<byte>(message.Name, message.NameLength);
        if (HasHiddenName(to))
        {
            return -(long)LinuxErrno.ConnectionRefused;
        }

        Span<byte> room = stackalloc byte[MaximumAddress];
        int size = ToSystem(to, room);
        fixed (byte* name = room)
        {
            var header = new MessageHeader
            {
                Name = message.Name is null ? null : name,
                NameLength = size,
                Buffers = message.Buffers,
                BufferCount = (int)message.BufferCount,
            };
            nint result;
            do
            {
                result = sendmsg(socket, &header, flags & (OutOfBand | DoNotRoute));

                // (a connection that is just being closed by the other side says that it is of another type, and the next
                // time that it is closed)
            }
            while (IsInterrupted(result) || (result == -1 && Marshal.GetLastPInvokeError() == WrongType && message.Name is null));

            return Answer(result);
        }
    }

    public override long Receive(SafeHandle socket, ref HostKernel.Message message, int flags)
    {
        const int SystemTruncated = 0x10;
        MessageHeader header;
        nint result;
        do
        {
            header = new MessageHeader
            {
                Name = message.Name,
                NameLength = message.NameLength,
                Buffers = message.Buffers,
                BufferCount = (int)message.BufferCount,
            };
            result = recvmsg(socket, &header, flags & (OutOfBand | Peek | DoNotRoute));
        }
        while (IsInterrupted(result));

        long answer = Answer(result);
        if (answer >= 0)
        {
            message.NameLength = ToLinux(new Span<byte>(message.Name, message.NameLength), header.NameLength);
            message.ControlLength = 0;
            message.Flags = (header.Flags & OutOfBand) | ((header.Flags & SystemTruncated) != 0 ? Truncated : 0);
        }

        return answer;
    }

    // ---- Options ----

    protected override Option? SpecialOptionOf(int level, int name) => (level, name) switch
    {
        (1, 15) => new(SocketLevel, 0x200, OptionKind.Flag), // SO_REUSEPORT
        (1, 18) => new(SocketLevel, 0x1004, OptionKind.Number), // SO_RCVLOWAT
        (6, 2) => new(6, 2, OptionKind.Number), // TCP_MAXSEG
        (6, 4) => new(6, 0x10, OptionKind.Number), // TCP_KEEPIDLE
        (6, 5) => new(6, 0x101, OptionKind.Number), // TCP_KEEPINTVL
        (6, 6) => new(6, 0x102, OptionKind.Number), // TCP_KEEPCNT
        (41, 67) => new(41, 36, OptionKind.Number), // IPV6_TCLASS
        _ => null,
    };

    /// <summary>SO_LINGER_SEC: SO_LINGER is not in seconds here.</summary>
    private const int LingerInSeconds = 0x1080;

    protected override long GetLinger(SafeHandle socket, out (int Whether, int Seconds) linger)
    {
        int* value = stackalloc int[2];
        int length = 2 * sizeof(int);
        long answer = GetSystemOption(socket, SocketLevel, LingerInSeconds, value, ref length);
        linger = (value[0] != 0 ? 1 : 0, value[1]);
        return answer;
    }

    protected override long SetLinger(SafeHandle socket, (int Whether, int Seconds) linger)
    {
        int* value = stackalloc int[] { linger.Whether, linger.Seconds };
        return SetSystemOption(socket, SocketLevel, LingerInSeconds, value, 2 * sizeof(int));
    }

    protected override long GetSystemOption(SafeHandle socket, int level, int name, void* value, ref int length) =>
        Answer(getsockopt(socket, level, name, value, ref length));

    protected override long SetSystemOption(SafeHandle socket, int level, int name, void* value, int length) =>
        Answer(setsockopt(socket, level, name, value, length));

    public override long Control(SafeHandle socket, uint request, int* argument)
    {
        // SO_NREAD, of which a message is the first alone, and SO_NWRITE
        const int Readable = 0x1020, NotYetSent = 0x1024;
        const uint AtMark = 0x40047307;
        int length = sizeof(int);
        return request switch
        {
            0x541b => GetSystemOption(socket, SocketLevel, Readable, argument, ref length), // FIONREAD
            0x8905 => Answer(ioctl(socket, AtMark, 0, 0, 0, 0, 0, 0, argument)), // SIOCATMARK
            0x5411 => GetSystemOption(socket, SocketLevel, NotYetSent, argument, ref length), // TIOCOUTQ
            _ => -(long)LinuxErrno.NotTerminal,
        };
    }

    // ---- Waiting ----

    // (the numbers of what is found are those of Linux, as far as they are used here)

    public override long Poll(Span<HostKernel.PollEntry> entries, TimeSpan? time)
    {
        const short Known = HostKernel.PollInput | HostKernel.PollPriority | HostKernel.PollOutput;
        foreach (ref var entry in entries)
        {
            // The end is told to who asks for something to read, or for the end by the system's own flag for it
            short asked = entry.Asked;
            entry.Asked = (short)((asked & Known) | ((asked & PollEnd) != 0 ? HostKernel.PollHangUp : 0));
            entry.Found = 0;
        }

        int result;
        var deadline = new Deadline(time);
        fixed (HostKernel.PollEntry* first = entries)
        {
            do
            {
                double left = Math.Ceiling(deadline.Left?.TotalMilliseconds ?? -1);
                result = poll(first, (uint)entries.Length, (int)Math.Min(left, int.MaxValue));
            }
            while (IsInterrupted(result));
        }

        return Answer(result);
    }

    public override short GetEnd(SafeHandle socket, short found, bool isShut, out LinuxErrno error) => GetEndByHalves(socket, found, out error);

    protected override LinuxErrno TakeError(SafeHandle socket)
    {
        const int SocketError = 0x1007;
        int number = 0, length = sizeof(int);
        return GetSystemOption(socket, SocketLevel, SocketError, &number, ref length) < 0 || number == 0 ? LinuxErrno.None : HostKernel.ErrnoOf(number)!.Value;
    }

    public override long OpenWakeUp(out SafeHandle waits, out SafeHandle wakes)
    {
        int* ends = stackalloc int[] { -1, -1 };
        lock (HostKernel.Starting)
        {
            long answer = Answer(socketpair(FamilyUnix, Stream, 0, ends));
            if (answer < 0)
            {
                waits = wakes = new SafeFileHandle();
                return answer;
            }

            Take(ends[0], out waits);
            Take(ends[1], out wakes);
            return 0;
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socket(int family, int type, int protocol);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socketpair(int family, int type, int protocol, int* ends);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int bind(SafeHandle socket, byte* address, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int listen(SafeHandle socket, int backlog);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int accept(SafeHandle socket, byte* address, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int connect(SafeHandle socket, byte* address, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shutdown(SafeHandle socket, int how);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getsockname(SafeHandle socket, byte* address, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getpeername(SafeHandle socket, byte* address, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint sendmsg(SafeHandle socket, MessageHeader* message, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint recvmsg(SafeHandle socket, MessageHeader* message, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getsockopt(SafeHandle socket, int level, int name, void* value, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsockopt(SafeHandle socket, int level, int name, void* value, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(HostKernel.PollEntry* entries, uint count, int milliseconds);

    // The last argument of these two is one that the C function does not name, and such ones are on the stack here: the
    // numbers before it take the registers that are left
    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeHandle socket, int command, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, nint argument);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(SafeHandle socket, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, void* argument);
}
