namespace Rilica.Wasi.Tests;

/// <summary>Files, as a program without a C library sees them: under the directories its host opened for it.</summary>
public sealed class FileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-wasi-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>The descriptor of the first directory the host opened is 3; a result below 0 is an error's number, negated.</summary>
    private const string Helpers =
        """
        #define READ (1ull << 1)
        #define WRITE (1ull << 6)
        #define CREATE 1
        #define DIRECTORY 2
        #define EXCLUSIVE 4
        #define TRUNCATE 8

        static int open_at(int directory, const char *path, int how, u64 rights)
        {
            int fd = -1;
            int error = path_open(directory, 0, path, length_of(path), how, rights, rights, 0, &fd);
            return error ? -error : fd;
        }

        static int write_text(int fd, const char *text)
        {
            iovec v = { text, length_of(text) };
            u32 written = 0;
            int error = fd_write(fd, &v, 1, &written);
            return error ? -error : (int)written;
        }

        """;

    private WasiProgram Build(string source, bool isReadOnly = false)
    {
        var program = WasiProgram.BuildFreestanding(Helpers + source);
        program.Host.Preopen("/work", _directory, isReadOnly);
        return program;
    }

    [Fact]
    public void TellsTheDirectoriesTheHostOpened()
    {
        using var program = Build(
            """
            void _start(void)
            {
                struct { u8 kind; u32 length; } prestat;
                char name[32];
                for (int fd = 3; fd_prestat_get(fd, &prestat) == 0; fd++)
                {
                    fd_prestat_dir_name(fd, name, prestat.length);
                    name[prestat.length] = 0;
                    print(1, name);
                    print(1, "\n");
                }
            }
            """);
        string second = Directory.CreateDirectory(Path.Combine(_directory, "data")).FullName;
        program.Host.Preopen("/data", second);

        Assert.Equal(0, program.Run());
        Assert.Equal("/work\n/data\n", program.Output);
    }

    [Fact]
    public void WritesAFileAndReadsItBack()
    {
        using var program = Build(
            """
            static char text[64];

            int write_note(void)
            {
                int fd = open_at(3, "note.txt", CREATE | TRUNCATE, READ | WRITE);
                if (fd < 0) return fd;
                write_text(fd, "first line\n");
                write_text(fd, "second line\n");
                return fd_close(fd);
            }

            // The words at 6 and at 18: by the place the file is at, and by a place of the read's own
            int read_words(void)
            {
                int fd = open_at(3, "note.txt", 0, READ);
                if (fd < 0) return fd;
                u64 position = 0;
                u32 read = 0;
                iovec word = { text, 4 };
                if (fd_seek(fd, 6, 0, &position) || position != 6 || fd_read(fd, &word, 1, &read) || read != 4) return -1000;
                text[4] = ' ';
                iovec other = { text + 5, 4 };
                if (fd_pread(fd, &other, 1, 18, &read) || read != 4) return -1001;

                // (which leaves the file where it was: after the first word)
                if (fd_tell(fd, &position) || position != 10) return -1002;
                if (fd_seek(fd, -1, 2, &position) || position != 22) return -1003;
                text[9] = 0;
                print(1, text);
                return fd_close(fd);
            }

            int size_of_note(void)
            {
                struct { u64 device, number; u8 type; u64 links, size, accessed, modified, changed; } stat;
                if (path_filestat_get(3, 0, "note.txt", 8, &stat) || stat.type != 4) return -1;
                return (int)stat.size;
            }

            int shorten(void)
            {
                int fd = open_at(3, "note.txt", 0, READ | WRITE);
                if (fd < 0) return fd;
                int error = fd_filestat_set_size(fd, 5);
                fd_close(fd);
                return error;
            }
            """);

        Assert.Equal(0, program.Call<int>("write_note"));
        Assert.Equal("first line\nsecond line\n", File.ReadAllText(Path.Combine(_directory, "note.txt")));

        Assert.Equal(0, program.Call<int>("read_words"));
        Assert.Equal("line line", program.Output);
        Assert.Equal(23, program.Call<int>("size_of_note"));

        Assert.Equal(0, program.Call<int>("shorten"));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_directory, "note.txt")));
    }

    [Fact]
    public void AppendsWhereAFileIsOpenedToBeAppendedTo()
    {
        File.WriteAllText(Path.Combine(_directory, "log.txt"), "one\n");
        using var program = Build(
            """
            int add(void)
            {
                int fd = -1;
                int error = path_open(3, 0, "log.txt", 7, 0, WRITE, WRITE, 1 /* append */, &fd);
                if (error) return -error;
                write_text(fd, "two\n");
                return fd_close(fd);
            }
            """);

        Assert.Equal(0, program.Call<int>("add"));
        Assert.Equal("one\ntwo\n", File.ReadAllText(Path.Combine(_directory, "log.txt")));
    }

    [Fact]
    public void SaysWhatIsWrongWithAPathByTheNumbersOfWasi()
    {
        File.WriteAllText(Path.Combine(_directory, "there.txt"), "x");
        using var program = Build(
            """
            int missing(void) { return open_at(3, "missing.txt", 0, READ); }
            int twice(void) { return open_at(3, "there.txt", CREATE | EXCLUSIVE, WRITE); }
            int not_a_directory(void) { return open_at(3, "there.txt", DIRECTORY, READ); }
            int bad_descriptor(void) { return open_at(99, "there.txt", 0, READ); }
            int absolute(void) { return open_at(3, "/etc/passwd", 0, READ); }
            int inside(void) { int fd = open_at(3, "sub/../there.txt", 0, READ); return fd < 0 ? fd : fd_close(fd); }
            int up(void) { return open_at(3, "../", 0, READ); }
            int around(void) { return open_at(3, "sub/../../there.txt", 0, READ); }
            """);

        Assert.Equal(-(int)WasiErrno.NoEntry, program.Call<int>("missing"));
        Assert.Equal(-(int)WasiErrno.Exists, program.Call<int>("twice"));
        Assert.Equal(-(int)WasiErrno.NotDirectory, program.Call<int>("not_a_directory"));
        Assert.Equal(-(int)WasiErrno.BadDescriptor, program.Call<int>("bad_descriptor"));

        // A path stays under the directory the host opened
        Assert.Equal(0, program.Call<int>("inside"));
        Assert.Equal(-(int)WasiErrno.NotCapable, program.Call<int>("absolute"));
        Assert.Equal(-(int)WasiErrno.NotCapable, program.Call<int>("up"));
        Assert.Equal(-(int)WasiErrno.NotCapable, program.Call<int>("around"));
    }

    [Fact]
    public void MakesRenamesListsAndRemoves()
    {
        using var program = Build(
            """
            static int touch(const char *path) { int fd = open_at(3, path, CREATE, WRITE); return fd < 0 ? fd : fd_close(fd); }

            int make(void)
            {
                int error = path_create_directory(3, "box", 3);
                if (error) return -error;
                if (path_create_directory(3, "box", 3) != 20) return -2000;
                if ((error = touch("box/b.txt")) || (error = touch("box/a.txt")) || (error = touch("box/c.tmp"))) return error;
                return -path_rename(3, "box/c.tmp", 9, 3, "box/c.txt", 9);
            }

            // The names of a directory, through a buffer too small for them all at once
            void _start(void)
            {
                int fd = open_at(3, "box", DIRECTORY, READ);
                u8 buffer[40];
                u64 cookie = 0;
                for (;;)
                {
                    u32 used = 0;
                    if (fd_readdir(fd, buffer, sizeof buffer, cookie, &used) != 0) proc_exit(1);
                    u32 at = 0;
                    while (at + 24 <= used)
                    {
                        u64 next = *(u64 *)(buffer + at);
                        u32 name_length = *(u32 *)(buffer + at + 16);
                        if (at + 24 + name_length > used) break;
                        char name[32];
                        for (u32 i = 0; i < name_length; i++) name[i] = buffer[at + 24 + i];
                        name[name_length] = 0;
                        print(1, name);
                        print(1, buffer[at + 20] == 3 ? "/ " : " ");
                        cookie = next;
                        at += 24 + name_length;
                    }

                    if (used < sizeof buffer) break;
                }

                fd_close(fd);
            }

            int remove_all(void)
            {
                if (path_remove_directory(3, "box", 3) != 55) return -3000;
                if (path_unlink_file(3, "box", 3) != 31) return -3001;
                int error;
                if ((error = path_unlink_file(3, "box/a.txt", 9)) || (error = path_unlink_file(3, "box/b.txt", 9)) || (error = path_unlink_file(3, "box/c.txt", 9))) return -error;
                if (path_unlink_file(3, "box/a.txt", 9) != 44) return -3002;
                return -path_remove_directory(3, "box", 3);
            }
            """);

        Assert.Equal(0, program.Call<int>("make"));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], Directory.GetFiles(Path.Combine(_directory, "box")).Select(Path.GetFileName).Order());

        Assert.Equal(0, program.Run());
        Assert.Equal("./ ../ a.txt b.txt c.txt ", program.Output);

        Assert.Equal(0, program.Call<int>("remove_all"));
        Assert.False(Directory.Exists(Path.Combine(_directory, "box")));
    }

    private const string Renames =
        """
        static int make(const char *path) { return path_create_directory(3, path, length_of(path)); }
        static int rename(const char *from, const char *to) { return path_rename(3, from, length_of(from), 3, to, length_of(to)); }
        static int is_directory(const char *path)
        {
            struct { u64 device, number; u8 type; u64 links, size, accessed, modified, changed; } stat;
            return path_filestat_get(3, 0, path, length_of(path), &stat) == 0 && stat.type == 3;
        }

        """;

    [Fact]
    public void KeepsADirectoryThatIsGivenItsOwnNameOrOneInIt()
    {
        using var program = Build(
            Renames +
            """
            int check(void)
            {
                if (make("empty") || make("full") || make("full/inner")) return 1;
                if (rename("empty", "empty") || rename("full", "full") || rename("full/inner", "full/../full/inner")) return 2;
                if (rename("full", "full/inner") != 28 || rename("full", "full/new") != 28 || !is_directory("full/inner")) return 3;

                // To many file systems these are the same names, and it is only written otherwise
                int is_same = is_directory("FULL");
                if (is_same && (rename("full", "FULL/inner") != 28 || rename("full", "FULL/new") != 28 || !is_directory("full/inner"))) return 4;
                if (rename("empty", "EMPTY") || rename("full", "FULL") || rename("FULL/inner", "FULL/INNER")) return 5;
                if (is_same && (rename("empty", "EMPTY") || rename("full/INNER", "FULL/INNER"))) return 6;

                // It takes the place of an empty one, and of nothing else
                if (make("other") || rename("other", "FULL") != 55 || rename("other", "file") != 54 || !is_directory("other")) return 7;
                return rename("FULL", "other") || rename("other", "EMPTY") || rename("none", "new") != 44 || rename("EMPTY", "none/new") != 44;
            }
            """);
        File.WriteAllText(Path.Combine(_directory, "file"), "x");

        Assert.Equal(0, program.Call<int>("check"));
        Assert.Equal(["EMPTY", "INNER"], Directory.EnumerateDirectories(_directory, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void PutsNoLinkInThePlaceOfTheDirectoryThatItLeadsTo()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "inner"));
        Link("link", "inner");
        using var program = Build(Renames + """int check(void) { return rename("link", "inner") != 31 || rename("inner", "link") != 54 || rename("link", "LINK"); }""");

        Assert.Equal(0, program.Call<int>("check"));
        Assert.Equal(["LINK", "inner"], Directory.EnumerateDirectories(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("inner", LinkTargetOf("LINK"));
    }

    [Fact]
    public void PutsALinkInThePlaceOfAFileAndOfAnotherLink()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "inner"));
        Directory.CreateDirectory(Path.Combine(_directory, "other"));
        File.WriteAllText(Path.Combine(_directory, "file"), "x");
        Link("link", "inner");
        Link("another", "other");
        Link(Path.Combine("inner", "deep"), ".");
        using var program = Build(
            Renames +
            """
            int check(void) { return rename("link", "file") || rename("file", "another"); }

            // The way to the link is through the one whose name it is to have: Linux does that, and Windows need not
            int through(void) { return rename("another/deep", "another"); }
            """);

        Assert.Equal(0, program.Call<int>("check"));
        Assert.Equal(["another", "inner", "other"], Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order());
        Assert.Equal("inner", LinkTargetOf("another"));

        bool isRenamed = program.Call<int>("through") == 0;
        Assert.Equal(["another", "inner", "other"], Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order());
        Assert.Equal(isRenamed ? (".", null) : ("inner", "."), (LinkTargetOf("another"), LinkTargetOf(Path.Combine("inner", "deep"))));
        Assert.True(isRenamed || OperatingSystem.IsWindows());
    }

    [Fact]
    public void MovesNoDirectoryToAnotherFileSystem()
    {
        const string Other = "/dev/shm";
        Assert.SkipUnless(OperatingSystem.IsLinux() && Directory.Exists(Other) && !_directory.StartsWith(Other, StringComparison.Ordinal), "There is no other file system that is known.");
        Directory.CreateDirectory(Path.Combine(_directory, "box"));
        using var program = Build("""int move(void) { return path_rename(3, "box", 3, 4, "box", 3); }""");
        string other = Path.Combine(Other, Path.GetFileName(_directory));
        try
        {
            program.Host.Preopen("/other", Directory.CreateDirectory(other).FullName);

            // (a program copies it then)
            Assert.Equal((int)WasiErrno.OtherDevice, program.Call<int>("move"));
            Assert.True(Directory.Exists(Path.Combine(_directory, "box")));
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    private void Link(string path, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_directory, path), target);
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This user may not make symbolic links.");
        }
    }

    private string? LinkTargetOf(string path) => new DirectoryInfo(Path.Combine(_directory, path)).LinkTarget;

    [Fact]
    public void ADirectoryOpenedToBeReadIsNotWrittenTo()
    {
        File.WriteAllText(Path.Combine(_directory, "kept.txt"), "as it was");
        using var program = Build(
            """
            int read_it(void) { int fd = open_at(3, "kept.txt", 0, READ); return fd < 0 ? fd : fd_close(fd); }
            int write_it(void) { return open_at(3, "kept.txt", 0, READ | WRITE); }
            int empty_it(void) { return open_at(3, "kept.txt", TRUNCATE, READ); }
            int make_one(void) { return open_at(3, "new.txt", CREATE, WRITE); }
            int remove_it(void) { return -path_unlink_file(3, "kept.txt", 8); }
            int make_directory(void) { return -path_create_directory(3, "box", 3); }
            """,
            isReadOnly: true);

        Assert.Equal(0, program.Call<int>("read_it"));
        foreach (string attempt in new[] { "write_it", "empty_it", "make_one", "remove_it", "make_directory" })
        {
            Assert.Equal(-(int)WasiErrno.ReadOnly, program.Call<int>(attempt));
        }

        Assert.Equal("as it was", File.ReadAllText(Path.Combine(_directory, "kept.txt")));
        Assert.Equal(["kept.txt"], Directory.GetFileSystemEntries(_directory).Select(Path.GetFileName));
    }
}
