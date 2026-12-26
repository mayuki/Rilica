using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What the sockets of macOS and of Windows have in common, which both have from BSD: most numbers of options, and the
/// order of the errors.
/// </summary>
internal abstract unsafe class BsdSockets : SystemSockets
{
    private const int LinuxSocketLevel = 1, SocketLevel = 0xffff, InternetLevel = 0, Internet6Level = 41, TcpLevel = 6;

    /// <summary>What an option's value is.</summary>
    protected enum OptionKind
    {
        Number,

        /// <summary>A number that is 1 or 0 on Linux, and may be another one than 0 elsewhere.</summary>
        Flag,

        /// <summary><c>struct linger</c>, whose members are not of one size.</summary>
        Linger,

        /// <summary>An address of a network's interface, which may be after one of a group (<c>struct in_addr</c>, <c>ip_mreq</c>, <c>ip_mreqn</c>).</summary>
        Interface,

        /// <summary>A group and an interface (<c>struct ip_mreq</c>, <c>ip_mreqn</c>).</summary>
        Membership,

        /// <summary>The same bytes on every system.</summary>
        Bytes,
    }

    protected readonly record struct Option(int Level, int Name, OptionKind Kind);

    /// <summary>The system's number for the addresses of IPv6.</summary>
    protected abstract int SystemFamilyInternet6 { get; }

    protected int SystemFamilyOf(int family) => family switch
    {
        FamilyUnspecified or FamilyUnix or FamilyInternet => family,
        FamilyInternet6 => SystemFamilyInternet6,
        _ => -1,
    };

    protected int FamilyOf(int systemFamily) => systemFamily == SystemFamilyInternet6 ? FamilyInternet6 : systemFamily;

    /// <summary>
    /// Whether an address of Linux' is a name that no file has (<c>AF_UNIX</c>): no other system has them, so that nobody can
    /// have one, and nobody is at one.
    /// </summary>
    protected static bool HasHiddenName(ReadOnlySpan<byte> address)
    {
        const int PathAt = 2;
        return address.Length >= PathAt && BinaryPrimitives.ReadUInt16LittleEndian(address) == FamilyUnix && (address.Length == PathAt || address[PathAt] == 0);
    }

    /// <summary>
    /// Copies an address of Linux', and answers its length. One of the internet is as long as those of its family are then:
    /// Linux takes a longer one too (room for any address), which macOS refuses, and one of IPv6 that is a little shorter.
    /// </summary>
    protected static int CopyAddress(ReadOnlySpan<byte> address, Span<byte> room)
    {
        const int InternetSize = 16, Internet6Size = 28;
        int size = (address.Length < sizeof(ushort) ? FamilyUnspecified : BinaryPrimitives.ReadUInt16LittleEndian(address)) switch
        {
            FamilyInternet => InternetSize,
            FamilyInternet6 => Internet6Size,
            _ => address.Length,
        };
        room[..size].Clear();
        address[..Math.Min(address.Length, size)].CopyTo(room);
        return size;
    }

    /// <summary>
    /// Makes an address of the system's one of Linux', which has the same bytes but for its family, and answers its length:
    /// a path has one zero after it, and one that is none has no bytes.
    /// </summary>
    protected int ToLinux(Span<byte> address, int length, int systemFamily)
    {
        const int PathAt = 2;
        int there = Math.Min(length, address.Length);
        if (there < PathAt)
        {
            return 0;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(address, (ushort)FamilyOf(systemFamily));
        if (systemFamily != FamilyUnix)
        {
            return length;
        }

        int end = address[PathAt..there].IndexOf((byte)0);
        end = end < 0 ? there : PathAt + end;
        if (end == PathAt)
        {
            return PathAt;
        }

        if (end < address.Length)
        {
            address[end++] = 0;
        }

        return end;
    }

    /// <summary>Linux's number for an error that both have at a number from 35 to 65, which on Windows is after 10000.</summary>
    public static LinuxErrno ErrnoOf(int number) => number switch
    {
        35 => LinuxErrno.Again,
        36 => LinuxErrno.InProgress,
        37 => LinuxErrno.Already,

        // (from ENOTSOCK to ECONNREFUSED)
        >= 38 and <= 61 => (LinuxErrno)(number + 50),
        62 => LinuxErrno.TooManyLinks,
        63 => LinuxErrno.NameTooLong,

        // (EHOSTDOWN and EHOSTUNREACH)
        64 or 65 => (LinuxErrno)(number + 48),
        _ => LinuxErrno.IO,
    };

    // ---- Options ----

    /// <summary>The system's own number for an option that the two do not have in common, or null for one that it has not.</summary>
    protected abstract Option? SpecialOptionOf(int level, int name);

    private Option? OptionOf(int level, int name) => (level, name) switch
    {
        (LinuxSocketLevel, 5) => new(SocketLevel, 0x10, OptionKind.Flag), // SO_DONTROUTE
        (LinuxSocketLevel, 6) => new(SocketLevel, 0x20, OptionKind.Flag), // SO_BROADCAST
        (LinuxSocketLevel, 7) => new(SocketLevel, 0x1001, OptionKind.Number), // SO_SNDBUF
        (LinuxSocketLevel, 8) => new(SocketLevel, 0x1002, OptionKind.Number), // SO_RCVBUF
        (LinuxSocketLevel, 9) => new(SocketLevel, 8, OptionKind.Flag), // SO_KEEPALIVE
        (LinuxSocketLevel, 10) => new(SocketLevel, 0x100, OptionKind.Flag), // SO_OOBINLINE
        (LinuxSocketLevel, 2) => new(SocketLevel, 4, OptionKind.Flag), // SO_REUSEADDR
        (InternetLevel, 1) => new(InternetLevel, 3, OptionKind.Number), // IP_TOS
        (InternetLevel, 2) => new(InternetLevel, 4, OptionKind.Number), // IP_TTL
        (InternetLevel, 32) => new(InternetLevel, 9, OptionKind.Interface), // IP_MULTICAST_IF
        (InternetLevel, 33) => new(InternetLevel, 10, OptionKind.Number), // IP_MULTICAST_TTL
        (InternetLevel, 34) => new(InternetLevel, 11, OptionKind.Flag), // IP_MULTICAST_LOOP
        (InternetLevel, 35) => new(InternetLevel, 12, OptionKind.Membership), // IP_ADD_MEMBERSHIP
        (InternetLevel, 36) => new(InternetLevel, 13, OptionKind.Membership), // IP_DROP_MEMBERSHIP
        (Internet6Level, 16) => new(Internet6Level, 4, OptionKind.Number), // IPV6_UNICAST_HOPS
        (Internet6Level, 17) => new(Internet6Level, 9, OptionKind.Number), // IPV6_MULTICAST_IF
        (Internet6Level, 18) => new(Internet6Level, 10, OptionKind.Number), // IPV6_MULTICAST_HOPS
        (Internet6Level, 19) => new(Internet6Level, 11, OptionKind.Flag), // IPV6_MULTICAST_LOOP
        (Internet6Level, 20) => new(Internet6Level, 12, OptionKind.Bytes), // IPV6_JOIN_GROUP
        (Internet6Level, 21) => new(Internet6Level, 13, OptionKind.Bytes), // IPV6_LEAVE_GROUP
        (Internet6Level, 26) => new(Internet6Level, 27, OptionKind.Flag), // IPV6_V6ONLY
        (TcpLevel, 1) => new(TcpLevel, 1, OptionKind.Flag), // TCP_NODELAY
        _ => SpecialOptionOf(level, name),
    };

    /// <summary>
    /// TCP_CORK, TCP_DEFER_ACCEPT and TCP_QUICKACK; SO_PRIORITY and SO_BUSY_POLL; IP_MTU_DISCOVER and IPV6_MTU_DISCOVER.
    /// </summary>
    public override bool IsHint(int type, int level, int name) => (level, name) switch
    {
        (TcpLevel, 3 or 9 or 12) => true,
        (LinuxSocketLevel, 12 or 46) => true,
        (InternetLevel, 10) or (Internet6Level, 23) => true,
        _ => false,
    };

    protected abstract long GetSystemOption(SafeHandle socket, int level, int name, void* value, ref int length);

    protected abstract long SetSystemOption(SafeHandle socket, int level, int name, void* value, int length);

    /// <summary>Reads and writes <c>struct linger</c> of the system's: whether, and for how many seconds.</summary>
    protected abstract long GetLinger(SafeHandle socket, out (int Whether, int Seconds) linger);

    protected abstract long SetLinger(SafeHandle socket, (int Whether, int Seconds) linger);

    public override long GetOption(SafeHandle socket, int level, int name, void* value, ref int length)
    {
        var room = new Span<byte>(value, length);
        if (level == LinuxSocketLevel && name == 13)
        {
            long result = GetLinger(socket, out var linger);
            return result < 0 ? result : Give([linger.Whether, linger.Seconds], room, ref length);
        }

        if (OptionOf(level, name) is not { Kind: not (OptionKind.Membership or OptionKind.Bytes) } option)
        {
            return -(long)LinuxErrno.NoSuchOption;
        }

        // (some that say whether are one byte on Windows)
        int number = 0, size = sizeof(int);
        long answer = GetSystemOption(socket, option.Level, option.Name, &number, ref size);
        return answer < 0 ? answer : Give([option.Kind == OptionKind.Flag && number != 0 ? 1 : number], room, ref length);

        static long Give(ReadOnlySpan<int> numbers, Span<byte> room, ref int length)
        {
            var bytes = MemoryMarshal.AsBytes(numbers);
            length = Math.Min(length, bytes.Length);
            bytes[..length].CopyTo(room);
            return 0;
        }
    }

    public override long SetOption(SafeHandle socket, int level, int name, void* value, int length)
    {
        var given = new ReadOnlySpan<byte>(value, length);
        if (level == LinuxSocketLevel && name == 13)
        {
            return length < 2 * sizeof(int) ? -(long)LinuxErrno.Invalid
                : SetLinger(socket, (MemoryMarshal.Read<int>(given), MemoryMarshal.Read<int>(given[sizeof(int)..])));
        }

        if (OptionOf(level, name) is not { } option)
        {
            return -(long)LinuxErrno.NoSuchOption;
        }

        int number;
        switch (option.Kind)
        {
            case OptionKind.Bytes:
                return SetSystemOption(socket, option.Level, option.Name, value, length);

            case OptionKind.Interface when length >= 4:
                number = InterfaceOf(length switch { >= 12 => given[4..12], >= 8 => given[4..8], _ => given[..4] });
                return SetSystemOption(socket, option.Level, option.Name, &number, sizeof(int));

            case OptionKind.Membership when length >= 8:
                int* membership = stackalloc int[] { MemoryMarshal.Read<int>(given), InterfaceOf(given[4..Math.Min(length, 12)]) };
                return SetSystemOption(socket, option.Level, option.Name, membership, 2 * sizeof(int));

            // (Linux takes one byte for a number of IP's as well)
            case OptionKind.Number or OptionKind.Flag when length >= sizeof(int) || (length > 0 && level == InternetLevel):
                number = length >= sizeof(int) ? MemoryMarshal.Read<int>(given) : given[0];
                return SetSystemOption(socket, option.Level, option.Name, &number, sizeof(int));

            default:
                return -(long)LinuxErrno.Invalid;
        }

        // An interface by its address, or by its number, which both take for an address that begins with 0
        static int InterfaceOf(ReadOnlySpan<byte> given)
        {
            int index = given.Length >= 8 ? MemoryMarshal.Read<int>(given[4..]) : 0;
            return index != 0 ? BinaryPrimitives.ReverseEndianness(index) : MemoryMarshal.Read<int>(given);
        }
    }
}
