using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Memory and semaphores that have a name (<c>shm_open</c>, <c>sem_open</c>), which C libraries have as files of <c>/dev/shm</c>:
/// Linux's own, and elsewhere a directory of the host's.
/// </summary>
public sealed class NamedMemoryTests : IDisposable
{
    private const string Heading =
        """
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <pthread.h>
        #include <semaphore.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/mman.h>
        #include <sys/stat.h>
        #include <unistd.h>

        #define SAY(call) printf("%s\n", (call) ? strerror(errno) : "done")

        """;

    /// <summary>What no other test, and no other run of the tests, calls something.</summary>
    private readonly string _name = $"rilica-{Guid.NewGuid():N}";

    public void Dispose()
    {
        // (where there is none, all tests are skipped)
        if (OtherProcess.SharesFiles)
        {
            File.Delete(Path.Join(HostKernel.MakeDirectoryOfNamedMemory(), _name));
        }
    }

    private LinuxProgram Build(AddressModel model, string source)
    {
        var program = LinuxProgram.BuildWithLibc(Heading + source, model, $"-DNAME=\"/{_name}\"");
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;

        // (as on macOS, where it is so from the start)
        program.Host.HasOwnNamedMemory = !OperatingSystem.IsWindows();
        return program;
    }

    private static void SkipWithoutMappings(AddressModel model)
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        Assert.SkipWhen(OperatingSystem.IsWindows() && model == AddressModel.Isolated, "Windows puts no pages of a file into a program's own memory.");
    }

    private static string[] Lines(LinuxProgram program) => program.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void ASemaphoreIsFoundByItsName(AddressModel model)
    {
        SkipWithoutMappings(model);
        using var program = Build(
            model,
            """
            static sem_t *asked, *answered;
            static void *answer(void *unused) { for (int i = 0; i < 100; i++) sem_wait(asked), sem_post(answered); return 0; }
            static int value(sem_t *semaphore) { int now = -1; sem_getvalue(semaphore, &now); return now; }

            int main(int count, char **arguments)
            {
                SAY(sem_open(NAME, 0) == SEM_FAILED);
                sem_t *one = sem_open(NAME, O_CREAT, 0600, 3);
                SAY(one == SEM_FAILED);
                SAY(sem_open(NAME, O_CREAT | O_EXCL, 0600, 5) == SEM_FAILED);
                sem_t *same = sem_open(NAME, O_CREAT, 0600, 7);
                printf("%d %d\n", same == one, value(one));
                sem_wait(one);

                // The name is free while the semaphore is still used, for another one
                SAY(sem_unlink(NAME));
                SAY(sem_unlink(NAME));
                SAY(sem_open(NAME, 0) == SEM_FAILED);
                sem_t *other = sem_open(NAME, O_CREAT | O_EXCL, 0600, 0);
                printf("%d %d %d\n", other != one, value(one), value(other));

                pthread_t thread;
                asked = one, answered = other;
                while (!sem_trywait(one));
                if (count > 1) {
                    pthread_create(&thread, 0, answer, 0);
                    for (int i = 0; i < 100; i++) sem_post(asked), sem_wait(answered);
                    pthread_join(thread, 0);
                }
                printf("%d %d\n", value(one), value(other));
                SAY(sem_close(one) || sem_close(same) || sem_close(other));

                // (it keeps its value while nobody has it)
                other = sem_open(NAME, 0);
                sem_post(other), sem_close(other);
                other = sem_open(NAME, 0);
                printf("%d\n", value(other));
                SAY(sem_close(other));
                SAY(sem_unlink(NAME));
                return 0;
            }
            """);
        if (model == AddressModel.Host)
        {
            // (a program in a memory of its own has one thread)
            program.Host.Arguments.Add("threads");
        }

        string[] before = TemporaryFiles();
        Assert.Equal(0, program.Run());
        Assert.Equal(
        [
            "No such file or directory", "done", "File exists", "1 3", "done", "No such file or directory", "No such file or directory",
            "1 2 0", "0 0", "done", "1", "done", "done",
        ], Lines(program));

        // (other programs of the user's have some for a moment as well)
        string[] left = [.. TemporaryFiles().Except(before)];
        SpinWait.SpinUntil(() => !left.Any(File.Exists), TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(left, File.Exists);
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void MemoryIsFoundByItsName(AddressModel model)
    {
        SkipWithoutMappings(model);
        const string Source =
            """
            static int has(const char *directory, const char *name)
            {
                int found = 0;
                DIR *open = opendir(directory);
                for (struct dirent *entry; open && (entry = readdir(open));) found += !strcmp(entry->d_name, name);
                if (open) closedir(open);
                return found;
            }

            int main(int count, char **arguments)
            {
                char text[100] = "";
                struct stat status;
                int is_first = arguments[1][0] == '1', file = shm_open(NAME, is_first ? O_RDWR | O_CREAT | O_EXCL : O_RDWR, 0600);
                SAY(file < 0);
                if (is_first) SAY(ftruncate(file, 10000));
                char *at = mmap(0, 10000, PROT_READ | PROT_WRITE, MAP_SHARED, file, 0);
                SAY(at == MAP_FAILED);
                SAY(close(file));
                if (is_first) return strcpy(at + 9000, "from the first") == 0;

                printf("%s\n", at + 9000);
                printf("%d\n", has("/dev/shm", &NAME[1]));
                SAY(stat("/dev/shm" NAME, &status));
                printf("%d\n", (int)status.st_size);

                // It is there for as long as somebody has it, and the name is free
                SAY(shm_unlink(NAME));
                printf("%d\n", has("/dev/shm", &NAME[1]));
                SAY(shm_unlink(NAME));
                SAY(shm_open(NAME, O_RDWR, 0) < 0);
                printf("%s\n", strcpy(at + 100, "after its end"));
                file = shm_open(NAME, O_RDWR | O_CREAT | O_EXCL, 0600);
                SAY(fstat(file, &status));
                printf("%d\n", (int)status.st_size);
                SAY(ftruncate(file, 5));
                SAY(munmap(at, 10000));
                printf("%d\n", (int)pread(file, text, 100, 0));
                SAY(shm_unlink(NAME));
                return 0;
            }
            """;
        const string NoFile = "No such file or directory";
        using (var first = Build(model, Source))
        {
            first.Host.Arguments.Add("1");
            Assert.Equal(0, first.Run());
            Assert.Equal(["done", "done", "done", "done"], Lines(first));
        }

        using (var second = Build(model, Source))
        {
            second.Host.Arguments.Add("2");
            Assert.Equal(0, second.Run());
            Assert.Equal(
            [
                "done", "done", "done", "from the first", "1", "done", "10000",
                "done", "0", NoFile, NoFile, "after its end", "done", "0", "done", "done", "5", "done",
            ], Lines(second));
        }
    }

    /// <summary>What musl has made on the way to a semaphore, and unlinked while it was in the program's memory.</summary>
    private static string[] TemporaryFiles() => Directory.GetFiles(HostKernel.MakeDirectoryOfNamedMemory()!, "tmp-*");

    [Fact]
    public void TheDirectoryIsAsOnLinux()
    {
        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        using var program = Build(
            AddressModel.Host,
            """
            int main(void)
            {
                struct stat status;
                char here[100];
                SAY(stat("/dev/shm", &status));
                printf("%o\n", status.st_mode & S_IFMT);
                SAY(mkdir("/dev/shm", 0700));
                SAY(rmdir("/dev/shm"));
                SAY(rename("/dev/shm", "/tmp" NAME));
                SAY(mkdir("/dev/shm" NAME, 0700));
                SAY(chdir("/dev/shm" NAME));
                printf("%s\n", !strcmp(getcwd(here, sizeof(here)), "/dev/shm" NAME) ? "there" : here);
                int file = open("../" NAME "/file", O_WRONLY | O_CREAT | O_EXCL, 0600);
                SAY(write(file, "text", 4) != 4 || close(file));
                SAY(rename("/dev/shm" NAME, "/dev/shm"));
                SAY(rename("file", "other"));
                SAY(access("/dev/shm" NAME "/other", F_OK));
                SAY(unlink("other"));
                SAY(chdir("/"));
                SAY(rmdir("/dev/shm" NAME));
                return 0;
            }
            """);
        Assert.Equal(0, program.Run());
        Assert.Equal(
        [
            "done", "40000", "File exists", "Resource busy", "Resource busy", "done", "done", "there",
            "done", "Resource busy", "done", "done", "done", "done", "done",
        ], Lines(program));
    }

    /// <summary>On macOS all users may have one directory for temporary files, and the name in it can be known beforehand.</summary>
    [Fact]
    public void ADirectoryThatOthersMayUseIsNone()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Each user of Windows has a directory for temporary files.");
            return;
        }

        Assert.SkipUnless(OtherProcess.SharesFiles, OtherProcess.SharesNoFiles);
        const UnixFileMode OfTheUser = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        string place = Directory.CreateTempSubdirectory("rilica").FullName, directory = Path.Join(place, "memory"), link = Path.Join(place, "link");
        try
        {
            Assert.Equal(directory, HostKernel.MakeDirectoryOfTheUser(directory));
            Assert.Equal(OfTheUser, File.GetUnixFileMode(directory));
            Assert.Equal(directory, HostKernel.MakeDirectoryOfTheUser(directory));

            File.CreateSymbolicLink(link, directory);
            Assert.Null(HostKernel.MakeDirectoryOfTheUser(link));

            File.SetUnixFileMode(directory, OfTheUser | UnixFileMode.GroupExecute);
            Assert.Null(HostKernel.MakeDirectoryOfTheUser(directory));
        }
        finally
        {
            Directory.Delete(place, recursive: true);
        }
    }

    [Fact]
    public void NoMemoryIsLeftWhereNoneCanBeHad()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows puts no pages of a file into a program's own memory.");
        using var program = Build(
            AddressModel.Isolated,
            """
            int main(void)
            {
                SAY(sem_open(NAME, O_CREAT, 0600, 1) == SEM_FAILED);
                SAY(sem_unlink(NAME));
                return 0;
            }
            """);
        Assert.Equal(0, program.Run());
        Assert.Equal(["No such device", "No such file or directory"], Lines(program));
    }
}
