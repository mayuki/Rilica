using System.Buffers;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What is known to be written by the user of a program, who writes paths as on Windows: the arguments and the
/// environment variables that the program starts with. Nothing that comes to it later says who wrote it.
/// </summary>
/// <remarks>
/// The host's lock is held where this is asked or told of anything.
/// </remarks>
internal sealed class WindowsUser
{
    /// <summary>What a path may be behind in an argument (<c>--file=C:\x</c>, <c>@C:\x</c>), and what may be behind it there.</summary>
    private static readonly SearchValues<char> s_before = SearchValues.Create("=@:,;|\"'"), s_behind = SearchValues.Create(",;|\"'");

    /// <summary>Where a path may begin in the arguments that the program has as they are.</summary>
    private readonly List<(string Argument, int Start)> _texts = [];

    /// <summary>The program's directories, as it was told them.</summary>
    private readonly HashSet<string> _directories = [];

    private readonly HashSet<string> _servers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes an argument, and tells it as the program is to have it: a whole path as Linux has it, by which the program
    /// knows it for one (<c>C:\data</c> is <c>/C:/data</c>), and any other text as it is. That may be a path from the
    /// current directory (<c>..\x</c>), have a path in it (<c>--file=C:\x</c>), or be none at all (<c>\d+</c>): only
    /// where the program opens a file by it is that known.
    /// </summary>
    public string TakeArgument(string argument)
    {
        string taken = TakeVariable(argument);
        if (!ReferenceEquals(taken, argument))
        {
            return taken;
        }

        int last = argument.LastIndexOf('\\');
        for (int start = 0; start < argument.Length; start++)
        {
            // ("-oC:\x" is an option of one letter and its value)
            bool mayBegin = start == 0 || s_before.Contains(argument[start - 1]) || (start == 2 && argument[0] == '-' && argument[1] != '-');
            var text = argument.AsSpan(start);
            if (mayBegin && (start <= last || WindowsPaths.BeginsWithDrive(text)))
            {
                _texts.Add((argument, start));
                if (text.StartsWith(@"\\") && WindowsPaths.Follow([], argument[start..], (0, text.Length), out string[] parts) == LinuxErrno.None)
                {
                    TakeServerOf(parts);
                }
            }
        }

        return argument;
    }

    /// <summary>
    /// The same of an environment variable. One that is no whole path (<c>PATH</c>, a list) is not known again: it is
    /// seldom the user's, and there are always some.
    /// </summary>
    public string TakeVariable(string value)
    {
        string path = value.StartsWith(WindowsPaths.Root, StringComparison.Ordinal) ? value[WindowsPaths.Root.Length..] : value;
        string? shares = path.StartsWith(@"\\", StringComparison.Ordinal) ? path[2..]
            : path.Length < value.Length && path.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? path[4..]
            : null;
        string names = shares ?? (WindowsPaths.BeginsWithDrive(path) && path.Length > 2 ? path[2..] : "");
        if (names.Length == 0 || names.Contains(';') || names.Split('\\', '/').Any(static name => name is not ("" or "." or "..") && WindowsPaths.IsNoName(name)))
        {
            return value;
        }

        if (shares is null)
        {
            return "/" + path.Replace('\\', '/');
        }

        // (a server and a share. "\\.\pipe" is neither, and no "\\\\" of an expression)
        if (shares.Split('\\', '/') is not [var server, not "", ..] || server is "" or ".")
        {
            return value;
        }

        _servers.Add(server);
        return $"/{WindowsPaths.Shares}/{shares.Replace('\\', '/')}";
    }

    /// <summary>Takes a directory that the program is told it is in, which it may put before a path of the user's.</summary>
    public void TakeDirectory(string directory)
    {
        if (_texts.Count > 0)
        {
            _directories.Add(directory);
        }
    }

    /// <summary>
    /// Takes the server that a directory is of, where it is of one, for one that the program may ask. To ask any other is
    /// more than to find no file there: Windows tells the server who the user is, and proves it.
    /// </summary>
    public void TakeServerOf(string[] parts)
    {
        if (parts is [WindowsPaths.Shares, var server, ..])
        {
            _servers.Add(server);
        }
    }

    public bool MayAsk(string[] parts) => parts is not [WindowsPaths.Shares, var server, ..] || _servers.Contains(server);

    /// <summary>
    /// The part of a path that the user wrote, or nothing: its beginning, or what is behind a directory that the program
    /// was told to be in. For it may put that before a path that does not begin with a <c>/</c>, since that is what one
    /// from there is to it (<c>/C:/Users/x/C:\data</c>).
    /// </summary>
    public (int Start, int End) FindIn(string path)
    {
        if (_texts.Count == 0)
        {
            return default;
        }

        int length = LengthAt(path);
        for (int slash = path[0] == '/' ? 0 : -1; length == 0 && slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            if (_directories.Contains(slash == 0 ? "/" : path[..slash]))
            {
                length = LengthAt(path.AsSpan(slash + 1));
                if (length > 0)
                {
                    return (slash + 1, slash + 1 + length);
                }
            }
        }

        return (0, length);
    }

    /// <summary>
    /// How much of a path is what the user wrote: all of a text of theirs, which something may follow, or its beginning
    /// where that is a directory on the way to it.
    /// </summary>
    private int LengthAt(ReadOnlySpan<char> path)
    {
        int longest = 0;
        foreach (var (argument, start) in _texts)
        {
            var text = argument.AsSpan(start);
            int length = path.CommonPrefixLength(text);
            if (length < text.Length && !s_behind.Contains(text[length]) && !(length == path.Length && text[length] == '/'))
            {
                // Another file beside it, for one that names several ("frames\%d.png"). But not where that is outside of
                // the current directory: who named "..\x" does not say that all else there is meant too.
                var directory = text[..(text[..length].LastIndexOf('\\') + 1)];
                length = directory.Length > 1 && directory[0] != '\\' && !WindowsPaths.BeginsWithDrive(directory) && !directory.Contains("..", StringComparison.Ordinal)
                    ? directory.Length
                    : 0;
            }

            longest = Math.Max(longest, length);
        }

        return longest;
    }
}
