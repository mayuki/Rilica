using System.Text;
using Rilica.Compiler;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// A C program compiled for Linux on AArch64 with its system calls bound to the host of <c>Rilica.LinuxSyscalls</c>,
/// and a host for it whose standard streams the test reads.
/// </summary>
internal sealed class LinuxProgram : IDisposable
{
    private static readonly ImportBinding s_binding = new(typeof(SyscallImports).Assembly.GetName().Name!, typeof(SyscallImports).FullName!);
    private static readonly ReferenceAssembly s_reference = ReferenceAssembly.Read(
        File.ReadAllBytes(typeof(SyscallImports).Assembly.Location), typeof(SyscallImports).Assembly.Location);

    /// <summary>Binds the system calls to the host, and has the compiler look whether the host has all that is imported.</summary>
    private static void Bind(CompilerOptions options)
    {
        options.ImportBindings["env"] = s_binding;
        options.References.Add(s_reference);
    }

    private readonly MemoryStream _output = new(), _error = new();

    private LinuxProgram(CompiledProgram program, WarningLog? log = null)
    {
        Program = program;
        Warnings = log?.Messages ?? [];
        program.Memory.Maximum = Math.Min(program.Memory.Capacity, 1L << 30);
        Host = new LinuxSyscallHost(program.Memory, program.Linked.MemoryEnd)
        {
            StandardInput = Stream.Null,
            StandardOutput = _output,
            StandardError = _error,
            Log = Logged.Add,
        };
        Host.Arguments.Add("program");
    }

    public CompiledProgram Program { get; }
    public LinuxSyscallHost Host { get; }

    /// <summary>What the compiler warned of.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>What the host said of system calls it does not have.</summary>
    public List<string> Logged { get; } = [];

    public string Output => Encoding.UTF8.GetString(_output.ToArray());
    public string Error => Encoding.UTF8.GetString(_error.ToArray());

    /// <summary>The system calls a program without a C library makes, by their numbers.</summary>
    private const string Declarations =
        """
        long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f);
        #define CALL(n, a, b, c, d, e) __rilica_syscall(n, (long)(a), (long)(b), (long)(c), (long)(d), (long)(e), 0)
        #define HERE -100
        static long length_of(const char *text) { long n = 0; while (text[n]) n++; return n; }
        static long open_at(const char *path, long flags) { return CALL(56, HERE, path, flags, 0644, 0); }
        static long close_it(long fd) { return CALL(57, fd, 0, 0, 0, 0); }
        static long read_from(long fd, void *buffer, long length) { return CALL(63, fd, buffer, length, 0, 0); }
        static long write_to(long fd, const char *text) { return CALL(64, fd, text, length_of(text), 0, 0); }
        static char *map(long length) { return (char *)CALL(222, 0, length, 3, 0x22, -1); }
        static long unmap(char *address, long length) { return CALL(215, address, length, 0, 0, 0); }

        """;

    /// <summary>A program that makes the system calls itself, with no C library: every function of it can be called.</summary>
    public static LinuxProgram BuildFreestanding(string source) => new(CompiledProgram.Build(Declarations + source, new CompiledProgram.Options
    {
        Triple = Clang.TripleAArch64,
        ClangOptions = ["-march=armv8-a+nosimd"],
        Compile = Bind,
    }));

    /// <summary>A program linked with musl, which <see cref="Run"/> starts.</summary>
    public static LinuxProgram BuildWithLibc(string source, params string[] clangOptions) => BuildWithLibc(source, "crt1.o", ["_start_c"], clangOptions);

    /// <summary>A program linked with musl that is compiled although it refers to what the host does not have.</summary>
    public static LinuxProgram BuildWithLibcUnchecked(string source, params string[] clangOptions) =>
        BuildWithLibc(source, "crt1.o", ["_start_c"], clangOptions, static options => options.ImportBindings["env"] = s_binding);

    /// <summary>A library without <c>main</c> linked with musl: <see cref="Initialize"/> starts it, and what it exports is called after that.</summary>
    public static LinuxProgram BuildLibrary(string source, params string[] exports) =>
        BuildWithLibc(source, "crt1-reactor.o", ["_initialize", .. exports], []);

    private static LinuxProgram BuildWithLibc(string source, string start, string[] exports, string[] clangOptions, Action<CompilerOptions>? compile = null)
    {
        Assert.SkipWhen(MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");
        var log = new WarningLog();
        var options = new CompiledProgram.Options
        {
            Link = options =>
            {
                options.ExportAllFunctions = false;
                options.Exports.AddRange(exports);
            },
            Compile = compile ?? Bind,
            Log = log,
        };
        options.Archives.Add(MuslSysroot.ReadLibrary());
        return new LinuxProgram(CompiledProgram.Build([MuslSysroot.Compile(source, clangOptions), MuslSysroot.ReadStart(start)], options), log);
    }

    /// <summary>Runs the program from its start to its end, and returns the code it ended with.</summary>
    public int Run() => Host.Run(start => Program.Call("_start_c", start));

    /// <summary>Starts a library.</summary>
    public void Initialize() => Host.Initialize(initialize => Program.Call("_initialize", initialize));

    /// <summary>The text at an address of the program's.</summary>
    public string StringAt(long address)
    {
        int length = 0;
        while (Program.Memory.GetSpan(address + length, 1)[0] != 0)
        {
            length++;
        }

        return Encoding.UTF8.GetString(Program.Memory.GetSpan(address, length));
    }

    /// <summary>Calls a function of a program without a C library, or of a library.</summary>
    public T Call<T>(string name, params object[] arguments)
    {
        using var scope = Host.Enter();
        return Program.Call<T>(name, arguments);
    }

    public void Dispose()
    {
        Host.Dispose();
        Program.Dispose();
    }
}
