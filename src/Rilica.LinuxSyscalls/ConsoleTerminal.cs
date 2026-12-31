using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// A console of Windows as a terminal of Linux is to a program: with settings (<c>termios</c>), so that a program can have each key
/// as it comes and none of them shown.
/// </summary>
/// <remarks>
/// <para>
/// The console does what it can do of the settings by its own mode, which all programs in the same window have: whether Ctrl+C is a
/// signal, whether keys such as the arrows come as sequences, and whether a line feed goes to the beginning of the next line. The rest
/// is done here (<see cref="TerminalInput"/>).
/// </para>
/// <para>
/// Lines are best read by the console itself, which has more keys to correct them (<see cref="ReadLine"/>). But nothing ends such a
/// read but Enter, and nobody can ask whether there is a line, so who may be interrupted or waits for several things has the lines that
/// are made here.
/// </para>
/// <para>
/// No key stops a program (<c>VSUSP</c>), since Windows stops none, and the one that has it leave off with an image of its memory
/// (<c>VQUIT</c>) is Ctrl+Break, which is no character. So the settings have no characters for the two, and other ones do nothing
/// that a program sets for them.
/// </para>
/// </remarks>
internal sealed class ConsoleTerminal
{
    // Of the console's input: ENABLE_PROCESSED_INPUT, ENABLE_LINE_INPUT, ENABLE_ECHO_INPUT and ENABLE_VIRTUAL_TERMINAL_INPUT
    private const uint HasSignals = 1, GivesLines = 2, Echoes = 4, GivesSequences = 0x200, UsedOfInput = HasSignals | GivesLines | Echoes | GivesSequences;

    // Of its output: ENABLE_PROCESSED_OUTPUT, ENABLE_VIRTUAL_TERMINAL_PROCESSING and DISABLE_NEWLINE_AUTO_RETURN
    private const uint TakesControls = 1, TakesSequences = 4, OnlyGoesDown = 8;

    private const char Interrupts = '\u0003';

    private readonly IConsole _console;
    private readonly TerminalInput _input;

    // (whoever has this waits for nothing but the console, which answers at once)
    private readonly Lock _lock = new();

    /// <summary>What the settings have made of the console's input, or null as long as nobody has asked.</summary>
    private uint? _inputMode;

    /// <summary>The mode of the console's input before the program changed it, if it did.</summary>
    private uint? _inputBefore;

    /// <summary>
    /// What was changed here of the mode of its output, and how that was before. The rest is for others to put back, who may have changed
    /// it earlier: that the console takes sequences is so from the first one on that the program writes (<see cref="ConsoleEscapes"/>).
    /// </summary>
    private (uint Changed, uint Before) _output;

    /// <summary>Whether a thread has the console read a line, and the keys are for that.</summary>
    private bool _isReadingLine;

    private bool _isOver;

    public ConsoleTerminal(IConsole console)
    {
        _console = console;
        _input = new(Show);
    }

    private static ConsoleTerminal? s_ofProcess;

    /// <summary>The console that the process is in, or null for none. Where the program is all of the process, that is as it was when the program ends.</summary>
    public static ConsoleTerminal? OfProcess
    {
        get
        {
            // (a process may get one while it runs, so that there is none is asked anew)
            if (Volatile.Read(ref s_ofProcess) is null && OperatingSystem.IsWindows() && WindowsConsole.Open() is { } console)
            {
                var made = new ConsoleTerminal(console);
                if (Interlocked.CompareExchange(ref s_ofProcess, made, null) is null && HostProcess.IsTheProgram)
                {
                    StandardStreams.PutBackAtEnd(made.PutBack);
                }
            }

            return s_ofProcess;
        }
    }

    /// <summary>Opens the console for what a program writes to it by another way than its standard streams.</summary>
    public ConsoleStream OpenOutput() => _console is WindowsConsole { Output: var output } ? StandardStreams.OpenConsoleOutput(output) : new(null, characters =>
    {
        _console.Write(characters);
        return characters.Length;
    });

    public (ushort Rows, ushort Columns) WindowSize => _console.WindowSize;

    private static Timer? s_window;

    /// <summary>Has somebody be told whenever the console's window has another size than before, or nobody any more: Windows tells only who reads keys.</summary>
    public static void WatchWindow(Action? tell)
    {
        Interlocked.Exchange(ref s_window, null)?.Dispose();
        if (tell is not null && OfProcess is { } console)
        {
            var pause = TimeSpan.FromMilliseconds(100);
            var last = console.WindowSize;
            var look = new Lock();
            s_window = new(
                _ =>
                {
                    bool isOther;
                    lock (look)
                    {
                        var size = console.WindowSize;
                        isOther = size != default && size != last;
                        last = isOther ? size : last;
                    }

                    if (isOther)
                    {
                        tell();
                    }
                },
                null, pause, pause);
        }
    }

    // ---- Settings ----

    /// <summary>The settings, which other programs in the same window may have changed as well.</summary>
    public TerminalSettings Settings
    {
        get
        {
            lock (_lock)
            {
                Follow();
                return _input.Settings;
            }
        }
    }

    /// <param name="drops">Whether what was typed and not read is forgotten.</param>
    public void Change(in TerminalSettings settings, bool drops)
    {
        lock (_lock)
        {
            Follow();
            _input.Settings = settings;
            if (!_isOver)
            {
                uint input = _console.InputMode, output = _console.OutputMode;
                _inputBefore ??= input;
                uint wanted = (input & ~UsedOfInput) | InputModeOf(in settings);
                if (!_console.SetInputMode(wanted))
                {
                    // (a console before Windows 10 has no sequences)
                    _console.SetInputMode(wanted & ~GivesSequences);
                }

                _inputMode = wanted & (HasSignals | GivesLines | Echoes);
                const uint Returns = TerminalSettings.Processes | TerminalSettings.LineFeedReturns;
                bool returns = (settings.Output & Returns) == Returns;
                if (returns != ((output & OnlyGoesDown) == 0))
                {
                    // (it goes only down where it takes sequences)
                    uint made = returns ? output & ~OnlyGoesDown : output | TakesControls | TakesSequences | OnlyGoesDown;
                    if (_console.SetOutputMode(made))
                    {
                        uint first = (output ^ made) & ~_output.Changed;
                        _output = (_output.Changed | first, _output.Before | (output & first));
                    }
                }
            }

            if (drops)
            {
                DropTyped();
            }
        }
    }

    private uint InputModeOf(in TerminalSettings settings)
    {
        uint signals = (settings.Local & TerminalSettings.Signals) != 0 && settings[TerminalSettings.Key.Interrupt] == Interrupts ? HasSignals : 0;
        return signals | ((settings.Local & TerminalSettings.Lines) == 0 ? GivesSequences
            : GivesLines | ((settings.Local & TerminalSettings.Echo) != 0 ? Echoes : 0) | (_inputBefore!.Value & GivesSequences));
    }

    /// <summary>Has the settings say what the console does, if that is not what they have made of it.</summary>
    private void Follow()
    {
        const uint Lines = GivesLines | Echoes;
        uint mode = _console.InputMode & (HasSignals | Lines);
        if (_inputMode == mode)
        {
            return;
        }

        const uint Told = TerminalSettings.Signals | TerminalSettings.Lines | TerminalSettings.Echo;
        var settings = _input.Settings;
        settings.Local = (settings.Local & ~Told)
            | ((mode & HasSignals) != 0 ? TerminalSettings.Signals : 0)
            | ((mode & GivesLines) != 0 ? TerminalSettings.Lines : 0)
            | ((mode & Lines) == Lines ? TerminalSettings.Echo : 0);
        if (_inputMode is null && (_console.OutputMode & OnlyGoesDown) != 0)
        {
            settings.Output &= ~TerminalSettings.LineFeedReturns;
        }

        (_input.Settings, _inputMode) = (settings, mode);
    }

    /// <summary>Has the console be as it was before the program changed it, for good. The rest of its modes stays as it is now.</summary>
    public void PutBack()
    {
        lock (_lock)
        {
            _isOver = true;
            if (_inputBefore is { } input)
            {
                _console.SetInputMode((_console.InputMode & ~UsedOfInput) | (input & UsedOfInput));
                _inputBefore = null;
            }

            if (_output is ( > 0, _))
            {
                _console.SetOutputMode((_console.OutputMode & ~_output.Changed) | _output.Before);
                _output = default;
            }
        }
    }

    // ---- What is typed ----

    /// <summary>How many bytes a read waits for, where it is not given lines, and how long: null for as long as it takes.</summary>
    public (int Count, TimeSpan? Time) Patience
    {
        get
        {
            var settings = Settings;
            return (settings.Local & TerminalSettings.Lines) != 0 ? (1, null)
                : (settings.Minimum, settings is { Time: 0, Minimum: > 0 } ? null : TimeSpan.FromMilliseconds(settings.Time * 100));
        }
    }

    /// <summary>Whether a program is told that it can read (<c>poll</c>).</summary>
    public bool IsReadable => Patience is ( > 0, null) and var (count, _) ? Has(count) : Has(1);

    /// <summary>Whether that many bytes were typed, or a whole line where the program is given lines.</summary>
    public bool Has(int count)
    {
        lock (_lock)
        {
            Take();
            return _input.Has(count);
        }
    }

    /// <summary>How many bytes a read could have now.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                Take();
                return _input.Count;
            }
        }
    }

    /// <summary>Gives what was typed: null where there is nothing, or no whole line where the program is given lines, and 0 at the end of the input.</summary>
    public int? Read(Span<byte> to)
    {
        lock (_lock)
        {
            Take();
            return _input.Read(to);
        }
    }

    /// <summary>
    /// Has the console read a line, and gives the first of it, or tells by null that this is not for the console: there is something
    /// already, or the program wants what the console does not do. It returns no sooner than the line has an end, or Ctrl+C has made
    /// nothing of it, which is null as well: the program may have a handler by now.
    /// </summary>
    public int? ReadLine(Span<byte> to)
    {
        uint ends;
        lock (_lock)
        {
            // (what has been typed and nobody has asked for yet is the console's to read, by all of its keys)
            Follow();
            if (_isReadingLine || !_input.IsEmpty || !IsOfTheConsole(_input.Settings))
            {
                return null;
            }

            _isReadingLine = true;
            ends = 1u << _input.Settings[TerminalSettings.Key.End];
        }

        var line = new List<char>();
        try
        {
            // (a long one comes in parts)
            var part = new char[4096];
            int count;
            do
            {
                if (_console.ReadLine(part, ends) is not { } read)
                {
                    return null;
                }

                count = read;
                line.AddRange(part.AsSpan(0, count));
            }
            while (count > 0 && line[^1] != '\n' && !IsEnd(line[^1]));
        }
        finally
        {
            lock (_lock)
            {
                _isReadingLine = false;
            }
        }

        if (line is [.., var last] && IsEnd(last))
        {
            line.RemoveAt(line.Count - 1);
        }
        else if (line is [.., '\r', '\n'])
        {
            line.RemoveAt(line.Count - 2);
        }

        lock (_lock)
        {
            _input.TakeLine([.. line]);
            return _input.Read(to);
        }

        bool IsEnd(char character) => character < 32 && (ends >> character & 1) != 0;
    }

    /// <summary>Whether the console itself gives lines as the settings want them: it has keys of its own to correct a line, whatever the program sets.</summary>
    private static bool IsOfTheConsole(in TerminalSettings settings)
    {
        const uint Local = TerminalSettings.Signals | TerminalSettings.Lines | TerminalSettings.Echo;
        const uint Input = TerminalSettings.ReturnIsLineFeed | TerminalSettings.NoReturn | TerminalSettings.LineFeedIsReturn;
        return (settings.Local & Local) == Local && (settings.Input & Input) == TerminalSettings.ReturnIsLineFeed && settings.HasUsualLineKeys;
    }

    /// <summary>Forgets what was typed and not read (<c>tcflush</c>).</summary>
    public void Drop()
    {
        lock (_lock)
        {
            DropTyped();
        }
    }

    /// <summary>Has what was typed before Ctrl+C be nothing, as the kernel does before it sends the signal.</summary>
    public void Interrupt()
    {
        const uint KeepsTyped = 0x80;
        lock (_lock)
        {
            Follow();
            if (!_isReadingLine && (_input.Settings.Local & (TerminalSettings.Signals | KeepsTyped)) == TerminalSettings.Signals)
            {
                // (what is behind it in the console may well be typed since)
                _input.Drop();
            }
        }
    }

    private void DropTyped()
    {
        _input.Drop();
        if (!_isReadingLine)
        {
            _console.DropInput();
        }
    }

    /// <summary>Takes what the console has.</summary>
    private void Take()
    {
        Follow();
        if (_isReadingLine)
        {
            return;
        }

        while (_console.TakeEvents() is { IsEmpty: false } events)
        {
            foreach (ref readonly var one in events)
            {
                if (ConsoleInput.CharacterOf(in one, out int count) is { } typed)
                {
                    for (; count > 0; count--)
                    {
                        _input.Take(typed);
                    }
                }
            }
        }
    }

    /// <summary>Shows what is typed, and tells how many columns that took.</summary>
    private int Show(string text)
    {
        // (which characters take two is the console's to say, which is asked only where that may be)
        const char LastOfOne = '\u02ff';
        if (text[0] is '\n' or '\b' || !text.AsSpan().ContainsAnyExceptInRange(' ', LastOfOne))
        {
            _console.Write(text);
            return text.Length;
        }

        var before = _console.Cursor;
        _console.Write(text);
        var after = _console.Cursor;
        return Math.Max((after.Row - before.Row) * before.Width + after.Column - before.Column, 0);
    }
}
