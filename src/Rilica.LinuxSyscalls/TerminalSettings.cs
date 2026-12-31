using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>The settings of a terminal as the kernel of Linux has them for AArch64 (<c>struct termios</c>, of 36 bytes).</summary>
[StructLayout(LayoutKind.Sequential, Size = MacOSTerminals.SizeOfLinuxSettings)]
internal struct TerminalSettings
{
    /// <summary>What the program sets that is asked for here: <c>c_iflag</c>, <c>c_oflag</c>, <c>c_cflag</c> and <c>c_lflag</c>.</summary>
    public uint Input, Output, Control, Local;

    private byte _discipline;
    private Characters _characters;

    // Of Input: INLCR, IGNCR, ICRNL and IUTF8
    public const uint LineFeedIsReturn = 0x40, NoReturn = 0x80, ReturnIsLineFeed = 0x100, IsUtf8 = 0x4000;

    // Of Output: OPOST and ONLCR
    public const uint Processes = 1, LineFeedReturns = 4;

    // Of Local: ISIG, ICANON, ECHO, ECHOE, ECHOK, ECHONL, NOFLSH, ECHOCTL, ECHOKE and IEXTEN
    public const uint Signals = 1, Lines = 2, Echo = 8, EchoErases = 0x10, EchoKill = 0x20, EchoLineFeed = 0x40, EchoControl = 0x200, EchoKillErases = 0x800, Extended = 0x8000;

    /// <summary>What a terminal of a console has at first: what one of Linux's has, but for the keys that no console has (see <see cref="ConsoleTerminal"/>).</summary>
    public static TerminalSettings OfConsole
    {
        get
        {
            const uint Speed38400 = 0xf, EightBits = 0x30, Receives = 0x80;
            var settings = new TerminalSettings
            {
                Input = ReturnIsLineFeed | IsUtf8,
                Output = Processes | LineFeedReturns,
                Control = Speed38400 | EightBits | Receives,
                Local = Signals | Lines | Echo | EchoErases | EchoKill | EchoControl | EchoKillErases | Extended,
            };
            ReadOnlySpan<byte> characters = [3, 0, 0x7f, 0x15, 4, 0, 1, 0, 0, 0, 0, 0, 0x12, 0xf, 0x17, 0x16, 0, 0, 0];
            characters.CopyTo(settings._characters);
            return settings;
        }
    }

    /// <summary>The character that does something, or 0 where none does.</summary>
    public readonly byte this[Key key] => _characters[(int)key];

    /// <summary>Whether the characters that correct a line or end it are those of <see cref="OfConsole"/>.</summary>
    public readonly bool HasUsualLineKeys
    {
        get
        {
            var usual = OfConsole;
            foreach (var key in (ReadOnlySpan<Key>)[Key.Erase, Key.Kill, Key.End, Key.EndOfLine, Key.Reprint, Key.EraseWord, Key.TakeNext, Key.OtherEndOfLine])
            {
                if (this[key] != usual[key])
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>How many bytes a read waits for that is given no lines (<c>VMIN</c>), and how long, in tenths of a second (<c>VTIME</c>).</summary>
    public readonly byte Minimum => _characters[6];

    /// <inheritdoc cref="Minimum"/>
    public readonly byte Time => _characters[5];

    /// <summary>What a character of the terminal's does, by its place among them.</summary>
    public enum Key
    {
        Interrupt = 0,
        Erase = 2,
        Kill = 3,
        End = 4,
        EndOfLine = 11,
        Reprint = 12,
        EraseWord = 14,
        TakeNext = 15,
        OtherEndOfLine = 16,
    }

    [InlineArray(19)]
    private struct Characters
    {
        private byte _first;
    }
}
