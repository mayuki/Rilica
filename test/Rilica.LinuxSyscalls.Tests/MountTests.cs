using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>Where a program finds the file systems that an application gives it (<see cref="ProgramOptions.Mounts"/>), and what the application sees of them.</summary>
public sealed class MountTests(MountTests.PlacesProgram places) : IClassFixture<MountTests.PlacesProgram>
{
    /// <summary>One program that does what its first argument says.</summary>
    public sealed class PlacesProgram : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(
            """
            #include <dirent.h>
            #include <errno.h>
            #include <fcntl.h>
            #include <signal.h>
            #include <spawn.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/file.h>
            #include <sys/inotify.h>
            #include <sys/mman.h>
            #include <sys/socket.h>
            #include <sys/stat.h>
            #include <sys/statfs.h>
            #include <sys/un.h>
            #include <sys/wait.h>
            #include <unistd.h>

            #define CHECK(condition) do { if (!(condition)) { fprintf(stderr, "line %d: %s (%m)\n", __LINE__, #condition); exit(99); } } while (0)
            #define FAILS(call, error) do { errno = 0; CHECK((call) == -1 && errno == error); } while (0)

            static int put(const char *name, const char *text)
            {
                int f = open(name, O_CREAT | O_TRUNC | O_WRONLY, 0644), n = write(f, text, strlen(text));
                return close(f) || n != strlen(text);
            }

            static int has(const char *name, const char *text)
            {
                char found[200] = "";
                int f = open(name, O_RDONLY), n = read(f, found, 199);
                return !close(f) && n == strlen(text) && !strcmp(found, text);
            }

            static int lists(const char *path, const char *name)
            {
                DIR *d = opendir(path);
                int isThere = 0;
                for (struct dirent *e; d && (e = readdir(d));)
                {
                    struct stat s;
                    if (strcmp(e->d_name, name)) continue;
                    CHECK(!fstatat(dirfd(d), name, &s, AT_SYMLINK_NOFOLLOW) && (e->d_type == DT_UNKNOWN || (s.st_ino == e->d_ino && s.st_mode >> 12 == e->d_type)));
                    isThere++;
                }

                if (d) closedir(d);
                return isThere;
            }

            /* what is in memory cannot be watched, which programs take for a reason to look now and then */
            static int watches(void)
            {
                int w = inotify_init1(IN_NONBLOCK);
                char events[200];
                CHECK(w >= 0 && !put("/memory/a", "one"));
                FAILS(inotify_add_watch(w, "/memory", IN_MODIFY), ENOSPC);
                FAILS(inotify_add_watch(w, "/memory/a", IN_MODIFY), ENOSPC);
                FAILS(inotify_add_watch(w, "/memory/missing", IN_MODIFY), ENOENT);
                CHECK(inotify_add_watch(w, "/directory", IN_MODIFY) > 0 && !put("/directory/a", "one") && read(w, events, sizeof events) > 0);
                return 0;
            }

            /* /memory, /missing/one/two and /again (the same as /memory) are in memory, /only can only be read */
            static int places(void)
            {
                char path[200];
                struct stat a, b;
                CHECK(lists("/", "memory") == 1 && lists("/", "missing") == 1 && lists("/missing", "one") == 1 && lists("/missing/one", "two") == 1);
                CHECK(!lists("/missing", "two") && !lists("/", ".wh"));
                CHECK(!put("/memory/a", "in memory") && has("/memory/a", "in memory") && has("/again/a", "in memory") && has("/memory/../again/./a", "in memory"));
                CHECK(!stat("/memory/a", &a) && !stat("/again/a", &b) && a.st_ino == b.st_ino && a.st_dev == b.st_dev);
                CHECK(!stat("/missing/one/two", &b) && a.st_dev != b.st_dev);

                /* from one to another nothing is renamed, also where both are the same */
                CHECK(!put("/missing/one/two/b", "two"));
                FAILS(rename("/memory/a", "/missing/one/two/a"), EXDEV);
                FAILS(rename("/memory/a", "/again/c"), EXDEV);
                FAILS(link("/memory/a", "/again/c"), EXDEV);
                FAILS(link("/only/file", "/memory/c"), EXDEV);
                FAILS(link("/memory/none", "/only/c"), ENOENT);

                /* a place is nobody's to take away, nor what leads to it */
                FAILS(rmdir("/memory"), EBUSY);
                FAILS(rename("/memory", "/again"), EBUSY);
                FAILS(rmdir("/missing/one"), EBUSY);
                FAILS(mkdir("/memory", 0755), EEXIST);
                FAILS(mkdir("/missing/new", 0755), EROFS);
                FAILS(open("/missing/one/new", O_CREAT | O_WRONLY, 0644), EROFS);

                /* links lead to what the program finds there, from wherever they are */
                CHECK(!symlink("/missing/one/two/b", "/memory/there") && has("/memory/there", "two"));
                CHECK(!symlink("/missing/one", "/memory/up") && has("/memory/up/two/b", "two") && has("/memory/up/../../again/a", "in memory"));
                CHECK(!put("/memory/there", "changed") && has("/missing/one/two/b", "changed"));
                CHECK(realpath("/memory/up/two/b", path) && !strcmp(path, "/missing/one/two/b"));

                CHECK(!chdir("/memory/up/two") && getcwd(path, 200) && !strcmp(path, "/missing/one/two") && has("b", "changed") && has("../../../memory/a", "in memory"));
                int d = open("/memory", O_RDONLY | O_DIRECTORY);
                CHECK(d >= 0 && !fchdir(d) && has("a", "in memory") && !fstat(d, &a) && S_ISDIR(a.st_mode) && !close(d) && !chdir("/"));

                /* what is open is opened again from its beginning, also by a path of its descriptor */
                char found[10] = "";
                int f = open("/memory/a", O_RDWR), g;
                CHECK(read(f, found, 3) == 3);
                sprintf(path, "/dev/fd/%d", f);
                g = open(path, O_RDONLY);
                CHECK(g < 0 || (read(g, found, 2) == 2 && !memcmp(found, "in", 2) && !close(g)));
                CHECK(read(f, found, 6) == 6 && !memcmp(found, "memory", 6) && !close(f));

                /* no pipes, no sockets */
                struct sockaddr_un name = { AF_UNIX, "/memory/socket" };
                int s = socket(AF_UNIX, SOCK_STREAM, 0);
                FAILS(mkfifo("/memory/pipe", 0644), EPERM);
                FAILS(bind(s, (struct sockaddr *)&name, sizeof name), EPERM);
                FAILS(connect(s, (struct sockaddr *)&name, sizeof name), ENOENT);
                strcpy(name.sun_path, "/memory/a");
                FAILS(connect(s, (struct sockaddr *)&name, sizeof name), ECONNREFUSED);
                close(s);

                struct statfs v;
                CHECK(!statfs("/memory/a", &v) && v.f_type == 0x01021994 && v.f_bavail > 0 && v.f_bavail <= v.f_blocks);
                if (geteuid())
                {
                    CHECK(!chmod("/memory/a", 0) && access("/memory/a", F_OK) == 0);
                    FAILS(open("/memory/a", O_RDONLY), EACCES);
                    FAILS(access("/memory/a", R_OK), EACCES);
                    CHECK(!chmod("/memory/a", 0644) && !mkdir("/memory/closed", 0600));
                    FAILS(open("/memory/closed/x", O_CREAT | O_WRONLY, 0644), EACCES);
                    CHECK(!chmod("/memory/closed", 0500));
                    FAILS(open("/memory/closed/x", O_CREAT | O_WRONLY, 0644), EACCES);
                    FAILS(chown("/memory/a", 0, 0), EPERM);
                }

                return 0;
            }

            /* /only has "file", "directory" and "link" (to /only/file) in it */
            static int reads(void)
            {
                struct timespec now[2] = { { 0, UTIME_NOW }, { 0, UTIME_NOW } };
                CHECK(has("/only/file", "stays") && has("/only/directory/../file", "stays"));
                FAILS(open("/only/file", O_WRONLY), EROFS);
                FAILS(open("/only/file", O_RDONLY | O_TRUNC), EROFS);
                FAILS(open("/only/new", O_CREAT | O_WRONLY, 0644), EROFS);
                FAILS(open("/only/file", O_CREAT | O_EXCL | O_WRONLY, 0644), EEXIST);
                FAILS(open("/only/none", O_WRONLY), ENOENT);
                CHECK(!close(open("/only/file", O_CREAT | O_RDONLY, 0644)));
                FAILS(mkdir("/only/directory", 0755), EEXIST);
                FAILS(mkdir("/only/new", 0755), EROFS);
                FAILS(mkdir("/only/none/new", 0755), ENOENT);
                FAILS(symlink("x", "/only/new"), EROFS);
                FAILS(link("/only/file", "/only/new"), EROFS);
                FAILS(link("/only/file", "/only/directory"), EEXIST);
                FAILS(mknod("/only/new", S_IFREG | 0644, 0), EROFS);
                FAILS(unlink("/only/file"), EROFS);
                FAILS(unlink("/only/none"), ENOENT);
                FAILS(rmdir("/only/directory"), EROFS);
                FAILS(rmdir("/only"), EBUSY);
                FAILS(rename("/only/file", "/only/new"), EROFS);
                FAILS(rename("/only/none", "/only/new"), ENOENT);
                FAILS(chmod("/only/file", 0600), EROFS);
                FAILS(chown("/only/file", -1, -1), EROFS);
                FAILS(utimensat(AT_FDCWD, "/only/file", now, 0), EROFS);
                FAILS(truncate("/only/file", 0), EROFS);
                FAILS(access("/only/file", W_OK), EROFS);
                FAILS(access("/only/none", W_OK), ENOENT);
                CHECK(!access("/only/file", R_OK));
                int f = open("/only/file", O_RDONLY);
                FAILS(fchmod(f, 0600), EROFS);
                FAILS(fchown(f, -1, -1), EROFS);
                FAILS(futimens(f, now), EROFS);
                CHECK(!close(f));
                f = open("/only/directory", O_RDONLY);
                FAILS(fchmod(f, 0700), EROFS);
                CHECK(!close(f));
                return 0;
            }

            /* the root is another one, in which there is only "/data/file" */
            static int root(void)
            {
                char text[100] = "";
                struct stat s;
                CHECK(getcwd(text, 100) && !strcmp(text, "/") && has("data/file", "of the root") && lists("/", "data") && lists("/", "dev") && !lists("/", "etc") && !lists("/", "C:"));
                FAILS(open("/etc/passwd", O_RDONLY), ENOENT);
                FAILS(chdir("/usr"), ENOENT);
                int n = open("/dev/null", O_RDWR);
                CHECK(n >= 0 && write(n, "x", 1) == 1 && read(n, text, 1) == 0 && !close(n) && !stat("/dev/null", &s) && S_ISCHR(s.st_mode));
                CHECK(lists("/dev", "null") == 1 && lists("/dev", "stdout") == 1);
                CHECK(!put("/dev/stdout", "out\n"));
                int m = shm_open("/shared", O_CREAT | O_RDWR, 0600);
                CHECK(m >= 0 && !ftruncate(m, 4096) && lists("/dev/shm", "shared"));
                char *p = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, m, 0);
                CHECK(p != MAP_FAILED && (p[0] = 'm') && pread(m, text, 1, 0) == 1 && text[0] == 'm' && !close(m) && !shm_unlink("/shared"));
                FAILS(mkdir("/dev/new", 0755), EROFS);
                CHECK(!mkdir("/tmp", 01777));
                FILE *t = tmpfile();
                CHECK(t && fputs("temporary", t) >= 0 && !fseek(t, 0, SEEK_SET) && fgets(text, 100, t) && !strcmp(text, "temporary") && !fclose(t));
                CHECK(!put("/data/new", "new"));
                CHECK(!rename("/data/new", "/data/renamed"));
                CHECK(!symlink("/data/file", "/tmp/link"));
                CHECK(readlink("/tmp/link", text, 100) == 10 && !memcmp(text, "/data/file", 10));
                CHECK(has("/tmp/link", "of the root"));
                return 0;
            }

            static int shares(void)
            {
                int f = open("/memory/f", O_CREAT | O_RDWR | O_APPEND, 0644), o = open("/memory/f", O_RDONLY);
                CHECK(write(f, "text", 4) == 4);
                char *p = mmap(NULL, 100, PROT_READ, MAP_SHARED, o, 0);
                CHECK(p != MAP_FAILED && p[0] == 't');
                if (mprotect(p, 100, PROT_READ | PROT_WRITE) == 0) puts("may be written");
                CHECK(!close(o) && !close(f));

                /* pages of one's own are a copy, and the program is told that it cannot have those of the file again */
                f = open("/memory/f", O_RDONLY);
                char *q = mmap(NULL, 100, PROT_READ | PROT_WRITE, MAP_PRIVATE, f, 0);
                CHECK(q != MAP_FAILED && !memcmp(q, "text", 5));
                q[0] = 'n';
                FAILS(madvise(q, 100, MADV_DONTNEED), EINVAL);
                CHECK(q[0] == 'n' && has("/memory/f", "text"));
                return 0;
            }

            /* gives "cat" one file as its input, at the place where this program is in it, and another one as its output */
            static int starts(void)
            {
                extern char **environ;
                char *arguments[] = { "cat", NULL }, text[20] = "";
                int in = open("/memory/in", O_RDONLY), out = open("/memory/out", O_CREAT | O_RDWR, 0644), status;
                pid_t p;
                posix_spawn_file_actions_t a;
                CHECK(read(in, text, 4) == 4 && write(out, "[", 1) == 1);
                posix_spawn_file_actions_init(&a);
                CHECK(!posix_spawn_file_actions_adddup2(&a, in, 0) && !posix_spawn_file_actions_adddup2(&a, out, 1));
                CHECK((errno = posix_spawnp(&p, "cat", &a, NULL, arguments, environ)) == 0 && waitpid(p, &status, 0) == p && status == 0);
                CHECK(write(out, "]", 1) == 1 && lseek(in, 0, SEEK_CUR) == 8 && read(in, text, 1) == 0);
                CHECK(has("/memory/out", "[data]"));

                /* its directory cannot be one that the system does not have */
                CHECK(!chdir("/memory"));
                CHECK(posix_spawnp(&p, "cat", &a, NULL, arguments, environ) == ENOENT);
                return 0;
            }

            static int leadsTo(int f, const char *path)
            {
                char name[40], found[200] = "";
                sprintf(name, "/proc/self/fd/%d", f);
                return readlink(name, found, 199) == strlen(path) && !strcmp(found, path);
            }

            /* what is open is found by the path of its descriptor, and is no more than the program may have */
            static int again(void)
            {
                char path[200];
                int o, f = open("/only/file", O_RDONLY), g = open("/memory/a", O_CREAT | O_RDWR, 0644), h = open("/directory/b", O_CREAT | O_RDWR, 0644);
                CHECK(leadsTo(f, "/only/file") && leadsTo(g, "/memory/a") && leadsTo(h, "/directory/b"));
                CHECK(!unlink("/memory/a") && leadsTo(g, "/memory/a (deleted)") && !put("/memory/a", "other") && leadsTo(g, "/memory/a (deleted)"));
                CHECK(!unlink("/directory/b") && leadsTo(h, "/directory/b (deleted)") && !close(g) && !close(h));

                sprintf(path, "/proc/self/fd/%d", f);
                CHECK((o = open(path, O_RDONLY)) >= 0 && !close(o));
                FAILS(open(path, O_WRONLY), EROFS);
                FAILS(open(path, O_RDONLY | O_TRUNC), EROFS);
                FAILS(truncate(path, 0), EROFS);
                FAILS(chmod(path, 0600), EROFS);
                FAILS(chown(path, -1, -1), EROFS);
                FAILS(utimensat(AT_FDCWD, path, NULL, 0), EROFS);
                FAILS(access(path, W_OK), EROFS);

                CHECK(!put("/memory/a", "stays") && !chmod("/memory/a", 0444) && has("/memory/a", "stays"));
                g = open("/memory/a", O_RDONLY);
                sprintf(path, "/proc/self/fd/%d", g);
                CHECK((o = open(path, O_RDONLY)) >= 0 && !close(o));
                if (geteuid())
                {
                    FAILS(open(path, O_WRONLY), EACCES);
                    FAILS(open(path, O_RDONLY | O_TRUNC), EACCES);
                }

                CHECK(has("/memory/a", "stays") && has("/only/file", "stays"));
                return 0;
            }

            /* only the last name of a socket's path is not followed as it is made */
            static int binds(void)
            {
                struct sockaddr_un name = { AF_UNIX, "/directory/link" };
                int s = socket(AF_UNIX, SOCK_STREAM, 0);
                CHECK(!symlink("/directory/none", "/directory/link") && !symlink("/memory/none", "/memory/link"));
                FAILS(bind(s, (struct sockaddr *)&name, sizeof name), EADDRINUSE);
                strcpy(name.sun_path, "/memory/link");
                FAILS(bind(s, (struct sockaddr *)&name, sizeof name), EADDRINUSE);
                strcpy(name.sun_path, "/only/link");
                FAILS(bind(s, (struct sockaddr *)&name, sizeof name), EADDRINUSE);
                strcpy(name.sun_path, "/directory/socket");
                CHECK(!bind(s, (struct sockaddr *)&name, sizeof name) && lists("/directory", "socket"));
                return 0;
            }

            static int makesLinks(void)
            {
                CHECK(!mkdir("/memory/a", 0755) && !mkdir("/memory/a/b", 0755) && !symlink("a/b", "/memory/link") && !symlink("none", "/memory/nowhere"));
                return 0;
            }

            static int locks(void)
            {
                char c;
                struct flock l = { F_WRLCK, SEEK_SET, 0, 0 };
                int f = open("/memory/lock", O_CREAT | O_RDWR, 0644);
                CHECK(!fcntl(f, F_SETLKW, &l) && write(1, "locked\n", 7) == 7 && read(0, &c, 1) == 1);
                return 0;
            }

            static int triesLock(void)
            {
                struct flock l = { F_WRLCK, SEEK_SET, 0, 0 };
                int f = open("/memory/lock", O_CREAT | O_RDWR, 0644);
                CHECK(!fcntl(f, F_GETLK, &l) && l.l_type == F_WRLCK && l.l_pid > 0 && l.l_pid != getpid());
                FAILS(fcntl(f, F_SETLK, &l), EAGAIN);
                CHECK(write(1, "waits\n", 6) == 6 && !fcntl(f, F_SETLKW, &l));
                return 0;
            }

            static int where(void)
            {
                char path[1000];
                CHECK(getcwd(path, 1000));
                puts(path);
                return 0;
            }

            int main(int argc, char **argv)
            {
                static const struct { const char *name; int (*run)(void); } all[] = {
                    { "places", places }, { "reads", reads }, { "root", root }, { "shares", shares }, { "starts", starts }, { "locks", locks }, { "tries", triesLock }, { "where", where },
                    { "watches", watches }, { "again", again }, { "binds", binds }, { "links", makesLinks } };
                for (int i = 0; i < sizeof all / sizeof *all; i++) if (!strcmp(argv[1], all[i].name)) return all[i].run();
                return 98;
            }
            """, "-w", "-D_GNU_SOURCE");

        public HostedProgram Program => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private readonly HostedProgram _program = places.Program;

    private static ProgramOptions Options(string command, Stream output, params (string Path, ProgramFileSystem Files)[] mounts)
    {
        var options = new ProgramOptions { Arguments = [command], StandardOutput = output, StandardError = output, StartsProcesses = true };
        foreach (var (path, files) in mounts)
        {
            options.Mounts.Add(path, files);
        }

        return options;
    }

    private async Task<(int ExitCode, string Output)> RunAsync(string command, params (string Path, ProgramFileSystem Files)[] mounts)
    {
        using var output = new MemoryStream();
        int exitCode = await _program.RunAsync(Options(command, output, mounts), Cancellation).WaitAsync(s_patience, Cancellation);
        return (exitCode, Encoding.UTF8.GetString(output.ToArray()));
    }

    /// <summary>A directory of the system's for a test, which is gone after it.</summary>
    private sealed class TemporaryDirectory : IDisposable
    {
        public string FullName { get; } = Directory.CreateTempSubdirectory("rilica-mounts-").FullName;

        public void Dispose() => Directory.Delete(FullName, recursive: true);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    // ---- What a program finds ----

    [Fact]
    public async Task FileSystemsAreWhereTheyAreMounted()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Join(directory.FullName, "file"), "stays");
        var memory = new MemoryFileSystem();
        Assert.Equal((0, ""), await RunAsync(
            "places", ("/memory", memory), ("/again/", memory), ("/missing/one/two", new MemoryFileSystem()), ("/only", new DirectoryFileSystem(directory.FullName, isReadOnly: true))));
        Assert.Equal("in memory", Encoding.UTF8.GetString(memory.ReadAllBytes("/a")));
        Assert.False(Path.Exists("/memory"));
    }

    [Fact]
    public async Task NothingIsChangedInADirectoryThatCanOnlyBeRead()
    {
        using var directory = new TemporaryDirectory();
        string file = Path.Join(directory.FullName, "file");
        File.WriteAllText(file, "stays");
        Directory.CreateDirectory(Path.Join(directory.FullName, "directory"));
        Assert.Equal((0, ""), await RunAsync("reads", ("/only", new DirectoryFileSystem(directory.FullName, isReadOnly: true))));
        Assert.Equal("stays", File.ReadAllText(file));
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(directory.FullName).Count());
    }

    [Fact]
    public async Task TheRootMayBeAnotherOne()
    {
        var root = new MemoryFileSystem();
        root.CreateDirectory("/data");
        root.WriteAllBytes("/data/file", "of the root"u8);
        Assert.Equal((0, "out\n"), await RunAsync("root", ("/", root)));
        Assert.Equal(["/data/file", "/data/renamed", "/tmp/link"], root.EnumerateFiles(recursive: true));

        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Join(directory.FullName, "data"));
        File.WriteAllText(Path.Join(directory.FullName, "data", "file"), "of the root");
        Assert.Equal((0, "out\n"), await RunAsync("root", ("/", new DirectoryFileSystem(directory.FullName))));
        Assert.Equal("new", File.ReadAllText(Path.Join(directory.FullName, "data", "renamed")));
    }

    [Theory]
    [InlineData("again")]
    [InlineData("binds")]
    public async Task TheWayToAFileIsAsOnLinux(string command)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems have no paths of descriptors that are links, and make sockets by other rules.");
        using TemporaryDirectory directory = new(), only = new();
        File.WriteAllText(Path.Join(only.FullName, "file"), "stays");
        File.CreateSymbolicLink(Path.Join(only.FullName, "link"), "/only/none");
        Assert.Equal((0, ""), await RunAsync(
            command, ("/memory", new MemoryFileSystem()), ("/directory", new DirectoryFileSystem(directory.FullName)),
            ("/only", new DirectoryFileSystem(only.FullName, isReadOnly: true))));
        Assert.Equal("stays", File.ReadAllText(Path.Join(only.FullName, "file")));
    }

    [Fact]
    public async Task FilesInMemoryAreNotWatched()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems have no inotify.");
        using var directory = new TemporaryDirectory();
        Assert.Equal((0, ""), await RunAsync("watches", ("/memory", new MemoryFileSystem()), ("/directory", new DirectoryFileSystem(directory.FullName))));
    }

    [Fact]
    public async Task PagesAreSharedByTheFileOrACopy()
    {
        // (only Linux opens a file without a name again, for less than it is open for)
        Assert.Equal((0, OperatingSystem.IsLinux() ? "" : "may be written\n"), await RunAsync("shares", ("/memory", new MemoryFileSystem())));
    }

    [Fact]
    public async Task AProcessHasFilesInMemory()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Elsewhere no process has a file in memory with a place of its own, or none is started.");
        var memory = new MemoryFileSystem();
        memory.WriteAllBytes("/in", "and data"u8);
        Assert.Equal((0, ""), await RunAsync("starts", ("/memory", memory)));
    }

    [Fact]
    public async Task ProgramsKeepEachOtherFromAFile()
    {
        var memory = new MemoryFileSystem();
        var input = new System.IO.Pipelines.Pipe();
        using var first = new Heard();
        using var second = new Heard();
        var options = Options("locks", first, ("/memory", memory));
        await using var one = _program.Start(new ProgramOptions
        {
            Arguments = options.Arguments, StandardInput = input.Reader.AsStream(), StandardOutput = first, StandardError = first, Mounts = { ["/memory"] = memory },
        });
        await first.WaitForAsync("locked\n");
        await using var other = _program.Start(Options("tries", second, ("/memory", memory)));
        await second.WaitForAsync("waits\n");
        Assert.False(other.Completion.IsCompleted);
        await input.Writer.WriteAsync(new byte[1], Cancellation);
        Assert.Equal(0, await one.Completion.WaitAsync(s_patience, Cancellation));
        Assert.Equal(0, await other.Completion.WaitAsync(s_patience, Cancellation));
    }

    /// <summary>What a program has written, to be waited for.</summary>
    private sealed class Heard : MemoryStream
    {
        private volatile string _text = "";

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _text += Encoding.UTF8.GetString(buffer.Span);
            return default;
        }

        public async Task WaitForAsync(string text)
        {
            var end = DateTime.UtcNow + s_patience;
            while (!_text.Contains(text))
            {
                Assert.True(DateTime.UtcNow < end, $"It has written: {_text}");
                await Task.Delay(5, Cancellation);
            }
        }
    }

    [Fact]
    public async Task BeginsInADirectoryOfItsOwn()
    {
        var memory = new MemoryFileSystem();
        memory.CreateDirectory("/in/it");
        Assert.Equal("/memory/in/it\n", await WhereAsync("/memory/in/it", ("/memory", memory)));
        Assert.Equal("/\n", await WhereAsync(null, ("/", memory)));
        Assert.Equal("/in\n", await WhereAsync("/in", ("/", memory)));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => WhereAsync("/memory/none", ("/memory", memory)));

        // (a ".." behind a link leaves the directory that the link leads to)
        var linked = new MemoryFileSystem();
        Assert.Equal((0, ""), await RunAsync("links", ("/memory", linked)));
        Assert.Equal("/memory/a\n", await WhereAsync("/memory/link/..", ("/memory", linked)));

        using var directory = new TemporaryDirectory();
        string own = OperatingSystem.IsWindows() ? "/" + directory.FullName.Replace('\\', '/') : directory.FullName;
        Assert.EndsWith(own + "\n", await WhereAsync(directory.FullName, ("/memory", memory)));

        async Task<string> WhereAsync(string? working, (string Path, ProgramFileSystem Files) mount)
        {
            using var output = new MemoryStream();
            var options = new ProgramOptions { Arguments = ["where"], WorkingDirectory = working, StandardOutput = output, Mounts = { [mount.Path] = mount.Files } };
            Assert.Equal(0, await _program.RunAsync(options, Cancellation));
            return Encoding.UTF8.GetString(output.ToArray());
        }
    }

    [Theory]
    [InlineData("work")]
    [InlineData("")]
    [InlineData("/a/../b")]
    public void APlaceIsAPathFromTheRoot(string path) =>
        Assert.Throws<ArgumentException>(() => _program.Start(new ProgramOptions { Mounts = { [path] = new MemoryFileSystem() } }));

    [Fact]
    public void APlaceHoldsOneFileSystemAndIsNoFile()
    {
        Assert.Throws<ArgumentException>(() => _program.Start(new ProgramOptions { Mounts = { ["/a"] = new MemoryFileSystem(), ["/a/"] = new MemoryFileSystem() } }));
        var memory = new MemoryFileSystem();
        memory.WriteAllBytes("/file", "text"u8);
        Assert.Throws<ArgumentException>(() => _program.Start(new ProgramOptions { Mounts = { ["/a"] = memory, ["/a/file/b"] = new MemoryFileSystem() } }));
    }

    // ---- What the application does ----

    /// <summary>The same for files in memory and for those of a directory.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheApplicationReadsAndWritesFiles(bool isInMemory)
    {
        using var directory = new TemporaryDirectory();
        ProgramFileSystem files = isInMemory ? new MemoryFileSystem() : new DirectoryFileSystem(directory.FullName);
        files.CreateDirectory("/a/b");
        files.CreateDirectory("a/b/");
        files.WriteAllBytes("/a/b/two", "2"u8);
        files.WriteAllBytes("a/one", "first text"u8);
        files.WriteAllBytes("/a/one", "1"u8);
        Assert.Equal(Bytes("1"), files.ReadAllBytes("/a//./one"));
        Assert.Equal(["/a/one"], files.EnumerateFiles("/a"));
        Assert.Equal(["/a/b/two", "/a/one"], files.EnumerateFiles(recursive: true));
        Assert.True(files.FileExists("/a/one") && !files.FileExists("/a") && !files.FileExists("/none") && !files.FileExists("/a/one/x"));
        Assert.True(files.DirectoryExists("/a") && files.DirectoryExists("/") && !files.DirectoryExists("/a/one") && !files.DirectoryExists("/none"));

        using (var stream = files.Open("/a/one", FileMode.Append))
        {
            Assert.False(stream.CanRead);
            stream.Write("23"u8);
            Assert.Equal(Bytes("123"), files.ReadAllBytes("/a/one"));
        }

        using (var stream = files.Open("/a/one", FileMode.Open))
        {
            stream.Seek(-1, SeekOrigin.End);
            Assert.Equal('3', stream.ReadByte());
            Assert.Equal(-1, stream.ReadByte());
            stream.Position = 5;
            stream.Write("x"u8);
            Assert.Equal(6, stream.Length);
            stream.SetLength(4);
            Assert.Equal(4, stream.Position);
        }

        Assert.Equal(Bytes("123\0"), files.ReadAllBytes("/a/one"));
        Assert.Throws<IOException>(() => files.Open("/a/one", FileMode.CreateNew));
        Assert.Throws<FileNotFoundException>(() => files.OpenRead("/none"));
        Assert.Throws<FileNotFoundException>(() => files.OpenRead("/a/one/x"));
        Assert.Throws<FileNotFoundException>(() => files.WriteAllBytes("/none/x", ""u8));
        Assert.Throws<UnauthorizedAccessException>(() => files.OpenRead("/a"));
        Assert.Throws<IOException>(() => files.CreateDirectory("/a/one"));
        Assert.Throws<ArgumentException>(() => files.OpenRead("/a/../a/one"));
        Assert.Throws<ArgumentException>(() => files.Open("/a/one", FileMode.Create, FileAccess.Read));
        Assert.Throws<ArgumentException>(() => files.Open("/a/one", FileMode.Append, FileAccess.ReadWrite));
        Assert.Throws<IOException>(() => files.Delete("/a"));
        Assert.Throws<FileNotFoundException>(() => files.Delete("/none"));
        files.Delete("/a/b/two");
        files.Delete("/a/b");
        files.Delete("/a/one");
        files.Delete("/a");
        Assert.Empty(files.EnumerateFiles(recursive: true));
    }

    [Fact]
    public void NothingIsWrittenToADirectoryThatCanOnlyBeRead()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Join(directory.FullName, "file"), "stays");
        var files = new DirectoryFileSystem(directory.FullName, isReadOnly: true);
        Assert.Equal(Bytes("stays"), files.ReadAllBytes("/file"));
        Assert.Throws<UnauthorizedAccessException>(() => files.WriteAllBytes("/file", "x"u8));
        Assert.Throws<UnauthorizedAccessException>(() => files.WriteAllBytes("/new", "x"u8));
        Assert.Throws<UnauthorizedAccessException>(() => files.CreateDirectory("/new"));
        Assert.Throws<UnauthorizedAccessException>(() => files.Delete("/file"));
        Assert.Throws<DirectoryNotFoundException>(() => new DirectoryFileSystem(Path.Join(directory.FullName, "none")));
    }

    [Fact]
    public async Task ANewFileIsMadeByNoLink()
    {
        var files = new MemoryFileSystem();
        Assert.Equal((0, ""), await RunAsync("links", ("/memory", files)));
        Assert.Throws<IOException>(() => files.Open("/nowhere", FileMode.CreateNew));
        Assert.False(files.FileExists("/none"));
        files.WriteAllBytes("/nowhere", "text"u8);
        Assert.True(files.FileExists("/none"));
    }

    [Fact]
    public void AFileMayBeLongerThanAnArray()
    {
        var files = new MemoryFileSystem();
        using var stream = files.Open("/long", FileMode.Create);
        stream.SetLength(1L << 32);
        Assert.Throws<IOException>(() => files.ReadAllBytes("/long"));
        stream.Position = (1L << 32) - 1;
        stream.Write([7]);
        stream.Position = (1L << 42) + (1L << 32) - 1;
        Assert.Throws<IOException>(() => stream.Write([7]));
        stream.Position = long.MaxValue;
        Assert.Throws<IOException>(() => stream.Write([7]));
        Assert.Equal(0, stream.Read(new byte[1]));
        Assert.Equal(1L << 32, stream.Length);
    }

    [Fact]
    public void SeveralThreadsWriteOneFile()
    {
        const int Threads = 8, Lines = 2000;
        var files = new MemoryFileSystem();
        Parallel.For(0, Threads, i =>
        {
            using var stream = files.Open("/log", FileMode.Append);
            for (int line = 0; line < Lines; line++)
            {
                stream.Write(Bytes($"{i} {line}\n"));
            }
        });
        string[] lines = Encoding.UTF8.GetString(files.ReadAllBytes("/log")).TrimEnd().Split('\n');
        Assert.Equal(Threads * Lines, lines.Distinct().Count());
        Assert.Equal(Threads * Lines, lines.Length);
    }
}
