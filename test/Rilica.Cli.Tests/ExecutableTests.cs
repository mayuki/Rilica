using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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

    /// <summary>Starts <c>program.dll</c> in the directory of the test, which is its current one, and waits for its end.</summary>
    private (int ExitCode, string Output, string Error) Run(string input = "", params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = _directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(At("program.dll"));
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["RILICA_TEST"] = "of the process";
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

    [Theory]
    [InlineData("host")]
    [InlineData("isolated")]
    public void HasTheNetworkOfTheProcess(string model)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The host has sockets on Linux.");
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
    [InlineData(Library.Musl)]
    [InlineData(Library.Wasi)]
    public void IsOneAssemblyAndWhatTheRuntimeReadsForIt(Library library)
    {
        Assert.Equal(0, Compile(library, "int main(void) { return 0; }", "--executable"));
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

    [Fact]
    public void EndsAsAProgramThatAborts()
    {
        Assert.Equal(0, Compile(Library.Musl, "#include <stdlib.h>\nint main(void) { abort(); }", "--executable"));
        Assert.Equal(134, Run().ExitCode);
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
