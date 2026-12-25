using System.Reflection;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>What the programs of these tests call.</summary>
public static class StartTestCallbacks
{
    [ThreadStatic]
    public static Func<long, long>? OnCall;

    public static long callback(long value) => OnCall!(value);
}

/// <summary>What starts the programs of these tests.</summary>
public static unsafe class StartTestStart
{
    public static readonly List<(nint Data, long Size)> Calls = [];

    public static void Start(void* data, long size, delegate*<void*, void> initialize)
    {
        lock (Calls)
        {
            Calls.Add(((nint)data, size));
        }

        int argument = 42;
        initialize(&argument);
    }
}

/// <summary>A type that has no start.</summary>
public static class StartTestNoStart
{
    internal static void Start()
    {
    }
}

/// <summary>
/// What a program whose pointers are addresses of the host does for a caller that only calls its exports: it is
/// initialized, and started, by the first call; and where a type starts it, or it keeps something of its thread's in a
/// place that every thread would find, one thread at a time runs it.
/// </summary>
public sealed unsafe class ExportStartTests
{
    private static CompiledProgram Build(string source, Action<CompilerOptions>? compile = null, StateMode mode = StateMode.Static) =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Triple = Clang.TripleAArch64,
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options =>
            {
                options.StateMode = mode;
                compile?.Invoke(options);
            },
            Initialize = false,
        });

    private static ImportBinding BindingOf(Type type) => new(type.Assembly.GetName().Name!, type.FullName!);

    private static nint BaseOf(CompiledProgram program) =>
        (nint)Pointer.Unbox((Pointer)program.Type("Module").GetProperty("Base")!.GetValue(null)!);

    private const string Counter =
        """
        static int values[4] = { 5, 6, 7, 8 };
        int *at = &values[1];
        static int calls;
        int next(void) { return *at + calls++; }
        """;

    [Fact]
    public void AFirstCallOfAnExportInitializesTheProgram()
    {
        using var program = Build(Counter);
        Assert.Equal(0, BaseOf(program));
        Assert.Equal(6, program.Call<int>("next"));
        Assert.NotEqual(0, BaseOf(program));
        Assert.Equal(7, program.Call<int>("next"));

        // Whoever initializes it all the same finds it as it is
        program.Type("Module").GetMethod("Initialize")!.Invoke(null, []);
        Assert.Equal(8, program.Call<int>("next"));
    }

    [Fact]
    public void AnAddressThatIsAskedForFirstIsOneOfAnInitializedProgram()
    {
        using var program = CompiledProgram.Build(Counter, new CompiledProgram.Options
        {
            Triple = Clang.TripleAArch64,
            Link = static options =>
            {
                options.AddressModel = AddressModel.Host;
                options.Exports.Add("at");
            },
            Initialize = false,
        });

        nint at = program.Call<nint>("at");
        Assert.Equal(BaseOf(program) + (nint)program.AddressOf("at"), at);
        Assert.Equal(6, **(int**)at);
    }

    [Fact]
    public void AnInstanceIsMadeByItsHost()
    {
        // (its exports take it, so there is none to call before; and whoever has several says which thread runs which)
        using var program = Build(Counter, mode: StateMode.Instance);
        object state = program.Type("Module").GetMethod("Initialize")!.Invoke(null, [])!;
        Assert.Equal(6, program.CallOn<int>(state, "next"));
        Assert.Null(program.Type("Exports").TypeInitializer);
    }

    private const string ThreadLocal = "static _Thread_local int last; int *of_thread(void) { return &last; }";

    /// <param name="reason">What the program has that is a thread's own, and of which there is one: one thread at a time runs it for that.</param>
    private static CompiledProgram BuildWithCallback(string reason = ThreadLocal) => Build(
        reason +
        """

        long callback(long value);
        static volatile int inside, met;
        static void fill(volatile char *p, long n, char value) { for (long i = 0; i < n; i++) p[i] = value; }

        // Uses the stack and a variable of the program's, as code that knows of no other thread does
        __attribute__((noinline)) long work(long rounds, char mine)
        {
            volatile char room[600];
            long wrong = 0;
            for (long r = 0; r < rounds; r++)
            {
                if (inside++) met++;
                fill(room, sizeof room, mine);
                for (long i = 0; i < (long)sizeof room; i++) wrong += room[i] != mine;
                inside--;
            }
            return wrong + met;
        }

        long through(long value)
        {
            volatile char room[600];
            fill(room, sizeof room, 3);
            long result = callback(value);
            for (long i = 0; i < (long)sizeof room; i++) result += room[i] != 3;
            return result;
        }
        void nothing(long value) { callback(value); }
        double half(float value) { return value / 2; }
        """,
        static options => options.ImportBindings["env"] = BindingOf(typeof(StartTestCallbacks)));

    [Theory]
    [InlineData(ThreadLocal)]
    [InlineData("long mine(void) { long value; __asm__(\"global.get mine\\nlocal.set %0\" : \"=r\"(value)); return value; }")]
    public void OneThreadAtATimeRunsTheProgram(string reason)
    {
        using var program = BuildWithCallback(reason);
        var work = program.Type("Exports").GetMethod("work")!.CreateDelegate<Func<long, int, long>>();
        long[] wrong = new long[4];
        using var start = new Barrier(wrong.Length);
        var threads = Enumerable.Range(0, wrong.Length).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            for (int call = 0; call < 200; call++)
            {
                wrong[i] += work(50, i + 1);
            }
        })).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());

        Assert.Equal([0, 0, 0, 0], wrong);
    }

    [Fact]
    public void WhatTheProgramCallsMayCallAnExport()
    {
        using var program = BuildWithCallback();
        StartTestCallbacks.OnCall = value => value == 0 ? 100 : program.Call<long>("through", value - 1) + 1;

        Assert.Equal(105, program.Call<long>("through", 5L));
        Assert.Equal(1.25, program.Call<double>("half", 2.5f));
    }

    [Fact]
    public void AnExceptionLeavesTheProgramAsAnotherCallFindsIt()
    {
        using var program = BuildWithCallback();
        StartTestCallbacks.OnCall = static value => value;
        Assert.Equal(7, program.Call<long>("through", 7L));

        // So often that the stack would be used up, were what each call has of it not given back
        StartTestCallbacks.OnCall = static value => value == 1 ? throw new InvalidOperationException("thrown") : value;
        for (int i = 0; i < 2500; i++)
        {
            Assert.Throws<InvalidOperationException>(() => program.Call<long>("through", 1L));
        }

        Assert.Throws<InvalidOperationException>(() => program.Call("nothing", 1L));

        // The thread has let go of the program
        long result = 0;
        var other = new Thread(() => result = program.Call<double>("half", 4f) == 2 ? 1 : 0);
        other.Start();
        Assert.True(other.Join(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, result);
    }

    [Fact]
    public void EachThreadHasItsThreadPointer()
    {
        // (the variable is known by its name: musl's, of which a program that was started is run by all threads at once)
        const string Source =
            """
            unsigned long __rilica_thread_pointer;
            void _initialize(void *p) { __rilica_thread_pointer = 42; }
            long callback(long value);
            unsigned long exchange(unsigned long mine)
            {
                unsigned long before = __rilica_thread_pointer;
                __rilica_thread_pointer = mine;
                return callback(0) == 0 && __rilica_thread_pointer == mine ? before : -1;
            }
            """;
        using var program = Build(Source, static options =>
        {
            options.Start = BindingOf(typeof(StartTestStart));
            options.ImportBindings["env"] = BindingOf(typeof(StartTestCallbacks));
        });
        var exchange = program.Type("Exports").GetMethod("exchange")!.CreateDelegate<Func<long, long>>();

        // Each waits inside of the program for the others to be there as well
        using var inside = new Barrier(4);
        long[] before = new long[4], after = new long[4];
        var threads = Enumerable.Range(0, before.Length).Select(i => new Thread(() =>
        {
            StartTestCallbacks.OnCall = value => inside.SignalAndWait(TimeSpan.FromSeconds(30)) ? value : -1;
            before[i] = exchange(i + 1);
            after[i] = exchange(0);
        })).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Assert.Equal([0, 0, 0, 42], before.Order());
        Assert.Equal([1, 2, 3, 4], after);

        // An instance has it in its data: a static field would be one of all instances
        using var instances = Build(Source, static options => options.ImportBindings["env"] = BindingOf(typeof(StartTestCallbacks)), StateMode.Instance);
        StartTestCallbacks.OnCall = static value => value;
        object[] states = [.. Enumerable.Range(0, 2).Select(_ => instances.Type("Module").GetMethod("Initialize")!.Invoke(null, [])!)];
        Assert.Equal(0, instances.CallOn<long>(states[0], "exchange", 5L));
        Assert.Equal(0, instances.CallOn<long>(states[1], "exchange", 6L));
        Assert.Equal(5, instances.CallOn<long>(states[0], "exchange", 7L));
    }

    // ---- A start ----

    private const string Library =
        """
        static int started, argument;
        void _initialize(int *p) { started++; argument = *p; }
        int state(void) { return started * 1000 + argument; }
        """;

    [Fact]
    public void AStartIsCalledOnceBeforeTheFirstExport()
    {
        using var program = Build(Library, static options =>
        {
            options.Start = BindingOf(typeof(StartTestStart));
            options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(StartTestStart).Assembly.Location), "tests.dll"));
        });
        lock (StartTestStart.Calls)
        {
            StartTestStart.Calls.Clear();
        }

        // The program's data is made without it
        program.Type("Module").GetMethod("Initialize")!.Invoke(null, []);
        Assert.Empty(StartTestStart.Calls);

        int[] states = new int[4];
        Parallel.For(0, states.Length, new ParallelOptions { MaxDegreeOfParallelism = states.Length }, i => states[i] = program.Call<int>("state"));
        Assert.Equal([1042, 1042, 1042, 1042], states);
        Assert.Equal((BaseOf(program), (long)program.Type("Module").GetField("ImageSize")!.GetRawConstantValue()!), Assert.Single(StartTestStart.Calls));

        // What starts it is not the caller's to call
        Assert.Equal(["state"], program.Type("Exports").GetMethods(BindingFlags.Public | BindingFlags.Static).Select(static m => m.Name));
    }

    [Fact]
    public void AStartThatCannotBeIsAnError()
    {
        string Message(string source, AddressModel model = AddressModel.Host, Action<CompilerOptions>? compile = null) =>
            Assert.Throws<CompileException>(() => CompiledProgram.Build(source, new CompiledProgram.Options
            {
                Triple = Clang.TripleAArch64,
                Link = options => options.AddressModel = model,
                Compile = options =>
                {
                    options.Start = BindingOf(typeof(StartTestStart));
                    compile?.Invoke(options);
                },
            })).Message;

        Assert.Contains("a memory of its own", Message(Library, AddressModel.Isolated));
        Assert.Contains("state is an object", Message(Library, compile: static options => options.StateMode = StateMode.Instance));
        Assert.Contains("exports no function '_initialize'", Message("int f(void) { return 1; }"));
        Assert.Contains("takes one pointer", Message("int _initialize(void) { return 1; }"));
        Assert.Contains("'Start'", Message(Library, compile: static options =>
        {
            options.Start = BindingOf(typeof(StartTestNoStart));
            options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(StartTestStart).Assembly.Location), "tests.dll"));
        }));
    }
}
