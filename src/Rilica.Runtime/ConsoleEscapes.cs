namespace Rilica.Runtime;

/// <summary>
/// Has the consoles of Windows that a program writes to understand escape sequences (colors, bold text, the place of the
/// cursor), as every terminal of Linux does. A console shows them as characters until it is told to take them, and that
/// is a setting of the console's, which every program in the same window has. So it is changed when the program writes
/// the first sequence and not before, and is put back when the program ends.
/// </summary>
/// <param name="getMode">Tells the mode of a console, or null for what is none.</param>
/// <param name="setMode">Changes it: false where the console does not know such a mode, as those before Windows 10 do not.</param>
internal sealed class ConsoleEscapes(Func<nint, uint?> getMode, Func<nint, uint, bool> setMode)
{
    private const char Escape = '\u001b';

    /// <summary><c>ENABLE_PROCESSED_OUTPUT</c>, which the other needs, and <c>ENABLE_VIRTUAL_TERMINAL_PROCESSING</c>.</summary>
    private const uint ControlCharacters = 1, TerminalSequences = 4;

    private readonly Lock _lock = new();

    /// <summary>The consoles that were changed, with the modes that they had.</summary>
    private readonly List<(nint Console, uint Mode)> _changed = [];
    private bool _isOver;

    /// <summary>Sees to it that a console takes the sequences of a text that is written to it next.</summary>
    /// <remarks>
    /// The console is asked each time, not only the first. Two programs may write to one, as those of a pipe do
    /// (<c>a | b</c>): the one that ends first puts back what the other needs yet.
    /// </remarks>
    public void Prepare(nint console, ReadOnlySpan<char> text)
    {
        if (!text.Contains(Escape))
        {
            return;
        }

        lock (_lock)
        {
            if (!_isOver && getMode(console) is { } mode && (mode & TerminalSequences) == 0
                && setMode(console, mode | ControlCharacters | TerminalSequences) && !_changed.Exists(changed => changed.Console == console))
            {
                _changed.Add((console, mode));
            }
        }
    }

    /// <summary>Puts the consoles back as they were, for good: a thread that still writes changes them no more.</summary>
    public void PutBack()
    {
        lock (_lock)
        {
            _isOver = true;
            foreach (var (console, mode) in _changed)
            {
                setMode(console, mode);
            }

            _changed.Clear();
        }
    }
}
