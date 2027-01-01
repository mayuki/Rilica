using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.LinuxSyscalls;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>Programs with a C library that start by themselves (<c>compile --executable</c>), each run as a process.</summary>
public sealed partial class ExecutableTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-executable-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string At(string name) => Path.Combine(_directory, name);

    private static int Rilica(params string[] arguments) => (int)typeof(CompileCommand).Assembly.EntryPoint!.Invoke(null, [arguments])!;

    /// <summary>What a program is for: Linux with musl, or WASI.</summary>
    public enum Library
    {
        Musl,
        Wasi,
    }

    /// <summary>Compiles a C program for its C library and returns what is linked for it.</summary>
    private string[] Inputs(Library library, string source)
    {
        string program = At("program.o");
        if (library == Library.Musl)
        {
            Assert.SkipWhen(MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");
            File.WriteAllBytes(program, MuslSysroot.CompileToBitcode(source, "program.c"));
            return [program, MuslSysroot.PathOf("crt1.o"), MuslSysroot.PathOf("libc.a")];
        }

        Assert.SkipWhen(WasiSdk.Sysroot is null, "The sysroot of wasi-sdk is not there (eng/wasi/fetch-sysroot.sh fetches it).");
        File.WriteAllBytes(program, WasiSdk.CompileToBitcode(source, "program.c"));
        return [program, WasiSdk.PathOf("crt1-command.o"), WasiSdk.PathOf("libc.a")];
    }

    /// <summary>Makes <c>program.dll</c> of a C program.</summary>
    private int Compile(Library library, string source, params string[] options) =>
        Rilica(["compile", .. Inputs(library, source), "-o", At("program.dll"), .. options]);

    /// <summary>What runs an assembly.</summary>
    private static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    /// <summary>Starts <c>program.dll</c> in the directory of the test, which is its current one, and waits for its end.</summary>
    private (int ExitCode, string Output, string Error) Run(string input = "", params string[] arguments) =>
        RunCommand(Dotnet, input, [At("program.dll"), .. arguments]);

    /// <summary>The environment variables that a program finds beside those of the tests, or null for what it is not to find.</summary>
    private readonly Dictionary<string, string?> _variables = new() { ["RILICA_TEST"] = "of the process" };

    private (int ExitCode, string Output, string Error) RunCommand(string command, string input, params string[] arguments)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = _directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (variable, value) in _variables)
        {
            start.Environment.Remove(variable);
            if (value is not null)
            {
                start.Environment[variable] = value;
            }
        }

        using var process = Process.Start(start)!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        return (process.ExitCode, output.Result, error.Result);
    }

    private const string Surroundings =
        """
        #include <stdio.h>
        #include <stdlib.h>
        int main(int argc, char **argv)
        {
            char line[100];
            for (int i = 0; i < argc; i++) printf("%s;", argv[i]);
            printf("%s;%s", getenv("RILICA_TEST"), fgets(line, sizeof line, stdin));
            for (int i = 1; i < argc; i++)
            {
                FILE *file = fopen(argv[i], "r");
                printf(";%s", file ? fgets(line, sizeof line, file) : "none");
            }

            FILE *made = fopen("made.txt", "w");
            fputs("made", made);
            fputs("told", stderr);
            return 7;
        }
        """;

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Musl, "--address-model", "host")]
    [InlineData(Library.Musl, "--hosted", "Media.Tool")]
    [InlineData(Library.Musl, "--address-model", "isolated")]
    [InlineData(Library.Wasi)]
    public void RunsAsTheProcessThatItIsIn(Library library, params string[] options)
    {
        File.WriteAllText(At("a file.txt"), "read");
        Assert.Equal(0, Compile(library, Surroundings, ["--executable", .. options]));

        // (the name of an argument that is no file need not be one of ASCII)
        Assert.Equal((7, "program;a file.txt;ない;of the process;typed;read;none", "told"), Run("typed", "a file.txt", "ない"));
        Assert.Equal("made", File.ReadAllText(At("made.txt")));
    }

    [Fact]
    public void FindsAFileByThePathOfTheProcess()
    {
        File.WriteAllText(At("file.txt"), "read");
        Assert.Equal(0, Compile(Library.Musl, Surroundings, "--executable"));
        Assert.EndsWith(";read", Run("typed", At("file.txt")).Output);
    }

    /// <summary>Windows has the directory of the user, in which programs look for their settings, by another name.</summary>
    [Fact]
    public void FindsTheDirectoryOfTheUser()
    {
        const string Source =
            """
            #include <stdio.h>
            #include <stdlib.h>
            int main(void)
            {
                char path[4096], line[100];
                if (!getenv("HOME")) return puts("none") < 0;
                snprintf(path, sizeof path, "%s/.settings", getenv("HOME"));
                FILE *file = fopen(path, "r");
                puts(file ? fgets(line, sizeof line, file) : path);
            }
            """;

        Directory.CreateDirectory(At("user"));
        Directory.CreateDirectory(At("home"));
        File.WriteAllText(At("user/.settings"), "of the user");
        File.WriteAllText(At("home/.settings"), "of the home");
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));

        (_variables["USERPROFILE"], _variables["HOME"]) = (Path.GetFullPath(At("user")), null);
        Assert.Equal((0, OperatingSystem.IsWindows() ? "of the user\n" : "none\n", ""), Run());

        // What somebody has set stands, on Windows by any case
        _variables["Home"] = Path.GetFullPath(At("home"));
        Assert.Equal((0, OperatingSystem.IsWindows() ? "of the home\n" : "none\n", ""), Run());
        _variables.Remove("Home");
        _variables["HOME"] = Path.GetFullPath(At("home"));
        Assert.Equal((0, "of the home\n", ""), Run());
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void HasTheNetworkOfTheProcess(string model)
    {
        const string Source =
            """
            #include <arpa/inet.h>
            #include <sys/socket.h>
            int main(void)
            {
                struct sockaddr_in at = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
                socklen_t length = sizeof at;
                int s = socket(AF_INET, SOCK_STREAM, 0), c = socket(AF_INET, SOCK_STREAM, 0);
                if (bind(s, (struct sockaddr *)&at, sizeof at) || listen(s, 1) || getsockname(s, (struct sockaddr *)&at, &length)) return 1;
                return connect(c, (struct sockaddr *)&at, sizeof at) || accept(s, 0, 0) < 0 ? 2 : 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable", "--address-model", model));
        Assert.Equal((0, "", ""), Run());
    }

    [Theory]
    [InlineData(Library.Musl, "--static-link")]
    [InlineData(Library.Wasi)]
    public void IsOneAssemblyAndWhatTheRuntimeReadsForIt(Library library, params string[] options)
    {
        Assert.Equal(0, Compile(library, "int main(void) { return 0; }", ["--executable", .. options]));
        Assert.Equal(["program.dll", "program.o", "program.runtimeconfig.json"], Directory.GetFiles(_directory).Select(Path.GetFileName).Order());

        using var image = new PEReader(File.OpenRead(At("program.dll")));
        var metadata = image.GetMetadataReader();
        Assert.DoesNotContain(
            metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)), static name => name.StartsWith("Rilica", StringComparison.Ordinal));

        // (that of the exports, of which there are none)
        var types = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Where(static type => (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public);
        Assert.DoesNotContain(
            types.SelectMany(static type => type.GetMethods()).Select(metadata.GetMethodDefinition),
            static method => (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public);
    }

    [Theory]
    [InlineData(Library.Musl, "ImageSize")]
    [InlineData(Library.Musl, "MemoryMinimum", "--address-model", "isolated")]
    [InlineData(Library.Wasi, "MemoryMinimum")]
    public void APointerOfAProgramForLinuxIsAnAddressOfTheProcess(Library library, string size, params string[] options)
    {
        Assert.Equal(0, Compile(library, "int main(void) { return 0; }", ["--executable", .. options]));
        using var image = new PEReader(File.OpenRead(At("program.dll")));
        var metadata = image.GetMetadataReader();
        Assert.Contains(size, metadata.FieldDefinitions.Select(handle => metadata.GetString(metadata.GetFieldDefinition(handle).Name)));
    }

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Musl, "--address-model", "isolated")]
    [InlineData(Library.Wasi)]
    public void HasTheStackThatCProgramsAreWrittenFor(Library library, params string[] options)
    {
        // (6 MiB: more than the linker gives a program by itself, and Windows the first thread of a process)
        const string Source =
            """
            #include <string.h>
            __attribute__((noinline)) int deep(int n)
            {
                volatile char frame[1024];
                memset((char *)frame, n, sizeof frame);
                return n ? deep(n - 1) + frame[n % 1024] - frame[0] : 42;
            }
            int main(void) { return deep(6 * 1024); }
            """;
        Assert.Equal(0, Compile(library, Source, ["--executable", .. options]));
        Assert.Equal(42, Run().ExitCode);
    }

    /// <summary>
    /// A program that recurses until its own stack of 8 MiB is nearly full does so here too, though a frame of .NET's is
    /// larger than one of a C compiler's (48 bytes natively).
    /// </summary>
    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Musl, "--hosted", "Tool")]
    [InlineData(Library.Musl, "--address-model", "isolated")]
    [InlineData(Library.Wasi)]
    public void RecursesAsDeepAsNatively(Library library, params string[] options)
    {
        const string Source =
            """
            __attribute__((noinline)) int sum(int rest, const int *above)
            {
                int here[4] = { rest, above[0], above[1], above[2] };
                return rest == 0 ? here[1] : (sum(rest - 1, here) + here[rest & 3]) & 0xffff;
            }
            int main(void) { return sum(150000, (int[]) { 1, 2, 3, 4 }) % 100; }
            """;
        Assert.Equal(0, Compile(library, Source, ["--executable", .. options]));
        Assert.Equal(33, Run().ExitCode);
    }

    /// <summary>The same in a thread that asks for as much, which a program does that recurses in one.</summary>
    [Fact]
    public void RecursesAsDeepInAThread()
    {
        const string Source =
            """
            #include <pthread.h>
            __attribute__((noinline)) int sum(int rest, const int *above)
            {
                int here[4] = { rest, above[0], above[1], above[2] };
                return rest == 0 ? here[1] : (sum(rest - 1, here) + here[rest & 3]) & 0xffff;
            }
            static void *recurse(void *result)
            {
                *(int *)result = sum(150000, (int[]) { 1, 2, 3, 4 }) % 100;
                return 0;
            }
            int main(void)
            {
                pthread_attr_t attributes;
                pthread_t thread;
                int result = 0;
                pthread_attr_init(&attributes);
                if (pthread_attr_setstacksize(&attributes, 8 << 20)) return 1;
                if (pthread_create(&thread, &attributes, recurse, &result)) return 2;
                pthread_join(thread, 0);
                return result;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal(33, Run().ExitCode);
    }

    /// <summary>
    /// A program that asks how much stack it may use (PostgreSQL's <c>max_stack_depth</c>) is told how much there is where
    /// its variables are: the thread's own with addresses of the host, and what Linux gives a process in its own memory.
    /// </summary>
    [Theory]
    [InlineData(32)]
    [InlineData(1, "--address-model", "isolated")]
    public void SaysHowDeepTheStackIs(int eights, params string[] options)
    {
        const string Source =
            """
            #include <sys/resource.h>
            int main(void)
            {
                struct rlimit limit;
                return getrlimit(RLIMIT_STACK, &limit) ? 1 : limit.rlim_max != RLIM_INFINITY ? 2 : (limit.rlim_cur + (4 << 20)) / (8 << 20);
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, ["--executable", .. options]));
        Assert.Equal(eights, Run().ExitCode);
    }

    /// <summary>Starts a thread that asks for 8 MiB and waits, and tells how many MiB it has, or 0 if it is refused.</summary>
    private const string ThreadOfEightMegabytes =
        """
        #include <pthread.h>
        #include <semaphore.h>
        #include <stdio.h>
        #include <sys/mman.h>
        #include <sys/resource.h>
        #include <unistd.h>
        static sem_t told;
        static int size;
        static void *tell(void *unused)
        {
            struct rlimit limit;
            size = getrlimit(RLIMIT_STACK, &limit) ? 0 : limit.rlim_cur >> 20;
            sem_post(&told);
            for (;;) pause();
        }
        static int start(void)
        {
            pthread_attr_t attributes;
            pthread_t thread;
            sem_init(&told, 0, 0);
            pthread_attr_init(&attributes);
            pthread_attr_setstacksize(&attributes, 8 << 20);
            if (pthread_create(&thread, &attributes, tell, 0)) return 0;
            sem_wait(&told);
            return size;
        }

        """;

    /// <summary>
    /// A larger stack takes no memory but addresses. Where a process may have only so many of them, a thread has the stack
    /// that it asks for: with larger ones there would be fewer threads, and none left for .NET itself, which ends the process.
    /// </summary>
    [Fact]
    public void HasAsManyThreadsWhereAddressesAreLimited()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The limit is that of Linux.");
        const string Source =
            """
            int main(void)
            {
                int threads = 0;
                for (int size; threads < 200 && (size = start()) >= 7 && size < 100;) threads++;
                printf("%d", threads);
                return 3;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, ThreadOfEightMegabytes + Source, "--executable"));

        // (.NET's heap takes most of the addresses unless it is told not to)
        const string Limited = "ulimit -v 16777216 && DOTNET_GCHeapHardLimit=0x10000000 exec \"$0\" \"$1\"";
        Assert.Equal((3, "200", ""), RunCommand("/bin/sh", "", "-c", Limited, Dotnet, At("program.dll")));
    }

    /// <summary>
    /// A thread that is refused with the larger stack has what it asks for. The limit comes here when the first thread is
    /// there already, since threads have no larger stacks where there is one from the start.
    /// </summary>
    [Fact]
    public void HasThreadsWhereLargerStacksAreRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The limit is that of Linux.");
        const string Source =
            """
            int main(void)
            {
                // (what is kept is given back if no thread can be made at all, since what is left may be less than 8 MiB)
                void *kept = mmap(0, 64 << 20, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
                if (start() < 200) return 1;
                puts("ready");
                fflush(stdout);
                getchar();
                for (int i = 0; i < 1000; i++) {
                    int size = start();
                    if (size == 0) {
                        if (!kept || munmap(kept, 64 << 20)) return 2;
                        kept = 0;
                    } else if (size < 200) {
                        return size >= 7 && size < 100 ? 3 : 4;
                    }
                }
                return 5;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, ThreadOfEightMegabytes + Source, "--executable"));
        using var process = Process.Start(new ProcessStartInfo(Dotnet, [At("program.dll")]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        Assert.Equal("ready", process.StandardOutput.ReadLine());
        string used = File.ReadLines($"/proc/{process.Id}/status").First(line => line.StartsWith("VmSize:", StringComparison.Ordinal));
        long limit = (long.Parse(used.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries)[^2], CultureInfo.InvariantCulture) << 10) + (2L << 30);
        Assert.Equal(0, SetLimit(process.Id, LimitOfAddresses, [limit, limit], 0));
        process.StandardInput.WriteLine();
        process.WaitForExit();
        Assert.Equal(3, process.ExitCode);
    }

    private const int LimitOfAddresses = 9;

    [LibraryImport("libc", EntryPoint = "prlimit")]
    private static partial int SetLimit(int process, int resource, ReadOnlySpan<long> limit, nint previous);

    [Fact]
    public void EndsAsAProgramThatAborts()
    {
        Assert.Equal(0, Compile(Library.Musl, "#include <stdlib.h>\nint main(void) { abort(); }", "--executable"));
        Assert.Equal(134, Run().ExitCode);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void KnowsWhetherItsInputHasSomething(string model)
    {
        const string Source =
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <poll.h>
            #include <stdio.h>
            #include <sys/select.h>
            #include <sys/uio.h>
            #include <unistd.h>
            static char c;
            static int has(int milliseconds)
            {
                struct pollfd p = { 0, POLLIN, 0 };
                return poll(&p, 1, milliseconds) == 1 && (p.revents & (POLLIN | POLLHUP));
            }
            static void say(const char *what) { puts(what); fflush(stdout); }
            int main(void)
            {
                /* A program that looks for a key now and then, as ffmpeg does, does not stop for that */
                fd_set set;
                struct timeval none = { 0, 0 };
                FD_ZERO(&set);
                FD_SET(0, &set);
                if (has(0) || has(30) || select(1, &set, 0, 0, &none)) return 1;
                if (fcntl(0, F_SETFL, O_NONBLOCK) || read(0, &c, 1) != -1 || errno != EAGAIN || fcntl(0, F_SETFL, 0)) return 2;
                say("type");
                if (!has(-1) || read(0, &c, 1) != 1 || c != 'a' || !has(0) || read(0, &c, 1) != 1 || c != 'b' || has(0)) return 3;
                /* What has come is given at once, also where there is room for more */
                char many[3];
                struct iovec two[2] = { { many, 2 }, { many + 2, 1 } };
                say("again");
                if (readv(0, two, 2) != 2 || many[0] != 'a' || many[1] != 'b') return 4;
                say("again");
                if (!has(-1) || fcntl(0, F_SETFL, O_NONBLOCK) || readv(0, two, 2) != 2 || readv(0, two, 2) != -1 || errno != EAGAIN) return 5;
                say("close");
                return !has(-1) || read(0, &c, 1) != 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable", "--address-model", model));
        using var process = Process.Start(new ProcessStartInfo(Dotnet, [At("program.dll")]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            // (it has ended where it says nothing, or waits for what nobody gives it)
            string? Said() => process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Assert.Equal("type", Said());
            foreach (string next in (string[])["again", "again", "close"])
            {
                process.StandardInput.Write("ab");
                process.StandardInput.Flush();
                Assert.Equal(next, Said());
            }

            process.StandardInput.Close();
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)), "The program is not told that its input is closed.");
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            process.Kill();
        }
    }

    /// <summary>Starts <c>program.dll</c>, reads the beginning of what it writes, and closes the pipe.</summary>
    private (int ExitCode, string Error) RunAndStopReading()
    {
        using var process = Process.Start(new ProcessStartInfo(Dotnet, [At("program.dll")]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            Assert.Equal("line", process.StandardOutput.ReadLine());
            process.StandardOutput.Close();
            var error = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)), "The program goes on with nobody to read what it writes.");
            return (process.ExitCode, error.Result);
        }
        finally
        {
            process.Kill();
        }
    }

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Musl, "--hosted", "Tool")]
    [InlineData(Library.Musl, "--address-model", "isolated")]
    [InlineData(Library.Wasi)]
    public void EndsWhenNobodyReadsWhatItWrites(Library library, params string[] options)
    {
        Assert.Equal(0, Compile(library, "#include <stdio.h>\nint main(void) { for (;;) puts(\"line\"); }", ["--executable", .. options]));
        Assert.Equal((141, ""), RunAndStopReading());
    }

    [Fact]
    public void IsToldOfAClosedPipeWhereItIgnoresTheSignal()
    {
        const string Source =
            """
            #include <errno.h>
            #include <signal.h>
            #include <stdio.h>
            int main(void)
            {
                signal(SIGPIPE, SIG_IGN);
                while (puts("line") >= 0) { }
                fprintf(stderr, "%d", errno == EPIPE);
                return 3;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal((3, "1"), RunAndStopReading());
    }

    /// <summary>Starts <c>program.dll</c> with an input that nothing comes from, and that is not closed.</summary>
    private (int ExitCode, string Output) RunWithoutAWord()
    {
        using var process = Process.Start(new ProcessStartInfo(Dotnet, [At("program.dll")]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(30)), "The program does not end by itself.");
            return (process.ExitCode, output.Result);
        }
        finally
        {
            process.Kill();
        }
    }

    /// <summary>A signal ends a wait for the standard input, and one that the program does nothing about ends it also while it computes.</summary>
    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void IsInterruptedAsItReadsAndComputes(string model)
    {
        const string Source =
            """
            #include <errno.h>
            #include <poll.h>
            #include <signal.h>
            #include <stdio.h>
            #include <sys/time.h>
            #include <unistd.h>
            static volatile int handled;
            static void handler(int signal) { handled++; }
            static void after(int milliseconds) { setitimer(ITIMER_REAL, &(struct itimerval) { { 0, 0 }, { 0, milliseconds * 1000 } }, 0); }
            int main(void)
            {
                char byte;
                struct sigaction action = { .sa_handler = handler };
                struct pollfd entry = { 0, POLLIN, 0 };
                sigaction(SIGALRM, &action, 0);
                after(50);
                long result = read(0, &byte, 1);
                printf("%ld %d %d\n", result, errno == EINTR, handled);
                after(50);
                result = poll(&entry, 1, -1);
                printf("%ld %d %d\n", result, errno == EINTR, handled);
                fflush(stdout);
                signal(SIGALRM, SIG_DFL);
                after(50);
                for (volatile unsigned long i = 0;; i++) { }
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable", "--address-model", model));
        Assert.Equal((128 + 14, "-1 1 1\n-1 1 2\n"), RunWithoutAWord());
    }

    [Fact]
    public void EndsWithASocketOfItsOwnUnlessItAsksForNoSignal()
    {
        const string Source =
            """
            #include <errno.h>
            #include <stdio.h>
            #include <sys/socket.h>
            #include <unistd.h>
            int main(void)
            {
                int ends[2];
                socketpair(AF_UNIX, SOCK_STREAM, 0, ends);
                close(ends[1]);
                fprintf(stderr, "%d %d", (int)send(ends[0], "a", 1, MSG_NOSIGNAL), errno == EPIPE);
                send(ends[0], "a", 1, 0);
                return 3;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal((141, "", "-1 1"), Run());
    }

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Wasi)]
    public void HasTheBytesOfItsArguments(Library library)
    {
        // (a file's name may be any bytes on Linux, and a shell passes them on)
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The arguments of Windows are text.");
        const string Source =
            """
            #include <stdio.h>
            int main(int argc, char **argv)
            {
                for (int i = 1; i < argc; i++, putchar(';'))
                    for (unsigned char *c = (unsigned char *)argv[i]; *c; c++) printf("%02x", *c);
                return 0;
            }
            """;
        Assert.Equal(0, Compile(library, Source, "--executable"));
        Assert.Equal((0, "61ff62;e3818280;;ed;", ""), RunCommand("/bin/sh", "", "-c",
            $"""exec {Dotnet} {At("program.dll")} "$(printf 'a\377b')" "$(printf 'あ\200')" '' "$(printf '\355')" """));

        // (half of a pair of UTF-16, and more than there are characters: the runtime and its library count differently what
        // they take for one that is none)
        Assert.Equal((0, "ff;edb280;c3a9;f4908080efbfbd;", ""), RunCommand("/bin/sh", "", "-c",
            $"""exec {Dotnet} {At("program.dll")} "$(printf '\377')" "$(printf '\355\262\200')" é "$(printf '\364\220\200\200\357\277\275')" """));
    }

    /// <summary>A program whose exit code has a bit for each of its standard streams that is closed to it.</summary>
    private const string ClosedStreams =
        """
        #include <errno.h>
        #include <unistd.h>
        int main(void)
        {
            char c;
            int closed = read(0, &c, 1) < 0 && errno == EBADF;
            closed |= (write(1, "out", 3) < 0 && errno == EBADF) << 1;
            return closed | (write(2, "error", 5) < 0 && errno == EBADF) << 2;
        }
        """;

    private void CheckClosedStreams(string command)
    {
        foreach (var (streams, expected) in new (string, (int, string, string))[]
        {
            ("", (0, "out", "error")), ("<&-", (1, "out", "error")), (">&-", (2, "", "error")), ("2>&-", (4, "out", "")),
            ("<&- >&-", (3, "", "error")), (">&- 2>&-", (6, "", "")), ("<&- >&- 2>&-", (7, "", "")),

            // (open for the other direction only)
            ("0>/dev/null", (1, "out", "error")), ("1</dev/null", (2, "", "error")), ("2</dev/null", (4, "out", "")),
        })
        {
            Assert.Equal((streams, expected), (streams, RunCommand("/bin/sh", "", "-c", $"exec {command} {streams}")));
        }
    }

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Wasi)]
    public void KnowsWhichOfItsStreamsAreClosed(Library library)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no numbers that are taken again.");
        Assert.Equal(0, Compile(library, ClosedStreams, "--executable"));
        CheckClosedStreams($"{Dotnet} {At("program.dll")}");
    }

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Wasi)]
    public void OpensItsFilesAtTheNumbersOfClosedStreams(Library library)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no numbers that are taken again.");
        Assert.Equal(0, Compile(
            library,
            """
            #include <fcntl.h>
            #include <stdio.h>
            #include <unistd.h>
            int main(void)
            {
                int first = open("first.txt", O_CREAT | O_RDWR, 0600), second = open("second.txt", O_CREAT | O_RDWR, 0600);
                printf("%d %d", first, second);
                return write(2, "error", 5) != 5;
            }
            """,
            "--executable"));

        Assert.Equal((0, "0 2", ""), RunCommand("/bin/sh", "", "-c", $"exec {Dotnet} program.dll <&- 2>&-"));
        Assert.Equal("error", File.ReadAllText(At("second.txt")));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void SharesItsPlacesInFilesWithTheProcessesBesideIt(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no shell that starts several with one file.");
        Assert.Equal(0, Compile(
            Library.Musl,
            """
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>
            int main(void)
            {
                struct stat in, out;
                char text[8];
                if (fstat(0, &in) || !S_ISREG(in.st_mode) || in.st_size != 14 || fstat(1, &out) || !S_ISREG(out.st_mode)) return 1;

                /* What it has read too much it leaves to the next, as a shell does with its script */
                if (read(0, text, 8) != 8 || memcmp(text, "one\ntwo\n", 8) || lseek(0, -4, SEEK_CUR) != 4) return 2;
                if (lseek(1, 0, SEEK_CUR) != 7 || write(1, "program\n", 8) != 8 || lseek(1, 0, SEEK_END) != 15) return 3;
                return fstat(2, &out) || !S_ISCHR(out.st_mode) ? 4 : 0;
            }
            """,
            "--executable", "--address-model", model));

        File.WriteAllText(At("in"), "one\ntwo\nthree\n");
        Assert.Equal((0, "", ""), RunCommand("/bin/sh", "", "-c", $"{{ echo before; {Dotnet} program.dll 2>/dev/null && cat; }} <in >out"));
        Assert.Equal("before\nprogram\ntwo\nthree\n", File.ReadAllText(At("out")));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void FindsWhatIsInADirectoryThatIsItsInput(string model)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no shell that gives a program a directory for its input.");
        Assert.Equal(0, Compile(
            Library.Musl,
            """
            #include <fcntl.h>
            #include <stdlib.h>
            #include <string.h>
            #include <unistd.h>
            int main(void)
            {
                static char path[4096];
                if (access("/dev/stdin/inner", F_OK) || !realpath("/dev/stdin", path) || strcmp(strrchr(path, '/'), "/folder")) return 1;

                /* The directory is not to be the one that the number is of from here on, which is itself */
                int folder = open("/dev/stdin", O_RDONLY | O_DIRECTORY);
                if (folder < 0 || dup2(folder, 0) || faccessat(0, "inner", F_OK, 0) || access("/dev/stdin/inner", F_OK)) return 2;
                return close(folder) || faccessat(0, "inner", F_OK, 0) || !access("/dev/stdin/outer", F_OK) ? 3 : 0;
            }
            """,
            "--executable", "--address-model", model));

        Directory.CreateDirectory(At("folder/inner"));
        Assert.Equal((0, "", ""), RunCommand("/bin/sh", "", "-c", $"exec {Dotnet} program.dll <folder"));
    }

    [Fact]
    public void IsOfTheUserAndHasTheNumberOfTheProcess()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no numbers of users.");
        const string Source =
            """
            #define _GNU_SOURCE
            #include <stdio.h>
            #include <sys/auxv.h>
            #include <sys/stat.h>
            #include <unistd.h>
            int main(int argc, char **argv)
            {
                struct stat file;
                gid_t groups[1024];
                int count = getgroups(1024, groups);
                stat(argv[1], &file);
                printf("%u %u %u %u;", geteuid(), getegid(), file.st_uid, file.st_gid);
                for (int i = 0; i < count; i++) printf("%u ", groups[i]);
                printf(";%d", getuid() == getauxval(AT_UID) && getgid() == getauxval(AT_GID) && getpid() > 1 && gettid() == getpid());
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));

        // A file of another user than this test's, if it is not root's
        string[] Told(string command, params string[] arguments) => RunCommand(command, "", arguments).Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string[] owner = OperatingSystem.IsMacOS() ? Told("stat", "-f", "%u %g", "/etc/passwd") : Told("stat", "-c", "%u %g", "/etc/passwd");
        string[] output = Run("", "/etc/passwd").Output.Split(';');
        Assert.Equal([.. Told("id", "-u"), .. Told("id", "-g"), .. owner], output[0].Split(' '));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(Told("id", "-G").Order(), output[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Union(Told("id", "-g")).Order());
        }

        Assert.Equal("1", output[2]);
    }

    /// <summary>
    /// Whoever starts a program waits for all that is loaded until it runs. OpenSSL takes longer than all else, and random bytes, of which every program
    /// has some from its start on, are to be had without it.
    /// </summary>
    [Fact]
    public void HasRandomBytesWithoutTheLibraryForCryptography()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux tells a process what it has loaded.");
        const string Source =
            """
            #include <stdio.h>
            #include <string.h>
            #include <sys/auxv.h>
            #include <unistd.h>

            int main(void)
            {
                static const unsigned char zeros[16];
                unsigned char asked[16] = { 0 };
                char line[4096];
                int libraries = 0, cryptography = 0;
                FILE *maps = fopen("/proc/self/maps", "r");
                while (maps && fgets(line, sizeof line, maps)) {
                    libraries += strstr(line, "System.Private.CoreLib") != 0;
                    cryptography += strstr(line, "Cryptography") != 0 || strstr(line, "libcrypto") != 0;
                }
                printf("%d %d %d", getentropy(asked, sizeof asked), memcmp(asked, zeros, 16) != 0, memcmp((void *)getauxval(AT_RANDOM), zeros, 16) != 0);
                printf(" %d %d", libraries > 0, cryptography);
                return 0;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal((0, "0 1 1 1 0", ""), RunCommand(Dotnet, "", At("program.dll")));
    }

    [Fact]
    public void GivesAFileToAnotherUserWhereItsOwnMay()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no numbers of users.");
        const string Source =
            """
            #include <errno.h>
            #include <fcntl.h>
            #include <sys/stat.h>
            #include <unistd.h>
            int main(int argc, char **argv)
            {
                struct stat file, link;
                int fd = open(argv[1], O_RDWR | O_CREAT, 0600);
                if (fd < 0 || symlink(argv[1], argv[2])) return 1;
                if (chown(argv[1], getuid(), -1) || fchown(fd, -1, getgid()) || stat(argv[1], &file) || file.st_uid != getuid()) return 2;

                // Who may is the system's to say: root, and nobody else
                int expected = geteuid() == 0 ? 0 : -1;
                if (fchown(fd, 1234, 1235) != expected || expected && errno != EPERM) return 3;
                if (lchown(argv[2], 1236, -1) != expected || expected && errno != EPERM) return 4;
                if (expected) return 0;
                if (stat(argv[2], &file) || file.st_uid != 1234 || file.st_gid != 1235 || lstat(argv[2], &link) || link.st_uid != 1236) return 5;
                return chown(argv[2], 1237, -1) || stat(argv[1], &file) || file.st_uid != 1237 || file.st_gid != 1235;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        Assert.Equal((0, "", ""), Run("", Path.Combine(_directory, "file"), Path.Combine(_directory, "link")));
    }

    /// <summary>Hosts of one's own, which begin with Rilica's.</summary>
    private const string Hosts =
        """
        using System.IO;
        using Rilica.LinuxSyscalls;
        using Rilica.Runtime;
        using Rilica.Wasi;
        namespace Own;
        public static unsafe class Host
        {
            private static readonly string s_files = Path.Combine(Path.GetDirectoryName(System.Environment.GetCommandLineArgs()[0])!, "files");

            private static void Change(LinuxSyscallHost host)
            {
                host.RootDirectory = s_files;
                host.Arguments[0] = "own";
                host.EnvironmentVariables["RILICA_TEST"] = "changed";
            }

            private static void Change(WasiHost host)
            {
                host.Preopen("/", s_files);
                host.Arguments[0] = "own";
                host.EnvironmentVariables["RILICA_TEST"] = "changed";
            }

            public static int Run(string[] arguments, delegate*<void*, void> start) =>
                Rilica.LinuxSyscalls.ProgramStart.Run(arguments, start, Change);

            public static int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start) =>
                Rilica.LinuxSyscalls.ProgramStart.Run(arguments, minimum, initialize, start, Change);

            public static int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start) =>
                Rilica.Wasi.ProgramStart.Run(arguments, minimum, initialize, start, Change);
        }
        """;

    [Theory]
    [InlineData(Library.Musl)]
    [InlineData(Library.Musl, "--address-model", "isolated")]
    [InlineData(Library.Wasi)]
    public void RunsWithAHostOfOnesOwn(Library library, params string[] options)
    {
        Directory.CreateDirectory(At("files"));
        File.WriteAllText(At("files/inside.txt"), "inside");
        File.WriteAllText(At("outside.txt"), "outside");
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Hosts, [.. new[] { typeof(Runtime.LinearMemory), typeof(LinuxSyscallHost), typeof(Wasi.WasiHost) }
            .Select(static type => File.ReadAllBytes(type.Assembly.Location))]));

        Assert.Equal(0, Compile(library, Surroundings, ["--main", "Own.Host,Own", "--reference", At("Own.dll"), .. options]));
        File.Delete(At("Own.dll"));
        Assert.Equal((7, "own;inside.txt;outside.txt;changed;typed;inside;none", "told"), Run("typed", "inside.txt", "outside.txt"));
        Assert.Equal("made", File.ReadAllText(At("files/made.txt")));
    }

    /// <summary>
    /// The threads of a program read each other's variables, and natively all of them are there until the process ends,
    /// which stops all threads at once. The host is one of one's own that takes its time once the program is over.
    /// </summary>
    [Theory]
    [InlineData("return", 7)]
    [InlineData("exit", 7)]
    [InlineData("exit of another", 7)]
    [InlineData("signal", 128 + 15)]
    [InlineData("signal to another", 128 + 15)]
    [InlineData("signal of a timer", 128 + 14)]
    public void LeavesWhatItsThreadsHaveUntilTheProcessEnds(string end, int exitCode)
    {
        const string Host =
            """
            using System.IO;
            using System.Threading;
            namespace Own;
            public static unsafe class Host
            {
                public static int Run(string[] arguments, delegate*<void*, void> start)
                {
                    int exitCode = Rilica.LinuxSyscalls.ProgramStart.Run(arguments, start);
                    Thread.Sleep(300);
                    File.WriteAllText("ended.txt", exitCode.ToString());
                    return exitCode;
                }
            }
            """;
        const string Source =
            """
            #include <pthread.h>
            #include <signal.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/time.h>
            #include <unistd.h>
            #define SIZE 5000
            static volatile int running, sum;
            struct data { volatile int items[SIZE]; };

            // (these make no system call, by which the host would hold them)
            static void *checks(void *argument)
            {
                struct data *data = argument;
                __atomic_fetch_add(&running, 1, __ATOMIC_SEQ_CST);
                for (;;) for (int i = 0; i < SIZE; i++) if (data->items[i] != i) __builtin_trap();
            }

            static void *reads(void *argument)
            {
                struct data *data = argument;
                __atomic_fetch_add(&running, 1, __ATOMIC_SEQ_CST);
                for (;;) for (int i = 0; i < SIZE; i += 100) sum += data->items[i];
            }

            static void have(struct data *data, void *(*use)(void *))
            {
                pthread_t thread;
                int before = running;
                for (int i = 0; i < SIZE; i++) data->items[i] = i;
                pthread_create(&thread, 0, use, data);
                while (running == before) { }
            }

            static void *worker(void *end)
            {
                struct data data;
                have(&data, checks);
                if (end) exit(7);
                running++;
                for (;;) usleep(100);
            }

            int main(int argc, char **argv)
            {
                struct data data;
                pthread_t thread;
                int ends = !strcmp(argv[1], "exit of another");
                pthread_create(&thread, 0, worker, ends ? argv : 0);
                if (ends) for (;;) pause();
                while (running < 2) { }

                // (what main had is no longer its own once it has returned, but there is still something)
                int returns = !strcmp(argv[1], "return");
                have(&data, returns ? reads : checks);
                if (returns) return 7;
                if (!strcmp(argv[1], "exit")) exit(7);
                if (!strcmp(argv[1], "signal")) kill(getpid(), SIGTERM);

                // (another thread takes it, and this one does nothing after it, as one that checks would see)
                if (!strcmp(argv[1], "signal to another")) {
                    sigset_t set;
                    sigemptyset(&set);
                    sigaddset(&set, SIGTERM);
                    pthread_sigmask(SIG_BLOCK, &set, 0);
                    kill(getpid(), SIGTERM);
                    data.items[0] = 1;
                }

                ualarm(1000, 0);
                for (;;) { }
            }
            """;
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Host, File.ReadAllBytes(typeof(LinuxSyscallHost).Assembly.Location)));
        Assert.Equal(0, Compile(Library.Musl, Source, "--main", "Own.Host,Own", "--reference", At("Own.dll")));
        Assert.Equal((exitCode, "", ""), Run("", end));
        Assert.Equal(exitCode.ToString(CultureInfo.InvariantCulture), File.ReadAllText(At("ended.txt")));
    }

    /// <summary>What goes wrong as a program ends, of which the last output is written then, is for the host to see.</summary>
    [Theory]
    [InlineData("exit(7);")]
    [InlineData("pthread_t thread; pthread_create(&thread, 0, ends, 0); for (;;) pause();")]
    [InlineData("alarm(1); for (;;) { }")]
    public void EndsWhereItsOutputCannotBeWritten(string end)
    {
        const string Host =
            """
            using System.IO;
            namespace Own;
            public static unsafe class Host
            {
                private sealed class Full : MemoryStream
                {
                    public override void Flush() => throw new IOException("There is no room.");
                }

                public static int Run(string[] arguments, delegate*<void*, void> start)
                {
                    try
                    {
                        return Rilica.LinuxSyscalls.ProgramStart.Run(arguments, start, static host => host.StandardOutput = new Full());
                    }
                    catch (IOException exception)
                    {
                        File.WriteAllText(Path.Combine(Path.GetDirectoryName(System.Environment.GetCommandLineArgs()[0])!, "error.txt"), exception.Message);
                        return 5;
                    }
                }
            }
            """;
        File.WriteAllBytes(At("Own.dll"), CSharp.CompileLibrary("Own", Host, File.ReadAllBytes(typeof(LinuxSyscallHost).Assembly.Location)));
        string source =
            $$"""
            #include <pthread.h>
            #include <stdlib.h>
            #include <unistd.h>
            static void *ends(void *argument) { exit(7); }
            int main(void)
            {
                write(1, "text", 4);
                {{end}}
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, source, "--main", "Own.Host,Own", "--reference", At("Own.dll")));
        Assert.Equal((5, ""), RunWithoutAWord());
        Assert.Equal("There is no room.", File.ReadAllText(At("error.txt")));
    }

    [Fact]
    public void TellsWhatCannotBeAnExecutable()
    {
        string[] inputs = Inputs(Library.Musl, "int main(void) { return 0; }");
        int CompileTo(string output, params string[] options) => Rilica(["compile", .. inputs, "-o", At(output), .. options]);

        // (`dotnet program` is a command of dotnet's)
        Assert.Equal(2, CompileTo("program", "--executable"));
        Assert.Equal(2, CompileTo("program.dll", "--main", "NoAssembly"));
        Assert.Equal(2, CompileTo("program.dll", "--main", "Own.Host,"));
        Assert.Equal(1, CompileTo("program.dll", "--main", "Own.Host,Own"));
        Assert.Equal(1, CompileTo("program.dll", "--executable", "--start", "Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls"));
        Assert.Equal(1, CompileTo("program.dll", "--executable", "--stack-size", "65536"));

        // (without the start of its C library)
        inputs = [inputs[0], inputs[2]];
        Assert.Equal(1, CompileTo("program.dll", "--executable"));
        Assert.Equal(["program.o"], Directory.GetFiles(_directory).Select(Path.GetFileName));
    }
}
