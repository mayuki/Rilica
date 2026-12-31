using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Files that an application makes by code of its own (<see cref="CustomFileSystem"/>). Most calls on them are compared with Linux by <see cref="MountedFileTests"/>.</summary>
public sealed class CustomFileSystemTests(CustomFileSystemTests.CallsProgram calls) : IClassFixture<CustomFileSystemTests.CallsProgram>
{
    /// <summary>A program that makes one call for each of its arguments, and writes the argument with what the call has answered.</summary>
    public sealed class CallsProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            MountedFileTests.ReadResource("FileCalls.h") +
            """

            #include <pthread.h>
            #include <spawn.h>
            #include <sys/wait.h>

            #define CHECK(condition) do { if (!(condition)) { fprintf(stderr, "line %d: %s (%m)\n", __LINE__, #condition); exit(99); } } while (0)

            extern char **environ;
            static int files[128];

            static int flags_of(const char *letters)
            {
                int flags = strchr(letters, 'b') ? O_RDWR : strchr(letters, 'w') ? O_WRONLY : O_RDONLY;
                return flags | (strchr(letters, 'c') ? O_CREAT : 0) | (strchr(letters, 't') ? O_TRUNC : 0) | (strchr(letters, 'x') ? O_EXCL : 0) | (strchr(letters, 'a') ? O_APPEND : 0);
            }

            static volatile int is_over;

            static void *put_over(void *both)
            {
                is_over = dup2(((int *)both)[1], ((int *)both)[0]) < 0 ? -1 : 1;
                return NULL;
            }

            int main(int count, char **words)
            {
                for (int i = 1; i < count; i++)
                {
                    char line[600], text[600] = "", *w[6] = { "", "", "", "", "", "" };
                    struct stat s;
                    int n = 0;
                    strcpy(line, words[i]);
                    for (char *word = strtok(line, " "); word; word = strtok(NULL, " ")) w[n++] = word;
                    char *what = w[0], letter = w[1][0] & 127;
                    int f = files[letter];
                    long x = atol(w[2]), y = atol(w[3]), result = 0;
                    errno = 0;
                    if (!strcmp(what, "go")) result = chdir(w[1]);
                    else if (!strcmp(what, "open")) { files[letter] = open(w[2], flags_of(w[3]), 0640); result = files[letter] < 0 ? -1 : 0; }
                    else if (!strcmp(what, "close")) result = close(f);
                    else if (!strcmp(what, "read")) result = read(f, text, x);
                    else if (!strcmp(what, "pread")) result = pread(f, text, x, y);
                    else if (!strcmp(what, "write")) result = write(f, w[2], strlen(w[2]));
                    else if (!strcmp(what, "pwrite")) result = pwrite(f, w[2], strlen(w[2]), y);
                    else if (!strcmp(what, "seek")) result = lseek(f, x, SEEK_SET);
                    else if (!strcmp(what, "end")) result = lseek(f, 0, SEEK_END);
                    else if (!strcmp(what, "cut")) result = ftruncate(f, x);
                    else if (!strcmp(what, "sync")) result = fsync(f);
                    else if (!strcmp(what, "over")) result = dup2(files[(int)w[2][0]], f) < 0 ? -1 : 0;
                    else if (!strcmp(what, "during"))
                    {
                        /* reads one file for as long as another thread puts a file in the place of another */
                        pthread_t thread;
                        int both[] = { f, files[(int)w[2][0]] };
                        is_over = 0;
                        CHECK(!pthread_create(&thread, NULL, put_over, both));
                        do CHECK(pread(files[(int)w[3][0]], text, 1, 0) == 1); while (!is_over);
                        CHECK(!pthread_join(thread, NULL));
                        *text = 0, result = is_over;
                    }
                    else if (!strcmp(what, "start"))
                    {
                        /* a program of the system's, for which the file is opened, and closed before it begins */
                        pid_t child;
                        posix_spawn_file_actions_t actions;
                        posix_spawn_file_actions_init(&actions);
                        for (int k = 0; k < 2; k++) posix_spawn_file_actions_addopen(&actions, 50 + k, w[1], O_RDONLY, 0), posix_spawn_file_actions_addclose(&actions, 50 + k);
                        result = (errno = posix_spawnp(&child, "true", &actions, NULL, (char *[]){ "true", NULL }, environ)) ? -1 : 0;
                        if (!result) CHECK(waitpid(child, &n, 0) == child && (result = n) >= 0);
                    }
                    else if (!strcmp(what, "map") || !strcmp(what, "share") || !strcmp(what, "look"))
                    {
                        CHECK(!fstat(f, &s));
                        char *map = mmap(NULL, s.st_size, what[0] == 's' ? PROT_READ | PROT_WRITE : PROT_READ, what[0] == 'm' ? MAP_PRIVATE : MAP_SHARED, f, 0);
                        if (map == MAP_FAILED) result = -1;
                        else memcpy(text, map, s.st_size < 599 ? s.st_size : 599);
                    }
                    else if (!strcmp(what, "stat") || !strcmp(what, "lstat") || !strcmp(what, "fstat"))
                    {
                        result = what[0] == 'f' ? fstat(f, &s) : what[0] == 'l' ? lstat(w[1], &s) : stat(w[1], &s);
                        sprintf(text, "%o links %ld size %ld time %ld", s.st_mode, (long)s.st_nlink, (long)s.st_size, (long)s.st_mtim.tv_sec);
                    }
                    else if (!strcmp(what, "same")) { struct stat o; CHECK(!fstat(f, &s)); result = stat(w[2], &o) ? -1 : s.st_ino == o.st_ino && s.st_dev == o.st_dev; }
                    else if (!strcmp(what, "list"))
                    {
                        struct dirent **names;
                        result = scandir(w[1], &names, NULL, NULL);
                        for (int k = 0; k < result; k++) sprintf(text + strlen(text), "%s%s", k ? " " : "", names[k]->d_name);
                    }
                    else if (!strcmp(what, "link")) result = readlink(w[1], text, 599);
                    else if (!strcmp(what, "mkdir")) result = mkdir(w[1], 0750);
                    else if (!strcmp(what, "rmdir")) result = rmdir(w[1]);
                    else if (!strcmp(what, "unlink")) result = unlink(w[1]);
                    else if (!strcmp(what, "move")) result = rename(w[1], w[2]);
                    else if (!strcmp(what, "chmod")) result = chmod(w[1], strtol(w[2], NULL, 8));
                    else if (!strcmp(what, "touch")) { struct timespec t[2] = { { x, 0 }, { x, 0 } }; result = utimensat(AT_FDCWD, w[1], t, 0); }
                    else if (!strcmp(what, "cat"))
                    {
                        /* a program of the system's, which has the file as its own standard input */
                        int ends[2];
                        pid_t child;
                        CHECK(!pipe2(ends, O_CLOEXEC));
                        posix_spawn_file_actions_t actions;
                        posix_spawn_file_actions_init(&actions);
                        posix_spawn_file_actions_adddup2(&actions, f, 0);
                        posix_spawn_file_actions_adddup2(&actions, ends[1], 1);

                        /* (some cat take a standard input that is closed for an empty one, and the shell does not) */
                        errno = posix_spawnp(&child, "sh", &actions, NULL, (char *[]){ "sh", "-c", "cat 3<&0 || exit 1", NULL }, environ);
                        result = errno ? -1 : 0;
                        close(ends[1]);

                        /* (a byte of 0 is shown as a point, which else would be the end of the text) */
                        for (char *at = text; !result && (n = read(ends[0], at, 100)) > 0;) for (; n; n--, at++) if (!*at) *at = '.';
                        if (!result) CHECK(waitpid(child, &n, 0) == child && (result = n) >= 0);
                        close(ends[0]);
                    }
                    else return 77;

                    printf("%s: ", words[i]);
                    if (result == -1) puts(error()); else if (*text) puts(text); else printf("%ld\n", result);
                    fflush(stdout);
                }

                return 0;
            }
            """,
            "-w", "-D_GNU_SOURCE");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    /// <summary>What each method answers is a function that a test sets.</summary>
    private sealed class FakeFileSystem(bool isReadOnly = true) : CustomFileSystem(isReadOnly)
    {
        public Func<string, ProgramFileInfo?> Info { get; init; } = static path => path is "/file" or "/other" ? new() { Length = 10 } : null;
        public Func<string, IEnumerable<string>> Names { get; init; } = static _ => ["file", "other"];
        public Func<string, FileAccess, Stream> Opens { get; init; } = static (_, _) => new MemoryStream("0123456789"u8.ToArray());

        protected override ProgramFileInfo? GetInfo(string path) => Info(path);
        protected override IEnumerable<string> GetNames(string path) => Names(path);
        protected override Stream OpenFile(string path, FileAccess access) => Opens(path, access);
    }

    /// <summary>A stream whose methods a test may have throw.</summary>
    private sealed class FakeStream(bool canSeek = true) : MemoryStream("0123456789"u8.ToArray())
    {
        public Action? OnRead { get; init; }
        public Action? OnWrite { get; init; }
        public Action? OnClose { get; init; }

        public override bool CanSeek => canSeek;
        public override long Length => canSeek ? base.Length : throw new NotSupportedException();

        public override long Position
        {
            get => canSeek ? base.Position : throw new NotSupportedException();
            set => base.Position = canSeek ? value : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            OnRead?.Invoke();

            // (a stream may give less than it is asked for before its end)
            return base.Read(buffer, offset, Math.Min(count, 3));
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            OnWrite?.Invoke();
            base.Write(buffer, offset, count);
        }

        protected override void Dispose(bool disposing) => OnClose?.Invoke();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static string TextOf(ProgramFileSystem files, string path) => Encoding.UTF8.GetString(files.ReadAllBytes(path));

    /// <summary>Has the program make calls, each given as what it is and what it is to answer.</summary>
    private Task AssertAnswersAsync(ProgramFileSystem files, params string[] lines) => AssertAnswersAsync(files, null, lines);

    private async Task AssertAnswersAsync(ProgramFileSystem files, Action<string>? log, params string[] lines)
    {
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        var options = new ProgramOptions
        {
            Arguments = [.. lines.Select(static line => line[..line.IndexOf(": ", StringComparison.Ordinal)])],
            StandardOutput = output,
            StandardError = error,
            Mounts = { ["/data"] = files },
            WorkingDirectory = "/data",
            StartsProcesses = true,
            Log = log,
        };
        int exitCode = await calls.Program.RunAsync(options, Cancellation);
        Assert.Equal("", Encoding.UTF8.GetString(error.ToArray()));
        Assert.Equal(string.Join('\n', lines), Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\n'));
        Assert.Equal(0, exitCode);
    }

    private static string MakeArchive(TemporaryDirectory directory)
    {
        string path = Path.Join(directory.FullName, "archive.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Add("text", "0123456789", 1000);
        Add("deep/er/one", "one", 2000);
        Add("deep/two", new string('2', 100_000), 2000);
        Add("empty/", "", 3000);
        return path;

        void Add(string name, string text, int time)
        {
            var entry = archive.CreateEntry(name);

            // (an archive has the time of a day in 1980 as its first, and even seconds)
            entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(time);
            using var stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes(text));
        }
    }

    [Fact]
    public async Task AnArchiveIsReadAsFiles()
    {
        using var directory = new TemporaryDirectory();
        var files = new ZipFileSystem(MakeArchive(directory));
        await AssertAnswersAsync(files,
            "list /data: . .. deep empty text",
            "list deep: . .. er two",
            "list empty: . ..",
            "list text: ENOTDIR",
            "stat text/more: ENOTDIR",
            "stat none: ENOENT",
            "open a text r: 0",
            "read a 4: 0123",
            "read a 4: 4567",
            "pread a 3 1: 123",
            "read a 4: 89",
            "read a 4: 0",
            "seek a 5: 5",
            "read a 100: 56789",
            "end a: 10",
            "map a: 0123456789",
            "close a: 0",
            "open a deep/two r: 0",
            "end a: 100000",
            "pread a 2 99999: 2",
            "open b deep r: 0",
            "read b 1: EISDIR");
        await AssertAnswersAsync(files,
            "open a text b: EROFS",
            "open a new wc: EROFS",
            "open a text wt: EROFS",
            "mkdir new: EROFS",
            "unlink text: EROFS",
            "rmdir empty: EROFS",
            "move text other: EROFS",
            "chmod text 777: EROFS",
            "touch text 5: EROFS");
    }

    [Fact]
    public void TheApplicationUsesItsMethodsToo()
    {
        using var directory = new TemporaryDirectory();
        ProgramFileSystem files = new ZipFileSystem(MakeArchive(directory));
        Assert.Equal(["/deep/er/one", "/deep/two", "/text"], files.EnumerateFiles(recursive: true).Order(StringComparer.Ordinal));
        Assert.Equal("one", TextOf(files, "/deep/er/one"));
        Assert.True(files.DirectoryExists("/empty"));
        Assert.Throws<UnauthorizedAccessException>(() => files.WriteAllBytes("/text", "other"u8));
        Assert.Throws<FileNotFoundException>(() => files.ReadAllBytes("/none"));

        var stored = new StoredFileSystem();
        stored.CreateDirectory("/deep/er");
        stored.WriteAllBytes("/deep/er/file", "written"u8);
        using (var stream = stored.Open("/deep/er/file", FileMode.Append))
        {
            stream.Write(" on"u8);
            stream.Flush();
            Assert.Contains("flush /deep/er/file", stored.Calls);
        }

        Assert.Equal("written on", TextOf(stored, "/deep/er/file"));
        stored.Delete("/deep/er/file");
        Assert.Empty(stored.EnumerateFiles(recursive: true));
    }

    [Fact]
    public async Task WhatIsWrittenGoesToALayerAboveIt()
    {
        using var directory = new TemporaryDirectory();
        var (upper, lower) = (new MemoryFileSystem(), new ZipFileSystem(MakeArchive(directory)));
        await AssertAnswersAsync(new OverlayFileSystem(upper, lower),
            "open a text ba: 0",
            "write a more: 4",
            "pread a 100 0: 0123456789more",
            "share a: 0123456789more",
            "unlink deep/two: 0",
            "list deep: . .. er",
            "move deep/er moved: EXDEV");
        Assert.Equal("0123456789more", TextOf(upper, "/text"));
        Assert.Equal("0123456789", TextOf(lower, "/text"));
    }

    [Fact]
    public async Task ItKeepsWhatIsWrittenToAnOverlay()
    {
        using var directory = new TemporaryDirectory();
        var (upper, lower) = (new StoredFileSystem(), new ZipFileSystem(MakeArchive(directory)));
        await AssertAnswersAsync(new OverlayFileSystem(upper, lower),
            "open a text ba: 0",
            "write a more: 4",
            "unlink deep/two: 0",
            "mkdir new: 0",
            "move text new/text: 0",
            "chmod deep/er/one 600: 0");
        await AssertAnswersAsync(new OverlayFileSystem(upper, lower),
            "list .: . .. deep empty new",
            "list deep: . .. er",
            "open a new/text r: 0",
            "read a 100: 0123456789more",
            "open b deep/er/one r: 0",
            "read b 100: one",
            "stat text: ENOENT");
        Assert.Equal(["/deep/er/one", "/new/text"], upper.EnumerateFiles(recursive: true).Where(static path => !path.Contains("/.wh.")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AFileGoesOnAsItsNameChanges()
    {
        var files = new StoredFileSystem();
        await AssertAnswersAsync(files,
            "mkdir d: 0",
            "open a d/file bcx: 0",
            "write a first: 5",
            "same a d/file: 1",
            "move d e: 0",
            "same a e/file: 1",
            "move e/file file: 0",
            "same a file: 1",

            // (what is at its first name now is another one)
            "mkdir d: 0",
            "open b d/file bc: 0",
            "move d/file d: ENOTEMPTY",
            "same a d/file: 0",
            "same b d/file: 1",
            "move d/file file: 0",
            "same b file: 1",
            "same a file: 0",
            "write a more: 4",
            "pread a 100 0: firstmore",
            "chmod file 600: 0",
            "touch file 7: 0",
            "fstat b: 100600 links 1 size 0 time 7",
            "unlink file: 0",
            "write b gone: 4",
            "pread b 100 0: gone",
            "cut b 2: 0",
            "end b: 2",
            "stat file: ENOENT",
            "rmdir e: 0",
            "sync b: 0",
            "close a: 0",
            "close b: 0");
        Assert.Equal(
            [
                "directory /d 750", "create /d/file ReadWrite 640", "move /d /e", "move /e/file /file", "directory /d 750", "create /d/file ReadWrite 640", "move /d/file /file",
                "mode /file 600", "time /file", "remove /file", "remove /e", "flush /d/file", "close /d/file", "close /d/file",
            ],
            files.Calls);
    }

    [Fact]
    public async Task AFileThatIsGoneTellsWhatItWas()
    {
        var files = new StoredFileSystem();
        files.WriteAllBytes("/file", "text"u8);
        await AssertAnswersAsync(files, "chmod file 600: 0", "touch file 7: 0", "open a file r: 0", "unlink file: 0", "fstat a: 100600 links 0 size 4 time 7");
    }

    [Fact]
    public async Task AStreamThatCannotSeekIsReadFromItsBeginning()
    {
        var files = new FakeFileSystem { Opens = static (_, _) => new FakeStream(canSeek: false) };
        await AssertAnswersAsync(files,
            "open a file r: 0",
            "fstat a: 100644 links 1 size 10 time 0",
            "read a 4: 0123",
            "pread a 2 0: ESPIPE",
            "pread a 2 4: 45",

            // (the place is the descriptor's, which has not gone on)
            "read a 2: ESPIPE",
            "seek a 6: 6",
            "read a 100: 6789",
            "read a 1: 0",
            "map a: ENODEV",
            "open b file r: 0",
            "map b: 0123456789",
            "map b: 0123456789",
            "read b 4: 0123",
            "pread b 100 8: 89",
            "pread b 1 10: 0");
    }

    [Fact]
    public async Task WhatWasReadBeforeAnErrorIsNotLost()
    {
        int reads = 0;
        var files = new FakeFileSystem { Opens = (_, _) => new FakeStream(canSeek: false) { OnRead = () => _ = ++reads == 2 ? throw new IOException("the store is away") : 0 } };
        await AssertAnswersAsync(files, "open a file r: 0", "read a 10: 012", "read a 4: 3456", "read a 10: 789");
    }

    [Fact]
    public async Task SeveralWriteBehindTheEndOfAFile()
    {
        // (whoever looks where the end is lets others go on before it writes there)
        const int Programs = 4, Writes = 200;
        var files = new StoredFileSystem { Before = static _ => Thread.Yield() };
        files.WriteAllBytes("/file", []);
        await Task.WhenAll(Enumerable.Range(0, Programs).Select(_ => AssertAnswersAsync(files,
            ["open a file wa: 0", .. Enumerable.Range(0, Writes).Select(static i => $"write a {i:000}.: 4")])));
        string text = TextOf(files, "/file");
        Assert.Equal(Programs * Writes * 4, text.Length);
        Assert.All(text.Split('.')[..^1].CountBy(static each => each), static each => Assert.Equal(Programs, each.Value));
    }

    [Fact]
    public async Task ACopyOfAFileIsNotOlderThanTheFile()
    {
        var files = new StoredFileSystem();
        files.WriteAllBytes("/file", "0123456789"u8);
        await AssertAnswersAsync(files,
            "open a file r: 0",
            "open b file w: 0",
            "look a: 0123456789",
            "write b abc: 3",
            "look a: abc3456789",
            "cut b 2: 0",
            "look a: ab",
            "cut b 4: 0",
            "end b: 4",
            "write b more: 4",
            "pread a 2 6: re");
    }

    [Fact]
    public async Task AFileThatComesInThePlaceOfAnotherIsAllOfTheNewOne()
    {
        ProgramFileSystem? moved = null;
        var files = new StoredFileSystem
        {
            Before = call =>
            {
                if (call == "open /file")
                {
                    _ = Interlocked.Exchange(ref moved, null)?.Rename(["new"], ["file"], replaces: true);
                }
            },
        };
        files.WriteAllBytes("/file", "old"u8);
        files.WriteAllBytes("/new", "the new one"u8);
        files.Calls.Clear();
        moved = files;
        await AssertAnswersAsync(files, "open a file r: 0", "same a file: 1", "read a 20: the new one");
        Assert.Null(moved);
        Assert.Equal(files.Calls.Count(static call => call.StartsWith("open ", StringComparison.Ordinal)), files.Calls.Count(static call => call == "close /file"));
    }

    [Fact]
    public async Task OtherThreadsGoOnWhileAFileIsClosed()
    {
        // (the closing waits for a read that begins after it, as it may for what another thread of the program does)
        using ManualResetEventSlim closing = new(), read = new();
        bool wasRead = false;
        var files = new FakeFileSystem
        {
            Info = static _ => new() { Length = 10 },
            Opens = (path, _) => path switch
            {
                "/slow" => new FakeStream
                {
                    OnClose = () =>
                    {
                        closing.Set();
                        wasRead = read.Wait(TimeSpan.FromSeconds(10), Cancellation);
                    },
                },
                "/read" => new FakeStream
                {
                    OnRead = () =>
                    {
                        if (closing.IsSet)
                        {
                            read.Set();
                        }
                    },
                },
                _ => new FakeStream(),
            },
        };
        await AssertAnswersAsync(files, "open a slow r: 0", "open b other r: 0", "open c read r: 0", "during a b c: 1", "read a 3: 012");
        Assert.True(wasRead);
    }

    [Fact]
    public async Task AFileThatIsWrittenIsNotMappedForOthers()
    {
        var files = new StoredFileSystem();
        files.WriteAllBytes("/file", "text"u8);
        var logged = new ConcurrentQueue<string>();
        await AssertAnswersAsync(files, logged.Enqueue,
            "open a file b: 0",
            "share a: ENODEV",
            "open b file r: 0",
            "map b: text");
        Assert.Empty(logged);
    }

    [Fact]
    public async Task LinksLeadToOtherFiles()
    {
        var files = new FakeFileSystem
        {
            Info = static path => path switch
            {
                "/file" => new() { Length = 10 },
                "/link" => new() { LinkTarget = "file" },
                "/up" => new() { LinkTarget = "/data" },
                _ => null,
            },
        };
        await AssertAnswersAsync(files,
            "link link: file",
            "link file: EINVAL",
            "lstat link: 120777 links 1 size 4 time 0",
            "stat link: 100644 links 1 size 10 time 0",
            "open a up/link r: 0",
            "read a 3: 012");
    }

    [Fact]
    public async Task PathsAreThoseThatTheProgramAsksFor()
    {
        var asked = new ConcurrentQueue<string>();
        var files = new FakeFileSystem
        {
            Info = path =>
            {
                asked.Enqueue(path);
                return path is "/d" or "/d/é:*" ? new() { IsDirectory = true, Mode = (UnixFileMode)0x1c0, LastWriteTime = DateTimeOffset.FromUnixTimeSeconds(-5) } : null;
            },
            Names = static path => path == "/" ? ["d", "", ".", "..", "a/b", "d", "nul\0", new string('n', 256)] : [],
        };
        await AssertAnswersAsync(files,
            "stat d/../d/./é:*//: 40700 links 1 size 0 time -5",
            "stat d/none: ENOENT",
            "list .: . .. d");
        Assert.Equal(["/d", "/d/none", "/d/é:*"], asked.Distinct().Order(StringComparer.Ordinal));
    }

    public static TheoryData<Exception, string> Errors => new()
    {
        { new FileNotFoundException(), "ENOENT" },
        { new DirectoryNotFoundException(), "ENOENT" },
        { new UnauthorizedAccessException(), "EACCES" },
        { new NotSupportedException(), "EPERM" },
        { new IOException("the store is away"), "EIO" },
        { new InvalidDataException("the store is broken"), "EIO" },
        { new EndOfStreamException("the store has ended"), "EIO" },
    };

    [Theory]
    [MemberData(nameof(Errors), DisableDiscoveryEnumeration = true)]
    public async Task ExceptionsAreErrorsToAProgram(Exception exception, string error)
    {
        var logged = new ConcurrentQueue<string>();
        await AssertAnswersAsync(new FakeFileSystem { Info = _ => throw exception }, logged.Enqueue, "stat file: " + error);

        // (to the C library ENOENT is the end of a directory, which may be gone by then)
        await AssertAnswersAsync(new FakeFileSystem { Names = _ => throw exception }, logged.Enqueue, "list /data: " + (error == "ENOENT" ? "0" : error));
        await AssertAnswersAsync(new FakeFileSystem { Opens = (_, _) => throw exception }, logged.Enqueue, "open a file r: " + error);
        await AssertAnswersAsync(
            new FakeFileSystem(isReadOnly: false) { Opens = (_, _) => new FakeStream { OnRead = () => throw exception, OnWrite = () => throw exception, OnClose = () => throw exception } },
            logged.Enqueue, "open a file b: 0", "read a 5: " + error, "map a: " + error, "write a text: " + error, "read a 0: 0");

        // (one for each call, and one for the closing at the end, of which the program is not told)
        Assert.Equal(error == "EIO" ? 7 : 1, logged.Count);
        Assert.All(logged, text => Assert.Contains(exception.Message, text));
    }

    [Fact]
    public async Task ClosingAFileMayFail()
    {
        var logged = new ConcurrentQueue<string>();
        int closed = 0;
        var files = new FakeFileSystem { Opens = (_, _) => new FakeStream { OnClose = () => throw (closed++ == 0 ? new InvalidDataException("not stored 1") : new IOException($"not stored {closed}")) } };
        await AssertAnswersAsync(files, logged.Enqueue,
            "open a file r: 0",
            "close a: EIO",
            "close a: EBADF",
            "open a file r: 0",
            "open b other r: 0",

            // (Linux does not tell of that either)
            "over a b: 0",
            "read a 2: 01");
        Assert.Equal(3, logged.Count);
        Assert.Equal([1, 2, 3], logged.Select(static text => text[text.IndexOf("not stored ", StringComparison.Ordinal) + "not stored ".Length] - '0'));
        var exception = Assert.Throws<IOException>(() => ((ProgramFileSystem)files).ReadAllBytes("/file"));
        Assert.Equal("not stored 4", exception.Message);
    }

    [Fact]
    public async Task AProgramHasStartedAlthoughClosingAFileFailsForIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There are no programs that a C program could start.");
        var logged = new ConcurrentQueue<string>();
        var files = new FakeFileSystem { Opens = static (_, _) => new FakeStream { OnClose = static () => throw new IOException("not stored") } };
        await AssertAnswersAsync(files, logged.Enqueue, "go /: 0", "start /data/file: 0");
        Assert.Equal(2, logged.Count(static text => text.Contains("not stored", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AllLayersOfAFileAreClosedAlthoughOneFails()
    {
        var lower = new StoredFileSystem();
        lower.WriteAllBytes("/file", "text"u8);
        int closed = lower.Calls.Count(static call => call == "close /file");
        var upper = new StoredFileSystem { OnClose = static path => _ = path == "/file" ? throw new IOException("not stored") : 0 };

        // (the first one has the file of the lower layer, and that of the upper one since there is one)
        await AssertAnswersAsync(new OverlayFileSystem(upper, lower), static _ => { },
            "open a file r: 0",
            "open b file wa: 0",
            "write b more: 4",
            "read a 20: textmore",
            "close b: EIO",
            "close a: EIO");
        Assert.Equal(lower.Calls.Count(static call => call.StartsWith("open /file ", StringComparison.Ordinal)), lower.Calls.Count(static call => call == "close /file") - closed);
    }

    [Fact]
    public async Task WhatTellsNoLengthIsCopiedAllTheSame()
    {
        var upper = new MemoryFileSystem();
        await AssertAnswersAsync(new OverlayFileSystem(upper, new FakeFileSystem { Info = static path => path == "/file" ? new() : null }),
            "open a file ba: 0",
            "write a more: 4",
            "pread a 100 0: 0123456789more");
        Assert.Equal("0123456789more", TextOf(upper, "/file"));
    }

    [Fact]
    public void AStreamIsClosedWhoseEndIsNotFound()
    {
        int closed = 0;
        ProgramFileSystem files = new FakeFileSystem(isReadOnly: false) { Opens = (_, _) => new StreamWithoutLength { OnClose = () => closed++ } };
        Assert.Throws<IOException>(() => files.Open("/file", FileMode.Append));
        Assert.Equal(1, closed);
    }

    private sealed class StreamWithoutLength : MemoryStream
    {
        public Action? OnClose { get; init; }

        public override long Length => throw new IOException("the store is away");

        protected override void Dispose(bool disposing) => OnClose?.Invoke();
    }

    [Fact]
    public async Task TheApplicationIsToldTheReason()
    {
        ProgramFileSystem files = new FakeFileSystem { Opens = static (_, _) => throw new InvalidDataException("the store is broken") };
        Assert.Equal("the store is broken", Assert.Throws<IOException>(() => files.OpenRead("/file")).InnerException?.Message);
        files = new FakeFileSystem { Opens = static (_, _) => new FakeStream { OnRead = static () => throw new IOException("the store is away") } };
        await using var stream = files.OpenRead("/file");
        Assert.Equal("the store is away", Assert.Throws<IOException>(() => stream.ReadByte()).InnerException?.Message);
    }

    [Theory]
    [InlineData("info")]
    [InlineData("names")]
    [InlineData("open")]
    [InlineData("read")]
    [InlineData("close")]
    public async Task AFaultEndsTheProgram(string where)
    {
        var fault = new ArgumentException("a fault in " + where);
        var files = new FakeFileSystem
        {
            Info = path => where == "info" ? throw fault : new() { Length = 10 },
            Names = path => where == "names" ? throw fault : [],
            Opens = (_, _) => where == "open" ? throw fault : new FakeStream { OnRead = () => Throw("read"), OnClose = () => Throw("close") },
        };
        var exception = await Assert.ThrowsAsync<ProgramFailedException>(
            () => AssertAnswersAsync(files, static _ => { }, "list /data: . ..", "open a file r: 0", "read a 2: 01", "close a: 0"));
        Assert.Same(fault, exception.InnerException?.InnerException ?? exception.InnerException);

        void Throw(string here)
        {
            if (where == here)
            {
                throw fault;
            }
        }
    }

    /// <summary>One that is written, but says nothing of names that change.</summary>
    [Fact]
    public async Task WhatIsNotThereIsRefused()
    {
        var bytes = new byte[10];
        var files = new FakeFileSystem(isReadOnly: false) { Opens = (_, access) => new MemoryStream(bytes, access != FileAccess.Read) };
        await AssertAnswersAsync(files,
            "open a new wc: EPERM",
            "open a file wt: EPERM",
            "mkdir new: EPERM",
            "unlink file: EPERM",
            "move file new: EXDEV",
            "chmod file 600: 0",
            "touch file 5: 0",
            "open a file b: 0",
            "pwrite a text 3: 4",
            "cut a 20: EINVAL",
            "close a: 0");
        Assert.Equal("text", Encoding.ASCII.GetString(bytes, 3, 4));
    }

    [Fact]
    public async Task ProgramsDoNotWaitForEachOther()
    {
        // (each opens its file only once the other one does that too)
        using var both = new Barrier(2);
        var files = new FakeFileSystem(isReadOnly: false)
        {
            Opens = (_, _) =>
            {
                Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(30), Cancellation));
                return new FakeStream { OnRead = () => Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(30), Cancellation)) };
            },
        };
        await Task.WhenAll(
            AssertAnswersAsync(files, "open a file r: 0", "read a 3: 012", "open a file bc: 0"),
            AssertAnswersAsync(files, "open a file r: 0", "read a 3: 012", "open a file bc: 0"));
    }

    [Fact]
    public async Task NamesChangeOneAtATime()
    {
        int inside = 0;
        bool wasAlone = true;
        var files = new StoredFileSystem
        {
            Between = () =>
            {
                wasAlone &= Interlocked.Increment(ref inside) == 1;
                Thread.Sleep(1);
                Interlocked.Decrement(ref inside);
            },
        };

        // (only one of them makes the file, however close they are)
        string[] answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var output = new MemoryStream();
            var options = new ProgramOptions
            {
                Arguments = [.. Enumerable.Range(0, 20).Select(static i => $"open a /data/{i} wcx")],
                StandardOutput = output,
                Mounts = { ["/data"] = files },
            };
            Assert.Equal(0, await calls.Program.RunAsync(options, Cancellation));
            return Encoding.UTF8.GetString(output.ToArray());
        }));
        Assert.True(wasAlone);
        string[] lines = [.. answers.SelectMany(static answer => answer.Split('\n', StringSplitOptions.RemoveEmptyEntries))];
        Assert.Equal(80, lines.Length);
        Assert.Equal(20, lines.Count(static line => line.EndsWith(": 0", StringComparison.Ordinal)));
        Assert.Equal(60, lines.Count(static line => line.EndsWith(": EEXIST", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AProgramOfTheSystemReadsAFile()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no cat.");
        var logged = new ConcurrentQueue<string>();
        await AssertAnswersAsync(new FakeFileSystem(isReadOnly: false), logged.Enqueue,
            "open a file r: 0",
            "read a 3: 012",
            "go /: 0",
            "cat a: 3456789",
            "read a 3: 0",
            "open b /data/file w: 0",
            "cat b: 256");
        Assert.Contains(logged, static text => text.Contains(nameof(CustomFileSystem)));
    }

    [Fact]
    public async Task AProgramOfTheSystemReadsAFileAsItHasBecome()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no cat.");
        var files = new StoredFileSystem();
        files.WriteAllBytes("/file", "0123456789"u8);
        await AssertAnswersAsync(files,
            "open a file r: 0",
            "open b file w: 0",
            "look a: 0123456789",
            "write b abc: 3",
            "cut b 5: 0",
            "go /: 0",
            "cat a: abc34");
    }
}
