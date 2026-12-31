using System.Diagnostics;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Other programs that a program starts which is a part of another process, that of the tests. (Those that a program starts which
/// is a process by itself are in <c>ExecutableTests</c>.)
/// </summary>
public sealed class ProcessTests : IDisposable
{
    private const string HasNoProcesses = "Other programs are started on Linux and on macOS.";
    private const int NotImplemented = 38, Access = 13;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-processes-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private LinuxProgram Build(string source, AddressModel model, bool startsProcesses = true)
    {
        var program = LinuxProgram.BuildWithLibc(source, model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;
        program.Host.StartsProcesses = startsProcesses;
        return program;
    }

    private const string Commands =
        """
        #include <errno.h>
        #include <stdio.h>
        #include <stdlib.h>
        int main(void)
        {
            char line[100] = "nothing";
            printf("%d", system("exit 3"));
            printf(" %d", errno);
            FILE *command = popen("basename \"$PWD\"; echo told >&2", "r");
            if (command) fgets(line, sizeof line, command);
            printf(" %s %d", line, command ? pclose(command) : errno);
            return 0;
        }
        """;

    [Fact]
    public void AreRefusedWhereTheHostIsNotToldThatTheProgramMayStartThem()
    {
        using var program = Build(Commands, AddressModel.Isolated, startsProcesses: false);

        Assert.Equal(0, program.Run());
        int error = OperatingSystem.IsWindows() ? NotImplemented : Access;
        Assert.Equal($"-1 {error} nothing {error}", program.Output);
        Assert.Contains(OperatingSystem.IsWindows() ? "ENOSYS" : nameof(LinuxSyscallHost.StartsProcesses), Assert.Single(program.Logged));
    }

    /// <summary>They would have all files, where the program has those under a directory.</summary>
    [Fact]
    public void AreRefusedToAProgramThatHasNotAllFiles()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(Commands, AddressModel.Host);
        program.Host.RootDirectory = _directory;

        Assert.Equal(0, program.Run());
        Assert.Equal($"-1 {Access} nothing {Access}", program.Output);
        Assert.Contains(nameof(LinuxSyscallHost.RootDirectory), Assert.Single(program.Logged));
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void RunInTheDirectoryOfTheProgramAndNotWithItsStreams(AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(Commands, model);

        Assert.Equal(0, program.Run());
        Assert.Equal($"768 0 {Path.GetFileName(_directory)}\n 0", program.Output);

        // (what the test gave the host in place of the two outputs is nothing of the system's; the input is Stream.Null, which others
        // have as it is)
        Assert.Equal("", program.Error);
        Assert.Equal(2, program.Logged.Count);
        Assert.All(program.Logged, static line => Assert.Contains(nameof(Stream), line));
    }

    [Theory]
    [InlineData(AddressModel.Host, false)]
    [InlineData(AddressModel.Isolated, false)]
    [InlineData(AddressModel.Isolated, true)]
    public void AreWaitedForAsInAProcessOfItsOwn(AddressModel model, bool asOnMacOS)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(ProcessPrograms.Waits, model);
        if (asOnMacOS)
        {
            Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux takes the place of macOS here.");
            program.Host.SystemDescriptors = new EmulatedDescriptors(new MacOSLikeSockets());
        }

        Assert.Equal(0, program.Run());
        Assert.Equal(ProcessPrograms.OutputOfWaits.ReplaceLineEndings("\n") + "\n", program.Output);
    }

    /// <summary>
    /// The process that the program is in may have started some too, and is told of all: the program hears only of its own, and of
    /// each once.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public async Task TellTheProgramOfTheirEnd(AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(
            """
            #include <signal.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <sys/wait.h>
            #include <unistd.h>
            static volatile int count, process, status;
            static void informed(int signal, siginfo_t *info, void *context) { count++; process = info->si_pid; status = info->si_status; }
            int main(void)
            {
                sigset_t set, none;
                sigemptyset(&none);
                sigemptyset(&set);
                sigaddset(&set, SIGCHLD);
                sigprocmask(SIG_BLOCK, &set, 0);
                struct sigaction action = { .sa_sigaction = informed, .sa_flags = SA_SIGINFO };
                sigaction(SIGCHLD, &action, 0);
                int bad = 0;
                for (int i = 0; i < 20; i++)
                {
                    char script[20];
                    snprintf(script, sizeof script, "exit %d", i);
                    char *arguments[] = { "sh", "-c", script, 0 }, *variables[] = { 0 };
                    pid_t child;
                    count = 0;
                    posix_spawn(&child, "/bin/sh", 0, 0, arguments, variables);
                    while (!count) sigsuspend(&none);
                    if (count != 1 || process != child || status != i || waitpid(child, 0, 0) != child) bad++;
                }

                printf("%d", bad);
                return 0;
            }
            """, model);
        using var stop = new CancellationTokenSource();
        var others = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var other = Process.Start("true");
                other.WaitForExit();
            }
        }, TestContext.Current.CancellationToken);

        Assert.Equal(0, program.Run());
        stop.Cancel();
        await others;
        Assert.Equal("0", program.Output);
    }

    /// <summary>One thread waits for a process, and another one asks for any: whichever is told of the end, the signal comes once.</summary>
    [Fact]
    public void TellTheProgramOfAnEndThatTwoThreadsAskFor()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(
            """
            #include <pthread.h>
            #include <signal.h>
            #include <spawn.h>
            #include <stdatomic.h>
            #include <stdio.h>
            #include <sys/wait.h>
            #include <unistd.h>
            static atomic_int count, ends;
            static void note(int signal) { count++; }
            static void *asks(void *argument)
            {
                while (!ends) waitpid(-1, 0, WNOHANG);
                return 0;
            }

            int main(void)
            {
                pthread_t thread;
                signal(SIGCHLD, note);
                pthread_create(&thread, 0, asks, 0);
                int bad = 0;
                for (int i = 1; i <= 300; i++)
                {
                    char *arguments[] = { "sh", "-c", ":", 0 }, *variables[] = { 0 };
                    pid_t child;
                    posix_spawn(&child, "/bin/sh", 0, 0, arguments, variables);
                    while (waitpid(child, 0, 0) > 0) { }
                    for (int j = 0; j < 200 && count < i; j++) usleep(1000);
                    if (count != i) bad++;
                    count = i;
                }

                ends = 1;
                pthread_join(thread, 0);
                printf("%d", bad);
                return 0;
            }
            """, AddressModel.Host);

        Assert.Equal(0, program.Run());
        Assert.Equal("0", program.Output);
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AreNotWaitedForWhereASignalComes(AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(ProcessPrograms.Signals, model);

        Assert.Equal(0, program.Run());
        Assert.Equal(ProcessPrograms.OutputOfSignals.ReplaceLineEndings("\n") + "\n", program.Output);
    }

    /// <summary>There is no other program in the place of a part of a process.</summary>
    [Fact]
    public void AreNotPutInThePlaceOfTheWholeProcess()
    {
        const string Source =
            """
            #include <errno.h>
            #include <stdio.h>
            #include <unistd.h>
            int main(void)
            {
                int result = execl("/bin/sh", "sh", "-c", "echo no", (char *)0);
                printf("%d %d", result, errno);
                return 0;
            }
            """;
        using var program = Build(Source, AddressModel.Isolated);

        Assert.Equal(0, program.Run());
        Assert.Equal($"-1 {NotImplemented}", program.Output);
        Assert.Contains("ENOSYS", Assert.Single(program.Logged));
    }

    /// <summary>No C library has the last argument, which would be left as it was.</summary>
    /// <summary>A counter is behind it here, which would give the other program a number in place of a signal.</summary>
    [Fact]
    public void HaveNoDescriptorOfTheProgramsSignals()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        using var program = Build(
            """
            #include <signal.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/signalfd.h>
            #include <unistd.h>
            static int opens(int descriptor)
            {
                char command[60];
                snprintf(command, sizeof command, "(: <&%d) 2>/dev/null", descriptor);
                return system(command) == 0;
            }
            int main(void)
            {
                sigset_t set;
                int ends[2];
                sigemptyset(&set);
                sigaddset(&set, SIGUSR1);
                if (pipe(ends) || !opens(ends[0])) return 1;
                int signals = signalfd(-1, &set, 0), same = dup(signals);
                if (signals < 0 || same < 0) return 2;
                return opens(signals) || opens(same) ? 3 : 0;
            }
            """, AddressModel.Host);

        Assert.Equal(0, program.Run());
        Assert.Contains(program.Logged, static line => line.Contains("it is closed there"));
    }

    [Fact]
    public void AreNotWaitedForWithAnArgumentThatNothingIsDoneWith()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        const string Source =
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <stdio.h>
            #include <sys/resource.h>
            #include <sys/syscall.h>
            #include <sys/wait.h>
            #include <unistd.h>
            int main(void)
            {
                siginfo_t info;
                struct rusage usage;
                for (int i = 0; i < 2; i++) printf("%ld %d;", syscall(SYS_waitid, P_ALL, 0, &info, WEXITED | WNOHANG, i ? &usage : 0), errno);
                return 0;
            }
            """;
        using var program = Build(Source, AddressModel.Isolated);

        Assert.Equal(0, program.Run());
        Assert.Equal("-1 10;-1 38;", program.Output);
    }

    /// <summary>What a program reads that waits for it in a <c>poll</c> meanwhile, and what the host makes itself on macOS.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HaveTheOtherEndOfAPipe(bool asOnMacOS)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        Assert.SkipUnless(!asOnMacOS || OperatingSystem.IsLinux(), "Linux takes the place of macOS here.");
        const string Source =
            """
            #include <fcntl.h>
            #include <poll.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/epoll.h>
            #include <sys/eventfd.h>
            #include <sys/wait.h>
            #include <unistd.h>
            int main(void)
            {
                int to[2], from[2], status, e = epoll_create1(EPOLL_CLOEXEC);
                char text[100] = "", *arguments[] = { "sh", "-c", "read line; sleep 0.1; echo got $line; read line; echo and $line; (: <&9) 2>/dev/null || echo closed", 0 }, *variables[] = { "PATH=/usr/bin:/bin", 0 };
                pid_t child;
                posix_spawn_file_actions_t actions;
                pipe2(to, O_CLOEXEC);
                pipe2(from, O_CLOEXEC);
                posix_spawn_file_actions_init(&actions);
                posix_spawn_file_actions_adddup2(&actions, to[0], 0);
                posix_spawn_file_actions_adddup2(&actions, from[1], 1);
                #ifdef EMULATED
                posix_spawn_file_actions_adddup2(&actions, eventfd(1, EFD_CLOEXEC), 9);
                #endif
                if (posix_spawn(&child, "/bin/sh", &actions, 0, arguments, variables)) return 1;
                close(to[0]);
                close(from[1]);
                struct pollfd answer = { from[0], POLLIN };
                printf("%d", poll(&answer, 1, 20));
                write(to[1], "one\n", 4);
                printf(" %d %x", poll(&answer, 1, 10000), answer.revents);
                printf(" %zd %s", read(from[0], text, 99), text);
                struct epoll_event event = { EPOLLIN | EPOLLET, { .u64 = 7 } }, found = { 0 };
                epoll_ctl(e, EPOLL_CTL_ADD, from[0], &event);
                printf("%d", epoll_wait(e, &found, 1, 20));
                write(to[1], "two\n", 4);
                printf(" %d %x", epoll_wait(e, &found, 1, 10000), found.events & EPOLLIN);
                waitpid(child, &status, 0);
                printf(" %d", status);
                memset(text, 0, sizeof text);
                for (ssize_t count; (count = read(from[0], text, 99)) > 0;) printf("%s%.*s", found.events ? " " : "", (int)count, text), found.events = 0;
                while (poll(&answer, 1, 10000) == 1 && answer.revents != POLLHUP) usleep(1000);
                return 0;
            }
            """;
        using var program = LinuxProgram.BuildWithLibc((asOnMacOS || OperatingSystem.IsMacOS() ? "#define EMULATED\n" : "") + Source, AddressModel.Host);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.StartsProcesses = true;
        if (asOnMacOS)
        {
            program.Host.SystemDescriptors = new EmulatedDescriptors(new MacOSLikeSockets());
        }

        Assert.Equal(0, program.Run());
        Assert.Equal("0 1 1 8 got one\n0 1 1 0 and two\nclosed\n", program.Output);
    }

    /// <summary>The process may have others, which are for who has started them to wait for.</summary>
    [Fact]
    public void AreNotThoseOfTheRestOfTheProcess()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), HasNoProcesses);
        const string Source =
            """
            #include <errno.h>
            #include <signal.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/wait.h>
            #include <unistd.h>
            int main(int argc, char **argv)
            {
                int others = atoi(argv[1]), status = 5;
                if (others <= 1) return 1;
                char *arguments[] = { "sh", "-c", "exit 4", 0 }, *variables[] = { 0 };
                pid_t child;
                int result = wait(&status);
                printf("%d %d;", result, errno);
                result = waitpid(others, &status, 0);
                printf("%d %d;", result, errno);
                result = kill(others, SIGKILL);
                printf("%d %d;", result, errno);
                result = kill(-others, SIGKILL);
                printf("%d %d;", result, errno);
                result = getpgid(others);
                printf("%d %d;", result, errno);
                if (posix_spawn(&child, "/bin/sh", 0, 0, arguments, variables)) return 2;
                result = wait(&status);
                printf("%d %x;", result == child, status);
                result = wait(&status);
                printf("%d %d", result, errno);
                return 0;
            }
            """;
        using var program = Build(Source, AddressModel.Isolated);
        using var other = Process.Start(new ProcessStartInfo("sh", ["-c", "read line; exit 6"]) { RedirectStandardInput = true })!;
        program.Host.Arguments.Add($"{other.Id}");

        Assert.Equal(0, program.Run());
        Assert.Equal("-1 10;-1 10;-1 3;-1 3;-1 3;1 400;-1 10", program.Output);
        other.StandardInput.WriteLine();
        other.WaitForExit();
        Assert.Equal(6, other.ExitCode);
    }

    [Fact]
    public void AreNotNeededForTheGroupOfTheProgram()
    {
        const string Source =
            """
            #include <errno.h>
            #include <signal.h>
            #include <stdio.h>
            #include <unistd.h>
            int main(void)
            {
                int result = kill(-getpgrp(), 0);
                printf("%d;", result);
                result = kill(-999999999, 0);
                printf("%d %d", result, errno);
                return 0;
            }
            """;
        using var program = Build(Source, AddressModel.Isolated);

        Assert.Equal(0, program.Run());
        Assert.Equal("0;-1 3", program.Output);
    }
}
