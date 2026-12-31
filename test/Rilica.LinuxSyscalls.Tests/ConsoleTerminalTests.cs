using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The console of Windows as a terminal (<c>termios</c>). It gives what the kernel of Linux gives for the same keys and settings, but
/// for what a remark says.
/// </summary>
public sealed class ConsoleTerminalTests
{
    private const uint Local = TerminalSettings.Signals | TerminalSettings.Lines | TerminalSettings.Echo;

    private readonly FakeConsole _console = new();
    private readonly ConsoleTerminal _terminal;

    public ConsoleTerminalTests() => _terminal = new(_console);

    /// <summary>What reads give one after the other until one would wait, with a bar between them.</summary>
    private string ReadAll(int size = 100)
    {
        var read = new List<string>();
        byte[] bytes = new byte[size];
        while (_terminal.Read(bytes) is { } count)
        {
            read.Add(Encoding.UTF8.GetString(bytes, 0, count));
        }

        return string.Join('|', read);
    }

    private static string TextOf(TerminalSettings settings) => Convert.ToHexString(MemoryMarshal.AsBytes(new ReadOnlySpan<TerminalSettings>(in settings)));

    private void Change(uint without = 0, uint with = 0, bool drops = false)
    {
        var settings = _terminal.Settings;
        settings.Local = (settings.Local & ~without) | with;
        _terminal.Change(in settings, drops);
    }

    // ---- Lines ----

    [Fact]
    public void ALineIsThereWithEnter()
    {
        _console.Type("aあ😀");
        Assert.False(_terminal.Has(1));
        Assert.Equal((0, "aあ😀"), (_terminal.Count, _console.TakeScreen()));

        _console.Type("b\rc\r\rd");
        Assert.True(_terminal.Has(100));
        Assert.Equal(13, _terminal.Count);
        Assert.Equal("aあ😀b\n|c\n|\n", ReadAll());
        Assert.Equal("b\nc\n\nd", _console.TakeScreen());

        _console.Type("e\r");
        Assert.Equal("d|e|\n", ReadAll(1));
    }

    [Theory]
    [InlineData("abc\u007f\u007fd\r", "ad\n", "abc\b \b\b \bd\n")]
    [InlineData("\u007fa\r", "a\n", "a\n")]

    // (what takes two columns goes as a whole, and so does a character that is shown as two)
    [InlineData("aあ\u007f\u0001\u007fb\r", "ab\n", "aあ\b\b  \b\b^A\b\b  \b\bb\n")]
    [InlineData("a\t\u007fb\r", "ab\n", "a\t\b\b\b\b\b\b\b       \b\b\b\b\b\b\bb\n")]

    // Ctrl+W, Ctrl+U, Ctrl+V and Ctrl+R
    [InlineData("a_1 é2 \u0017b\r", "a_1 b\n", "a_1 é2 \b \b\b \b\b \bb\n")]
    [InlineData("ab\u0015c\r", "c\n", "ab\b \b\b \bc\n")]
    [InlineData("a\u0016\u0015\u0016\rb\r", "a\u0015\rb\n", "a^\b^U^\b^Mb\n")]
    [InlineData("ab\u0012c\r", "abc\n", "ab^R\nabc\n")]
    [InlineData("\u001b\u001c\u0013\r", "\u001b\u001c\u0013\n", "^[^\\^S\n")]
    public void ALineIsCorrectedByItsKeys(string typed, string read, string shown)
    {
        _console.Type(typed);
        Assert.Equal(read, ReadAll());
        Assert.Equal(shown, _console.TakeScreen());
    }

    [Theory]
    [InlineData("\u0004", "")]
    [InlineData("ab\u0004c\r", "ab|c\n")]
    [InlineData("ab\u0004\u0004", "ab|")]

    // (a console has this one for it, with Enter after it)
    [InlineData("\u001a\rb\u001a\r", "|b\u001a\n")]
    public void TheInputHasAnEnd(string typed, string read)
    {
        _console.Type(typed);
        Assert.True(_terminal.Has(1));
        Assert.Equal(read, ReadAll());
        Assert.False(_terminal.Has(1));
    }

    [Fact]
    public void ALineMayBeReadWithoutBeingSeen()
    {
        Change(without: TerminalSettings.Echo);
        _console.Type("ab\u007fc\u0015\u0017x\r");
        Assert.Equal("x\n", ReadAll());
        Assert.Equal("", _console.TakeScreen());
        Assert.Equal(FakeConsole.AtFirst & ~FakeConsole.Echo, _console.InputMode);

        Change(with: TerminalSettings.EchoLineFeed);
        _console.Type("a\r");
        Assert.Equal("a\n", ReadAll());
        Assert.Equal("\n", _console.TakeScreen());
    }

    // ---- Keys as they come ----

    [Fact]
    public void EachKeyIsThereAtOnceAndNotSeen()
    {
        Change(without: Local);
        Assert.Equal(FakeConsole.Others | FakeConsole.Sequences, _console.InputMode);
        _console.Type("a\u007f\r\u001b[A\u0003\u0004\u001a");
        Assert.Equal((9, "a\u007f\n\u001b[A\u0003\u0004\u001a"), (_terminal.Count, ReadAll()));
        Assert.Equal("", _console.TakeScreen());

        // (ICRNL has Enter be a line feed)
        var settings = _terminal.Settings;
        settings.Input &= ~TerminalSettings.ReturnIsLineFeed;
        _terminal.Change(in settings, drops: false);
        _console.Type("\ré");
        Assert.Equal("\ré", ReadAll());
    }

    [Fact]
    public void ALineWithoutAnEndIsThereOnceKeysAreAsTheyCome()
    {
        _console.Type("a\rbc");
        Assert.True(_terminal.Has(1));
        Change(without: TerminalSettings.Lines);
        Assert.Equal((4, "a\nbc"), (_terminal.Count, ReadAll()));

        _console.Type("de");
        Assert.True(_terminal.Has(2));
        Change(with: TerminalSettings.Lines);
        _console.Type("f\r");
        Assert.Equal("de|f\n", ReadAll());
    }

    [Fact]
    public void WhatWasTypedCanBeForgotten()
    {
        _console.Type("a\rb");
        Assert.True(_terminal.Has(1));
        _console.Type("c\r");
        Change(without: Local, drops: true);
        Assert.False(_terminal.Has(1));

        _console.Type("d");
        _terminal.Drop();
        Assert.False(_terminal.Has(1));
    }

    [Fact]
    public void ControlCHasTheLineBeNothing()
    {
        _console.Type("a\rb");
        Assert.True(_terminal.Has(1));
        _terminal.Interrupt();
        _console.Type("c\r");
        Assert.Equal("c\n", ReadAll());

        // (NOFLSH)
        Change(with: 0x80);
        _console.Type("d");
        Assert.False(_terminal.Has(1));
        _terminal.Interrupt();
        _console.Type("e\r");
        Assert.Equal("de\n", ReadAll());
    }

    // ---- The console's own lines ----

    private string? ReadLine(int size = 100)
    {
        byte[] bytes = new byte[size];
        return _terminal.ReadLine(bytes) is { } count ? Encoding.UTF8.GetString(bytes, 0, count) : null;
    }

    [Theory]
    [InlineData("aあ😀\r\n", "aあ😀\n")]
    [InlineData("\r\n", "\n")]

    // Ctrl+D ends a line where it is, and the input at the beginning of one; and Ctrl+Z ends that with Enter after it
    [InlineData("ab\u0004", "ab")]
    [InlineData("\u0004", "")]
    [InlineData("\u001a\r\n", "")]
    [InlineData("a\u001a\r\n", "a\u001a\n")]
    [InlineData("", "")]
    public void TheConsoleReadsALine(string line, string read)
    {
        _console.LinesOfItsOwn.Enqueue(line);
        Assert.Equal(read, ReadLine());
        Assert.Equal((1u << 4, false), (_console.Ends, _terminal.Has(1)));
        Assert.Equal("", _console.TakeScreen());
    }

    [Fact]
    public void ALongLineOfTheConsolesComesAsOne()
    {
        string line = string.Concat(Enumerable.Repeat("0123456789", 1000)) + "\r\n";
        _console.LinesOfItsOwn.Enqueue(line);
        Assert.Equal(line[..4000], ReadLine(4000));

        // (and nothing more is asked of the console)
        Assert.Null(ReadLine());
        Assert.Equal(line[4000..^2] + "\n", ReadAll(10000));
    }

    [Fact]
    public void TheConsoleReadsNoLineThatItCannot()
    {
        _console.Type("ab");
        Assert.False(_terminal.Has(1));
        Assert.Null(ReadLine());
        _console.Type("c\r");
        Assert.Null(ReadLine());
        Assert.Equal("abc\n", ReadAll());

        Change(without: TerminalSettings.Echo);
        Assert.Null(ReadLine());
        Change(with: TerminalSettings.Echo);
        _console.LinesOfItsOwn.Enqueue("a\r\n");
        Assert.Equal("a\n", ReadLine());
    }

    [Theory]
    [InlineData((int)TerminalSettings.Key.Erase, "abc!!d\r", "ad\n")]
    [InlineData((int)TerminalSettings.Key.Kill, "ab!c\r", "c\n")]
    [InlineData((int)TerminalSettings.Key.End, "ab!!", "ab|")]
    [InlineData((int)TerminalSettings.Key.EndOfLine, "ab!c\r", "ab!|c\n")]
    [InlineData((int)TerminalSettings.Key.EraseWord, "a b!c\r", "a c\n")]
    [InlineData((int)TerminalSettings.Key.TakeNext, "a!\u007f\r", "a\u007f\n")]
    public void TheConsoleReadsNoLineWithOtherKeysThanItsOwn(int number, string typed, string read)
    {
        var key = (TerminalSettings.Key)number;
        var before = _terminal.Settings;
        var settings = before;
        Set(ref settings, key, '!');
        _terminal.Change(in settings, drops: false);
        Assert.Null(ReadLine());
        _console.Type(typed);
        Assert.Equal(read, ReadAll());

        // (nor where there is no such key)
        Set(ref settings, key, '\0');
        _terminal.Change(in settings, drops: false);
        _console.LinesOfItsOwn.Enqueue("a\r\n");
        Assert.Equal(before[key] == 0 ? "a\n" : null, ReadLine());

        _terminal.Change(in before, drops: false);
        _console.LinesOfItsOwn.Enqueue("a\r\n");
        Assert.Equal("a\n", ReadLine());

        static void Set(ref TerminalSettings settings, TerminalSettings.Key key, char character)
        {
            const int Characters = 17;
            MemoryMarshal.AsBytes(new Span<TerminalSettings>(ref settings))[Characters + (int)key] = (byte)character;
        }
    }

    [Fact]
    public void ControlCEndsTheReadOfTheConsole()
    {
        _console.LinesOfItsOwn.Enqueue(new('a', 4096));
        _console.LinesOfItsOwn.Enqueue(null);
        Assert.Null(ReadLine());
        Assert.Equal(0, _terminal.Count);

        _console.Type("b\r");
        Assert.Equal("b\n", ReadAll());
    }

    // ---- The console's modes ----

    [Fact]
    public void TheSettingsAreThoseOfATerminalOfLinux()
    {
        // (what a pseudo-terminal of Linux has at first, without IXON, VQUIT, VSUSP, VSTART and VSTOP)
        Assert.Equal("0041000005000000BF0000003B8A00000003007F150400010000000000120F1716000000", TextOf(_terminal.Settings));
        Assert.Equal(FakeConsole.AtFirst, _console.InputMode);
    }

    [Fact]
    public void TheConsoleIsAsBeforeWithTheSettingsOfBefore()
    {
        var before = _terminal.Settings;
        var raw = before;
        raw.Local &= ~Local;
        raw.Output &= ~TerminalSettings.Processes;
        _terminal.Change(in raw, drops: true);

        // (a line feed only goes down, which it does where the console takes sequences)
        Assert.Equal((FakeConsole.Others | FakeConsole.Sequences, 0xfu), (_console.InputMode, _console.OutputMode));
        Assert.Equal(TextOf(raw), TextOf(_terminal.Settings));
        _terminal.Change(in before, drops: false);
        Assert.Equal((FakeConsole.AtFirst, 7u), (_console.InputMode, _console.OutputMode));
        Assert.Equal(TextOf(before), TextOf(_terminal.Settings));
    }

    [Fact]
    public void ControlCIsASignalOrAKey()
    {
        Change(without: TerminalSettings.Lines | TerminalSettings.Echo);
        Assert.Equal(FakeConsole.Others | FakeConsole.Sequences | FakeConsole.Signals, _console.InputMode);
        Change(without: TerminalSettings.Signals);
        Assert.Equal(FakeConsole.Others | FakeConsole.Sequences, _console.InputMode);
        Change(with: Local);
        Assert.Equal(FakeConsole.AtFirst, _console.InputMode);
    }

    [Fact]
    public void AnOldConsoleHasNoSequences()
    {
        var console = new FakeConsole { IsOld = true };
        var terminal = new ConsoleTerminal(console);
        var settings = terminal.Settings;
        settings.Local &= ~Local;
        terminal.Change(in settings, drops: false);
        Assert.Equal((FakeConsole.Others, TextOf(settings)), (console.InputMode, TextOf(terminal.Settings)));
    }

    [Fact]
    public void TheSettingsFollowWhatAnotherProgramDoesToTheConsole()
    {
        Assert.Equal(Local, _terminal.Settings.Local & Local);
        _console.InputMode = FakeConsole.Others | FakeConsole.Signals;
        Assert.Equal(TerminalSettings.Signals, _terminal.Settings.Local & Local);
        _console.Type("a");
        Assert.True(_terminal.Has(1));

        _console.InputMode = FakeConsole.Others | FakeConsole.Lines;
        Assert.Equal(TerminalSettings.Lines, _terminal.Settings.Local & Local);

        // (what the console has nothing of stays as the program has set it)
        Change(without: TerminalSettings.Lines, with: TerminalSettings.Echo);
        Assert.Equal(TerminalSettings.Echo, _terminal.Settings.Local & Local);
    }

    [Fact]
    public void TheConsoleIsPutBackAtTheEnd()
    {
        _console.OutputMode = 1;
        var raw = _terminal.Settings;
        raw.Local &= ~Local;
        raw.Output = 0;
        _terminal.Change(in raw, drops: false);
        _console.InputMode |= 0x400;
        _terminal.PutBack();
        Assert.Equal((FakeConsole.AtFirst | 0x400, 1u), (_console.InputMode, _console.OutputMode));

        // (a thread that is still there changes nothing any more)
        _terminal.Change(in raw, drops: false);
        Assert.Equal((FakeConsole.AtFirst | 0x400, 1u), (_console.InputMode, _console.OutputMode));
    }

    /// <summary>Escape sequences and settings change the same mode, one after the other, and are put back so as well.</summary>
    [Theory]
    [InlineData(3u, true, true)]
    [InlineData(3u, true, false)]
    [InlineData(3u, false, true)]
    [InlineData(3u, false, false)]
    [InlineData(1u, true, true)]
    [InlineData(7u, true, true)]
    [InlineData(0xfu, true, true)]
    [InlineData(0xfu, false, false)]
    public void TheConsoleIsPutBackWithWhatElseChangesIt(uint mode, bool beginsWithEscapes, bool endsWithEscapes)
    {
        _console.OutputMode = mode;
        var escapes = new ConsoleEscapes(_ => _console.OutputMode, (_, changed) => _console.SetOutputMode(changed));
        var before = _terminal.Settings;
        var raw = before;
        raw.Output = 0;
        if (beginsWithEscapes)
        {
            escapes.Prepare(1, "\u001b[m");
        }

        _terminal.Change(in raw, drops: false);
        Assert.Equal(0xfu, _console.OutputMode | 2);
        escapes.Prepare(1, "\u001b[m");
        before.Output = TerminalSettings.Processes | TerminalSettings.LineFeedReturns;
        _terminal.Change(in before, drops: false);
        Assert.Equal(7u, _console.OutputMode | 2);
        if (mode != 0xf)
        {
            _terminal.Change(in raw, drops: false);
        }

        foreach (bool isOfEscapes in new[] { endsWithEscapes, !endsWithEscapes })
        {
            (isOfEscapes ? (Action)escapes.PutBack : _terminal.PutBack)();
        }

        Assert.Equal(mode, _console.OutputMode);
    }

    [Fact]
    public void AConsoleThatNobodyChangedIsLeftAlone()
    {
        _ = _terminal.Settings;
        _console.InputMode = 0;
        _terminal.PutBack();
        Assert.Equal((0u, 3u), (_console.InputMode, _console.OutputMode));
    }

    // ---- Programs ----

    /// <summary>What a program writes, and what is typed once it has written a digit: the keys of that number.</summary>
    private sealed class Typist(FakeConsole console, params string[] keys) : MemoryStream
    {
        private Task _typed = Task.CompletedTask;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            if (buffer is [>= (byte)'0' and <= (byte)'9' and var digit])
            {
                string typed = keys[digit - '0'];
                if (typed is [' ', .. var later])
                {
                    _typed = TypeAsync(_typed, later);
                }
                else
                {
                    console.Type(typed);
                }
            }
        }

        private async Task TypeAsync(Task before, string later)
        {
            // (where a machine has much to do, two of these may be over in the other order)
            await Task.Delay(30).ConfigureAwait(false);
            await before.ConfigureAwait(false);
            console.Type(later);
        }
    }

    /// <summary>A program that another one has started takes what that one waits by, which has the console.</summary>
    [Fact]
    public void AnotherProgramLeavesTheConsoleToTheFirst()
    {
        using var descriptors = new EmulatedDescriptors(null) { Console = (_terminal, 1) };
        using var other = new LinuxSyscallHost { SystemDescriptors = descriptors };
        Assert.Equal((_terminal, 1), descriptors.Console);
    }

    private string Run(string source, AddressModel model, params string[] keys)
    {
        using var program = LinuxProgram.BuildWithLibc($"#define NOWHERE {LinuxProgram.NoAddress(model)}L\n" + source, model);
        program.Host.SystemDescriptors = new EmulatedDescriptors(null);
        var output = new Typist(_console, keys);
        program.Host.SetProcessConsole(_terminal, new MemoryStream([], writable: false));
        program.Host.StandardOutput = output;
        Assert.Equal((0, "", ""), (program.Run(), program.Error, string.Join("; ", program.Logged)));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private const string Raw =
        """
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/ioctl.h>
        #include <termios.h>
        #include <time.h>
        #include <unistd.h>

        static struct termios before, now;

        static void set(int how, int minimum, int time)
        {
            now.c_cc[VMIN] = minimum, now.c_cc[VTIME] = time;
            tcsetattr(0, how, &now);
        }

        static void type(char which) { write(1, &which, 1); }

        static void take(int size)
        {
            char text[32] = "";
            int count = read(0, text, size);
            printf(" %d", count < 0 ? -errno : count);
            for (int i = 0; i < count; i++) printf(text[i] > 32 && text[i] < 127 ? "%c" : "<%d>", text[i]);
            printf("\n"), fflush(stdout);
        }

        static int has(int time) { struct pollfd p = { 0, POLLIN }; poll(&p, 1, time); return p.revents; }

        """;

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AProgramReadsKeysAsItsSettingsSay(AddressModel model)
    {
        string output = Run(
            Raw +
            """
            int main(void)
            {
                int count;
                tcgetattr(0, &before);
                now = before;
                cfmakeraw(&now);
                set(TCSAFLUSH, 1, 0);
                type('0'), take(10);
                type('1'), take(10);

                /* Three of them, however they come */
                set(TCSANOW, 3, 0);
                type('2'), printf(" %d", has(60)), fflush(stdout);
                type('3'), printf(" %d", has(-1)), ioctl(0, FIONREAD, &count), printf(" %d", count), take(2);
                printf(" %d", has(0)), type('4'), take(10);

                /* Fewer than that, if the read is for no more */
                type('6'), take(1);
                type('7'), take(2);
                type('4'), take(2), printf(" %d", has(0)), take(1);

                /* What there is, if anything */
                set(TCSANOW, 0, 0);
                take(10), type('5'), has(-1), take(10);

                /* For so long: for the first one, which is there long before a machine with much to do is late, and between any two */
                set(TCSANOW, 0, 1);
                take(10);
                set(TCSANOW, 0, 100);
                type('6'), take(10);
                set(TCSANOW, 5, 1);
                type('7'), take(10);
                type('8'), take(10);

                /* A program that would not wait */
                fcntl(0, F_SETFL, O_NONBLOCK);
                take(10), type('5'), has(-1), take(10);
                set(TCSANOW, 0, 0);
                take(10);
                tcsetattr(0, TCSADRAIN, &before);
                take(10), type('9'), has(-1), take(10), take(10);
                printf(" %d %d\n", (fcntl(0, F_GETFL) & O_NONBLOCK) != 0, (fcntl(0, F_GETFL) & O_ACCMODE) == O_RDWR);
                return 0;
            }
            """, model, "a", " \r\u007f", "bc", " d", "efg", "h", " i", " jk", "lmnopq", "x\ry");
        Assert.Equal(
            """
            0 1a
            1 2<13><127>
            2 03 1 3 2bc
            4 0 4defg
            6 1i
            7 2jk
            4 2ef
             0 1g
             0
            5 1h
             0
            6 1i
            7 2jk
            8 6lmnopq
             -11
            5 1h
             0
             -11
            9 2x<10>
             -11
             1 1

            """, output);
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AProgramWithHandlersReadsLinesAndMayBeInterrupted(AddressModel model)
    {
        string output = Run(
            Raw +
            """
            #include <signal.h>
            #include <sys/time.h>
            static void nothing(int signal) { }
            int main(void)
            {
                struct sigaction action = { .sa_handler = nothing };
                struct itimerval soon = { { 0, 0 }, { 0, 50000 } };
                sigaction(SIGALRM, &action, 0);
                type('0'), take(10);
                setitimer(ITIMER_REAL, &soon, 0);
                type('1'), take(10);
                type('2'), take(10);

                /* As it is told of by poll and by epoll, where only what comes counts */
                struct epoll_event event = { EPOLLIN | EPOLLET }, got;
                int e = epoll_create1(0);
                epoll_ctl(e, EPOLL_CTL_ADD, 0, &event);
                printf(" %d", epoll_wait(e, &got, 1, 20)), fflush(stdout);
                type('0'), printf(" %d", epoll_wait(e, &got, 1, -1)), printf(" %d", epoll_wait(e, &got, 1, 20)), take(10);
                type('1'), printf(" %d", has(60)), fflush(stdout);
                type('2'), printf(" %d", has(-1)), take(10);
                type('3'), printf(" %d", has(-1)), take(10);
                return 0;
            }
            """, model, " x\r", " ab", " \u007fc\r", "\u0004");
        Assert.Equal(
            """
            0 2x<10>
            1 -4
            2 3ac<10>
             00 1 0 2x<10>
            1 02 1 3ac<10>
            3 1 0

            """, output);
        Assert.Equal("x\nab\b \bc\nx\nab\b \bc\n", _console.TakeScreen());
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AProgramAsksForWhatATerminalHas(AddressModel model)
    {
        string output = Run(
            Raw +
            """
            #include <stdlib.h>
            #include <sys/stat.h>
            static void show(const char *name, long result) { printf("%s %ld\n", name, result < 0 ? -(long)errno : result); }
            int main(void)
            {
                struct winsize size = { 0 };
                struct stat status;
                struct { struct termios of; char more[64]; } with = { 0 };
                int count = -1;
                show("isatty", isatty(0));
                show("size", ioctl(0, TIOCGWINSZ, &size));
                printf("%d %d\n", size.ws_row, size.ws_col);
                show("the same size", ioctl(0, TIOCSWINSZ, &size));
                show("drain", tcdrain(0));
                show("flow", tcflow(0, TCOON));
                show("no flow", tcflow(0, 7));
                show("break", tcsendbreak(0, 0));
                show("flush", tcflush(0, TCIOFLUSH));
                show("no flush", tcflush(0, 7));
                show("waiting", ioctl(0, FIONREAD, &count));
                show("written", ioctl(0, TIOCOUTQ, &count));
                printf("%d\n", count);
                show("write", write(0, "to the console\n", 15));
                show("stat", fstat(0, &status));
                printf("%d\n", S_ISCHR(status.st_mode));
                show("line", ioctl(0, TIOCGSERIAL, &with));

                /* The speeds stand behind the rest */
                show("settings", ioctl(0, 0x802c542a, &with));
                unsigned *words = (unsigned *)&with;
                printf("%d %d %d\n", words[9], words[10], words[11]);
                show("set", ioctl(0, 0x402c542b, &with));
                tcgetattr(0, &now);
                printf("%d %d %d\n", cfgetospeed(&now) == B38400, now.c_cc[VEOF], now.c_cc[VMIN]);
                now.c_cc[VERASE] = 'x', now.c_lflag |= NOFLSH;
                show("set", tcsetattr(0, TCSADRAIN, &now));
                memset(&now, 0, sizeof now), tcgetattr(0, &now);
                printf("%c %d\n", now.c_cc[VERASE], (now.c_lflag & NOFLSH) != 0);
                show("no pointer", ioctl(0, 0x5402, NOWHERE));
                return 0;
            }
            """, model);
        Assert.Equal(
            """
            isatty 1
            size 0
            25 80
            the same size 0
            drain 0
            flow 0
            no flow -22
            break 0
            flush 0
            no flush -22
            waiting 0
            written 0
            0
            write 15
            stat 0
            1
            line -25
            settings 0
            38400 38400 0
            set 0
            1 4 1
            set 0
            x 1
            no pointer -14

            """, output);
        Assert.Equal("to the console\n", _console.TakeScreen());
    }
}
