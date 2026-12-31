using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// Sockets.
public sealed partial class LinuxSyscallHost
{
    private const int FamilyUnix = 1, SocketLevel = 1;

    /// <summary>The largest address of any family (<c>struct sockaddr_storage</c>).</summary>
    private const int MaximumAddress = 128;

    /// <summary>Where the path begins in an address of a socket that has one (<c>struct sockaddr_un</c>).</summary>
    private const int PathAt = 2;

    /// <summary>The size of an address of IPv4, which is the smaller one of the internet's (<c>struct sockaddr_in</c>).</summary>
    private const int InternetSize = 16;

    /// <summary>What the program has bound a socket to, where that is a path: its own words, and not the host's path.</summary>
    private sealed class SocketName
    {
        public byte[]? Bound { get; set; }
    }

    /// <summary>
    /// Whether the program has the network of the process: sockets of the internet, and all others that are not between
    /// two ends of the program's own (<c>socketpair</c>) or under a path, which is one of its files; and the names of
    /// machines that the system finds. Without it the program is refused them (<c>EACCES</c>), which is told to
    /// <see cref="Log"/>. No other setting keeps a program from the network, a <see cref="RootDirectory"/> neither.
    /// </summary>
    public bool HasNetwork { get; set; }

    /// <summary>The network inside of the application that the program has in place of this machine's, or null.</summary>
    private ProgramNetwork? Network { get; set; }

    private bool _toldOfNetwork;

    private long RefuseNetwork()
    {
        lock (_lock)
        {
            if (!_toldOfNetwork)
            {
                _toldOfNetwork = true;
                Log($"Rilica.LinuxSyscalls: the program asks for the network, which it does not have (EACCES): {nameof(LinuxSyscallHost)}.{nameof(HasNetwork)} gives it one");
            }
        }

        return Error(LinuxErrno.Access);
    }

    /// <summary>The socket of a descriptor, or what is wrong with it.</summary>
    private LinuxErrno FindSocket(long descriptor, out SystemDescriptor socket)
    {
        lock (_lock)
        {
            var open = Get(descriptor);
            socket = (open as SystemDescriptor)!;
            return open is null ? LinuxErrno.BadDescriptor
                : open is not SystemDescriptor { Kind: SystemKind.Socket } ? LinuxErrno.NotSocket : LinuxErrno.None;
        }
    }

    // (what socket, socketpair and accept4 are told besides are the flags of open: SOCK_NONBLOCK and SOCK_CLOEXEC)

    private long MakeSocket(long family, long type, long protocol)
    {
        // (a network inside of the application knows itself what it has without the system's)
        if (family != FamilyUnix && !HasNetwork && (Network is null || family is not (FamilyInternet or FamilyInternet6)))
        {
            return RefuseNetwork();
        }

        long result = SystemDescriptors.OpenSocket((int)family, (int)type, (int)protocol, out var socket);
        return result < 0 ? result : Allocate(socket!, type);
    }

    private long MakeSocketPair(long family, long type, long protocol, long ends)
    {
        _ = _memory.GetWritableSpan(ends, 2 * sizeof(int));
        long result = SystemDescriptors.OpenSocketPair((int)family, (int)type, (int)protocol, out var first, out var second);
        return result < 0 ? result : AllocatePair(first!, second!, type, ends);
    }

    // ---- Addresses ----

    /// <summary>
    /// Reads an address that the program names, as the system is given it: a path in it is one of the program's, and is
    /// the host's then.
    /// </summary>
    /// <param name="result">Room for one address.</param>
    /// <param name="hostPath">The whole path of the host's, or null for an address that has none.</param>
    /// <param name="directory">
    /// What is to be disposed when the system has been given the address, or null: a path of the host's may be too long for
    /// an address, and begins at its directory then.
    /// </param>
    private LinuxErrno ReadAddress(
        long address, long length, Span<byte> result, out int size, out string? hostPath, out IDisposable? directory, bool isMade = false)
    {
        (hostPath, directory) = (null, null);
        size = 0;
        if (length is < 0 or > MaximumAddress)
        {
            return LinuxErrno.Invalid;
        }

        size = (int)length;
        _memory.GetSpan(address, size).CopyTo(result);
        if (size <= PathAt || BinaryPrimitives.ReadUInt16LittleEndian(result) != FamilyUnix)
        {
            return LinuxErrno.None;
        }

        var name = PathOf(result[..size]);
        if (name.IsEmpty)
        {
            // A name that is no file's, which every process of the system may use
            return HasNetwork ? LinuxErrno.None : (LinuxErrno)(-RefuseNetwork());
        }

        lock (_lock)
        {
            var end = PathEnd.Name;

            // (a new one is not made where a link leads to)
            var errno = Follow(CurrentDirectoryDescriptor, Encoding.UTF8.GetString(name), follows: !isMade, out string[] parts, ref end);
            if (errno != LinuxErrno.None)
            {
                return errno;
            }

            string path = HostPathOf(parts);
            if (IsElsewhere(path, out var files, out string[] names))
            {
                // (there are no sockets in it: none is made, and none is found)
                return isMade ? files.GetStatus(names, out _) == Error(LinuxErrno.NoEntry) ? LinuxErrno.NotPermitted : LinuxErrno.AddressInUse
                    : DirectoryAt(path) is LinuxErrno.None or LinuxErrno.NotDirectory ? LinuxErrno.ConnectionRefused : LinuxErrno.NoEntry;
            }

            if (isMade && IsReadOnly(parts))
            {
                return IsThere(path) || IsLink(path) ? LinuxErrno.AddressInUse : LinuxErrno.ReadOnly;
            }

            hostPath = OperatingSystem.IsWindows() ? WindowsPaths.OfOtherPrograms(path) : path;
            if (hostPath is null)
            {
                return LinuxErrno.Invalid;
            }
        }

        string shortPath = hostPath;
        if (Encoding.UTF8.GetByteCount(hostPath) >= HostKernel.MaximumSocketPath)
        {
            long entered = HostKernel.EnterDirectory(Path.GetDirectoryName(hostPath)!, out string prefix, out directory);
            if (entered < 0)
            {
                return (LinuxErrno)(-entered);
            }

            shortPath = prefix + Path.GetFileName(hostPath);
            if (Encoding.UTF8.GetByteCount(shortPath) >= HostKernel.MaximumSocketPath)
            {
                directory!.Dispose();
                return LinuxErrno.NameTooLong;
            }
        }

        size = WritePath(shortPath, result);
        return LinuxErrno.None;
    }

    /// <summary>The path of an address of a socket that has one, without the zero that ends it.</summary>
    private static ReadOnlySpan<byte> PathOf(ReadOnlySpan<byte> address)
    {
        var path = address[PathAt..];
        int end = path.IndexOf((byte)0);
        return end < 0 ? path : path[..end];
    }

    /// <summary>Puts a path in an address, and returns how long that is.</summary>
    private static int WritePath(string path, Span<byte> address)
    {
        int size = PathAt + Encoding.UTF8.GetBytes(path, address[PathAt..]);
        address[size] = 0;
        return size + 1;
    }

    /// <summary>
    /// Writes an address to where the program says, as much of it as the program has room for, and how long it is. A path
    /// in it is the host's, and is the program's then; one that is not under the program's root is left out.
    /// </summary>
    /// <param name="address">The address, in room for one that a path can be put in.</param>
    private void WriteAddress(Span<byte> address, int size, long to, long lengthAt)
    {
        if (to == 0)
        {
            return;
        }

        if (size > PathAt && address.Length >= size && BinaryPrimitives.ReadUInt16LittleEndian(address) == FamilyUnix
            && PathOf(address[..size]) is { IsEmpty: false } name && _mounts?.PathOf(Encoding.UTF8.GetString(name)) is { } mounted)
        {
            size = Encoding.UTF8.GetByteCount(mounted) < address.Length - PathAt ? WritePath(mounted, address) : PathAt;
        }
        else if (size > PathAt && address.Length >= size && BinaryPrimitives.ReadUInt16LittleEndian(address) == FamilyUnix
            && PathOf(address[..size]) is { IsEmpty: false } path && _root != FileSystemRoot)
        {
            string hostPath = Encoding.UTF8.GetString(path), root = _root + Path.DirectorySeparatorChar;
            size = _root is not null && hostPath.StartsWith(root, StringComparison.Ordinal)
                ? WritePath(hostPath[(root.Length - 1)..].Replace(Path.DirectorySeparatorChar, '/'), address) : PathAt;
        }

        var length = _memory.GetWritableSpan(lengthAt, sizeof(int));
        int room = BinaryPrimitives.ReadInt32LittleEndian(length);
        ArgumentOutOfRangeException.ThrowIfNegative(room);
        int written = Math.Min(Math.Min(room, size), address.Length);
        address[..written].CopyTo(_memory.GetWritableSpan(to, written));
        BinaryPrimitives.WriteInt32LittleEndian(length, size);
    }

    private long BindSocket(long descriptor, long address, long length)
    {
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (length == PathAt && !HasNetwork)
        {
            // An address with no name in it has Linux choose one that every process of the system may use
            return RefuseNetwork();
        }

        Span<byte> bytes = stackalloc byte[MaximumAddress];
        errno = ReadAddress(address, length, bytes, out int size, out string? hostPath, out var directory, isMade: true);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (Network is { } network && IsForMessages(socket) && size >= InternetSize
            && BinaryPrimitives.ReadUInt16LittleEndian(bytes) is FamilyInternet or FamilyInternet6
            && NetworkAddress.Read(bytes).Port is not 0 and var port && !network.IsOfSystem(port))
        {
            return RefusePort(port);
        }

        using (directory)
        {
            long result = socket.Underlying.Bind(bytes[..size]);
            if (result < 0 || hostPath is null)
            {
                return result;
            }
        }

        int mode = ModeOfNew(0x1ff, out bool hasMask);
        if (hasMask && !OperatingSystem.IsWindows())
        {
            HostKernel.SetMode(hostPath, mode);
        }

        // (with one zero at its end, however the program has given it)
        byte[] name = new byte[MaximumAddress];
        _memory.GetSpan(address, (int)length).CopyTo(name);
        socket.Name.Bound = name[..(PathAt + PathOf(name).Length + 1)];
        return 0;
    }

    private static unsafe bool IsForMessages(SystemDescriptor socket)
    {
        const int SocketType = 3;
        int type = 0, length = sizeof(int);
        return socket.Underlying.GetOption(SocketLevel, SocketType, &type, ref length) >= 0 && type == SystemSockets.Datagram;
    }

    /// <summary>
    /// Refuses a port for messages (UDP) where the program has a network of its own: that has none, and the system's would be
    /// open to others though nobody has said so.
    /// </summary>
    private long RefusePort(int port)
    {
        Log($"Rilica.LinuxSyscalls: the program asks for the UDP port {port}, which a {nameof(ProgramNetwork)} does not have (EACCES): "
            + $"{nameof(ProgramNetwork)}.{nameof(ProgramNetwork.SystemPorts)} gives it that of the system");
        return Error(LinuxErrno.Access);
    }

    private long ConnectSocket(long descriptor, long address, long length)
    {
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        Span<byte> bytes = stackalloc byte[MaximumAddress];
        errno = ReadAddress(address, length, bytes, out int size, out _, out var directory);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        using (directory)
        {
            return socket.Underlying.Connect(bytes[..size]);
        }
    }

    private long ListenOnSocket(long descriptor, long backlog)
    {
        var errno = FindSocket(descriptor, out var socket);
        return errno != LinuxErrno.None ? Error(errno) : socket.Underlying.Listen((int)backlog);
    }

    private long AcceptConnection(long descriptor, long address, long lengthAt, long flags)
    {
        if ((flags & ~(OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        lock (_lock)
        {
            if ((ulong)FirstFree(0) >= _descriptorLimit)
            {
                // (the connection is left where it is, until there is a number for it)
                return Error(LinuxErrno.TooManyOpenFiles);
            }
        }

        Span<byte> bytes = stackalloc byte[MaximumAddress];
        long result = socket.Underlying.Accept(bytes, out int size, (flags & OpenNonBlocking) != 0, out var accepted);
        if (result < 0)
        {
            return result;
        }

        try
        {
            WriteAddress(bytes, size, address, lengthAt);
        }
        catch
        {
            accepted!.Close();
            throw;
        }

        // (it has the name of the one that it was accepted on)
        return Allocate(accepted!, flags, new SocketName { Bound = socket.Name.Bound });
    }

    private long GetSocketName(long descriptor, long address, long lengthAt, bool ofPeer)
    {
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        Span<byte> bytes = stackalloc byte[MaximumAddress];
        long result = socket.Underlying.GetName(ofPeer, bytes, out int size);
        if (result < 0)
        {
            return result;
        }

        if (!ofPeer && socket.Name.Bound is { } name)
        {
            var length = _memory.GetWritableSpan(lengthAt, sizeof(int));
            int room = BinaryPrimitives.ReadInt32LittleEndian(length);
            ArgumentOutOfRangeException.ThrowIfNegative(room);
            _memory.Write(address, name.AsSpan(0, Math.Min(room, name.Length)));
            BinaryPrimitives.WriteInt32LittleEndian(length, name.Length);
            return 0;
        }

        WriteAddress(bytes, size, address, lengthAt);
        return 0;
    }

    private long ShutSocketDown(long descriptor, long how)
    {
        var errno = FindSocket(descriptor, out var socket);
        return errno != LinuxErrno.None ? Error(errno) : socket.Underlying.Shutdown((int)how);
    }

    // ---- Options ----

    /// <summary>
    /// Whether an option of a socket is one whose value has nothing in it but numbers and addresses of the network. The
    /// system would follow a pointer that is in one, and take the number of a descriptor for one of its own; so what is not
    /// known here is refused.
    /// </summary>
    private static bool IsKnownOption(long level, long name) => level switch
    {
        // But for SO_ATTACH_FILTER, _BPF, _REUSEPORT_CBPF and _REUSEPORT_EBPF, and SO_PEERNAME, whose path is the host's
        SocketLevel => name is > 0 and <= 75 and not (26 or 28 or 50 or 51 or 52),

        // But for those that get a list of addresses, by what is in it already (IP_MSFILTER, MCAST_MSFILTER); those of
        // iptables come after them
        0 => name is > 0 and < 64 and not (41 or 48),
        41 => name is > 0 and <= 80 and not (48 or 64 or 65 or 68 or 69),

        // But for TCP_ZEROCOPY_RECEIVE
        6 => name is > 0 and < 38 and not 35,
        17 => name is 1 or (>= 100 and <= 104),

        // ICMPV6_FILTER, ICMP_FILTER, and what a netlink socket is told
        58 or 255 => name is 1,
        270 => name is > 0 and <= 12,
        _ => false,
    };

    /// <summary>
    /// Whether an option gives a socket a name of Linux's choice, which every process of the system may use, when it
    /// sends or connects (<c>SO_PASSCRED</c>).
    /// </summary>
    private static bool NamesTheSocket(long level, long name) => level == SocketLevel && name == 16;

    private unsafe long SetSocketOption(long descriptor, long level, long name, long value, long length)
    {
        var errno = FindSocket(descriptor, out var socket);
        return errno != LinuxErrno.None ? Error(errno)
            : (int)length < 0 ? Error(LinuxErrno.Invalid)
            : !IsKnownOption((int)level, (int)name) ? Error(LinuxErrno.NoSuchOption)
            : NamesTheSocket((int)level, (int)name) && !HasNetwork ? RefuseNetwork()
            : socket.Underlying.SetOption((int)level, (int)name, _memory.PointerTo(value, (int)length, writes: false), (int)length);
    }

    /// <summary>The most bytes that the value of an option is known to have.</summary>
    private const int MaximumOption = 4096;

    private unsafe long GetSocketOption(long descriptor, long level, long name, long value, long lengthAt)
    {
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        int length = _memory.ReadInt32(lengthAt);
        if (length < 0 || !IsKnownOption((int)level, (int)name))
        {
            return Error(length < 0 ? LinuxErrno.Invalid : LinuxErrno.NoSuchOption);
        }

        // (the program may say that it has more room than there is at the place)
        Span<byte> room = stackalloc byte[Math.Min(length, MaximumOption)];
        if ((level, name) is (41, 32))
        {
            // IPV6_FLOWLABEL_MGR, which is asked by what is at the place
            _memory.GetSpan(value, room.Length).CopyTo(room);
        }

        length = room.Length;
        long result;
        fixed (byte* start = room)
        {
            result = socket.Underlying.GetOption((int)level, (int)name, start, ref length);
        }

        if (result >= 0)
        {
            _memory.Write(value, room[..Math.Min(length, room.Length)]);
            BinaryPrimitives.WriteInt32LittleEndian(_memory.GetWritableSpan(lengthAt, sizeof(int)), length);
        }

        return result;
    }

    // ---- Messages ----

    private unsafe long SendTo(long descriptor, long buffer, long length, long flags, long address, long addressLength)
    {
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        int size = (int)Math.Clamp(length, 0, MaximumTransfer);
        var part = new HostKernel.Buffer(_memory.PointerTo(buffer, size, writes: false), (nuint)size);
        var message = new HostKernel.Message { Buffers = &part, BufferCount = 1 };
        return Send(socket, ref message, address, address == 0 ? 0 : (int)addressLength, flags);
    }

    /// <summary>Sends a message, to an address if the program names one.</summary>
    private unsafe long Send(SystemDescriptor socket, ref HostKernel.Message message, long address, int addressLength, long flags)
    {
        if (address == 0)
        {
            return socket.Underlying.Send(ref message, (int)flags);
        }

        Span<byte> bytes = stackalloc byte[MaximumAddress];
        var errno = ReadAddress(address, addressLength, bytes, out int size, out _, out var directory);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        using (directory)
        fixed (byte* name = bytes)
        {
            message.Name = name;
            message.NameLength = size;
            return socket.Underlying.Send(ref message, (int)flags);
        }
    }

    private unsafe long ReceiveFrom(long descriptor, long buffer, long length, long flags, long address, long lengthAt)
    {
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        int size = (int)Math.Clamp(length, 0, MaximumTransfer);
        var part = new HostKernel.Buffer(_memory.PointerTo(buffer, size, writes: true), (nuint)size);
        byte* name = stackalloc byte[MaximumAddress];
        var message = new HostKernel.Message
        {
            Name = address == 0 ? null : name,
            NameLength = address == 0 ? 0 : MaximumAddress,
            Buffers = &part,
            BufferCount = 1,
        };
        long result = socket.Underlying.Receive(ref message, (int)flags);
        if (result >= 0)
        {
            WriteAddress(new Span<byte>(name, MaximumAddress), message.NameLength, address, lengthAt);
        }

        return result;
    }

    // Where the members of struct msghdr are, which is as large on every processor of 64 bits
    private const int MessageNameLength = 8, MessageBuffers = 16, MessageBufferCount = 24, MessageControl = 32, MessageControlLength = 40,
        MessageFlags = 48, MessageSize = 56;

    /// <summary>The most that a program may give or get beside a message (Linux has a limit of its own for what is sent).</summary>
    private const long MaximumControl = 1 << 20;

    private long SendMessage(long descriptor, long message, long flags)
    {
        var errno = FindSocket(descriptor, out var socket);
        return errno != LinuxErrno.None ? Error(errno) : Exchange(socket, message, flags, send: true);
    }

    private long ReceiveMessage(long descriptor, long message, long flags)
    {
        var errno = FindSocket(descriptor, out var socket);
        return errno != LinuxErrno.None ? Error(errno) : Exchange(socket, message, flags, send: false);
    }

    /// <summary>
    /// Several messages, each a <c>struct mmsghdr</c>, until one cannot be had or the time is over, which is looked at
    /// after each: how many there were.
    /// </summary>
    private long ReceiveMessages(long descriptor, long messages, long count, long flags, long time)
    {
        const int Size = 64, LengthAt = MessageSize;
        const long DoNotWait = 0x40, WaitForOne = 0x10000;
        var errno = FindSocket(descriptor, out var socket);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        Int128? wait = null;
        if (time != 0 && (wait = ReadTime(time)) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        long started = _time.GetTimestamp();
        count = Math.Clamp((uint)count, 0, MaximumBuffers);
        for (int i = 0; i < count; i++)
        {
            long result = Exchange(socket, messages + i * (long)Size, flags & ~WaitForOne, send: false);
            if (result < 0)
            {
                return i > 0 ? i : result;
            }

            BinaryPrimitives.WriteInt32LittleEndian(_memory.GetWritableSpan(messages + i * (long)Size + LengthAt, sizeof(int)), (int)result);
            if (wait is { } limit && (Int128)_time.GetElapsedTime(started).Ticks * 100 >= limit)
            {
                return i + 1;
            }

            if ((flags & WaitForOne) != 0)
            {
                flags |= DoNotWait;
            }
        }

        return count;
    }

    /// <summary>Sends or receives one message, with an address and what is beside it (<c>struct msghdr</c>).</summary>
    private unsafe long Exchange(SystemDescriptor socket, long at, long flags, bool send)
    {
        var header = _memory.GetSpan(at, MessageSize);
        long name = BinaryPrimitives.ReadInt64LittleEndian(header), vectors = BinaryPrimitives.ReadInt64LittleEndian(header[MessageBuffers..]);
        int nameLength = name == 0 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(header[MessageNameLength..]);
        long control = BinaryPrimitives.ReadInt64LittleEndian(header[MessageControl..]);
        long controlLength = control == 0 ? 0 : BinaryPrimitives.ReadInt64LittleEndian(header[MessageControlLength..]);
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(header[MessageBufferCount..]);
        if (count > MaximumBuffers)
        {
            return Error(LinuxErrno.MessageTooLong);
        }

        if (nameLength < 0 || controlLength is < 0 or > MaximumControl)
        {
            return Error(nameLength < 0 ? LinuxErrno.Invalid : LinuxErrno.NoBufferSpace);
        }

        Span<HostKernel.Buffer> buffers = count <= 16 ? stackalloc HostKernel.Buffer[16] : new HostKernel.Buffer[count];
        buffers = buffers[..(int)count];
        ReadBuffers(vectors, buffers, areWritten: !send, mayBeCut: !send);
        byte* beside = controlLength == 0 ? null : (byte*)_memory.PointerTo(control, (int)controlLength, writes: !send);
        fixed (HostKernel.Buffer* first = buffers)
        {
            var message = new HostKernel.Message { Buffers = first, BufferCount = (nuint)count, Control = beside, ControlLength = (nuint)controlLength };
            if (send)
            {
                if (TakeDescriptorsFrom(ref message, close: false))
                {
                    // Another process could be given a descriptor so, and this program has none
                    return Error(LinuxErrno.NotSupported);
                }

                return Send(socket, ref message, name, nameLength, flags);
            }

            byte* address = stackalloc byte[MaximumAddress];
            message.Name = name == 0 ? null : address;
            message.NameLength = name == 0 ? 0 : MaximumAddress;
            long result = socket.Underlying.Receive(ref message, (int)flags);
            if (result < 0)
            {
                return result;
            }

            const int ControlTruncated = 8;
            if (TakeDescriptorsFrom(ref message, close: true))
            {
                message.Flags |= ControlTruncated;
            }

            var answer = _memory.GetWritableSpan(at, MessageSize);
            BinaryPrimitives.WriteInt64LittleEndian(answer[MessageControlLength..], (long)message.ControlLength);
            BinaryPrimitives.WriteInt32LittleEndian(answer[MessageFlags..], message.Flags);
            WriteAddress(new Span<byte>(address, MaximumAddress), message.NameLength, name, at + MessageNameLength);
            return result;
        }
    }

    /// <summary>
    /// Looks for descriptors beside a message (<c>SCM_RIGHTS</c>), which are the system's and not the program's. What was
    /// received ends before them then.
    /// </summary>
    /// <param name="close">Whether they are the process's now, and are closed.</param>
    private static unsafe bool TakeDescriptorsFrom(ref HostKernel.Message message, bool close)
    {
        const int Rights = 1, HeaderSize = 16;
        bool found = false;
        var control = new ReadOnlySpan<byte>(message.Control, (int)message.ControlLength);
        for (int at = 0; control.Length - at >= HeaderSize;)
        {
            // (struct cmsghdr: its length with what comes after it, which begins the next at a multiple of 8; its level, its type)
            var entry = control[at..];
            long length = BinaryPrimitives.ReadInt64LittleEndian(entry);
            if (length < HeaderSize || length > entry.Length)
            {
                break;
            }

            if (BinaryPrimitives.ReadInt32LittleEndian(entry[8..]) == SocketLevel && BinaryPrimitives.ReadInt32LittleEndian(entry[12..]) == Rights)
            {
                for (int i = HeaderSize; close && i + sizeof(int) <= length; i += sizeof(int))
                {
                    new SafeFileHandle(BinaryPrimitives.ReadInt32LittleEndian(entry[i..]), ownsHandle: true).Dispose();
                }

                if (!found)
                {
                    message.ControlLength = (nuint)at;
                }

                found = true;
            }

            at += (int)Math.Min((length + 7) & ~7, entry.Length);
        }

        return found;
    }
}
