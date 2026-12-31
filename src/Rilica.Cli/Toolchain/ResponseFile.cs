using System.Text;

namespace Rilica.Cli.Toolchain;

/// <summary>The files that a command line has arguments in (<c>@FILE</c>), as the GNU tools and clang write and read them.</summary>
internal static class ResponseFile
{
    /// <summary>How deep files may name others, so that one that names itself has an end.</summary>
    private const int Depth = 20;

    /// <summary>The arguments with those of the files in the place of the files.</summary>
    /// <remarks>An argument of this form that no file is there for stays as it is: it may be the name of an input.</remarks>
    public static List<string> Expand(IEnumerable<string> arguments) => Expand(arguments, 0);

    /// <summary>Whether an argument names a file that has others in it.</summary>
    public static bool IsOne(string argument) => IsOne(argument, out _);

    private static bool IsOne(string argument, out string path)
    {
        path = argument is ['@', .. var rest] ? rest : "";
        return File.Exists(path);
    }

    /// <summary>The content of a file that has the arguments in it.</summary>
    public static string Join(IEnumerable<string> arguments) =>
        string.Concat(arguments.Select(static argument => $"\"{argument.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n"));

    private static List<string> Expand(IEnumerable<string> arguments, int depth)
    {
        var expanded = new List<string>();
        foreach (string argument in arguments)
        {
            if (!IsOne(argument, out string path))
            {
                expanded.Add(argument);
                continue;
            }

            if (depth == Depth)
            {
                throw new ToolchainException($"{argument}: response files name each other in a circle");
            }

            try
            {
                expanded.AddRange(Expand(Split(File.ReadAllText(path)), depth + 1));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new ToolchainException($"cannot open {path}: {e.Message}");
            }
        }

        return expanded;
    }

    /// <summary>
    /// The words of a text: white space is between them, quotes of both kinds keep it in one, and a backslash takes what a
    /// character means from it, in quotes too.
    /// </summary>
    internal static List<string> Split(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool isWord = false;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                word.Append(text[++i]);
                isWord = true;
            }
            else if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    word.Append(c);
                }
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                isWord = true; // (also where there is nothing in the quotes)
            }
            else if (char.IsWhiteSpace(c))
            {
                if (isWord)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    isWord = false;
                }
            }
            else
            {
                word.Append(c);
                isWord = true;
            }
        }

        if (isWord)
        {
            words.Add(word.ToString());
        }

        return words;
    }
}
