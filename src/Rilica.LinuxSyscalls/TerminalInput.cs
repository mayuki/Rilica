using System.Text;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What is typed at a terminal, until the program reads it: as lines, of which somebody corrects the last one until Enter ends it,
/// or as it comes. This is what the kernel of Linux does between the keys and a program (its line discipline), for a console of
/// Windows, which has lines of its own but gives them only to a thread that waits for one.
/// </summary>
/// <param name="show">Shows a text at the cursor, and tells how many columns that has taken.</param>
internal sealed class TerminalInput(Func<string, int> show)
{
    private const char EndOfConsoleInput = '\u001a', Delete = '\u007f';

    /// <summary>What can be read. The program has it in pieces, of which each read gives one at the most: lines, as a rule.</summary>
    private readonly Queue<byte> _bytes = [];
    private readonly Queue<int> _pieces = [];

    /// <summary>What is left of the piece that a read has begun, or 0.</summary>
    private int _begun;

    /// <summary>The line that has no end yet: its characters, with the columns that each takes on the screen.</summary>
    private readonly List<(Rune Character, int Width)> _line = [];

    /// <summary>The first half of a character that needs two of UTF-16.</summary>
    private char _half;

    private bool _takesNext;

    /// <summary>The terminal's settings. What was typed under others can be read at once.</summary>
    public TerminalSettings Settings
    {
        get;
        set
        {
            bool gaveLines = Has(TerminalSettings.Lines);
            field = value;
            if (gaveLines != Has(TerminalSettings.Lines))
            {
                foreach (var (character, _) in _line)
                {
                    Append(character);
                }

                _line.Clear();
                _pieces.Clear();
                _begun = Has(TerminalSettings.Lines) ? _bytes.Count : 0;
                _takesNext = false;
            }
        }
    } = TerminalSettings.OfConsole;

    /// <summary>How many bytes a read could have, which are those of whole lines where it is given lines.</summary>
    public int Count => _bytes.Count;

    /// <summary>Whether nothing was typed that is not read yet.</summary>
    public bool IsEmpty => _line.Count == 0 && _half == 0 && !_takesNext && !HasPiece && _bytes.Count == 0;

    private bool HasPiece => _begun > 0 || _pieces.Count > 0;

    /// <summary>Whether a read would have a line, or that many bytes where it is not given lines.</summary>
    public bool Has(int count) => Has(TerminalSettings.Lines) ? HasPiece : _bytes.Count >= count;

    private bool Has(uint local) => (Settings.Local & local) != 0;

    /// <summary>Gives what was typed, and no more than one line: null where a read waits, and 0 at the end of the input.</summary>
    public int? Read(Span<byte> to)
    {
        int count = Math.Min(to.Length, _bytes.Count);
        if (Has(TerminalSettings.Lines))
        {
            if (!HasPiece)
            {
                return null;
            }

            _begun = _begun > 0 ? _begun : _pieces.Dequeue();
            count = Math.Min(to.Length, _begun);
            _begun -= count;
        }
        else if (count == 0)
        {
            return null;
        }

        for (int i = 0; i < count; i++)
        {
            to[i] = _bytes.Dequeue();
        }

        return count;
    }

    /// <summary>Forgets all that was typed and not read.</summary>
    public void Drop()
    {
        _bytes.Clear();
        _pieces.Clear();
        _line.Clear();
        (_begun, _half, _takesNext) = (0, default, false);
    }

    /// <summary>Takes a line that the console itself has read and shown: with its end, or without where the key for the end of the input ended it.</summary>
    public void TakeLine(ReadOnlySpan<char> line)
    {
        // Ctrl+Z is what ends the input of a console, at the beginning of a line and with Enter after it
        byte[] bytes = line is [EndOfConsoleInput, ..] ? [] : Encoding.UTF8.GetBytes(line.ToArray());
        foreach (byte one in bytes)
        {
            _bytes.Enqueue(one);
        }

        _pieces.Enqueue(bytes.Length);
    }

    /// <summary>Takes what a key gives.</summary>
    public void Take(char typed)
    {
        char half = _half;
        _half = default;
        if (char.IsLowSurrogate(typed) && half != 0)
        {
            Take(new Rune(half, typed));
            return;
        }

        if (half != 0)
        {
            Take(Rune.ReplacementChar);
        }

        if (char.IsHighSurrogate(typed))
        {
            _half = typed;
            return;
        }

        Take(char.IsLowSurrogate(typed) ? Rune.ReplacementChar : new Rune(typed));
    }

    private void Take(Rune typed)
    {
        if (_takesNext)
        {
            _takesNext = false;
            Add(typed);
            return;
        }

        switch (typed.Value)
        {
            case '\r' when (Settings.Input & TerminalSettings.NoReturn) != 0:
                return;
            case '\r' when (Settings.Input & TerminalSettings.ReturnIsLineFeed) != 0:
                typed = new('\n');
                break;
            case '\n' when (Settings.Input & TerminalSettings.LineFeedIsReturn) != 0:
                typed = new('\r');
                break;
        }

        if (!Has(TerminalSettings.Lines))
        {
            Append(typed);
            Show(typed);
            return;
        }

        bool isExtended = Has(TerminalSettings.Extended);
        if (Is(typed, TerminalSettings.Key.Erase))
        {
            Erase(1, Has(TerminalSettings.EchoErases) ? null : typed);
        }
        else if (Is(typed, TerminalSettings.Key.Kill))
        {
            Kill(typed);
        }
        else if (isExtended && Is(typed, TerminalSettings.Key.EraseWord))
        {
            Erase(CountOfWord());
        }
        else if (isExtended && Is(typed, TerminalSettings.Key.TakeNext))
        {
            _takesNext = true;
            if (Has(TerminalSettings.Echo) && Has(TerminalSettings.EchoControl))
            {
                show("^\b");
            }
        }
        else if (isExtended && Has(TerminalSettings.Echo) && Is(typed, TerminalSettings.Key.Reprint))
        {
            Show(typed);
            show("\n");
            for (int i = 0; i < _line.Count; i++)
            {
                _line[i] = (_line[i].Character, Show(_line[i].Character));
            }
        }
        else if (Is(typed, TerminalSettings.Key.End))
        {
            EndLine();
        }
        else if (typed.Value == '\n')
        {
            if (Has(TerminalSettings.Echo | TerminalSettings.EchoLineFeed))
            {
                show("\n");
            }

            if (_line is [{ Character.Value: EndOfConsoleInput }, ..])
            {
                _line.Clear();
            }
            else
            {
                _line.Add((typed, 0));
            }

            EndLine();
        }
        else
        {
            Add(typed);
            if (Is(typed, TerminalSettings.Key.EndOfLine) || (isExtended && Is(typed, TerminalSettings.Key.OtherEndOfLine)))
            {
                EndLine();
            }
        }
    }

    private bool Is(Rune typed, TerminalSettings.Key key) => Settings[key] is not 0 and var character && character == typed.Value;

    private void Add(Rune typed)
    {
        int width = Show(typed);
        if (Has(TerminalSettings.Lines))
        {
            _line.Add((typed, width));
        }
        else
        {
            Append(typed);
        }
    }

    private void EndLine()
    {
        int before = _bytes.Count;
        foreach (var (character, _) in _line)
        {
            Append(character);
        }

        _line.Clear();
        _pieces.Enqueue(_bytes.Count - before);
    }

    private void Append(Rune character)
    {
        Span<byte> bytes = stackalloc byte[4];
        foreach (byte one in bytes[..character.EncodeToUtf8(bytes)])
        {
            _bytes.Enqueue(one);
        }
    }

    // ---- What is seen of it ----

    /// <summary>Shows a character that was typed, if the terminal does that, and tells its columns.</summary>
    private int Show(Rune typed)
    {
        if (!Has(TerminalSettings.Echo))
        {
            return 0;
        }

        bool isControl = typed.Value is < ' ' and not ('\t' or '\n') or Delete;
        return show(isControl && Has(TerminalSettings.EchoControl) ? $"^{(char)(typed.Value ^ 0x40)}" : typed.ToString());
    }

    private void Kill(Rune typed)
    {
        const uint ErasesAll = TerminalSettings.EchoErases | TerminalSettings.EchoKill | TerminalSettings.EchoKillErases;
        if (_line.Count == 0 || !Has(TerminalSettings.Echo) || (Settings.Local & ErasesAll) == ErasesAll)
        {
            Erase(_line.Count);
            return;
        }

        _line.Clear();
        Show(typed);
        if (Has(TerminalSettings.EchoKill))
        {
            show("\n");
        }
    }

    /// <summary>How many characters the last word of the line has, with what is behind it.</summary>
    private int CountOfWord()
    {
        int start = _line.Count;
        for (bool isInWord = false; start > 0; start--)
        {
            var character = _line[start - 1].Character;
            bool isOfWord = Rune.IsLetterOrDigit(character) || character.Value == '_';
            if (isInWord && !isOfWord)
            {
                break;
            }

            isInWord |= isOfWord;
        }

        return _line.Count - start;
    }

    /// <param name="shown">What is shown for each, in place of its being taken from the screen.</param>
    private void Erase(int count, Rune? shown = null)
    {
        for (; count > 0 && _line.Count > 0; count--)
        {
            int width = _line[^1].Width;
            _line.RemoveAt(_line.Count - 1);
            if (shown is { } character)
            {
                Show(character);
            }
            else if (width > 0 && Has(TerminalSettings.Echo))
            {
                string back = new('\b', width);
                show(back + new string(' ', width) + back);
            }
        }
    }
}
