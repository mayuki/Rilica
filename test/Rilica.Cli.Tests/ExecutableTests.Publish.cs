using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

// What the .NET SDK makes of such a program for one system (eng/executable), and starts without `dotnet`
public sealed partial class ExecutableTests
{
    private const string SingleFile = "-p:PublishSingleFile=true", AheadOfTime = "-p:PublishAot=true";

    private static readonly Lazy<string> s_project = new(static () =>
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Rilica.slnx")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("The tests do not run in the repository");
        }

        return Path.Combine(directory.FullName, "eng", "executable", "Executable.csproj");
    });

    private static string NameOf(string program) => OperatingSystem.IsWindows() ? program + ".exe" : program;

    /// <summary>Has the SDK publish an assembly into <c>out</c>. All that it writes besides is in the directory of the test.</summary>
    private (int ExitCode, string Output, string Error) Publish(string? assembly, params string[] options)
    {
        string[] arguments =
        [
            "publish", s_project.Value, "-c", "Release", "--artifacts-path", At("artifacts"), "-o", At("out"), "-nodeReuse:false", "-v", "quiet",
            .. assembly is null ? [] : new[] { $"-p:RilicaAssembly={assembly}" }, .. options,
        ];
        return Start(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", "", arguments);
    }

    private void PublishProgram(params string[] options)
    {
        // (from where the command is given, which is this directory)
        var (exitCode, output, error) = Publish("program.dll", options);
        Assert.True(exitCode == 0, output + error);

        // (a warning would be of what is left out of the program or cannot be compiled ahead)
        Assert.DoesNotContain("warning", output);
    }

    /// <summary>Starts a program and waits for its end. Without an input (null) its standard input stays open, and has nothing in it.</summary>
    private (int ExitCode, string Output, string Error) Start(string command, string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo(command, arguments)
        {
            WorkingDirectory = _directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };

        // (a process that stays for the next build would keep the test waiting for the end of its output)
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["RILICA_TEST"] = "of the process";
        if (OperatingSystem.IsWindows())
        {
            // (the script of Visual Studio that Native AOT finds the linker by calls vswhere.exe by its name alone)
            start.Environment["PATH"] += Path.PathSeparator
                + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer");
        }

        using var process = Process.Start(start)!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }

        process.WaitForExit();
        return (process.ExitCode, output.Result, error.Result);
    }

    [Theory]
    [InlineData(Library.Musl, "program program.dll program.runtimeconfig.json")]
    [InlineData(Library.Musl, "program", SingleFile)]
    [InlineData(Library.Musl, "program", AheadOfTime)]
    [InlineData(Library.Wasi, "program", AheadOfTime)]
    public void IsPublishedAsAFileThatTheSystemStarts(Library library, string files, params string[] options)
    {
        File.WriteAllText(At("a file.txt"), "read");
        Assert.Equal(0, Compile(library, Surroundings, "--executable"));
        PublishProgram(options);

        // (what a debugger reads is beside a program that is compiled ahead)
        string[] symbols = [".dbg", ".dSYM", ".pdb"];
        Assert.Equal(
            files.Split(' ').Select(static name => name == "program" ? NameOf(name) : name).Order(StringComparer.Ordinal),
            Directory.GetFileSystemEntries(At("out")).Select(static path => Path.GetFileName(path)).Where(name => !symbols.Contains(Path.GetExtension(name))).Order(StringComparer.Ordinal));

        var (exitCode, output, error) = Start(At("out/" + NameOf("program")), "typed", "a file.txt", "ない");
        Assert.Equal((7, "told"), (exitCode, error));
        Assert.EndsWith(";a file.txt;ない;of the process;typed;read;none", output);
        Assert.Equal("made", File.ReadAllText(At("made.txt")));

        if (options.Contains(AheadOfTime))
        {
            // (what .NET's compiler is told, where the system that is compiled for is the one that the SDK finds)
            string told = File.ReadAllText(Directory.EnumerateFiles(At("artifacts"), "*.ilc.rsp", SearchOption.AllDirectories).Single());
            Assert.Equal(RuntimeInformation.ProcessArchitecture == Architecture.X64, told.Contains("--instruction-set:x86-64-v2"));
        }
    }

    /// <summary>
    /// .NET 10's compiler takes every x64 processor where nothing is said, and a vector's elements are then permuted by a call of a
    /// loop. So the processors that .NET 11 asks for are named, unless the one who publishes names others.
    /// </summary>
    [Theory]
    [InlineData("linux-x64", "x86-64-v2")]
    [InlineData("win-x64", "x86-64-v2")]
    [InlineData("osx-arm64", "")]
    [InlineData("linux-x64", "x86-64-v3,aes", "-p:IlcInstructionSet=x86-64-v3%2caes")]
    [InlineData("linux-arm64", "armv8.2-a", "-p:IlcInstructionSet=armv8.2-a")]
    public void IsCompiledAheadForTheProcessorsOfDotNet11(string system, string instructions, params string[] options)
    {
        var (exitCode, output, error) = Start(
            Dotnet, "", ["msbuild", s_project.Value, "-getProperty:IlcInstructionSet", "-p:PublishAot=true", $"-p:RuntimeIdentifier={system}", .. options]);
        Assert.True(exitCode == 0, output + error);
        Assert.Equal(instructions, output.Trim());
    }

    /// <summary>.NET's host looks into the current directory to find out whether it is the command `dotnet`, if the runtime is beside it.</summary>
    [Fact]
    public void StartsWithItsRuntimeInTheDirectoryWhereItIs()
    {
        Assert.Equal(0, Compile(Library.Musl, "#include <stdio.h>\nint main(int argc, char **argv) { puts(argv[argc - 1]); return argc; }", "--executable"));
        PublishProgram("--self-contained");
        var start = new ProcessStartInfo(At("out/" + NameOf("program")), "said") { WorkingDirectory = At("out"), RedirectStandardOutput = true };
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal((2, "said\n"), (process.ExitCode, output));
    }

    /// <summary>Exceptions of C++: what is made ahead of a function that catches, and of the one that nothing does.</summary>
    [Theory]
    [InlineData]
    [InlineData(AheadOfTime)]
    public void CatchesWhatIsThrown(params string[] options)
    {
        Assert.SkipWhen(MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");
        const string Source =
            """
            #include <pthread.h>
            #include <stdio.h>
            #include <stdlib.h>
            namespace std { [[noreturn]] void terminate() noexcept { try { throw; } catch (int e) { exit(e); } catch (...) { exit(1); } } }
            struct Counted { int *count; ~Counted() { ++*count; } };
            __attribute__((noinline)) int deep(int depth, int *count) {
              Counted counted{count};
              try { if (!depth) throw 7L; return deep(depth - 1, count) + 1; } catch (int e) { return e; }
            }
            int main() {
              int count = 0;
              try { deep(100, &count); } catch (long e) { printf("%ld %d", e, count); fflush(stdout); }
              pthread_t thread;
              pthread_create(&thread, 0, [](void *) -> void * { throw 9; }, 0);
              pthread_join(thread, 0);
              return 2;
            }
            """;
        File.WriteAllBytes(At("throws.o"), MuslSysroot.CompileToBitcode(Source, "program.cc", ExceptionRuntime.ClangOptions));
        File.WriteAllBytes(At("runtime.o"), MuslSysroot.CompileToBitcode(ExceptionRuntime.Source, "runtime.c"));
        Assert.Equal(0, Rilica(
            "compile", At("throws.o"), At("runtime.o"), MuslSysroot.PathOf("crt1.o"), MuslSysroot.PathOf("libc.a"), "-o", At("program.dll"), "--executable"));
        string program = Dotnet;
        if (options.Length > 0)
        {
            PublishProgram(options);
            program = At("out/" + NameOf("program"));
        }

        Assert.Equal((9, "7 101", ""), Start(program, null, options.Length > 0 ? [] : [At("program.dll")]));
    }

    /// <summary>Threads of a process: any of them ends it, also while the first one waits for what nobody types.</summary>
    [Theory]
    [InlineData]
    [InlineData(AheadOfTime)]
    public void AThreadOfItsOwnEndsTheProcess(params string[] options)
    {
        const string Source =
            """
            #define _GNU_SOURCE
            #include <pthread.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <unistd.h>
            static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
            static _Thread_local long own = 1;
            static long sum;
            static void *add(void *number)
            {
                for (int i = 0; i < 1000; i++) own += (long)number;
                pthread_mutex_lock(&lock);
                sum += own;
                pthread_mutex_unlock(&lock);
                return number;
            }
            static void end(void *unused)
            {
                usleep(100000);
                printf("%ld %d", sum, getpid() == gettid());
                exit(9);
            }
            int main(void)
            {
                pthread_t threads[4];
                for (long i = 0; i < 4; i++) if (pthread_create(&threads[i], NULL, add, (void *)i)) return 1;
                for (long i = 0; i < 4; i++) if (pthread_join(threads[i], NULL)) return 2;
                if (pthread_create(threads, NULL, (void *(*)(void *))end, NULL)) return 3;

                // (with getchar musl's exit would wait for the end of it, since the thread that reads has the file's lock)
                char typed;
                read(0, &typed, 1);
                return 4;
            }
            """;
        Assert.Equal(0, Compile(Library.Musl, Source, "--executable"));
        string program = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        if (options.Length > 0)
        {
            PublishProgram(options);
            program = At("out/" + NameOf("program"));
        }

        Assert.Equal((9, "6004 0", ""), Start(program, null, options.Length > 0 ? [] : [At("program.dll")]));
    }

    [Theory]
    [InlineData]
    [InlineData(AheadOfTime)]
    public void KnowsTheNameThatItIsStartedBy(params string[] options)
    {
        // (a program that is many commands finds by it which one is meant)
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "There .NET tells the name of a program that is not compiled ahead from version 11 on, and a link needs a right.");
        Assert.Equal(0, Compile(Library.Musl, Surroundings, "--executable"));
        PublishProgram(options);
        File.CreateSymbolicLink(At("command"), At("out/program"));
        Assert.StartsWith(At("command") + ";of the process", Start(At("command"), "typed").Output);
    }

    [Fact]
    public void KnowsWhichOfItsStreamsAreClosedWhenCompiledAhead()
    {
        // (the runtime has other files open then than with `dotnet`, and other numbers are free)
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no numbers that are taken again.");
        Assert.Equal(0, Compile(Library.Musl, ClosedStreams, "--executable"));
        PublishProgram(AheadOfTime);
        CheckClosedStreams(At("out/program"));
    }

    [Fact]
    public void IsPublishedWithWhatTheRuntimeReadsForIt()
    {
        Assert.Equal(0, Compile(Library.Musl, "int main(void) { return 0; }", "--executable"));
        PublishProgram();
        static JsonObject Options(string path) => JsonNode.Parse(File.ReadAllText(path))!["runtimeOptions"]!.AsObject();
        var (own, published) = (Options(At("program.runtimeconfig.json")), Options(At("out/program.runtimeconfig.json")));

        // (the SDK says more of the properties than that)
        const string Properties = "configProperties";
        foreach (var option in own[Properties]!.AsObject())
        {
            Assert.Equal((option.Key, option.Value!.ToJsonString()), (option.Key, published[Properties]![option.Key]?.ToJsonString()));
        }

        own.Remove(Properties);
        published.Remove(Properties);
        Assert.True(JsonNode.DeepEquals(own, published), published.ToJsonString());
    }

    [Fact]
    public void IsPublishedAsTheProgramThatIsGiven()
    {
        // Two programs of one name, the second of which is older than what was made of the first
        Assert.Equal(0, Compile(Library.Musl, "int main(void) { return 1; }", "--executable"));
        Directory.CreateDirectory(At("other"));
        File.Move(At("program.dll"), At("other/program.dll"));
        File.SetLastWriteTimeUtc(At("other/program.dll"), DateTime.UtcNow.AddDays(-1));
        Assert.Equal(0, Compile(Library.Musl, "int main(void) { return 2; }", "--executable"));
        PublishProgram();
        Assert.Equal(2, Start(At("out/" + NameOf("program")), "").ExitCode);

        Assert.Equal(0, Publish(At("other/program.dll")).ExitCode);
        Assert.Equal(1, Start(At("out/" + NameOf("program")), "").ExitCode);
    }

    [Theory]
    [InlineData]
    [InlineData(SingleFile)]
    public void KeepsTheLinesOfTheSource(params string[] options)
    {
        const string Source =
            """
            __attribute__((noinline)) static int read_at(volatile int *at) {
                return *at;
            }
            int main(int argc, char **argv) { return read_at((int *)(long)(argc - 1)); }
            """;
        Assert.SkipWhen(TestSupport.MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");
        File.WriteAllBytes(At("program.o"), TestSupport.MuslSysroot.CompileToBitcode(Source, "program.c", "-g"));
        Assert.Equal(0, Rilica("compile", At("program.o"), TestSupport.MuslSysroot.PathOf("crt1.o"), TestSupport.MuslSysroot.PathOf("libc.a"),
            "-o", At("program.dll"), "--executable", "--debug", "portable"));
        PublishProgram(options);
        Assert.Contains("program.c:line 2", Start(At("out/" + NameOf("program")), "").Error);
    }

    /// <summary>A program has its host in it compressed, unless that is linked into it: what is made ahead takes it out of there.</summary>
    [Theory]
    [InlineData(false, AheadOfTime)]
    [InlineData(false, SingleFile, "-p:PublishTrimmed=true", "-p:PublishReadyToRun=true")]
    [InlineData(false, "-p:PublishReadyToRun=true", "--self-contained=false", "--use-current-runtime")]
    [InlineData(true, AheadOfTime)]
    [InlineData(true, "-p:PublishReadyToRun=true", "--self-contained=false", "--use-current-runtime")]
    public void IsPublishedWithTheHostThatItHas(bool isLinked, params string[] options)
    {
        File.WriteAllText(At("a file.txt"), "read");
        Assert.Equal(0, Compile(Library.Musl, Surroundings, ["--executable", .. isLinked ? (string[])["--static-link"] : []]));
        PublishProgram(options);
        string program = At("out/" + NameOf("program"));
        var (exitCode, output, error) = Start(program, "typed", "a file.txt", "ない");
        Assert.Equal((7, "told"), (exitCode, error));
        Assert.EndsWith(";a file.txt;ない;of the process;typed;read;none", output);

        // (which has no use for the compressed one: a program that is not trimmed would start with that too, but it is not compiled ahead)
        Assert.Equal(-1, File.ReadAllBytes(program).AsSpan().IndexOf("Rilica.LinuxSyscalls.dll.br"u8));
        Assert.Equal(!isLinked && File.Exists(At("out/program.dll")), File.Exists(At("out/Rilica.LinuxSyscalls.dll")));
    }

    /// <summary>What applications of the program are to use beside it is not what it was compiled with, and is left alone.</summary>
    [Fact]
    public void IsNotPublishedWithAnotherHostBesideIt()
    {
        Assert.Equal(0, Compile(Library.Musl, "int main(void) { return 3; }", "--executable"));
        File.WriteAllText(At("Rilica.LinuxSyscalls.dll"), "no assembly");
        PublishProgram("-p:PublishReadyToRun=true", "--self-contained=false", "--use-current-runtime");
        Assert.Equal((3, "", ""), Start(At("out/" + NameOf("program")), ""));
    }

    [Fact]
    public void TellsWhatIsMissingToPublish()
    {
        var (exitCode, output, _) = Publish(null);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("-p:RilicaAssembly=", output);

        (exitCode, output, _) = Publish("none.dll");
        Assert.NotEqual(0, exitCode);
        Assert.Contains(At("none.dll"), output);
    }
}
