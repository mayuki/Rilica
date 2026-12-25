using System.Text;
using Rilica.Compiler;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// What a program with musl calls that does not work here, told when it is compiled: the sysroot's headers mark it, by
/// the list <c>eng/musl/unsupported.txt</c>.
/// </summary>
public sealed class UnsupportedCallTests : IDisposable
{
    private const string Heading = "#define _GNU_SOURCE\n#include <setjmp.h>\n#include <stdio.h>\n#include <stdlib.h>\n#include <unistd.h>\n";

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-unsupported-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void SkipWithoutSysroot() =>
        Assert.SkipWhen(MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");

    [Fact]
    public void WarnsOfACallThatCannotWorkAndCompilesIt()
    {
        using var program = LinuxProgram.BuildWithLibc(
            Heading +
            """
            static void start(void)
            {
                if (fork() < 0) perror("fork");
            }
            int main(void) { start(); return 0; }
            """,
            "-g", "-fno-inline");

        Assert.Matches(@"^start \(.*program\.c:8\) calls fork: .*the only process", Assert.Single(program.Warnings));
        Assert.Equal(0, program.Run());
        Assert.Equal("fork: Function not implemented\n", program.Error);
    }

    [Theory]
    [InlineData("static jmp_buf b; int main(void) { if (setjmp(b)) return 1; longjmp(b, 1); }", "setjmp", "longjmp")]
    [InlineData("static jmp_buf b; int main(void) { if (_setjmp(b)) return 1; _longjmp(b, 1); }", "_setjmp", "_longjmp")]
    [InlineData("static sigjmp_buf b; int main(void) { if (sigsetjmp(b, 1)) return 1; siglongjmp(b, 1); }", "sigsetjmp", "siglongjmp")]
    public void DoesNotCompileACallOfWhatTheLibraryDoesNotHave(string source, params string[] names)
    {
        var error = Assert.Throws<CompileException>(() => LinuxProgram.BuildWithLibc(Heading + source));

        Assert.Equal(names.Order(StringComparer.Ordinal), error.Problems.Select(static p => p.Message.Split(' ', ':')[3]).Order(StringComparer.Ordinal));
        Assert.All(error.Problems, static p => Assert.Equal("main", p.Function));
    }

    [Fact]
    public void TellsWhatTheHostDoesNotHaveWhereNoHeaderSaysIt()
    {
        var error = Assert.Throws<CompileException>(() => LinuxProgram.BuildWithLibc(
            "int setjmp(long *); int elsewhere(void); int main(void) { long b[40]; return setjmp(b) + elsewhere(); }", "-fno-builtin"));

        Assert.Empty(error.Problems);
        Assert.Contains("setjmp (referenced by program.c)", error.Message);
        Assert.Contains("elsewhere (referenced by program.c)", error.Message);
    }

    [Fact]
    public void SaysNothingOfWhatTheLibraryCallsItself()
    {
        // (popen's own part of the library is linked with a call through a pointer, which is no call of it, and has
        // calls of posix_spawn and pipe2)
        using var program = LinuxProgram.BuildWithLibc(
            Heading + "FILE *(*volatile start)(const char *, const char *) = popen;\nint main(void) { printf(\"%d\", start(\"a\", \"r\") == NULL); return 0; }");

        Assert.Empty(program.Warnings);
        Assert.Equal(0, program.Run());
        Assert.Equal("1", program.Output);
    }

    [Fact]
    public void AHeaderDeclaresNoMoreThanItDidWithoutItsMarks()
    {
        // execvpe is no function of POSIX: a program that does not ask for it may have its own
        SkipWithoutSysroot();
        var module = MuslSysroot.Compile("#include <unistd.h>\nint execvpe(int a, int b) { return a + b; }", "-std=c99", "-D_POSIX_C_SOURCE=200809L", "-Werror", "-Wall");

        Assert.DoesNotContain(module.Functions.Single(static f => f.Name == "execvpe").Attributes.Keys, static key => key.StartsWith("dontcall", StringComparison.Ordinal));
    }

    /// <summary>The list: each function with its header and whether a call of it is an error.</summary>
    private static List<(string Name, string Header, bool IsError)> ReadList()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Rilica.slnx")))
        {
            directory = directory.Parent ?? throw new DirectoryNotFoundException("the repository's root");
        }

        var list = new List<(string, string, bool)>();
        bool isError = false;
        foreach (string line in File.ReadLines(Path.Combine(directory.FullName, "eng", "musl", "unsupported.txt")))
        {
            string[] words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (!char.IsWhiteSpace(line[0]))
            {
                isError = words[0] == "error:";
                continue;
            }

            list.AddRange(words[1..].Select(name => (name, words[0], isError)));
        }

        return list;
    }

    [Theory]
    [InlineData("program.c")]
    [InlineData("program.cpp")]
    public void EveryFunctionOfTheListIsMarkedInItsHeader(string fileName)
    {
        SkipWithoutSysroot();
        var list = ReadList();
        var source = new StringBuilder("#define _GNU_SOURCE\n");
        source.AppendJoin("", list.Select(static f => $"#include <{f.Header}>\n").Distinct());
        source.Append("typedef void (*function)(void);\nextern const function functions[];\nconst function functions[] = {\n");
        source.AppendJoin("", list.Select(static f => $"    (function){f.Name},\n")).Append("};\n");
        var module = MuslSysroot.CompileFile(source.ToString(), fileName);

        // (in C++ the name is C's: the mark is inside of the header's extern "C")
        Assert.Equal(
            list.Select(static f => $"{f.Name} {(f.IsError ? "dontcall-error" : "dontcall-warn")}").Order(StringComparer.Ordinal),
            module.Functions
                .Where(static f => f.IsDeclaration)
                .SelectMany(static f => f.Attributes.Keys.Where(static key => key.StartsWith("dontcall-", StringComparison.Ordinal)).Select(key => $"{f.Name} {key}"))
                .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Calls every function that the list warns of in a way that would work on Linux, and has the program say which
    /// did: what the host learns goes from the list.
    /// </summary>
    [Fact]
    public void NoFunctionOfTheListWorks()
    {
        // (the library's own timer_create calls setjmp, which is not there)
        using var program = LinuxProgram.BuildWithLibcUnchecked(CallsOfTheList);
        program.Host.RootDirectory = _directory;
        int code = program.Run();

        Assert.Equal("", program.Error);
        Assert.Equal(0, code);
        string[] lines = program.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, static line => Assert.EndsWith(" fails", line));

        // (ftw stops the program, and is called below)
        Assert.Equal(
            ReadList().Where(static f => !f.IsError && f.Name != "ftw").Select(static f => f.Name).Order(StringComparer.Ordinal),
            lines.Select(static line => line.Split(' ')[0]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AWalkOfFilesWorksByTheNewerFunction()
    {
        const string Walk =
            """
            #include <ftw.h>
            static int count;
            static int one(const char *path, const struct stat *s, int type) { count++; return 0; }
            static int other(const char *path, const struct stat *s, int type, struct FTW *f) { count++; return 0; }
            int main(void) { return CALL ? 100 : count; }
            """;
        File.WriteAllText(Path.Combine(_directory, "file"), "");
        using var older = LinuxProgram.BuildWithLibc(Heading + Walk, "-DCALL=ftw(\"/\",one,4)");
        older.Host.RootDirectory = _directory;
        Assert.Throws<Runtime.TrapException>(() => older.Run());

        using var newer = LinuxProgram.BuildWithLibc(Heading + Walk, "-DCALL=nftw(\"/\",other,4,0)");
        newer.Host.RootDirectory = _directory;
        Assert.Equal(2, newer.Run());
    }

    private const string CallsOfTheList =
        """
        #define _GNU_SOURCE
        #include <dlfcn.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <mqueue.h>
        #include <poll.h>
        #include <pthread.h>
        #include <sched.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <spawn.h>
        #include <stdarg.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <syslog.h>
        #include <threads.h>
        #include <time.h>
        #include <unistd.h>
        #include <utime.h>
        #include <sys/epoll.h>
        #include <sys/eventfd.h>
        #include <sys/file.h>
        #include <sys/inotify.h>
        #include <sys/mman.h>
        #include <sys/msg.h>
        #include <sys/prctl.h>
        #include <sys/resource.h>
        #include <sys/select.h>
        #include <sys/sem.h>
        #include <sys/sendfile.h>
        #include <sys/shm.h>
        #include <sys/signalfd.h>
        #include <sys/socket.h>
        #include <sys/stat.h>
        #include <sys/statfs.h>
        #include <sys/statvfs.h>
        #include <sys/sysinfo.h>
        #include <sys/time.h>
        #include <sys/timerfd.h>
        #include <sys/times.h>
        #include <sys/uio.h>
        #include <sys/wait.h>

        extern char **environ;
        static void *of_thread(void *a) { return a; }
        static int of_other_thread(void *a) { return 0; }
        static void say(const char *name, int fails) { printf("%s %s\n", name, fails ? "fails" : "works"); }

        // By what a function returns, and by the error it leaves where that says nothing
        #define FAILS(name, ...) do { errno = 0; long r = (long)name(__VA_ARGS__); say(#name, r == -1); } while (0)
        #define GIVES_ERROR(name, ...) do { errno = 0; say(#name, name(__VA_ARGS__) == ENOSYS); } while (0)
        #define GIVES_NOTHING(name, ...) do { errno = 0; say(#name, !name(__VA_ARGS__)); } while (0)
        #define LEAVES_ERROR(name, ...) do { errno = 0; name(__VA_ARGS__); say(#name, errno == ENOSYS); } while (0)

        static void log_list(const char *format, ...)
        {
            va_list list;
            va_start(list, format);
            LEAVES_ERROR(vsyslog, LOG_ERR, format, list);
            va_end(list);
        }

        int main(void)
        {
            static char *arguments[] = { "/program", NULL };
            static char buffer[4096];
            int pair[2], status, file = open("/file", O_RDWR | O_CREAT, 0755), directory = open("/", O_RDONLY | O_DIRECTORY);
            pid_t process;
            pthread_t thread;
            thrd_t other_thread;
            struct pollfd polled = { file, POLLIN, 0 };
            struct timespec moment = { 0, 1 }, now;
            struct timeval short_time = { 0, 1 }, now_too;
            struct itimerval interval = { { 0, 0 }, { 0, 0 } };
            struct iovec vector = { buffer, 1 };
            struct statfs fs;
            struct statvfs vfs;
            struct rusage usage;
            struct tms used;
            struct sysinfo system_information;
            cpu_set_t cpus;
            gid_t groups[4];
            timer_t timer;
            sigset_t signals;
            siginfo_t information;
            stack_t stack;
            sigemptyset(&signals);
            sigaddset(&signals, SIGCHLD);
            clock_gettime(CLOCK_REALTIME, &now);
            gettimeofday(&now_too, NULL);
            if (file < 0 || directory < 0) return 1;

            FAILS(fork); FAILS(vfork); FAILS(_Fork); FAILS(daemon, 1, 1);
            FAILS(execv, "/file", arguments); FAILS(execve, "/file", arguments, environ); FAILS(execvp, "/file", arguments);
            FAILS(execvpe, "/file", arguments, environ); FAILS(execl, "/file", "file", (char *)NULL);
            FAILS(execle, "/file", "file", (char *)NULL, environ); FAILS(execlp, "/file", "file", (char *)NULL); FAILS(fexecve, file, arguments, environ);
            GIVES_ERROR(posix_spawn, &process, "/file", NULL, NULL, arguments, environ);
            GIVES_ERROR(posix_spawnp, &process, "/file", NULL, NULL, arguments, environ);
            FAILS(system, "true"); GIVES_NOTHING(popen, "true", "r");
            LEAVES_ERROR(wait, &status); LEAVES_ERROR(waitpid, -1, &status, WNOHANG); LEAVES_ERROR(wait3, &status, WNOHANG, NULL);
            LEAVES_ERROR(wait4, -1, &status, WNOHANG, NULL); LEAVES_ERROR(waitid, P_ALL, 0, &information, WEXITED | WNOHANG);

            errno = 0;
            say("pthread_create", pthread_create(&thread, NULL, of_thread, NULL) == EAGAIN);
            say("thrd_create", thrd_create(&other_thread, of_other_thread, NULL) == thrd_nomem);
            FAILS(socket, AF_INET, SOCK_STREAM, 0); FAILS(socketpair, AF_UNIX, SOCK_STREAM, 0, pair);
            LEAVES_ERROR(syslog, LOG_ERR, "text"); log_list("text");
            GIVES_NOTHING(dlopen, NULL, RTLD_NOW);

            FAILS(pipe, pair); FAILS(pipe2, pair, 0); FAILS(dup, file); FAILS(dup2, file, 9); FAILS(dup3, file, 9, 0); FAILS(mkfifo, "/pipe", 0600);
            GIVES_NOTHING(freopen, "/file", "r", stdin);
            FAILS(poll, &polled, 1, 0); FAILS(ppoll, &polled, 1, &moment, NULL);
            FAILS(select, 0, NULL, NULL, NULL, &short_time); FAILS(pselect, 0, NULL, NULL, NULL, &moment, NULL);
            FAILS(epoll_create, 1); FAILS(epoll_create1, 0); FAILS(eventfd, 0, 0); FAILS(timerfd_create, CLOCK_MONOTONIC, 0);
            FAILS(signalfd, -1, &signals, 0); FAILS(inotify_init); FAILS(inotify_init1, 0);

            FAILS(chmod, "/file", 0600); FAILS(fchmod, file, 0600); FAILS(fchmodat, AT_FDCWD, "/file", 0600, 0); LEAVES_ERROR(umask, 022);
            FAILS(utimensat, AT_FDCWD, "/file", NULL, 0); FAILS(futimens, file, NULL); FAILS(utime, "/file", NULL); FAILS(utimes, "/file", NULL);
            FAILS(chown, "/file", getuid(), getgid()); FAILS(fchown, file, getuid(), getgid()); FAILS(lchown, "/file", getuid(), getgid());

            FAILS(link, "/file", "/link"); FAILS(symlink, "/file", "/symbolic"); FAILS(truncate, "/file", 0); FAILS(fchdir, directory);
            FAILS(copy_file_range, file, NULL, file, NULL, 1, 0); GIVES_ERROR(posix_fallocate, file, 0, 1); FAILS(fallocate, file, 0, 0, 1);
            FAILS(flock, file, LOCK_EX); FAILS(sendfile, file, file, NULL, 1); FAILS(statfs, "/", &fs); FAILS(fstatfs, file, &fs);
            FAILS(statvfs, "/", &vfs); FAILS(fstatvfs, file, &vfs); FAILS(preadv, file, &vector, 1, 0); FAILS(pwritev, file, &vector, 1, 0);

            LEAVES_ERROR(alarm, 0); LEAVES_ERROR(ualarm, 0, 0); LEAVES_ERROR(pause);
            FAILS(setitimer, ITIMER_REAL, &interval, NULL); FAILS(getitimer, ITIMER_REAL, &interval); FAILS(timer_create, CLOCK_MONOTONIC, NULL, &timer);
            LEAVES_ERROR(sigsuspend, &signals); LEAVES_ERROR(sigwait, &signals, &status); LEAVES_ERROR(sigwaitinfo, &signals, &information);
            LEAVES_ERROR(sigtimedwait, &signals, &information, &moment); FAILS(sigpending, &signals);
            FAILS(sigqueue, getpid(), 0, (union sigval){ 0 }); FAILS(sigaltstack, NULL, &stack);

            FAILS(getrusage, RUSAGE_SELF, &usage); LEAVES_ERROR(getpriority, PRIO_PROCESS, 0); FAILS(setpriority, PRIO_PROCESS, 0, 0); LEAVES_ERROR(nice, 0);
            say("times", times(&used) == -ENOSYS); FAILS(sysinfo, &system_information); FAILS(mlock, buffer, 1); FAILS(mlockall, MCL_CURRENT);
            FAILS(prctl, PR_SET_NAME, "name"); FAILS(sched_getaffinity, 0, sizeof cpus, &cpus); FAILS(sched_setaffinity, 0, sizeof cpus, &cpus); FAILS(sched_getcpu);

            FAILS(setuid, getuid()); FAILS(setgid, getgid()); FAILS(seteuid, getuid()); FAILS(setegid, getgid());
            FAILS(setreuid, getuid(), getuid()); FAILS(setregid, getgid(), getgid()); FAILS(getgroups, 4, groups);
            FAILS(setsid); FAILS(getsid, 0); FAILS(setpgid, 0, 0); FAILS(getpgid, 0); say("getpgrp", getpgrp() < 0);
            FAILS(clock_settime, CLOCK_REALTIME, &now); FAILS(settimeofday, &now_too, NULL);

            FAILS(shmget, IPC_PRIVATE, 4096, 0600); FAILS(semget, IPC_PRIVATE, 1, 0600); FAILS(msgget, IPC_PRIVATE, 0600);
            errno = 0;
            say("mq_open", mq_open("/queue", O_RDWR | O_CREAT, 0600, NULL) == (mqd_t)-1);
            mkdir("/dev", 0755);
            mkdir("/dev/shm", 0755);
            say("sem_open", sem_open("/semaphore", O_CREAT, 0600, 1) == SEM_FAILED);
            return 0;
        }
        """;
}
