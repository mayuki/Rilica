using System.Text;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// A console that does what one of Windows does as far as a terminal asks for it, on any system. (What it does was seen on Windows
/// Server 2025.)
/// </summary>
internal sealed class FakeConsole : IConsole
{
    /// <summary>The modes of its input: Ctrl+C is a signal, lines, echo, sequences; and what a console has at first besides.</summary>
    public const uint Signals = 1, Lines = 2, Echo = 4, Sequences = 0x200, Others = 0x1f0, AtFirst = Others | Signals | Lines | Echo;

    private const ushort Back = 8;

    private readonly Lock _lock = new();
    private readonly List<ConsoleInput.Event> _events = [];
    private readonly StringBuilder _screen = new();
    private int _column;

    public uint InputMode { get; set; } = AtFirst;
    public uint OutputMode { get; set; } = 3;
    public (ushort Rows, ushort Columns) WindowSize { get; set; } = (25, 80);
    public (int Column, int Row, int Width) Cursor => (_column, 0, 1000);

    /// <summary>Whether it is one from before the consoles had sequences.</summary>
    public bool IsOld { get; init; }

    /// <summary>What the console itself reads, a line for each time.</summary>
    public Queue<string?> LinesOfItsOwn { get; } = [];

    /// <summary>Which keys were to end such a line, of the last one.</summary>
    public uint Ends { get; private set; }

    /// <summary>What was shown since this was asked last.</summary>
    public string TakeScreen()
    {
        lock (_lock)
        {
            string shown = _screen.ToString();
            _screen.Clear();
            return shown;
        }
    }

    /// <summary>Presses the keys that type a text.</summary>
    public void Type(string text)
    {
        lock (_lock)
        {
            foreach (char character in text)
            {
                // (the keys that no character is for are not told of where there are no sequences)
                bool isBack = character == '\u007f' && (InputMode & Sequences) == 0;
                Press(isBack ? '\b' : character, isBack ? Back : (ushort)0);
            }
        }
    }

    public void Press(char character, ushort key = 0, uint state = 0, ushort count = 1)
    {
        lock (_lock)
        {
            _events.Add(new() { Kind = ConsoleInput.Event.Key, IsDown = 1, Character = character, VirtualKey = key, State = state, Count = count });
            _events.Add(new() { Kind = ConsoleInput.Event.Key, IsDown = 0, Character = character, VirtualKey = key, State = state, Count = 1 });
        }
    }

    public bool SetInputMode(uint mode)
    {
        if ((IsOld && (mode & Sequences) != 0) || (mode & (Lines | Echo)) == Echo)
        {
            return false;
        }

        InputMode = mode;
        return true;
    }

    public bool SetOutputMode(uint mode)
    {
        OutputMode = mode;
        return true;
    }

    public ReadOnlySpan<ConsoleInput.Event> TakeEvents()
    {
        lock (_lock)
        {
            // (a few at a time)
            var taken = _events.Take(5).ToArray();
            _events.RemoveRange(0, taken.Length);
            return taken;
        }
    }

    public int? ReadLine(Span<char> characters, uint ends)
    {
        Ends = ends;
        if (LinesOfItsOwn.Dequeue() is not { } line)
        {
            return null;
        }

        if (line.Length > characters.Length)
        {
            LinesOfItsOwn.Enqueue(line[characters.Length..]);
            line = line[..characters.Length];
        }

        line.CopyTo(characters);
        return line.Length;
    }

    public void Write(ReadOnlySpan<char> characters)
    {
        lock (_lock)
        {
            foreach (char character in characters)
            {
                _column = character switch { '\n' => 0, '\b' => _column - 1, '\t' => (_column / 8 + 1) * 8, >= '\u3000' => _column + 2, _ => _column + 1 };
                _screen.Append(character);
            }
        }
    }

    public void DropInput()
    {
        lock (_lock)
        {
            _events.Clear();
        }
    }
}
