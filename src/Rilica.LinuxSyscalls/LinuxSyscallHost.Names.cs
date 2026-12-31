using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Rilica.LinuxSyscalls;

// The names of machines. Linux has no system call for them: a C library reads /etc/resolv.conf and asks the servers that are
// named there. Where a program has no such file, it asks here (eng/musl/src/network).
public sealed partial class LinuxSyscallHost
{
    /// <summary>No system calls either: <c>RILICA_FIND_ADDRESSES</c> and <c>RILICA_FIND_NAME</c>.</summary>
    private const long AddressesOfName = long.MinValue + 16, NameOfAddress = long.MinValue + 17;

    private const int FamilyInternet = 2, FamilyInternet6 = 10;

    /// <summary>The longest name of a machine, as musl has room for it with the zero that ends it.</summary>
    private const int LongestName = 255;

    /// <summary>The name of the machine to a program that is not to know which one it runs on.</summary>
    private const string OwnName = "rilica";

    /// <summary>Who knows the names: the operating system, until a test sets another.</summary>
    internal SystemNames SystemNames { get; set; } = new();

    /// <summary>An address as musl keeps it (<c>struct address</c> in its <c>lookup.h</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FoundAddress
    {
        public int Family;
        public uint Scope;
        public AddressBytes Bytes;
        public int SortKey;
    }

    [InlineArray(16)]
    private struct AddressBytes
    {
        private byte _first;
    }

    /// <summary>
    /// Whether the program's own files say which servers know the names. On another system than Linux the file of that name,
    /// where there is one, is not what the system's programs go by: macOS has one, and it does not have all.
    /// </summary>
    private bool NamesItsServers
    {
        get
        {
            const string Path = "/etc/resolv.conf";
            lock (_lock)
            {
                if (_mounts is not null)
                {
                    var end = PathEnd.Name;
                    if (Walk([], Path, follows: true, out string[] names, ref end) != LinuxErrno.None)
                    {
                        return false;
                    }

                    if (_mounts.Find(names) is { Files: not SuppliedFiles })
                    {
                        // (it is there for the program alone, on whichever system)
                        return DirectoryAt(HostPathOf(names)) == LinuxErrno.NotDirectory;
                    }
                }

                return (_root != FileSystemRoot || OperatingSystem.IsLinux())
                    && Follow([], Path, out string[] parts) == LinuxErrno.None && IsThere(HostPathOf(parts));
            }
        }
    }

    /// <summary>What is wrong with a question for a name: that the network is not the program's, or that it is to find out itself.</summary>
    private long RefuseNames() => !HasNetwork ? RefuseNetwork() : NamesItsServers ? Error(LinuxErrno.NotImplemented) : 0;

    /// <summary>Finds the addresses that a name stands for: how many it has written, or an error.</summary>
    /// <param name="canonicalName">Where to write the name that this one is another for, or 0.</param>
    private long FindAddresses(long name, long family, long addresses, long count, long canonicalName)
    {
        string text = _memory.ReadCString(name, LongestName + 1);
        bool isOwn = (!HasSurroundings && text.Equals(OwnName, StringComparison.OrdinalIgnoreCase))
            || (Network is not null && text.Equals("localhost", StringComparison.OrdinalIgnoreCase));
        if (!isOwn && RefuseNames() is not 0 and var refusal)
        {
            return refusal;
        }

        var kind = family switch
        {
            FamilyInternet => AddressFamily.InterNetwork,
            FamilyInternet6 => AddressFamily.InterNetworkV6,
            _ => AddressFamily.Unspecified,
        };
        IPAddress[] found;
        string canonical = "";
        try
        {
            // (nobody else knows the machine by that name: this is what a machine has in its /etc/hosts)
            found = isOwn ? [kind == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback]
                : canonicalName == 0 ? SystemNames.FindAddresses(text, kind) : SystemNames.FindAddresses(text, kind, out canonical);
        }
        catch (Exception exception) when (ErrnoOfNames(exception) is { } errno)
        {
            return Error(errno);
        }

        if (kind != AddressFamily.Unspecified)
        {
            // (.NET 10 answers with all addresses for the machine's own name, whichever kind is asked for)
            found = Array.FindAll(found, address => address.AddressFamily == kind);
        }

        if (found.Length == 0)
        {
            return Error(LinuxErrno.NoData);
        }

        int written = (int)Math.Min(found.Length, count);
        var room = MemoryMarshal.Cast<byte, FoundAddress>(_memory.GetWritableSpan(addresses, written * Unsafe.SizeOf<FoundAddress>()));
        for (int i = 0; i < written; i++)
        {
            bool isLong = found[i].AddressFamily == AddressFamily.InterNetworkV6;
            room[i] = new FoundAddress { Family = isLong ? FamilyInternet6 : FamilyInternet, Scope = isLong ? (uint)found[i].ScopeId : 0 };
            found[i].TryWriteBytes(room[i].Bytes, out _);
        }

        if (canonicalName != 0)
        {
            WriteName(canonical, canonicalName, LongestName + 1);
        }

        return written;
    }

    /// <summary>Finds the name of the machine that has an address: 0, or an error.</summary>
    private long FindName(long family, long address, long scope, long name, long size)
    {
        if (RefuseNames() is not 0 and var refusal)
        {
            return refusal;
        }

        var found = family == FamilyInternet6 ? new IPAddress(_memory.GetSpan(address, 16), (uint)scope) : new IPAddress(_memory.GetSpan(address, 4));
        try
        {
            string text = SystemNames.FindName(found.IsIPv4MappedToIPv6 ? found.MapToIPv4() : found);
            return WriteName(text, name, size) ? 0 : Error(LinuxErrno.NoEntry);
        }
        catch (Exception exception) when (ErrnoOfNames(exception) is { } errno)
        {
            return Error(errno);
        }
    }

    /// <summary>Writes a name with the zero that ends it, or nothing where there is not the room for all of it.</summary>
    private bool WriteName(string name, long to, long size)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name + '\0');
        if (bytes.Length > size)
        {
            return false;
        }

        _memory.Write(to, bytes);
        return true;
    }

    /// <summary>What musl is told of a name that is not found. (An argument that .NET refuses is a name that no machine has.)</summary>
    private static LinuxErrno? ErrnoOfNames(Exception exception) => exception switch
    {
        SocketException error => error.SocketErrorCode switch
        {
            SocketError.HostNotFound => LinuxErrno.NoEntry,
            SocketError.NoData => LinuxErrno.NoData,
            SocketError.TryAgain => LinuxErrno.Again,
            _ => LinuxErrno.IO,
        },
        ArgumentException => LinuxErrno.NoEntry,
        _ => null,
    };
}
