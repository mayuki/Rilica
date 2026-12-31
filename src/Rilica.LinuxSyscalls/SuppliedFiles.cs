using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Files that programs for Linux open as a matter of course, where the operating system has none by these names: who the user is, which zone the
/// local time is of, where the program itself is. What is in them is what the operating system says when a program asks.
/// </summary>
/// <remarks>
/// A program finds them that has all files of the system (<see cref="LinuxSyscallHost.FileSystemRoot"/>), and cannot change them. Whether something
/// belongs here is decided by what programs do without it: most of the many files that Linux has are read by programs that do as well without them.
/// </remarks>
internal sealed class SuppliedFiles : CustomFileSystem
{
    /// <summary>Where they are, or null for Linux, which has them all.</summary>
    public static readonly MountTable? Table = OperatingSystem.IsLinux() ? null : MakeTable();

    /// <summary>What is by each path. The directories on the way are there by that. It is made for the first that asks: most programs open none of these.</summary>
    private readonly Lazy<Dictionary<string, Func<Supplied?>>> _files;

    private SuppliedFiles(Func<Dictionary<string, Func<Supplied?>>> files) => _files = new(files);

    internal override bool FilesStayAsTheyAre => true;

    /// <summary>A file by its contents, or a symbolic link by what it leads to.</summary>
    private readonly record struct Supplied(byte[]? Contents, string? Target = null)
    {
        public static Supplied Text(string text) => new(Encoding.UTF8.GetBytes(text));

        public static Supplied Link(string target) => new(null, target);
    }

    private static MountTable MakeTable()
    {
        var table = new MountTable();
        AddTo(table, []);
        return table;
    }

    /// <summary>Puts them where nothing else is mounted.</summary>
    /// <param name="taken">The places where an application mounts something, of which it has all that is in them.</param>
    public static void AddTo(MountTable table, List<string[]> taken)
    {
        if (OperatingSystem.IsLinux())
        {
            return;
        }

        Add("proc", new SuppliedFiles(static () => new()
        {
            ["/self/exe"] = static () => Environment.ProcessPath is { } path ? Supplied.Link(PathOf(path)) : null,
            [$"/{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}"] = static () => Supplied.Link("self"),
        }));
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Add("etc", new SuppliedFiles(static () => new()
        {
            ["/group"] = static () => Supplied.Text($"{NameOfUser}:x:{LinuxSyscallHost.OnlyUser}:\nroot:x:0:\nnogroup:x:65534:\n"),
            ["/hosts"] = Keep(NamesOfMachines),
            ["/localtime"] = static () => Supplied.Link(TimeZoneFileSystem.Directory + WindowsTimeZones.NameOfLocal),

            // (the first of a name counts: a user of Windows may be called root)
            ["/passwd"] = static () => Supplied.Text(
                $"{NameOfUser}:x:{LinuxSyscallHost.OnlyUser}:{LinuxSyscallHost.OnlyUser}:{NameOfUser}:/home/{NameOfUser}:/bin/sh\n"
                + "root:x:0:0:root:/root:/bin/sh\n"
                + "nobody:x:65534:65534:nobody:/:/bin/false\n"),
            ["/protocols"] = Keep(static () => FileOfNetwork("protocol")),
            ["/resolv.conf"] = Keep(ServersOfNames),
            ["/services"] = Keep(static () => FileOfNetwork("services")),
        }));

        // (the directory's own path has a colon in it, which ends a field of /etc/passwd)
        Add("home", new SuppliedFiles(static () => new()
        {
            [$"/{NameOfUser}"] = static () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } path ? Supplied.Link(PathOf(path)) : null,
        }));
        Add("usr", new TimeZoneFileSystem());
        Add("var", new SuppliedFiles(static () => new() { ["/tmp"] = static () => Supplied.Link("/tmp") }));

        void Add(string name, ProgramFileSystem files)
        {
            // (as these systems tell the names in their own root: MountTable)
            if (!taken.Exists(names => names is [var first] && first.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                table.Add([name], files);
            }
        }
    }

    /// <summary>The path that a program has for one of the system's.</summary>
    private static string PathOf(string path) =>
        OperatingSystem.IsWindows() && WindowsPaths.Follow([], path, (0, path.Length), out string[] names) == LinuxErrno.None ? "/" + string.Join('/', names) : path;

    // ---- What Windows says ----

    /// <summary>The user of the process. (Windows has no names with what would end a field of <c>/etc/passwd</c>, or be more than one name in a path.)</summary>
    private static string NameOfUser => field ??= Environment.UserName;

    /// <summary>One of the files that Windows has from the first systems with a network, by which its own programs go too.</summary>
    private static Supplied? FileOfNetwork(string name)
    {
        try
        {
            // (some editors of Windows begin a file with a mark, which would be a part of its first word)
            string path = Path.Combine(Environment.SystemDirectory, "drivers", "etc", name);
            return File.Exists(path) ? Supplied.Text(File.ReadAllText(path).Replace("\r", "", StringComparison.Ordinal)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The machines that Windows has a file for. It knows <c>localhost</c> by itself, which is why its file does not say it: a C library looks here alone
    /// for what it finds here.
    /// </summary>
    private static Supplied? NamesOfMachines()
    {
        const string Local = "localhost";
        string text = FileOfNetwork("hosts") is { Contents: { } contents } ? Encoding.UTF8.GetString(contents).TrimEnd('\n') + "\n" : "";
        var known = new HashSet<AddressFamily>();
        foreach (string line in text.Split('\n'))
        {
            string[] words = line.Split('#')[0].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Skip(1).Contains(Local, StringComparer.OrdinalIgnoreCase) && IPAddress.TryParse(words[0], out var address))
            {
                known.Add(address.AddressFamily);
            }
        }

        foreach (var address in (IPAddress[])[IPAddress.Loopback, IPAddress.IPv6Loopback])
        {
            text += known.Contains(address.AddressFamily) ? "" : $"{address} {Local}\n";
        }

        return Supplied.Text(text);
    }

    /// <summary>Has the system asked once for all that a program does with a file at a time: it looks what is there, how long it is, and reads it.</summary>
    private static Func<Supplied?> Keep(Func<Supplied?> ask)
    {
        const long Moment = 1000;
        var alone = new Lock();
        Supplied? kept = null;
        long end = long.MinValue;
        return () =>
        {
            lock (alone)
            {
                if (Environment.TickCount64 >= end)
                {
                    (kept, end) = (ask(), Environment.TickCount64 + Moment);
                }

                return kept;
            }
        };
    }

    /// <summary>
    /// The servers that know the names of machines, for programs that ask these themselves. (The C library asks the system: <see cref="LinuxSyscallHost.SystemNames"/>.)
    /// </summary>
    private static Supplied? ServersOfNames()
    {
        // (a C library takes no more)
        const int MostServers = 3;
        IPInterfaceProperties[] ways;
        try
        {
            ways = [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(static way => way.OperationalStatus == OperationalStatus.Up && way.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(static way => way.GetIPProperties())
                .OrderByDescending(static way => way.GatewayAddresses.Count > 0)];
        }
        catch (NetworkInformationException)
        {
            return null;
        }

        // (Windows names three such addresses where nobody has said any: nothing is there)
        var servers = ways.SelectMany(static way => way.DnsAddresses).Where(static address => !address.IsIPv6SiteLocal).Distinct().Take(MostServers);
        var text = new StringBuilder();
        foreach (var server in servers)
        {
            text.Append(CultureInfo.InvariantCulture, $"nameserver {server}\n");
        }

        string search = string.Join(' ', ways.Select(static way => way.DnsSuffix).Where(static suffix => suffix.Length > 0).Distinct());
        return text.Length == 0 ? null : Supplied.Text(search.Length == 0 ? text.ToString() : $"{text}search {search}\n");
    }

    // ---- What programs find ----

    private Supplied? Find(string path) => _files.Value.TryGetValue(path, out var file) ? file() : null;

    protected override ProgramFileInfo? GetInfo(string path) =>
        Find(path) is { } file ? new() { Length = file.Contents?.Length ?? 0, LinkTarget = file.Target }
        : _files.Value.Keys.Any(each => each.StartsWith(path + "/", StringComparison.Ordinal)) ? new() { IsDirectory = true }
        : null;

    protected override IEnumerable<string> GetNames(string path)
    {
        string directory = path.TrimEnd('/') + "/";
        return _files.Value.Where(each => each.Key.StartsWith(directory, StringComparison.Ordinal) && each.Value() is not null).Select(each => each.Key[directory.Length..].Split('/')[0]);
    }

    protected override Stream OpenFile(string path, FileAccess access) =>
        Find(path) is { Contents: { } contents } ? new MemoryStream(contents, writable: false) : throw new FileNotFoundException(null, path);
}
