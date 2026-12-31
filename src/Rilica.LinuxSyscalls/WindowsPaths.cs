using System.Buffers;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a path of the program's is among the files of Windows, where the program has all of them
/// (<see cref="LinuxSyscallHost.FileSystemRoot"/>) and not those under a directory.
/// </summary>
/// <remarks>
/// The program's <c>/</c> holds the drives (<c>/C:/Users</c>), the shares of other machines (<c>/UNC/server/share</c>),
/// <c>/tmp</c>, the directory for temporary files, which C libraries know by that name, and <c>/dev</c>. A path as Windows writes it is
/// taken as well, since a user and the caller of a library have no other. But what a server is asked for, or an archive
/// has in it, may look the same: a program for Linux has made sure that it leaves no directory as Linux has them, where
/// <c>C:</c> and <c>..\x</c> are names. So a path is read as on Windows only as far as it is known who wrote it
/// (<see cref="WindowsUser.FindIn"/>, <see cref="FindOfCSharp"/>), and there is no file by such a name otherwise.
/// </remarks>
internal static class WindowsPaths
{
    /// <summary>
    /// What the program's root is as a directory of the host. Windows has none that all drives are in; this is what is
    /// put before a path for Windows to take it as it is, which names no directory.
    /// </summary>
    /// <remarks>
    /// All paths of the host's begin so. Windows would leave out a <c>.</c> and spaces at the end of any other, and take
    /// <c>con</c> for a device (before Windows 11, in any directory): a file would have names that a program does not know
    /// for the file's.
    /// </remarks>
    public const string Root = @"\\?\";

    /// <summary>The directory in the program's root that holds the shares of other machines.</summary>
    public const string Shares = "UNC";

    /// <summary>The directory of devices, and the one in it for memory that has a name (<see cref="LinuxSyscallHost.HasOwnNamedMemory"/>).</summary>
    public const string Devices = "dev", NamedMemory = "shm";

    private const string Temporary = "tmp", ByNumber = "fd";
    private const string ShareRoot = Root + Shares, DeviceRoot = $@"{Root}{Devices}\", HostNull = @"\\.\NUL";
    private static readonly string[] s_standard = ["stdin", "stdout", "stderr"];

    /// <summary>The devices of Linux that the program finds. Of these Windows has only the first, by another name, and the terminal.</summary>
    private static readonly Device[] s_devices = [Device.Null, Device.Zero, Device.Full, Device.Random, Device.RandomWithoutWait, Device.Terminal];

    /// <summary>What takes all that is written to it, <c>/dev/null</c>, which users of Windows call <c>nul</c>.</summary>
    public static readonly string[] NullDevice = [Devices, Device.Null.Name];

    /// <summary>What no name of a file has in it: Windows would read more into the path, or a pattern.</summary>
    private static readonly SearchValues<char> s_notInNames = SearchValues.Create(
        [.. Enumerable.Range(0, 32).Select(static control => (char)control), '<', '>', ':', '"', '/', '\\', '|', '?', '*']);

    /// <summary>
    /// Whether no file can have a name. One of <c>.</c> and spaces alone is none either: Windows leaves these out at the
    /// end of a path, and may be left with the directory or the one that it is in.
    /// </summary>
    public static bool IsNoName(ReadOnlySpan<char> name) => name.ContainsAny(s_notInNames) || !name.ContainsAnyExcept('.', ' ');

    /// <summary>Whether a text begins with the root of a drive, as Windows writes it or with Linux's separator.</summary>
    public static bool BeginsWithDrive(ReadOnlySpan<char> text) =>
        text is [var drive, ':', .. var rest] && char.IsAsciiLetter(drive) && rest is [] or ['\\' or '/', ..];

    /// <summary>
    /// The part of a library's path that is written as on Windows. Its caller is C# code, which joins paths by a <c>\</c>
    /// (<c>data/db\x.db</c>), so that is all of it; but behind a <c>/</c> no <c>..\</c> is C#'s, which a library that
    /// serves files would not know for a way out of their directory. As a program does, a library may put its directory
    /// before a path of its caller's (<c>/C:/Users/x/C:\data</c>).
    /// </summary>
    public static (int Start, int End) FindOfCSharp(string path, string currentDirectory)
    {
        string before = currentDirectory.TrimEnd('/') + "/";
        int start = path.StartsWith(before, StringComparison.Ordinal) ? before.Length : 0;
        for (int slash = path.IndexOf('/', start); slash >= 0;)
        {
            int next = path.IndexOf('/', slash + 1);
            string name = path[(slash + 1)..(next < 0 ? path.Length : next)];
            if (name != ".." && name.Split('\\').Contains(".."))
            {
                return (start, slash);
            }

            slash = next;
        }

        return (start, path.Length);
    }

    /// <summary>Follows a path name by name from a directory of the program's.</summary>
    /// <param name="written">The part of the path that is written as on Windows.</param>
    /// <param name="parts">The names from the root down, also of what is in no drive (<see cref="LinuxErrno.NoEntry"/>).</param>
    /// <returns><see cref="LinuxErrno.Invalid"/> where no file can have a name in it.</returns>
    public static LinuxErrno Follow(string[] from, string path, (int Start, int End) written, out string[] parts)
    {
        parts = [];
        List<string> names = path[0] == '/' ? [] : [.. from];
        for (int start = 0, next; start <= path.Length; start = next)
        {
            if (start == written.Start)
            {
                // A whole path of Windows' is one wherever it stands
                var text = path.AsSpan(start, written.End - start);
                if (text.StartsWith(@"\\.\"))
                {
                    return LinuxErrno.Invalid;
                }

                bool isAsItIs = text.StartsWith(Root), isShare = !isAsItIs && text.StartsWith(@"\\");
                if (isAsItIs || text is ['\\', ..] || BeginsWithDrive(text))
                {
                    // (with the separators of Windows alone: two of Linux's are one, which a program may well write)
                    names = isShare ? [Shares] : [];
                }

                start += isAsItIs ? Root.Length : 0;
            }

            int end = start;
            while (end < path.Length && path[end] != '/' && (path[end] != '\\' || end < written.Start || end >= written.End))
            {
                end++;
            }

            next = end + 1;
            string name = path[start..end];
            switch (name)
            {
                case "" or ".":
                    break;

                // (a way up that only its reader knows for one: to the program it is the end of a longer name)
                case ".." when end > written.End && start > 0 && path[start - 1] == '\\':
                    return LinuxErrno.Invalid;

                case "..":
                    if (names.Count == 0)
                    {
                        return LinuxErrno.Access;
                    }

                    names.RemoveAt(names.Count - 1);
                    break;

                case [var drive, ':'] when char.IsAsciiLetter(drive) && names.Count == 0:
                    names.Add($"{char.ToUpperInvariant(drive)}:");
                    break;

                default:
                    // (a drive that is not in the root, a stream of a file, a path from a drive's current directory, or
                    // one of Windows that nobody wrote who is known)
                    if (IsNoName(name))
                    {
                        return LinuxErrno.Invalid;
                    }

                    names.Add(name);
                    break;
            }
        }

        parts = [.. names];
        return parts.Length == 0 || IsDrive(parts[0]) || parts[0] is Shares or Temporary || IsOfDevices(parts) ? LinuxErrno.None
            : parts is [Devices, var device, _, ..] && Array.Exists(s_devices, each => each.Name == device) ? LinuxErrno.NotDirectory
            : LinuxErrno.NoEntry;
    }

    private static bool IsDrive(string name) => name is [_, ':'];

    /// <summary>
    /// Whether names are those of <c>/dev</c> or of what is in it. Of the descriptors it has the three that every program
    /// starts with: any other may be somebody's connection, which nobody is to have by a path.
    /// </summary>
    private static bool IsOfDevices(string[] names) =>
        names is [Devices] or [Devices, NamedMemory, ..] or [Devices, ByNumber, "0" or "1" or "2"]
            || (names is [Devices, var name] && (s_standard.Contains(name) || Array.Exists(s_devices, device => device.Name == name)));

    /// <summary>Whether a path is one only here, and none of Linux's: with a <c>\</c>, or a drive that is not where the root holds it.</summary>
    public static bool IsWrittenAsOnWindows(string path)
    {
        string[] names = path.Split('/');
        return path.Contains('\\') || names.Index().Any(name => IsDrive(name.Item) && (name.Index != 1 || names[0].Length > 0 || char.IsAsciiLetterLower(name.Item[0])));
    }

    /// <summary>The host's path of a directory's or a file's, whose names <see cref="Follow"/> gave.</summary>
    /// <remarks>
    /// Windows takes <c>\\?\UNC\server\share</c> for a share. A server and its shares (<c>\\?\UNC\server</c>) are no
    /// directory of its, but the program finds one on the way to a share.
    /// </remarks>
    public static string HostPathOf(string[] parts, string temporary) => parts switch
    {
        [Temporary, .. var names] => AsItIs(temporary).TrimEnd('\\') + '\\' + string.Join('\\', names),
        [Devices, var name] when name == Device.Null.Name => HostNull,
        [Devices, ByNumber, [var number]] => DeviceRoot + s_standard[number - '0'],

        // (the drive alone would be the directory that the process is in there)
        [var drive] when IsDrive(drive) => Root + drive + "\\",
        _ => Root + string.Join('\\', parts),
    };

    /// <summary>Whether a host's path is that of a directory which only the program has (<see cref="HostPathOf"/>).</summary>
    public static bool IsOfTheProgramAlone(string hostPath) =>
        hostPath is Root or Root + Devices || (hostPath.StartsWith(ShareRoot, StringComparison.Ordinal) && hostPath.AsSpan(Root.Length).Count('\\') < 2);

    /// <summary>Whether a host's path is that of what the program finds in <c>/dev</c>, which it can neither make nor take away.</summary>
    public static bool IsDevice(string hostPath) => IsNull(hostPath) || hostPath.StartsWith(DeviceRoot, StringComparison.Ordinal);

    /// <summary>Whether it is what takes all that is written to it.</summary>
    private static bool IsNull(string hostPath) => hostPath == HostNull;

    /// <summary>The device of Linux that a host's path is that of, or null for any other path (<see cref="DescriptorAt"/>).</summary>
    public static Device? DeviceAt(string hostPath) =>
        IsNull(hostPath) ? Device.Null
        : hostPath.StartsWith(DeviceRoot, StringComparison.Ordinal) ? Array.Find(s_devices, device => hostPath.AsSpan(DeviceRoot.Length).SequenceEqual(device.Name))
        : null;

    /// <summary>The descriptor of the program's that such a path is that of (<c>/dev/stdout</c>, <c>/dev/fd/1</c>), or null for a device.</summary>
    public static int? DescriptorAt(string hostPath) =>
        hostPath.StartsWith(DeviceRoot, StringComparison.Ordinal) && DeviceAt(hostPath) is null ? Array.IndexOf(s_standard, hostPath[DeviceRoot.Length..]) : null;

    /// <summary>A whole path of the host's for Windows to take as it is.</summary>
    public static string AsItIs(string path) =>
        path.StartsWith(Root, StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? ShareRoot + path[1..]
        : Root + path;

    /// <summary>
    /// The path by which other programs know what is at one of the host's (<c>C:\data</c>), or null where Windows would
    /// take that for another: they could not open a file by such a name, nor delete it.
    /// </summary>
    public static string? OfOtherPrograms(string hostPath)
    {
        string path = hostPath.StartsWith(ShareRoot + "\\", StringComparison.Ordinal) ? "\\" + hostPath[ShareRoot.Length..]
            : hostPath.StartsWith(Root, StringComparison.Ordinal) ? hostPath[Root.Length..]
            : hostPath;

        // (.NET would put long names in place of short ones, which other programs know as well)
        string asked = path.Replace('~', '-');
        return asked.Length > 0 && Path.GetFullPath(asked) == asked ? path : null;
    }

    /// <summary>What is in such a directory, as far as that can be told.</summary>
    public static IEnumerable<string> EntriesOf(string hostPath) => hostPath switch
    {
        Root => [.. DriveInfo.GetDrives().Select(static drive => drive.Name[..2]), Shares, Devices, Temporary],
        Root + Devices => [.. s_devices.Select(static device => device.Name), .. s_standard, NamedMemory],
        _ => [],
    };
}
