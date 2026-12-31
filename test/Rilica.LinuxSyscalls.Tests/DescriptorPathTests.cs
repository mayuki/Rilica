using System.Diagnostics;
using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The paths of a program's own descriptors (<c>/dev/stdout</c>, <c>/dev/fd/3</c>, <c>/proc/self/fd/3</c>), whose numbers the
/// process has for other things. The programs say what they say as built for Linux by itself.
/// </summary>
public sealed class DescriptorPathTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-descriptor-paths-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private const string Program =
        """
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <unistd.h>

        static char text[4096], name[4096];

        static const char *path(const char *directory, int number)
        {
            sprintf(name, "%s/%d", directory, number);
            return name;
        }

        static int put(const char *path, const char *text)
        {
            int fd = open(path, O_WRONLY | O_APPEND);
            if (fd < 0) return errno;
            int written = write(fd, text, strlen(text));
            return written == (int)strlen(text) ? close(fd) : -1;
        }

        static int is(const char *path, int fd)
        {
            struct stat one, other;
            return stat(path, &one) ? -errno : !fstat(fd, &other) && one.st_ino == other.st_ino && one.st_mode == other.st_mode;
        }

        static void look(const char *directory)
        {
            int file = open("file", O_RDWR | O_CREAT | O_TRUNC | O_APPEND, 0600), folder = open("folder", O_RDONLY), before = dup(1);
            printf("%d %d %d\n", file, folder, before);
            fflush(stdout);

            // What the program has put in the place of its output is that by any name
            dup2(file, 1);
            int errors = put("/dev/stdout", "output\n") | put(path(directory, 1), "by number\n") | put(path(directory, file), "own\n");
            int same = is("/dev/stdout", file) & is(path(directory, 1), file) & is(path(directory, file), file);
            errors |= put("link", "by a link\n");
            dup2(before, 1);
            same &= readlink("/dev/stdout", text, sizeof text) > 0 || errno == EINVAL;
            printf("%d %d %d", errors, same, is(path(directory, before), before));
            fflush(stdout);
            printf("%d\n", put("/dev/stdout", " to the stream ") | put("link to link", "by links "));
            lseek(file, 0, SEEK_SET);
            printf("%.*s", (int)read(file, text, sizeof text), text);

            // Nothing but what is open, whatever the process has
            printf("%d %d %d", is(path(directory, before + 1), 0), is(path(directory, 63), 0), put(path(directory, 200), ""));
            sprintf(name, "%s/0%d", directory, file);
            printf(" %d", is(name, file));
            sprintf(name, "%s/%d/x", directory, file);
            printf(" %d\n", is(name, file));

            // A directory leads to what is in it
            sprintf(name, "%s/%d/inner", directory, folder);
            printf("%d %d", is(name, 0) >= 0, is(path(directory, folder), folder));
            printf(" %s", strrchr(realpath(path(directory, folder), text), '/'));
            printf(" %s\n", strrchr(realpath(path(directory, file), text), '/'));

            DIR *list = opendir(directory);
            for (struct dirent *entry; (entry = readdir(list));) {
                if (entry->d_name[0] != '.') printf("%s ", entry->d_name);
            }
            printf("\n%s\n", faccessat(dirfd(list), "2", W_OK, 0) ? "none" : "2");
            closedir(list);

            // What a file is does not depend on what it is open for
            int reads = open("file", O_RDONLY);
            printf("%d", is(path(directory, reads), reads));
            close(reads);
            int cut = truncate(path(directory, file), 3);
            printf(" %d %d\n", cut, (int)lseek(file, 0, SEEK_END));
            close(file), close(folder), close(before);
        }

        int main(int count, char **arguments)
        {
            // (as images of containers have a server's log lead to its output)
            symlink("/dev/stdout", "link");
            symlink("link", "link to link");
            for (int i = 1; i < count; i++) look(arguments[i]);
            return 0;
        }
        """;

    private const string Output =
        """
        3 4 5
        0 1 1 to the stream by links 0
        output
        by number
        own
        by a link
        -2 -2 2 -2 -20
        1 1 /folder /file
        0 1 2 3 4 5 6 
        2
        1 0 3

        """;

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void LeadToWhatTheProgramHas(AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "What Windows' files have of this is tried with their paths.");
        Directory.CreateDirectory(Path.Combine(_directory, "folder", "inner"));
        using var program = LinuxProgram.BuildWithLibc(Program, model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;
        string[] names = OperatingSystem.IsLinux() ? ["/dev/fd", "/proc/self/fd", $"/proc/{Environment.ProcessId}/fd", $"/proc/self/task/{Environment.ProcessId}/fd"] : ["/dev/fd"];
        foreach (string name in names)
        {
            program.Host.Arguments.Add(name);
        }

        int code = program.Run();
        Assert.Equal((string.Concat(names.Select(static _ => Output)), "", 0), (program.Output, program.Error, code));
    }

    /// <summary>
    /// A link to such a path leads to what the program has too. The system would follow it to what the process has by the
    /// number, and cut off or change that: a file of .NET's own, or its memory.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AreFollowedToFromALink(AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "What Windows' files have of this is tried with their paths.");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #define _GNU_SOURCE
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>

            enum { Files = 20 };
            static char name[64], text[4096];

            static const char *of(const char *what, int number)
            {
                sprintf(name, "%s%d", what, number);
                return name;
            }

            static int is(int result, const char *path, int fd)
            {
                struct stat one, other;
                return result ? -errno : !stat(path, &one) && !fstat(fd, &other) && one.st_ino == other.st_ino;
            }

            int main(int count, char **arguments)
            {
                int files[Files];
                struct stat status, before;
                for (int i = 0; i < Files; i++) {
                    files[i] = open(of("file", i), O_RDWR | O_CREAT, 0600);
                    write(files[i], "0123456789", 10);
                    sprintf(text, "/dev/fd/%d", files[i]);
                    symlink(text, of("link", i));
                }
                mkdir("folder", 0700), close(open("folder/inner", O_RDWR | O_CREAT, 0600));
                int folder = open("folder", O_RDONLY);
                sprintf(text, "/dev/fd/%d", folder), symlink(text, "to folder"), symlink("link7", "to link"), symlink("/dev/fd/99", "to nothing");
                symlink("/dev/fd", "to all");
                for (text[0] = 0; strlen(text) < 300;) strcat(text, "../");
                strcat(text, of("dev/fd/", files[10])), symlink(text, "past the root");
                sprintf(text, "/dev/fd/%d/", files[11]), symlink(text, "to no folder");
                symlink("/dev", "devices"), symlink(of("to all/", files[12]), "to one of all");
                sprintf(text, "/dev/fd/%d", files[13]), symlink(text, "folder/linked"), sprintf(text, "/dev/fd/%d/linked", folder), symlink(text, "to linked");
                sprintf(text, "/dev/fd/%d/inner", folder), symlink(text, "to inner"), sprintf(text, "to all/%d/inner", folder), symlink(text, "to all and inner");
                mkdir("deep", 0700), mkdir("deep/er", 0700), symlink("deep/er", "short"), symlink("../../link14", "deep/er/up");
                symlink("to itself", "to itself"), symlink("/dev/fd", "folder/all"), mkdir("deep/5", 0700), close(open("deep/5/6", O_RDWR | O_CREAT, 0600));

                // Each is what the program has by the number, for every call that follows a link
                int same = 0;
                for (int i = 0; i < Files; i++) same += is(0, of("link", i), files[i]) == 1;
                printf("%d %d\n", same, is(0, "to link", files[7]));
                printf("%d", is(chmod("link3", 0640), "file3", files[3])), fstat(files[3], &status), printf(" %o\n", status.st_mode & 07777);
                printf("%d", is(utimensat(AT_FDCWD, "link4", (struct timespec[2]) { { 1000 }, { 2000 } }, 0), "file4", files[4]));
                fstat(files[4], &status), printf(" %d\n", (int)status.st_mtime);
                printf("%d", truncate("link5", 5)), fstat(files[5], &status), printf(" %d\n", (int)status.st_size);
                printf("%d", chown("link6", -1, getgid())), printf(" %d", access("link6", R_OK | W_OK)), printf(" %d", access("link6", X_OK)), printf(" %d\n", errno == EACCES);
                if (count > 1) printf("%d", linkat(AT_FDCWD, "to link", AT_FDCWD, "one more", AT_SYMLINK_FOLLOW)), printf(" %d\n", is(0, "one more", files[7]));
                int changed = 0;
                for (int i = 0; i < Files; i++) {
                    stat(of("file", i), &status);
                    changed += status.st_size != 10 || (status.st_mode & 07777) != 0600 || status.st_mtime == 2000;
                }
                printf("%d\n", changed);

                // The link itself is meant by the others
                printf("%d", lstat("link8", &before)), printf(" %d", S_ISLNK(before.st_mode)), printf(" %d", (int)readlink("link8", text, sizeof text) > 8 && !strncmp(text, "/dev/fd/", 8));
                printf(" %d", utimensat(AT_FDCWD, "link8", (struct timespec[2]) { { 1000 }, { 2000 } }, AT_SYMLINK_NOFOLLOW)), fstat(files[8], &status), printf(" %d", status.st_mtime != 2000);
                lstat("link8", &status), printf(" %d\n", (int)status.st_mtime);
                printf("%d", open("link8", O_RDONLY | O_NOFOLLOW)), printf(" %d", errno == ELOOP), printf(" %d", open("link8", O_RDWR | O_CREAT | O_NOFOLLOW, 0600)), printf(" %d", errno == ELOOP);
                printf(" %d", open("link8", O_RDWR | O_CREAT | O_EXCL, 0600)), printf(" %d", errno == EEXIST);
                printf(" %d", rename("link8", "moved")), printf(" %d", unlink("moved")), printf(" %d\n", access("file8", F_OK));

                // One to a directory, or to what is not open
                printf("%d", stat("to folder", &status)), printf(" %d", S_ISDIR(status.st_mode)), printf(" %d", stat("to folder/", &status)), printf(" %d", stat("to folder/.", &status));
                printf(" %d", stat("link9/", &status)), printf(" %d", errno == ENOTDIR), printf(" %d", stat("link9/.", &status)), printf(" %d", errno == ENOTDIR);
                printf(" %d", stat("to nothing", &status)), printf(" %d", errno == ENOENT), printf(" %d", truncate("to nothing", 0)), printf(" %d\n", errno == ENOENT);
                printf("%d", is(0, "past the root", files[10])), printf(" %d", stat("to no folder", &status)), printf(" %d\n", errno == ENOTDIR);

                // By a link before the last name, or by several, one of which is where another link is
                printf("%d", is(0, of("to all/", files[12]), files[12])), printf(" %d", is(0, of("devices/fd/", files[12]), files[12]));
                printf(" %d", is(0, "to one of all", files[12])), printf(" %d", is(0, "to linked", files[13])), printf(" %d", is(0, "short/up", files[14]));
                printf(" %d", truncate(of("to all/", files[12]), 3)), fstat(files[12], &status), printf(" %d", (int)status.st_size);
                printf(" %d", stat("to all/99", &status)), printf(" %d", errno == ENOENT), printf(" %d", stat("to itself", &status)), printf(" %d\n", errno == ELOOP);
                sprintf(text, "to all/%d/inner", folder), printf("%d", stat(text, &status)), sprintf(text, "to all/%d/linked", folder), printf(" %d", is(0, text, files[13]));
                sprintf(text, "to all/%d/all/%d", folder, files[15]), printf(" %d", is(0, text, files[15]));
                sprintf(text, "to all/%d/none", files[15]), printf(" %d", stat(text, &status)), printf(" %d", errno == ENOTDIR);
                printf(" %d", stat("to inner", &status)), printf(" %d", truncate("to all and inner", 7)), stat("folder/inner", &status), printf(" %d", (int)status.st_size);
                printf(" %d", stat("deep/5/6", &status)), printf(" %d", stat("deep/5/7", &status)), printf(" %d\n", errno == ENOENT);
                printf("%d", stat("to all/", &status)), printf(" %d", S_ISDIR(status.st_mode));
                printf(" %d", chdir("to folder")), printf(" %d", access("inner", F_OK)), printf(" %s\n", strrchr(getcwd(text, sizeof text), '/'));
                return 0;
            }

            """,
            model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;
        if (OperatingSystem.IsLinux())
        {
            // (macOS makes no other name of what is open)
            program.Host.Arguments.Add("link");
        }

        int code = program.Run();
        string expected =
            $"""
            20 1
            1 640
            1 2000
            0 5
            0 0 -1 1
            {(OperatingSystem.IsLinux() ? "0 1\n" : "")}3
            0 1 1 0 1 2000
            -1 1 -1 1 -1 1 0 0 0
            0 1 0 0 -1 1 -1 1 -1 1 -1 1
            1 -1 1
            1 1 1 1 1 0 3 -1 1 -1 1
            0 1 1 -1 1 0 0 7 0 -1 1
            0 1 0 0 /folder

            """;
        Assert.Equal((expected, "", 0), (program.Output, program.Error, code));
    }

    /// <summary>
    /// macOS answers for <c>/dev/fd/5</c> now and then with the kind of another process's 5, or with an error, if both ask
    /// at the same time.
    /// </summary>
    [Fact]
    public void AreOfThisProcessWhileOthersAskForTheirs()
    {
        const string Perl = "/usr/bin/perl";
        Assert.SkipUnless(!OperatingSystem.IsWindows() && File.Exists(Perl), "The other processes are Perl's.");
        using var file = File.OpenHandle(Path.Combine(_directory, "file"), FileMode.Create, FileAccess.ReadWrite);
        string path = HostKernel.PathsOfDescriptors + file.DangerousGetHandle();

        // (each has a pipe by the file's number, and does not outlive the test by much whatever becomes of it)
        const string Others = """
            use POSIX; my ($number, $path) = @ARGV; $| = 1; my $end = time + 60;
            (fileno(STDIN) == $number or POSIX::dup2(fileno(STDIN), $number)) and print "ready\n";
            while (time < $end) { stat $path for 1..1000; }
            """;
        var others = new List<Process>();
        try
        {
            for (int i = 0; i < Math.Max(8, Environment.ProcessorCount); i++)
            {
                others.Add(Process.Start(new ProcessStartInfo(Perl, ["-e", Others, $"{file.DangerousGetHandle()}", path])
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                })!);
            }

            Assert.All(others, static other => Assert.Equal("ready", other.StandardOutput.ReadLine()));
            Assert.Equal(0, HostKernel.GetStatus(file, out var own));
            int wrong = 0;
            for (int i = 0; i < 20_000; i++)
            {
                bool isRight = HostKernel.GetStatus(path, 0, out var found) == 0 && (found.Number, found.Mode) == (own.Number, own.Mode)
                    && HostKernel.IsFile(path) && !HostKernel.IsDirectory(path) && HostKernel.Access(path, 0) == 0;
                wrong += isRight ? 0 : 1;
            }

            Assert.Equal(0, wrong);
        }
        finally
        {
            foreach (var other in others)
            {
                other.Kill();
                other.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AreNoNamesOfADirectoryToTakeFromIt(AddressModel model)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux has links there, and tells what is wrong with each of these.");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <sys/stat.h>
            #include <unistd.h>

            static void show(int result) { printf("%d ", result < 0 ? errno : result); }

            int main(void)
            {
                char name[64], inner[64];
                struct stat status;
                mkdir("empty", 0700);
                int folder = open("empty", O_RDONLY | O_DIRECTORY);
                sprintf(name, "/proc/self/fd/%d", folder);
                sprintf(inner, "%s/inner", name);
                show(rmdir(name)), show(rename(name, "moved")), show(mkdir(name, 0700)), show(symlink("x", name)), show(link(name, "linked"));
                show(open(name, O_RDONLY | O_NOFOLLOW)), show(open(name, O_RDONLY | O_NOFOLLOW | O_DIRECTORY));
                show(lstat(name, &status)), show(S_ISLNK(status.st_mode)), show(stat(name, &status)), show(S_ISDIR(status.st_mode));
                show(mkdir(inner, 0700)), show(rename(inner, "moved")), show(rmdir("moved")), show(rmdir("empty"));
                return 0;
            }
            """,
            model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;

        int code = program.Run();
        Assert.Equal(("20 18 17 17 18 40 20 0 1 0 1 0 0 0 0 ", "", 0), (program.Output, program.Error, code));
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    public void AreOfWhatIsOpenWhileAnotherThreadClosesIt(AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "What Windows' files have of this is tried with their paths.");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <pthread.h>
            #include <stdatomic.h>
            #include <stdio.h>
            #include <sys/stat.h>
            #include <time.h>
            #include <unistd.h>

            static int pipes[2];
            static atomic_int ends;

            static void *replace(void *unused)
            {
                /* (each time another file and another pipe of the system's, which may have each other's number) */
                while (!ends) {
                    int file = open("file", O_RDONLY);
                    dup2(file, 40), close(file), dup2(pipes[0], 41);
                    close(40), close(41);
                }
                return 0;
            }

            int main(void)
            {
                pthread_t thread;
                struct stat own, found;
                close(open("file", O_RDWR | O_CREAT, 0600));
                pipe(pipes);
                stat("file", &own);
                pthread_create(&thread, 0, replace, 0);
                int opened = 0, wrong = 0;
                time_t last = time(0) + 30;
                /* (a busy machine may be through with that many before the other thread has opened anything) */
                for (int i = 0; i < 20000 || (!opened && time(0) < last); i++) {
                    int fd = open("/dev/fd/40", O_RDONLY), end = open("/dev/fd/41", O_RDONLY | O_NONBLOCK);
                    opened += fd >= 0;
                    wrong += fd >= 0 ? fstat(fd, &found) || found.st_ino != own.st_ino : errno != ENOENT;
                    wrong += end >= 0 ? fstat(end, &found) || !S_ISFIFO(found.st_mode) : errno != ENOENT;
                    if (fd >= 0) close(fd);
                    if (end >= 0) close(end);
                }
                ends = 1;
                pthread_join(thread, 0);
                printf("%d %d\n", opened > 0, wrong);
                return 0;
            }
            """,
            model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;

        int code = program.Run();
        Assert.Equal(("1 0\n", "", 0), (program.Output, program.Error, code));
    }

    [Fact]
    public void AreWatchedWhileAnotherThreadOpensFiles()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux tells what is done with files.");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <fcntl.h>
            #include <poll.h>
            #include <pthread.h>
            #include <stdio.h>
            #include <sys/inotify.h>
            #include <unistd.h>

            static int begin[2], end[2];

            static void *look(void *unused)
            {
                char text;
                read(begin[0], &text, 1);
                close(open("file", O_RDONLY));
                write(end[1], "x", 1);
                return unused;
            }

            static unsigned next(int watcher)
            {
                struct inotify_event event;
                return read(watcher, &event, sizeof event) == sizeof event ? event.mask : 0;
            }

            int main(void)
            {
                char path[100];
                pthread_t thread;
                int file = open("file", O_RDWR | O_CREAT, 0600), watcher = inotify_init1(IN_NONBLOCK);
                sprintf(path, "/proc/self/fd/%d", file);
                pipe(begin), pipe(end);
                pthread_create(&thread, 0, look, 0);

                /* (nothing in between that asks for a file, by which the host would have given back what it had for the path) */
                struct pollfd wait = { end[0], POLLIN };
                int watch = inotify_add_watch(watcher, path, IN_OPEN | IN_CLOSE_NOWRITE);
                write(begin[1], "x", 1);
                int ended = poll(&wait, 1, 10000);
                printf("%d %d ", watch, ended);
                for (int i = 0; i < 3; i++) printf("%x ", next(watcher));
                fflush(stdout);
                _exit(0);
            }
            """,
            AddressModel.Host);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        program.Host.CurrentDirectory = _directory;

        int code = program.Run();
        Assert.Equal(("1 1 20 10 0 ", "", 0), (program.Output, program.Error, code));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AreOfNothingUnderADirectory(AddressModel model)
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <unistd.h>

            int main(int count, char **arguments)
            {
                for (int i = 1; i < count; i++) {
                    char text[4096];
                    int opened = open(arguments[i], O_RDONLY) < 0 ? errno : 0, read = readlink(arguments[i], text, sizeof text) < 0 ? errno : 0;
                    int linked = symlink(arguments[i], "link") ? errno : 0;
                    printf("%d %d %d %d\n", opened, read, linked, open("link", O_RDONLY) < 0 ? errno : 0);
                }
                return 0;
            }
            """,
            model);
        program.Host.RootDirectory = _directory;
        string[] paths = ["/dev/stdin", "/dev/fd/0", "/proc/self/fd/0", $"/proc/self/task/{Environment.ProcessId}/fd/0", "/proc/self/root/proc/self/fd/0", "/proc/self/cwd"];
        foreach (string path in paths)
        {
            program.Host.Arguments.Add(path);
        }

        int code = program.Run();
        Assert.Equal((string.Concat(paths.Select(static _ => "2 2 1 2\n")), "", 0), (program.Output, program.Error, code));
    }

    // libdeflate asks so for the processor's features, and musl's getauxval has them from the program's memory
    [Theory]
    [InlineData(AddressModel.Isolated, true)]
    [InlineData(AddressModel.Isolated, false)]
    [InlineData(AddressModel.Host, true)]
    [InlineData(AddressModel.Host, false)]
    public void TheAuxiliaryVectorIsTheProgramsOwn(AddressModel model, bool hasAllFiles)
    {
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <stdio.h>
            #include <sys/auxv.h>
            #include <sys/mman.h>
            #include <sys/syscall.h>
            #include <unistd.h>

            static int look(const char *path)
            {
                unsigned long entry[2];
                int file = open(path, O_RDONLY), same = 0;
                if (file < 0) return -errno;
                while (read(file, entry, sizeof entry) == sizeof entry && entry[0]) same += getauxval(entry[0]) == entry[1];
                int ends = !entry[0] && read(file, entry, 1) == 0 && write(file, entry, 1) < 0;
                lseek(file, 0, SEEK_SET);
                ends &= read(file, entry, sizeof entry) == sizeof entry && getauxval(entry[0]) == entry[1];
                close(file);
                return ends && same >= 8;
            }

            static int fails(const char *path, int flags) { int file = open(path, flags, 0600); return file < 0 ? errno : -1; }

            int main(int argc, char **argv)
            {
                char path[64], thread[64];
                sprintf(path, "/proc/%d/auxv", getpid());
                sprintf(thread, "/proc/self/task/%ld/auxv", syscall(SYS_gettid));
                printf("%d %d %d %d", look("/proc/self/auxv"), look("/proc/../proc/self/auxv"), look(path), look(thread));
                printf(" %d %d", argc > 1 ? look(argv[1]) : 1, argc > 1 ? look(argv[2]) : 1);
                printf(" %d", fails("/proc/self/auxv/", O_RDONLY));

                int file = open("/proc/self/auxv", O_RDONLY);
                void *writable = mmap(0, 16, PROT_READ | PROT_WRITE, MAP_SHARED, file, 0);
                printf(" %d", writable == MAP_FAILED ? errno : -1);
                close(file);
                printf(" %d %d", fails("/proc/self/auxv", O_RDWR), fails("/proc/self/auxv", O_RDONLY | O_DIRECTORY));
                printf(" %d\n", fails("/proc/self/auxv", O_WRONLY | O_CREAT | O_EXCL));
                return 0;
            }
            """,
            model);
        program.Host.RootDirectory = hasAllFiles ? LinuxSyscallHost.FileSystemRoot : _directory;
        if (hasAllFiles && !OperatingSystem.IsWindows())
        {
            // (a link to the file, and one to the directory that it is in)
            string link = Path.Join(_directory, "link"), self = Path.Join(_directory, "self");
            File.CreateSymbolicLink(link, "/proc/self/auxv");
            File.CreateSymbolicLink(self, "/proc/self");
            program.Host.Arguments.Add(link);
            program.Host.Arguments.Add(self + "/auxv");
        }

        // (macOS has no /proc for the system's links to lead to)
        string byLinks = hasAllFiles && OperatingSystem.IsMacOS() ? "-2 -2" : "1 1";
        int code = program.Run();
        Assert.Equal(($"1 1 1 1 {byLinks} 20 13 13 20 17\n", "", 0), (program.Output, program.Error, code));
    }
}
