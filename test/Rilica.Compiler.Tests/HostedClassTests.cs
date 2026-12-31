using System.Reflection;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>Programs that an application runs inside of its own process (<see cref="CompilerOptions.Hosted"/>), with a host of the tests' own.</summary>
public sealed class HostedClassTests
{
    private static readonly ReferenceAssembly s_runtime = ReferenceAssembly.Read(File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), "Rilica.Runtime.dll");

    private const string Types =
        """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        namespace Test.Runner
        {
            public abstract class ProgramInstance
            {
                public abstract void Run(long block);
                public abstract void RunThread(long method, long argument);
                public abstract void Release();
                public int Code;
                public ProgramInstance NewThread() => (ProgramInstance)MemberwiseClone();
            }
            public static class HostedImports
            {
                public static void done(int code, ProgramInstance program) => program.Code += code;
                public static int run_thread(long method, int argument, ProgramInstance program)
                {
                    var thread = program.NewThread();
                    thread.Code = 0;
                    var started = new Thread(() => thread.RunThread(method, argument));
                    started.Start();
                    started.Join();
                    return thread.Code;
                }
            }
            public sealed class ProgramOptions
            {
                public int Number;
            }
            public sealed unsafe class RunningProgram(ProgramInstance program)
            {
                public int Continue(int number)
                {
                    program.Run((long)&number);
                    return program.Code;
                }
                public void End() => program.Release();
            }
            public sealed unsafe class HostedProgram(string name, delegate*<ProgramInstance> create)
            {
                public string Name => name;
                public Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
                    RunAsync(new ProgramOptions { Number = arguments.Count }, cancellationToken);
                public Task<int> RunAsync(ProgramOptions options, CancellationToken cancellationToken)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var program = Start(options);
                    int code = program.Continue(options.Number);
                    program.End();
                    return Task.FromResult(code);
                }
                public RunningProgram Start(ProgramOptions options) => new(create());
            }
            public static unsafe class Starts
            {
                public static int Run(string[] arguments, delegate*<ProgramInstance> create) => new RunningProgram(create()).Continue(arguments.Length);
            }
        }
        """;

    private static readonly Lazy<byte[]> s_hostImage = new(static () => CSharp.CompileLibrary("Test.Runner", Types));
    private static readonly Lazy<ReferenceAssembly> s_host = new(static () => ReferenceAssembly.Read(s_hostImage.Value, "Test.Runner.dll"));

    /// <summary>A program whose code is a number that it counts up, and what it is given: it ends with the sum.</summary>
    private const string Source =
        """
        void done(int);
        static int count = 40;
        static int *where = &count;
        static int doubled(int value) { return value * 2; }
        int (*called)(int) = doubled;
        void _start_c(int *given) { done(*where + called(*given)); count++; }
        """;

    private static CompiledProgram Build(string source, Action<CompilerOptions>? compile = null, AddressModel model = AddressModel.Host, string? triple = null, WarningLog? log = null, string optimization = "-O2") =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            Log = log,
            ClangOptions = [optimization],
            Triple = triple ?? Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.Hosted = new HostedClass("Media.Tool", "Test.Runner");
                options.StateMode = StateMode.Instance;
                options.References.AddRange([s_runtime, s_host.Value]);
                options.ImportBindings["env"] = options.Hosted.Imports;
                compile?.Invoke(options);
            },
            Initialize = false,
        });

    /// <summary>Runs C# that uses the class, as an application's own code does.</summary>
    private static int Use(CompiledProgram program, string body)
    {
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(program.Assembly)!;
        context.LoadFromStream(new MemoryStream(s_hostImage.Value));
        var user = program.LoadUser(
            $$"""
            using Media;
            using Test.Runner;
            public static class User { public static int Use() { {{body}} } }
            """, s_hostImage.Value);
        return (int)user.GetType("User")!.GetMethod("Use")!.Invoke(null, null)!;
    }

    [Fact]
    public void AnApplicationCallsItAsAnyMethod()
    {
        using var program = Build(Source);
        Assert.Equal(42 + 44 + 46, Use(program,
            """
            return Tool.RunAsync(["a"]).Result + Tool.RunAsync(new ProgramOptions { Number = 2 }).Result
                + Tool.RunAsync(arguments: ["a", "b", "c"], cancellationToken: default).Result;
            """));
    }

    [Fact]
    public void EachRunHasDataOfItsOwn()
    {
        using var program = Build(Source);
        Assert.Equal(40 + 41 + 42 + 1000 * 40, Use(program,
            """
            RunningProgram first = Tool.Start(new ProgramOptions()), second = Tool.Start(options: new ProgramOptions());
            first.Continue(0);
            first.Continue(0);
            int code = first.Continue(0) + 1000 * second.Continue(0);
            first.End();
            second.End();
            return code;
            """));
    }

    [Fact]
    public void ShowsNothingButTheClass()
    {
        using var program = Build(Source);
        var type = Assert.Single(program.Assembly.GetExportedTypes());
        Assert.Equal("Media.Tool", type.FullName);
        Assert.Equal(
            ["Program", "RunAsync", "RunAsync", "Start", "get_Program"],
            type.GetMembers(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Select(static member => member.Name).Order(StringComparer.Ordinal));

        // The runtime is in it, and the host is not
        Assert.Equal(["Test.Runner"], program.Assembly.GetReferencedAssemblies().Select(static name => name.Name!).Where(static name => !name.StartsWith("System", StringComparison.Ordinal)));
        Assert.Equal(1, Use(program, "return Tool.Program.Name == \"Rilica.Test.Program\" ? 1 : 0;"));
    }

    [Theory]
    [InlineData("Tool", "", "Tool")]
    [InlineData("A.B.Tool", "A.B", "Tool")]
    public void AClassHasANamespaceOrNone(string fullName, string @namespace, string name)
    {
        var hosted = new HostedClass(fullName, "Test.Runner");
        Assert.Equal((@namespace, name), (hosted.Namespace, hosted.Name));
        using var program = Build(Source, options => (options.Hosted, options.ImportBindings["env"]) = (hosted, hosted.Imports));
        Assert.Equal(fullName, Assert.Single(program.Assembly.GetExportedTypes()).FullName);
    }

    [Fact]
    public void TheClassIsNotHiddenByTheNamespaceOfTheRest()
    {
        // (the assembly has the class's name, as one that is made of one program would)
        using var program = Build(Source, static options => options.AssemblyName = "Media.Tool");
        Assert.Equal(42, Use(program, "return Tool.RunAsync([\"a\"]).Result;"));
        Assert.NotNull(program.Assembly.GetType("Rilica.Hosted.Media.Tool.State"));
        Assert.Contains("Media.Tool", ErrorOf(Source, static options => options.Namespace = "Media.Tool"));
        Assert.Contains("Media.Tool", ErrorOf(Source, static options => options.Namespace = "Media.Tool.Inner"));

        // (two classes of the compiler's own, one of which only a process has)
        Assert.Contains("a class Media.Module", ErrorOf(Source, static options => (options.Namespace, options.Hosted) = ("Media", new HostedClass("Media.Module", "Test.Runner"))));
        Assert.Contains("a class Media.Program", ErrorOf(Source, static options =>
            (options.Namespace, options.Hosted, options.Main) = ("Media", new HostedClass("Media.Program", "Test.Runner"), s_starts)));
    }

    private static string ErrorOf(string source, Action<CompilerOptions>? compile = null, AddressModel model = AddressModel.Host, string? triple = null) =>
        Assert.Throws<CompileException>(() => Build(source, compile, model, triple)).Message;

    [Fact]
    public void TellsWhatAnApplicationCannotRun()
    {
        Assert.Contains("crt1.o", ErrorOf("int f(void) { return 1; }"));
        Assert.Contains("Media.Tool", ErrorOf("int _start_c(int *count) { return *count; }"));
        Assert.Contains("addresses of the host", ErrorOf(Source, model: AddressModel.Isolated));
        Assert.Contains("Linux on AArch64", ErrorOf("void _start(void) { }", model: AddressModel.Isolated, triple: Clang.Triple32));
    }

    /// <summary>
    /// A thread has the program's data and functions in common with the others, and its own thread-local variables and thread pointer.
    /// </summary>
    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void EachThreadHasWhatIsItsOwn(string optimization)
    {
        const string Threads =
            """
            __attribute__((warning("[one thread] it fails"))) int run_thread(long method, int argument);
            void done(int);
            long method_address(void (*)(void *)) __asm__("rilica.method.address");
            long __rilica_thread_pointer;
            static int shared = 1;
            static _Thread_local int own = 5, *at = &shared, zero[100];
            static int added(int value) { return own += value; }
            int (*called)(int) = added;
            static void thread(void *argument)
            {
                if (__rilica_thread_pointer || zero[99] || at != &shared) return;
                __rilica_thread_pointer = zero[99] = 1;
                ++*at;
                done(called((int)(long)argument));
            }
            void _start_c(int *given)
            {
                __rilica_thread_pointer = 7;
                called(*given);
                int first = run_thread(method_address(thread), 10), second = run_thread(method_address(thread), 20);
                done(first == 15 && second == 25 && shared == 3 && __rilica_thread_pointer == 7 && !zero[99] ? own : -1);
            }
            """;
        var log = new WarningLog();
        using var program = Build(Threads, log: log, optimization: optimization);
        Assert.Equal(8 + 1000 * 9, Use(program,
            """
            RunningProgram first = Tool.Start(new ProgramOptions()), second = Tool.Start(new ProgramOptions());
            return first.Continue(3) + 1000 * second.Continue(4);
            """));
        Assert.Empty(log.Messages);
    }

    private static readonly ImportBinding s_starts = new("Test.Runner", "Test.Runner.Starts");

    /// <summary>One assembly for both: a process by itself, for which it has its host with it, and what an application runs.</summary>
    [Fact]
    public void MayBeAProcessByItselfAsWell()
    {
        using CompiledProgram process = Build(Source, static options => options.Main = s_starts), hosted = Build(Source, static options => options.Main = s_starts);

        // (nothing but the program itself has the host here, and that finds it at every start)
        Assert.Equal(44, process.Assembly.EntryPoint!.Invoke(null, [(string[])["a", "b"]]));
        Assert.Equal(40, process.Assembly.EntryPoint!.Invoke(null, [Array.Empty<string>()]));

        Assert.Equal("Media.Tool", Assert.Single(hosted.Assembly.GetExportedTypes()).FullName);
        Assert.Equal(42 + 46, Use(hosted, "return Tool.RunAsync([\"a\"]).Result + Tool.RunAsync([\"a\", \"b\", \"c\"]).Result;"));
        Assert.Equal(process.Image, hosted.Image);
    }

    [Fact]
    public void CarriesItsHostOnlyForAProcess()
    {
        using CompiledProgram library = Build(Source), process = Build(Source, static options => options.Main = s_starts);
        Assert.Empty(library.Assembly.GetManifestResourceNames());
        Assert.Null(library.Assembly.EntryPoint);

        // (the last is what says to a trimmer that the others are not needed)
        Assert.Equal(["Test.Runner.dll.br", "ILLink.Substitutions.xml"], process.Assembly.GetManifestResourceNames());
    }

    /// <summary>An import of one's own is found as the host is, where the compiler is given its assembly.</summary>
    [Fact]
    public void CarriesWhatItsImportsAreBoundTo()
    {
        byte[] ends = CSharp.CompileLibrary("Test.Ends", "namespace Test { public static class Ends { public static void done(int code) => throw new System.OperationCanceledException($\"with {code}\"); } }");
        using var program = Build(Source, options =>
        {
            options.Main = s_starts;
            options.ImportBindings["env"] = new ImportBinding("Test.Ends", "Test.Ends");
            options.References.Add(ReferenceAssembly.Read(ends, "Test.Ends.dll"));
        });
        Assert.Equal(["Test.Runner.dll.br", "Test.Ends.dll.br", "ILLink.Substitutions.xml"], program.Assembly.GetManifestResourceNames());
        var end = Assert.Throws<TargetInvocationException>(() => program.Assembly.EntryPoint!.Invoke(null, [(string[])["a"]]));
        Assert.Equal("with 42", Assert.IsType<OperationCanceledException>(end.InnerException).Message);
    }

    [Fact]
    public void TellsWhatDoesNotGoTogether()
    {
        Assert.Contains("state", ErrorOf(Source, static options => options.StateMode = StateMode.Static));
        Assert.Contains("linked statically", ErrorOf(Source, static options => options.StaticLink = true));
        Assert.Contains("callbacks", ErrorOf(Source, static options => options.CallbackSlots = 4));
        Assert.Contains("Test.Host", ErrorOf(Source, static options => options.Main = new ImportBinding("Test.Host", "Test.Host.Starts")));
        Assert.Contains("Test.Ends", ErrorOf(Source, static options => (options.Main, options.ImportBindings["env"]) = (s_starts, new ImportBinding("Test.Ends", "Test.Ends"))));
        Assert.Contains("not started by a type", ErrorOf(Source, static options => options.Start = new ImportBinding("Test.Runner", "Test.Runner.Starts")));
        Assert.Contains("Rilica.Runtime", ErrorOf(Source, static options => options.References.Remove(s_runtime)));
        Assert.Contains("HostedProgram", ErrorOf(Source, static options =>
        {
            options.References.Remove(s_host.Value);
            options.References.Add(ReferenceAssembly.Read(CSharp.CompileLibrary("Test.Runner", "namespace Test.Runner { public static class HostedImports { } }"), "Test.Runner.dll"));
        }));
    }
}
