using System.Diagnostics;
using System.Text;
using Rilica.LinuxSyscalls;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// The terminal that a program is started in: its settings, and who may change them. What each program writes is what it writes
// when it is built for the system itself. (They were run on Linux on x64, by glibc.)
public sealed partial class ExecutableTests
{
    /// <summary>
    /// Runs <c>program.dll</c> in a terminal of its own, and types there: each of the keys once the program has written the
    /// word that goes with them, as they would else be of the settings before.
    /// </summary>
    private (int ExitCode, string Output) RunInTerminal(params (string Word, string Keys)[] typed) => RunInTerminal(CommandInTerminal, typed);

    private (int ExitCode, string Output) RunInTerminal(string command, params (string Word, string Keys)[] typed)
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows() && File.Exists("/usr/bin/script"), "What gives a program a terminal here is the system's script.");
        string[] arguments = OperatingSystem.IsLinux() ? ["-qec", command, "/dev/null"] : ["-q", "/dev/null", "/bin/sh", "-c", command];
        var start = new ProcessStartInfo("/usr/bin/script", arguments) { WorkingDirectory = _directory, RedirectStandardInput = true, RedirectStandardOutput = true };
        start.Environment["COMMAND"] = $"{CommandInTerminal} background";
        start.Environment["PROGRAM"] = CommandInTerminal;
        using var process = Process.Start(start)!;
        using var limit = new Timer(_ => process.Kill(entireProcessTree: true), null, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
        var output = new StringBuilder();
        var next = new Queue<(string Word, string Keys)>(typed);
        while (process.StandardOutput.Read() is >= 0 and var read)
        {
            output.Append((char)read);
            if (next.TryPeek(out var expected) && output.ToString().EndsWith(expected.Word, StringComparison.Ordinal))
            {
                process.StandardInput.Write(expected.Keys);
                process.StandardInput.Flush();
                next.Dequeue();
            }
        }

        process.WaitForExit();
        return (process.ExitCode, output.ToString().ReplaceLineEndings("\n"));
    }

    private string CommandInTerminal => $"exec {Dotnet} {At("program.dll")}";

    [Fact]
    public void KnowsTheSizeOfItsTerminal()
    {
        const string Source =
            """
            #include <stdio.h>
            #include <sys/ioctl.h>
            int main(void)
            {
                struct winsize size;
                printf("%d", ioctl(1, TIOCGWINSZ, &size));
                printf(" %d %d", size.ws_row, size.ws_col);
                size.ws_row = 44;
                printf(" %d", ioctl(0, TIOCSWINSZ, &size));
                size.ws_row = 0;
                printf(" %d", ioctl(1, TIOCGWINSZ, &size));
                printf(" %d", size.ws_row);
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal((0, "0 33 77 0 0 44"), RunInTerminal($"stty rows 33 cols 77; {CommandInTerminal}"));

        // (which is not one)
        Assert.StartsWith("-1", Run().Output);
    }

    /// <summary>Of what is no terminal everything about one fails, with the error of Linux on each system.</summary>
    [Fact]
    public void HasNoSettingsOfWhatIsNoTerminal()
    {
        const string Source =
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <sys/ioctl.h>
            #include <sys/socket.h>
            #include <termios.h>
            #include <unistd.h>

            static void show(long result) { printf(" %ld", result < 0 ? -(long)errno : result); }

            int main(int count, char **arguments)
            {
                int ends[2], sockets[2];
                struct termios t = { 0 };
                pipe(ends);
                socketpair(AF_UNIX, SOCK_STREAM, 0, sockets);
                int file = open(arguments[1], O_RDWR | O_CREAT, 0600);
                int of[] = { 0, 1, ends[0], sockets[0], file, 99 };
                for (int i = 0; i < 6; i++)
                {
                    show(tcgetattr(of[i], &t));
                    show(tcsetattr(of[i], TCSANOW, &t));
                    show(tcgetpgrp(of[i]));
                    show(tcdrain(of[i]));
                    show(ioctl(of[i], TIOCSWINSZ, &t));
                    show(isatty(of[i]));
                    printf("\n");
                }

                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        var none = string.Concat(Enumerable.Repeat(" -25 -25 -25 -25 -25 0\n", 5));
        Assert.Equal((0, $"{none} -9 -9 -9 -9 -9 0\n", ""), Run("", Path.Combine(_directory, "file")));
    }

    private const string UsesItsTerminal =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/epoll.h>
        #include <sys/ioctl.h>
        #include <termios.h>
        #include <unistd.h>

        static int has(int fd, int time)
        {
            struct pollfd p = { fd, POLLIN };
            poll(&p, 1, time);
            return p.revents;
        }

        int main(void)
        {
            char key = 0, line[8] = "";
            struct termios before, raw, found;
            struct epoll_event event = { .events = EPOLLIN };
            setvbuf(stdout, 0, _IONBF, 0);
            int tty = open("/dev/tty", O_RDWR | O_CLOEXEC);
            printf("%d %d", isatty(0), isatty(tty));
            printf(" %d %d", tcgetpgrp(tty) == getpgrp(), tcgetsid(0) == getsid(0));
            printf(" %d %d\n", tcgetattr(0, &before), tcgetattr(tty, &found));

            // What one descriptor has changed the others have
            raw = before;
            cfmakeraw(&raw);
            raw.c_oflag |= OPOST;
            printf("%d", tcsetattr(tty, TCSAFLUSH, &raw));
            printf(" %d", tcgetattr(1, &found));
            printf(" %d\n", (found.c_lflag & (ICANON | ECHO | ISIG)) == 0);

            // Nobody has typed anything, wherever that is looked for
            int epoll = epoll_create1(0);
            epoll_ctl(epoll, EPOLL_CTL_ADD, tty, &event);
            printf("%d %d %d\n", has(0, 0), has(tty, 0), epoll_wait(epoll, &event, 1, 0));

            // (Ctrl+C, Ctrl+D and Ctrl+Z are keys as any other: each is read by another descriptor)
            printf("keys\n");
            printf("%d", epoll_wait(epoll, &event, 1, 60000));
            int of[] = { 0, tty, 1, 2 };
            for (int i = 0; i < 4; i++)
            {
                printf(" %zd", read(of[i], &key, 1));
                printf(" %d", key);
            }

            printf("\n%d", has(tty, 0));
            printf(" %d", fcntl(0, F_GETFL) & O_ACCMODE);
            printf(" %d", fcntl(1, F_GETFL) & O_ACCMODE);
            write(0, " written\n", 9);

            printf("%d\n", tcsetattr(0, TCSADRAIN, &before));
            printf("line\n");
            printf("%zd", read(2, line, sizeof line));
            printf(" %s", line);
            tcgetattr(tty, &found);
            printf("%d\n", !memcmp(&found, &before, 4 * sizeof(tcflag_t)));
            return 0;
        }
        """;

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void ReadsKeysFromItsTerminal(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "What a console of Windows does is in ExecutableTests.Consoles.cs.");
        Assert.Equal(0, Compile(Library.Musl, UsesItsTerminal, "--executable", "--address-model", model));
        Assert.Equal(
            (0, """
            1 1 1 1 0 0
            0 0 1
            0 0 0
            keys
            1 1 3 1 4 1 26 1 122
            0 2 2 written
            0
            line
            ab\b \bc
            3 ac
            1

            """.Replace("\\b", "\b")),
            RunInTerminal(("keys\r\n", "\u0003\u0004\u001az"), ("line\r\n", "ab\u007fc\r")));
    }

    private const string IsInTheBackground =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/wait.h>
        #include <termios.h>
        #include <time.h>
        #include <unistd.h>

        extern char **environ;
        static volatile sig_atomic_t count, last;
        static void handler(int signal) { count++; last = signal; }

        static void set(int signal, void (*handler)(int))
        {
            struct sigaction action = { .sa_handler = handler };
            sigaction(signal, &action, 0);
        }

        static long now(void)
        {
            struct timespec t;
            clock_gettime(CLOCK_MONOTONIC, &t);
            return t.tv_sec * 1000 + t.tv_nsec / 1000000;
        }

        static void show(const char *name, long result)
        {
            printf("%s %ld", name, result < 0 ? -(long)errno : result);
            printf(" %d %d\n", count, last);
            count = last = 0;
        }

        /* What is in the background of its terminal, and may not change it nor read from it unless it says something of the signals for that */
        static int background(void)
        {
            char key;
            long begun, taken = 0;
            struct termios t;
            sigset_t both, before;
            printf("%d %d\n", tcgetattr(0, &t), tcgetpgrp(0) == getpgrp());
            sigemptyset(&both);
            sigaddset(&both, SIGTTOU);
            sigaddset(&both, SIGTTIN);
            int result;

            set(SIGTTOU, SIG_IGN);
            set(SIGTTIN, SIG_IGN);
            show("ignored", tcsetattr(0, TCSANOW, &t));
            begun = now(), result = read(0, &key, 1), taken += now() - begun;
            show("ignored", result);

            set(SIGTTOU, handler);
            set(SIGTTIN, handler);
            show("handled", tcsetattr(0, TCSANOW, &t));
            begun = now(), result = read(0, &key, 1), taken += now() - begun;
            show("handled", result);

            /* (a call right behind one that was interrupted has a signal of its own) */
            for (int i = 0; i < 100; i++) read(0, &key, 1);
            show("each", 0);

            sigprocmask(SIG_BLOCK, &both, &before);
            show("blocked", tcsetattr(0, TCSANOW, &t));
            begun = now(), result = read(0, &key, 1), taken += now() - begun;
            show("blocked", result);

            /* (as a shell takes the terminal for itself) */
            int is_done = tcsetpgrp(0, getpgrp()) == 0;
            printf("taken %d %d\n", is_done, tcgetpgrp(0) == getpgrp());
            is_done = tcsetpgrp(0, getppid()) == 0;
            printf("given back %d %d\n", is_done, tcgetpgrp(0) == getppid());
            sigprocmask(SIG_SETMASK, &before, 0);

            /* (each of the three reads is told at once, and none waits for a signal that does not come) */
            printf("soon %d\n", taken < 2500);

            /* Without a word the system stops it, and it goes on with the same call */
            set(SIGTTOU, SIG_DFL);
            result = tcsetattr(0, TCSANOW, &t);
            printf("went on %d\n", result);
            return 0;
        }

        int main(int count, char **arguments)
        {
            pid_t child;
            posix_spawnattr_t attributes;
            int status;
            setvbuf(stdout, 0, _IOLBF, 1000);
            if (count > 1 && !strcmp(arguments[count - 1], "background")) return background();

            char *given[] = { "sh", "-c", getenv("COMMAND"), 0 };
            posix_spawnattr_init(&attributes);
            posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP);
            if (posix_spawn(&child, "/bin/sh", 0, &attributes, given, environ)) return 1;
            waitpid(child, &status, WUNTRACED);
            printf("stopped %d %d\n", WIFSTOPPED(status), WIFSTOPPED(status) && WSTOPSIG(status) == SIGTTOU);
            printf("foreground %d\n", tcsetpgrp(0, child));
            kill(-child, SIGCONT);
            waitpid(child, &status, 0);
            signal(SIGTTOU, SIG_IGN);
            printf("ended %d %d\n", WIFEXITED(status), WEXITSTATUS(status));
            int result = tcsetpgrp(0, getpgrp());
            printf("back %d\n", result);
            return 0;
        }
        """;

    [Fact]
    public void ChangesItsTerminalFromTheBackground()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has nothing like the background of a terminal.");
        Assert.Equal(0, Compile(Library.Musl, IsInTheBackground, "--executable"));
        Assert.Equal(
            (0, """
            0 0
            ignored 0 0 0
            ignored -5 0 0
            handled -4 1 22
            handled -4 1 21
            each 0 100 21
            blocked 0 0 0
            blocked -5 0 0
            taken 1 1
            given back 1 1
            soon 1
            stopped 1 1
            foreground 0
            went on 0
            ended 1 0
            back 0

            """),
            RunInTerminal());
    }

    /// <summary>
    /// A terminal is as the program has left it when that goes on after a stop (Ctrl+Z and <c>fg</c>), and when it is over: nobody but the
    /// program changes it.
    /// </summary>
    [Fact]
    public void FindsItsTerminalAsItWasAfterAStop()
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <signal.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/wait.h>
            #include <termios.h>
            #include <unistd.h>

            extern char **environ;
            static struct termios before, raw, found;
            static void nothing(int signal) { }
            static int is_raw(void) { return tcgetattr(0, &found) == 0 && !(found.c_lflag & ICANON); }
            static void stop(void) { raise(SIGTSTP); }

            static int stopped(const char *way)
            {
                tcgetattr(0, &before);
                raw = before;
                raw.c_lflag &= ~(ICANON | ECHO);
                if (!strcmp(way, "handler"))
                {
                    /* What has a handler before it changes the terminal, and leaves that as it has made it */
                    signal(SIGWINCH, nothing);
                    tcsetattr(0, TCSANOW, &raw);
                    stop();
                    usleep(200000);
                    printf("%s %d\n", way, is_raw());

                    /* As a pager does: the terminal is as before while the program stands still, and as the program wants it right after */
                    int kept = 0;
                    for (int i = 0; i < 20; i++)
                    {
                        tcsetattr(0, TCSANOW, &before);
                        stop();
                        tcsetattr(0, TCSANOW, &raw);
                        usleep(20000);
                        kept += is_raw();
                    }

                    printf("%s %d\n", way, kept);
                }
                else if (!strcmp(way, "command"))
                {
                    /* (which has the process be told of its children) */
                    int result = system("exit 3");
                    tcsetattr(0, TCSANOW, &raw);
                    stop();
                    usleep(200000);
                    printf("%s %d %d\n", way, WEXITSTATUS(result), is_raw());
                }
                else
                {
                    /* What changes the terminal before it has a handler, and changes it back at its end */
                    tcsetattr(0, TCSANOW, &raw);
                    signal(SIGWINCH, nothing);
                    stop();
                    usleep(200000);
                    printf("%s %d\n", way, is_raw());
                    tcsetattr(0, TCSANOW, &before);
                }

                return 0;
            }

            int main(int count, char **arguments)
            {
                static const char *ways[] = { "handler", "command", "raw" };
                char command[1000];
                setvbuf(stdout, 0, _IOLBF, 1000);
                if (count > 1) return stopped(arguments[count - 1]);

                signal(SIGTTOU, SIG_IGN);
                tcgetattr(0, &before);
                for (int i = 0; i < 3; i++)
                {
                    pid_t child;
                    int status, stops = 0;
                    posix_spawnattr_t attributes;
                    char *given[] = { "sh", "-c", command, 0 };
                    sigset_t defaults;
                    sigemptyset(&defaults);
                    sigaddset(&defaults, SIGTTOU);
                    snprintf(command, sizeof command, "%s %s", getenv("PROGRAM"), ways[i]);
                    posix_spawnattr_init(&attributes);
                    posix_spawnattr_setflags(&attributes, POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_SETSIGDEF);
                    posix_spawnattr_setsigdefault(&attributes, &defaults);
                    if (posix_spawn(&child, "/bin/sh", 0, &attributes, given, environ)) return 1;
                    tcsetpgrp(0, child);
                    while (waitpid(child, &status, WUNTRACED) == child && WIFSTOPPED(status))
                    {
                        /* (it may have been stopped as it was not yet in the foreground) */
                        stops += WSTOPSIG(status) == SIGTSTP;
                        kill(-child, SIGCONT);
                    }

                    tcsetpgrp(0, getpgrp());
                    printf("%s ended %d after %d, raw %d\n", ways[i], status, stops, is_raw());
                    tcsetattr(0, TCSANOW, &before);
                }

                return 0;
            }
            """;
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows stops no programs.");
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal(
            (0, """
            handler 1
            handler 20
            handler ended 0 after 21, raw 1
            command 3 1
            command ended 0 after 1, raw 1
            raw 1
            raw ended 0 after 1, raw 0

            """),
            RunInTerminal());
    }

    /// <summary>What a program reads and writes is what there is, and it waits only if it wants to.</summary>
    [Fact]
    public void WaitsForItsTerminalAsItIsAsked()
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/ioctl.h>
            #include <termios.h>
            #include <unistd.h>

            static void show(long result) { printf(" %ld", result < 0 ? -(long)errno : result); }

            int main(void)
            {
                char text[32];
                int count = 0;
                struct termios before, t;
                setvbuf(stdout, 0, _IONBF, 0);
                tcgetattr(0, &before);
                t = before;
                t.c_lflag &= ~ECHO;
                tcsetattr(0, TCSANOW, &t);

                /* Lines that were typed ahead, with an end of the input between them: a read of the library's has two buffers */
                printf("lines\n");
                usleep(500000);
                show(fread(text, 1, 3, stdin));
                show(feof(stdin) != 0);
                clearerr(stdin);
                show(fgets(text, sizeof text, stdin) != 0);
                printf(" %s", text);

                /* Less than what a read waits for, which one that does not wait has as well */
                t.c_lflag &= ~ICANON;
                t.c_cc[VMIN] = 4, t.c_cc[VTIME] = 0;
                tcsetattr(0, TCSANOW, &t);
                fcntl(0, F_SETFL, O_RDWR | O_NONBLOCK);
                show(read(0, text, sizeof text));
                printf("keys\n");
                while ((count = read(0, text, sizeof text)) < 0 && errno == EAGAIN) usleep(1000);
                show(count);
                show(read(0, text, sizeof text));
                t.c_cc[VMIN] = 0;
                tcsetattr(0, TCSANOW, &t);
                show(read(0, text, sizeof text));
                show((fcntl(0, F_GETFL) & O_NONBLOCK) != 0);
                fcntl(0, F_SETFL, O_RDWR);
                printf("\n");

                /* A terminal that stands still (Ctrl+S) */
                tcflow(1, TCOOFF);
                fcntl(1, F_SETFL, O_RDWR | O_NONBLOCK);
                long still = write(1, "lost", 4) < 0 ? -errno : 0;
                tcflow(1, TCOON);
                show(still);
                show(write(1, "seen", 4));
                fcntl(1, F_SETFL, O_RDWR);
                printf("\n");
                tcsetattr(0, TCSANOW, &before);
                return 0;
            }
            """;
        Assert.SkipWhen(OperatingSystem.IsWindows(), "What a console of Windows does is in ExecutableTests.Consoles.cs.");
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));

        // (macOS takes what is written to a terminal that stands still, and shows it later: natively as well)
        string still = OperatingSystem.IsMacOS() ? "lost 0" : " -11";
        Assert.Equal((0, $"lines\n 2 1 1 c\n -11keys\n 1 -11 0 1\n{still}seen 4\n"), RunInTerminal(("lines\r\n", "a\r\u0004c\r"), ("keys\r\n", "x")));
    }

    /// <summary>
    /// An application that has no terminal gets none by a program that it runs: it would end with that (<c>SIGHUP</c>). A program by itself
    /// gets the first one that it opens, unless it says otherwise.
    /// </summary>
    [Fact]
    public void ItsApplicationGetsNoTerminalByIt()
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <unistd.h>

            int main(void)
            {
                int master = posix_openpt(O_RDWR | O_NOCTTY);
                grantpt(master), unlockpt(master);
                int slave = open(ptsname(master), O_RDWR);
                int own = open("/dev/tty", O_RDWR);
                printf("%d %d", isatty(slave), own < 0 ? -errno : 1);
                return 0;
            }
            """;
        const string Application =
            """
            using Rilica.LinuxSyscalls;
            namespace Own;
            public static class Host
            {
                public static unsafe int Run(string[] arguments, delegate*<void*, void> start)
                {
                    using var output = new System.IO.MemoryStream();
                    int result = Tool.RunAsync(new ProgramOptions { StandardOutput = output }).GetAwaiter().GetResult();
                    System.IO.File.WriteAllBytes("output.txt", output.ToArray());
                    return result;
                }
            }
            """;
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid"), "Only Linux has the terminals that a C library of Linux opens (/dev/pts).");
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal((0, "1 1", ""), RunCommand("/usr/bin/setsid", "", "-w", Dotnet, At("program.dll")));

        Assert.Equal(0, Compile(Library.Musl, Source, "--hosted", "Tool"));
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Application, File.ReadAllBytes(typeof(LinuxSyscallHost).Assembly.Location), File.ReadAllBytes(At("program.dll"))));
        string[] inputs = Inputs(Library.Musl, "int main(void) { return 0; }");
        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("application.dll"), "--main", "Own.Host,Own", "--reference", At("Own.dll"), "--reference", At("program.dll")]));
        Assert.Equal((0, "", ""), RunCommand("/usr/bin/setsid", "", "-w", Dotnet, At("application.dll")));
        Assert.Equal("1 -6", File.ReadAllText(At("output.txt")));
    }
}
