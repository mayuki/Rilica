using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The settings of a terminal (<c>struct termios</c>) as macOS has them, and as Linux does: the two have most of the flags
/// and of the characters in common, by other numbers.
/// </summary>
internal static class MacOSTerminals
{
    /// <summary>The size of the kernel's <c>struct termios</c>: four sets of flags, the line discipline, and 19 characters.</summary>
    public const int SizeOfLinuxSettings = 36;

    private const int DisciplineAt = 16, CharactersAt = 17, LinuxCharacters = 19, Characters = 20;

    /// <summary><c>struct termios</c> of macOS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct Settings
    {
        public ulong Input, Output, Control, Local;
        public fixed byte Characters[MacOSTerminals.Characters];
        public ulong InputSpeed, OutputSpeed;
    }

    /// <summary>What a setting is: some bits of Linux's, and the same of macOS.</summary>
    private readonly record struct Flag(uint Linux, uint MacOS);

    // (ignbrk, brkint, ignpar, parmrk, inpck, istrip, inlcr, igncr, icrnl; imaxbel and iutf8: the same numbers)
    private static readonly Flag[] s_input = [.. SameBits(0x1ff | 0x6000), new(0x400, 0x200), new(0x800, 0x800), new(0x1000, 0x400)]; // IXON, IXANY, IXOFF

    // OPOST, ONLCR, OCRNL, ONOCR, ONLRET, OFILL, OFDEL, and tabs that are written as spaces (XTABS)
    private static readonly Flag[] s_output =
        [new(1, 1), new(4, 2), new(8, 0x10), new(0x10, 0x20), new(0x20, 0x40), new(0x40, 0x80), new(0x80, 0x20000), new(0x1800, 4)];

    // CS6 and CS7, which are CS8 together; CSTOPB, CREAD, PARENB, PARODD, HUPCL, CLOCAL, CRTSCTS
    private static readonly Flag[] s_control =
    [
        new(0x10, 0x100), new(0x20, 0x200), new(0x40, 0x400), new(0x80, 0x800), new(0x100, 0x1000), new(0x200, 0x2000), new(0x400, 0x4000),
        new(0x800, 0x8000), new(0x80000000, 0x30000),
    ];

    // ISIG, ICANON, ECHO, ECHOE, ECHOK, ECHONL, NOFLSH, TOSTOP, ECHOCTL, ECHOPRT, ECHOKE, FLUSHO, PENDIN, IEXTEN, EXTPROC
    private static readonly Flag[] s_local =
    [
        new(1, 0x80), new(2, 0x100), new(8, 8), new(0x10, 2), new(0x20, 4), new(0x40, 0x10), new(0x80, 0x80000000), new(0x100, 0x400000),
        new(0x200, 0x40), new(0x400, 0x20), new(0x800, 1), new(0x1000, 0x800000), new(0x4000, 0x20000000), new(0x8000, 0x400), new(0x10000, 0x800),
    ];

    /// <summary>
    /// Where macOS has each of Linux's characters: VINTR, VQUIT, VERASE, VKILL, VEOF, VTIME, VMIN, VSWTC (which it has not),
    /// VSTART, VSTOP, VSUSP, VEOL, VREPRINT, VDISCARD, VWERASE, VLNEXT and VEOL2.
    /// </summary>
    private static ReadOnlySpan<sbyte> Places => [8, 9, 3, 5, 0, 17, 16, -1, 12, 13, 10, 1, 6, 15, 4, 14, 2];

    // (these two are numbers)
    private const int Time = 5, Minimum = 6;

    /// <summary>What says that no character does something (<c>_POSIX_VDISABLE</c>).</summary>
    private const byte NoneOnLinux = 0, NoneOnMacOS = 0xff;

    /// <summary>The speeds that Linux has a number for, in the order of these: up to B38400 from 0 on, and from B57600 on with a bit more.</summary>
    private static ReadOnlySpan<int> Speeds =>
    [
        0, 50, 75, 110, 134, 150, 200, 300, 600, 1200, 1800, 2400, 4800, 9600, 19200, 38400,
        57600, 115200, 230400, 460800, 500000, 576000, 921600, 1000000, 1152000, 1500000, 2000000, 2500000, 3000000, 3500000, 4000000,
    ];

    private const uint SpeedBits = 0x100f, AboveFirst = 0x1000;
    private const int CountOfFirst = 16;

    /// <summary>How much further the speed of what comes stands than that of what goes out, which it is if there is 0 (<c>IBSHIFT</c>).</summary>
    private const int InputSpeedAt = 16;

    /// <summary>Writes settings as Linux has them.</summary>
    public static unsafe void ToLinux(in Settings settings, Span<byte> to)
    {
        to.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(to, FlagsOfLinux(s_input, settings.Input));
        BinaryPrimitives.WriteUInt32LittleEndian(to[4..], FlagsOfLinux(s_output, settings.Output));
        BinaryPrimitives.WriteUInt32LittleEndian(to[8..], FlagsOfLinux(s_control, settings.Control) | SpeedsOf(in settings));
        BinaryPrimitives.WriteUInt32LittleEndian(to[12..], FlagsOfLinux(s_local, settings.Local));
        var characters = to[CharactersAt..];
        for (int i = 0; i < Places.Length; i++)
        {
            if (Places[i] >= 0)
            {
                byte character = settings.Characters[Places[i]];
                characters[i] = character == NoneOnMacOS && i is not (Time or Minimum) ? NoneOnLinux : character;
            }
        }
    }

    /// <summary>Changes settings to what a program wants that gives them as Linux has them. What Linux has nothing for stays as it is.</summary>
    public static unsafe void FromLinux(ReadOnlySpan<byte> from, ref Settings settings)
    {
        uint control = BinaryPrimitives.ReadUInt32LittleEndian(from[8..]);
        settings.Input = Change(s_input, settings.Input, BinaryPrimitives.ReadUInt32LittleEndian(from));
        settings.Output = Change(s_output, settings.Output, BinaryPrimitives.ReadUInt32LittleEndian(from[4..]));
        settings.Control = Change(s_control, settings.Control, control);
        settings.Local = Change(s_local, settings.Local, BinaryPrimitives.ReadUInt32LittleEndian(from[12..]));

        // (a speed that Linux has no number for, which the program was told another one of, is not to change by that. And
        // the bit alone says that the speed is told elsewhere, BOTHER)
        uint output = control & SpeedBits, input = control >> InputSpeedAt & SpeedBits, before = SpeedsOf(in settings);
        if ((output | input << InputSpeedAt) != before && output != AboveFirst && input != AboveFirst)
        {
            settings.OutputSpeed = output == (before & SpeedBits) ? settings.OutputSpeed : SpeedOf(output);
            settings.InputSpeed = input == 0 ? settings.OutputSpeed : SpeedOf(input);
        }

        var characters = from.Slice(CharactersAt, LinuxCharacters);
        for (int i = 0; i < Places.Length; i++)
        {
            if (Places[i] >= 0)
            {
                settings.Characters[Places[i]] = characters[i] == NoneOnLinux && i is not (Time or Minimum) ? NoneOnMacOS : characters[i];
            }
        }
    }

    private static uint FlagsOfLinux(Flag[] flags, ulong set)
    {
        uint found = 0;
        foreach (var flag in flags)
        {
            found |= (set & flag.MacOS) == flag.MacOS ? flag.Linux : 0;
        }

        return found;
    }

    private static ulong Change(Flag[] flags, ulong before, uint wanted)
    {
        foreach (var flag in flags)
        {
            // (of what is two flags of macOS's and one here, there may be one, which the program was told is not there)
            bool isWanted = (wanted & flag.Linux) == flag.Linux;
            before = isWanted == ((before & flag.MacOS) == flag.MacOS) ? before
                : isWanted ? before | flag.MacOS : before & ~(ulong)flag.MacOS;
        }

        return before;
    }

    /// <summary>Linux's numbers for both speeds, where they stand among the flags.</summary>
    private static uint SpeedsOf(in Settings settings) =>
        NumberOf(settings.OutputSpeed) | (settings.InputSpeed == settings.OutputSpeed ? 0 : NumberOf(settings.InputSpeed) << InputSpeedAt);

    private static ulong SpeedOf(uint number) => (ulong)Speeds[(int)((number & AboveFirst) != 0 ? CountOfFirst - 1 + (number & ~AboveFirst) : number)];

    /// <summary>Linux's number for a speed, or for the next lower one.</summary>
    private static uint NumberOf(ulong speed)
    {
        int at = Speeds.Length - 1;
        while (at > 0 && (ulong)Speeds[at] > speed)
        {
            at--;
        }

        return at < CountOfFirst ? (uint)at : AboveFirst | (uint)(at - CountOfFirst + 1);
    }

    private static IEnumerable<Flag> SameBits(uint bits)
    {
        for (; bits != 0; bits &= bits - 1)
        {
            uint lowest = bits & (0 - bits);
            yield return new(lowest, lowest);
        }
    }
}
