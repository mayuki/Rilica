using Rilica.Linker;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// The devices that programs expect in <c>/dev</c>. On Linux they are the system's own, by which the expected answers are checked, and on
/// Windows the host's.
/// </summary>
public sealed class DeviceTests
{
    private const string Heading =
        """
        #define _GNU_SOURCE
        #include <dirent.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <poll.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        #include <sys/file.h>
        #include <sys/ioctl.h>
        #include <sys/mman.h>
        #include <sys/random.h>
        #include <sys/sendfile.h>
        #include <sys/stat.h>
        #include <sys/statfs.h>
        #include <sys/sysmacros.h>
        #include <unistd.h>

        """;

    private static LinuxProgram Build(string source, AddressModel model)
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "macOS has other devices, and other numbers for them.");
        var program = LinuxProgram.BuildWithLibc(Heading + source, model);
        program.Host.RootDirectory = LinuxSyscallHost.FileSystemRoot;
        return program;
    }

    /// <summary>
    /// Mbed TLS reads its entropy so where the C library is not glibc (<c>mbedtls_platform_entropy_poll</c>), and other libraries make sure
    /// first that it is the device and no file.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void RandomBytesAreReadFromAFile(AddressModel model)
    {
        using var program = Build(
            """
            static int fill(const char *path, unsigned char *to, size_t length)
            {
                FILE *file = fopen(path, "rb");
                if (!file) return errno;
                setbuf(file, NULL);
                size_t done = fread(to, 1, length, file);
                return fclose(file) || done != length ? -1 : 0;
            }

            int main(void)
            {
                const char *paths[] = { "/dev/urandom", "/dev/random" };
                for (int i = 0; i < 2; i++)
                {
                    static unsigned char first[5000], second[5000];
                    int values[256] = { 0 }, seen = 0;
                    printf("%d", fill(paths[i], first, sizeof(first)));
                    printf(" %d", fill(paths[i], second, sizeof(second)));
                    for (int at = 0; at < sizeof(first); at++) seen += !values[first[at]]++;
                    printf(" %d %d\n", seen > 200, memcmp(first, second, sizeof(first)) != 0);
                }

                return 0;
            }
            """,
            model);
        Assert.Equal((0, "0 0 1 1\n0 0 1 1\n"), (program.Run(), program.Output));
    }

    /// <summary>The system gives at most 32 MiB at once, and fewer where a signal comes meanwhile.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(257)]
    [InlineData((32 << 20) + 100)]
    public void AllBytesThatAreAskedForAreRandom(int count)
    {
        byte[] first = new byte[count], second = new byte[count];
        HostKernel.FillWithRandom(first);
        HostKernel.FillWithRandom(second);

        // (that 64 bytes in a row are 0, or the same twice, happens to nobody)
        for (int i = 0; i + 64 <= count; i += 64)
        {
            Assert.True(first.AsSpan(i, 64).ContainsAnyExcept((byte)0));
        }

        if (count >= 64)
        {
            Assert.False(first.AsSpan()[^64..].SequenceEqual(second.AsSpan()[^64..]));
            Assert.True(first.AsSpan()[^64..].ContainsAnyExcept((byte)0));
        }
    }

    /// <summary>An application that sets where random bytes come from has them come from there, by whichever way the program asks.</summary>
    [Fact]
    public void RandomBytesAreThoseOfTheApplication()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The devices are the system's own.");
        using var program = Build(
            """
            int main(void)
            {
                unsigned char bytes[3] = { 0 };
                int file = open("/dev/urandom", O_RDONLY);
                printf("%d ", (int)read(file, bytes, 2));
                printf("%d %d %d", bytes[0], bytes[1], bytes[2]);
                return 0;
            }
            """,
            AddressModel.Isolated);
        program.Host.Random = static buffer => buffer.Fill(7);
        Assert.Equal((0, "2 7 7 0"), (program.Run(), program.Output));
    }

    /// <summary>However long the application's source takes, the program's other threads go on.</summary>
    [Fact]
    public void NobodyWaitsForRandomBytesOfOthers()
    {
        using var directory = new TemporaryDirectory();
        string made = Path.Combine(directory.FullName, "made");
        using var program = LinuxProgram.BuildWithLibc(
            """
            #include <fcntl.h>
            #include <pthread.h>
            #include <stdio.h>
            #include <sys/random.h>
            #include <unistd.h>

            static void *make(void *begun)
            {
                while (!__atomic_load_n((int *)begun, __ATOMIC_ACQUIRE)) usleep(1000);
                close(open("/made", O_WRONLY | O_CREAT, 0600));
                return NULL;
            }

            int main(void)
            {
                pthread_t thread;
                int begun = 0;
                unsigned char byte;
                pthread_create(&thread, NULL, make, &begun);
                __atomic_store_n(&begun, 1, __ATOMIC_RELEASE);
                getrandom(&byte, 1, 0);
                pthread_join(thread, NULL);
                printf("%d", byte);
                return 0;
            }
            """,
            AddressModel.Host);
        program.Host.RootDirectory = directory.FullName;
        program.Host.Random = buffer => buffer.Fill((byte)(buffer.Length > 1 || SpinWait.SpinUntil(() => File.Exists(made), TimeSpan.FromSeconds(10)) ? 1 : 0));
        Assert.Equal((0, "1"), (program.Run(), program.Output));
    }

    [Fact]
    public void OnlyWhatLinuxKnowsIsAskedOfRandomBytes()
    {
        using var program = Build(
            """
            int main(void)
            {
                unsigned flags[] = { 0, GRND_NONBLOCK, GRND_RANDOM, 4, 4 | GRND_NONBLOCK, 4 | GRND_RANDOM, 0x100 };
                for (int i = 0; i < 7; i++)
                {
                    char bytes[8];
                    int count = getrandom(bytes, sizeof(bytes), flags[i]);
                    printf("%d ", count < 0 ? -errno : count);
                }
                return 0;
            }
            """,
            AddressModel.Host);
        Assert.Equal(0, program.Run());
        Assert.Equal("8 8 8 8 8 -22 -22 ", program.Output);
    }

    /// <summary>Nothing is in a descriptor of the program's that is no directory.</summary>
    [Fact]
    public void NothingIsInAStandardStream()
    {
        using var program = Build(
            """
            int main(void)
            {
                const char *paths[] = { "/dev/stdout/x", "/dev/fd/1/x", "/dev/stdout/x/y", "/dev/null/x/y" };
                for (int i = 0; i < 4; i++) printf("%d ", access(paths[i], F_OK) ? errno : 0);
                return 0;
            }
            """,
            AddressModel.Host);
        Assert.Equal(0, program.Run());
        Assert.Equal("20 20 20 20 ", program.Output);
    }

    /// <summary>
    /// What is known to be different (<c>docs/design/linux-syscalls.md</c>): Linux's own <c>/dev/random</c> takes <c>epoll</c> and the request, and is seldom
    /// ready to be written. The host has it as any file on Linux too. Its own devices have no locks.
    /// </summary>
    [Fact]
    public void SomeAnswersAreNotThoseOfLinux()
    {
        const string Source =
            """
            #include <sys/epoll.h>
            int main(void)
            {
                const char *paths[] = { "/dev/null", "/dev/random", "/dev/urandom" };
                for (int i = 0; i < 3; i++)
                {
                    int file = open(paths[i], O_RDWR), other = open(paths[i], O_RDWR), count = 0;
                    struct epoll_event event = { .events = EPOLLIN };
                    struct pollfd ready = { .fd = file, .events = POLLIN | POLLOUT };
                    struct flock first = { .l_type = F_WRLCK }, second = { .l_type = F_WRLCK }, asked = { .l_type = F_WRLCK };
                    printf("%d ", epoll_ctl(epoll_create1(0), EPOLL_CTL_ADD, file, &event) ? errno : 0);
                    printf("%d ", poll(&ready, 1, 0) == 1 ? ready.revents : -1);
                    printf("%d ", ioctl(file, 0x80045200, &count) ? errno : 0);   // RNDGETENTCNT
                    printf("%d ", flock(file, LOCK_EX | LOCK_NB) || flock(other, LOCK_EX | LOCK_NB) ? errno : 0);
                    printf("%d ", fcntl(file, F_OFD_SETLK, &first) || fcntl(other, F_OFD_SETLK, &second) ? errno : 0);
                    printf("%d\n", fcntl(other, F_OFD_GETLK, &asked) ? -errno : asked.l_type == F_UNLCK);
                }
                return 0;
            }
            """;
        using var program = Build(Source, AddressModel.Host);
        Assert.Equal(0, program.Run());
        string line = OperatingSystem.IsWindows() ? "1 5 25 0 0 1" : "1 5 25 11 11 0";
        Assert.Equal([line, line, line, ""], program.Output.Split('\n'));
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void ADeviceAnswersAsOnLinux(AddressModel model)
    {
        using var program = Build(
            """
            #define TRY(call) printf(" %d", (int)(call) < 0 ? -errno : 0)

            static void show(const char *path)
            {
                struct stat byPath, byNumber;
                struct statfs system;
                char bytes[16];
                int file = open(path, O_RDWR | O_CREAT | O_TRUNC, 0600), same = open(path, O_RDONLY), ordinary = fileno(tmpfile());
                printf("%s %d %d", path, file >= 0, stat(path, &byPath) || fstat(file, &byNumber));
                printf(" %d %o %d:%d %d", S_ISCHR(byPath.st_mode), byPath.st_mode & 0777, major(byPath.st_rdev), minor(byPath.st_rdev), (int)byPath.st_size);
                printf(" %d", byPath.st_ino == byNumber.st_ino && byPath.st_dev == byNumber.st_dev && byPath.st_rdev == byNumber.st_rdev);

                /* there is no end and no place in it */
                memset(bytes, 1, sizeof(bytes));
                printf(" | %d", (int)read(file, bytes, sizeof(bytes)));
                int zeros = 0;
                for (int i = 0; i < sizeof(bytes); i++) zeros += !bytes[i];
                printf(" %d", zeros == sizeof(bytes));
                printf(" %d %d", (int)pread(file, bytes, 5, 1000), (int)lseek(file, 0, SEEK_CUR));
                printf(" %d", (int)lseek(file, 100, SEEK_END));
                TRY(write(file, bytes, sizeof(bytes)));
                TRY(pwrite(file, bytes, sizeof(bytes), 1000));
                TRY(write(same, bytes, 1));
                off_t from = 0;
                printf(" %d", (int)sendfile(ordinary, file, &from, 3000));
                printf(" %d", (int)lseek(ordinary, 0, SEEK_END));

                /* what only a file has */
                printf(" |");
                TRY(ftruncate(file, 0));
                TRY(fsync(file));
                TRY(fallocate(file, 0, 0, 1));
                TRY(fallocate(same, 0, 0, 1));
                TRY(sync_file_range(file, 0, 0, 0));
                TRY(copy_file_range(file, NULL, ordinary, NULL, 10, 0));
                TRY(copy_file_range(ordinary, NULL, file, NULL, 10, 0));
                TRY(open(path, O_RDONLY | O_DIRECTORY));
                TRY(open(path, O_RDWR | O_CREAT | O_EXCL, 0600));
                TRY(mkdir(path, 0700));

                /* and what a device has too */
                printf(" | %d", isatty(file));
                TRY(flock(file, LOCK_EX));
                printf(" %d", fcntl(file, F_SETFL, O_APPEND | O_NONBLOCK));
                printf(" %x", fcntl(file, F_GETFL) & (O_ACCMODE | O_APPEND | O_NONBLOCK));
                struct pollfd ready = { .fd = file, .events = POLLIN };
                printf(" %d", poll(&ready, 1, -1));
                printf(" %d", ready.revents);
                printf(" %d %d", access(path, R_OK | W_OK), fstatfs(file, &system));
                int waits = 0;
                TRY(ioctl(file, FIONBIO, &waits));
                printf(" %x", fcntl(file, F_GETFL) & (O_ACCMODE | O_APPEND | O_NONBLOCK));

                /* it is no program, and nothing is in it */
                char within[100];
                sprintf(within, "%s/x", path);
                TRY(access(path, X_OK));
                TRY(access(within, F_OK));
                TRY(open(within, O_RDWR | O_CREAT, 0600));
                TRY(chdir(path));
                int another = dup(file);
                printf(" %d\n", close(file) || read(another, bytes, 1) != (strcmp(path, "/dev/null") != 0) || close(another));
            }

            static void map(const char *path)
            {
                int file = open(path, O_RDWR);
                printf("%s", path);
                for (int i = 0; i < 2; i++)
                {
                    char *pages = mmap(NULL, 10000, PROT_READ | PROT_WRITE, i ? MAP_SHARED : MAP_PRIVATE, file, 0);
                    if (pages == MAP_FAILED)
                    {
                        printf(" %d", -errno);
                        continue;
                    }

                    printf(" %d", pages[0] + pages[9999]);
                    pages[0] = pages[9999] = 3;
                    printf(" %d", pages[0] + pages[9999]);
                    printf(" %d", munmap(pages, 10000));
                }

                puts("");
            }

            int main(void)
            {
                const char *paths[] = { "/dev/null", "/dev/zero", "/dev/full", "/dev/random", "/dev/urandom" };
                for (int i = 0; i < 5; i++) show(paths[i]);
                for (int i = 0; i < 5; i++) map(paths[i]);

                FILE *full = fopen("/dev/full", "w");
                fputs("text", full);
                printf("%d", fflush(full) ? errno : 0);
                DIR *directory = opendir("/dev");
                int found = 0;
                for (struct dirent *entry; (entry = readdir(directory));) for (int i = 0; i < 5; i++) found += !strcmp(entry->d_name, paths[i] + 5) && entry->d_type == DT_CHR;
                printf(" %d\n", found);
                return 0;
            }
            """,
            model);
        Assert.Equal(0, program.Run());

        // (.NET, by which the host flushes the system's files, says nothing of the EINVAL that Linux has for a device)
        int flushed = OperatingSystem.IsWindows() ? -22 : 0;
        Assert.Equal(
        [
            $"/dev/null 1 0 1 666 1:3 0 1 | 0 0 0 0 0 0 0 -9 0 0 | -22 {flushed} -19 -9 -29 -22 -22 -20 -17 -17 | 0 0 0 c02 1 1 0 0 0 402 -13 -20 -20 -20 0",
            $"/dev/zero 1 0 1 666 1:5 0 1 | 16 1 5 0 0 0 0 -9 3000 3000 | -22 {flushed} -19 -9 -29 -22 -22 -20 -17 -17 | 0 0 0 c02 1 1 0 0 0 402 -13 -20 -20 -20 0",
            $"/dev/full 1 0 1 666 1:7 0 1 | 16 1 5 0 0 -28 -28 -9 3000 3000 | -22 {flushed} -19 -9 -29 -22 -22 -20 -17 -17 | 0 0 0 c02 1 1 0 0 0 402 -13 -20 -20 -20 0",
            $"/dev/random 1 0 1 666 1:8 0 1 | 16 0 5 0 0 0 0 -9 3000 3000 | -22 {flushed} -19 -9 -29 -22 -22 -20 -17 -17 | 0 0 0 c02 1 1 0 0 0 402 -13 -20 -20 -20 0",
            $"/dev/urandom 1 0 1 666 1:9 0 1 | 16 0 5 0 0 0 0 -9 3000 3000 | -22 {flushed} -19 -9 -29 -22 -22 -20 -17 -17 | 0 0 0 c02 1 1 0 0 0 402 -13 -20 -20 -20 0",
            "/dev/null -19 -19", "/dev/zero 0 6 0 0 6 0", "/dev/full -19 -19", "/dev/random -19 -19", "/dev/urandom -19 -19", "28 5", "",
        ], program.Output.Split('\n'));
    }
}
