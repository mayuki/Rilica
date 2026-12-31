using System.Collections.Concurrent;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Programs of an application's that come into the place of others (<c>execve</c> of what <see cref="MemoryFileSystem.AddProgram"/> has put into a file system).</summary>
/// <remarks>
/// <c>ExecCalls.txt</c> is what <c>ExecCalls.c</c> tells as a program of Linux (<c>gcc -w ExecCalls.c</c>, run with the path of a directory that has a
/// copy of it as <c>bin/tool</c>, and nothing else).
/// </remarks>
public sealed class ProgramExecTests(ProgramExecTests.CallsProgram calls, ProgramFileTests.CommandsProgram commands)
    : IClassFixture<ProgramExecTests.CallsProgram>, IClassFixture<ProgramFileTests.CommandsProgram>
{
    public sealed class CallsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = MountedFileTests.Build("ExecCalls.c");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatStaysIsAsOnLinux(bool inOverlay)
    {
        var files = new MemoryFileSystem();
        files.AddProgram("/bin/tool", calls.Program);
        using var output = new MemoryStream();
        var log = new ConcurrentQueue<string>();
        int exitCode = await calls.Program.RunAsync(new ProgramOptions
        {
            ProgramName = "parent",
            Arguments = ["/work"],
            StandardOutput = output,
            Mounts = { ["/work"] = inOverlay ? new OverlayFileSystem(new MemoryFileSystem(), files) : files },
            Log = log.Enqueue,
        }, Cancellation);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join('\n', log));
        ProgramFileTests.AssertAnswers(Encoding.UTF8.GetString(output.ToArray()), "ExecCalls.txt");
        Assert.Equal(0, exitCode);
    }

    private ProgramOptions Options(Stream output, params string[] arguments) => Options(output, null, arguments);

    private ProgramOptions Options(Stream output, Action<string>? log, string[] arguments)
    {
        var files = new MemoryFileSystem();
        files.AddProgram("/command", commands.Program);
        return new()
        {
            Arguments = arguments,
            StandardOutput = output,
            Log = log,
            StartsProcesses = true,
            EnvironmentVariables = { ["PATH"] = "/none:/bin" },
            Mounts = { ["/bin"] = files },
        };
    }

    [Theory]
    [InlineData("code 7", 7, "")]
    [InlineData("say hello", 0, "hello\n")]
    [InlineData("exec command exec command code 3", 3, "")]
    [InlineData("start command exec command code 3", 0, "3\n")]
    [InlineData("exec command leave", 3, "")]
    public async Task TheApplicationHasTheProgramThatIsThereLast(string command, int exitCode, string output)
    {
        using var written = new MemoryStream();
        Assert.Equal(exitCode, await commands.Program.RunAsync(Options(written, ["exec", "command", .. command.Split(' ')]), Cancellation));
        Assert.Equal(output, Encoding.UTF8.GetString(written.ToArray()));
    }

    [Fact]
    public async Task TheApplicationStopsTheOneThatIsThereLast()
    {
        for (int i = 0; i < 20; i++)
        {
            // (some of these signals come while one takes the place of the other)
            await using var program = commands.Program.Start(Options(Stream.Null, "exec", "command", "exec", "command", "forever"));
            await Task.Delay(i, Cancellation);
            Assert.Equal(128 + 15, await program.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
        }
    }

    [Fact]
    public async Task TheApplicationIsToldOfTheFailureOfTheOneThatIsThereLast() =>
        await Assert.ThrowsAsync<ProgramFailedException>(() => commands.Program.RunAsync(Options(Stream.Null, "exec", "command", "wrong"), Cancellation));

    /// <summary>A program of the system's would end the application, and is none for a search in <c>PATH</c> to stop at.</summary>
    [Fact]
    public async Task NoProgramOfTheSystemComesIntoThePlaceOfOne()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("There are no programs that a C program could ask for.");
            return;
        }

        var directory = Directory.CreateTempSubdirectory("rilica-programs-");
        try
        {
            string other = Path.Combine(directory.FullName, "command");
            File.WriteAllText(other, "no program\n");
            File.SetUnixFileMode(other, (UnixFileMode)0x1ed);
            foreach (var (asked, path, answer) in ((string, string, string)[])[(other, "/bin", "-13\n"), ("command", $"{directory.FullName}:/bin", "found\n")])
            {
                using var output = new MemoryStream();
                var log = new ConcurrentQueue<string>();
                var options = Options(output, log.Enqueue, ["exec", asked, "say", "found"]);
                options.EnvironmentVariables["PATH"] = path;
                Assert.Equal(0, await commands.Program.RunAsync(options, Cancellation));
                Assert.Equal(answer, Encoding.UTF8.GetString(output.ToArray()));
                Assert.Contains(log, line => line.Contains(other) && line.Contains(nameof(MemoryFileSystem.AddProgram)));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
