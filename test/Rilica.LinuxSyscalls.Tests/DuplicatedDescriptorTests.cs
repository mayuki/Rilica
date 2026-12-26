using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Several descriptors of what was opened once (<c>dup</c>, <c>dup2</c>, <c>dup3</c>, <c>fcntl</c> with <c>F_DUPFD</c>):
/// they have the place in the file and its flags in common, and it stays open until the last of them is closed.
/// </summary>
public abstract class DuplicatedDescriptorTests(AddressModel model) : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-dup-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private LinuxProgram Build(string source)
    {
        var program = LinuxProgram.BuildFreestanding(
            """
            static long dup(long fd) { return CALL(23, fd, 0, 0, 0, 0); }
            static long dup3(long fd, long to, long flags) { return CALL(24, fd, to, flags, 0, 0); }
            static long control(long fd, long command, long argument) { return CALL(25, fd, command, argument, 0, 0); }
            static long place(long fd) { return CALL(62, fd, 0, 1, 0, 0); }

            """ + source, model);
        program.Host.RootDirectory = _directory;
        return program;
    }

    [Fact]
    public void AreOfOnePlaceInTheFile()
    {
        File.WriteAllText(Path.Combine(_directory, "file"), "0123456789");
        using var program = Build(
            """
            long check(void)
            {
                char c = 0;
                long first = open_at("file", 2), second = dup(first);
                if (second != first + 1 || CALL(62, first, 3, 0, 0, 0) != 3 || read_from(second, &c, 1) != 1 || c != '3' || place(first) != 4) return 1;

                // (O_APPEND, of the file that is open and not of the descriptor)
                if (control(second, 4, 02000) || control(first, 3, 0) != (2 | 02000) || write_to(first, "ab") != 2 || place(second) != 12) return 2;

                // One of them is closed, and the other goes on
                if (close_it(first) || read_from(first, &c, 1) != -9 || CALL(62, second, 5, 0, 0, 0) != 5 || read_from(second, &c, 1) != 1 || c != '5') return 3;
                if (close_it(second) || read_from(second, &c, 1) != -9) return 4;
                return 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal("0123456789ab", File.ReadAllText(Path.Combine(_directory, "file")));
        if (OperatingSystem.IsWindows())
        {
            // The file is closed with the last of them, as only Windows tells
            using var alone = new FileStream(Path.Combine(_directory, "file"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    [Fact]
    public void HaveTheNumbersThatAreAskedFor()
    {
        File.WriteAllText(Path.Combine(_directory, "one"), "1");
        File.WriteAllText(Path.Combine(_directory, "two"), "2");
        using var program = Build(
            """
            static char read_one(long fd) { char c = 0; CALL(67, fd, &c, 1, 0, 0); return c; }
            long check(void)
            {
                long one = open_at("one", 0), two = open_at("two", 0);
                if (one != 3 || two != 4) return 1;

                // The first that is free, from a number on where one is named (F_DUPFD, F_DUPFD_CLOEXEC)
                if (control(one, 0, 0) != 5 || control(one, 0, 20) != 20 || control(one, 1030, 20) != 21 || read_one(21) != '1') return 2;
                if (close_it(5) || dup(two) != 5 || read_one(5) != '2' || close_it(10) != -9) return 3;

                // One that is open is closed for it
                if (dup3(one, 5, 02000000) != 5 || read_one(5) != '1' || read_one(two) != '2' || dup3(two, 100, 0) != 100 || read_one(100) != '2') return 4;

                // What is wrong: the same number, flags there are none of, what is not open, and numbers that no descriptor has
                if (dup3(one, one, 0) != -22 || dup3(one, 6, 1) != -22 || dup3(50, 6, 0) != -9 || dup(50) != -9 || control(50, 0, 0) != -9) return 5;
                if (dup3(one, -1, 0) != -9 || dup3(one, 1L << 30, 0) != -9 || control(one, 0, -1) != -22 || control(one, 0, 1L << 30) != -22) return 6;
                return read_one(one) == '1' && read_one(two) == '2' ? 0 : 7;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void AreClosedForAnotherProgramEachByItself()
    {
        // (FD_CLOEXEC: a program starts no other, and is told what it said)
        File.WriteAllText(Path.Combine(_directory, "file"), "");
        using var program = Build(
            """
            enum { GET = 1, SET = 2 };
            long check(void)
            {
                long first = open_at("file", 0), second = open_at("file", 02000000);
                if (control(first, GET, 0) != 0 || control(second, GET, 0) != 1) return 1;
                if (control(dup(second), GET, 0) != 0 || control(control(first, 1030, 10), GET, 0) != 1 || control(control(second, 0, 20), GET, 0) != 0) return 2;
                if (dup3(first, 30, 02000000) != 30 || control(30, GET, 0) != 1 || dup3(first, 30, 0) != 30 || control(30, GET, 0) != 0) return 3;
                if (control(first, SET, 1) || control(first, GET, 0) != 1 || control(second, SET, 0) || control(second, GET, 0) != 0) return 4;

                // The next that has the number begins anew
                return close_it(first) || open_at("file", 0) != first || control(first, GET, 0) != 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void TakeThePlaceOfAStandardStreamAndGiveItBack()
    {
        // (what a shell does for `command > file`)
        using var program = Build(
            """
            struct stat { unsigned long device, number; unsigned rest[28]; };
            long check(void)
            {
                struct stat a, b;
                long saved = control(1, 1030, 10), file = open_at("output", 0101);
                write_to(1, "before\n");
                if (saved != 10 || dup3(file, 1, 0) != 1 || close_it(file)) return 1;
                write_to(1, "into the file\n");
                write_to(saved, "beside it\n");
                if (dup3(saved, 1, 0) != 1 || CALL(80, 1, &a, 0, 0, 0) || CALL(80, saved, &b, 0, 0, 0) || a.number != b.number) return 2;
                if (close_it(saved)) return 3;
                write_to(1, "after\n");
                return 0;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
        Assert.Equal("before\nbeside it\nafter\n", program.Output);
        Assert.Equal("into the file\n", File.ReadAllText(Path.Combine(_directory, "output")));
    }

    [Fact]
    public void AreOfOneDirectory()
    {
        File.WriteAllText(Path.Combine(_directory, "file"), "");
        using var program = Build(
            """
            static char buffer[1024];
            long check(void)
            {
                long directory = open_at("/", 0), second = dup(directory);
                if (CALL(61, directory, buffer, sizeof buffer, 0, 0) <= 0 || CALL(61, second, buffer, sizeof buffer, 0, 0) != 0) return 1;
                return close_it(directory) || CALL(56, second, "file", 0, 0, 0) != directory;
            }
            """);
        Assert.Equal(0, program.Call<long>("check"));
    }

    [Fact]
    public void ServeTheCLibrary()
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <string.h>
            #include <unistd.h>
            int main(void)
            {
                char line[100];
                puts("on the terminal");
                fflush(stdout);
                int saved = dup(1);
                if (saved < 3 || !freopen("/log", "w", stdout) || fileno(stdout) != 1) return 1;
                puts("in the log");
                fflush(stdout);
                if (dup2(saved, 1) != 1 || dup2(1, 1) != 1 || close(saved) || dup2(saved, 5) != -1 || errno != EBADF) return 2;
                puts("on it again");

                // The input of a program that reads its standard input
                int fd = open("/log", O_RDONLY);
                if (dup2(fd, 0) != 0 || close(fd) || !fgets(line, sizeof line, stdin) || strcmp(line, "in the log\n")) return 3;
                FILE *f = fdopen(dup(0), "r");
                return !f || fgets(line, sizeof line, f) || fclose(f) ? 4 : 0;
            }
            """, model);
        program.Host.RootDirectory = _directory;
        Assert.Equal(0, program.Run());
        Assert.Equal("on the terminal\non it again\n", program.Output);
        Assert.Empty(program.Logged);
        Assert.Empty(program.Warnings);
    }
}

public sealed class IsolatedDuplicatedDescriptorTests() : DuplicatedDescriptorTests(AddressModel.Isolated);

public sealed class HostAddressDuplicatedDescriptorTests() : DuplicatedDescriptorTests(AddressModel.Host);
