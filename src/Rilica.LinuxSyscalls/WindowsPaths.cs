namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a path of the program's is among the files of Windows, where the program has all of them
/// (<see cref="LinuxSyscallHost.FileSystemRoot"/>) and not those under a directory.
/// </summary>
/// <remarks>
/// The program's <c>/</c> holds the drives (<c>/C:/Users</c>), the shares of other machines (<c>/UNC/server/share</c>),
/// and <c>/tmp</c>, the directory for temporary files, which C libraries know by that name. A path as Windows writes it is
/// taken as well, since the callers of a library have no other: a name that is a drive begins the path anew wherever it
/// stands, so that <c>C:\data</c> is the same whether the program passes it on as it is or has put the current directory
/// before it, as it does with a path that does not begin with a <c>/</c>.
/// </remarks>
internal static class WindowsPaths
{
    /// <summary>
    /// What the program's root is as a directory of the host. Windows has none that all drives are in; this is what it
    /// puts before a path to take it as it is, which names no directory.
    /// </summary>
    public const string Root = @"\\?\";

    private const string Shares = "UNC", Temporary = "tmp";

    private static readonly char[] s_separators = ['/', '\\'];

    /// <summary>Follows a path name by name from a directory of the program's.</summary>
    public static LinuxErrno Follow(string[] from, string path, out string[] parts)
    {
        parts = [];
        List<string> names = path[0] is '/' or '\\' ? [] : [.. from];
        if (path.StartsWith(Root, StringComparison.Ordinal))
        {
            path = path[Root.Length..];
        }
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // (with the separators of Windows alone: two of Linux's are one, which a program may well write)
            names.Add(Shares);
        }

        foreach (string name in path.Split(s_separators))
        {
            switch (name)
            {
                case "" or ".":
                    break;

                case "..":
                    if (names.Count == 0)
                    {
                        return LinuxErrno.Access;
                    }

                    names.RemoveAt(names.Count - 1);
                    break;

                case [var drive, ':'] when char.IsAsciiLetter(drive):
                    names = [$"{char.ToUpperInvariant(drive)}:"];
                    break;

                default:
                    // (a stream of a file, or a path from a drive's current directory: neither is a file's name)
                    if (name.Contains(':'))
                    {
                        return LinuxErrno.Invalid;
                    }

                    names.Add(name);
                    break;
            }
        }

        if (names.Count > 0 && !IsDrive(names[0]) && names[0] is not (Shares or Temporary))
        {
            return LinuxErrno.NoEntry;
        }

        parts = [.. names];
        return LinuxErrno.None;
    }

    private static bool IsDrive(string name) => name is [_, ':'];

    /// <summary>Whether a path is one only here, and none of Linux's: with a <c>\</c>, or a drive that is not where the root holds it.</summary>
    public static bool IsWrittenAsOnWindows(string path)
    {
        string[] names = path.Split('/');
        return path.Contains('\\') || names.Index().Any(name => IsDrive(name.Item) && (name.Index != 1 || names[0].Length > 0 || char.IsAsciiLetterLower(name.Item[0])));
    }

    /// <summary>The host's path of a directory's or a file's, whose names <see cref="Follow"/> gave.</summary>
    public static string HostPathOf(string[] parts, string temporary) => parts switch
    {
        [] => Root,
        [Temporary, .. var names] => Path.Join(temporary, string.Join('\\', names)),

        // (a server and its shares are no directory of Windows, but the program finds one on the way to a share)
        [Shares] or [Shares, _] => Root + string.Join('\\', parts),
        [Shares, .. var names] => @"\\" + string.Join('\\', names),

        // (the drive alone would be the directory that the process is in there)
        [var drive] => drive + "\\",
        _ => string.Join('\\', parts),
    };

    /// <summary>Whether a host's path is that of a directory which only the program has (<see cref="HostPathOf"/>).</summary>
    public static bool IsOfTheProgramAlone(string hostPath) => hostPath.StartsWith(Root, StringComparison.Ordinal);

    /// <summary>What is in such a directory, as far as that can be told.</summary>
    public static IEnumerable<string> EntriesOf(string hostPath) =>
        hostPath == Root ? [.. DriveInfo.GetDrives().Select(static drive => drive.Name[..2]), Shares, Temporary] : [];
}
