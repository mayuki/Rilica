using System.Text;
using System.Text.RegularExpressions;
using Rilica.Compiler;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// What a program with musl calls that does not work here, told when it is compiled: the sysroot's headers mark it, by
/// the list <c>eng/musl/unsupported.txt</c>.
/// </summary>
public sealed partial class UnsupportedCallTests : IDisposable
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

        Assert.Matches(@"^start \(.*program\.c:8\) calls fork: .*cannot be copied", Assert.Single(program.Warnings));
        Assert.Equal(0, program.Run());
        Assert.Equal("fork: Function not implemented\n", program.Error);
    }

    [Fact]
    public void TellsWhatTheHostDoesNotHaveWhereNoHeaderSaysIt()
    {
        var error = Assert.Throws<CompileException>(() => LinuxProgram.BuildWithLibc(
            "int nowhere(long *); int elsewhere(void); int main(void) { long b[40]; return nowhere(b) + elsewhere(); }"));

        Assert.Empty(error.Problems);
        Assert.Contains("nowhere (referenced by program.c)", error.Message);
        Assert.Contains("elsewhere (referenced by program.c)", error.Message);
    }

    [Fact]
    public void SaysNothingOfWhatTheLibraryCallsItself()
    {
        // (wordexp's own part of the library has a call of fork)
        using var program = LinuxProgram.BuildWithLibc(
            Heading + "#include <wordexp.h>\nint main(void) { wordexp_t words; printf(\"%d\", wordexp(\"a\", &words, 0) == WRDE_NOSPACE); return 0; }");

        Assert.Empty(program.Warnings);
        Assert.Equal(0, program.Run());
        Assert.Equal("1", program.Output);
    }

    [Fact]
    public void AHeaderDeclaresNoMoreThanItDidWithoutItsMarks()
    {
        // splice is no function of POSIX: a program that does not ask for it may have its own
        SkipWithoutSysroot();
        var module = MuslSysroot.Compile("#include <fcntl.h>\nint splice(int a, int b) { return a + b; }", "-std=c99", "-D_POSIX_C_SOURCE=200809L", "-Werror", "-Wall");

        Assert.DoesNotContain(module.Functions.Single(static f => f.Name == "splice").Attributes.Keys, static key => key.StartsWith("dontcall", StringComparison.Ordinal));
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
            list.Select(static f => $"{f.Name} {(f.IsError ? "dontcall-error" : "dontcall-warn")}").Distinct().Order(StringComparer.Ordinal),
            module.Functions
                .Where(static f => f.IsDeclaration)
                .SelectMany(static f => f.Attributes.Keys.Where(static key => key.StartsWith("dontcall-", StringComparison.Ordinal)).Select(key => $"{f.Name} {key}"))
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AProgramMayDeclareAFunctionOfTheListBeforeItsHeaderDoes()
    {
        // (BusyBox does so with klogctl. vfork is one that clang declares by itself)
        using var program = LinuxProgram.BuildWithLibc(
            "int fork(void); int vfork(void); int klogctl(int, char *, int);\n" + Heading +
            "#include <sys/klog.h>\nint main(void) { return fork() + vfork() + klogctl(0, 0, 0) != -3; }",
            "-Wall", "-Wextra", "-Werror");

        Assert.Equal(["fork", "klogctl", "vfork"], program.Warnings.Select(static warning => warning.Split(" calls ")[1].Split(':')[0]).Order(StringComparer.Ordinal));
    }

    /// <summary>A program may include any of the headers, and the call would not be told where another marks the function.</summary>
    [Fact]
    public void EveryHeaderThatDeclaresAFunctionOfTheListMarksIt()
    {
        SkipWithoutSysroot();
        string directory = Path.Combine(MuslSysroot.Path!, "include");
        var marked = ReadList().ToLookup(static f => f.Name, static f => f.Header);
        var declared =
            from file in Directory.EnumerateFiles(directory, "*.h", SearchOption.AllDirectories)
            from line in File.ReadLines(file)
            where line.Length > 0 && (char.IsAsciiLetter(line[0]) || line[0] == '_')
            from match in Declaration().Matches(line)
            where marked.Contains(match.Value)
            select (Name: match.Value, Header: Path.GetRelativePath(directory, file).Replace('\\', '/'));

        Assert.Equal(
            marked.SelectMany(static f => f, static (f, header) => (f.Key, header)).Order(),
            declared.Distinct().Order());
    }

    [GeneratedRegex(@"[A-Za-z_]\w*(?=\s*\()")]
    private static partial Regex Declaration();

    /// <summary>
    /// Calls every function that the list warns of in a way that would work on Linux, and has the program say which
    /// did: what the host learns goes from the list.
    /// </summary>
    [Fact]
    public void NoFunctionOfTheListWorks()
    {
        using var program = LinuxProgram.BuildWithLibc(CallsOfTheList);
        program.Host.RootDirectory = _directory;
        int code = program.Run();

        Assert.Equal("", program.Error);
        Assert.Equal(0, code);
        string[] lines = program.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, static line => Assert.EndsWith(" fails", line));

        // (ftw stops the program, and is called below. A semaphore that has a name is one for the threads of a process)
        Assert.Equal(
            ReadList().Where(static f => !f.IsError && f.Name is not ("ftw" or "sem_open")).Select(static f => f.Name).Distinct().Order(StringComparer.Ordinal),
            lines.Select(static line => line.Split(' ')[0]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ASemaphoreWithANameWorksInTheProcess()
    {
        const string Use =
            """
            #include <fcntl.h>
            #include <semaphore.h>
            #include <sys/stat.h>
            int main(void)
            {
                int value;
                mkdir("/dev", 0755);
                mkdir("/dev/shm", 0755);
                sem_t *one = sem_open("/semaphore", O_CREAT, 0600, 1), *same = sem_open("/semaphore", 0);
                if (one == SEM_FAILED || same != one) return 1;
                return sem_wait(one) || sem_trywait(same) != -1 || sem_post(same) || sem_getvalue(one, &value) || value != 1 ? 2 : 0;
            }
            """;
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows puts no pages of a file into a program's own memory.");
        using var program = LinuxProgram.BuildWithLibc(Heading + Use);
        program.Host.RootDirectory = _directory;
        Assert.Contains("another process", Assert.Single(program.Warnings.Distinct()));
        Assert.Equal(0, program.Run());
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
        #include <grp.h>
        #include <mqueue.h>
        #include <pthread.h>
        #include <sched.h>
        #include <semaphore.h>
        #include <signal.h>
        #include <stdarg.h>
        #include <stdio.h>
        #include <stdlib.h>
        #include <threads.h>
        #include <time.h>
        #include <unistd.h>
        #include <sys/fanotify.h>
        #include <sys/fsuid.h>
        #include <sys/inotify.h>
        #include <sys/klog.h>
        #include <sys/mman.h>
        #include <sys/mount.h>
        #include <sys/msg.h>
        #include <sys/personality.h>
        #include <sys/ptrace.h>
        #include <sys/quota.h>
        #include <sys/reboot.h>
        #include <sys/sem.h>
        #include <sys/shm.h>
        #include <sys/stat.h>
        #include <sys/swap.h>
        #include <sys/time.h>
        #include <sys/timerfd.h>
        #include <sys/timex.h>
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

        int main(void)
        {
            static char *arguments[] = { "/program", NULL };
            static char buffer[4096];
            int status, file = open("/file", O_RDWR | O_CREAT, 0755), directory = open("/", O_RDONLY | O_DIRECTORY);
            pid_t process;
            pthread_t thread;
            thrd_t other_thread;
            struct timespec now;
            struct timeval now_too;
            struct timex adjustment = { 0 };
            struct dqblk quota;
            struct sched_param schedule = { 0 };
            struct iovec bytes = { buffer, 1 };
            struct { struct file_handle handle; char bytes[128]; } handle = { { 128, 0 } };
            int mount_id, pipe_ends[2], other_ends[2];
            cpu_set_t cpus;
            timer_t timer;
            sigset_t signals;
            siginfo_t information;
            sigemptyset(&signals);
            sigaddset(&signals, SIGCHLD);
            char *page = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
            clock_gettime(CLOCK_REALTIME, &now);
            gettimeofday(&now_too, NULL);
            if (file < 0 || directory < 0 || pipe(pipe_ends) || pipe(other_ends) || write(pipe_ends[1], "text", 4) != 4) return 1;

            FAILS(fork); FAILS(vfork); FAILS(_Fork); FAILS(daemon, 1, 1);
            errno = 0;
            say("pthread_create", pthread_create(&thread, NULL, of_thread, NULL) == EAGAIN);
            say("thrd_create", thrd_create(&other_thread, of_other_thread, NULL) == thrd_nomem);
            GIVES_NOTHING(dlopen, NULL, RTLD_NOW);

            FAILS(timerfd_create, CLOCK_MONOTONIC, 0);
            FAILS(inotify_init); FAILS(inotify_init1, 0); FAILS(fanotify_init, FAN_CLASS_NOTIF, O_RDONLY);

            FAILS(splice, pipe_ends[0], NULL, file, NULL, 1, 0); FAILS(tee, pipe_ends[0], other_ends[1], 1, 0); FAILS(vmsplice, pipe_ends[1], &bytes, 1, 0);
            FAILS(name_to_handle_at, directory, "file", &handle.handle, &mount_id, 0); FAILS(open_by_handle_at, directory, &handle.handle, O_RDONLY);
            FAILS(process_vm_readv, getpid(), &bytes, 1, &bytes, 1, 0); FAILS(process_vm_writev, getpid(), &bytes, 1, &bytes, 1, 0);
            FAILS(mincore, page, 4096, (unsigned char *)buffer); FAILS(remap_file_pages, page, 4096, 0, 0, 0);

            FAILS(timer_create, CLOCK_MONOTONIC, NULL, &timer);

            FAILS(mlock, buffer, 1); FAILS(mlock2, buffer, 1, 0); FAILS(mlockall, MCL_CURRENT);
            CPU_ZERO(&cpus);
            CPU_SET(0, &cpus);
            FAILS(sched_setaffinity, 0, sizeof cpus, &cpus); GIVES_ERROR(pthread_setaffinity_np, pthread_self(), sizeof cpus, &cpus);
            FAILS(sched_getscheduler, 0); FAILS(sched_getparam, 0, &schedule); FAILS(sched_setscheduler, 0, SCHED_OTHER, &schedule); FAILS(sched_setparam, 0, &schedule);

            FAILS(setuid, getuid()); FAILS(setgid, getgid()); FAILS(seteuid, getuid()); FAILS(setegid, getgid());
            FAILS(setreuid, getuid(), getuid()); FAILS(setregid, getgid(), getgid());
            FAILS(setresuid, getuid(), getuid(), getuid()); FAILS(setresgid, getgid(), getgid(), getgid());
            FAILS(setgroups, 0, NULL); FAILS(initgroups, "root", 0); FAILS(setfsuid, getuid()); FAILS(setfsgid, getgid());
            FAILS(setsid); FAILS(setpgid, 0, 0);
            FAILS(clock_settime, CLOCK_REALTIME, &now); FAILS(settimeofday, &now_too, NULL); FAILS(stime, &now.tv_sec);
            FAILS(adjtime, NULL, &now_too); FAILS(adjtimex, &adjustment); FAILS(clock_adjtime, CLOCK_REALTIME, &adjustment);

            FAILS(mount, "none", "/", "tmpfs", 0, NULL); FAILS(umount, "/"); FAILS(umount2, "/", 0); FAILS(chroot, "/");
            FAILS(sethostname, "name", 4); FAILS(setdomainname, "name", 4); FAILS(acct, NULL); FAILS(vhangup);
            FAILS(unshare, 0); FAILS(setns, file, 0); FAILS(personality, 0xffffffff); FAILS(ptrace, PTRACE_TRACEME, 0, NULL, NULL);
            FAILS(reboot, RB_DISABLE_CAD); FAILS(swapon, "/file", 0); FAILS(swapoff, "/file"); FAILS(klogctl, 10, NULL, 0);
            FAILS(quotactl, QCMD(Q_GETQUOTA, USRQUOTA), "/file", 0, (char *)&quota);

            FAILS(semget, IPC_PRIVATE, 1, 0600); FAILS(msgget, IPC_PRIVATE, 0600);
            errno = 0;
            say("mq_open", mq_open("/queue", O_RDWR | O_CREAT, 0600, NULL) == (mqd_t)-1);
            return 0;
        }
        """;
}
