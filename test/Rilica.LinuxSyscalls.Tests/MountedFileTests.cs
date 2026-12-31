using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What the calls on files answer in the file systems that an application gives a program (<see cref="ProgramOptions.Mounts"/>).</summary>
/// <remarks>
/// <c>FileCalls.c</c> tells of each of some 400 calls what it has answered. <c>FileCalls.txt</c> is what it tells as a program of Linux, on
/// <c>tmpfs</c> (<c>gcc -w FileCalls.c</c>, run with the path of an empty directory).
/// </remarks>
public sealed class MountedFileTests(MountedFileTests.CallsProgram calls) : IClassFixture<MountedFileTests.CallsProgram>
{
    public sealed class CallsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = Build("FileCalls.c");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Compiles a program that tells what the calls on files answer.</summary>
    internal static CompiledProgram Build(string name) => LinuxProgram.BuildHosted(
        ReadResource(name).Replace("#include \"FileCalls.h\"", ReadResource("FileCalls.h")), "-w", "-D_GNU_SOURCE");

    internal static string ReadResource(string name)
    {
        using var reader = new StreamReader(typeof(MountedFileTests).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private async Task<string> RunAsync(string directory, params (string Path, ProgramFileSystem Files)[] mounts)
    {
        using var output = new MemoryStream();
        var options = new ProgramOptions { Arguments = [directory], StandardOutput = output };
        foreach (var (path, files) in mounts)
        {
            options.Mounts.Add(path, files);
        }

        Assert.Equal(0, await calls.Program.RunAsync(options, Cancellation));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    [Fact]
    public async Task FilesInMemoryAnswerAsThoseOfLinux() => AssertAnswers(await RunAsync("/work", ("/work", new MemoryFileSystem())));

    [Fact]
    public async Task FilesInMemoryAnswerAsThoseOfLinuxInAnotherRoot()
    {
        var root = new MemoryFileSystem();
        root.CreateDirectory("/work/here");
        AssertAnswers(await RunAsync("/work/here", ("/", root)));
    }

    [Fact]
    public async Task AMountedDirectoryAnswersAsAnyOther()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems do not answer all of the calls as Linux does.");
        string directory = Directory.CreateTempSubdirectory("rilica-mounted-").FullName;
        try
        {
            // (the locks are the system's there, to which those of a program and of an open file are of one kind: HostedLockTests)
            AssertAnswers(await RunAsync("/work", ("/work", new DirectoryFileSystem(directory))), exceptLocks: true);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AnOverlayAnswersAsOneFileSystem() =>
        AssertAnswers(await RunAsync("/work", ("/work", new OverlayFileSystem(new MemoryFileSystem(), new MemoryFileSystem()))));

    [Fact]
    public async Task AnOverlayOfDirectoriesAnswersAsOneFileSystem()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems do not answer all of the calls as Linux does.");
        var directory = Directory.CreateTempSubdirectory("rilica-mounted-");
        try
        {
            var (upper, lower) = (directory.CreateSubdirectory("upper"), directory.CreateSubdirectory("lower"));
            AssertAnswers(await RunAsync("/work", ("/work", new OverlayFileSystem(new DirectoryFileSystem(upper.FullName), new DirectoryFileSystem(lower.FullName)))));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Compares line by line, so that a failure names the call.</summary>
    private static void AssertAnswers(string answers, bool exceptLocks = false)
    {
        string text = ReadResource("FileCalls.txt");
        if (OperatingSystem.IsWindows())
        {
            // (Windows leaves a file as long as its pages are that somebody has)
            const string OfLinux = "ftruncate(f, 4) = 0\nf: 100644 1 links, size 4\nftruncate(f, 9000) = 0\ns[4000] = 0\nABW3\n";
            Assert.Contains(OfLinux, text);
            text = text.Replace(OfLinux, "ftruncate(f, 4): EBUSY\nf: 100644 1 links, size 5000\nftruncate(f, 9000) = 0\ns[4000] = 0\nABW3456789\n");
        }

        string[] expected = Read(text), actual = Read(answers);
        string[] different = [.. expected.Zip(actual).Where(static pair => pair.First != pair.Second).Select(static pair => $"{pair.First}, but not: {pair.Second}")];
        Assert.True(different.Length == 0, string.Join('\n', different));
        Assert.Equal(expected.Length, actual.Length);

        string[] Read(string text) => (exceptLocks ? text[..text.IndexOf("-- locks", StringComparison.Ordinal)] + text[text.IndexOf("-- maps", StringComparison.Ordinal)..] : text).Split('\n');
    }
}
