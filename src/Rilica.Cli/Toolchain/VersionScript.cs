namespace Rilica.Cli.Toolchain;

/// <summary>
/// The scripts of <c>--version-script</c>, by which a shared library says which of its functions are not for others. The
/// versions that they give to symbols are read and forgotten: an assembly has none.
/// </summary>
/// <remarks>
/// A name that no pattern matches stays public. That is how linkers for ELF have it, and libraries count on it: the script of
/// zlib names the functions that were added after its first version, and those that are hidden.
/// </remarks>
internal sealed class VersionScript
{
    private sealed record Pattern(string Text)
    {
        private readonly Glob _glob = new(Text);

        public bool Matches(string name) => _glob.Matches(name);
    }

    /// <summary>The patterns of one version, each kind in the order of the script.</summary>
    private sealed record Version(List<Pattern> Global, List<Pattern> Local);

    private readonly List<Version> _versions = [];

    /// <summary>Reads scripts, of which a later one goes on where the one before ended.</summary>
    /// <exception cref="ToolchainException">One cannot be read, or has something in it that is not known.</exception>
    public static VersionScript Read(IEnumerable<string> paths)
    {
        var result = new VersionScript();
        foreach (string path in paths)
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new ToolchainException($"cannot open {path}: No such file or directory");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new ToolchainException($"cannot open {path}: {e.Message}");
            }

            result.Parse(path, text);
        }

        return result;
    }

    /// <summary>The names, and not patterns, that a script makes public.</summary>
    public IEnumerable<string> PublicNames =>
        _versions.SelectMany(static version => version.Global).Select(static pattern => pattern.Text).Where(static text => !Glob.IsPattern(text));

    /// <summary>Whether a script makes a function local to the library.</summary>
    /// <remarks>
    /// Which of several patterns counts is as in lld, found by trying it: a name goes before a pattern, and any pattern before a
    /// <c>*</c> alone. Of names the first version counts that has it, of patterns the last. In one version, <c>global:</c> goes
    /// before <c>local:</c>.
    /// </remarks>
    public bool Hides(string name) =>
        IsLocalBy(_versions, pattern => pattern.Text == name) ??
        IsLocalBy(Enumerable.Reverse(_versions), pattern => pattern.Text != "*" && Glob.IsPattern(pattern.Text) && pattern.Matches(name)) ??
        IsLocalBy(Enumerable.Reverse(_versions), static pattern => pattern.Text == "*") ??
        false;

    private static bool? IsLocalBy(IEnumerable<Version> versions, Predicate<Pattern> matches)
    {
        foreach (var version in versions)
        {
            if (version.Global.Exists(matches))
            {
                return false;
            }

            if (version.Local.Exists(matches))
            {
                return true;
            }
        }

        return null;
    }

    /// <summary>A name or a sign of a script. The text of one in quotes is without them, and is no word of the language.</summary>
    private readonly record struct Token(string Text, int Line, bool IsQuoted)
    {
        public bool Is(string text) => !IsQuoted && Text == text;
    }

    private void Parse(string path, string text)
    {
        var tokens = Tokens(path, text);
        int next = 0;
        int versions = 0;
        Token? unnamed = null;
        while (next < tokens.Count)
        {
            // (NAME { ... } PARENT;)
            if (IsSign(tokens[next]))
            {
                unnamed ??= tokens[next];
            }

            if (++versions > 1 && unnamed is { } first)
            {
                throw Problem(first, "a version without a name is the only one of its version script");
            }

            if (!IsSign(tokens[next]))
            {
                next++;
            }

            Expect("{");
            var version = new Version([], []);
            var patterns = version.Global;
            while (!Accept("}"))
            {
                if ((Peek().Is("global") || Peek().Is("local")) && next + 1 < tokens.Count && tokens[next + 1].Is(":"))
                {
                    patterns = Peek().Is("global") ? version.Global : version.Local;
                    next += 2;
                }
                else if (Peek().Is("extern"))
                {
                    next++;
                    var language = Take();
                    if (language is not { IsQuoted: true, Text: "C" })
                    {
                        throw Problem(language, $"extern \"{language.Text}\" is not supported: only names of C are known here");
                    }

                    Expect("{");
                    while (!Accept("}"))
                    {
                        // (the last one there may do without a ;)
                        TakePattern(patterns);
                        if (!Peek().Is("}"))
                        {
                            Expect(";");
                        }
                    }

                    Expect(";");
                }
                else
                {
                    TakePattern(patterns);
                    Expect(";");
                }
            }

            while (!Accept(";"))
            {
                TakeName();
            }

            _versions.Add(version);
        }

        static bool IsSign(Token token) => !token.IsQuoted && token.Text is "{" or "}" or ";" or ":";

        ToolchainException Problem(Token token, string message) => new($"{path}:{token.Line}: {message}");

        Token Peek() => next < tokens.Count ? tokens[next] : throw new ToolchainException($"{path}: the version script ends in the middle of a version");

        Token Take()
        {
            var token = Peek();
            next++;
            return token;
        }

        Token TakeName() => Take() is var token && !IsSign(token) ? token : throw Problem(token, $"a name is expected in the version script, not '{token.Text}'");

        bool Accept(string sign)
        {
            bool isThere = Peek().Is(sign);
            next += isThere ? 1 : 0;
            return isThere;
        }

        void Expect(string sign)
        {
            var token = Take();
            if (!token.Is(sign))
            {
                throw Problem(token, $"'{sign}' is expected in the version script, not '{token.Text}'");
            }
        }

        void TakePattern(List<Pattern> patterns)
        {
            var token = TakeName();
            try
            {
                patterns.Add(new Pattern(token.Text));
            }
            catch (ToolchainException e)
            {
                throw Problem(token, e.Message);
            }
        }
    }

    private static List<Token> Tokens(string path, string text)
    {
        var tokens = new List<Token>();
        int line = 1;
        for (int i = 0; i < text.Length;)
        {
            int start = i, startLine = line;
            char c = text[i];
            if (c == '\n')
            {
                line++;
                i++;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '#')
            {
                i = EndOf("\n", i, 0) is >= 0 and var end ? end : text.Length;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = EndOf("*/", i + 2, 2) is >= 0 and var end ? end : throw new ToolchainException($"{path}:{startLine}: a comment has no end");
                line += text.AsSpan(start, i - start).Count('\n');
            }
            else if (c == '"')
            {
                i = EndOf("\"", i + 1, 1) is >= 0 and var end ? end : throw new ToolchainException($"{path}:{startLine}: a \" has no other");
                line += text.AsSpan(start, i - start).Count('\n');
                tokens.Add(new Token(text[(start + 1)..(i - 1)], startLine, IsQuoted: true));
            }
            else
            {
                if (IsSign(c))
                {
                    i++;
                }
                else
                {
                    while (i < text.Length && !char.IsWhiteSpace(text[i]) && !IsSign(text[i]) && text[i] != '"')
                    {
                        i++;
                    }
                }

                tokens.Add(new Token(text[start..i], startLine, IsQuoted: false));
            }
        }

        return tokens;

        static bool IsSign(char c) => c is '{' or '}' or ';' or ':';

        int EndOf(string mark, int from, int length) => text.IndexOf(mark, from, StringComparison.Ordinal) is >= 0 and var index ? index + length : -1;
    }
}
