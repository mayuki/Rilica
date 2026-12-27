using System.Net;
using System.Net.Sockets;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The names of machines as the operating system finds them for any of its programs: by its own list of hosts, by the
/// servers that it was told of, and by whatever else it asks. What is not found is an error
/// (<see cref="SocketException"/>).
/// </summary>
internal class SystemNames
{
    /// <summary>The name of this machine.</summary>
    public virtual string MachineName => Dns.GetHostName();

    /// <summary>The addresses that a name stands for, in the order in which the system would try them.</summary>
    /// <param name="family">The family of the addresses, or <see cref="AddressFamily.Unspecified"/> for any.</param>
    public virtual IPAddress[] FindAddresses(string name, AddressFamily family) => Dns.GetHostAddresses(name, family);

    /// <inheritdoc cref="FindAddresses(string, AddressFamily)"/>
    /// <param name="canonicalName">The name that the name is another one for, or the same.</param>
    public virtual IPAddress[] FindAddresses(string name, AddressFamily family, out string canonicalName)
    {
        var entry = Dns.GetHostEntry(name, family);
        canonicalName = entry.HostName;
        return entry.AddressList;
    }

    /// <summary>The name of the machine that has an address.</summary>
    public virtual string FindName(IPAddress address) => Dns.GetHostEntry(address).HostName;
}
