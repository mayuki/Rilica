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
                public abstract void Release();
                public int Code;
            }
            public static class HostedImports
            {
                public static void done(int code, ProgramInstance program) => program.Code += code;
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

    private static CompiledProgram Build(string source, Action<CompilerOptions>? compile = null, AddressModel model = AddressModel.Host, string? triple = null, WarningLog? log = null) =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            Log = log,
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

    [Fact]
    public void WarnsOfWhatNeedsAnotherThread()
    {
        var log = new WarningLog();
        using var program = Build("__attribute__((warning(\"[one thread] use --address-model host\"))) void done(int);\nvoid _start_c(int *given) { done(*given); }", log: log);
        Assert.Contains("--hosted", Assert.Single(log.Messages));
    }

    [Fact]
    public void TellsWhatDoesNotGoTogether()
    {
        Assert.Contains("state", ErrorOf(Source, static options => options.StateMode = StateMode.Static));
        Assert.Contains("linked statically", ErrorOf(Source, static options => options.StaticLink = true));
        Assert.Contains("callbacks", ErrorOf(Source, static options => options.CallbackSlots = 4));
        Assert.Contains("entry point", ErrorOf(Source, static options => options.Main = new ImportBinding("Test.Runner", "Test.Runner.Starts")));
        Assert.Contains("not started by a type", ErrorOf(Source, static options => options.Start = new ImportBinding("Test.Runner", "Test.Runner.Starts")));
        Assert.Contains("Rilica.Runtime", ErrorOf(Source, static options => options.References.Remove(s_runtime)));
        Assert.Contains("HostedProgram", ErrorOf(Source, static options =>
        {
            options.References.Remove(s_host.Value);
            options.References.Add(ReferenceAssembly.Read(CSharp.CompileLibrary("Test.Runner", "namespace Test.Runner { public static class HostedImports { } }"), "Test.Runner.dll"));
        }));
    }
}
