using System.Diagnostics;
using System.Runtime.InteropServices;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// A process of the operating system's that has a file open which a program has open as well: a native program that does
/// what a test asks of it, and says what came of it. It locks and maps the file as any other program of the system
/// does, so that what it sees is what the host told the system.
/// </summary>
internal sealed class OtherProcess : IDisposable
{
    /// <summary>Whether the host has the operating system lock and map files, and tell which file is which.</summary>
    public static bool SharesFiles =>
        OperatingSystem.IsLinux() || (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64);

    /// <summary>What a test that asks another process says where it is skipped.</summary>
    public const string SharesNoFiles = "Files are locked and mapped by the operating system on Linux, and on macOS on Arm64.";

    private const string Source =
        """
        #define _GNU_SOURCE
        #include <errno.h>
        #include <fcntl.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/mman.h>
        #include <sys/stat.h>
        #include <sys/types.h>
        #include <unistd.h>
        #ifdef __linux__
        #include <sys/sysmacros.h>
        #endif

        /* An error as the program under test is told it: by its number on Linux */
        static int answer(int failed) { return !failed ? 0 : errno == EAGAIN ? -11 : -errno; }

        /* A line is a word and up to three numbers: each is answered by a line */
        int main(int argc, char **argv)
        {
            char line[256], word[32], kind;
            int fd = open(argv[1], O_RDWR | O_CREAT, 0644);
            char *mapped = NULL;
            setvbuf(stdout, NULL, _IOLBF, 0);
            printf("%d\n", fd < 0 ? -errno : (int)getpid());
            while (fgets(line, sizeof line, stdin))
            {
                long a = 0, b = 0;
                struct stat s;
                if (sscanf(line, "%31s %c %ld %ld", word, &kind, &a, &b) < 1) continue;
                struct flock lock = { .l_type = kind == 'r' ? F_RDLCK : kind == 'w' ? F_WRLCK : F_UNLCK, .l_whence = SEEK_SET, .l_start = a, .l_len = b };
                if (!strcmp(word, "lock")) printf("%d\n", answer(fcntl(fd, F_SETLK, &lock)));
                else if (!strcmp(word, "wait")) printf("%d\n", answer(fcntl(fd, F_SETLKW, &lock)));
                else if (!strcmp(word, "who"))
                {
                    int result = fcntl(fd, F_GETLK, &lock);
                    if (result) printf("%d\n", -errno);
                    else if (lock.l_type == F_UNLCK) printf("nobody\n");
                    else printf("%c %ld %ld %d\n", lock.l_type == F_RDLCK ? 'r' : 'w', (long)lock.l_start, (long)lock.l_len, (int)lock.l_pid);
                }
                else if (!strcmp(word, "map"))
                {
                    mapped = mmap(NULL, b, PROT_READ | PROT_WRITE, MAP_SHARED, fd, a);
                    printf("%d\n", mapped == MAP_FAILED ? -errno : 0);
                }
                else if (!strcmp(word, "put")) { mapped[a] = (char)b; printf("0\n"); }
                else if (!strcmp(word, "get")) printf("%d\n", mapped[a]);
                else if (!strcmp(word, "stat")) fstat(fd, &s), printf("%ld %ld %ld %ld\n", (long)major(s.st_dev), (long)minor(s.st_dev), (long)s.st_ino, (long)s.st_nlink);
                else printf("what?\n");
            }

            return 0;
        }
        """;

    private static readonly Lazy<string> s_program = new(Build);

    private readonly Process _process;

    /// <summary>Starts the process, which opens a file, and makes it where there is none.</summary>
    public OtherProcess(string path)
    {
        _process = Process.Start(new ProcessStartInfo(s_program.Value, [path])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        Assert.Equal(_process.Id, int.Parse(Read()));
    }

    public int Id => _process.Id;

    /// <summary>Has the process do something, and returns what it answers.</summary>
    public string Ask(string command)
    {
        Tell(command);
        return Read();
    }

    /// <summary>Has the process do something that it may have to wait in: <see cref="Read"/> returns what it answers then.</summary>
    public void Tell(string command)
    {
        _process.StandardInput.WriteLine(command);
        _process.StandardInput.Flush();
    }

    public string Read() => _process.StandardOutput.ReadLine() ?? throw new InvalidOperationException("The other process ended.");

    public void Dispose()
    {
        _process.StandardInput.Close();
        if (!_process.WaitForExit(TimeSpan.FromSeconds(10)))
        {
            _process.Kill();
        }

        _process.Dispose();
    }

    private static string Build()
    {
        string directory = Directory.CreateTempSubdirectory("rilica-other-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(directory, recursive: true);
        string source = Path.Combine(directory, "other.c"), program = Path.Combine(directory, "other");
        File.WriteAllText(source, Source);
        using var clang = Process.Start(new ProcessStartInfo(
            Clang.Path ?? throw new InvalidOperationException("clang was not found (PATH, or RILICA_CLANG)"),
            [.. Clang.NativeOptions, "-O1", "-w", "-o", program, source])
        {
            RedirectStandardError = true,
        })!;
        string errors = clang.StandardError.ReadToEnd();
        clang.WaitForExit();
        return clang.ExitCode == 0 ? program : throw new InvalidOperationException($"clang failed ({clang.ExitCode}):\n{errors}");
    }
}
