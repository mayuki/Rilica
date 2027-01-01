using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// A pipe that has a name (<c>mkfifo</c>), whose <c>open</c> waits until somebody opens the other end. The programs say
/// what they say as built for Linux by itself.
/// </summary>
public sealed partial class NamedPipeTests : IDisposable
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-named-pipe-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private const string Signals =
        """
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <sys/time.h>
        #include <unistd.h>

        static volatile sig_atomic_t count, open_at = -1, other = -1;

        static void handler(int signal)
        {
            // (both ends at once, which waits for nobody)
            if (++count == open_at) other = open("/pipe", O_RDWR);
        }

        static void timer(int flags, int first, int then)
        {
            struct sigaction action = { .sa_handler = handler, .sa_flags = flags };
            struct itimerval time = { { 0, then }, { 0, first } };
            sigaction(SIGALRM, &action, 0);
            count = 0;
            setitimer(ITIMER_REAL, &time, 0);
        }

        static void show(const char *name, int fd)
        {
            int error = errno, seen = count;
            timer(0, 0, 0);
            if (fd >= 0) printf("%s %d after %d\n", name, fd, seen > 0);
            else printf("%s %s after %d\n", name, error == EINTR ? "EINTR" : strerror(error), seen > 0);
        }

        int main(void)
        {
            // A handler ends the wait, whichever end is opened (one signal alone may come before the wait begins)
            timer(0, 20000, 20000);
            show("read", open("/pipe", O_RDONLY));
            timer(0, 20000, 20000);
            show("write", open("/pipe", O_WRONLY));
            umask(022);
            timer(0, 20000, 20000);
            show("create", open("/pipe", O_WRONLY | O_CREAT, 0600));

            // With SA_RESTART it goes on, until there is somebody
            open_at = 3;
            timer(SA_RESTART, 20000, 20000);
            int fd = open("/pipe", O_RDONLY);
            timer(0, 0, 0);
            printf("restarts %d %d\n", fd >= 0, other >= 0 && other != fd);
            open_at = -1;
            char text[4] = "";
            write(other, "abc", 3);
            printf("%zd %s\n", read(fd, text, 3), text);
            close(fd);
            close(other);

            // What is there is opened without a wait, and nothing interrupts that: a file, and a pipe with somebody at its other end
            int both = open("/pipe", O_RDWR);
            for (int turn = 0; turn < 2; turn++) {
                int failed = 0;
                timer(0, 200, 200);
                while (count < 200) {
                    if ((fd = open(turn ? "/pipe" : "/file", O_WRONLY | O_CREAT, 0600)) < 0) failed++;
                    else close(fd);
                }
                timer(0, 0, 0);
                printf("%s %d\n", turn ? "pipe" : "file", failed);
            }
            close(both);

            // (none was lost)
            printf("next %d\n", open("/file", O_RDONLY));
            return 0;
        }
        """;

    private const string SignalsOutput =
        """
        read EINTR after 1
        write EINTR after 1
        create EINTR after 1
        restarts 1 1
        3 abc
        file 0
        pipe 0
        next 3

        """;

    private const string Threads =
        """
        #include <errno.h>
        #include <fcntl.h>
        #include <pthread.h>
        #include <signal.h>
        #include <stdio.h>
        #include <sys/stat.h>
        #include <unistd.h>

        static volatile int begun, ended;

        static void handler(int signal) { }

        // (a process that another test starts has the closed ends of the old pipe open for a moment)
        static void make_another_pipe(void)
        {
            unlink("/pipe");
            mkfifo("/pipe", 0600);
        }

        static void *reads(void *unused)
        {
            int fd = open("/pipe", O_RDONLY);
            long sum = 0;
            for (unsigned char byte; read(fd, &byte, 1) == 1;) sum += byte;
            close(fd);
            return (void *)sum;
        }

        static void *waits(void *unused)
        {
            begun = 1;
            int fd = open("/pipe", O_RDONLY);
            long error = fd < 0 ? errno : 0;
            ended = 1;
            return (void *)error;
        }

        int main(void)
        {
            pthread_t thread;
            void *result;

            // The two ends are opened by two threads, one of which waits for the other
            int right = 0;
            for (int i = 0; i < 100; i++) {
                make_another_pipe();
                pthread_create(&thread, 0, reads, 0);
                if (i % 2) usleep(500);
                int fd = open("/pipe", O_WRONLY);
                write(fd, "\1\2\3", 3);
                close(fd);
                pthread_join(thread, &result);
                right += (long)result == 6;
            }
            printf("both ends %d\n", right);

            // What waits keeps no other from its files, and a signal for it ends the wait
            sigaction(SIGUSR1, &(struct sigaction) { .sa_handler = handler }, 0);
            make_another_pipe();
            pthread_create(&thread, 0, waits, 0);
            while (!begun) { }
            usleep(20000);
            int file = open("/file", O_RDWR | O_CREAT, 0600);
            long written = write(file, "x", 1);
            printf("file %ld %d %d\n", written, close(file), ended);
            while (!ended) {
                pthread_kill(thread, SIGUSR1);
                usleep(1000);
            }
            pthread_join(thread, &result);
            printf("%s\n", (long)result == EINTR ? "EINTR" : "another");

            // It can be cancelled
            begun = ended = 0;
            pthread_create(&thread, 0, waits, 0);
            while (!begun) { }
            usleep(20000);
            pthread_cancel(thread);
            pthread_join(thread, &result);
            printf("cancelled %d %d\n", result == PTHREAD_CANCELED, ended);
            printf("next %d\n", open("/file", O_RDONLY));

            // The program ends all the same
            begun = 0;
            pthread_create(&thread, 0, waits, 0);
            while (!begun) { }
            usleep(20000);
            return 0;
        }
        """;

    private const string ThreadsOutput =
        """
        both ends 100
        file 1 0 0
        EINTR
        cancelled 1 0
        next 3

        """;

    [Theory]
    [InlineData(Signals, SignalsOutput, AddressModel.Isolated)]
    [InlineData(Signals, SignalsOutput, AddressModel.Host)]
    [InlineData(Threads, ThreadsOutput, AddressModel.Host)]
    public void IsOpenedAsOnLinux(string source, string output, AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no pipes among its files.");
        _ = MakePipe();
        using var program = LinuxProgram.BuildWithLibc(source, model);
        program.Host.RootDirectory = _directory;
        int code = -1;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => code = program.Run()), 8 << 20) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(s_patience), $"The program does not end. It said: {program.Output}");
        Assert.Null(error);
        Assert.Equal((output, "", 0), (program.Output, program.Error, code));
        Assert.Empty(program.Logged);
    }

    private string MakePipe()
    {
        string pipe = Path.Combine(_directory, "pipe");
        using var make = Process.Start("mkfifo", [pipe]);
        make.WaitForExit();
        return pipe;
    }

    /// <summary>
    /// .NET sends a thread a signal to stop it for the garbage collector, which may come when the thread has just begun to wait. macOS forgets whoever
    /// opens the other end at that moment: that one has the pipe open, and this one would wait for another.
    /// </summary>
    /// <param name="access">Which end is opened by the thread that has the signals.</param>
    [Theory]
    [InlineData(FileAccess.Read)]
    [InlineData(FileAccess.Write)]
    public void ASignalOfTheRuntimeLosesNobodyAtTheOtherEnd(FileAccess access)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no pipes among its files.");

        // (macOS needs many: where signals reached the call, it took 2,800 rounds on average until somebody at the writing end was lost)
        int count = OperatingSystem.IsMacOS() ? 10_000 : 300;

        // Each round has a pipe of its own: a process that another test starts has a copy of every descriptor for a moment. In the pipe of the round
        // before, it would be taken for somebody at the other end
        string[] pipes = [.. Enumerable.Range(0, count).Select(i => Path.Combine(_directory, $"pipe{i}"))];
        Assert.All(pipes, pipe => Assert.Equal(0, HostKernel.MakeNamedPipe(pipe, 0b110_000_000)));
        nint thread = 0;
        int opened = 0, right = 0;
        bool isOver = false, isReleased = false;

        // (not disposed: where the test fails, threads are left that use it)
        var rounds = new Barrier(2);
        var other = new Thread(() => Go(access == FileAccess.Read ? FileAccess.Write : FileAccess.Read)) { IsBackground = true };
        var signalled = new Thread(() =>
        {
            Volatile.Write(ref thread, pthread_self());
            Go(access);
            Volatile.Write(ref isOver, true);

            // (whoever sends the signals has to be done with this thread before it ends)
            SpinWait.SpinUntil(() => Volatile.Read(ref isReleased));
        }) { IsBackground = true };
        signalled.Start();
        other.Start();
        SpinWait.SpinUntil(() => Volatile.Read(ref thread) != 0);

        // A busy machine may take long for all rounds, so the patience is for one of them
        int error = 0, last = 0, sent = 0;
        long begun = Stopwatch.GetTimestamp();
        while (error == 0 && !Volatile.Read(ref isOver) && Stopwatch.GetElapsedTime(begun) < s_patience)
        {
            error = pthread_kill(thread, OperatingSystem.IsMacOS() ? 30 : 34);
            int now = Volatile.Read(ref opened);
            if (now != last)
            {
                last = now;
                sent = 0;
                begun = Stopwatch.GetTimestamp();
            }

            // Linux keeps every one of these signals, and a thread that has them faster than it takes them does nothing else
            if (++sent < 100)
            {
                Thread.SpinWait(200);
            }
            else
            {
                Thread.Sleep(1);
            }
        }

        bool ends = Volatile.Read(ref isOver);
        Volatile.Write(ref isReleased, true);
        Assert.Equal(0, error);
        Assert.True(ends, $"Round {Volatile.Read(ref opened)} does not end.");
        Assert.True(other.Join(s_patience), "The thread at the other end does not end.");
        Assert.Equal(count, right);

        void Go(FileAccess end)
        {
            Span<byte> bytes = stackalloc byte[2];
            for (int i = 0; i < count; i++)
            {
                rounds.SignalAndWait(CancellationToken.None);
                long result = HostKernel.Open(pipes[i], FileMode.Open, end, append: false, nonBlocking: false, followsLink: true, 0, out var file);
                using (file)
                {
                    if (end == FileAccess.Write)
                    {
                        try
                        {
                            // (which says what round it is of)
                            RandomAccess.Write(file, [(byte)i], 0);
                        }
                        catch (IOException)
                        {
                            // (nobody is at the other end, which says so too)
                        }
                    }
                    else
                    {
                        right += result == 0 && RandomAccess.Read(file, bytes, 0) == 1 && bytes[0] == (byte)i ? 1 : 0;
                        Volatile.Write(ref opened, i + 1);
                    }
                }
            }
        }
    }

    [LibraryImport("libc")]
    private static partial nint pthread_self();

    [LibraryImport("libc")]
    private static partial int pthread_kill(nint thread, int signal);
}
