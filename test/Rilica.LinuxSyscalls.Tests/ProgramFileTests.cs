using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Programs of an application's that are files to other programs, which start them (<see cref="MemoryFileSystem.AddProgram"/>).</summary>
/// <remarks>
/// <c>ProgramCalls.c</c> starts itself in many ways, and tells what each call answers and what it is told as the program that was started.
/// <c>ProgramCalls.txt</c> is what it tells as a program of Linux (<c>gcc -w ProgramCalls.c</c>, run with the path of a directory that
/// has a copy of it as <c>bin/tool</c>, and nothing else).
/// </remarks>
public sealed class ProgramFileTests(ProgramFileTests.CallsProgram calls, ProgramFileTests.CommandsProgram commands)
    : IClassFixture<ProgramFileTests.CallsProgram>, IClassFixture<ProgramFileTests.CommandsProgram>
{
    public sealed class CallsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = MountedFileTests.Build("ProgramCalls.c");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    /// <summary>One program that does what its first argument says, and a shell that knows single commands where it is called so.</summary>
    public sealed class CommandsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            """
            #include <arpa/inet.h>
            #include <errno.h>
            #include <fcntl.h>
            #include <pthread.h>
            #include <signal.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/signalfd.h>
            #include <sys/socket.h>
            #include <sys/stat.h>
            #include <sys/time.h>
            #include <sys/wait.h>
            #include <unistd.h>

            #define CHECK(condition) do { if (!(condition)) { fprintf(stderr, "line %d: %s (%m)\n", __LINE__, #condition); exit(99); } } while (0)

            extern char **environ;

            static pid_t start(const char *path, char **words)
            {
                pid_t child;
                errno = posix_spawnp(&child, path, NULL, NULL, words, environ);
                return errno ? -1 : child;
            }

            #define START(...) start("command", (char *[]){ "command", __VA_ARGS__, NULL })

            static int end_of(pid_t child)
            {
                int status = 0;
                CHECK(child > 0 && waitpid(child, &status, 0) == child);
                return WIFEXITED(status) ? WEXITSTATUS(status) : 1000 + WTERMSIG(status);
            }

            static void *starts_later(void *path)
            {
                usleep(50000);
                return (void *)(long)start(path, (char *[]){ path, NULL });
            }

            static void *writes(void *text)
            {
                write(1, text, strlen(text));
                return NULL;
            }

            int main(int count, char **words)
            {
                pthread_t thread;
                char text[200] = "", *what = count > 1 ? words[1] : "";
                struct stat s;
                int f, n = 0;
                if (!strcmp(words[0], "sh"))
                {
                    char *parts[20];
                    CHECK(count >= 3 && !strcmp(what, "-c"));
                    for (char *part = strtok(words[count - 1], " "); part; part = strtok(NULL, " ")) parts[n++] = part;
                    parts[n] = NULL;
                    CHECK(!posix_spawnp(&n, parts[0], NULL, NULL, parts, environ));
                    return end_of(n);
                }

                if (!strcmp(what, "code")) return atoi(words[2]);
                if (!strcmp(what, "say")) return printf("%s\n", words[2]) < 0;
                if (!strcmp(what, "forever")) for (;;) pause();
                if (!strcmp(what, "wrong")) return *(volatile int *)NULL;
                if (!strcmp(what, "copy"))
                {
                    while ((n = read(0, text, sizeof text)) > 0) CHECK(write(1, text, n) == n);
                    return 0;
                }

                /* by the C library, which needs a shell */
                if (!strcmp(what, "system"))
                {
                    CHECK(system(NULL) && WEXITSTATUS(system("command code 5")) == 5);
                    FILE *p = popen("command say hello", "r");
                    CHECK(p && fgets(text, sizeof text, p) && !strcmp(text, "hello\n") && !fgets(text, sizeof text, p) && !pclose(p));
                    p = popen("command copy", "w");
                    CHECK(p && fputs("from the first\n", p) >= 0 && !pclose(p));
                    return 0;
                }

                /* ends before what it has started does */
                if (!strcmp(what, "leave")) return START("forever") > 0 ? 3 : 1;
                if (!strcmp(what, "orphans"))
                {
                    sprintf(text, "%d", getpid());
                    CHECK(end_of(START("between", text)) == 0);
                    while (read(0, text, 1) > 0);
                    CHECK(waitpid(-1, NULL, 0) == -1 && errno == ECHILD);
                    return 0;
                }

                if (!strcmp(what, "between"))
                {
                    CHECK(getppid() == atoi(words[2]) && START("outlives", words[2]) > 0);
                    return 0;
                }

                if (!strcmp(what, "outlives"))
                {
                    while (getppid() != atoi(words[2])) usleep(1000);
                    puts("the first is its parent");
                    return 0;
                }

                /* reads a line, and leaves the rest to another */
                if (!strcmp(what, "share"))
                {
                    while (read(0, text, 1) > 0 && *text != '\n') n++;
                    printf("%d, and the rest: ", n);
                    fflush(stdout);
                    CHECK(end_of(START("copy")) == 0);
                    return printf("over\n") < 0;
                }

                if (!strcmp(what, "fails")) return printf("%d\n", end_of(START("wrong"))) < 0;
                if (!strcmp(what, "floods"))
                {
                    CHECK(count > 2 || START("floods", "too") > 0);
                    for (;;) CHECK(write(1, text, sizeof text) == sizeof text);
                }

                /* ends others that write: one whose write the stream does not end, and one that waits for its turn */
                if (!strcmp(what, "cuts"))
                {
                    pid_t child = START("floods", "too");
                    CHECK(read(0, text, 1) == 1 && !kill(child, SIGKILL) && end_of(child) == 1000 + SIGKILL);
                    return printf("over\n") < 0;
                }

                if (!strcmp(what, "cuts one that waits"))
                {
                    CHECK(!pthread_create(&thread, NULL, writes, "first"));
                    usleep(50000);
                    pid_t child = START("say", "second");
                    usleep(50000);
                    CHECK(!kill(child, SIGKILL) && end_of(child) == 1000 + SIGKILL);
                    return 0;
                }

                /* waits for any, and one of the system's comes later and ends first */
                if (!strcmp(what, "waits for any"))
                {
                    void *later;
                    pid_t child = START("forever");
                    CHECK(!pthread_create(&thread, NULL, starts_later, words[2]));
                    n = waitpid(-1, &f, 0);
                    CHECK(!pthread_join(thread, &later) && n == (long)later && f == 0);
                    CHECK(!kill(child, SIGKILL) && end_of(child) == 1000 + SIGKILL);
                    return 0;
                }

                /* a signal to all is not for who sends it */
                if (!strcmp(what, "ends all"))
                {
                    pid_t one = START("forever"), two = START("forever");
                    CHECK(!kill(-1, SIGTERM) && end_of(one) == 1000 + SIGTERM && end_of(two) == 1000 + SIGTERM);
                    CHECK(kill(-1, SIGTERM) == -1 && errno == ESRCH);
                    return 0;
                }

                if (!strcmp(what, "serves"))
                {
                    CHECK(START("serve") > 0);
                    while (wait(&n) > 0);
                    return WEXITSTATUS(n);
                }

                if (!strcmp(what, "serve"))
                {
                    struct sockaddr_in name = { .sin_family = AF_INET, .sin_port = htons(80) };
                    int s = socket(AF_INET, SOCK_STREAM, 0);
                    CHECK(!bind(s, (struct sockaddr *)&name, sizeof name) && !listen(s, 5) && (f = accept(s, NULL, NULL)) >= 0);
                    CHECK((n = read(f, text, sizeof text)) > 0 && write(f, text, n) == n);
                    return 6;
                }

                /* what a file is that is a program, and the signals of who starts one */
                if (!strcmp(what, "looks"))
                {
                    sigset_t set;
                    CHECK(!stat("/bin/command", &s) && S_ISREG(s.st_mode) && (s.st_mode & 07777) == 0755 && !access("/bin/command", X_OK));
                    CHECK((f = open("/bin/command", O_RDONLY)) >= 0 && read(f, text, 64) == 64 && !memcmp(text, "\177ELF", 4) && read(f, text, 1) == 0);
                    CHECK(open("/bin/command", O_WRONLY) == -1 && errno == ETXTBSY);
                    CHECK(open("/bin/command", O_RDONLY | O_TRUNC) == -1 && errno == ETXTBSY);
                    CHECK(truncate("/bin/command", 0) == -1 && errno == ETXTBSY);
                    sprintf(text, "/dev/fd/%d", f);
                    if (!access(text, F_OK)) /* (not on Windows) */
                        CHECK(open(text, O_WRONLY) == -1 && errno == ETXTBSY && (n = open(text, O_RDONLY)) >= 0 && !close(n));
                    close(f);
                    sigemptyset(&set);
                    sigaddset(&set, SIGUSR1);
                    CHECK((f = signalfd(-1, &set, 0)) >= 0);
                    sprintf(text, "%d", f);
                    return end_of(START("lacks", text));
                }

                if (!strcmp(what, "lacks")) return fcntl(atoi(words[2]), F_GETFD) != -1 || errno != EBADF;

                /* starts what the words after it say, and tells how that has gone */
                if (!strcmp(what, "start"))
                {
                    chmod(words[2], 0755);
                    pid_t child = start(words[2], words + 2);
                    return printf("%d\n", child > 0 ? end_of(child) : -errno) < 0;
                }

                /* puts what the words after it say in its place */
                if (!strcmp(what, "exec"))
                {
                    execvp(words[2], words + 2);
                    return printf("%d\n", -errno) < 0;
                }

                /* the same with a timer that goes on, of which nothing is to be seen */
                if (!strcmp(what, "exec with a timer"))
                {
                    struct itimerval time = { { 5 }, { 5 } };
                    signal(SIGALRM, SIG_IGN);
                    CHECK(!setitimer(ITIMER_REAL, &time, NULL));
                    execvp(words[2], words + 2);
                    return 1;
                }

                /* comes into its own place for ever */
                if (!strcmp(what, "again"))
                {
                    CHECK(write(1, ".", 1) == 1);
                    execvp("command", words);
                    return 1;
                }

                /* starts one of the system's, whose end the next one is told of, and that of another that it starts itself */
                if (!strcmp(what, "passes on") || !strcmp(what, "hears"))
                {
                    sigset_t set;
                    siginfo_t news;
                    struct signalfd_siginfo read_news;
                    char *late[] = { "sh", "-c", "sleep 0.3", NULL };
                    sigemptyset(&set);
                    sigaddset(&set, SIGCHLD);
                    if (!strcmp(what, "passes on"))
                    {
                        CHECK(!sigprocmask(SIG_BLOCK, &set, NULL) && (n = start(words[2], late)) > 0);
                        sprintf(text, "%d", n);
                        execvp("command", (char *[]){ "command", "hears", words[2], text, NULL });
                        return 1;
                    }

                    struct timespec most = { 20 };
                    CHECK(sigtimedwait(&set, &news, &most) == SIGCHLD && news.si_pid == atoi(words[3]) && end_of(news.si_pid) == 0);
                    CHECK((f = signalfd(-1, &set, 0)) >= 0 && (n = start(words[2], late)) > 0);
                    CHECK(read(f, &read_news, sizeof read_news) == sizeof read_news && read_news.ssi_pid == n && end_of(n) == 0);
                    return 0;
                }

                CHECK(!strcmp(what, "many"));
                for (int i = 0; i < 300; i++)
                {
                    n = START("code", "1");
                    CHECK(end_of(n) == 1 && kill(n, 0) == -1 && errno == ESRCH);
                }

                return 0;
            }
            """, "-w", "-D_GNU_SOURCE");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private async Task<string> RunAsync(ProgramFileSystem files)
    {
        using var output = new MemoryStream();
        var log = new StringBuilder();
        var options = new ProgramOptions { ProgramName = "parent", Arguments = ["/work"], StandardOutput = output, Mounts = { ["/work"] = files }, Log = line => log.AppendLine(line) };
        Assert.Equal(0, await calls.Program.RunAsync(options, Cancellation));
        TestContext.Current.TestOutputHelper?.WriteLine(log.ToString());
        return Encoding.UTF8.GetString(output.ToArray());
    }

    [Fact]
    public async Task ProgramsInMemoryAreStartedAsThoseOfLinux()
    {
        var files = new MemoryFileSystem();
        files.AddProgram("/bin/tool", calls.Program);
        AssertAnswers(await RunAsync(files));
    }

    [Fact]
    public async Task ProgramsInAnOverlayAreStartedAsThoseOfLinux()
    {
        var lower = new MemoryFileSystem();
        lower.AddProgram("/bin/tool", calls.Program);
        AssertAnswers(await RunAsync(new OverlayFileSystem(new MemoryFileSystem(), lower)));
        AssertAnswers(await RunAsync(new OverlayFileSystem(new MemoryFileSystem(), new MemoryFileSystem(), lower)));
    }

    /// <summary>Runs a program whose <c>/bin</c> has nothing but this one in it, and tells what it has written.</summary>
    /// <param name="change">Makes other options of the first ones, or null.</param>
    private async Task<(int ExitCode, string Output)> RunCommandAsync(string[] arguments, Stream? input = null, Action<string>? log = null, bool startsProcesses = false,
        Action<ProgramOptions>? change = null)
    {
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        var options = Options(arguments, output, input, error, log, startsProcesses: startsProcesses);
        change?.Invoke(options);
        int exitCode = await commands.Program.RunAsync(options, Cancellation);
        Assert.Equal("", Encoding.UTF8.GetString(error.ToArray()));
        return (exitCode, Encoding.UTF8.GetString(output.ToArray()));
    }

    private ProgramOptions Options(
        string[] arguments, Stream output, Stream? input = null, Stream? error = null, Action<string>? log = null, ProgramNetwork? network = null, bool startsProcesses = false)
    {
        var files = new MemoryFileSystem();
        files.AddProgram("/command", commands.Program);
        files.AddProgram("/sh", commands.Program);
        return new()
        {
            Arguments = arguments,
            StandardInput = input ?? Stream.Null,
            StandardOutput = output,
            StandardError = error,
            Log = log,
            Network = network,
            StartsProcesses = startsProcesses,
            EnvironmentVariables = { ["PATH"] = "/bin" },
            Mounts = { ["/bin"] = files },
        };
    }

    [Theory]
    [InlineData("system", 0, "from the first\n")]
    [InlineData("leave", 3, "")]
    [InlineData("looks", 0, "")]
    [InlineData("many", 0, "")]
    [InlineData("ends all", 0, "")]
    public async Task StartsPrograms(string command, int exitCode, string output) => Assert.Equal((exitCode, output), await RunCommandAsync([command]));

    [Fact]
    public async Task ProgramsOfAnOverlayAreNotWritten() =>
        Assert.Equal((0, ""), await RunCommandAsync(["looks"], change: static options => options.Mounts["/bin"] = new OverlayFileSystem(new MemoryFileSystem(), options.Mounts["/bin"])));

    [Fact]
    public async Task AProgramThatHasLostItsParentHasTheFirstOne()
    {
        Pipe input = new(), output = new();
        await using var running = commands.Program.Start(Options(["orphans"], output.Writer.AsStream(), input.Reader.AsStream()));
        using var reader = new StreamReader(output.Reader.AsStream());
        Assert.Equal("the first is its parent", await reader.ReadLineAsync(Cancellation));
        await input.Writer.CompleteAsync();
        Assert.Equal(0, await running.Completion.WaitAsync(Cancellation));
    }

    [Fact]
    public async Task ProgramsReadAndWriteTheStreamsOfTheApplicationTogether()
    {
        using var input = new MemoryStream("one\ntwo\nthree\n"u8.ToArray());
        Assert.Equal((0, "3, and the rest: two\nthree\nover\n"), await RunCommandAsync(["share"], input));
    }

    [Fact]
    public async Task AProgramThatFailsHasEndedByASignal()
    {
        var log = new ConcurrentQueue<string>();
        Assert.Equal((0, "1011\n"), await RunCommandAsync(["fails"], log: log.Enqueue));
        Assert.Contains(log, static line => line.Contains(nameof(NullReferenceException)));

        // (nobody would have what this throws)
        Assert.Equal((0, "1011\n"), await RunCommandAsync(["fails"], log: static line => throw new InvalidOperationException(line)));
    }

    /// <summary>The stream is still at what one has written that was ended meanwhile, and takes nothing else before it is done with that.</summary>
    [Fact]
    public async Task AProgramWritesAfterOneThatHasEndedInItsWrite()
    {
        Pipe input = new(), output = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var running = commands.Program.Start(Options(["cuts"], output.Writer.AsStream(), input.Reader.AsStream()));
        output.Reader.AdvanceTo((await output.Reader.ReadAsync(Cancellation)).Buffer.Start);
        await input.Writer.WriteAsync(new byte[1], Cancellation);
        await Task.Delay(200, Cancellation);
        using var written = new MemoryStream();
        var reading = output.Reader.CopyToAsync(written, Cancellation);
        Assert.Equal(0, await running.Completion.WaitAsync(TimeSpan.FromSeconds(30), Cancellation));
        await output.Writer.CompleteAsync();
        await reading;
        Assert.EndsWith("over\n", Encoding.UTF8.GetString(written.ToArray()));
    }

    [Fact]
    public async Task OneThatWaitsForItsTurnToWriteIsEnded()
    {
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var running = commands.Program.Start(Options(["cuts one that waits"], output.Writer.AsStream()));
        Assert.Equal(0, await running.Completion.WaitAsync(TimeSpan.FromSeconds(30), Cancellation));
    }

    [Fact]
    public async Task AWaitForAnyIsToldOfOneOfTheSystemThatIsStartedLater()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There are no programs that a C program could start.");
        var options = Options(["waits for any", "/usr/bin/true"], Stream.Null, startsProcesses: true);

        // (where /bin is a link to /usr/bin, a mount there hides both)
        options.Mounts["/tools"] = options.Mounts["/bin"];
        options.Mounts.Remove("/bin");
        options.EnvironmentVariables["PATH"] = "/tools";
        await using var running = commands.Program.Start(options);
        Assert.Equal(0, await running.Completion.WaitAsync(TimeSpan.FromSeconds(30), Cancellation));
    }

    /// <summary>All write to a stream that nobody reads, one of them inside of a write and the other one before it.</summary>
    [Theory]
    [InlineData("floods")]
    [InlineData("serves")]
    public async Task AllEndWithTheFirstOne(string command)
    {
        var output = new Pipe();
        await using var running = commands.Program.Start(Options([command], output.Writer.AsStream(), network: new ProgramNetwork()));
        if (command == "serves")
        {
            await running.WaitForListenerAsync(80, Cancellation);
        }
        else
        {
            await output.Reader.ReadAsync(Cancellation);
        }

        running.SendSignal(ProgramSignal.Kill);
        Assert.Equal(128 + 9, await running.Completion.WaitAsync(TimeSpan.FromSeconds(30), Cancellation));
    }

    [Fact]
    public async Task TheApplicationReachesWhatAProgramHasStarted()
    {
        await using var running = commands.Program.Start(Options(["serves"], Stream.Null, network: new ProgramNetwork()));
        await using (var connection = await running.ConnectAsync(80, Cancellation))
        {
            await connection.WriteAsync("hello"u8.ToArray(), Cancellation);
            byte[] answer = new byte[5];
            await connection.ReadExactlyAsync(answer, Cancellation);
            Assert.Equal("hello"u8, answer);
        }

        Assert.Equal(6, await running.Completion.WaitAsync(Cancellation));
    }

    [Fact]
    public async Task SeveralRunsShareTheirPrograms()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => RunCommandAsync(["start", "command", "code", $"{i}"])));
        Assert.Equal(Enumerable.Range(0, 8).Select(static i => (0, $"{i}\n")), results);
    }

    [Fact]
    public void AProgramIsPutWhereNothingIs()
    {
        var files = new MemoryFileSystem();
        files.AddProgram("/usr/bin/one", commands.Program);
        files.AddProgram("/usr/bin/two", commands.Program);
        files.CreateDirectory("/there");
        Assert.Equal(["/usr/bin/one", "/usr/bin/two"], files.EnumerateFiles(recursive: true));
        Assert.Throws<IOException>(() => files.AddProgram("/usr/bin/one", commands.Program));
        Assert.Throws<IOException>(() => files.AddProgram("/there", commands.Program));
        Assert.Throws<IOException>(() => files.AddProgram("/usr/bin/one/two", commands.Program));
        Assert.Throws<IOException>(() => files.AddProgram("/", commands.Program));
        Assert.Throws<ArgumentException>(() => files.AddProgram("/a/../b", commands.Program));
        Assert.Throws<ArgumentNullException>(() => files.AddProgram("/a", null!));
        Assert.Throws<UnauthorizedAccessException>(() => files.WriteAllBytes("/usr/bin/one", [1]));
        Assert.Equal("\x7f"u8, files.ReadAllBytes("/usr/bin/one").AsSpan(0, 1));
        files.Delete("/usr/bin/one");
        files.AddProgram("/usr/bin/one", commands.Program);
    }

    /// <summary>What the system knows is started as a process of its own, which the program must be allowed to.</summary>
    [Fact]
    public async Task ProgramsOfTheSystemAreStartedAsBefore()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There are no programs that a C program could start.");
        var directory = Directory.CreateTempSubdirectory("rilica-programs-");
        try
        {
            string script = Path.Combine(directory.FullName, "script"), own = Path.Combine(directory.FullName, "own");
            File.WriteAllText(script, "#!/bin/sh\nexit 4\n");
            File.WriteAllText(own, "#!/tools/command say\n");
            var log = new ConcurrentQueue<string>();
            Assert.Equal((0, "4\n"), await Start("/mounted/script", startsProcesses: true));
            Assert.Equal((0, "4\n"), await Start(script, startsProcesses: true));
            Assert.Equal((0, "-13\n"), await Start(script, startsProcesses: false));
            Assert.Contains(log, static line => line.Contains(nameof(ProgramOptions.StartsProcesses)));

            // (one of the application's reads it, for which no process is started)
            Assert.Equal((0, $"{own}\n0\n"), await Start(own, startsProcesses: false));

            Assert.Equal((0, "-13\n"), await Start("/mounted/script", startsProcesses: true, hasRoot: true));
            Assert.Contains(log, static line => line.Contains("file system for /"));

            Task<(int, string)> Start(string path, bool startsProcesses, bool hasRoot = false) => RunCommandAsync(
                ["start", path, "one"], log: log.Enqueue, startsProcesses: startsProcesses, change: options =>
                {
                    options.Mounts["/tools"] = options.Mounts["/bin"];
                    options.Mounts.Remove("/bin");
                    options.Mounts["/mounted"] = new DirectoryFileSystem(directory.FullName);
                    if (hasRoot)
                    {
                        options.Mounts["/"] = new MemoryFileSystem();
                    }
                });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>A script in memory is nothing that a program of the system's would find.</summary>
    [Fact]
    public async Task AScriptInMemoryIsReadByAProgramOfTheApplicationAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There are no programs that a C program could start.");
        var log = new ConcurrentQueue<string>();
        var files = new OverlayFileSystem(new MemoryFileSystem(), new MemoryFileSystem());
        files.WriteAllBytes("/script", "#!/bin/cat\n"u8);
        Assert.Equal((0, "-13\n"), await RunCommandAsync(["start", "/scripts/script"], log: log.Enqueue, startsProcesses: true, change: options =>
        {
            options.Mounts["/tools"] = options.Mounts["/bin"];
            options.Mounts.Remove("/bin");
            options.Mounts["/scripts"] = files;
        }));
        Assert.Contains(log, static line => line.Contains(nameof(MemoryFileSystem.AddProgram)) && line.Contains("/bin/cat"));
    }

    internal static void AssertAnswers(string answers, string expectedOnes = "ProgramCalls.txt")
    {
        string[] expected = MountedFileTests.ReadResource(expectedOnes).Split('\n'), actual = answers.Split('\n');
        string[] different = [.. expected.Zip(actual).Where(static pair => pair.First != pair.Second).Select(static pair => $"{pair.First}, but not: {pair.Second}")];
        Assert.True(different.Length == 0, string.Join('\n', different));
        Assert.Equal(expected.Length, actual.Length);
    }
}
