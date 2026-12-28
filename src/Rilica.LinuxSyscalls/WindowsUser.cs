using System.Buffers;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What is known to be written by the user of a program, who writes paths as on Windows: the arguments and the
/// environment variables that the program starts with. Nothing that comes to it later says who wrote it.
/// </summary>
/// <remarks>
/// As much of it as can be is told to the program as Linux has it, and need not be known then. For what is known may be
/// asked for by somebody else as well: who starts a server with <c>--key ..\tls\key.pem</c> does not mean that anybody
/// may have <c>/..\tls\key.pem</c>. Any thread may ask once the program has begun.
/// </remarks>
/// <param name="start">The directory that the program starts in.</param>
/// <param name="look">Tells whether a directory (true), a file (false) or nothing (null) of the host's is at a path.</param>
/// <param name="lengthen">
/// Has a path that is followed from a directory with the long names in it for the short ones that Windows makes of them.
/// </param>
/// <param name="isOfAClient">Whether a web server starts the program for somebody (CGI), whose words are among all these.</param>
internal sealed class WindowsUser(string[] start, Func<string[], bool?> look, Func<string[], string, string> lengthen, bool isOfAClient = false)
{
    /// <summary>What a path may be behind in an argument (<c>if=C:\x</c>), and what may be behind it there.</summary>
    private static readonly SearchValues<char> s_before = SearchValues.Create("=@:,;|\"'"), s_behind = SearchValues.Create(",;|\"'");

    private static readonly SearchValues<char> s_inExtensions = SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    /// <summary>
    /// The paths that the program was given as they are, and whether it may make other names of each: of all of an argument,
    /// or of the value of an option.
    /// </summary>
    private readonly Dictionary<string, bool> _texts = [];

    /// <summary>Whether an argument names <c>nul</c>, which is a device in every directory of Windows.</summary>
    public bool NamesNull { get; private set; }

    /// <summary>The servers that somebody has named. The program may come to more of them, so it is its own lock.</summary>
    private readonly HashSet<string> _servers = new(start is [WindowsPaths.Shares, var server, ..] ? [server] : [], StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes the arguments, and tells them as the program is to have them.</summary>
    /// <remarks>
    /// A whole path is one as Linux has it, by which the program knows it for one (<c>C:\data</c> is <c>/C:/data</c>). So
    /// is one from a directory if something is there (<c>..\data</c> is <c>../data</c>), or a file may well be made: else it
    /// may be an expression (<c>.\d</c>). All other text stays as it is, since nobody can tell what it is for: the program may
    /// take a path out of it (<c>if=C:\data</c>), or send it to somebody.
    /// </remarks>
    public string[] TakeArguments(IEnumerable<string> arguments)
    {
        string[] taken = [.. arguments.Select(argument => Take(argument, TakeWhole) ?? argument)];
        if (isOfAClient)
        {
            return taken;
        }

        // A program may look for one file in the directory that another argument names (@"-p C:\www -c conf\x"). A few of
        // these do: all that there are, for each of a thousand arguments, would take longer than the program
        const int MostDirectories = 5;
        string[][] directories = !taken.Any(static argument => argument.AsSpan().ContainsAny('\\', '~')) ? [] :
            [.. taken.SelectMany(static argument => StartsOf(argument).Select(at => argument[at..])).Select(DirectoryAt).OfType<string[]>().Prepend(start).Take(MostDirectories)];
        var isThere = new Dictionary<(string[], string), bool>();
        for (int i = 0; i < taken.Length; i++)
        {
            if (Take(taken[i], value => TakeRelative(value, directories, isThere)) is { } argument)
            {
                taken[i] = argument;
            }
            else
            {
                Remember(taken[i]);
            }
        }

        return taken;

        string[]? DirectoryAt(string path) => LookAt(path, start, out string[] parts) == true ? parts : null;
    }

    /// <summary>
    /// Takes the value of an environment variable, and tells it as the program is to have it. A list (<c>PATH</c>) stays
    /// as it is, and so does a path from a directory.
    /// </summary>
    public string TakeVariable(string value) => TakeWhole(value) ?? value;

    /// <summary>
    /// Where a path may begin that is all of an argument, or of the value of an option in it (<c>-oC:\x</c>,
    /// <c>--file=C:\x</c>), or the file that an argument is in (<c>@C:\x</c>).
    /// </summary>
    private static IEnumerable<int> StartsOf(string argument)
    {
        if (argument is not ['-', ..])
        {
            yield return 0;
            if (argument is ['@', _, ..])
            {
                yield return 1;
            }

            yield break;
        }

        if (argument is [_, not '-', _, ..])
        {
            yield return 2;
        }

        if (argument.IndexOf('=') is > 0 and var equals)
        {
            yield return equals + 1;
        }
    }

    /// <summary>Has a path in an argument written otherwise, or tells null.</summary>
    private static string? Take(string argument, Func<string, string?> write) =>
        StartsOf(argument).Select(at => write(argument[at..]) is { } path ? argument[..at] + path : null).FirstOrDefault(static each => each is not null);

    /// <summary>A whole path as Linux has it, or null for any other text.</summary>
    private string? TakeWhole(string text)
    {
        const string RootOfShares = $@"{WindowsPaths.Root}{WindowsPaths.Shares}\";
        string path = text.StartsWith(RootOfShares, StringComparison.Ordinal) ? @"\\" + text[RootOfShares.Length..]
            : text.StartsWith(WindowsPaths.Root, StringComparison.Ordinal) ? text[WindowsPaths.Root.Length..] : text;
        if (!IsWhole(path) || !IsPath(path))
        {
            return null;
        }

        if (WindowsPaths.BeginsWithDrive(path))
        {
            // (where there is no such drive it is something else: "x:\n")
            return look([$"{char.ToUpperInvariant(path[0])}:"]) == true ? lengthen(start, "/" + path.Replace('\\', '/')) : null;
        }

        string share = path[2..].Replace('\\', '/');
        if (!isOfAClient)
        {
            Add(share[..share.IndexOf('/')]);
        }

        return lengthen(start, $"/{WindowsPaths.Shares}/{share}");
    }

    /// <summary>A path from one of some directories as Linux has it, or null for any other text, and where nothing is there.</summary>
    /// <param name="isThere">Which directories on the way are known to be there, or not to be.</param>
    private string? TakeRelative(string text, string[][] directories, Dictionary<(string[], string), bool> isThere)
    {
        if (!text.AsSpan().ContainsAny('\\', '~') || !IsPath(text) || IsWhole(text))
        {
            return null;
        }

        if (!text.Contains('\\'))
        {
            // (a file's own name may look like a short one, and is meant where the first directory has it)
            return directories.Select(each => lengthen(each, text) is var path && path != text ? path : LookAt(text, each, out _) is not null ? text : null)
                .FirstOrDefault(static path => path is not null) is { } found && found != text ? found : null;
        }

        int end = text.LastIndexOfAny(['\\', '/']) + 1;
        string way = text[..end], name = text[end..];
        return directories.FirstOrDefault(each => IsWayThere(each) && (name.Length == 0 || IsLikeOneToBeMade(name) || LookAt(text, each, out _) is not null)) is { } directory
            ? lengthen(directory, text.Replace('\\', '/')) : null;

        bool IsWayThere(string[] directory) =>
            isThere.TryGetValue((directory, way), out bool known) ? known : isThere[(directory, way)] = LookAt(way, directory, out _) == true;

        // A new name may be no path as well (@".\d", @"src\.c", "tmp\nx"), but for one with an extension. What is not taken
        // for a path is known where the program opens just that; but it would not find other names of its own by that:
        // many files (@"frames\%03d.png"), or what is to be beside one (@"hls\a.m3u8")
        static bool IsLikeOneToBeMade(string name) =>
            Path.GetExtension(name) is ['.', _, ..] extension && extension.AsSpan(1).IndexOfAnyExcept(s_inExtensions) < 0
            && (name.ContainsAny('%', '#') || (char.IsLetterOrDigit(name[0]) && !name.AsSpan().ContainsAny("+()[]{}^$")));
    }

    /// <summary>Keeps what is a path in an argument, for where the program opens a file by it.</summary>
    private void Remember(string argument)
    {
        const int LongestPath = 4096;
        int[] starts = [.. StartsOf(argument)];
        for (int at = 0; at < argument.Length; at++)
        {
            if (starts.Contains(at) || (at > 0 && s_before.Contains(argument[at - 1])))
            {
                string text = argument.Substring(at, Math.Min(argument.Length - at, LongestPath));
                Keep(text, starts.Contains(at));
                if (text.IndexOfAny(s_behind) is > 0 and var end)
                {
                    Keep(text[..end], false);
                }
            }
        }

        void Keep(string text, bool isAll)
        {
            NamesNull |= text.Equals("nul", StringComparison.OrdinalIgnoreCase);

            // (a directory is of no use to the program, which would want what is in it, but it may be to somebody else)
            if ((text.AsSpan().ContainsAny('\\', '~') || IsWhole(text)) && IsPath(text) && HasName(text) && LookAt(text, start, out _) != true)
            {
                // (just what leaves the directory, and nothing beside it, since a server never means to give that)
                _texts[text] = (isAll && !NamesOf(text).Contains("..")) || _texts.GetValueOrDefault(text);
                TakeWhole(text);
            }
        }
    }

    private static string[] NamesOf(string path) => (WindowsPaths.BeginsWithDrive(path) ? path[2..] : path).Split('\\', '/');

    /// <summary>Whether a path has more in it than the way to a directory: <c>..\</c> and <c>C:\</c> name nothing.</summary>
    private static bool HasName(string path) => NamesOf(path).Any(static name => name is not ("" or "." or ".."));

    /// <summary>Whether a path is from a drive or a share.</summary>
    private static bool IsWhole(string path) =>
        (WindowsPaths.BeginsWithDrive(path) && path.Length > 2) || path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>
    /// Whether a text can be a path, from a directory, a drive or a share. One from the root of whichever drive the process
    /// is on (<c>\x</c>) is none here: a <c>\</c> alone begins what is quoted in an argument, too.
    /// </summary>
    private static bool IsPath(string text)
    {
        string[] names = NamesOf(text);
        return text.Length > 0 && !text.Contains(';') && !names.Any(static name => name is not ("" or "." or "..") && WindowsPaths.IsNoName(name))
            && (WindowsPaths.BeginsWithDrive(text) || text[0] is not ('\\' or '/')

                // (with a server and a share, which "\\.\pipe" has not, nor the "\\\\" of an expression)
                || (text.StartsWith(@"\\", StringComparison.Ordinal) && names is [_, _, not ("" or "." or ".."), not ("" or "." or ".."), ..]));
    }

    /// <summary>
    /// Tells what is at a path that the user writes. Of the shares of other machines that is known only where the program
    /// is on one: to ask may take long, and the program may not even want to know.
    /// </summary>
    private bool? LookAt(string path, string[] from, out string[] parts)
    {
        parts = [];
        return path.Length > 0 && WindowsPaths.Follow(from, path, (0, path.Length), out parts) == LinuxErrno.None
            && (parts is not [WindowsPaths.Shares, ..] || (start is [WindowsPaths.Shares, ..] && MayAsk(parts))) ? look(parts) : null;
    }

    /// <summary>
    /// Whether a path leads to no server that nobody named. To ask one is more than to find no file there: Windows tells
    /// it who the user is, and proves it.
    /// </summary>
    public bool MayAsk(string[] parts)
    {
        if (parts is not [WindowsPaths.Shares, var server, ..])
        {
            return true;
        }

        lock (_servers)
        {
            return _servers.Contains(server);
        }
    }

    /// <summary>Takes the server that a link leads to, whose maker has named it.</summary>
    public void TakeServerOf(string[] parts)
    {
        if (parts is [WindowsPaths.Shares, var server, ..])
        {
            Add(server);
        }
    }

    private void Add(string server)
    {
        lock (_servers)
        {
            _servers.Add(server);
        }
    }

    /// <summary>
    /// The part of a path that the user wrote, or nothing: its beginning, or what is behind the name of the directory that
    /// the program started in. For a program may put that before a path that does not begin with a <c>/</c>, since that is
    /// what one from there is to it (<c>/C:/Users/x/..\data</c>).
    /// </summary>
    /// <param name="from">
    /// The directory that the path is followed from. The user has written paths for the one that the program started in, as
    /// long as that has not gone to any: a server goes to the one that it serves, if only to the same, and opens there
    /// what it is asked for.
    /// </param>
    public (int Start, int End) FindIn(string path, string[] from)
    {
        // (the very object is the program's directory until then, and no other descriptor's)
        if (_texts.Count == 0 || !ReferenceEquals(from, start))
        {
            return default;
        }

        string before = path[0] != '/' ? "" : $"/{string.Join('/', start)}".TrimEnd('/') + "/";
        return path.StartsWith(before, StringComparison.Ordinal) && LengthAt(path.AsSpan(before.Length)) is > 0 and var length
            ? (before.Length, before.Length + length) : default;
    }

    /// <summary>How much of a path is what the user wrote, from its beginning on.</summary>
    private int LengthAt(ReadOnlySpan<char> path)
    {
        int longest = 0;
        foreach (var (text, hasOthers) in _texts)
        {
            int common = path.CommonPrefixLength(text);
            bool isText = common == text.Length ? common == path.Length || (hasOthers && MayBeBehind(text, path[common..]))

                // (a directory on the way, which the program may make)
                : hasOthers && common == path.Length && text[common] is '\\' or '/' && HasName(text[..common]);
            longest = isText ? Math.Max(longest, common) : longest;
        }

        return longest;
    }

    /// <summary>
    /// Whether the program may have put something behind a path: the name of what is in a directory, or for a file the end
    /// of another one's name (<c>x.db-journal</c>).
    /// </summary>
    private bool MayBeBehind(string text, ReadOnlySpan<char> rest) =>
        rest[0] == '/' ? LookAt(text, start, out _) == true && !rest.ToString().Split('/').Contains("..")
        : rest[0] is '-' or '.' or '_' or '~' && !rest.Contains('/') && text[^1] is not ('\\' or '/') && LookAt(text, start, out _) != true;
}
