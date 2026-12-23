using System.Globalization;

namespace Rilica.Linker.Script;

/// <summary>
/// Parses a linker script. The language has two kinds of tokens: names and section patterns, which may hold almost any
/// character (<c>.text.[_0-9A-Za-z]*</c>, <c>/DISCARD/</c>), and the tokens of expressions, where operators end a
/// name. The parser reads characters and asks for the kind it expects where it is.
/// </summary>
public sealed class ScriptParser
{
    private const string WordCharacters =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_.$/\\~=+[]*?-!^:";

    private static readonly string[] s_assignmentOperators = ["<<=", ">>=", "+=", "-=", "*=", "/=", "&=", "|=", "="];

    private readonly string _text;
    private readonly string _name;
    private int _position;

    private ScriptParser(string text, string name)
    {
        _text = text;
        _name = name;
    }

    /// <summary>Parses the text of a linker script.</summary>
    /// <param name="text">The script, after the C preprocessor where it needs one.</param>
    /// <param name="name">The file's name, for messages.</param>
    public static LinkerScript Parse(string text, string name = "<script>")
    {
        var parser = new ScriptParser(text, name);
        var script = new LinkerScript();
        parser.ParseTopLevel(script.Commands);
        return script;
    }

    // ---- Statements ----

    private void ParseTopLevel(List<ScriptCommand> commands)
    {
        while (true)
        {
            SkipTrivia();
            if (AtEnd)
            {
                return;
            }

            if (TryParseCommon(commands))
            {
                continue;
            }

            string word = ReadWord();
            switch (word)
            {
                case "SECTIONS":
                    Expect("{");
                    ParseSections(commands);
                    break;

                // What a format of object files or a start address would be told: nothing here has either
                case "ENTRY" or "OUTPUT_FORMAT" or "OUTPUT_ARCH" or "TARGET" or "OUTPUT" or "SEARCH_DIR" or "EXTERN":
                    SkipParenthesized();
                    break;

                default:
                    throw Error($"unknown directive '{word}'");
            }
        }
    }

    private void ParseSections(List<ScriptCommand> commands)
    {
        while (true)
        {
            SkipTrivia();
            if (TryRead("}"))
            {
                return;
            }

            if (AtEnd)
            {
                throw Error("SECTIONS is not closed");
            }

            if (TryParseCommon(commands))
            {
                continue;
            }

            commands.Add(ParseOutputSection());
        }
    }

    /// <summary>The commands that may stand anywhere: assignments, PROVIDE, ASSERT, a stray semicolon.</summary>
    private bool TryParseCommon(List<ScriptCommand> commands)
    {
        SkipTrivia();
        if (TryRead(";"))
        {
            return true;
        }

        if (TryParseAssignment(isProvide: false) is { } assignment)
        {
            commands.Add(assignment);
            TryRead(";");
            return true;
        }

        int start = _position;
        string word = ReadWord();
        switch (word)
        {
            case "PROVIDE" or "PROVIDE_HIDDEN" or "HIDDEN":
            {
                Expect("(");
                var provided = TryParseAssignment(isProvide: word != "HIDDEN") ?? throw Error($"{word} needs an assignment");
                Expect(")");
                TryRead(";");
                commands.Add(provided);
                return true;
            }

            case "ASSERT":
            {
                Expect("(");
                var condition = ParseExpression();
                Expect(",");
                string message = ReadWord();
                Expect(")");
                TryRead(";");
                commands.Add(new AssertCommand { Condition = condition, Message = message });
                return true;
            }

            default:
                _position = start;
                return false;
        }
    }

    private Assignment? TryParseAssignment(bool isProvide)
    {
        SkipTrivia();
        int start = _position;
        string symbol = ReadIdentifier();
        if (symbol.Length == 0)
        {
            _position = start;
            return null;
        }

        SkipTrivia();
        foreach (string op in s_assignmentOperators)
        {
            if (!At(op) || (op == "=" && At("==")))
            {
                continue;
            }

            _position += op.Length;
            return new Assignment
            {
                Symbol = symbol,
                Operator = op switch
                {
                    "=" => AssignmentOperator.Set,
                    "+=" => AssignmentOperator.Add,
                    "-=" => AssignmentOperator.Subtract,
                    "*=" => AssignmentOperator.Multiply,
                    "/=" => AssignmentOperator.Divide,
                    "&=" => AssignmentOperator.And,
                    "|=" => AssignmentOperator.Or,
                    "<<=" => AssignmentOperator.ShiftLeft,
                    _ => AssignmentOperator.ShiftRight,
                },
                Value = ParseExpression(),
                IsProvide = isProvide,
            };
        }

        _position = start;
        return null;
    }

    private OutputSection ParseOutputSection()
    {
        string name = ReadWord();
        SkipTrivia();

        // An address before the colon
        ScriptExpression? address = null;
        if (!At(":") && !At("("))
        {
            address = ParseExpression();
        }

        // (NOLOAD) and the like: a type that changes nothing of a layout of data in memory
        if (TryRead("("))
        {
            SkipTo(")");
        }

        Expect(":");

        // AT(), ALIGN() and friends between the colon and the brace say where the section is loaded from or how it
        // is aligned in a file. Addresses here are the only ones there are, so only ALIGN means something.
        var section = new OutputSection { Name = name, Address = address };
        while (true)
        {
            SkipTrivia();
            if (TryRead("{"))
            {
                break;
            }

            string attribute = ReadWord();
            switch (attribute)
            {
                case "AT" or "SUBALIGN":
                    SkipParenthesized();
                    break;
                case "ALIGN":
                    Expect("(");
                    section.Commands.Add(new Assignment
                    {
                        Symbol = ".",
                        Operator = AssignmentOperator.Set,
                        Value = new CallExpression("ALIGN", [ParseExpression()]),
                    });
                    Expect(")");
                    break;
                case "ONLY_IF_RO" or "ONLY_IF_RW":
                    break;
                default:
                    throw Error($"output section '{name}': unexpected '{attribute}'");
            }
        }

        ParseSectionBody(section);

        // What follows the brace names a memory region, a program header or a fill value: none of them exists here
        while (true)
        {
            SkipTrivia();
            if (TryRead(">") || At("AT>"))
            {
                if (At("AT>"))
                {
                    _position += 3;
                }

                ReadWord();
            }
            else if (At(":") && !AtEnd && _position + 1 < _text.Length && !char.IsWhiteSpace(_text[_position + 1]))
            {
                _position++;
                ReadWord();
            }
            else if (At("=") && !At("=="))
            {
                _position++;
                ParseExpression();
            }
            else
            {
                break;
            }
        }

        TryRead(",");
        return section;
    }

    private void ParseSectionBody(OutputSection section)
    {
        while (true)
        {
            SkipTrivia();
            if (TryRead("}"))
            {
                return;
            }

            if (AtEnd)
            {
                throw Error($"output section '{section.Name}' is not closed");
            }

            if (TryParseCommon(section.Commands))
            {
                continue;
            }

            string word = ReadWord();
            switch (word)
            {
                case "KEEP":
                    Expect("(");
                    section.Commands.Add(ParseInputDescription(ReadWord(), keep: true));
                    Expect(")");
                    break;

                case "BYTE" or "SHORT" or "LONG" or "QUAD":
                    Expect("(");
                    section.Commands.Add(new DataCommand
                    {
                        Size = word switch { "BYTE" => 1, "SHORT" => 2, "LONG" => 4, _ => 8 },
                        Value = ParseExpression(),
                    });
                    Expect(")");
                    break;

                // Constructors of a.out objects, and a pattern for the bytes between sections
                case "CONSTRUCTORS":
                    break;
                case "FILL":
                    SkipParenthesized();
                    break;

                default:
                    section.Commands.Add(ParseInputDescription(word, keep: false));
                    break;
            }
        }
    }

    private InputDescription ParseInputDescription(string filePattern, bool keep)
    {
        var patterns = new List<SectionPatterns>();
        if (TryRead("("))
        {
            // <sort>? ( <list> ), <list>, ... up to the parenthesis that closes the description
            while (true)
            {
                SkipTrivia();
                if (TryRead(")"))
                {
                    break;
                }

                if (AtEnd)
                {
                    throw Error("a list of section patterns is not closed");
                }

                if (PeekSort() is { } outer)
                {
                    ReadWord();
                    Expect("(");

                    // A sort inside a sort orders what the outer one leaves equal: the outer one is kept, unless it
                    // asks for no order
                    if (PeekSort() is { } inner)
                    {
                        ReadWord();
                        Expect("(");
                        ParsePatternList(patterns, outer == SortOrder.None ? inner : outer);
                        Expect(")");
                    }
                    else
                    {
                        ParsePatternList(patterns, outer);
                    }

                    Expect(")");
                }
                else
                {
                    ParsePatternList(patterns, SortOrder.None);
                }
            }
        }
        else
        {
            // A file named alone stands for all of its sections
            patterns.Add(new SectionPatterns { Patterns = ["*"] });
        }

        return new InputDescription { FilePattern = filePattern, Sections = patterns, Keep = keep };
    }

    /// <summary>
    /// Reads patterns up to a closing parenthesis or a sort, which are left to the caller. The patterns that stand
    /// next to each other make one entry; <c>EXCLUDE_FILE</c> begins another, for the patterns that follow it.
    /// </summary>
    private void ParsePatternList(List<SectionPatterns> patterns, SortOrder sort)
    {
        while (true)
        {
            SkipTrivia();
            if (AtEnd)
            {
                throw Error("a list of section patterns is not closed");
            }

            var excluded = new List<string>();
            if (PeekWord() == "EXCLUDE_FILE")
            {
                ReadWord();
                Expect("(");
                while (!TryRead(")"))
                {
                    excluded.Add(ReadWord());
                    SkipTrivia();
                }
            }

            var together = new List<string>();
            while (true)
            {
                SkipTrivia();
                if (AtEnd || At(")") || PeekWord() == "EXCLUDE_FILE" || PeekSort() is not null)
                {
                    break;
                }

                together.Add(ReadWord());
            }

            if (together.Count > 0)
            {
                patterns.Add(new SectionPatterns { Patterns = together, Sort = sort, ExcludedFiles = excluded });
            }
            else if (excluded.Count > 0)
            {
                throw Error("a section pattern was expected after EXCLUDE_FILE");
            }
            else
            {
                return;
            }
        }
    }

    /// <summary>The sort that the word at the position asks for, when it is one and opens a list; the word is not read.</summary>
    private SortOrder? PeekSort()
    {
        int position = _position;
        try
        {
            SortOrder? sort = PeekWord() switch
            {
                "SORT" or "SORT_BY_NAME" => SortOrder.ByName,
                "SORT_BY_ALIGNMENT" => SortOrder.ByAlignment,
                "SORT_NONE" or "SORT_BY_INIT_PRIORITY" => SortOrder.None,
                _ => null,
            };
            if (sort is null)
            {
                return null;
            }

            ReadWord();
            SkipTrivia();
            return At("(") ? sort : null;
        }
        finally
        {
            _position = position;
        }
    }

    /// <summary>The word at the position, which is not read; empty at the end of the script.</summary>
    private string PeekWord()
    {
        int position = _position;
        SkipTrivia();
        string word = AtEnd ? "" : ReadWord();
        _position = position;
        return word;
    }

    // ---- Expressions ----

    private ScriptExpression ParseExpression() => ParseConditional();

    private ScriptExpression ParseConditional()
    {
        var condition = ParseBinary(0);
        SkipTrivia();
        if (!TryRead("?"))
        {
            return condition;
        }

        var whenTrue = ParseExpression();
        Expect(":");
        var whenFalse = ParseConditional();
        return new ConditionalExpression(condition, whenTrue, whenFalse);
    }

    // Binary operators by precedence, lowest first
    private static readonly string[][] s_binaryOperators =
    [
        ["||"],
        ["&&"],
        ["|"],
        ["^"],
        ["&"],
        ["==", "!="],
        ["<=", ">=", "<", ">"],
        ["<<", ">>"],
        ["+", "-"],
        ["*", "/", "%"],
    ];

    private ScriptExpression ParseBinary(int level)
    {
        if (level == s_binaryOperators.Length)
        {
            return ParseUnary();
        }

        var left = ParseBinary(level + 1);
        while (true)
        {
            SkipTrivia();
            string? matched = null;
            foreach (string op in s_binaryOperators[level])
            {
                if (At(op) && !IsLongerOperatorAt(op))
                {
                    matched = op;
                    break;
                }
            }

            if (matched is null)
            {
                return left;
            }

            _position += matched.Length;
            left = new BinaryExpression(matched, left, ParseBinary(level + 1));
        }
    }

    /// <summary>True when the operator at the position is a longer one that begins like <paramref name="op"/>.</summary>
    private bool IsLongerOperatorAt(string op)
    {
        char next = _position + op.Length < _text.Length ? _text[_position + op.Length] : '\0';
        return op switch
        {
            "|" => next is '|' or '=',
            "&" => next is '&' or '=',
            "<" => next is '<' or '=',
            ">" => next is '>' or '=',
            "<<" or ">>" => next == '=',
            "+" or "-" or "*" or "/" => next == '=',
            _ => false,
        };
    }

    private ScriptExpression ParseUnary()
    {
        SkipTrivia();
        if (TryRead("-"))
        {
            return new UnaryExpression('-', ParseUnary());
        }

        if (TryRead("~"))
        {
            return new UnaryExpression('~', ParseUnary());
        }

        if (At("!") && !At("!="))
        {
            _position++;
            return new UnaryExpression('!', ParseUnary());
        }

        if (TryRead("+"))
        {
            return ParseUnary();
        }

        return ParsePrimary();
    }

    private ScriptExpression ParsePrimary()
    {
        SkipTrivia();
        if (TryRead("("))
        {
            var inner = ParseExpression();
            Expect(")");
            return inner;
        }

        if (!AtEnd && char.IsAsciiDigit(_text[_position]))
        {
            return new NumberExpression(ReadNumber());
        }

        string identifier = ReadIdentifier();
        if (identifier.Length == 0)
        {
            throw Error("an expression was expected");
        }

        switch (identifier)
        {
            case "ALIGN" or "MAX" or "MIN" or "ABSOLUTE" or "LOG2CEIL" or "DATA_SEGMENT_ALIGN" or "DATA_SEGMENT_END" or "DATA_SEGMENT_RELRO_END":
            {
                Expect("(");
                var arguments = new List<ScriptExpression> { ParseExpression() };
                while (TryRead(","))
                {
                    arguments.Add(ParseExpression());
                }

                Expect(")");
                return new CallExpression(identifier, arguments);
            }

            case "ADDR" or "SIZEOF" or "LOADADDR" or "ALIGNOF" or "DEFINED" or "CONSTANT":
            {
                Expect("(");
                string name = ReadWord();
                Expect(")");
                return new CallExpression(identifier, [], name);
            }

            case "SEGMENT_START":
            {
                Expect("(");
                ReadWord();
                Expect(",");
                var fallback = ParseExpression();
                Expect(")");
                return fallback;
            }

            case "ASSERT":
            {
                Expect("(");
                var condition = ParseExpression();
                Expect(",");
                string message = ReadWord();
                Expect(")");
                return new CallExpression(identifier, [condition], message: message);
            }

            case "SIZEOF_HEADERS":
                return new NumberExpression(0);

            default:
                return new SymbolExpression(identifier);
        }
    }

    private ulong ReadNumber()
    {
        int start = _position;
        while (!AtEnd && char.IsAsciiLetterOrDigit(_text[_position]))
        {
            _position++;
        }

        ReadOnlySpan<char> text = _text.AsSpan(start, _position - start);
        ulong multiplier = 1;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hex))
            {
                return hex;
            }

            throw Error($"'{text}' is not a number");
        }

        switch (text[^1])
        {
            case 'K' or 'k':
                multiplier = 1024;
                text = text[..^1];
                break;
            case 'M' or 'm':
                multiplier = 1024 * 1024;
                text = text[..^1];
                break;
            case 'H' or 'h':
                if (ulong.TryParse(text[..^1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hex))
                {
                    return hex;
                }

                throw Error($"'{text}' is not a number");
        }

        // A leading zero makes a number octal, as in C
        if (text.Length > 1 && text[0] == '0')
        {
            ulong octal = 0;
            foreach (char c in text)
            {
                if (c is < '0' or > '7')
                {
                    throw Error($"'{text}' is not a number");
                }

                octal = (octal << 3) | (uint)(c - '0');
            }

            return octal * multiplier;
        }

        if (ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
        {
            return value * multiplier;
        }

        throw Error($"'{text}' is not a number");
    }

    // ---- Characters ----

    private bool AtEnd => _position >= _text.Length;

    private bool At(string text) => string.CompareOrdinal(_text, _position, text, 0, text.Length) == 0;

    private void SkipTrivia()
    {
        while (!AtEnd)
        {
            char c = _text[_position];
            if (char.IsWhiteSpace(c))
            {
                _position++;
            }
            else if (At("/*"))
            {
                int end = _text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                _position = end < 0 ? _text.Length : end + 2;
            }
            else if (c == '#' && IsAtLineStart())
            {
                // A line marker of the C preprocessor
                int end = _text.IndexOf('\n', _position);
                _position = end < 0 ? _text.Length : end + 1;
            }
            else
            {
                return;
            }
        }
    }

    private bool IsAtLineStart()
    {
        for (int i = _position - 1; i >= 0; i--)
        {
            if (_text[i] == '\n')
            {
                return true;
            }

            if (!char.IsWhiteSpace(_text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private bool TryRead(string text)
    {
        SkipTrivia();
        if (!At(text))
        {
            return false;
        }

        _position += text.Length;
        return true;
    }

    private void Expect(string text)
    {
        if (!TryRead(text))
        {
            throw Error($"'{text}' was expected");
        }
    }

    /// <summary>Reads a name or a pattern: a quoted string, a run of word characters, or one other character.</summary>
    private string ReadWord()
    {
        SkipTrivia();
        if (AtEnd)
        {
            throw Error("unexpected end of the script");
        }

        if (_text[_position] == '"')
        {
            int end = _text.IndexOf('"', _position + 1);
            if (end < 0)
            {
                throw Error("a string is not closed");
            }

            string quoted = _text[(_position + 1)..end];
            _position = end + 1;
            return quoted;
        }

        int start = _position;
        while (!AtEnd && WordCharacters.Contains(_text[_position]))
        {
            _position++;
        }

        if (_position == start)
        {
            _position++;
        }

        return _text[start.._position];
    }

    /// <summary>Reads a symbol's name as expressions have it; empty when there is none at the position.</summary>
    private string ReadIdentifier()
    {
        SkipTrivia();
        int start = _position;
        while (!AtEnd && (char.IsAsciiLetterOrDigit(_text[_position]) || _text[_position] is '_' or '.' or '$'))
        {
            _position++;
        }

        // A number is not a name
        if (_position > start && char.IsAsciiDigit(_text[start]))
        {
            _position = start;
            return "";
        }

        return _text[start.._position];
    }

    private void SkipParenthesized()
    {
        Expect("(");
        SkipTo(")");
    }

    private void SkipTo(string close)
    {
        int depth = 1;
        while (!AtEnd)
        {
            char c = _text[_position++];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return;
            }
        }

        throw Error($"'{close}' was expected");
    }

    private ScriptException Error(string message)
    {
        int line = 1;
        for (int i = 0; i < _position && i < _text.Length; i++)
        {
            if (_text[i] == '\n')
            {
                line++;
            }
        }

        return new ScriptException($"{_name}:{line}: {message}");
    }
}
