using System.Reflection;
using System.Text;
using Rilica.Compiler.Rulidot;
using Rilica.TestSupport;
using Rulidot.Runtime.Execution;

[assembly: AssemblyMetadata(ImportProvider.MetadataKey, "test_device=Rilica.Compiler.Tests.TestDevice")]

namespace Rilica.Compiler.Tests;

/// <summary>
/// A type that answers an import module as the parts of a kernel's side do for Rulidot's host: <c>Open()</c> gives
/// an object for an instance of the program, and the program's code calls that object's methods.
/// </summary>
public static class TestDevice
{
    public static Seat Open() => new();

    public sealed class Seat
    {
        public List<int> Probed { get; } = [];

        public int probe(int which)
        {
            Probed.Add(which);
            return which + 100;
        }

        public long scale(long value, int by) => value * by;

        // What no import can be is not looked at
        public string Describe() => "a test device";
    }
}

/// <summary>
/// Programs compiled for Rulidot's host, started as that host starts them (<see cref="RulidotProgram"/>): the
/// assembly's shape, the description that numbers what the binding takes by number, and the binding itself.
/// </summary>
public class RulidotHostTests
{
    private const string Source = """
        extern int host_add(int a, int b);
        extern void host_log(long value);
        __attribute__((import_module("device"), import_name("probe"))) extern int device_probe(int which);

        int counter = 5;
        const char banner[] = "rilica";

        int add(int a, int b) { return host_add(a, b) + counter; }
        long twice(long v) { host_log(v); return v * 2; }
        int probe(int which) { return device_probe(which); }
        void bump(void) { counter++; }
        int count(void) { return counter; }

        typedef int (*binary)(int, int);
        static int mul(int a, int b) { return a * b; }
        static int sub(int a, int b) { return a - b; }
        binary operations[] = { mul, sub, host_add };
        int apply(long index, int a, int b) { return operations[index](a, b); }
        int apply_as_another_type(void) { return ((int (*)(int))(void *)operations[0])(3); }
        int call(long pointer) { return ((binary)pointer)(1, 2); }
        void stop(void) { __builtin_trap(); }
        """;

    private static readonly Dictionary<(string, string), Delegate> s_imports = new()
    {
        [("env", "host_add")] = new Func<int, int, int>(static (a, b) => a + b),
        [("env", "host_log")] = new Action<long>(static _ => { }),
        [("device", "probe")] = new Func<int, int>(static which => which * 2),
    };

    private static RulidotProgram Build(Action<RulidotProgram.Options>? configure = null)
    {
        var options = new RulidotProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = link =>
            {
                link.Exports.Add("banner");
                link.Exports.Add("counter");
            },
        };
        configure?.Invoke(options);
        return RulidotProgram.Build(Source, options);
    }

    [Fact]
    public void TheAssemblyHasTheShapeRulidotsHostAsksFor()
    {
        using var program = Build();

        // The state is static fields, the functions are in classes of so many, the binding is the host's
        Assert.True(program.StateType is { IsAbstract: true, IsSealed: true });
        Assert.NotNull(program.Assembly.GetType("Wasm.F0"));
        Assert.True(program.Assembly.GetType("Wasm.Binding")!.IsSubclassOf(typeof(WasmBinding)));
        Assert.NotNull(program.Assembly.GetType("Wasm.Stub"));

        // What it says of itself: for a guarded memory, every function whole, by this runtime's compiler
        Assert.Equal(true, program.Literal("__guardedMemory"));
        Assert.Equal(false, program.Literal("__splitFunctions"));
        Assert.Equal(2048, program.Literal("__functionsPerClass"));
        Assert.Equal(program.Runtime.CompilerSourceHash, program.Literal("__moduleCompiler"));
        Assert.Equal(program.Module.Length, program.Literal("__moduleLength"));
        Assert.Equal(64, ((string)program.Literal("__compilation")!).Length);
        Assert.Null(program.Literal("StaticImports"));

        // It refers to the host's runtime by the identity it was given
        var runtime = program.Assembly.GetReferencedAssemblies().Single(a => a.Name == "Rulidot.Runtime");
        Assert.Equal(program.Runtime.Version, runtime.Version);
    }

    [Fact]
    public void TheDescriptionNumbersWhatTheHostTakesByNumber()
    {
        using var program = Build(options => options.Compile = compile => compile.FunctionsPerClass = 4);
        var description = program.Description;

        // A module without code, of a memory and a table with 64-bit addresses
        Assert.DoesNotContain((byte)10, description.Sections);
        Assert.Equal(4, description.Memory.Flags & 6);
        Assert.True(description.Memory.Minimum * 65536 >= program.Linked.MemoryEnd);
        Assert.Equal(program.Linked.Table.Count, description.TableSize);
        Assert.Equal(1, description.ElementOffset);
        Assert.Equal(description.TableSize - 1, description.Elements.Count);
        Assert.Null(description.Start);
        Assert.All(description.Data, segment => Assert.False(segment.IsPassive));

        // The imports in the order of their numbers, and their wrappers by their names on the state's class
        Assert.Equal([("env", "host_add"), ("env", "host_log"), ("device", "probe")], description.Imports.Select(i => (i.Module, i.Name)));
        for (int i = 0; i < description.Imports.Count; i++)
        {
            Assert.NotNull(program.StateType.GetMethod(description.FunctionNames[i], BindingFlags.Public | BindingFlags.Static));
        }

        // Each function the program defines is where its number says: in the class of its position, by its name
        for (int i = 0; i < description.Functions.Count; i++)
        {
            var type = program.Assembly.GetType($"Wasm.F{i / 4}")!;
            Assert.NotNull(type.GetMethod(description.FunctionNames[description.Imports.Count + i], BindingFlags.Public | BindingFlags.Static));
        }

        // The types are each there once: a type's number is its position
        var keys = description.Types.Select(t => Convert.ToHexString(t.Parameters) + ">" + Convert.ToHexString(t.Results)).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        var add = description.Exports.Single(e => e.Name == "add");
        Assert.Equal(RulidotDescription.FunctionKind, add.Kind);
        Assert.Equal<byte>([RulidotDescription.I32, RulidotDescription.I32], description.TypeOf(add.Index).Parameters);
        Assert.Equal<byte>([RulidotDescription.I32], description.TypeOf(add.Index).Results);

        // The globals: the stack pointer first, then the addresses the program makes known
        Assert.Equal("__stack_pointer", description.GlobalNames[0]);
        Assert.True(description.Globals[0] is { IsMutable: true, Type: RulidotDescription.I64 });
        var banner = description.Exports.Single(e => e.Name == "banner");
        Assert.Equal(RulidotDescription.GlobalKind, banner.Kind);
        Assert.Equal(new RulidotDescription.Global(RulidotDescription.I64, false, program.AddressOf("banner")), description.Globals[banner.Index]);
    }

    [Fact]
    public void TheHostCallsExportsAndServesImportsThroughDelegates()
    {
        using var program = Build();
        var logged = new List<long>();
        var imports = new Dictionary<(string, string), Delegate>(s_imports) { [("env", "host_log")] = new Action<long>(logged.Add) };
        var instance = program.Instantiate(imports);

        // An export is a delegate of the framework's type for its signature, as the host's callers cast it
        Assert.Equal(12, instance.Function<Func<int, int, int>>("add")(3, 4));
        Assert.Equal(42L, instance.Function<Func<long, long>>("twice")(21));
        Assert.Equal([21L], logged);
        Assert.Equal(14, instance.Call<int>("probe", 7));
        instance.Function<Action>("bump")();
        Assert.Equal(6, instance.Call<int>("count"));

        // An exported address is a global, and the data is where the description put it
        long banner = instance.Global("banner");
        Assert.Equal(program.AddressOf("banner"), banner);
        unsafe
        {
            Assert.Equal("rilica", Encoding.ASCII.GetString(new ReadOnlySpan<byte>((byte*)instance.Memory.Pointer + banner, 6)));
        }
    }

    [Fact]
    public void AnImportTakesOnlyADelegateOfItsType()
    {
        using var program = Build();
        var binding = program.Binding;
        Assert.Equal(typeof(Func<int, int, int>), binding.ImportType(0));
        Assert.Equal(typeof(Action<long>), binding.ImportType(1));
        Assert.Null(binding.ImportType(99));
        Assert.False(binding.SetImport(null, 0, new Func<long, long>(static v => v)));
        Assert.False(binding.SetImport(null, 99, new Action(static () => { })));
        Assert.True(binding.SetImport(null, 0, new Func<int, int, int>(static (a, b) => a * b)));
    }

    [Fact]
    public void AnImportThatTheHostDoesNotServeTrapsOrAnswersAValue()
    {
        using var program = Build();
        var imports = new Dictionary<(string, string), Delegate>(s_imports);
        imports.Remove(("device", "probe"));
        imports.Remove(("env", "host_log"));

        // A probe for a device that is not there answers its value; anything else traps with what the host said
        var instance = program.Instantiate(imports, new Dictionary<(string, string), RulidotProgram.Stub>
        {
            [("device", "probe")] = new(-19, Returns: true),
            [("env", "host_log")] = new(0, Returns: false, "unimplemented import env.host_log called"),
        });
        Assert.Equal(-19, instance.Call<int>("probe", 1));
        var trap = Assert.Throws<WasmTrapException>(() => instance.Call("twice", 1L));
        Assert.Equal("unimplemented import env.host_log called", trap.Message);
    }

    [Fact]
    public void ACallThroughAPointerGoesThroughTheHostsTableAndChecksTheType()
    {
        using var program = Build();
        var instance = program.Instantiate(s_imports);
        Assert.Equal(12, instance.Call<int>("apply", 0L, 3, 4));
        Assert.Equal(-1, instance.Call<int>("apply", 1L, 3, 4));

        // An import whose address is taken is in the table too, by the method that calls it
        Assert.Equal(7, instance.Call<int>("apply", 2L, 3, 4));

        // The entries have the numbers of the description's types
        var description = program.Description;
        for (int j = 0; j < description.Elements.Count; j++)
        {
            Assert.NotEqual(0, instance.Table.Function(1 + j));
            Assert.NotEqual(FunctionTable.NoType, instance.Table.TypeId(1 + j));
        }

        Assert.Equal(FunctionTable.NoType, instance.Table.TypeId(0));

        // The traps are the host's: another type, no function, no entry
        Assert.Throws<WasmTrapException>(() => instance.Call("apply_as_another_type"));
        Assert.Throws<WasmTrapException>(() => instance.Call("call", 0L));
        Assert.Throws<WasmTrapException>(() => instance.Call("call", 1L << 40));
        var stop = Assert.Throws<WasmTrapException>(() => instance.Call("stop"));
        Assert.Equal("unreachable executed", stop.Message);
    }

    [Fact]
    public void TheHostReadsAndSetsGlobalsByNumber()
    {
        using var program = Build();
        var instance = program.Instantiate(s_imports);
        Assert.IsType<long>(instance.GetGlobal(0));
        instance.SetGlobal(0, 0x12340L);
        Assert.Equal(0x12340L, instance.GetGlobal(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => instance.GetGlobal(program.Description.Globals.Count));
        Assert.Throws<ArgumentOutOfRangeException>(() => instance.SetGlobal(-1, 0L));
    }

    [Fact]
    public void AModuleIsInstantiatedAgainOnceItsStateIsCleared()
    {
        using var program = Build();
        var first = program.Instantiate(s_imports);
        first.Call("bump");
        Assert.Equal(6, first.Call<int>("count"));

        // A machine that is taken apart clears the static state, and the next machine has the module anew
        program.Binding.Clear(null);
        Assert.Equal(0L, first.GetGlobal(0));
        var second = program.Instantiate(s_imports);
        Assert.Equal(5, second.Call<int>("count"));
        Assert.NotEqual(first.Memory.Pointer, second.Memory.Pointer);
    }

    private const string DeviceSource = """
        __attribute__((import_module("test_device"), import_name("probe"))) extern int device_probe(int which);
        __attribute__((import_module("test_device"), import_name("scale"))) extern long device_scale(long value, int by);
        int probe(int which) { return device_probe(which); }
        long scale(long value) { return device_scale(value, 3); }
        """;

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void ATypeThatAnswersAnImportModuleIsCalledWithNothingInBetween(StateMode mode)
    {
        var options = new RulidotProgram.Options { Compile = compile => compile.StateMode = mode };
        options.Providers.Add(typeof(TestDevice).Assembly);
        using var program = RulidotProgram.Build(DeviceSource, options);

        // The assembly names the type, and the host binds nothing for the module: the instance opens its object
        Assert.Equal("test_device=Rilica.Compiler.Tests.TestDevice", program.Literal("StaticImports"));
        var instance = program.Instantiate();
        var seat = Assert.IsType<TestDevice.Seat>(instance.Opened["test_device"]);
        Assert.Equal(107, instance.Call<int>("probe", 7));
        Assert.Equal(36L, instance.Call<long>("scale", 12L));
        Assert.Equal([7], seat.Probed);

        if (mode == StateMode.Instance)
        {
            // Each instance has an object of its own
            var other = program.Instantiate(memory: instance.Memory);
            Assert.NotSame(seat, other.Opened["test_device"]);
            Assert.Equal(101, other.Call<int>("probe", 1));
            Assert.Equal([7], seat.Probed);
        }
    }

    [Fact]
    public void AnImportThatItsProviderDoesNotHaveIsReportedWhenTheProgramIsCompiled()
    {
        const string Wrong = """
            __attribute__((import_module("test_device"), import_name("probe"))) extern long device_probe(long which);
            long probe(long which) { return device_probe(which); }
            """;
        var options = new RulidotProgram.Options();
        options.Providers.Add(typeof(TestDevice).Assembly);
        var error = Assert.Throws<CompileException>(() => RulidotProgram.Build(Wrong, options));
        Assert.Contains("Rilica.Compiler.Tests.TestDevice.Seat has no public instance method probe", error.Message);
    }

    [Fact]
    public void AProgramOf32BitPointersIsNotForRulidotsHost()
    {
        // The host's programs are kernels of wasm64, and the description is written as such a module's
        var error = Assert.Throws<CompileException>(() => RulidotProgram.Build(
            "int twice(int v) { return v * 2; }", new RulidotProgram.Options { Triple = Clang.Triple32 }));
        Assert.Contains("64-bit pointers", error.Message);
    }

    [Fact]
    public void AKernelHasNoCallbacks()
    {
        var options = new RulidotProgram.Options { Compile = static options => options.CallbackSlots = 1 };
        var error = Assert.Throws<CompileException>(() => RulidotProgram.Build("int call(int (*f)(int)) { return f(1); }", options));
        Assert.Contains("callbacks", error.Message);
    }

    [Fact]
    public void ReadsTheProvidersAnAssemblyNames()
    {
        byte[] assembly = File.ReadAllBytes(typeof(TestDevice).Assembly.Location);
        var provider = Assert.Single(ImportProvider.ReadAll(assembly));
        Assert.Equal("test_device", provider.Module);
        Assert.Equal("Rilica.Compiler.Tests.TestDevice", provider.TypeName);
        Assert.Equal("Rilica.Compiler.Tests.TestDevice.Seat", provider.OpenedTypeName);
        Assert.Equal(typeof(TestDevice).Assembly.GetName().Name, provider.AssemblyName);
        Assert.Equal(32, provider.AssemblyHash.Length);

        // A type that is no provider is said to be none
        var error = Assert.Throws<CompileException>(() => ImportProvider.Read(assembly, "other", "Rilica.Compiler.Tests.RulidotHostTests"));
        Assert.Contains("no public static method Open()", error.Message);
        Assert.Throws<CompileException>(() => ImportProvider.Read(assembly, "other", "No.Such.Type"));
        Assert.Throws<CompileException>(() => ImportProvider.ReadAll([1, 2, 3]));
    }

    [Fact]
    public void ReadsTheRuntimeAnAssemblyIsMadeFor()
    {
        var runtime = RulidotProgram.StandInRuntime;
        Assert.Equal("Rulidot.Runtime", runtime.AssemblyName);
        Assert.Equal(new Version(0, 1, 0, 0), runtime.Version);
        Assert.Equal("a stand-in for tests", runtime.CompilerSourceHash);

        // An assembly that does not say what its compiler's source is, is no runtime to compile for
        var error = Assert.Throws<CompileException>(() => RulidotRuntime.Read(File.ReadAllBytes(typeof(RulidotHostTests).Assembly.Location), "this assembly"));
        Assert.Contains(RulidotRuntime.CompilerSourceHashKey, error.Message);
    }

    [Fact]
    public void TheDescriptionCarriesWhatTheHostReadsBesideTheProgram()
    {
        var options = new RulidotProgram.Options();
        options.CustomSections.Add(new CustomSection("unkernel.cmdline", "console=hvc0"u8.ToArray()));
        using var program = RulidotProgram.Build("int answer(void) { return 42; }", options);
        Assert.Equal("console=hvc0"u8.ToArray(), program.Description.CustomSections["unkernel.cmdline"]);

        // Another program is another compilation for its host, though the description's shape is the same
        using var other = RulidotProgram.Build("int answer(void) { return 43; }", options);
        Assert.NotEqual(program.CompilationId, other.CompilationId);
        Assert.Equal(program.Description.Functions.Count, other.Description.Functions.Count);
    }

    [Fact]
    public void WhatTheMethodsSayOfInliningIsPartOfTheCompilation()
    {
        // The code is the same and the native code made of it is not: what a host keeps by the compilation (code
        // it compiled ahead of time) must not be taken for the other's
        const string Source = "__attribute__((noinline)) int four(void) { return 4; } int answer(void) { return four() * 10 + 2; }";
        using var program = RulidotProgram.Build(Source, new RulidotProgram.Options { ClangOptions = ["-O1"] });
        using var other = RulidotProgram.Build(Source, new RulidotProgram.Options
        {
            ClangOptions = ["-O1"],
            Compile = options => options.Inlining.Enabled = false,
        });
        Assert.NotEqual(program.CompilationId, other.CompilationId);
    }

    [Fact]
    public unsafe void AKernelOfAtMost4GiBTakesItsPointersAs32BitsAndNoMemoryAboveThat()
    {
        const string Source = """
            struct pair { long first; long second; };
            long second(struct pair *p) { return p->second; }
            """;
        using var masked = RulidotProgram.Build(Source, new RulidotProgram.Options { ClangOptions = ["-O1"] });
        using var program = RulidotProgram.Build(Source, new RulidotProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = link => link.MaxMemory = 1L << 32,
        });

        // The description says how much memory the host may give, and the code has no mask
        Assert.Equal(65536, program.Description.Memory.Maximum);
        byte[] CodeOf(RulidotProgram of) => of.Assembly.GetType("Wasm.F0")!.GetMethod("second")!.GetMethodBody()!.GetILAsByteArray()!;
        Assert.Contains((byte)0x5F, CodeOf(masked));
        Assert.DoesNotContain((byte)0x5F, CodeOf(program));
        Assert.NotEqual(masked.CompilationId, program.CompilationId);

        var instance = program.Instantiate();
        instance.Memory.WriteInt64(0x40008, 4242);
        Assert.Equal(4242L, instance.Call<long>("second", 0x40000L));

        // A memory of more would have addresses that the code cuts short: the binding does not take it, whatever
        // the host made of the description
        var binding = program.Binding;
        const ulong Size = (1UL << 32) + 65536;
        var error = Assert.Throws<InvalidOperationException>(
            () => binding.SetMemory(binding.NewState(), (byte*)instance.Memory.Pointer, Size, Size - 1, Size - 2, Size - 4, Size - 8, (1UL << 33) - 1));
        Assert.Contains("4 GiB", error.Message);
        masked.Binding.SetMemory(masked.Binding.NewState(), (byte*)instance.Memory.Pointer, Size, Size - 1, Size - 2, Size - 4, Size - 8, (1UL << 33) - 1);
    }

    private const string SharedSource = """
        int counter = 5;
        char text[] = "shared";
        void bump(void) { __atomic_fetch_add(&counter, 1, __ATOMIC_SEQ_CST); }
        int count(void) { return counter; }
        long deep(long n) { volatile long local[4]; local[0] = n; return n == 0 ? (long)&local[0] : deep(n - 1); }
        """;

    [Fact]
    public void SeveralInstancesOnOneMemoryInitializeItOnce()
    {
        using var program = RulidotProgram.Build(SharedSource, new RulidotProgram.Options
        {
            ClangOptions = ["-O1", "-matomics", "-mbulk-memory"],
            Link = link =>
            {
                link.SharedMemory = true;
                link.ExportsIfDefined.Add(Linker.Linker.InitFlagSymbol);
            },
            Compile = compile => compile.StateMode = StateMode.Instance,
        });

        // As a linker writes it for a shared memory: the data kept by the instances, a start that puts it there
        var description = program.Description;
        Assert.True(program.IsStateAnObject);
        Assert.Equal(6, description.Memory.Flags & 6);
        Assert.NotNull(description.Memory.Maximum);
        Assert.NotEmpty(description.Data);
        Assert.All(description.Data, segment => Assert.True(segment.IsPassive));
        int start = Assert.NotNull(description.Start);
        Assert.Equal("__wasm_init_memory", description.FunctionNames[start]);

        var first = program.Instantiate();
        long flag = first.Global(Linker.Linker.InitFlagSymbol);
        Assert.Equal(2, first.ReadInt32(flag));
        Assert.Equal(5, first.Call<int>("count"));
        first.Call("bump");

        // A further instance finds the memory as it is, and has globals of its own
        var second = program.Instantiate(memory: first.Memory);
        Assert.NotSame(first.State, second.State);
        Assert.Equal(6, second.Call<int>("count"));
        second.Call("bump");
        Assert.Equal(7, first.Call<int>("count"));
        first.SetGlobal(0, 0x40000L);
        second.SetGlobal(0, 0x80000L);
        Assert.InRange(first.Call<long>("deep", 3L), 0x3F000L, 0x40000L);
        Assert.InRange(second.Call<long>("deep", 3L), 0x7F000L, 0x80000L);

        // An instance that is let go is cleared by its object alone
        program.Binding.Clear(second.State);
        Assert.Equal(0L, second.GetGlobal(0));
        Assert.Equal(0x40000L, first.GetGlobal(0));
    }
}
