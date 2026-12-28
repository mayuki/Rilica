using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Programs that an application runs inside of its own process (<see cref="HostedProgram"/>).</summary>
public sealed class HostedProgramTests(HostedProgramTests.CommandsProgram commands) : IClassFixture<HostedProgramTests.CommandsProgram>
{
    /// <summary>One program that does what its first argument says.</summary>
    public sealed class CommandsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <malloc.h>
            #include <poll.h>
            #include <signal.h>
            #include <stdint.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/epoll.h>
            #include <sys/eventfd.h>
            #include <sys/signalfd.h>
            #include <unistd.h>

            #define CHECK(condition) do { if (!(condition)) { fprintf(stderr, "line %d: %s (%m)\n", __LINE__, #condition); exit(99); } } while (0)

            static int runs = 41;
            static char *kept;
            static volatile sig_atomic_t stopped, count;
            static void take(int signal) { if (signal == SIGTERM) stopped = 1; else count++; }

            static int memory(void)
            {
                char *a = malloc(100), *b = aligned_alloc(4096, 100), *c = calloc(50, 2);
                CHECK(a && b && c && (uintptr_t)a % 16 == 0 && (uintptr_t)b % 4096 == 0);
                for (int i = 0; i < 100; i++) CHECK(c[i] == 0);
                CHECK(malloc_usable_size(a) >= 100 && malloc_usable_size(b) >= 100);
                strcpy(a, "one");
                strcpy(b, "two");
                a = realloc(a, 1 << 20);
                b = realloc(b, 1 << 20);
                CHECK(!strcmp(a, "one") && !strcmp(b, "two"));
                errno = 0;
                CHECK(!malloc(PTRDIFF_MAX) && errno == ENOMEM);
                errno = 0;
                CHECK(!realloc(a, SIZE_MAX / 2) && errno == ENOMEM && !strcmp(a, "one"));
                free(a), free(b), free(c), free(NULL);
                return 0;
            }

            static int waits(void)
            {
                char buffer[8];
                struct pollfd p = { 0, POLLIN };
                CHECK(poll(&p, 1, 0) == 0);
                CHECK(fcntl(0, F_SETFL, O_NONBLOCK) == 0);
                CHECK(read(0, buffer, 8) == -1 && errno == EAGAIN);
                puts("polls");
                fflush(stdout);
                CHECK(poll(&p, 1, -1) == 1 && p.revents == POLLIN);
                CHECK(read(0, buffer, 2) == 2 && !memcmp(buffer, "ab", 2));
                CHECK(poll(&p, 1, 0) == 1);
                CHECK(read(0, buffer, 8) == 1 && buffer[0] == 'c');
                CHECK(poll(&p, 1, 0) == 0);

                int e = epoll_create1(0);
                struct epoll_event event = { EPOLLIN, { .fd = 7 } }, got = { 0 };
                CHECK(e >= 0 && epoll_ctl(e, EPOLL_CTL_ADD, 0, &event) == 0);
                CHECK(epoll_wait(e, &got, 1, 0) == 0);
                puts("epolls");
                fflush(stdout);
                CHECK(epoll_wait(e, &got, 1, -1) == 1 && got.data.fd == 7);
                CHECK(read(0, buffer, 8) == 1 && buffer[0] == 'd');
                puts("ends");
                fflush(stdout);
                CHECK(epoll_wait(e, &got, 1, -1) == 1);
                CHECK(read(0, buffer, 8) == 0);
                return 0;
            }

            static int epoll;
            static int watch(int operation, int descriptor)
            {
                struct epoll_event event = { EPOLLIN, { .fd = descriptor } };
                return epoll_ctl(epoll, operation, descriptor, &event);
            }

            /* Returns what the program got for each byte that it has had: one at a time, and each as soon as it is there */
            static int answers(void)
            {
                char c;
                struct epoll_event got;
                epoll = epoll_create1(0);
                CHECK(watch(EPOLL_CTL_ADD, 0) == 0 && fcntl(0, F_SETFL, O_NONBLOCK) == 0);
                for (;;)
                {
                    CHECK(epoll_wait(epoll, &got, 1, -1) == 1);
                    ssize_t n;
                    while ((n = read(0, &c, 1)) == 1) CHECK(write(1, &c, 1) == 1);
                    if (n == 0) return 0;
                    CHECK(errno == EAGAIN);
                }
            }

            /* Waits until the epoll tells of both descriptors at once: it may tell of either a moment before the other */
            static int tellsOfBoth(void)
            {
                struct epoll_event got[3];
                int count;
                while ((count = epoll_wait(epoll, got, 3, -1)) == 1)
                {
                }

                return count == 2 && got[0].data.fd != got[1].data.fd;
            }

            static int watches(void)
            {
                char c;
                struct epoll_event got[3];
                epoll = epoll_create1(0);
                int second = dup(0);
                CHECK(watch(EPOLL_CTL_ADD, 0) == 0 && watch(EPOLL_CTL_ADD, second) == 0);
                CHECK(watch(EPOLL_CTL_ADD, 0) == -1 && errno == EEXIST);

                /* an error is told as anything is that a read does not wait for, and so is what comes after it */
                CHECK(tellsOfBoth() && read(0, &c, 1) == -1 && errno == EIO);
                CHECK(tellsOfBoth() && read(second, &c, 1) == 1 && c == 'a');

                /* one that is closed is watched no more, and the other one still is */
                CHECK(close(0) == 0);
                CHECK(epoll_wait(epoll, got, 3, -1) == 1 && got[0].data.fd == second && read(second, &c, 1) == 1 && c == 'b');
                CHECK(dup2(second, 0) == 0 && watch(EPOLL_CTL_DEL, second) == 0 && watch(EPOLL_CTL_ADD, 0) == 0);
                CHECK(epoll_wait(epoll, got, 3, -1) == 1 && got[0].data.fd == 0 && read(0, &c, 1) == 1 && c == 'c');
                return 0;
            }

            /* Closes what an epoll tells of, after somebody else was let have a copy of all of it */
            static int forgets(void)
            {
                struct epoll_event got[5];
                sigset_t user;
                int counter = eventfd(1, 0), twice = eventfd(1, 0), again = dup(twice);
                sigemptyset(&user);
                sigaddset(&user, SIGUSR1);
                CHECK(sigprocmask(SIG_BLOCK, &user, NULL) == 0 && raise(SIGUSR1) == 0);
                int signals = signalfd(-1, &user, 0);
                epoll = epoll_create1(0);
                CHECK(watch(EPOLL_CTL_ADD, 0) == 0 && watch(EPOLL_CTL_ADD, counter) == 0 && watch(EPOLL_CTL_ADD, twice) == 0 && watch(EPOLL_CTL_ADD, signals) == 0);
                while (epoll_wait(epoll, got, 5, -1) != 4)
                {
                }

                CHECK(write(1, "x", 1) == 1);
                CHECK(close(0) == 0 && close(counter) == 0 && close(signals) == 0);
                CHECK(epoll_wait(epoll, got, 5, 0) == 1 && got[0].data.fd == twice);

                /* what is still open by another number is told of, as on Linux */
                CHECK(watch(EPOLL_CTL_ADD, again) == 0 && close(again) == 0);
                CHECK(epoll_wait(epoll, got, 5, 0) == 2);
                CHECK(watch(EPOLL_CTL_DEL, twice) == 0);
                return 0;
            }

            /* Reads what an epoll told of, after it is no longer watched for that reason */
            static int leaves(const char *how)
            {
                static char buffer[1 << 16];
                struct epoll_event got, none = { EPOLLOUT };
                epoll = epoll_create1(0);
                CHECK(watch(EPOLL_CTL_ADD, 0) == 0 && epoll_wait(epoll, &got, 1, -1) == 1);
                CHECK((!strcmp(how, "remove") ? watch(EPOLL_CTL_DEL, 0) : !strcmp(how, "change") ? epoll_ctl(epoll, EPOLL_CTL_MOD, 0, &none) : close(epoll)) == 0);
                CHECK(read(0, buffer, sizeof buffer) == sizeof buffer);
                return 0;
            }

            int main(int count_of_arguments, char **arguments)
            {
                const char *command = count_of_arguments > 1 ? arguments[1] : "";
                runs++;
                if (!strcmp(command, "fresh"))
                {
                    printf("%d %s %d\n", runs, kept ? kept : "nothing", getpid());
                    kept = strdup("something");
                    return runs;
                }

                if (!strcmp(command, "arguments"))
                {
                    char directory[256];
                    for (int i = 0; i < count_of_arguments; i++) printf("%s|", arguments[i]);
                    printf("%s|%s\n", getenv("RILICA_TEST"), getcwd(directory, sizeof directory));
                    return 0;
                }

                if (!strcmp(command, "exit")) exit(atoi(arguments[2]));
                if (!strcmp(command, "abort")) abort();
                if (!strcmp(command, "null")) return *(volatile int *)0;
                if (!strcmp(command, "memory")) return memory();
                if (!strcmp(command, "waits")) return waits();
                if (!strcmp(command, "answers")) return answers();
                if (!strcmp(command, "watches")) return watches();
                if (!strcmp(command, "forgets")) return forgets();
                if (!strcmp(command, "leaves")) return leaves(arguments[2]);
                if (!strcmp(command, "large"))
                {
                    static char buffer[1 << 17];
                    CHECK(write(1, buffer, sizeof buffer) == 1 << 16);
                    CHECK(write(1, buffer, sizeof buffer) == -1 && errno == EIO);
                    return 0;
                }

                if (!strcmp(command, "copy"))
                {
                    char buffer[1000];
                    for (ssize_t n; (n = read(0, buffer, sizeof buffer)) != 0;)
                    {
                        CHECK(n > 0 && write(1, buffer, n) == n);
                    }

                    return 0;
                }

                if (!strcmp(command, "read"))
                {
                    char buffer[16];
                    ssize_t n = read(0, buffer, atoi(arguments[2]));
                    return n < 0 ? errno : 100 + n;
                }

                if (!strcmp(command, "leak"))
                {
                    char *all = malloc(64 << 20);
                    memset(all, 1, 64 << 20);
                    for (int i = 0; i < 20; i++) CHECK(open("left open", O_RDWR | O_CREAT, 0666) >= 0);
                    return 0;
                }

                if (!strcmp(command, "serve"))
                {
                    /* (as a server has it that misses none) */
                    sigset_t taken, before;
                    sigemptyset(&taken);
                    sigaddset(&taken, SIGTERM);
                    sigaddset(&taken, SIGUSR1);
                    sigprocmask(SIG_BLOCK, &taken, &before);
                    signal(SIGTERM, take);
                    signal(SIGUSR1, take);
                    while (!stopped)
                    {
                        printf("serves %d\n", count);
                        fflush(stdout);
                        sigsuspend(&before);
                    }

                    return 50 + count;
                }

                if (!strcmp(command, "ignore")) signal(SIGTERM, SIG_IGN), puts("ignores"), fflush(stdout), sleep(1000);
                if (!strcmp(command, "sleep")) puts("sleeps"), fflush(stdout), sleep(1000);
                if (!strcmp(command, "pipe"))
                {
                    int ends[2];
                    CHECK(pipe(ends) == 0 && close(ends[0]) == 0);
                    write(ends[1], "x", 1);
                    return 0;
                }

                if (!strcmp(command, "start"))
                {
                    int status = system("exit 4");
                    return status < 0 ? 77 : WEXITSTATUS(status);
                }

                if (!strcmp(command, "compute"))
                {
                    /* from 1 until the application, which has the same memory, writes 2: no system call is made in between */
                    static int state;
                    printf("%ld\n", (long)&state);
                    fflush(stdout);
                    state = 1;
                    while (state != 2) __asm__ volatile("" : : : "memory");
                    puts("has computed");
                    fflush(stdout);
                    return 0;
                }

                return 98;
            }
            """,
            "-fno-builtin");

        internal HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private readonly HostedProgram _program = commands.Program;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private static string TextOf(MemoryStream stream) => Encoding.UTF8.GetString(stream.ToArray());

    /// <summary>Runs the program with streams of the test's, and returns what it ended with and has said.</summary>
    private async Task<(int ExitCode, string Output)> RunAsync(params string[] arguments)
    {
        using var output = new MemoryStream();
        int exitCode = await _program.RunAsync(new ProgramOptions { Arguments = arguments, StandardOutput = output, StandardError = output }, Cancellation).WaitAsync(s_patience, Cancellation);
        return (exitCode, TextOf(output));
    }

    /// <summary>Starts the program, and returns it when it has said that it is there.</summary>
    private async Task<RunningProgram> StartAsync(string command, TimeSpan? stopTimeout = null) => (await StartAndHearAsync(command, stopTimeout)).Program;

    private async Task<(RunningProgram Program, StreamReader Output)> StartAndHearAsync(string command, TimeSpan? stopTimeout = null)
    {
        var output = new Pipe();
        var heard = new StreamReader(output.Reader.AsStream());
        var program = _program.Start(new ProgramOptions { Arguments = [command], StandardOutput = output.Writer.AsStream(), StandardError = Stream.Null, KillTimeout = s_patience, StopTimeout = stopTimeout ?? s_patience });
        await HearAsync(heard);
        return (program, heard);
    }

    private static Task<string?> HearAsync(StreamReader output) => output.ReadLineAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation);

    // ---- Runs ----

    [Fact]
    public async Task EachRunBeginsAnew()
    {
        var numbers = new HashSet<string>();
        for (int i = 0; i < 5; i++)
        {
            var (exitCode, output) = await RunAsync("fresh");
            Assert.Equal(42, exitCode);
            string[] words = output.TrimEnd().Split(' ');
            Assert.Equal(["42", "nothing"], words[..2]);

            // (no run is taken for another one, nor for a process that there is)
            Assert.True(numbers.Add(words[2]));
            Assert.True(int.Parse(words[2]) > 1 << 22);
        }
    }

    [Fact]
    public async Task ManyRunAtOnce()
    {
        var runs = Enumerable.Range(0, 100).Select(async i =>
        {
            string text = string.Concat(Enumerable.Repeat($"{i}\n", 1000));
            using var output = new MemoryStream();
            int exitCode = await _program.RunAsync(
                new ProgramOptions { Arguments = ["copy"], StandardInput = new MemoryStream(Encoding.UTF8.GetBytes(text)), StandardOutput = output }, Cancellation);
            return exitCode == 0 && TextOf(output) == text;
        });
        Assert.DoesNotContain(false, await Task.WhenAll(runs).WaitAsync(s_patience, Cancellation));
    }

    /// <summary>What a program calls a directory of the system.</summary>
    private static string PathForProgram(string directory) => OperatingSystem.IsWindows() ? "/" + directory.Replace('\\', '/') : directory;

    [Fact]
    public async Task HasWhatItIsGiven()
    {
        string directory = Directory.CreateTempSubdirectory("rilica-hosted-").FullName;
        try
        {
            using var output = new MemoryStream();
            var options = new ProgramOptions
            {
                Arguments = ["arguments", "", "ü"],
                ProgramName = "name",
                WorkingDirectory = directory,
                EnvironmentVariables = { ["RILICA_TEST"] = "value" },
                StandardOutput = output,
            };
            Assert.Equal(0, await _program.RunAsync(options, Cancellation));
            Assert.Equal($"name|arguments||ü|value|{PathForProgram(directory)}\n", TextOf(output));
            Assert.Null(Environment.GetEnvironmentVariable("RILICA_TEST"));
        }
        finally
        {
            Directory.Delete(directory);
        }

        Assert.Equal((0, $"{_program.Name}|arguments|(null)|{PathForProgram(Environment.CurrentDirectory)}\n"), await RunAsync("arguments"));
        Assert.Throws<DirectoryNotFoundException>(() => _program.Start(new ProgramOptions { WorkingDirectory = directory }));
    }

    [Fact]
    public async Task EndsAsAProcessDoes()
    {
        Assert.Equal(7, (await RunAsync("exit", "7")).ExitCode);
        Assert.Equal(134, (await RunAsync("abort")).ExitCode);
        Assert.Equal(141, (await RunAsync("pipe")).ExitCode);
    }

    [Fact]
    public async Task WhatWouldEndAProcessFailsTheRunAlone()
    {
        var failure = await Assert.ThrowsAsync<ProgramFailedException>(() => RunAsync("null"));
        Assert.Equal(_program.Name, failure.ProgramName);
        Assert.NotNull(failure.InnerException);
        Assert.Equal(42, (await RunAsync("fresh")).ExitCode);
    }

    [Fact]
    public async Task HasAnAllocatorOfItsOwn() => Assert.Equal((0, ""), await RunAsync("memory"));

    [Fact]
    public async Task GivesBackWhatTheProgramLeaves()
    {
        string directory = Directory.CreateTempSubdirectory("rilica-hosted-").FullName;
        var options = new ProgramOptions { Arguments = ["leak"], WorkingDirectory = directory };
        Assert.Equal(0, await _program.RunAsync(options, Cancellation));
        long before = Environment.WorkingSet;
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(0, await _program.RunAsync(options, Cancellation));
        }

        Assert.InRange(Environment.WorkingSet - before, long.MinValue, 500 << 20);
        string file = Path.Combine(directory, "left open");
        if (OperatingSystem.IsLinux())
        {
            Assert.DoesNotContain(Directory.GetFiles("/proc/self/fd"), descriptor => new FileInfo(descriptor).LinkTarget == file);
        }

        // (on Windows, this fails for a file that is open)
        File.Delete(file);
        Directory.Delete(directory);
    }

    [Fact]
    public async Task StartsOthersOnlyWhereItMay()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "There is no /bin/sh.");
        var logged = new List<string>();
        Assert.Equal(77, await _program.RunAsync(new ProgramOptions { Arguments = ["start"], Log = logged.Add }, Cancellation));
        Assert.Single(logged);
        Assert.Equal(4, await _program.RunAsync(new ProgramOptions { Arguments = ["start"], StartsProcesses = true }, Cancellation));
    }

    // ---- Streams ----

    /// <summary>A stream that has asynchronous methods alone, as the bodies of requests and responses have in ASP.NET Core.</summary>
    private class AsynchronousStream : Stream
    {
        public MemoryStream Written { get; } = new();
        public Func<Memory<byte>, CancellationToken, ValueTask<int>> OnRead { get; init; } = static (_, _) => new(0);
        public Action OnWrite { get; init; } = static () => { };
        public Exception? WriteError { get; init; }

        /// <summary>How many writes succeed before that.</summary>
        public int WritesBeforeError { get; set; }
        public int Closed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => OnRead(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            OnWrite();
            if (WriteError is not null && WritesBeforeError-- <= 0)
            {
                throw WriteError;
            }

            // (as many streams do, which nobody else is to lock)
            lock (this)
            {
                Written.Write(buffer.Span);
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        protected override void Dispose(bool disposing) => Closed++;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task UsesTheAsynchronousMethodsOfAStreamAlone()
    {
        int reads = 0;
        var input = new AsynchronousStream
        {
            OnRead = async (buffer, _) =>
            {
                await Task.Yield();
                buffer.Span[0] = (byte)('a' + reads);
                return ++reads > 3 ? 0 : 1;
            },
        };
        var output = new AsynchronousStream();
        Assert.Equal(0, await _program.RunAsync(new ProgramOptions { Arguments = ["copy"], StandardInput = input, StandardOutput = output, StandardError = output }, Cancellation));
        Assert.Equal("abc", TextOf(output.Written));
        Assert.Equal((0, 0), (input.Closed, output.Closed));
    }

    [Fact]
    public async Task LeavesWhatItDoesNotRead()
    {
        using var input = new MemoryStream(new byte[100]);
        Assert.Equal(103, await _program.RunAsync(new ProgramOptions { Arguments = ["read", "3"], StandardInput = input }, Cancellation));
        Assert.Equal(3, input.Position);
        Assert.Equal(100, await _program.RunAsync(new ProgramOptions { Arguments = ["read", "3"] }, Cancellation));
    }

    [Fact]
    public async Task WaitsForAStreamAsForAPipe()
    {
        Pipe input = new(), output = new();
        using var error = new MemoryStream();
        var run = _program.RunAsync(new ProgramOptions { Arguments = ["waits"], StandardInput = input.Reader.AsStream(), StandardOutput = output.Writer.AsStream(), StandardError = error }, Cancellation);
        using var said = new StreamReader(output.Reader.AsStream());
        foreach (var (word, answer) in ((string, string)[])[("polls", "abc"), ("epolls", "d"), ("ends", "")])
        {
            var line = said.ReadLineAsync(Cancellation).AsTask();
            Assert.True(await Task.WhenAny(line, run).WaitAsync(s_patience, Cancellation) == line, TextOf(error));
            Assert.Equal(word, await line);
            if (answer.Length > 0)
            {
                await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(answer), Cancellation);
            }
            else
            {
                await input.Writer.CompleteAsync();
            }
        }

        int exitCode = await run.WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, ""), (exitCode, TextOf(error)));
    }

    [Fact]
    public async Task HasTheErrorOfAStreamWhereThereIsOne()
    {
        const int InputOutputError = 5;
        var input = new AsynchronousStream { OnRead = static async (_, _) => { await Task.Yield(); throw new IOException("the line is cut"); } };
        Assert.Equal(InputOutputError, await _program.RunAsync(new ProgramOptions { Arguments = ["read", "3"], StandardInput = input }, Cancellation));

        // (what is no error of Linux's is the application's to see)
        var error = new InvalidOperationException("the response is over");
        var failure = await Assert.ThrowsAsync<ProgramFailedException>(() => _program.RunAsync(
            new ProgramOptions { Arguments = ["fresh"], StandardOutput = new AsynchronousStream { WriteError = error } }, Cancellation));
        Assert.Same(error, failure.InnerException);
    }

    [Fact]
    public async Task IsToldOfAllThatComesWhileItReads()
    {
        // (many, so that a read of the program's is at every point of one of the stream's)
        const int Programs = 8, Bytes = 3000;
        await Task.WhenAll(Enumerable.Range(0, Programs).Select(async _ =>
        {
            Pipe input = new(), output = new();
            var run = _program.RunAsync(new ProgramOptions { Arguments = ["answers"], StandardInput = input.Reader.AsStream(), StandardOutput = output.Writer.AsStream() }, Cancellation);
            for (int i = 0; i < Bytes; i++)
            {
                await input.Writer.WriteAsync(new[] { (byte)i }, Cancellation);
                var answer = await output.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(s_patience, Cancellation);
                Assert.Equal((byte)i, Assert.Single(answer.Buffer.ToArray()));
                output.Reader.AdvanceTo(answer.Buffer.End);
            }

            await input.Writer.CompleteAsync();
            Assert.Equal(0, await run.WaitAsync(s_patience, Cancellation));
        }));
    }

    [Fact]
    public async Task WatchesEachOfItsDescriptorsOfAStream()
    {
        int reads = 0;
        var input = new AsynchronousStream
        {
            OnRead = async (buffer, _) =>
            {
                await Task.Yield();
                if (reads++ == 0)
                {
                    throw new IOException("the line is cut");
                }

                buffer.Span[0] = (byte)('a' + reads - 2);
                return 1;
            },
        };
        using var error = new MemoryStream();
        int exitCode = await _program.RunAsync(new ProgramOptions { Arguments = ["watches"], StandardInput = input, StandardError = error }, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, ""), (exitCode, TextOf(error)));
    }

    /// <summary>
    /// A process that is started has a copy of all descriptors for a moment, until it runs its program, and what has a copy is
    /// still open for the system.
    /// </summary>
    [Fact]
    public async Task IsNotToldOfWhatItHasClosedWhileAnotherProcessIsStarted()
    {
        List<SafeFileHandle> copies = [];
        try
        {
            using MemoryStream input = new("a"u8.ToArray()), error = new();
            var output = new AsynchronousStream { OnWrite = () => copies.AddRange(CopyCounters()) };
            int exitCode = await _program.RunAsync(
                new ProgramOptions { Arguments = ["forgets"], StandardInput = input, StandardOutput = output, StandardError = error }, Cancellation).WaitAsync(s_patience, Cancellation);
            Assert.Equal((0, ""), (exitCode, TextOf(error)));
            Assert.Equal(OperatingSystem.IsLinux(), copies.Count > 0);
        }
        finally
        {
            copies.ForEach(static copy => copy.Dispose());
        }
    }

    /// <summary>Copies all counters that the process has just now, where they are the system's.</summary>
    private static IEnumerable<SafeFileHandle> CopyCounters()
    {
        if (!OperatingSystem.IsLinux())
        {
            yield break;
        }

        foreach (string path in Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            // (one of another test may have been closed by now)
            using var counter = new SafeFileHandle(int.Parse(Path.GetFileName(path)), ownsHandle: false);
            if (new FileInfo(path).LinkTarget == "anon_inode:[eventfd]" && HostKernel.Duplicate(counter, out var copy) >= 0)
            {
                yield return copy;
            }
        }
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("change")]
    [InlineData("close")]
    public async Task LeavesWhatItNoLongerWaitsFor(string how)
    {
        using MemoryStream input = new(new byte[1 << 18]), error = new();
        int exitCode = await _program.RunAsync(new ProgramOptions { Arguments = ["leaves", how], StandardInput = input, StandardError = error }, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, ""), (exitCode, TextOf(error)));
        Assert.Equal(1 << 16, input.Position);
    }

    [Fact]
    public async Task IsToldHowMuchAStreamHasTakenBeforeAnError()
    {
        var output = new AsynchronousStream { WriteError = new IOException("the disk is full"), WritesBeforeError = 1 };
        using var error = new MemoryStream();
        int exitCode = await _program.RunAsync(new ProgramOptions { Arguments = ["large"], StandardOutput = output, StandardError = error }, Cancellation).WaitAsync(s_patience, Cancellation);
        Assert.Equal((0, "", 1 << 16), (exitCode, TextOf(error), output.Written.Length));
    }

    [Fact]
    public async Task EndsWhateverAStreamDoesAsItIsToLeaveOff()
    {
        // (.NET hands on what is thrown there to whoever has cancelled)
        var begun = new TaskCompletionSource();
        var input = new AsynchronousStream
        {
            OnRead = (_, cancellation) =>
            {
                cancellation.Register(static () => throw new InvalidOperationException("not now"));
                begun.SetResult();
                return new(Task.Delay(Timeout.Infinite, cancellation).ContinueWith(static _ => 0, TaskScheduler.Default));
            },
        };
        await using var program = _program.Start(new ProgramOptions { Arguments = ["copy"], StandardInput = input });
        await begun.Task.WaitAsync(s_patience, Cancellation);
        Assert.Equal(128 + 15, await program.StopAsync().WaitAsync(s_patience, Cancellation));
    }

    [Fact]
    public async Task HasLeftItsStreamsWhenItHasEnded()
    {
        bool isReading = false;
        var begun = new TaskCompletionSource();
        var input = new AsynchronousStream
        {
            OnRead = async (_, cancellation) =>
            {
                isReading = true;
                begun.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellation);
                }
                finally
                {
                    await Task.Delay(50, CancellationToken.None);
                    isReading = false;
                }

                return 0;
            },
        };
        await using var program = _program.Start(new ProgramOptions { Arguments = ["copy"], StandardInput = input });
        await begun.Task.WaitAsync(s_patience, Cancellation);
        Assert.Equal(128 + 15, await program.StopAsync().WaitAsync(s_patience, Cancellation));
        Assert.False(isReading);
    }

    [Fact]
    public async Task DoesNotWaitForAStreamThatDoesNotLeaveOff()
    {
        var begun = new TaskCompletionSource();
        var input = new AsynchronousStream { OnRead = (_, _) => { begun.SetResult(); return new(new TaskCompletionSource<int>().Task); } };
        await using var program = _program.Start(new ProgramOptions { Arguments = ["copy"], StandardInput = input });
        await begun.Task.WaitAsync(s_patience, Cancellation);
        Assert.Equal(128 + 15, await program.StopAsync().WaitAsync(s_patience, Cancellation));
    }

    // ---- Signals and the end ----

    [Fact]
    public async Task TakesSignals()
    {
        var (program, output) = await StartAndHearAsync("serve");
        program.SendSignal(ProgramSignal.WindowChange);
        program.SendSignal(ProgramSignal.User1);
        Assert.Equal("serves 1", await HearAsync(output));
        program.SendSignal(ProgramSignal.User1);
        Assert.Equal("serves 2", await HearAsync(output));
        Assert.Throws<ArgumentOutOfRangeException>(() => program.SendSignal((ProgramSignal)11));
        Assert.Equal(52, await program.StopAsync().WaitAsync(s_patience, Cancellation));
        Assert.Equal(await program.Completion, await program.StopAsync());
        program.SendSignal(ProgramSignal.User1);
        program.SendSignal(ProgramSignal.Kill);
    }

    [Theory]
    [InlineData(ProgramSignal.Terminate, 143)]
    [InlineData(ProgramSignal.Kill, 137)]
    [InlineData(ProgramSignal.User2, 140)]
    public async Task ASignalEndsAProgramThatDoesNotCare(ProgramSignal signal, int exitCode)
    {
        await using var program = await StartAsync("sleep");
        program.SendSignal(signal);
        Assert.Equal(exitCode, await program.Completion.WaitAsync(s_patience, Cancellation));
    }

    [Fact]
    public async Task ASignalThatComesBeforeTheProgramIsThereIsNotLost()
    {
        for (int i = 0; i < 20; i++)
        {
            await using var program = _program.Start(new ProgramOptions { Arguments = ["sleep"], StandardOutput = Stream.Null });
            program.SendSignal(i % 2 == 0 ? ProgramSignal.Terminate : ProgramSignal.Kill);
            Assert.Equal(i % 2 == 0 ? 143 : 137, await program.Completion.WaitAsync(s_patience, Cancellation));
        }
    }

    [Fact]
    public async Task AProgramThatWillNotStopIsEnded()
    {
        await using var program = await StartAsync("ignore", TimeSpan.FromMilliseconds(50));
        Assert.Equal(137, await program.StopAsync().WaitAsync(s_patience, Cancellation));
    }

    [Fact]
    public async Task AProgramThatCannotBeStoppedKeepsWhatItHasUntilItEnds()
    {
        var output = new Pipe();
        var soon = TimeSpan.FromMilliseconds(50);
        await using var program = _program.Start(new ProgramOptions { Arguments = ["compute"], StandardOutput = output.Writer.AsStream(), KillTimeout = soon, StopTimeout = soon });
        nint state = nint.Parse((await HearAsync(new StreamReader(output.Reader.AsStream())))!);

        // (its words are here before the system call that wrote them is over, at whose end it would take a signal)
        while (Marshal.ReadInt32(state) != 1)
        {
            await Task.Delay(1, Cancellation);
        }

        var timeout = await Assert.ThrowsAsync<TimeoutException>(program.StopAsync);
        Assert.Contains(_program.Name, timeout.Message);
        Assert.False(program.Completion.IsCompleted);
        Marshal.WriteInt32(state, 2);
        Assert.Equal(137, await program.Completion.WaitAsync(s_patience, Cancellation));
    }

    [Fact]
    public async Task DisposingStopsTheProgram()
    {
        var program = await StartAsync("sleep");
        await program.DisposeAsync().AsTask().WaitAsync(s_patience, Cancellation);
        Assert.Equal(143, await program.Completion.WaitAsync(TimeSpan.Zero, Cancellation));
    }

    [Fact]
    public async Task ATokenStopsTheProgram()
    {
        using var source = new CancellationTokenSource();
        var output = new Pipe();
        var run = _program.RunAsync(new ProgramOptions { Arguments = ["serve"], StandardOutput = output.Writer.AsStream() }, source.Token);
        await output.Reader.ReadAsync(Cancellation);
        await source.CancelAsync();
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(s_patience, Cancellation));
        Assert.Equal(source.Token, cancelled.CancellationToken);
        Assert.True(run.IsCanceled);
        await Assert.ThrowsAsync<OperationCanceledException>(() => _program.RunAsync(["fresh"], source.Token));
    }

    [Fact]
    public void OptionsAreChecked()
    {
        Assert.Throws<ArgumentOutOfRangeException>(static () => new ProgramOptions { StopTimeout = TimeSpan.FromSeconds(-2) });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new ProgramOptions { StopSignal = (ProgramSignal)11 });
        Assert.Throws<ArgumentNullException>(() => _program.Start(null!));
        Assert.Equal(Timeout.InfiniteTimeSpan, new ProgramOptions { StopTimeout = Timeout.InfiniteTimeSpan }.StopTimeout);
    }
}
