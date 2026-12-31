using System.Runtime.Versioning;

namespace Rilica.Cli.Tests;

// The console of Windows as the terminal that a program is started in. What each program finds is written to a file, since the console
// has what is shown only as somebody sees it.
public sealed partial class ExecutableTests
{
    private const string UsesItsConsole =
        """
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <signal.h>
        #include <stdarg.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/ioctl.h>
        #include <sys/stat.h>
        #include <termios.h>
        #include <unistd.h>

        static FILE *found;
        static struct termios before, now;

        __attribute__((constructor)) static void begin(void) { found = fopen("found.txt", "w"), setvbuf(found, 0, _IONBF, 0); }

        /* What is read, with all that is no letter as a number */
        static void take(int fd)
        {
            unsigned char text[64];
            int count = read(fd, text, sizeof text);
            fprintf(found, "%d:", count < 0 ? -errno : count);
            for (int i = 0; i < count; i++) fprintf(found, text[i] > 32 && text[i] < 127 ? "%c" : "<%x>", text[i]);
            fputc('\n', found);
        }

        static int has(int fd, int time) { struct pollfd p = { fd, POLLIN }; poll(&p, 1, time); return p.revents; }

        static void show(int fd)
        {
            struct termios t;
            int result = tcgetattr(fd, &t);
            fprintf(found, "%d %d %d %d %d\n", result, !!(t.c_lflag & ICANON), !!(t.c_lflag & ECHO), !!(t.c_lflag & ISIG), (t.c_oflag & (OPOST | ONLCR)) == (OPOST | ONLCR));
        }

        static void raw(int fd)
        {
            tcgetattr(fd, &before);
            now = before;
            cfmakeraw(&now);
            tcsetattr(fd, TCSAFLUSH, &now);
        }

        static volatile sig_atomic_t last;
        static void note(int signal) { last = signal; }

        static void handle(int signal)
        {
            struct sigaction action = { .sa_handler = note };
            sigaction(signal, &action, 0);
        }

        """;

    /// <summary>Runs <c>program.dll</c> in a console and gives what it has written to its file, and what was shown.</summary>
    [SupportedOSPlatform("windows")]
    private (string Found, string Shown) RunInConsole(PseudoConsole console, string way, params ReadOnlySpan<(string Word, string Keys)> typed)
    {
        int seen = console.Shown.Length;
        int code = console.Run($"\"{Dotnet}\" program.dll {way}", _directory, typed);
        return ($"{File.ReadAllText(At("found.txt")).ReplaceLineEndings("\n")}{code:x}", console.Shown[seen..]);
    }

    private void CompileForConsole(string main)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Other systems have terminals, for which there are other tests.");
        Assert.Equal(0, Compile(Library.Musl, UsesItsConsole + main, "--executable"));
    }

    [Fact]
    public void ReadsTheKeysOfAConsole()
    {
        CompileForConsole(
            """
            int main(void)
            {
                show(0), show(2);
                raw(0), show(1);
                write(1, "[one]", 5), take(0);
                write(1, "[two]", 5), fprintf(found, "%d ", has(0, -1)), usleep(200000), take(0);
                write(1, "[three]", 7), has(0, -1), usleep(200000), take(0);

                /* By any descriptor of it, and by its name, but one time */
                int tty = open("/dev/tty", O_RDWR);
                write(tty, "[four]", 6), fprintf(found, "%d %d ", has(tty, -1), has(0, 0)), take(2);
                fprintf(found, "%d %d ", has(tty, 0), isatty(tty)), show(tty);

                /* A read for fewer bytes than the settings have one wait for */
                char one = 0;
                now.c_cc[VMIN] = 5, tcsetattr(tty, TCSANOW, &now);
                write(1, "[five]", 6), fprintf(found, "%d ", (int)read(0, &one, 1)), fprintf(found, "%c\n", one);

                /* A line feed only goes down, or to the beginning */
                write(1, "\r\nab\ncd", 7);
                tcsetattr(tty, TCSADRAIN, &before);
                write(1, "\ngh\nij", 6);
                show(0);
                return 0;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            using var console = new PseudoConsole();
            var (found, shown) = RunInConsole(console, "", ("[one]", "a"), ("[two]", "\r\u007f\u0003\u001a\u0004\u001b[A"), ("[three]", "é😀\u001bx"), ("[four]", "q"), ("[five]", "s"));
            Assert.Equal(
                """
                0 1 1 1 1
                0 1 1 1 1
                0 0 0 0 0
                1:a
                1 8:<d><7f><3><1a><4><1b>[A
                8:<c3><a9><f0><9f><98><80><1b>x
                1 1 1:q
                0 1 0 0 0 0 0
                1 s
                0 1 1 1 1
                0
                """, found);
            Assert.DoesNotContain("😀", shown);
        }
    }

    [Fact]
    public void ReadsTheLinesOfAConsole()
    {
        CompileForConsole(
            """
            int main(void)
            {
                /* Those of the console itself, and those of a program that waits for something else as well */
                write(1, "[one]", 5), take(0);
                write(1, "[two]", 5), take(0), take(0);
                write(1, "[three]", 7), take(0);
                write(1, "[four]", 6), fprintf(found, "%d ", has(0, -1)), take(0);

                /* Other keys to correct and end a line, which the console itself does not know */
                tcgetattr(0, &before);
                now = before;
                now.c_cc[VEOF] = '!', now.c_cc[VERASE] = '#';
                tcsetattr(0, TCSANOW, &now);
                write(1, "[keys]", 6), take(0);
                tcsetattr(0, TCSANOW, &before);

                handle(SIGINT);
                write(1, "[five]", 6), take(0), take(0);
                write(1, "[six]", 5), take(0);

                /* One that nobody is to see */
                tcgetattr(0, &before);
                now = before;
                now.c_lflag &= ~(ECHO | ISIG);
                tcsetattr(0, TCSAFLUSH, &now);
                write(1, "[seven]", 7), take(0);
                tcsetattr(0, TCSANOW, &before);

                /* A signal ends the read, and what was typed before it is nothing */
                write(1, "[eight]", 7), take(0), fprintf(found, "%d\n", last);
                write(1, "[nine]", 6), take(0);
                return 0;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            using var console = new PseudoConsole();
            var (found, shown) = RunInConsole(
                console, "",
                ("[one]", "ab\u007f\u001b[Dcé\r"), ("[two]", "ab\u0004"), ("b", "\u0004"), ("[three]", "\u001a\r"), ("[four]", "lin\u007fke\r"), ("[keys]", "ab#c!"),
                ("[five]", "ab\u0004"), ("b", "\u0004"), ("[six]", "あx\u007f\u007fend\r"), ("[seven]", "secrex\u007ft\r"), ("[eight]", "gone"), ("gone", "\u0003"),
                ("[nine]", "last\r"));
            Assert.Equal(
                """
                5:c<c3><a9>a<a>
                2:ab
                0:
                0:
                1 5:like<a>
                2:ac
                2:ab
                0:
                4:end<a>
                7:secret<a>
                -4:
                2
                5:last<a>
                0
                """, found);
            Assert.DoesNotContain("secre", shown);
        }
    }

    [Fact]
    public void KnowsTheSizeOfItsConsole()
    {
        CompileForConsole(
            """
            int main(void)
            {
                struct winsize size;
                last = 0, handle(SIGWINCH), raw(0);
                ioctl(1, TIOCGWINSZ, &size);
                fprintf(found, "%d %d\n", size.ws_col, size.ws_row);
                write(1, "[one]", 5), take(0);
                ioctl(1, TIOCGWINSZ, &size);
                fprintf(found, "%d %d %d %s\n", last, size.ws_col, size.ws_row, getenv("TERM"));
                return 0;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            using var console = new PseudoConsole(70, 20);
            Assert.Equal("70 20\n-4:\n28 100 30 xterm-256color\n0", RunInConsole(console, "", ("[one]", "100x30")).Found);
        }
    }

    /// <summary>A program may have its standard input from elsewhere and its keys from the console, as <c>less</c> does.</summary>
    [Fact]
    public void ReadsTheConsoleBesideAPipe()
    {
        CompileForConsole(
            """
            int main(void)
            {
                int tty = open("/dev/tty", O_RDWR);
                struct stat status;
                fprintf(found, "%d %d %d\n", isatty(0), isatty(1), isatty(tty));
                fprintf(found, "%d ", stat("/dev/tty", &status)), fprintf(found, "%d\n", S_ISCHR(status.st_mode));

                /* It is open for what the program has asked for */
                int reads = open("/dev/tty", O_RDONLY), writes = open("/dev/tty", O_WRONLY);
                fprintf(found, "%d %d %d ", fcntl(reads, F_GETFL) & O_ACCMODE, fcntl(writes, F_GETFL) & O_ACCMODE, fcntl(tty, F_GETFL) & O_ACCMODE);
                fprintf(found, "%d %d ", (int)write(writes, "all", 3), (int)write(reads, "none", 4)), fprintf(found, "%d ", errno), take(writes);
                take(0), take(0);
                raw(tty), write(tty, "[one]", 5), take(tty);

                /* By what is open for writing at first sight */
                write(2, "[two]", 5), take(2);
                return 0;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            using var console = new PseudoConsole();
            int code = console.Run($"cmd /c \"echo piped| \"{Dotnet}\" program.dll\"", _directory, ("[one]", "a"), ("[two]", "b"));
            Assert.Equal("0 1 1\n0 1\n0 1 2 3 -1 9 -9:\n7:piped<d><a>\n0:\n1:a\n1:b\n0", $"{File.ReadAllText(At("found.txt")).ReplaceLineEndings("\n")}{code}");
        }
    }

    /// <summary>A line that the console itself reads, since the program had no handlers, is over once Ctrl+C has come for one that another thread has set.</summary>
    [Fact]
    public void ControlCInterruptsALineThatBeganBeforeItsHandler()
    {
        CompileForConsole(
            """
            #include <pthread.h>
            static void *later(void *nothing) { usleep(300000), handle(SIGINT), write(1, "[one]", 5); return 0; }
            int main(void)
            {
                pthread_t thread;
                pthread_create(&thread, 0, later, 0);
                take(0), fprintf(found, "%d\n", last);
                write(1, "[two]", 5), take(0);
                return 0;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            using var console = new PseudoConsole();
            Assert.Equal("-4:\n2\n5:last<a>\n0", RunInConsole(console, "", ("[one]", "gone"), ("gone", "\u0003"), ("[two]", "last\r")).Found);
        }
    }

    /// <summary>Whatever a program sets is as it was when it is over, however that comes: nobody else puts the console back.</summary>
    [Fact]
    public void LeavesItsConsoleAsItWas()
    {
        CompileForConsole(
            """
            int main(int count, char **arguments)
            {
                show(0);
                if (count == 1) return 0;
                raw(0);
                switch (*arguments[1])
                {
                    case 'a': abort();
                    case 'i': now.c_lflag |= ISIG, tcsetattr(0, TCSANOW, &now), write(1, "[one]", 5), take(0);
                    case 'f': *(volatile int *)8 = 1;
                }

                return 5;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            using var console = new PseudoConsole();
            foreach (var (way, code) in new[] { ("returns", "5"), ("aborts", "86"), ("faults", "c0000005"), ("is interrupted", "c000013a") })
            {
                (string, string)[] typed = way[0] == 'i' ? [("[one]", "\u0003")] : [];
                Assert.Equal($"0 1 1 1 1\n{code}", RunInConsole(console, way, typed).Found);
                Assert.Equal("0 1 1 1 1\n0", RunInConsole(console, "").Found);
            }
        }
    }
}
