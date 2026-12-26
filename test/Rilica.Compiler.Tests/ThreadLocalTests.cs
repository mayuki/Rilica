using System.Diagnostics;
using System.Reflection;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>What the programs of these tests call, on the thread that they were called on.</summary>
public static class ThreadLocalTestCallbacks
{
    [ThreadStatic]
    public static Func<long, long>? OnCall;

    public static long callback(long value) => OnCall!(value);
}

/// <summary>
/// The thread-local variables of a program whose pointers are addresses of the host: each thread that calls the program
/// has its own, with the initial value at first, and threads call the program at once.
/// </summary>
public sealed unsafe class ThreadLocalTests
{
    private const int Threads = 8;

    private static CompiledProgram.Options Options(string[]? clangOptions = null, StateMode mode = StateMode.Static, string[]? exports = null) => new()
    {
        ClangOptions = clangOptions ?? ["-O1"],
        Triple = Clang.TripleAArch64,
        Link = options =>
        {
            options.AddressModel = AddressModel.Host;
            options.Exports.AddRange(exports ?? []);
        },
        Compile = options =>
        {
            options.StateMode = mode;
            options.ImportBindings["env"] = new(typeof(ThreadLocalTestCallbacks).Assembly.GetName().Name!, typeof(ThreadLocalTestCallbacks).FullName!);
        },
        Initialize = mode == StateMode.Instance,
    };

    private static CompiledProgram Build(string source, params string[] exports) => CompiledProgram.Build(source, Options(exports: exports));

    /// <summary>A program of modules in LLVM's own language, for what clang does not write any more, or not from C.</summary>
    private static CompiledProgram BuildIR(CompiledProgram.Options options, params string[] modules) =>
        CompiledProgram.Build(modules.Select(static module => ModuleLoader.Load(Encoding.UTF8.GetBytes(module), "test.ll")), options);

    private static bool HasLock(CompiledProgram program) =>
        program.Type("Exports").GetField("s_lock", BindingFlags.NonPublic | BindingFlags.Static) is not null;

    /// <summary>Has threads do something, each of them after all were made, and returns what each came to.</summary>
    private static T[] OnThreads<T>(Func<int, T> body)
    {
        var results = new T[Threads];
        Exception? error = null;
        using var start = new Barrier(Threads);
        var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                results[i] = body(i);
            }
            catch (Exception exception)
            {
                error = exception;
            }
        })
        { IsBackground = true }).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Assert.All(threads, static thread => Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A thread waits, and nothing wakes it."));
        Assert.Null(error);
        return results;
    }

    private const string Variables =
        """
        static int shared[4] = { 5, 6, 7, 8 };
        _Thread_local int with_value = 42;
        _Thread_local int without;
        static _Thread_local int *pointer = &shared[2];
        static _Thread_local const char *text = "text";
        static _Thread_local long array[100] = { 1, 2, 3 };
        static _Thread_local char zeros[5000];
        static _Thread_local struct { char small; _Alignas(256) char aligned[256]; } large = { 3, "aligned" };

        // How many of the variables have another value than the one they begin with
        long wrong(void)
        {
            long wrong = with_value != 42;
            wrong += without != 0;
            wrong += pointer != &shared[2] || *pointer != 7;
            wrong += text[0] != 't' || text[3] != 't' || text[4];
            for (int i = 0; i < 100; i++) wrong += array[i] != (i < 3 ? i + 1 : 0);
            for (int i = 0; i < 5000; i++) wrong += zeros[i] != 0;
            wrong += large.small != 3 || large.aligned[0] != 'a' || large.aligned[6] != 'd' || large.aligned[7];
            wrong += ((unsigned long)large.aligned & 255) != 0;
            return wrong;
        }

        __attribute__((noinline)) static int *counter(void) { static _Thread_local int calls = 100; calls++; return &calls; }
        __attribute__((noinline)) static void add(long *values, long n, long mine) { for (long i = 0; i < n; i++) values[i] += mine; }

        long callback(long value);

        // Writes them, and has the others write theirs before it reads them again
        long own(long mine)
        {
            with_value += mine;
            without = mine;
            pointer = (int *)&shared[mine % 4];
            add(array, 100, mine);
            for (int i = 0; i < 5000; i++) zeros[i] = mine;
            large.aligned[0] = mine;
            int *calls = counter();
            callback(mine);
            long wrong = with_value != 42 + mine;
            wrong += without != mine;
            wrong += *pointer != 5 + mine % 4;
            for (int i = 0; i < 100; i++) wrong += array[i] != (i < 3 ? i + 1 : 0) + mine;
            for (int i = 0; i < 5000; i++) wrong += zeros[i] != (char)mine;
            wrong += large.aligned[0] != (char)mine;
            wrong += calls != counter() || *calls != 102;
            return wrong;
        }
        """;

    [Fact]
    public void EachThreadHasItsOwn()
    {
        using var program = Build(Variables);
        var wrong = program.Type("Exports").GetMethod("wrong")!.CreateDelegate<Func<long>>();
        var own = program.Type("Exports").GetMethod("own")!.CreateDelegate<Func<long, long>>();

        // Each waits inside of the program for the others to be there as well
        using var inside = new Barrier(Threads);
        var results = OnThreads(i =>
        {
            ThreadLocalTestCallbacks.OnCall = value => inside.SignalAndWait(TimeSpan.FromSeconds(30)) ? value : throw new TimeoutException();
            return (wrong(), own(i + 1), wrong() > 0);
        });
        Assert.All(results, static result => Assert.Equal((0, 0, true), result));

        // A thread that comes later begins with the initial values too
        Assert.Equal(0, wrong());
        Assert.False(HasLock(program));
    }

    [Fact]
    public void AnAddressThatIsAskedForIsTheThreadsOwn()
    {
        using var program = Build(Variables + "\nint *address(void) { return &with_value; }", "with_value", "without");

        // No thread ends before each has its address: what an ended one had is freed, and may be given to the next
        using var all = new Barrier(Threads);
        var addresses = OnThreads(_ =>
        {
            nint with = program.Call<nint>("with_value");
            all.SignalAndWait();
            *(int*)program.Call<nint>("without") = 7;
            Assert.Equal(42, *(int*)with);
            Assert.Equal(with, program.Call<nint>("address"));
            Assert.Equal(1, program.Call<long>("wrong"));
            return with;
        });
        Assert.Equal(Threads, addresses.Distinct().Count());
    }

    [Fact]
    public void AnotherThreadReachesAVariableByItsAddress()
    {
        using var program = Build(
            """
            static _Thread_local long mine = 3;
            long *give(void) { return &mine; }
            void add(long *to, long value) { __atomic_fetch_add(to, value, __ATOMIC_RELAXED); mine = -1; }
            long read(void) { return mine; }
            """);
        nint address = program.Call<nint>("give");
        OnThreads(i =>
        {
            for (int j = 0; j < 1000; j++)
            {
                program.Call("add", address, 1L);
            }

            return 0;
        });
        Assert.Equal(3 + (1000 * Threads), program.Call<long>("read"));
    }

    [Fact]
    public void ModulesShareAVariable()
    {
        // (a definition in another module, a weak one that loses to it, and another name)
        using var program = CompiledProgram.Build(
            [
                """
                extern _Thread_local int shared, chosen, named;
                __attribute__((weak)) _Thread_local int chosen = 1;
                int sum(int add) { shared += add; chosen += add; named += add; return shared * 10000 + chosen * 100 + named; }
                """,
                """
                _Thread_local int shared = 5, chosen = 6;
                _Thread_local int target = 7;
                extern _Thread_local int named __attribute__((alias("target")));
                int same(void) { return target == 8; }
                """,
            ],
            Options(exports: ["named"]));
        Assert.All(OnThreads(_ => (program.Call<int>("sum", 1), program.Call<int>("same"), *(int*)program.Call<nint>("named"))), static result => Assert.Equal((60708, 1, 8), result));
    }

    [Fact]
    public void AVariableIsAnOperandAsItIs()
    {
        // As clang wrote it before version 15, and as a pass of LLVM's may leave it: with no intrinsic around the variable
        using var program = BuildIR(
            Options(),
            """
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            @before = thread_local global i32 9
            @values = internal thread_local global [4 x i64] [i64 1, i64 2, i64 3, i64 4], align 8
            @shared = global i64 100
            @nowhere = extern_weak thread_local global i32
            define i64 @next() {
              %old = load i64, ptr getelementptr inbounds ([4 x i64], ptr @values, i64 0, i64 2)
              %new = add i64 %old, 1
              store i64 %new, ptr getelementptr inbounds ([4 x i64], ptr @values, i64 0, i64 2)
              ret i64 %new
            }
            define i64 @distance() {
              ret i64 sub (i64 ptrtoint (ptr getelementptr inbounds ([4 x i64], ptr @values, i64 0, i64 3) to i64), i64 ptrtoint (ptr @values to i64))
            }
            define i64 @is_nowhere() {
              %nowhere = icmp eq ptr @nowhere, null
              %value = zext i1 %nowhere to i64
              ret i64 %value
            }
            define i64 @number() {
              %there = icmp ne ptr @values, null
              %value = select i1 %there, i64 ptrtoint (ptr getelementptr (i8, ptr @values, i64 16) to i64), i64 0
              ret i64 %value
            }
            define ptr @chosen(i64 %which) {
            entry:
              %first = icmp eq i64 %which, 0
              br i1 %first, label %end, label %other
            other:
              br label %end
            end:
              %p = phi ptr [ @shared, %entry ], [ @values, %other ]
              ret ptr %p
            }
            define void @both(ptr %to) {
              store <2 x ptr> <ptr @shared, ptr getelementptr (i8, ptr @values, i64 8)>, ptr %to, align 8
              ret void
            }
            """);
        Assert.All(OnThreads(_ =>
        {
            nint* both = stackalloc nint[2];
            program.Call("both", (nint)both);
            return (program.Call<long>("next"), program.Call<long>("next"), *(long*)program.Call<long>("number"), *(long*)program.Call<nint>("chosen", 1L),
                *(long*)program.Call<nint>("chosen", 0L), *(long*)both[0], *(long*)both[1]);
        }), static result => Assert.Equal((4, 5, 5, 1, 100, 100, 2), result));
        Assert.Equal(24, program.Call<long>("distance"));
        Assert.Equal(1, program.Call<long>("is_nowhere"));
    }

    [Fact]
    public void AnInitialValueHasNoVariablesAddress()
    {
        // No C has it: which thread's would it be?
        var error = Assert.Throws<LinkException>(() => BuildIR(
            Options(),
            """
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            @own = thread_local global i32 9
            @pointer = global ptr @own
            define ptr @get() {
              %value = load ptr, ptr @pointer
              ret ptr %value
            }
            """));
        Assert.Contains("'pointer'", error.Message);
        Assert.Contains("thread-local", error.Message);
    }

    [Fact]
    public void ALoopFindsItsVariable()
    {
        using var program = CompiledProgram.Build(
            """
            static _Thread_local unsigned long state = 1;
            _Thread_local long turns;
            __attribute__((noinline)) unsigned long step(void) { state = state * 6364136223846793005ul + 1; return state >> 33; }
            unsigned long run(long n) { unsigned long sum = 0; for (long i = 0; i < n; i++) { turns++; sum += step(); } return sum + turns; }
            """,
            Options());
        ulong expected = 0, state = 1;
        for (int i = 0; i < 1000; i++)
        {
            state = unchecked((state * 6364136223846793005) + 1);
            expected += state >> 33;
        }

        Assert.All(OnThreads(_ => (ulong)program.Call<long>("run", 1000L)), sum => Assert.Equal(expected + 1000, sum));
    }

    [Fact]
    public void AVariableThatIsNotUsedIsNotAskedFor()
    {
        using var program = Build(
            """
            static _Thread_local int last_error;
            static _Thread_local long *table[4];
            int checked(int value) { if (value < 0) { last_error = value; return -1; } return value * 2; }
            int seldom(int n) { int sum = 0; for (int i = 0; i < n; i++) { if (i == 1000) last_error = i; sum += i; } return sum; }
            int error(void) { return last_error; }
            """);
        var made = program.Type("State").GetField("ThreadLocals")!;
        Assert.Equal(6, program.Call<int>("checked", 3));
        Assert.Equal((nint)0, made.GetValue(null));
        Assert.Equal(-1, program.Call<int>("checked", -3));
        object? there = made.GetValue(null);
        Assert.NotEqual((nint)0, there);
        Assert.Equal(-3, program.Call<int>("error"));

        // (a loop asks before it begins)
        Assert.Equal(2001000, program.Call<int>("seldom", 2001));
        Assert.Equal(1000, program.Call<int>("error"));
        Assert.Equal(there, made.GetValue(null));
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O1")]
    [InlineData("-O2")]
    public void EveryWayThroughAFunctionFindsItsVariables(string optimization)
    {
        using var program = CompiledProgram.Build(
            """
            static _Thread_local long a = 1, b = 2, c[8] = { 3 };
            static long shared = 4;
            __attribute__((noinline)) static long read(const long *p) { return *(const volatile long *)p; }

            // An interpreter: ways that use one variable, another or none, in turns that lead back to each of them
            long run(const unsigned char *code, long n)
            {
                static void *const labels[] = { &&add, &&swap, &&store, &&load, &&nothing };
                long sum = 0;
                for (long at = 0; at < n; at++)
                {
                    const long *p = &shared;
                    switch (code[at] & 7)
                    {
                    case 0: a += at; break;
                    case 1: b ^= a; if (b & 1) p = &b; break;
                    case 2: for (int i = 0; i < 8; i++) c[i] += i * at; p = &c[at & 7]; break;
                    case 3: sum += code[at] & 16 ? a : b; p = code[at] & 32 ? &a : &c[3]; break;
                    case 4: { long t = 0; do { t++; if (t == 3) { a++; continue; } } while (t < (code[at] >> 4)); sum += t; break; }
                    default: goto *labels[(code[at] >> 3) % 5];
                    }
                    goto next;
                    add: sum += b; goto next;
                    swap: { long t = a; a = c[1]; c[1] = t; goto next; }
                    store: c[code[at] >> 5] = sum; goto next;
                    load: p = &c[code[at] >> 5];
                    nothing: ;
                    next: sum = sum * 31 + read(p);
                }
                return sum + a * 3 + b * 5 + c[2] * 7;
            }
            """,
            Options([optimization]));
        byte[] code = new byte[5000];
        new Random(12).NextBytes(code);
        long expected = Expected(code);
        var results = OnThreads(_ =>
        {
            fixed (byte* p = code)
            {
                return program.Call<long>("run", (nint)p, (long)code.Length);
            }
        });
        Assert.All(results, result => Assert.Equal(expected, result));

        static long Expected(byte[] code)
        {
            unchecked
            {
                long a = 1, b = 2, sum = 0;
                long[] c = [3, 0, 0, 0, 0, 0, 0, 0];
                for (int at = 0; at < code.Length; at++)
                {
                    int op = code[at];
                    long read;
                    switch (op & 7)
                    {
                        case 0:
                            a += at;
                            read = 4;
                            break;
                        case 1:
                            b ^= a;
                            read = (b & 1) != 0 ? b : 4;
                            break;
                        case 2:
                            for (int i = 0; i < 8; i++)
                            {
                                c[i] += i * at;
                            }

                            read = c[at & 7];
                            break;
                        case 3:
                            sum += (op & 16) != 0 ? a : b;
                            read = (op & 32) != 0 ? a : c[3];
                            break;
                        case 4:
                            a += op >> 4 >= 3 ? 1 : 0;
                            sum += Math.Max(op >> 4, 1);
                            read = 4;
                            break;
                        default:
                            read = 4;
                            switch ((op >> 3) % 5)
                            {
                                case 0:
                                    sum += b;
                                    break;
                                case 1:
                                    (a, c[1]) = (c[1], a);
                                    break;
                                case 2:
                                    c[op >> 5] = sum;
                                    break;
                                case 3:
                                    read = c[op >> 5];
                                    break;
                            }

                            break;
                    }

                    sum = (sum * 31) + read;
                }

                return sum + (a * 3) + (b * 5) + (c[2] * 7);
            }
        }
    }

    [Fact]
    public void AFunctionOfSeveralMethodsFindsItsVariables()
    {
        var options = Options();
        var compile = options.Compile!;
        options.Compile = options =>
        {
            compile(options);
            options.MethodLimits.Instructions = 200;
            options.MethodLimits.SmallestPart = 12;
        };
        const string Source =
            """
            static _Thread_local volatile long a = 1, b = 2, c[8] = { 3 };
            long run(long way, long n)
            {
                long sum = 0;
                switch (way)
                {
                case 0: for (long i = 0; i < n; i++) { c[i & 7] += i; sum += c[i * 3 & 7] ^ i; c[7 - (i & 7)] ^= sum; } break;
                case 1: for (long i = 0; i < n; i++) { if (i % 5 == 1) b += i; else b ^= sum; sum += b; if (sum & 4) sum -= i * 9; } break;
                case 2: for (long i = 0; i < n; i++) { sum = sum * 3 + i; if (sum % 7 == 1) sum ^= i << 3; sum += sum >> 5; } break;
                case 3: a = n; for (long i = 0; i < n; i++) { a = a * 5 + i; c[a & 7] = i; sum += a >> 3; if (sum & 1) sum ^= b; } break;
                }
                return sum + a;
            }
            """;
        using var program = CompiledProgram.Build(Source, options);
        Assert.True(program.Assembly.GetTypes()
            .SelectMany(static type => type.GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Count(static method => method.Name.StartsWith("run$", StringComparison.Ordinal)) > 1);
        using var whole = CompiledProgram.Build(Source, Options());
        var results = OnThreads(_ => string.Join(' ', from way in Enumerable.Range(0, 8) select program.Call<long>("run", way % 5L, 100L)));
        string expected = string.Join(' ', from way in Enumerable.Range(0, 8) select whole.Call<long>("run", way % 5L, 100L));
        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Fact]
    public void AMethodThatIsCalledBackCallsTheProgram()
    {
        using var program = Build(
            """
            static _Thread_local long depth;
            long callback(long value);
            long enter(long value) { long before = depth++; long result = callback(value); return depth == before + 1 ? result * 10 + depth-- : -1; }
            """);
        var enter = program.Type("Exports").GetMethod("enter")!.CreateDelegate<Func<long, long>>();
        Assert.All(OnThreads(_ =>
        {
            ThreadLocalTestCallbacks.OnCall = value => value == 0 ? 0 : enter(value - 1);
            return enter(3);
        }), static result => Assert.Equal(4321, result));
    }

    [Fact]
    public void AnInstanceHasOneForAllThreads()
    {
        // Its host says which thread runs which instance, and a static field would be one of all instances
        using var program = CompiledProgram.Build(
            "static _Thread_local int calls = 5; int next(void) { return calls++; } int *at(void) { return &calls; }",
            Options(mode: StateMode.Instance));
        object other = program.Type("Module").GetMethod("Initialize")!.Invoke(null, [])!;
        Assert.Equal(5, program.Call<int>("next"));
        Assert.Equal(5, program.CallOn<int>(other, "next"));
        Assert.Equal([6, 7, 8, 9, 10, 11, 12, 13], OnThreads(_ =>
        {
            lock (program)
            {
                return program.Call<int>("next");
            }
        }).Order());
        Assert.Equal(14, *(int*)program.Call<nint>("at"));
        Assert.Null(program.Type("State").GetField("ThreadLocals"));
    }

    [Fact]
    public void WhatAThreadHadIsGivenBack()
    {
        using var program = Build(
            """
            static _Thread_local char large[4 << 20] = { 1 };
            long fill(long n) { long sum = 0; for (long i = 0; i < sizeof large; i += 4096) { sum += large[i]; large[i] = n; } return sum; }
            """);
        var fill = program.Type("Exports").GetMethod("fill")!.CreateDelegate<Func<long, long>>();
        long most = 0;
        using var process = Process.GetCurrentProcess();
        long before = process.WorkingSet64;
        for (int i = 0; i < 500; i++)
        {
            long sum = 0;
            var thread = new Thread(() => sum = fill(3));
            thread.Start();
            thread.Join();
            Assert.Equal(1, sum);
            process.Refresh();
            most = Math.Max(most, process.WorkingSet64 - before);
        }

        // All of them have 2000 MiB, and nothing but the size that the collector is told of has it collect them. (Other
        // tests run in the same process meanwhile.)
        Assert.InRange(most, 0, 1200L << 20);
    }
}
