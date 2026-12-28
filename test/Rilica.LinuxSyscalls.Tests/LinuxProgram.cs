using System.Runtime.InteropServices;
using System.Text;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Runtime;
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

    private static readonly ReferenceAssembly s_runtime = ReferenceAssembly.Read(
        File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), typeof(LinearMemory).Assembly.Location);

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
        Host = MakeHost(program);
        Host.StandardInput = Stream.Null;
        Host.StandardOutput = _output;
        Host.StandardError = _error;
        Host.Log = Logged.Add;
        Host.Arguments.Add("program");
    }

    /// <summary>A host for a program, whose standard streams are the process's.</summary>
    public static LinuxSyscallHost MakeHost(CompiledProgram program)
    {
        if (program.Linked.AddressModel == AddressModel.Host)
        {
            return new LinuxSyscallHost();
        }

        program.Memory.Maximum = Math.Min(program.Memory.Capacity, 1L << 30);
        return new LinuxSyscallHost(program.Memory, program.Linked.MemoryEnd);
    }

    /// <summary>An address that no program has anything at: one behind its own memory, or one near null, which all others are told from.</summary>
    public static long NoAddress(AddressModel model) => model == AddressModel.Host ? 8 : 1L << 40;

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
    public static LinuxProgram BuildFreestanding(string source, AddressModel model = AddressModel.Isolated) =>
        new(CompiledProgram.Build(Declarations + source, new CompiledProgram.Options
        {
            Triple = Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = Bind,
        }));

    /// <summary>A program linked with musl, which <see cref="Run"/> starts.</summary>
    public static LinuxProgram BuildWithLibc(string source, AddressModel model, params string[] clangOptions) =>
        BuildWithLibc(source, "crt1.o", ["_start_c"], clangOptions, model);

    /// <inheritdoc cref="BuildWithLibc(string, AddressModel, string[])"/>
    public static LinuxProgram BuildWithLibc(string source, params string[] clangOptions) => BuildWithLibc(source, AddressModel.Isolated, clangOptions);

    /// <summary>A program linked with musl whose system calls are counted on their way to the host (<see cref="CountedSyscallImports"/>).</summary>
    public static LinuxProgram BuildCounted(string source, AddressModel model) => BuildWithLibc(
        source, "crt1.o", ["_start_c"], [], model,
        options => options.ImportBindings["env"] = new ImportBinding(typeof(CountedSyscallImports).Assembly.GetName().Name!, typeof(CountedSyscallImports).FullName!));

    /// <summary>A program linked with musl that exports more than its start.</summary>
    public static LinuxProgram BuildWithLibc(string source, AddressModel model, string start, string[] exports) =>
        BuildWithLibc(source, start, exports, [], model);

    /// <summary>A library without <c>main</c> linked with musl: <see cref="Initialize"/> starts it, and what it exports is called after that.</summary>
    public static LinuxProgram BuildLibrary(string source, AddressModel model, params string[] exports) =>
        BuildWithLibc(source, "crt1-reactor.o", ["_initialize", .. exports], [], model);

    /// <summary>
    /// A library whose pointers are addresses of the host and that starts itself (<see cref="LibraryStart"/>): nothing
    /// was done with it but to load it.
    /// </summary>
    public static CompiledProgram BuildSelfStarting(string source, params string[] exports) => BuildSelfStarting(source, muslMalloc: false, [], exports);

    /// <inheritdoc cref="BuildSelfStarting(string, string[])"/>
    /// <param name="muslMalloc">Whether its <c>malloc</c> is musl's (<c>malloc-musl.o</c>), and not the host's.</param>
    public static CompiledProgram BuildSelfStarting(string source, bool muslMalloc, string[] clangOptions, params string[] exports) =>
        BuildSelfStarting(source, muslMalloc, clangOptions, exports, static _ => { });

    private static CompiledProgram BuildSelfStarting(string source, bool muslMalloc, string[] clangOptions, string[] exports, Action<CompilerOptions> compile) => CompileWithLibc(
        source, muslMalloc ? ["crt1-reactor.o", "malloc-musl.o"] : ["crt1-reactor.o"], ["_initialize", .. exports], clangOptions, AddressModel.Host, new WarningLog(), initialize: false, options =>
        {
            Bind(options);
            options.Start = new ImportBinding(typeof(LibraryStart).Assembly.GetName().Name!, typeof(LibraryStart).FullName!);
            compile(options);
        });

    /// <summary>
    /// A library that starts itself and has what it uses of the host and of the runtime in its own assembly
    /// (<see cref="CompilerOptions.StaticLink"/>).
    /// </summary>
    /// <param name="publicTypes">The types of the host that whoever uses the library sees.</param>
    public static CompiledProgram BuildInOneAssembly(string source, string[] exports, params string[] publicTypes) => BuildSelfStarting(
        source, muslMalloc: false, [], exports, options =>
        {
            options.StaticLink = true;
            options.References.Add(s_runtime);
            options.PublicTypes.AddRange(publicTypes);
        });

    /// <summary>A C++ program with the little runtime for its exceptions (<see cref="ExceptionRuntime"/>), linked with musl.</summary>
    public static LinuxProgram BuildThrowing(string source, AddressModel model, string start = "crt1.o", params string[] exports) =>
        BuildWithLibc(source, start, [start == "crt1.o" ? "_start_c" : "_initialize", .. exports], ExceptionRuntime.ClangOptions, model);

    /// <summary>A C++ program linked with the library of C++ beside that of C (<c>eng/libcxx</c>).</summary>
    /// <param name="exports">What it exports beside its start.</param>
    public static LinuxProgram BuildCxx(string source, AddressModel model, string[] clangOptions, string start = "crt1.o", params string[] exports) =>
        BuildWithLibc(source, start, [start == "crt1.o" ? "_start_c" : "_initialize", .. exports], clangOptions, model, withCxx: true);

    /// <summary>A program for an application to run inside of its own process (<see cref="CompilerOptions.Hosted"/>).</summary>
    public static CompiledProgram BuildHosted(string source, params string[] clangOptions) => CompileWithLibc(
        source, ["crt1.o"], ["_start_c"], clangOptions, AddressModel.Host, new WarningLog(), initialize: false, static options =>
        {
            options.Hosted = new HostedClass("Rilica.Test.Hosted");
            options.StateMode = StateMode.Instance;
            options.ImportBindings["env"] = options.Hosted.Imports;
            options.References.AddRange([s_reference, s_runtime]);
        });

    /// <summary>What such a program shows of itself.</summary>
    public static HostedProgram HostedIn(CompiledProgram program) =>
        (HostedProgram)program.Assembly.GetType("Rilica.Test.Hosted", throwOnError: true)!.GetProperty("Program")!.GetValue(null)!;

    private static LinuxProgram BuildWithLibc(
        string source, string start, string[] exports, string[] clangOptions, AddressModel model, Action<CompilerOptions>? compile = null, bool withCxx = false)
    {
        var log = new WarningLog();
        return new LinuxProgram(CompileWithLibc(source, [start], exports, clangOptions, model, log, initialize: true, compile ?? Bind, withCxx), log);
    }

    private static CompiledProgram CompileWithLibc(
        string source, string[] objects, string[] exports, string[] clangOptions, AddressModel model, WarningLog log, bool initialize, Action<CompilerOptions> compile,
        bool withCxx = false)
    {
        Assert.SkipWhen(MuslSysroot.Path is null, "The sysroot of musl is not there (eng/musl/build.sh builds it).");
        Assert.SkipWhen(withCxx && !MuslSysroot.HasCxx, "The library of C++ is not in the sysroot (eng/libcxx/build.sh builds it).");
        var options = new CompiledProgram.Options
        {
            Link = options =>
            {
                options.AddressModel = model;
                options.ExportAllFunctions = false;
                options.Exports.AddRange(exports);
            },
            Compile = compile,
            Log = log,
            Initialize = initialize,
        };
        options.Archives.AddRange(((string[])(withCxx ? ["libc++.a", "libc++abi.a", "libc.a"] : ["libc.a"])).Select(MuslSysroot.ReadLibrary));
        IR.Module[] modules =
            withCxx ? [MuslSysroot.CompileCxx(source, clangOptions)] :
            clangOptions.Contains("c++") ? [MuslSysroot.CompileFile(source, "program.cc", clangOptions), Clang.CompileToModule(ExceptionRuntime.Source, Clang.TripleAArch64, ["-O2"])] :
            [MuslSysroot.Compile(source, clangOptions)];
        return CompiledProgram.Build([.. modules, .. objects.Select(MuslSysroot.ReadObject)], options);
    }

    /// <summary>Runs the program from its start to its end, and returns the code it ended with.</summary>
    public int Run() => Within(() => Host.Run(block => Program.Call("_start_c", Pointer(block))));

    /// <summary>Starts a library.</summary>
    public void Initialize() => Host.Initialize(block => Program.Call("_initialize", Pointer(block)));

    /// <summary>What reflection takes for a pointer: an export of a program with addresses of the host takes a <c>void*</c>, and else a number.</summary>
    public object Pointer(long address) => Program.Linked.AddressModel == AddressModel.Host ? (object)(nint)address : address;

    /// <summary>The text at an address of the program's.</summary>
    public string StringAt(long address)
    {
        if (Program.Linked.AddressModel == AddressModel.Host)
        {
            return Marshal.PtrToStringUTF8((nint)address)!;
        }

        return Program.Memory.ReadCString(address);
    }

    /// <summary>Writes text at an address of the program's, with the zero that ends it.</summary>
    public void WriteString(long address, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        if (Program.Linked.AddressModel == AddressModel.Host)
        {
            Marshal.Copy(bytes, 0, (nint)address, bytes.Length);
        }
        else
        {
            Program.Memory.Write(address, bytes);
        }
    }

    /// <summary>Calls a function of a program without a C library, or of a library.</summary>
    public T Call<T>(string name, params object[] arguments) => Within(() =>
    {
        using var scope = Host.Enter();
        return Program.Call<T>(name, arguments);
    });

    /// <summary>Calls a function that returns a pointer, which is a <see cref="long"/> or a <c>void*</c> by the address model.</summary>
    public long CallForPointer(string name, params object[] arguments)
    {
        object result = Call<object>(name, arguments);
        return result is nint address ? address : (long)result;
    }

    /// <summary>How many calls of the program's functions have not returned yet.</summary>
    private int _calls;

    private T Within<T>(Func<T> call)
    {
        Interlocked.Increment(ref _calls);
        try
        {
            return call();
        }
        finally
        {
            Interlocked.Decrement(ref _calls);
        }
    }

    /// <summary>Whether the program's memory was given back.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>Gives back what the program uses, unless it still runs.</summary>
    /// <remarks>
    /// A test that has waited long enough fails, and leaves its program running: nothing stops a thread of .NET. Without its
    /// memory such a program ends the whole test run by an access violation, and nobody sees which test failed, and why.
    /// </remarks>
    public void Dispose()
    {
        if (Volatile.Read(ref _calls) == 0)
        {
            Host.Dispose();
            Program.Dispose();
            IsDisposed = true;
        }
    }
}
