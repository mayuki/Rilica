using System.Text;
using System.Text.RegularExpressions;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What the calls on files answer in the file systems that an application gives a program (<see cref="ProgramOptions.Mounts"/>).</summary>
/// <remarks>
/// <c>FileCalls.c</c> tells of each of some 400 calls what it has answered. <c>FileCalls.txt</c> is what it tells as a program of Linux, on
/// <c>tmpfs</c> (<c>gcc -w FileCalls.c</c>, run with the path of an empty directory).
/// </remarks>
public sealed partial class MountedFileTests(MountedFileTests.CallsProgram calls) : IClassFixture<MountedFileTests.CallsProgram>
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

    private Task<string> RunAsync(string directory, params (string Path, ProgramFileSystem Files)[] mounts) => RunAsync([directory], mounts);

    private async Task<string> RunAsync(string[] arguments, params (string Path, ProgramFileSystem Files)[] mounts)
    {
        using var output = new MemoryStream();
        var options = new ProgramOptions { Arguments = arguments, StandardOutput = output };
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
            AssertAnswers(await RunAsync("/work", ("/work", new DirectoryFileSystem(directory))), except: ["locks"]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FilesOfTheApplicationsOwnAnswer()
    {
        // (they have no links, and no mappings that write to them: after these the program cannot go on)
        string[] parts = ["links", "maps"];
        AssertAnswers(await RunAsync(["/work", .. parts], ("/work", new StoredFileSystem())), parts, """
            d: 40755 2 links, size 0, but not: d: 40755 1 links, size 0
            e: 40700 2 links, size 0, but not: e: 40700 1 links, size 0
            d/.: 40755 2 links, size 0, but not: d/.: 40755 1 links, size 0
            d/..: 40755 4 links, size 0, but not: d/..: 40755 1 links, size 0
            fallocate(f, FALLOC_FL_KEEP_SIZE, 0, 100) = 0, but not: fallocate(f, FALLOC_FL_KEEP_SIZE, 0, 100): EOPNOTSUPP
            fallocate(f, FALLOC_FL_PUNCH_HOLE | FALLOC_FL_KEEP_SIZE, 1, 2) = 0, but not: fallocate(f, FALLOC_FL_PUNCH_HOLE | FALLOC_FL_KEEP_SIZE, 1, 2): EOPNOTSUPP
            b[1] = 0, but not: b[1] = 98
            b[2] = 0, but not: b[2] = 99
            pwrite(f, "end", 3, 3000000000) = 3, but not: pwrite(f, "end", 3, 3000000000): EFBIG
            big: 100644 1 links, size 3000000003, but not: big: 100644 1 links, size 270000
            pread(f, back, 5, 2999999998) = 5, but not: pread(f, back, 5, 2999999998) = 0
            memcmp(back, "\0\0end", 5) = 0, but not: memcmp(back, "\0\0end", 5) = 1
            d: 40750 2 links, size 0, but not: d: 40750 1 links, size 0
            d: 41777 2 links, size 0, but not: d: 41777 1 links, size 0
            s.st_atim.tv_sec = 1000, but not: s.st_atim.tv_sec = 2000
            s.st_atim.tv_nsec = 5, but not: s.st_atim.tv_nsec = 0
            s.st_mtim.tv_nsec = 7, but not: s.st_mtim.tv_nsec = 0
            s.st_ctim.tv_sec > 100000 = 1, but not: s.st_ctim.tv_sec > 100000 = 0
            s.st_atim.tv_sec = 1000, but not: s.st_atim.tv_sec = (now)
            symlink("f", "l") = 0, but not: symlink("f", "l"): EPERM
            fchmodat(AT_FDCWD, "l", 0644, 0) = 0, but not: fchmodat(AT_FDCWD, "l", 0644, 0): ENOENT
            l: 120777 1 links, size 1, but not: l: ENOENT
            f: 100644 1 links, size 1, but not: f: 100600 1 links, size 1
            utimensat(AT_FDCWD, "l", old, AT_SYMLINK_NOFOLLOW) = 0, but not: utimensat(AT_FDCWD, "l", old, AT_SYMLINK_NOFOLLOW): ENOENT
            lstat("l", &s) = 0, but not: lstat("l", &s): ENOENT
            s.st_mtim.tv_sec = 6, but not: s.st_mtim.tv_sec = (now)
            lchown("l", geteuid(), -1) = 0, but not: lchown("l", geteuid(), -1): ENOENT
            access("l", F_OK) = 0, but not: access("l", F_OK): ENOENT
            s.st_mtim.tv_sec > 100000 = 1, but not: s.st_mtim.tv_sec > 100000 = 0
            s.st_mtim.tv_sec > 100000 = 1, but not: s.st_mtim.tv_sec > 100000 = 0
            """);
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

    [GeneratedRegex(@"\b\d{10}$", RegexOptions.Multiline)]
    private static partial Regex TimeOfNow { get; }

    /// <summary>Compares line by line, so that a failure names the call.</summary>
    /// <param name="except">The names of parts that are not compared.</param>
    /// <param name="differences">What is to be different from Linux, as a failure tells it.</param>
    private static void AssertAnswers(string answers, string[]? except = null, string differences = "")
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
        string different = string.Join('\n', expected.Zip(actual).Where(static pair => pair.First != pair.Second).Select(static pair => $"{pair.First}, but not: {pair.Second}"));
        different = TimeOfNow.Replace(different, "(now)");
        Assert.True(different == differences.ReplaceLineEndings("\n"), different);
        Assert.Equal(expected.Length, actual.Length);

        string[] Read(string text) => [.. text.Split("-- ").Where(part => except?.Any(name => part.StartsWith(name + "\n", StringComparison.Ordinal)) != true).SelectMany(static part => part.Split('\n'))];
    }
}
