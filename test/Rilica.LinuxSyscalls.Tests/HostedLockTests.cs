using System.IO.Pipelines;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The locks on ranges of a file (<c>fcntl</c>) of programs that an application runs inside of its own process: each is a process in
/// this, against the others and against those outside.
/// </summary>
public sealed class HostedLockTests : IClassFixture<HostedLockTests.LocksProgram>, IDisposable
{
    /// <summary>A program that does what it is told line by line, as <see cref="OtherProcess"/> does.</summary>
    public sealed class LocksProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <string.h>
            #include <unistd.h>
            int main(int count, char **arguments)
            {
                char line[256], word[32], kind;
                int files[4];
                setvbuf(stdout, NULL, _IOLBF, 0);
                printf("%d\n", (int)getpid());
                while (fgets(line, sizeof line, stdin))
                {
                    long start = 0, length = 0;
                    int number = 0, from = SEEK_SET;
                    if (sscanf(line, "%31s %d %c %ld %ld %d", word, &number, &kind, &start, &length, &from) < 1) continue;
                    struct flock lock = { .l_type = kind == 'r' ? F_RDLCK : kind == 'w' ? F_WRLCK : F_UNLCK, .l_whence = from, .l_start = start, .l_len = length };
                    int *file = &files[number], result = 0;
                    if (!strcmp(word, "lock")) result = fcntl(*file, F_SETLK, &lock);
                    else if (!strcmp(word, "wait")) result = fcntl(*file, F_SETLKW, &lock);
                    else if (!strcmp(word, "open")) *file = open(arguments[1], kind == 'r' ? O_RDONLY : kind == 'w' ? O_WRONLY : O_RDWR), result = *file < 0 ? -1 : 0;
                    else if (!strcmp(word, "copy")) files[number + 1] = dup(*file);
                    else if (!strcmp(word, "close")) result = close(*file);
                    else if (!strcmp(word, "seek")) lseek(*file, start, SEEK_SET);
                    else if (!strcmp(word, "who") && !(result = fcntl(*file, F_GETLK, &lock)))
                    {
                        if (lock.l_type == F_UNLCK) printf("nobody\n");
                        else printf("%c %ld %ld %d\n", lock.l_type == F_RDLCK ? 'r' : 'w', (long)lock.l_start, (long)lock.l_len, (int)lock.l_pid);
                        continue;
                    }

                    printf("%d\n", result ? -errno : 0);
                }

                return 0;
            }
            """);

        internal HostedProgram Program => LinuxProgram.HostedIn(_compiled);
        public void Dispose() => _compiled.Dispose();
    }

    /// <summary>A run of it, which has opened the file for reading and writing by the number 0.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly Pipe _input = new(), _output = new();
        private readonly StreamWriter _told;
        private readonly StreamReader _answers;

        public Run(HostedProgram program, string path)
        {
            Program = program.Start(new ProgramOptions { Arguments = [path], StandardInput = _input.Reader.AsStream(), StandardOutput = _output.Writer.AsStream() });
            _told = new StreamWriter(_input.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _answers = new StreamReader(_output.Reader.AsStream());
            Id = int.Parse(Read());
            Assert.Equal("0", Ask("open 0 b"));
        }

        public RunningProgram Program { get; }

        /// <summary>What the program has for its number.</summary>
        public int Id { get; }

        public string Ask(string line)
        {
            Tell(line);
            return Read();
        }

        public void Tell(string line) => _told.WriteLine(line);
        public Task<string?> ReadAsync() => _answers.ReadLineAsync(TestContext.Current.CancellationToken).AsTask();
        public string Read() => ReadAsync().WaitAsync(s_patience).GetAwaiter().GetResult()!;

        /// <summary>Has the program end by its own.</summary>
        public Task<int> EndAsync()
        {
            _told.Dispose();
            return Program.Completion.WaitAsync(s_patience);
        }

        public ValueTask DisposeAsync() => Program.DisposeAsync();
    }

    private const string Refused = "-11", NoLocks = "-37";

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-locks-").FullName;
    private readonly HostedProgram _program;

    public HostedLockTests(LocksProgram program)
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        _program = program.Program;
        File.WriteAllText(FilePath, "0123456789");
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string FilePath => Path.Combine(_directory, "data");

    private Run Start() => new(_program, FilePath);

    [Fact]
    public async Task KeepOutOtherRunsAndOtherProcesses()
    {
        using var other = new OtherProcess(FilePath);
        await using Run first = Start(), second = Start();
        Assert.Equal("0", first.Ask("lock 0 w 0 10"));
        Assert.Equal(Refused, second.Ask("lock 0 r 5 1"));
        Assert.Equal(Refused, other.Ask("lock r 5 1"));
        Assert.Equal($"w 0 10 {first.Id}", second.Ask("who 0 r 5 1"));
        Assert.Equal("nobody", first.Ask("who 0 w 0 0"));

        // Several may read, and one that is left may write
        Assert.Equal("0", first.Ask("lock 0 r 0 5"));
        Assert.Equal("0", second.Ask("lock 0 r 0 5"));
        Assert.Equal("0", other.Ask("lock r 0 5"));
        Assert.Equal(Refused, second.Ask("lock 0 w 0 5"));
        Assert.Equal("0", first.Ask("lock 0 u 0 0"));
        Assert.Equal(Refused, second.Ask("lock 0 w 0 5"));
        Assert.Equal("0", other.Ask("lock u 0 5"));
        Assert.Equal("0", second.Ask("lock 0 w 0 5"));
        Assert.Equal(Refused, first.Ask("lock 0 r 4 1"));
        Assert.Equal("0", other.Ask("lock w 5 1"));
        Assert.Equal(Refused, first.Ask("lock 0 r 5 1"));
    }

    [Fact]
    public async Task EndWhereTheRunThatHasThemClosesTheFile()
    {
        using var other = new OtherProcess(FilePath);
        await using Run first = Start(), second = Start();
        Assert.Equal("0", first.Ask("lock 0 w 0 1"));
        Assert.Equal("0", second.Ask("lock 0 w 5 1"));

        // (by any descriptor of it, as POSIX has it)
        Assert.Equal("0", second.Ask("open 1 r"));
        Assert.Equal("0", second.Ask("close 1"));
        Assert.Equal("0", other.Ask("lock w 5 1"));
        Assert.Equal(Refused, other.Ask("lock r 0 1"));
        Assert.Equal("0", first.Ask("copy 0"));
        Assert.Equal("0", first.Ask("close 1"));
        Assert.Equal("0", other.Ask("lock w 0 1"));

        // That the application closes the file is nothing to them. (On macOS .NET cannot open it: it asks for a lock of its own)
        Assert.Equal("0", first.Ask("lock 0 w 8 1"));
        if (!OperatingSystem.IsMacOS())
        {
            File.OpenHandle(FilePath, share: FileShare.ReadWrite).Dispose();
        }

        Assert.Equal(Refused, other.Ask("lock r 8 1"));
        Assert.Equal(Refused, second.Ask("lock 0 r 8 1"));
    }

    [Fact]
    public async Task EndWithTheRun()
    {
        await using Run first = Start(), second = Start(), third = Start();
        Assert.Equal("0", first.Ask("lock 0 w 0 1"));
        Assert.Equal("0", second.Ask("lock 0 w 1 1"));
        Assert.Equal(0, await first.EndAsync());
        Assert.Equal("0", third.Ask("lock 0 w 0 1"));
        Assert.Equal(Refused, third.Ask("lock 0 w 1 1"));
        Assert.Equal(143, await second.Program.StopAsync());
        Assert.Equal("0", third.Ask("lock 0 w 1 1"));
    }

    [Fact]
    public async Task AreWaitedFor()
    {
        await using Run first = Start(), second = Start(), third = Start();
        Assert.Equal("0", first.Ask("lock 0 w 0 1"));
        second.Tell("wait 0 w 0 1");
        third.Tell("wait 0 r 0 1");
        Task<string?> answer = second.ReadAsync(), never = third.ReadAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(answer.IsCompleted || never.IsCompleted);

        // (one that waits can be stopped)
        Assert.Equal(143, await third.Program.StopAsync().WaitAsync(s_patience, TestContext.Current.CancellationToken));
        Assert.Equal("0", first.Ask("lock 0 u 0 0"));
        Assert.Equal("0", await answer.WaitAsync(s_patience, TestContext.Current.CancellationToken));
        Assert.Equal(Refused, first.Ask("lock 0 r 0 1"));
    }

    /// <summary>The system has a lock for writing only of a file that is open for that, and the first that a program locks by need not be.</summary>
    [Fact]
    public async Task AreTheRunsWhicheverOfItsFilesItLocksBy()
    {
        using var other = new OtherProcess(FilePath);
        await using Run first = Start(), second = Start();
        Assert.Equal("0", first.Ask("open 1 r"));
        Assert.Equal("0", first.Ask("open 2 w"));
        Assert.Equal("0", first.Ask("lock 1 r 0 10"));
        Assert.Equal("0", first.Ask("lock 1 u 3 1"));
        Assert.Equal("-9", first.Ask("lock 1 w 0 1"));
        Assert.Equal("0", first.Ask("lock 0 w 5 1"));
        foreach (var ask in (Func<string, string>[])[line => other.Ask($"lock {line}"), line => second.Ask($"lock 0 {line}")])
        {
            Assert.Equal(Refused, ask("w 0 1"));
            Assert.Equal(Refused, ask("w 9 1"));
            Assert.Equal(Refused, ask("r 5 1"));
            foreach (string free in (string[])["r 0 5", "w 3 1"])
            {
                Assert.Equal("0", ask(free));
                Assert.Equal("0", ask("u" + free[1..]));
            }
        }

        // Each gives back what another has taken
        Assert.Equal("0", first.Ask("lock 2 u 0 0"));
        Assert.Equal("0", second.Ask("lock 0 w 0 0"));
        Assert.Equal("0", second.Ask("lock 0 u 0 0"));

        // What is only for writing cannot be locked for reading, and nobody is to get in between
        Assert.Equal("0", first.Ask("lock 2 w 0 2"));
        Assert.Equal("0", first.Ask("lock 1 r 1 1"));
        Assert.Equal(Refused, second.Ask("lock 0 w 1 1"));
        Assert.Equal("0", first.Ask("lock 0 u 0 0"));
        Assert.Equal("0", first.Ask("lock 1 r 0 1"));
        Assert.Equal(OperatingSystem.IsWindows() ? "0" : NoLocks, first.Ask("lock 2 w 0 1"));
        Assert.Equal(Refused, second.Ask("lock 0 w 0 1"));
    }

    [Fact]
    public async Task BeginAtTheEndOfTheFileOrWhereTheProgramIsInIt()
    {
        const int FromHere = 1, FromEnd = 2;
        await using Run first = Start(), second = Start();
        Assert.Equal("0", first.Ask("open 1 r"));
        Assert.Equal("0", first.Ask("lock 0 w 50 1"));
        Assert.Equal("0", first.Ask("seek 1 r 20"));
        Assert.Equal("0", first.Ask($"lock 1 r 2 4 {FromHere}"));
        Assert.Equal($"r 22 4 {first.Id}", second.Ask("who 0 w 0 30"));
        Assert.Equal("0", first.Ask($"lock 0 w -4 2 {FromEnd}"));
        Assert.Equal($"w 6 2 {first.Id}", second.Ask("who 0 w 0 20"));
        Assert.Equal("-22", first.Ask("lock 0 w -1 2"));
        Assert.Equal("-22", first.Ask("lock 0 w 0 1 3"));
    }

    /// <summary>Two runs and two processes of the system's are told the same, whatever they ask for.</summary>
    [Fact]
    public async Task AreThoseOfProcesses()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Processes of Windows have no such locks.");
        string otherPath = Path.Combine(_directory, "other");
        File.WriteAllText(otherPath, "0123456789");
        await using Run first = Start(), second = Start();
        using OtherProcess firstProcess = new(otherPath), secondProcess = new(otherPath);
        Run[] runs = [first, second];
        OtherProcess[] processes = [firstProcess, secondProcess];
        Assert.All(runs, static run => Assert.Equal("0", run.Ask("open 1 r")));
        var random = new Random(5);
        for (int i = 0; i < 2000; i++)
        {
            int who = random.Next(2);
            string word = random.Next(3) == 0 ? "who" : "lock";
            char kind = word == "who" ? "rw"[random.Next(2)] : "rwu"[random.Next(3)];
            string range = $"{kind} {random.Next(12)} {random.Next(6)}";
            string expected = processes[who].Ask($"{word} {range}"), actual = runs[who].Ask($"{word} {(kind == 'r' ? 1 : 0)} {range}");
            Assert.Equal(expected.Replace($" {processes[1 - who].Id}", " other"), actual.Replace($" {runs[1 - who].Id}", " other"));
        }
    }
}
