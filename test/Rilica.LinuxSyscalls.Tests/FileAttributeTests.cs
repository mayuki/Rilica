using System.Diagnostics;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// What a program changes of a file but what is in it: its mode, its times, its length by a path, and the names that
/// it has or that lead to it.
/// </summary>
public abstract class FileAttributeTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-attributes-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string PathOf(string name) => Path.Combine(_directory, name);

    private const string Calls =
        """
        struct stat { unsigned long device, number; unsigned mode, links, user, group; unsigned long rdev, pad; long size; int block, pad2; long blocks; long times[6]; int unused[2]; };
        static struct stat s;
        static long mode_of(const char *path) { return CALL(79, HERE, path, &s, 0x100, 0) ? -1 : s.mode & 07777; }
        static long chmod(const char *path, long mode) { return CALL(53, HERE, path, mode, 0, 0); }
        static long make_directory(const char *path, long mode) { return CALL(34, HERE, path, mode, 0, 0); }
        static long create(const char *path, long flags, long mode) { long fd = CALL(56, HERE, path, 0101 | flags, mode, 0); return fd < 0 ? fd : close_it(fd); }
        static long truncate(const char *path, long length) { return CALL(45, path, length, 0, 0, 0); }
        static long symlink(const char *target, const char *path) { return CALL(36, target, HERE, path, 0, 0); }
        static long link(const char *path, const char *other, long flags) { return CALL(37, HERE, path, HERE, other, flags); }
        static long unlink(const char *path) { return CALL(35, HERE, path, 0, 0, 0); }
        static long rmdir(const char *path) { return CALL(35, HERE, path, 0x200, 0, 0); }
        static long rename(const char *path, const char *other) { return CALL(276, HERE, path, HERE, other, 0); }
        static long access(const char *path, long mode) { return CALL(48, HERE, path, mode, 0, 0); }
        static long set_times(long at, const char *path, const long *times, long flags) { return CALL(88, at, path, times, flags, 0); }
        static int leads_to(const char *path, const char *target)
        {
            char found[100];
            long length = CALL(78, HERE, path, found, sizeof found, 0);
            if (length != length_of(target)) return 0;
            for (long i = 0; i < length; i++) if (found[i] != target[i]) return 0;
            return 1;
        }

        """;

    private LinuxProgram Build(string source, string? root = null)
    {
        var program = LinuxProgram.BuildFreestanding(Calls + source, model);
        program.Host.RootDirectory = root ?? _directory;
        return program;
    }

    [Fact]
    public void ChangesTheModeOfAFile()
    {
        using var program = Build(
            """
            long check(void)
            {
                long fd = open_at("file", 0102);
                if (fd < 0 || chmod("file", 0444) || mode_of("file") != 0444 || access("file", 0) || access("none", 2) != -2) return 1;

                // By a descriptor, also of a file that was opened to be read
                if (CALL(52, fd, 0644, 0, 0, 0) || mode_of("file") != 0644) return 2;
                long reading = open_at("file", 0);
                if (CALL(52, reading, 0444, 0, 0, 0) || mode_of("file") != 0444) return 3;

                // A file that is not to be written can be renamed, replaced and removed
                if (write_to(fd, "text") != 4 || rename("file", "renamed") || create("other", 0, 0644) || rename("other", "renamed")) return 4;
                if (chmod("renamed", 0444) || unlink("renamed") || access("renamed", 0) != -2) return 5;

                return make_directory("inner", 0755) || chmod("inner", 0755) ? 6 : 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void SaysWhyThereIsNoModeToChange()
    {
        using var program = Build(
            """
            long of(long none) { return chmod(none ? "none" : "none/file", 0644); }
            long of_descriptor(void) { return CALL(52, 77, 0644, 0, 0, 0); }
            """);
        Assert.Equal((-2, -2, -9), (program.Call<long>("of", 1L), program.Call<long>("of", 0L), program.Call<long>("of_descriptor")));
    }

    [Fact]
    public void KeepsEveryBitOfAMode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows keeps of a mode whether a file may be written.");
        using var program = Build(
            """
            long check(void)
            {
                if (create("file", 0, 0600) || chmod("file", 04711) || mode_of("file") != 04711 || access("file", 1)) return 1;
                if (make_directory("inner", 0700) || mode_of("inner") != 0700 || chmod("inner", 01777) || mode_of("inner") != 01777) return 2;
                long directory = open_at("inner", 0);
                if (CALL(52, directory, 0750, 0, 0, 0) || mode_of("inner") != 0750) return 3;

                // (nobody executes a file that no one may execute, whoever asks)
                return chmod("file", 0600) || access("file", 1) != -13;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void AMaskIsKeptFromTheModesOfNewFiles()
    {
        // The mask is the program's: that of the process, which other code has too, stays as it is
        using var program = Build(
            """
            static long umask(long mask) { return CALL(166, mask, 0, 0, 0, 0); }
            long first(void) { return umask(077); }
            long modes(const char *file, const char *directory) { return create(file, 0, 0666) || make_directory(directory, 0777) ? -1 : mode_of(file) << 12 | mode_of(directory); }
            long with(long mask) { long before = umask(mask); return modes(mask ? "file" : "open file", mask ? "directory" : "open directory") < 0 ? -1 : before; }
            long mode(long which) { return which == 0 ? mode_of("file") : which == 1 ? mode_of("directory") : which == 2 ? mode_of("open file") : mode_of("open directory"); }
            long again(void) { return create("file", 0, 0666) ? -1 : mode_of("file"); }
            """);
        string probe = PathOf("probe");
        File.WriteAllText(probe, "");
        long own = OperatingSystem.IsWindows() ? 0x12 : 0x1b6 & ~(long)File.GetUnixFileMode(probe);
        Assert.Equal(own, program.Call<long>("first") & 0x1b6);
        Assert.Equal(0x3f, program.Call<long>("with", 0x1fL));
        Assert.Equal(0x1f, program.Call<long>("with", 0L));
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // 0640, 0740, and all that was asked for, also what the process's own mask has
        Assert.Equal(
            (0x1a0, 0x1e0, 0x1b6, 0x1ff),
            (program.Call<long>("mode", 0L), program.Call<long>("mode", 1L), program.Call<long>("mode", 2L), program.Call<long>("mode", 3L)));

        // (a file that is there keeps its mode)
        Assert.Equal(0x1a0, program.Call<long>("again"));
        File.WriteAllText(PathOf("later"), "");
        Assert.Equal(File.GetUnixFileMode(probe), File.GetUnixFileMode(PathOf("later")));
    }

    [Fact]
    public void TheMaskOfTheProcessStaysAsItIsWhereSeveralAskForIt()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The process has none.");
            return;
        }

        int mask = MaskOfNew("before");
        Parallel.For(0, 2000, _ => Assert.True(!OperatingSystem.IsWindows() && HostKernel.CreationMask == mask && HostKernel.FindCreationMask() == mask));
        Assert.Equal(mask, MaskOfNew("after"));

        int MaskOfNew(string name) => 0x1ff & ~(int)Directory.CreateDirectory(PathOf(name), (UnixFileMode)0x1ff).UnixFileMode;
    }

    [Fact]
    public void ChangesTheTimesOfAFile()
    {
        using var program = Build(
            """
            static long now[2];
            static int is(const char *path, long flags, long accessed, long accessed_part, long modified, long modified_part)
            {
                // (-1: whatever it is)
                return !CALL(79, HERE, path, &s, flags, 0) && s.times[2] == modified && s.times[3] == modified_part
                    && (accessed == -1 || (s.times[0] == accessed && s.times[1] == accessed_part));
            }
            static int is_now(long seconds) { CALL(113, 0, now, 0, 0, 0); return seconds >= now[0] - 60 && seconds <= now[0]; }
            long check(void)
            {
                enum { NOW = 0x3fffffff, KEEP = 0x3ffffffe };
                long fd = open_at("file", 0102);
                if (set_times(HERE, "file", (long[]){ 1000000000, 123456700, 1100000000, 5 * 100 }, 0) || !is("file", 0, 1000000000, 123456700, 1100000000, 500)) return 1;

                // One of the two alone, by a descriptor; and both of now
                if (set_times(fd, 0, (long[]){ 0, KEEP, 1200000000, 0 }, 0) || !is("file", 0, 1000000000, 123456700, 1200000000, 0)) return 2;
                if (set_times(HERE, "file", (long[]){ 7, NOW, 0, KEEP }, 0) || !is("file", 0, -1, 0, 1200000000, 0) || !is_now(s.times[0])) return 3;
                if (set_times(HERE, "file", (long[]){ 5, 0, 5, 0 }, 0) || set_times(fd, 0, 0, 0) || CALL(80, fd, &s, 0, 0, 0) || !is_now(s.times[0]) || !is_now(s.times[2])) return 4;

                // A directory, and what is no time, no file and no descriptor
                if (make_directory("inner", 0755) || set_times(HERE, "inner", (long[]){ 1300000000, 0, 1300000001, 0 }, 0) || !is("inner", 0, 1300000000, 0, 1300000001, 0)) return 5;
                long directory = open_at("inner", 0);
                if (set_times(directory, 0, (long[]){ 0, KEEP, 1300000002, 0 }, 0) || !is("inner", 0, 1300000000, 0, 1300000002, 0)) return 6;
                if (set_times(HERE, "file", (long[]){ 0, 1000000000, 0, 0 }, 0) != -22 || set_times(HERE, "none", 0, 0) != -2 || set_times(77, 0, 0, 0) != -9) return 7;
                return 0;
            }
            long of_a_link(void)
            {
                // (AT_SYMLINK_NOFOLLOW: the link's own)
                if (symlink("file", "symbolic") || set_times(HERE, "file", (long[]){ 1, 0, 2, 0 }, 0)) return 1;
                if (set_times(HERE, "symbolic", (long[]){ 1400000000, 0, 1400000001, 0 }, 0x100) || !is("symbolic", 0x100, -1, 0, 1400000001, 0)) return 2;
                return is("file", 0, 1, 0, 2, 0) ? 0 : 3;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        if (CanLink())
        {
            Assert.Equal(0, program.Call<long>("of_a_link"));
        }
    }

    [Fact]
    public void ChangesTheLengthOfAFileByItsPath()
    {
        File.WriteAllText(PathOf("file"), "0123456789");
        using var program = Build(
            """
            long check(void)
            {
                char text[8] = "x";
                if (truncate("file", 4) || truncate("file", 6) || make_directory("inner", 0755)) return 1;
                long fd = open_at("file", 0);
                if (read_from(fd, text, 8) != 6 || text[3] != '3' || text[4] || text[5]) return 2;
                return truncate("none", 0) != -2 || truncate("inner", 0) != -21 || truncate("file", -1) != -22;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(6, new FileInfo(PathOf("file")).Length);
    }

    /// <summary>Whether this process may make symbolic links, which Windows does not let everyone do.</summary>
    private bool CanLink()
    {
        try
        {
            File.CreateSymbolicLink(PathOf("probe of links"), "nowhere");
            File.Delete(PathOf("probe of links"));
            return true;
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return false;
        }
    }

    [Fact]
    public void MakesLinksAndTreatsThemAsWhatTheyAre()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        File.WriteAllText(PathOf("file"), "text");
        using var program = Build(
            """
            long check(void)
            {
                char c;
                if (make_directory("inner", 0755) || symlink("file", "to file") || symlink("inner", "to inner") || symlink("none", "to none")) return 1;
                if (!leads_to("to file", "file") || !leads_to("to inner", "inner") || !leads_to("to none", "none") || symlink("file", "to none") != -17) return 2;
                if (read_from(open_at("to file", 0), &c, 1) != 1 || c != 't' || create("to inner/new", 0, 0644) || access("inner/new", 0)) return 3;
                if (open_at("to none", 0) != -2 || access("to none", 0) != -2 || create("to none", 0200, 0644) != -17) return 4;

                // What is done to a link's name is done to the link, whatever it leads to
                if (rmdir("to inner") != -20 || rename("to inner", "moved") || !leads_to("moved", "inner") || rename("moved", "to file") || !leads_to("to file", "inner")) return 5;
                if (rename("file", "to file") || leads_to("to file", "inner") || access("inner/new", 0) || rename("to file", "file")) return 6;
                if (symlink("inner", "to inner") || unlink("to inner") || unlink("to none") || access("inner/new", 0) || unlink("inner/new") || rmdir("inner")) return 7;
                return symlink("file", "none/link") != -2 || symlink("", "empty") != -2;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(["file"], Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public void KeepsADirectoryThatIsGivenItsOwnNameOrOneInIt()
    {
        using var program = Build(
            """
            static int is_directory(const char *path) { return !CALL(79, HERE, path, &s, 0x100, 0) && (s.mode & 0170000) == 0040000; }

            long check(void)
            {
                if (make_directory("empty", 0755) || make_directory("full", 0755) || make_directory("full/inner", 0755)) return 1;
                if (rename("empty", "empty") || rename("full", "full") || rename("full/inner", "full/../full/inner")) return 2;
                if (rename("full", "full/inner") != -22 || rename("full", "full/new") != -22 || !is_directory("full/inner")) return 3;

                // To many file systems these are the same names, and it is only written otherwise
                int is_same = is_directory("FULL");
                if (is_same && (rename("full", "FULL/inner") != -22 || rename("full", "FULL/new") != -22 || !is_directory("full/inner"))) return 4;
                if (rename("empty", "EMPTY") || rename("full", "FULL") || rename("FULL/inner", "FULL/INNER")) return 5;
                if (is_same && (rename("empty", "EMPTY") || rename("full/INNER", "FULL/INNER"))) return 6;

                // It takes the place of an empty one, and of nothing else
                if (make_directory("other", 0755) || rename("other", "FULL") != -39 || !is_directory("other")) return 7;
                return rename("FULL", "other") || rename("other", "EMPTY");
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(["EMPTY", "INNER"], Directory.EnumerateDirectories(_directory, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void KeepsAFileAndALinkThatAreGivenTheirOwnNamesWrittenOtherwise()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        using var program = Build(
            """
            long check(void)
            {
                if (create("file", 0, 0644) || make_directory("inner", 0755) || symlink("file", "to file") || symlink("inner", "to inner")) return 1;
                if (rename("to file", "to file") || rename("to inner", "to inner") || rename("to inner", "inner") != -21) return 2;
                if (rename("file", "FILE") || rename("to file", "TO FILE") || rename("to inner", "TO INNER")) return 3;
                return !leads_to("TO FILE", "file") || !leads_to("TO INNER", "inner");
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(["FILE", "TO FILE", "TO INNER", "inner"], Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void KeepsBothDirectoriesWhereOneCannotTakeThePlaceOfTheOther()
    {
        using var program = Build(
            """
            // (Windows gives no other name to a directory with a file in it that is open)
            long check(void)
            {
                const char *empty = access("EMPTY", 0) ? "empty" : "EMPTY";
                if (make_directory("used", 0755)) return 1;
                long fd = open_at("used/file", 0102);
                if (fd < 0) return 2;
                if (rename("used", empty) == 0) return access("used", 0) != -2 || access("empty/file", 0);
                return access("used/file", 0) || access("empty", 0) ? 3 : close_it(fd);
            }
            """);
        var empty = Directory.CreateDirectory(PathOf("empty"));
        if (OperatingSystem.IsWindows())
        {
            empty.Attributes |= FileAttributes.Hidden;
        }

        Assert.Equal(0, program.Call<long>("check"));

        // What is still there is what it was, its name included, and nothing is left over
        bool isRenamed = !Directory.Exists(PathOf("used"));
        Assert.Equal(
            isRenamed ? ["empty"] : ["empty", "used"],
            Directory.EnumerateDirectories(_directory).Select(Path.GetFileName).Order(),
            isRenamed ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Assert.True(!OperatingSystem.IsWindows() || isRenamed || new DirectoryInfo(PathOf("empty")).Attributes.HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public void KeepsALinkWhereAFileCannotTakeItsPlace()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        using var program = Build(
            """
            // The way to the file is through the link whose name it is to have: Linux does that, and Windows need not
            long check(void)
            {
                if (make_directory("inner", 0755) || create("inner/file", 0, 0644) || symlink("inner", "way")) return 1;
                if (rename("way/file", "way") == 0) return access("inner/file", 0) != -2 || leads_to("way", "inner") || access("way", 0);
                return access("inner/file", 0) || !leads_to("way", "inner") ? 2 : 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal(["inner", "way"], Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void ChangesNoModeWhereALinkLeadsToNothing()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        using var program = Build(
            """
            long check(long of_directories)
            {
                if (make_directory("inner", 0755) || symlink("inner", "way") || symlink("round", "round")) return 1;
                if (chmod("round", 0644) != -40) return 2;

                // Windows has links to directories as something of their own, which lead to no file
                if (rmdir("inner") || create("inner", 0, 0644)) return 3;
                return chmod("way", 0600) == (of_directories ? -20 : 0) ? 0 : 4;
            }
            """);
        Assert.Equal(0, program.Call<long>("check", OperatingSystem.IsWindows() ? 1L : 0));
    }

    [Fact]
    public void MakesNoLinkThatLeavesTheRoot()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        Directory.CreateDirectory(PathOf("root"));
        File.WriteAllText(PathOf("secret"), "secret");
        const string Source =
            """
            long up(void) { return symlink("../secret", "up"); }
            long inside(void) { return make_directory("inner", 0755) || symlink("inner/../../secret", "inside") == 0; }
            long absolute(void) { return symlink("/tmp", "absolute"); }
            """;
        using var program = Build(Source, PathOf("root"));

        // (EPERM, by which a program knows that a file system has no such links)
        Assert.Equal((-1, 0, -1), (program.Call<long>("up"), program.Call<long>("inside"), program.Call<long>("absolute")));
        Assert.Equal(["inner"], Directory.EnumerateFileSystemEntries(PathOf("root")).Select(Path.GetFileName));

        // One whose root is that of the system has nothing to leave
        using var free = Build(Source, LinuxSyscallHost.FileSystemRoot);
        free.Host.CurrentDirectory = OperatingSystem.IsWindows() ? "/" + PathOf("root").Replace('\\', '/') : PathOf("root");
        Assert.Equal((0, 0), (free.Call<long>("up"), free.Call<long>("absolute")));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(PathOf("root"), "up")));
    }

    [Fact]
    public void GivesAFileAnotherName()
    {
        File.WriteAllText(PathOf("file"), "text");
        using var program = Build(
            """
            long check(void)
            {
                if (make_directory("inner", 0755) || link("file", "inner/other", 0) || CALL(79, HERE, "inner/other", &s, 0, 0)) return 1;
                if (link("file", "inner/other", 0) != -17 || link("none", "new", 0) != -2 || link("file", "none/new", 0) != -2 || link("inner", "new", 0) != -1) return 2;
                if (link("file", "new", 1) != -22) return 3;
                long fd = open_at("inner/other", 02001);
                return write_to(fd, " and more") != 9 || close_it(fd) || unlink("file");
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal("text and more", File.ReadAllText(PathOf("inner/other")));
    }

    [Fact]
    public void GivesTheFileAnotherNameThatALinkLeadsTo()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        File.WriteAllText(PathOf("file"), "text");
        using var program = Build(
            """
            long check(void)
            {
                if (symlink("file", "to file") || symlink("to file", "to link") || symlink("none", "to none")) return 1;

                // (AT_SYMLINK_FOLLOW)
                if (link("to link", "other", 0x400) || leads_to("other", "to file") || leads_to("other", "file")) return 2;
                if (link("to none", "new", 0x400) != -2) return 3;

                // Without it the link is meant, where the file system lets that have two names
                if (link("to file", "same link", 0) == 0 && !leads_to("same link", "file")) return 4;
                return unlink("file");
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal("text", File.ReadAllText(PathOf("other")));
    }

    [Fact]
    public void APathThatEndsInASlashIsThatOfADirectory() => Assert.Equal(
        """
        file/     20 20 21 21 20 20 20 20 20 20 20 20 20 20 20 20 20 17 17 17 20 20 20 20  2
        file//    20 20 21 21 20 20 20 20 20 20 20 20 20 20 20 20 20 17 17 17 20 20 20 20  2
        file/.    20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20
        dir/       0 21 21 21  0  0  0  0  0  0 22 21  0  0  0 21  0 17 17 17  1  0 20  0  2
        new/       2  2 21 21  2  2  2  2  2  2  2  2  2  2  2  2  2  0  2  2  2  2 20  0  2
        new/.      2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2
        none/new/  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2
        file/new/ 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20 20
        """,
        AnswersTo(["file/", "file//", "file/.", "dir/", "new/", "new/.", "none/new/", "file/new/"], withLinks: false));

    [Fact]
    public void ASlashAfterALinkIsOfWhatItLeadsTo()
    {
        Assert.SkipUnless(CanLink(), "This user may not make symbolic links.");
        Assert.Equal(
            """
            link/     20 20 21 21 20 20 20 20 20 20 20 20 20 20 20 20 20 17 17 17 20 20 20 20  2
            way/       0 21 21 21  0  0  0  0  0  0 22 21  0  0  0 20 20 17 17 17  1 20 20 20  2
            lost/      2  2 21 21  2  2  2  2  2  2  2  2  2  2  2 20 20 17 17 17  2 20 20 20  2
            way/.      0 21 21 17  0  0  0  0  0  0 22 21  0  0  0 21 22 17 17 17  1 16 16 16 16
            lost/new   2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2  2
            """,
            AnswersTo(["link/", "way/", "lost/", "way/.", "lost/new"], withLinks: true));
    }

    /// <summary>A link that another process puts in the place of a file just as that is opened is not followed either (<c>O_NOFOLLOW</c>).</summary>
    [Fact]
    public async Task DoesNotFollowALinkThatComesInTheLastMoment()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows is not asked to look at links as it opens a file.");
        using var program = Build(
            """
            static long links, followed;
            long check(long times)
            {
                char byte;
                for (long i = 0; i < times; i++) {
                    long fd = open_at("name", 0100000);
                    if (fd == -40) { links++; continue; }
                    if (fd < 0 || read_from(fd, &byte, 1) != 1 || close_it(fd)) return 1;
                    followed += byte == 'x';
                }
                return 0;
            }
            long links_seen(void) { return links; }
            long links_followed(void) { return followed; }
            """);
        File.WriteAllText(PathOf("name"), "file");
        File.WriteAllText(PathOf("other"), "x");
        using var isOver = new CancellationTokenSource();
        var exchange = OwnThread.Run(() =>
        {
            while (!isOver.IsCancellationRequested)
            {
                File.CreateSymbolicLink(PathOf("next"), "other");
                File.Move(PathOf("next"), PathOf("name"), overwrite: true);
                File.WriteAllText(PathOf("next"), "file");
                File.Move(PathOf("next"), PathOf("name"), overwrite: true);
            }
        });

        // (as often as it takes to see both: on a busy machine one of the two may stay for all of a second)
        const long Times = 50_000;
        long result = 0, rounds = 0;
        for (var time = Stopwatch.StartNew(); rounds == 0 || (time.Elapsed < TimeSpan.FromSeconds(30) && result == 0 && SeesOneOnly());)
        {
            (result, rounds) = (program.Call<long>("check", Times), rounds + 1);
        }

        await isOver.CancelAsync();
        await exchange;
        Assert.Equal((0, 0), (result, program.Call<long>("links_followed")));
        Assert.False(SeesOneOnly(), $"{program.Call<long>("links_seen")} links in {rounds} times {Times}");

        bool SeesOneOnly()
        {
            long links = program.Call<long>("links_seen");
            return links == 0 || links == rounds * Times;
        }
    }

    /// <summary>
    /// What each call that takes a path answers to some, each asked with the same files there: 0 or the error's number.
    /// (What is expected is what Linux says.)
    /// </summary>
    private string AnswersTo(string[] paths, bool withLinks)
    {
        // open to read, to write, with O_CREAT, with O_EXCL too, with O_NOFOLLOW, with O_DIRECTORY; stat, lstat, access,
        // chdir, readlink, truncate, chmod, utimensat, the same of a link itself; unlink, rmdir, mkdir, symlink, link to
        // the path and from it; rename from the path, and to it a file, a directory, and nothing
        const int Calls = 25;
        using var program = Build(
            $$"""
            static const char *paths[] = { {{string.Join(", ", paths.Select(static path => $"\"{path}\""))}} };
            static long opened(long fd) { return fd < 0 ? fd : close_it(fd); }
            static long is_directory(const char *path, long flags) { long error = CALL(79, HERE, path, &s, flags, 0); return error ? error : (s.mode & 0170000) == 0040000 ? 0 : -999; }
            static long enter(const char *path) { long error = CALL(49, path, 0, 0, 0, 0); return error ? error : CALL(49, "..", 0, 0, 0, 0); }
            static long read_link(const char *path) { char found[100]; return CALL(78, HERE, path, found, sizeof found, 0); }

            long make(long with_links)
            {
                static const char *names[] = { "file", "link", "way", "lost", "new", "made" };
                for (int i = 0; i < 6; i++) if (unlink(names[i]) == -21) rmdir(names[i]);
                rmdir("dir");
                if (create("file", 0, 0644) || make_directory("dir", 0755)) return 1;
                return with_links && (symlink("file", "link") || symlink("dir", "way") || symlink("nowhere", "lost"));
            }

            long answer(long which, long call)
            {
                static const long times[] = { 1, 0, 2, 0 };
                const char *path = paths[which];
                switch (call)
                {
                    case 0: return opened(open_at(path, 0));
                    case 1: return opened(open_at(path, 01));
                    case 2: return opened(open_at(path, 0101));
                    case 3: return opened(open_at(path, 0301));
                    case 4: return opened(open_at(path, 0100000));
                    case 5: return opened(open_at(path, 040000));
                    case 6: return is_directory(path, 0);
                    case 7: return is_directory(path, 0x100);
                    case 8: return access(path, 0);
                    case 9: return enter(path);
                    case 10: return read_link(path);
                    case 11: return truncate(path, 0);
                    case 12: return chmod(path, 0700);
                    case 13: return set_times(HERE, path, times, 0);
                    case 14: return set_times(HERE, path, times, 0x100);
                    case 15: return unlink(path);
                    case 16: return rmdir(path);
                    case 17: return make_directory(path, 0755);
                    case 18: return symlink("file", path);
                    case 19: return link("file", path, 0);
                    case 20: return link(path, "made", 0);
                    case 21: return rename(path, "made");
                    case 22: return rename("file", path);
                    case 23: return rename("dir", path);
                    default: return rename("nothing", path);
                }
            }
            """);
        return string.Join('\n', paths.Select((path, which) => path.PadRight(9) + string.Concat(Enumerable.Range(0, Calls).Select(call =>
        {
            Assert.Equal(0, program.Call<long>("make", withLinks ? 1L : 0L));
            return $" {-program.Call<long>("answer", (long)which, (long)call),2}";
        }))));
    }

    [Fact]
    public void ServesTheCLibrary()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/file.h>
            #include <sys/stat.h>
            #include <sys/time.h>
            #include <sys/xattr.h>
            #include <unistd.h>
            #include <utime.h>
            int main(void)
            {
                struct stat a, b;
                umask(022);
                int fd = open("/file", O_RDWR | O_CREAT, 0666);
                if (fd < 0 || umask(022) != 022 || chmod("/file", 0444) || fchmod(fd, 0644) || fchmodat(AT_FDCWD, "/file", 0444, 0)) return 1;
                if (stat("/file", &a) || (a.st_mode & 07777) != 0444 || chmod("/file", 0644)) return 2;
                if (utime("/file", &(struct utimbuf){ 1000, 2000 }) || stat("/file", &a) || a.st_atime != 1000 || a.st_mtime != 2000) return 3;
                if (utimes("/file", (struct timeval[]){ { 3000, 5 }, { 4000, 6 } }) || stat("/file", &a) || a.st_atim.tv_nsec != 5000 || a.st_mtim.tv_nsec != 6000) return 4;
                if (futimens(fd, NULL) || utimensat(AT_FDCWD, "/file", NULL, 0) || stat("/file", &a) || a.st_mtime < 1000000000) return 5;
                if (truncate("/file", 100) || link("/file", "/hard") || stat("/hard", &b) || b.st_size != 100) return 6;
                if (flock(fd, LOCK_EX | LOCK_NB) || flock(fd, LOCK_UN)) return 7;

                // All is the program's user's, who can give it to nobody else
                if (getgroups(0, NULL) || chown("/file", getuid(), getgid()) || fchown(fd, -1, getgid()) || fchownat(fd, "", getuid(), -1, AT_EMPTY_PATH)) return 9;
                if (chown("/file", 0, -1) != -1 || errno != EPERM || fchown(fd, -1, 0) != -1 || errno != EPERM) return 10;
                if (symlink("none", "/link") || lchown("/link", getuid(), -1) || chown("/link", getuid(), -1) != -1 || errno != ENOENT) return 11;

                // (what a copy of a file asks for after its mode and its times, and goes on without where there are none)
                errno = 0;
                if (listxattr("/file", NULL, 0) != -1 || errno != ENOTSUP || fsetxattr(fd, "user.name", "value", 5, 0) != -1 || errno != ENOTSUP) return 8;
                return unlink("/file") || unlink("/hard") || unlink("/link");
            }
            """, model);
        program.Host.RootDirectory = _directory;
        Assert.Equal(0, program.Run());
        Assert.Empty(program.Logged);
        Assert.Empty(program.Warnings);
    }
}

public sealed class IsolatedFileAttributeTests() : FileAttributeTests(AddressModel.Isolated);

public sealed class HostAddressFileAttributeTests() : FileAttributeTests(AddressModel.Host);
