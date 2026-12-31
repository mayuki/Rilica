using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What a program finds in several file systems that are one to it (<see cref="OverlayFileSystem"/>), and what is kept of what it changes.</summary>
/// <remarks>
/// <c>OverlayCalls.c</c> makes the lower layers and then uses all as one. <c>OverlayCalls.txt</c> is what it tells as a program of Linux, on
/// <c>overlayfs</c>: with <c>prepare 1</c> and <c>prepare 2</c> in two directories, of which the second covers the first, and then
/// <c>files</c>, <c>names</c> and <c>again</c> in the overlay, which is mounted anew for each.
/// </remarks>
public sealed class OverlayTests(OverlayTests.CallsProgram calls) : IClassFixture<OverlayTests.CallsProgram>
{
    public sealed class CallsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = MountedFileTests.Build("OverlayCalls.c");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private async Task<string> RunAsync(ProgramFileSystem files, params string[] arguments)
    {
        using var output = new MemoryStream();
        var options = new ProgramOptions { Arguments = ["/work", .. arguments], StandardOutput = output, Mounts = { ["/work"] = files } };
        Assert.Equal(0, await calls.Program.RunAsync(options, Cancellation));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private async Task AssertAnswersAsync(Func<string, ProgramFileSystem> make)
    {
        var (first, second, upper) = (make("first"), make("second"), make("upper"));
        await RunAsync(first, "prepare", "1");
        await RunAsync(second, "prepare", "2");
        string[] before = [.. Contents(first), .. Contents(second)];

        // (what is kept in the upper one is all that is needed to go on)
        var answers = new StringBuilder();
        foreach (string part in (string[])["files", "names", "again"])
        {
            answers.Append(await RunAsync(new OverlayFileSystem(upper, second, first), part));
        }

        string[] expected = MountedFileTests.ReadResource("OverlayCalls.txt").Split('\n'), actual = answers.ToString().Split('\n');
        string[] different = [.. expected.Zip(actual).Where(static pair => pair.First != pair.Second).Select(static pair => $"{pair.First}, but not: {pair.Second}")];
        Assert.True(different.Length == 0, string.Join('\n', different));
        Assert.Equal(expected.Length, actual.Length);
        string[] after = [.. Contents(first), .. Contents(second)];
        Assert.Equal(before, after);
    }

    private static IEnumerable<string> Contents(ProgramFileSystem files) =>
        files.EnumerateFiles(recursive: true).Select(path => $"{path}: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(files.ReadAllBytes(path)))}");

    private static string TextOf(ProgramFileSystem files, string path) => Encoding.UTF8.GetString(files.ReadAllBytes(path));

    [Fact]
    public Task AnswersAsThatOfLinux() => AssertAnswersAsync(static _ => new MemoryFileSystem());

    [Fact]
    public async Task AnswersAsThatOfLinuxOnDirectories()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems do not answer all of the calls as Linux does.");
        var directory = Directory.CreateTempSubdirectory("rilica-overlay-");
        try
        {
            await AssertAnswersAsync(name => new DirectoryFileSystem(directory.CreateSubdirectory(name).FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepsWhatIsChangedInTheUpperLayer(bool onDirectories)
    {
        using var directory = new TemporaryDirectory();
        var (upper, lower) = (Make("upper"), Make("lower"));
        lower.CreateDirectory("/etc/deep");
        lower.WriteAllBytes("/etc/kept", "kept"u8);
        lower.WriteAllBytes("/etc/changed", "before"u8);
        lower.WriteAllBytes("/etc/gone", "gone"u8);
        lower.WriteAllBytes("/etc/deep/file", "deep"u8);
        var overlay = new OverlayFileSystem(upper, lower);
        overlay.WriteAllBytes("/etc/changed", "after"u8);
        overlay.WriteAllBytes("/new", "new"u8);
        overlay.Delete("/etc/gone");
        overlay.Delete("/etc/deep/file");
        overlay.Delete("/etc/deep");

        Assert.Equal(["/etc/changed", "/etc/kept", "/new"], overlay.EnumerateFiles(recursive: true));
        Assert.Equal(["after", "kept", "new"], overlay.EnumerateFiles(recursive: true).Select(path => TextOf(overlay, path)));
        Assert.False(overlay.DirectoryExists("/etc/deep"));
        Assert.Throws<FileNotFoundException>(() => overlay.OpenRead("/etc/gone"));
        Assert.Equal(["/etc/.wh.deep", "/etc/.wh.gone", "/etc/changed", "/new"], upper.EnumerateFiles(recursive: true));
        Assert.Equal("before", TextOf(lower, "/etc/changed"));

        // One that begins with these changes is the same, and what the application then does to a layer is seen
        var again = new OverlayFileSystem(upper, lower);
        Assert.Equal(["/etc/changed", "/etc/kept", "/new"], again.EnumerateFiles(recursive: true));
        lower.CreateDirectory("/etc/later");
        lower.WriteAllBytes("/etc/later/file", "later"u8);
        lower.Delete("/etc/kept");
        Assert.Equal(["/etc/changed", "/etc/later/file", "/new"], again.EnumerateFiles(recursive: true));

        ProgramFileSystem Make(string name) =>
            onDirectories ? new DirectoryFileSystem(Directory.CreateDirectory(Path.Join(directory.FullName, name)).FullName) : new MemoryFileSystem();
    }

    /// <summary>What <c>OverlayCalls.c</c> does with modes and the like is not the same on directories of every system. This is.</summary>
    [Fact]
    public async Task ChangesFilesOfDirectoriesOnEverySystem()
    {
        const string Source = """
            #include <dirent.h>
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/mman.h>
            #include <sys/stat.h>
            #include <unistd.h>

            #define T(call) (errno = 0, printf("%s = %ld%s%s\n", #call, (long)(call), errno ? " " : "", errno ? strerror(errno) : ""))

            static ino_t number(const char *path)
            {
                struct stat s;
                return stat(path, &s) ? 0 : s.st_ino;
            }

            int main(void)
            {
                char b[100] = "";
                chdir("/work");
                ino_t before = number("file");
                int r = open("file", O_RDONLY), w = open("file", O_WRONLY | O_APPEND);
                T(write(w, "above", 5)); T(read(r, b, 99)); puts(b); T(number("file") == before);
                T(rename("file", "tree/renamed")); T(number("tree/renamed") == before); T(open("file", O_RDONLY)); T(close(w)); T(close(r));
                r = open("gone", O_RDONLY); T(unlink("gone")); T(read(r, b, 4)); T(close(r)); T(access("gone", F_OK));
                T(rename("tree", "moved")); T(unlink("full/x")); T(rmdir("full")); T(mkdir("full", 0755)); T(rename("full", "own")); T(access("own/x", F_OK));
                r = open("read", O_RDONLY); char *pages = mmap(0, 4, PROT_READ, MAP_PRIVATE, r, 0); T(pages == MAP_FAILED ? -1 : pages[0]); T(munmap(pages, 4)); T(close(r));
                struct dirent **names;
                int n = scandir(".", &names, NULL, alphasort);
                for (int i = 0; i < n; i++) puts(names[i]->d_name);
                return 0;
            }
            """;
        const string Expected = """
            write(w, "above", 5) = 5
            read(r, b, 99) = 10
            belowabove
            number("file") == before = 1
            rename("file", "tree/renamed") = 0
            number("tree/renamed") == before = 1
            open("file", O_RDONLY) = -1 No such file or directory
            close(w) = 0
            close(r) = 0
            unlink("gone") = 0
            read(r, b, 4) = 4
            close(r) = 0
            access("gone", F_OK) = -1 No such file or directory
            rename("tree", "moved") = -1 Cross-device link
            unlink("full/x") = 0
            rmdir("full") = 0
            mkdir("full", 0755) = 0
            rename("full", "own") = 0
            access("own/x", F_OK) = -1 No such file or directory
            pages == MAP_FAILED ? -1 : pages[0] = 114
            munmap(pages, 4) = 0
            close(r) = 0
            .
            ..
            own
            read
            tree

            """;
        using var directory = new TemporaryDirectory();
        var (upper, lower) = (Directory.CreateDirectory(Path.Join(directory.FullName, "upper")), Directory.CreateDirectory(Path.Join(directory.FullName, "lower")));
        foreach (string path in (string[])["file", "gone", "read", "tree/leaf", "full/x"])
        {
            string file = Path.Join(lower.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, path is "file" ? "below" : path);
        }

        using var program = LinuxProgram.BuildHosted(Source, "-w", "-D_GNU_SOURCE");
        using var output = new MemoryStream();
        var files = new OverlayFileSystem(new DirectoryFileSystem(upper.FullName), new DirectoryFileSystem(lower.FullName));
        Assert.Equal(0, await LinuxProgram.HostedIn(program).RunAsync(new ProgramOptions { StandardOutput = output, Mounts = { ["/work"] = files } }, Cancellation));
        Assert.Equal(Expected, Encoding.UTF8.GetString(output.ToArray()), ignoreLineEndingDifferences: true);

        string[] kept = [.. upper.EnumerateFiles("*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(upper.FullName, file.FullName).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        Assert.Equal<string>([".wh.file", ".wh.full", ".wh.gone", "tree/renamed"], kept);
        Assert.Equal("belowabove", File.ReadAllText(Path.Join(upper.FullName, "tree/renamed")));
        Assert.Equal("below", File.ReadAllText(Path.Join(lower.FullName, "file")));
    }

    [Fact]
    public void HasNoNamesOfMarks()
    {
        var (upper, lower, lowest) = (new MemoryFileSystem(), new MemoryFileSystem(), new MemoryFileSystem());
        foreach (var layer in (ReadOnlySpan<MemoryFileSystem>)[lower, lowest])
        {
            layer.CreateDirectory("/all");
            layer.CreateDirectory("/some");
        }

        // A layer of a container image that is not the last has marks as well
        lowest.WriteAllBytes("/all/hidden", "hidden"u8);
        lowest.WriteAllBytes("/some/hidden", "hidden"u8);
        lowest.WriteAllBytes("/some/shown", "shown"u8);
        lower.WriteAllBytes("/all/.wh..wh..opq", []);
        lower.WriteAllBytes("/all/own", "own"u8);
        lower.WriteAllBytes("/some/.wh.hidden", []);
        var overlay = new OverlayFileSystem(upper, lower, lowest);
        Assert.Equal(["/all/own", "/some/shown"], overlay.EnumerateFiles(recursive: true));
        Assert.False(overlay.FileExists("/some/hidden") || overlay.FileExists("/some/.wh.hidden") || overlay.FileExists("/all/hidden"));
        Assert.Throws<UnauthorizedAccessException>(() => overlay.WriteAllBytes("/some/.wh.shown", []));
        Assert.Throws<UnauthorizedAccessException>(() => overlay.CreateDirectory("/.wh.new"));
        overlay.WriteAllBytes("/some/hidden", "again"u8);
        Assert.Equal("again", TextOf(overlay, "/some/hidden"));
        Assert.False(upper.DirectoryExists("/all"));
    }

    [Fact]
    public void ChangesNothingWithoutAnUpperLayerThatMayBe()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Join(directory.FullName, "above"), "above");
        var lower = new MemoryFileSystem();
        lower.WriteAllBytes("/below", "below"u8);
        var overlay = new OverlayFileSystem(new DirectoryFileSystem(directory.FullName, isReadOnly: true), lower);
        Assert.Equal(["/above", "/below"], overlay.EnumerateFiles());
        Assert.Throws<UnauthorizedAccessException>(() => overlay.WriteAllBytes("/below", []));
        Assert.Throws<UnauthorizedAccessException>(() => overlay.WriteAllBytes("/new", []));
        Assert.Throws<UnauthorizedAccessException>(() => overlay.Delete("/below"));
        Assert.Throws<UnauthorizedAccessException>(() => overlay.CreateDirectory("/new"));
        Assert.Equal("below", TextOf(overlay, "/below"));
    }

    [Fact]
    public void HasEachLayerOnce()
    {
        var (upper, lower) = (new MemoryFileSystem(), new MemoryFileSystem());
        Assert.Throws<ArgumentException>(() => new OverlayFileSystem(upper, lower, upper));
        Assert.Throws<ArgumentException>(() => new OverlayFileSystem(new OverlayFileSystem(upper, lower)));
        Assert.Throws<ArgumentNullException>(() => new OverlayFileSystem(upper, null!, lower));
        lower.WriteAllBytes("/file", "text"u8);
        Assert.Equal("text", TextOf(new OverlayFileSystem(new MemoryFileSystem(), new OverlayFileSystem(upper, lower)), "/file"));
    }

    [Fact]
    public void KeepsNamesThatDifferInTheirLettersApart()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Join(directory.FullName, "Name"), "as it is written");
        var overlay = new OverlayFileSystem(new MemoryFileSystem(), new DirectoryFileSystem(directory.FullName));
        Assert.False(overlay.FileExists("/name"));
        overlay.WriteAllBytes("/name", "another"u8);
        Assert.Equal(["/Name", "/name"], overlay.EnumerateFiles());
        Assert.Equal("as it is written", TextOf(overlay, "/Name"));
        overlay.Delete("/Name");
        Assert.Equal(["/name"], overlay.EnumerateFiles());
    }

    [Fact]
    public void LosesNoFileToOneInOtherLetters()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Join(directory.FullName, "Name"), "above");
        Assert.SkipUnless(File.Exists(Path.Join(directory.FullName, "name")), "The file system has both names.");
        var lower = new MemoryFileSystem();
        lower.WriteAllBytes("/name", "below"u8);
        var overlay = new OverlayFileSystem(new DirectoryFileSystem(directory.FullName), lower);
        Assert.Equal(["/Name", "/name"], overlay.EnumerateFiles());
        Assert.Throws<IOException>(() => overlay.Open("/name", FileMode.Open, FileAccess.ReadWrite));
        Assert.Equal("above", TextOf(overlay, "/Name"));
        Assert.Equal("below", TextOf(overlay, "/name"));

        // (nor is one there again after its end, where there is no room for the mark that says so)
        lower.WriteAllBytes("/Gone", "one"u8);
        lower.WriteAllBytes("/gone", "another"u8);
        overlay.Delete("/Gone");
        Assert.Throws<IOException>(() => overlay.Delete("/gone"));
        Assert.Equal(["/Name", "/gone", "/name"], overlay.EnumerateFiles());
        Assert.Equal(["/Name", "/gone", "/name"], new OverlayFileSystem(new DirectoryFileSystem(directory.FullName), lower).EnumerateFiles());

        // (nor does one that gets a name take the place of another than the one that has the name)
        overlay.WriteAllBytes("/source", "third"u8);
        overlay.CreateDirectory("/one");
        overlay.WriteAllBytes("/one/NAME", "fourth"u8);
        Assert.Equal(-(long)LinuxErrno.Exists, overlay.Rename(["source"], ["name"], replaces: true));
        Assert.Equal(-(long)LinuxErrno.Exists, overlay.Rename(["one", "NAME"], ["name"], replaces: true));
        Assert.Equal(-(long)LinuxErrno.Exists, overlay.Rename(["one", "NAME"], ["NAME"], replaces: true));
        Assert.Equal(["/Name", "/gone", "/name", "/one/NAME", "/source"], overlay.EnumerateFiles(recursive: true));
        Assert.Equal("above", TextOf(overlay, "/Name"));

        // (it is no other where only its letters are changed)
        Assert.Equal(0, overlay.Rename(["Name"], ["name"], replaces: true));
        Assert.Equal(["/gone", "/name", "/source"], overlay.EnumerateFiles());
        Assert.Equal("above", TextOf(overlay, "/name"));
    }

    [Fact]
    public void HasADirectoryStillThatAnotherFailsToReplace()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Nothing here is refused to the user.");
        using var directory = new TemporaryDirectory();
        var (upper, lower) = (new DirectoryFileSystem(directory.FullName), new MemoryFileSystem());
        lower.CreateDirectory("/parent/there");
        var overlay = new OverlayFileSystem(upper, lower);
        overlay.CreateDirectory("/source");
        Assert.Equal(0, overlay.SetMode(["source"], 0x16d));
        Assert.Equal(-(long)LinuxErrno.Access, overlay.Rename(["source"], ["parent", "there"], replaces: true));
        Assert.True(overlay.DirectoryExists("/parent/there"));
        Assert.True(new OverlayFileSystem(upper, lower).DirectoryExists("/parent/there"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangesFilesInDirectoriesThatNobodyMayAddTo(bool onDirectories)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Directories have no rights here.");
        using var directory = new TemporaryDirectory();
        ProgramFileSystem upper = onDirectories ? new DirectoryFileSystem(directory.FullName) : new MemoryFileSystem();
        var lower = new MemoryFileSystem();
        lower.CreateDirectory("/shut/open");
        lower.WriteAllBytes("/shut/file", "a"u8);
        lower.WriteAllBytes("/shut/open/file", "b"u8);
        foreach (string[] names in (string[][])[["shut"], ["shut", "file"], ["shut", "open"], ["shut", "open", "file"]])
        {
            Assert.Equal(0, lower.SetOwner(names, HostKernel.GetUser().User, HostKernel.GetUser().Group));
        }

        Assert.Equal(0, lower.SetMode(["shut"], 0x16d));
        var overlay = new OverlayFileSystem(upper, lower);
        overlay.WriteAllBytes("/shut/file", "changed"u8);
        overlay.WriteAllBytes("/shut/open/new", "c"u8);
        Assert.Equal("changed", TextOf(overlay, "/shut/file"));
        Assert.Equal(["/shut/file", "/shut/open/file", "/shut/open/new"], overlay.EnumerateFiles(recursive: true));
        foreach (var files in (ProgramFileSystem[])[overlay, upper])
        {
            Assert.Equal(0, files.GetStatus(["shut"], out var status));
            Assert.Equal(0x16du, status.Mode & 0xfffu);
        }

        // (so that the directory can be removed)
        Assert.Equal(0, upper.SetMode(["shut"], 0x1ed));
    }

    [Fact]
    public void TellsTheFilesOfOverlaysInItApart()
    {
        var layers = Enumerable.Range(0, 5).Select(static _ => new MemoryFileSystem()).ToArray();
        for (int i = 0; i < layers.Length; i++)
        {
            layers[i].WriteAllBytes($"/{i}", "a"u8);
        }

        var inner = new OverlayFileSystem(layers[1], layers[2], layers[3]);
        var overlay = new OverlayFileSystem(layers[0], new OverlayFileSystem(new MemoryFileSystem(), layers[4]), inner);
        var numbers = overlay.EnumerateFiles().Select(path =>
        {
            Assert.Equal(0, overlay.GetStatus([path[1..]], out var status));
            return status.Number;
        });
        Assert.Equal(layers.Length, numbers.Distinct().Count());
    }

    /// <summary>The name of a mark is longer than that of the file.</summary>
    [Fact]
    public void KeepsAFileOfALowerLayerWhoseNameLeavesNoRoomForAMark()
    {
        var (upper, lower) = (new MemoryFileSystem(), new MemoryFileSystem());
        string most = new('a', 251), longer = new('b', 252);
        lower.WriteAllBytes($"/{most}", "a"u8);
        lower.WriteAllBytes($"/{longer}", "b"u8);
        var overlay = new OverlayFileSystem(upper, lower);
        Assert.Equal(0, overlay.Remove([most], isDirectory: false));
        Assert.Equal(-(long)LinuxErrno.NameTooLong, overlay.Remove([longer], isDirectory: false));
        Assert.Equal(-(long)LinuxErrno.NameTooLong, overlay.Rename([longer], ["c"], replaces: true));
        Assert.Equal([$"/{longer}"], overlay.EnumerateFiles());
        Assert.Equal("b", TextOf(overlay, $"/{longer}"));
    }

    [Fact]
    public void AFileThatIsOpenedAgainIsNoOther()
    {
        using var directory = new TemporaryDirectory();
        var files = new DirectoryFileSystem(directory.FullName);
        files.WriteAllBytes("/file", "first"u8);
        Assert.Equal(0, files.Open(["file"], FileMode.Open, FileAccess.Read, 0, out var file));
        using (file)
        {
            Assert.Equal(0, file!.OpenAgain(FileAccess.ReadWrite, out var same));
            same!.Dispose();
            Assert.Equal(0, files.Rename(["file"], ["moved"], replaces: true));
            files.WriteAllBytes("/file", "second"u8);
            long result = file.OpenAgain(FileAccess.ReadWrite, out var again);
            using (again)
            {
                Assert.Equal(OperatingSystem.IsLinux() ? 0 : -(long)LinuxErrno.NoEntry, result);
                Assert.Equal(OperatingSystem.IsLinux() ? 5 : null, again?.GetLength());
            }
        }
    }

    [Fact]
    public async Task ChangesNoLowerLayerByThePathOfADescriptor()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems have no paths of descriptors that open a file anew.");
        const string Source = """
            #include <fcntl.h>
            #include <stdio.h>
            #include <unistd.h>

            int main(void)
            {
                char path[40], b[10];
                int r = open("/work/file", O_RDONLY), t;
                sprintf(path, "/proc/self/fd/%d", r);
                t = open(path, O_RDONLY | O_TRUNC);
                printf("%d %d %d\n", t >= 0, (int)read(r, b, 10), (int)write(t, "x", 1));
                return 0;
            }
            """;
        using var program = LinuxProgram.BuildHosted(Source, "-w", "-D_GNU_SOURCE");
        using var output = new MemoryStream();
        var (upper, lower) = (new MemoryFileSystem(), new MemoryFileSystem());
        lower.WriteAllBytes("/file", "below"u8);
        var options = new ProgramOptions { StandardOutput = output, Mounts = { ["/work"] = new OverlayFileSystem(upper, lower) } };
        Assert.Equal(0, await LinuxProgram.HostedIn(program).RunAsync(options, Cancellation));
        Assert.Equal("1 0 -1\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal("", TextOf(upper, "/file"));
        Assert.Equal("below", TextOf(lower, "/file"));
    }

    [Fact]
    public async Task SeveralThreadsChangeOneFile()
    {
        const int Threads = 4, Files = 50;
        using var directory = new TemporaryDirectory();
        for (int i = 0; i < Files; i++)
        {
            File.WriteAllText(Path.Join(directory.FullName, $"{i}"), "a");
        }

        var overlay = new OverlayFileSystem(new MemoryFileSystem(), new DirectoryFileSystem(directory.FullName));
        await Task.WhenAll(Enumerable.Range(0, Threads).Select(thread => Task.Run(() =>
        {
            for (int i = 0; i < Files; i++)
            {
                using var reads = overlay.OpenRead($"/{i}");
                using (var file = overlay.Open($"/{i}", FileMode.Append))
                {
                    file.Write("b"u8);
                }

                Assert.InRange(reads.Length, 2, Threads + 1);
                Assert.Equal((byte)'a', reads.ReadByte());
                Assert.Equal((byte)'b', reads.ReadByte());
            }
        }, Cancellation)));
        Assert.All(overlay.EnumerateFiles(), path => Assert.Equal("abbbb", TextOf(overlay, path)));
        Assert.Equal("a", File.ReadAllText(Path.Join(directory.FullName, "0")));
    }

    /// <summary>A directory of the system's for a test, which is gone after it.</summary>
    private sealed class TemporaryDirectory : IDisposable
    {
        public string FullName { get; } = Directory.CreateTempSubdirectory("rilica-overlay-").FullName;

        public void Dispose() => Directory.Delete(FullName, recursive: true);
    }
}
