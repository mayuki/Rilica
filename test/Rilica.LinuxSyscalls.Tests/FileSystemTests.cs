using System.Text;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// What a program asks of a file system and has it do beside opening, reading and writing: how much room there is, a pipe with a
/// name, a file without one, a copy from one file to another, and a directory of a descriptor to be in.
/// </summary>
public abstract class FileSystemTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-file-systems-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string PathOf(string name) => Path.Combine(_directory, name);

    /// <summary>What a file has while the program has it open, which Windows lets one read who lets others write.</summary>
    private byte[] ReadBytes(string name)
    {
        using var file = new FileStream(PathOf(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] content = new byte[file.Length];
        file.ReadExactly(content);
        return content;
    }

    private string ReadText(string name) => Encoding.UTF8.GetString(ReadBytes(name));

    private const string Calls =
        """
        struct file_system { long type, block; unsigned long blocks, free, available, files, free_files; int id[2]; long longest, fragment, flags, spare[4]; };
        static struct file_system f;
        static long of_path(const char *path) { return CALL(43, path, &f, 0, 0, 0); }
        static long of_descriptor(long fd) { return CALL(44, fd, &f, 0, 0, 0); }
        static long make(const char *path, long mode) { return CALL(33, HERE, path, mode, 0, 0); }
        static long make_directory(const char *path) { return CALL(34, HERE, path, 0755, 0, 0); }
        static long pipe_ends(int *ends) { return CALL(59, ends, 0, 0, 0, 0); }
        static long place(long fd) { return CALL(62, fd, 0, 1, 0, 0); }
        static long go_to(long fd, long to) { return CALL(62, fd, to, 0, 0, 0); }
        static long copy(long from, long *at, long to, long *at_to, long count, long flags) { return __rilica_syscall(285, from, (long)at, to, (long)at_to, count, flags); }
        static int reads(long fd, long at, const char *text)
        {
            char found[100];
            long length = CALL(67, fd, found, sizeof found, at, 0);
            if (length != length_of(text)) return 0;
            for (long i = 0; i < length; i++) if (found[i] != text[i]) return 0;
            return 1;
        }

        """;

    private LinuxProgram Build(string source)
    {
        var program = LinuxProgram.BuildFreestanding($"#define NOWHERE {LinuxProgram.NoAddress(model)}L\n" + Calls + source, model);
        program.Host.RootDirectory = _directory;
        return program;
    }

    [Fact]
    public void TellsTheRoomOfAFileSystem()
    {
        using var program = Build(
            """
            long blocks_of(long by_path)
            {
                long fd = open_at("file", 0102);
                if (fd < 0 || (by_path ? of_path("/file") : of_descriptor(fd)) || close_it(fd)) return -1;
                if (f.type == 0 || f.block <= 0 || f.fragment <= 0 || f.free > f.blocks || f.available > f.blocks || f.longest < 200) return -2;
                return f.blocks * f.fragment;
            }
            long of_directory(void)
            {
                if (of_path("/")) return -1;
                struct file_system one = f;
                long fd = open_at("/", 0);
                return of_descriptor(fd) || f.type != one.type || f.blocks != one.blocks || f.block != one.block || f.id[0] != one.id[0];
            }
            """);

        // (what .NET says is the same but for how it rounds, and what a quota leaves the user)
        long size = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(_directory)! : _directory).TotalSize;
        Assert.InRange(program.Call<long>("blocks_of", 1L), size - (size >> 6), size + (size >> 6));
        Assert.Equal(program.Call<long>("blocks_of", 1L), program.Call<long>("blocks_of", 0L));
        Assert.Equal(0, program.Call<long>("of_directory"));
        Assert.Empty(program.Logged);
    }

    [Fact]
    public void SaysWhatHasNoRoom()
    {
        using var program = Build(
            """
            long of_nothing(void) { return of_path("/none") * 100 + of_path("/none/none"); }
            long of_a_file_as_a_directory(void) { return close_it(open_at("file", 0102)) || of_path("/file/") != -20 ? 1 : of_path("/file/none"); }
            long of_no_descriptor(void) { return of_descriptor(77); }
            long of_no_place(void) { return CALL(43, "/", NOWHERE, 0, 0, 0); }
            long type_of_pipe(void) { int ends[2]; return pipe_ends(ends) || of_descriptor(ends[1]) ? -1 : f.type; }
            long type_of_counter(void) { long fd = CALL(19, 0, 0, 0, 0, 0); return fd < 0 || of_descriptor(fd) || f.blocks ? -1 : f.type; }
            """);
        Assert.Equal((-202, -20, -9), (program.Call<long>("of_nothing"), program.Call<long>("of_a_file_as_a_directory"), program.Call<long>("of_no_descriptor")));
        Assert.Equal((0x50495045, 0x09041934), (program.Call<long>("type_of_pipe"), program.Call<long>("type_of_counter")));
        Assert.Equal(-14, program.Call<long>("of_no_place"));
    }

    [Fact]
    public void GoesToTheDirectoryOfADescriptor()
    {
        using var program = Build(
            """
            static char name[100];
            long check(void)
            {
                if (make_directory("inner") || make_directory("inner/more")) return 1;
                long directory = open_at("inner/more", 0), top = open_at("/", 0), file = open_at("inner/more/file", 0102);
                if (CALL(50, directory, 0, 0, 0, 0) || CALL(17, name, 100, 0, 0, 0) != 12 || name[11] != 0 || name[7] != 'm') return 2;
                if (open_at("file", 0) < 0 || open_at("../more/file", 0) < 0) return 3;
                if (CALL(50, file, 0, 0, 0, 0) != -20 || CALL(50, 77, 0, 0, 0, 0) != -9) return 4;
                return CALL(50, top, 0, 0, 0, 0) || open_at("inner", 0) < 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void MakesAPipeWithAName()
    {
        using var program = Build(
            """
            struct stat { unsigned long device, number; unsigned mode, links, user, group; unsigned long rdev, pad; long size; int block, pad2; long blocks; long times[6]; int unused[2]; };
            long made(void) { return make("pipe", 010600); }
            long check(void)
            {
                static struct stat s;
                static char text[10];
                if (CALL(79, HERE, "pipe", &s, 0x100, 0) || s.mode != 010600 || make("pipe", 010600) != -17) return 1;

                // (one that is opened to be read and written waits for nobody)
                long fd = open_at("pipe", 2);
                return fd < 0 || write_to(fd, "through") != 7 || read_from(fd, text, 10) != 7 || text[6] != 'h' || of_descriptor(fd) || f.type == 0x50495045 ? 2 : 0;
            }
            """);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(-1, program.Call<long>("made"));
            return;
        }

        Assert.Equal(0, program.Call<long>("made"));
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void MakesFilesOfOtherKindsAsTheUserMay()
    {
        using var program = Build(
            """
            long check(void)
            {
                // (without a kind it is a file)
                if (make("file", 0600) || make("other", 0100600) || open_at("file", 2) < 0 || open_at("other", 2) < 0) return 1;
                if (make("file", 0100600) != -17 || make("/", 0100600) != -17 || make("none/file", 0100600) != -2 || make("file/none", 0100600) != -20) return 2;
                if (make("slash/", 0100600) != -2 || make("directory", 040700) != -1 || make("strange", 030600) != -22) return 3;
                return make("device", 020600) != -1 || make("block", 060600) != -1 || open_at("device", 0) != -2;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void CopiesFromOneFileToAnother()
    {
        using var program = Build(
            """
            long check(void)
            {
                long from = open_at("from", 0102), to = open_at("to", 0102), at = 2, at_to = 1;
                if (write_to(from, "0123456789") != 10 || go_to(from, 0)) return 1;

                // From and to the places of the files, which move on, up to the end
                if (copy(from, 0, to, 0, 4, 0) != 4 || place(from) != 4 || place(to) != 4 || copy(from, 0, to, 0, 100, 0) != 6 || copy(from, 0, to, 0, 100, 0) != 0) return 2;
                if (!reads(to, 0, "0123456789")) return 3;

                // From and to those that are given, which move on instead
                if (copy(from, &at, to, &at_to, 3, 0) != 3 || at != 5 || at_to != 4 || place(from) != 10 || place(to) != 10 || !reads(to, 0, "0234456789")) return 4;

                // Within one file, where the two do not touch
                at = 0; at_to = 10;
                if (copy(from, &at, from, &at_to, 5, 0) != 5 || !reads(from, 0, "012345678901234")) return 5;
                at = 0; at_to = 3;
                return copy(from, &at, from, &at_to, 5, 0) == -22 && at == 0 ? 0 : 6;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal("0234456789", ReadText("to"));
    }

    [Fact]
    public void CopiesALargeFileWhole()
    {
        byte[] content = new byte[5_000_001];
        new Random(1).NextBytes(content);
        File.WriteAllBytes(PathOf("from"), content);
        using var program = Build(
            """
            long check(void)
            {
                long from = open_at("from", 0), to = open_at("to", 0102), total = 0, done;
                while ((done = copy(from, 0, to, 0, 1L << 40, 0)) > 0) total += done;
                return done < 0 ? done : total;
            }
            """);
        Assert.Equal(content.Length, program.Call<long>("check"));
        Assert.Equal(content, ReadBytes("to"));
    }

    [Fact]
    public void SaysWhatCannotBeCopied()
    {
        using var program = Build(
            """
            long check(void)
            {
                int ends[2];
                long fd = open_at("file", 0102), reading = open_at("file", 0), writing = open_at("file", 1), appending = open_at("file", 02002), directory = open_at("/", 0), minus = -1;
                if (pipe_ends(ends) || write_to(fd, "text") != 4) return 1;
                if (copy(77, 0, fd, 0, 1, 0) != -9 || copy(fd, 0, 77, 0, 1, 1) != -9 || copy(reading, 0, fd, 0, 1, 1) != -22) return 2;
                if (copy(directory, 0, fd, 0, 1, 0) != -21 || copy(reading, 0, directory, 0, 1, 0) != -21) return 3;
                if (copy(ends[0], 0, fd, 0, 1, 0) != -22 || copy(reading, 0, ends[1], 0, 1, 0) != -22) return 4;
                if (copy(writing, 0, fd, 0, 1, 0) != -9 || copy(reading, 0, reading, 0, 1, 0) != -9 || copy(reading, 0, appending, 0, 1, 0) != -9) return 5;
                long last = 0x7fffffffffffffff;
                if (copy(reading, &last, fd, 0, 100, 0) != 0) return 6;
                return copy(reading, &minus, fd, 0, 1, 0) != -75 || copy(reading, 0, fd, 0, 0, 0) || copy(reading, (long *)NOWHERE, fd, 0, 1, 0) != -14;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void HasFilesWithoutANameInMemory()
    {
        using var program = Build(
            """
            static long create(const char *name, long flags) { return CALL(279, name, flags, 0, 0, 0); }
            static char longest[251];
            long check(void)
            {
                long fd = create("memory", 3), other = create("memory", 0);
                if (fd < 0 || other < 0 || other == fd || CALL(25, fd, 1, 0, 0, 0) != 1 || CALL(25, other, 1, 0, 0, 0) != 0) return 1;
                if (write_to(fd, "in memory") != 9 || !reads(fd, 0, "in memory") || CALL(46, fd, 2, 0, 0, 0) || !reads(fd, 0, "in") || !reads(other, 0, "")) return 2;

                // One more descriptor is of the same file
                long same = CALL(23, fd, 0, 0, 0, 0);
                if (go_to(fd, 0) || place(same) != 0 || !reads(same, 0, "in")) return 3;
                char *page = (char *)__rilica_syscall(222, 0, 4096, 3, 1, fd, 0);
                if ((long)page > 0 ? page[1] != 'n' : (long)page != -19) return 4;

                for (int i = 0; i < 250; i++) longest[i] = 'x';
                if (create(longest, 0) != -22 || create("flags", 0x100) != -22 || create((char *)NOWHERE, 0) != -14) return 5;
                longest[249] = 0;
                return create(longest, 0) < 0 || close_it(fd) || !reads(same, 0, "in") ? 6 : 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    /// <summary>A file in memory is in no directory, and no mask takes anything from its mode.</summary>
    [Fact]
    public void LetsEverybodyHaveAFileInMemory()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows keeps of a mode whether a file may be written.");
        using var program = Build(
            """
            long check(void)
            {
                static struct { long device, number; int mode, rest[27]; } status;
                return CALL(80, CALL(279, "mode", 0, 0, 0, 0), &status, 0, 0, 0) ? -1 : status.mode & 0666;
            }
            """);
        Assert.Equal(0x1b6, program.Call<long>("check"));
    }

    [Fact]
    public void SealsAFileInMemoryWhereTheSystemDoes()
    {
        using var program = Build(
            """
            long check(void)
            {
                long fd = CALL(279, "sealed", 2, 0, 0, 0), file = open_at("file", 0102);
                if (CALL(25, file, 1034, 0, 0, 0) != -22 || CALL(25, 77, 1034, 0, 0, 0) != -9) return 1;
                if (CALL(25, fd, 1034, 0, 0, 0) == -22) return CALL(25, fd, 1033, 4, 0, 0) == -22 ? 100 : 2;
                return CALL(25, fd, 1034, 0, 0, 0) || CALL(25, fd, 1033, 4, 0, 0) || CALL(25, fd, 1034, 0, 0, 0) != 4 || write_to(fd, "more") != -1 ? 3 : 0;
            }
            """);
        Assert.Equal(OperatingSystem.IsLinux() ? 0 : 100, program.Call<long>("check"));
    }

    [Fact]
    public void HasWhatWasWrittenKept()
    {
        using var program = Build(
            """
            struct vector { const char *start; long length; };
            long check(void)
            {
                int ends[2];
                long fd = open_at("file", 0102), reading = open_at("file", 0), writing = open_at("file", 1), directory = open_at("/", 0);
                char text[10];
                struct vector out = { "written", 7 }, in = { text, 10 };
                if (pipe_ends(ends) || write_to(fd, "text") != 4 || CALL(81, 0, 0, 0, 0, 0) || CALL(267, reading, 0, 0, 0, 0) || CALL(267, directory, 0, 0, 0, 0)) return 1;
                if (CALL(267, 77, 0, 0, 0, 0) != -9) return 2;

                // What is read ahead is nothing that a program sees
                if (CALL(213, reading, 0, 10, 0, 0) || CALL(213, writing, 0, 10, 0, 0) != -9 || CALL(213, 77, 0, 10, 0, 0) != -9 || CALL(213, ends[0], 0, 10, 0, 0) != -22 || CALL(213, directory, 0, 10, 0, 0) != -22) return 3;

                // At a place, or at the file's own, and with nothing that is asked for besides
                if (__rilica_syscall(287, fd, (long)&out, 1, 1, 0, 0) != 7 || place(fd) != 4 || __rilica_syscall(287, fd, (long)&out, 1, -1, 0, 0) != 7 || place(fd) != 11) return 4;
                if (__rilica_syscall(286, reading, (long)&in, 1, 9, 0, 0) != 2 || text[1] != 'n' || __rilica_syscall(286, reading, (long)&in, 1, -1, 0, 0) != 10 || place(reading) != 10) return 5;
                return __rilica_syscall(286, reading, (long)&in, 1, 0, 0, 0x1000) != -95 || __rilica_syscall(287, 77, (long)&in, 1, 0, 0, 0) != -9;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal("twriwritten", ReadText("file"));
        Assert.Empty(program.Logged);
    }

    [Fact]
    public void AreCalledByTheFunctionsOfTheLibrary()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <string.h>
            #include <sys/mman.h>
            #include <sys/stat.h>
            #include <sys/statvfs.h>
            #include <sys/vfs.h>
            #include <unistd.h>
            int main(void)
            {
                char text[10];
                struct statfs fs;
                struct statvfs vfs;
                int from = open("/from", O_RDWR | O_CREAT, 0600), to = memfd_create("to", MFD_CLOEXEC), directory = open("/", O_RDONLY | O_DIRECTORY);
                if (statfs("/", &fs) || fstatfs(from, &fs) || statvfs("/", &vfs) || fstatvfs(from, &vfs) || vfs.f_frsize != fs.f_frsize || vfs.f_blocks != fs.f_blocks || vfs.f_namemax < 200) return 1;
                if (write(from, "text", 4) != 4 || lseek(from, 0, SEEK_SET) || copy_file_range(from, NULL, to, NULL, 10, 0) != 4 || pread(to, text, 10, 0) != 4 || memcmp(text, "text", 4)) return 2;
                if (fchdir(directory) || syncfs(from) || readahead(from, 0, 4)) return 3;
                sync();
                return mkfifo("/pipe", 0600) && errno != EPERM ? 4 : 0;
            }
            """, model);
        program.Host.RootDirectory = _directory;
        Assert.Equal(0, program.Run());
        Assert.Empty(program.Logged);
        Assert.Empty(program.Warnings);
    }
}

public sealed class IsolatedFileSystemTests() : FileSystemTests(AddressModel.Isolated);

public sealed class HostAddressFileSystemTests() : FileSystemTests(AddressModel.Host);
