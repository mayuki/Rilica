using System.Text;
using Rilica.Compiler.Types;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>
/// The macros that headers define, as the preprocessor lists them (<c>clang -E -dD</c>), and which of them can be constants. What their
/// values are is not decided here: clang is asked (<see cref="MacroProbe"/>).
/// </summary>
internal sealed class MacroList
{
    /// <summary>
    /// What has another value in each place or on each day, which would be that of the question; <c>_Pragma</c>, which has an effect on all
    /// questions that follow; and <c>::</c> of C++, at which clang does not end (all versions from 18 to 22).
    /// </summary>
    private static readonly string[] s_unfit =
    [
        "__LINE__", "__FILE__", "__FILE_NAME__", "__BASE_FILE__", "__INCLUDE_LEVEL__", "__COUNTER__", "__DATE__", "__TIME__", "__TIMESTAMP__",
        "__func__", "__FUNCTION__", "__PRETTY_FUNCTION__", "_Pragma", "__pragma", "::",
    ];

    private readonly Dictionary<string, Stack<Macro?>> _kept = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Macro> _macros = new(StringComparer.Ordinal);
    private int _count;

    /// <param name="Text">What it stands for, with the parameters before it if it has some.</param>
    /// <param name="Uses">The names in its text, which can be those of macros, and <c>::</c>.</param>
    /// <param name="File">The file that defines it, as clang has it.</param>
    /// <param name="Order">Its place among all.</param>
    private sealed record Macro(string Text, bool HasParameters, List<string> Uses, string File, int Order);

    /// <summary>
    /// Reads a line of the preprocessor's: <c>#define NAME text</c>, <c>#undef NAME</c>, or <c>#pragma push_macro("NAME")</c> and <c>pop_macro</c>,
    /// after which it writes no definition.
    /// </summary>
    /// <returns>Whether it is one of these.</returns>
    public bool TryRead(ReadOnlySpan<byte> line, string file)
    {
        ReadOnlySpan<byte> define = "#define "u8, undefine = "#undef "u8;
        if (line.StartsWith(undefine))
        {
            _macros.Remove(Encoding.UTF8.GetString(line[undefine.Length..]).Trim());
            return true;
        }

        if (line.StartsWith("#pragma p"u8))
        {
            return TryReadPragma(Encoding.UTF8.GetString(line));
        }

        if (!line.StartsWith(define))
        {
            return false;
        }

        // (the parenthesis of parameters is at the name, and that of a text after a space)
        string definition = Encoding.UTF8.GetString(line[define.Length..]).Trim();
        int end = definition.AsSpan().IndexOfAny(' ', '(');
        string name = end < 0 ? definition : definition[..end];
        string text = end < 0 ? "" : definition[end..].Trim();
        bool hasParameters = end >= 0 && definition[end] == '(';
        var uses = WordsOf(text);
        if (hasParameters && text.IndexOf(')') is > 0 and var close)
        {
            // (the name of a parameter is no macro's in the text)
            uses = WordsOf(text[close..]).Except(WordsOf(text[..close]), StringComparer.Ordinal);
        }

        _macros[name] = new Macro(text, hasParameters, [.. uses], file, _count++);
        return true;
    }

    private bool TryReadPragma(string line)
    {
        const string Push = "#pragma push_macro(\"", Pop = "#pragma pop_macro(\"";
        bool isPush = line.StartsWith(Push, StringComparison.Ordinal);
        if (!isPush && !line.StartsWith(Pop, StringComparison.Ordinal))
        {
            return false;
        }

        string name = line[(isPush ? Push : Pop).Length..].Split('"')[0];
        if (isPush)
        {
            if (!_kept.TryGetValue(name, out var kept))
            {
                _kept[name] = kept = [];
            }

            kept.Push(_macros.GetValueOrDefault(name));
        }
        else if (_kept.GetValueOrDefault(name)?.TryPop(out var before) == true)
        {
            _macros.Remove(name);
            if (before is not null)
            {
                _macros[name] = before;
            }
        }

        return true;
    }

    /// <summary>Whether a name stands for something else after the headers: one with parameters does only where some follow it.</summary>
    public bool IsReplaced(string name) => _macros.TryGetValue(name, out var macro) && !macro.HasParameters;

    /// <summary>The macros that can be constants, in the order of their definitions.</summary>
    /// <param name="isOwn">Whether a file is one of the library's.</param>
    public List<string> FindCandidates(Func<string, bool> isOwn)
    {
        // (a bracket that is in another macro can still have its other half here: `1 RP + LP 2` would be two expressions in the question)
        var unfit = FindUsersOf([.. s_unfit, .. _macros.Where(static macro => !IsNested(macro.Value.Text)).Select(static macro => macro.Key)]);
        return
        [
            .. _macros.Where(macro => macro.Value is { HasParameters: false, Text.Length: > 0 } && !IsReserved(macro.Key) && CType.IsName(macro.Key) && !unfit.Contains(macro.Key) && isOwn(macro.Value.File))
                .OrderBy(static macro => macro.Value.Order).Select(static macro => macro.Key),
        ];
    }

    /// <summary>Finds the macros of the names, and those whose text has one of these once all macros in it are replaced.</summary>
    private HashSet<string> FindUsersOf(string[] names)
    {
        var users = _macros.SelectMany(static macro => macro.Value.Uses.Select(used => (Used: used, By: macro.Key))).ToLookup(static use => use.Used, static use => use.By, StringComparer.Ordinal);
        var found = new HashSet<string>(names, StringComparer.Ordinal);
        var open = new Stack<string>(names);
        while (open.TryPop(out string? name))
        {
            foreach (string user in users[name])
            {
                if (found.Add(user))
                {
                    open.Push(user);
                }
            }
        }

        return found;
    }

    /// <summary>Whether C keeps a name for its compiler and its library.</summary>
    private static bool IsReserved(string name) => name.Length > 1 && name[0] == '_' && (name[1] == '_' || char.IsAsciiLetterUpper(name[1]));

    /// <summary>
    /// Whether each bracket in a text is closed in it, and none that it has not opened. Of others (<c>#define BEGIN {</c>) the question would be a
    /// part, and all that follow it too. To count the brackets is not enough: <c>}; int y = 1; enum { z = 1</c>.
    /// </summary>
    private static bool IsNested(string text)
    {
        var open = new Stack<char>();
        for (int i = 0; i < text.Length;)
        {
            int end = EndOfToken(text, i);
            switch (text[i])
            {
                case '(' or '[' or '{':
                    open.Push(text[i] switch { '(' => ')', '[' => ']', _ => '}' });
                    break;
                case ')' or ']' or '}' when !open.TryPop(out char expected) || expected != text[i]:
                    return false;
            }

            i = end;
        }

        return open.Count == 0;
    }

    private static IEnumerable<string> WordsOf(string text)
    {
        for (int i = 0; i < text.Length;)
        {
            int end = EndOfToken(text, i);
            if (IsPartOfName(text[i]) && !char.IsAsciiDigit(text[i]))
            {
                yield return text[i..end];
            }
            else if (text[i] == ':' && end < text.Length && text[end] == ':')
            {
                yield return "::";
            }

            i = end;
        }
    }

    /// <summary>Finds where a name, a number, a string, or a character ends. All others end after one character, which is enough here.</summary>
    private static int EndOfToken(string text, int start)
    {
        int end = start + 1;
        if (text[start] is '"' or '\'')
        {
            while (end < text.Length && text[end] != text[start])
            {
                end += text[end] == '\\' ? 2 : 1;
            }

            return Math.Min(end + 1, text.Length);
        }

        if (IsPartOfName(text[start]))
        {
            // (C23 has numbers with a quote between two digits: 1'000)
            bool isNumber = char.IsAsciiDigit(text[start]);
            while (end < text.Length && (IsPartOfName(text[end]) || (isNumber && text[end] == '\'' && end + 1 < text.Length && IsPartOfName(text[end + 1]))))
            {
                end++;
            }
        }

        return end;
    }

    private static bool IsPartOfName(char c) => c is '_' or '$' || char.IsAsciiLetterOrDigit(c) || !char.IsAscii(c);
}
