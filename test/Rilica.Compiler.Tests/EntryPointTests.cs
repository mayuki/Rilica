using System.Reflection;
using System.Reflection.PortableExecutable;
using Rilica.Compiler.Rulidot;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>Assemblies that are a program by themselves (<see cref="CompilerOptions.Main"/>), with a host of each test's own.</summary>
public sealed class EntryPointTests
{
    private static readonly ReferenceAssembly s_runtime = ReferenceAssembly.Read(File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), "Rilica.Runtime.dll");

    /// <summary>A host that gives the program what is asked for, and ends with what the program has made of it.</summary>
    private static readonly Lazy<ReferenceAssembly> s_host = new(static () => ReferenceAssembly.Read(CSharp.CompileLibrary(
        "Test.Host",
        """
        using Rilica.Runtime;
        namespace Test.Host
        {
            public static unsafe class Imports
            {
                public static int Code;
                public static void done(int code) => Code = code;
            }
            public static unsafe class Starts
            {
                public static int Run(string[] arguments, delegate*<void*, void> start)
                {
                    int count = arguments.Length;
                    start(&count);
                    return Imports.Code;
                }

                public static int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start)
                {
                    using var memory = Initialized(minimum, initialize);
                    memory.WriteInt32(8, arguments.Length);
                    start(8);
                    return Imports.Code;
                }

                public static int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start)
                {
                    using var memory = Initialized(minimum, initialize);
                    start();
                    return Imports.Code + arguments.Length;
                }

                private static LinearMemory Initialized(long minimum, delegate*<LinearMemory, void> initialize)
                {
                    var memory = LinearMemory.Allocate(minimum);
                    initialize(memory);
                    return memory;
                }
            }
            public static class Nothing { }
        }
        """,
        File.ReadAllBytes(typeof(LinearMemory).Assembly.Location)), "Test.Host.dll"));

    /// <summary>What crt1.o is to musl: here it ends with 40 and the number of arguments.</summary>
    private const string Start = "void done(int); static int forty = 40; void _start_c(int *count) { done(forty + *count); }";

    private static CompiledProgram Build(string source, AddressModel model = AddressModel.Host, string? triple = null, Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            Triple = triple ?? Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.StaticLink = true;
                options.References.AddRange([s_runtime, s_host.Value]);
                options.ImportBindings["env"] = new ImportBinding("Test.Host", "Test.Host.Imports");
                options.Main = new ImportBinding("Test.Host", "Test.Host.Starts");
                compile?.Invoke(options);
            },
            Initialize = false,
        });

    private static int Run(CompiledProgram program, params string[] arguments) => (int)program.Assembly.EntryPoint!.Invoke(null, [arguments])!;

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void TheHostRunsTheProgram(AddressModel model)
    {
        using var program = Build(Start, model);
        Assert.Equal(42, Run(program, "a", "b"));
        Assert.Equal(40, Run(program));
    }

    [Fact]
    public void TheStartOfAProgramOfWebAssemblyTakesNothing()
    {
        using var program = Build("void done(int); int forty = 40; void _start(void) { done(forty); }", AddressModel.Isolated, Clang.Triple32);
        Assert.Equal(43, Run(program, "a", "b", "c"));
    }

    [Fact]
    public void TheFileIsAProgramAndNoLibrary()
    {
        static bool IsLibrary(CompiledProgram program)
        {
            using var file = new PEReader(new MemoryStream(program.Image));
            return file.PEHeaders.IsDll;
        }

        using CompiledProgram program = Build(Start), library = Build(Start, compile: static options => options.Main = null);
        Assert.False(IsLibrary(program));
        Assert.True(IsLibrary(library));
        Assert.Null(library.Assembly.EntryPoint);
        Assert.NotNull(library.Type("Exports").GetMethod("_start_c"));
    }

    [Fact]
    public void ItNeedsItsHostsAssembliesWhereItIsNotLinkedWithThem()
    {
        using var program = Build(Start, compile: static options => options.StaticLink = false);
        Assert.NotNull(program.Assembly.EntryPoint);
        Assert.Equal(["Rilica.Runtime", "Test.Host"], program.Assembly.GetReferencedAssemblies().Select(static name => name.Name!).Where(static name => !name.StartsWith("System", StringComparison.Ordinal)).Order());
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void NothingIsSeenButWhatIsExportedBesides(AddressModel model)
    {
        // (the call through a pointer would otherwise give a program with addresses of the host callbacks)
        using var program = Build(Start + " int (*called)(int *); int twice(int *v) { return called(v) * 2; }", model);
        var members = program.Assembly.GetExportedTypes().SelectMany(static type =>
            type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly).Select(method => $"{type.Name}.{method.Name}"));
        Assert.Equal(model == AddressModel.Host ? ["Exports.twice", "FunctionPointers.twice"] : ["Exports.twice"], members);
    }

    private static string ErrorOf(string source, Action<CompilerOptions>? compile = null, string? triple = null) =>
        Assert.Throws<CompileException>(() => Build(source, triple is null ? AddressModel.Host : AddressModel.Isolated, triple, compile)).Message;

    [Fact]
    public void TellsWhatIsNoProgram()
    {
        Assert.Contains("crt1.o", ErrorOf("int f(void) { return 1; }"));
        Assert.Contains("crt1-command.o", ErrorOf("int f(void) { return 1; }", triple: Clang.Triple32));
        Assert.Contains("'_start_c'", ErrorOf("int _start_c(int *count) { return *count; }"));
        Assert.Contains("'_start_c'", ErrorOf("void _start_c(void) { }"));
        Assert.Contains("'_start'", ErrorOf("void _start(int *count) { }", triple: Clang.Triple32));
    }

    [Fact]
    public void TellsWhatCannotRunIt()
    {
        Assert.Contains("'Run'", ErrorOf(Start, static options => options.Main = new ImportBinding("Test.Host", "Test.Host.Nothing")));
        Assert.Contains("Test.Host.None", ErrorOf(Start, static options => options.Main = new ImportBinding("Test.Host", "Test.Host.None")));
        Assert.Contains("Other.Host", ErrorOf(Start, static options => options.Main = new ImportBinding("Other.Host", "Other.Host.Starts")));
        Assert.Contains("state", ErrorOf(Start, static options => options.StateMode = StateMode.Instance));
        Assert.Contains("library", ErrorOf(Start, static options => options.Start = new ImportBinding("Test.Host", "Test.Host.Starts")));
        Assert.Contains("Rulidot", ErrorOf(Start, static options => (options.Host, options.StaticLink) = (HostKind.Rulidot, false)));
    }
}
