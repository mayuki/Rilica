using System.Buffers.Binary;
using System.Net;

namespace Rilica.LinuxSyscalls;

/// <summary>An address of the internet with a port, as the sockets of a <see cref="ProgramNetwork"/> have them.</summary>
/// <param name="Address">The address by its bytes, one of IPv4 as IPv6 has it (<c>::ffff:127.0.0.1</c>).</param>
internal readonly record struct NetworkAddress(UInt128 Address, ushort Port)
{
    private const int FamilyInternet6 = SystemSockets.FamilyInternet6;

    // Where the members of struct sockaddr_in and of struct sockaddr_in6 are
    private const int PortAt = 2, InternetAt = 4, Internet6At = 8, InternetSize = 16, Internet6Size = 28;

    private static readonly UInt128 s_internet = (UInt128)0xffff << 32;

    /// <summary>The address of this machine that a socket of a family has, where it says no other.</summary>
    public static NetworkAddress LoopbackOf(bool isInternet, ushort port) => new(isInternet ? s_internet | 0x7f000001 : UInt128.One, port);

    /// <summary>What a socket is bound to that takes what comes to any address.</summary>
    public static NetworkAddress AnyOf(bool isInternet, ushort port) => new(isInternet ? s_internet : UInt128.Zero, port);

    /// <summary>Whether it is one of IPv4.</summary>
    public bool IsInternet => Address >> 32 == 0xffff;

    public bool IsAny => Address == UInt128.Zero || Address == s_internet;

    /// <summary>Whether only this machine has it (<c>127.0.0.0/8</c>, <c>::1</c>).</summary>
    public bool IsLoopback => Address == UInt128.One || Address >> 24 == 0xffff7f;

    /// <summary>What is reached by it: Linux takes no address at all for this machine.</summary>
    public NetworkAddress Reached => IsAny ? LoopbackOf(IsInternet, Port) : this;

    /// <summary>Reads an address of a program's, which is long enough for its family (<c>struct sockaddr_in</c>, <c>sockaddr_in6</c>).</summary>
    public static NetworkAddress Read(ReadOnlySpan<byte> address)
    {
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(address[PortAt..]);
        return BinaryPrimitives.ReadUInt16LittleEndian(address) == FamilyInternet6
            ? new(BinaryPrimitives.ReadUInt128BigEndian(address[Internet6At..]), port)
            : new(s_internet | BinaryPrimitives.ReadUInt32BigEndian(address[InternetAt..]), port);
    }

    /// <summary>Writes it as an address of a family, and answers how long that is.</summary>
    public int Write(Span<byte> address, int family)
    {
        int size = family == FamilyInternet6 ? Internet6Size : InternetSize;
        address[..size].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(address, (ushort)family);
        BinaryPrimitives.WriteUInt16BigEndian(address[PortAt..], Port);
        if (family == FamilyInternet6)
        {
            BinaryPrimitives.WriteUInt128BigEndian(address[Internet6At..], Address);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(address[InternetAt..], (uint)Address);
        }

        return size;
    }

    public IPEndPoint ToEndPoint()
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, Address);
        return new(new IPAddress(IsInternet ? bytes[12..] : bytes), Port);
    }
}
