using System.Reflection;
using System.Reflection.Emit;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The variables of a program whose pointers are addresses of the host: they are on the stack of the thread that calls
/// it, so that the program has nothing the threads would share but its data. (That such a program computes what it
/// does natively is checked by the conformance programs, <c>stack.c</c> above all.)
/// </summary>
public sealed unsafe class HostStackTests
{
    private static CompiledProgram Build(string source, Action<CompilerOptions>? compile = null, string level = "-O1") =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = [level],
            Triple = Clang.TripleAArch64,
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = compile,
            Initialize = false,
        });

    private static T Function<T>(CompiledProgram program, string name) where T : Delegate =>
        program.Type("Exports").GetMethod(name)!.CreateDelegate<T>();

    /// <summary>Runs an action on several threads that begin at once, and passes on what one of them threw.</summary>
    private static void OnThreads(int count, Action<int> action, int stackSize = 0)
    {
        using var start = new Barrier(count);
        Exception? thrown = null;
        var threads = Enumerable.Range(0, count).Select(i => new Thread(
            () =>
            {
                start.SignalAndWait();
                try
                {
                    action(i);
                }
                catch (Exception e)
                {
                    thrown = e;
                }
            },
            stackSize)).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Assert.Null(thrown);
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void AVariableIsOnTheStackOfTheThread(string level)
    {
        using var program = Build(
            """
            void use(volatile char *p) { *p = 1; }
            unsigned long fixed(void) { volatile char room[100]; use(room); return (unsigned long)&room; }
            unsigned long any(long size) { volatile char room[size]; use(room); return (unsigned long)&room; }
            unsigned long aligned(void) { _Alignas(256) volatile char room[100]; use(room); return (unsigned long)&room; }
            """,
            level: level);
        OnThreads(2, _ =>
        {
            byte here;
            foreach (long there in (ReadOnlySpan<long>)[Function<Func<long>>(program, "fixed")(), Function<Func<long, long>>(program, "any")(1000), Function<Func<long>>(program, "aligned")()])
            {
                Assert.InRange((long)&here - there, -100_000, 100_000);
            }

            Assert.Equal(0, Function<Func<long>>(program, "aligned")() % 256);
        });

        // There is no other stack: not in the program's state, and not behind its data
        Assert.Null(program.Type("State").GetField("__stack_pointer"));
        Assert.InRange(program.Linked.MemoryEnd, 0, 1 << 17);
    }

    [Fact]
    public void AnAccessOfAVariableIsOfTheMethodsLocalAndAConstant()
    {
        using var program = Build("long pair(long a, long b) { volatile long pair[2]; pair[0] = a; pair[1] = b; return pair[0]; }");

        // Its address is made where it is used, which the JIT makes an operand of the access, and nothing is before that
        Assert.Equal(
            [
                OpCodes.Ldloca_S, OpCodes.Conv_U, OpCodes.Ldarg_0, OpCodes.Unaligned, OpCodes.Volatile, OpCodes.Stind_I8,
                OpCodes.Ldloca_S, OpCodes.Conv_U, OpCodes.Ldc_I4_8, OpCodes.Add, OpCodes.Ldarg_1, OpCodes.Unaligned, OpCodes.Volatile, OpCodes.Stind_I8,
                OpCodes.Ldloca_S, OpCodes.Conv_U, OpCodes.Unaligned, OpCodes.Volatile, OpCodes.Ldind_I8,
                OpCodes.Ret,
            ],
            MethodCode.Of(program, "pair"));
        Assert.Equal(5, program.Call<long>("pair", 5L, 6L));
    }

    [Fact]
    public void ThreadsAreInTheProgramAtOnce()
    {
        using var program = Build(
            """
            long callback(long value);
            long through(long value, char mine)
            {
                volatile char room[3000];
                for (int i = 0; i < (int)sizeof room; i++) room[i] = mine;
                long result = callback(value);
                for (int i = 0; i < (int)sizeof room; i++) result += room[i] != mine;
                return result;
            }
            """,
            static options => options.ImportBindings["env"] = new ImportBinding(typeof(StartTestCallbacks).Assembly.GetName().Name!, typeof(StartTestCallbacks).FullName!));
        var through = Function<Func<long, int, long>>(program, "through");

        // Each waits inside of the program for the others to be there as well
        using var inside = new Barrier(4);
        long[] results = new long[4];
        OnThreads(4, i =>
        {
            StartTestCallbacks.OnCall = value => inside.SignalAndWait(TimeSpan.FromSeconds(30)) ? value : -1;
            for (int call = 0; call < 50; call++)
            {
                results[i] += through(i, i + 1);
            }
        });

        Assert.Equal([0, 50, 100, 150], results);
        Assert.Null(program.Type("Exports").GetField("s_lock", BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void AnAtomicOperationIsOneBetweenItsThreads()
    {
        using var program = Build(
            """
            static _Atomic long count;
            static long guarded;
            static int taken;
            long add(long times)
            {
                for (long i = 0; i < times; i++)
                {
                    count++;
                    while (__atomic_exchange_n(&taken, 1, __ATOMIC_ACQUIRE)) { }
                    guarded++;
                    __atomic_store_n(&taken, 0, __ATOMIC_RELEASE);
                }
                return count;
            }
            long total(void) { return count == guarded ? count : -1; }
            """);
        var add = Function<Func<long, long>>(program, "add");
        OnThreads(4, _ => add(50_000));
        Assert.Equal(200_000, Function<Func<long>>(program, "total")());
    }

    [Fact]
    public void AnArrayInALoopDoesNotUseUpTheStack()
    {
        using var program = Build(
            """
            static long lowest, highest;
            __attribute__((noinline)) static void use(volatile char *p, long size)
            {
                long at = (long)p;
                p[0] = p[size - 1] = 1;
                if (!lowest || at < lowest) lowest = at;
                if (at + size > highest) highest = at + size;
            }
            // How much of the stack the arrays had between them, of a size that is the same or grows or falls
            long span(long rounds, long size, long change)
            {
                lowest = highest = 0;
                volatile char kept[size];
                use(kept, size);
                for (long i = 0; i < rounds; i++, size += change) { volatile char array[size]; use(array, size); }
                return highest - lowest;
            }
            """);
        var span = Function<Func<long, long, long, long>>(program, "span");
        OnThreads(1, _ =>
        {
            Assert.InRange(span(100_000, 1000, 0), 2000, 8_000);
            Assert.InRange(span(10_000, 100, 1), 10_000, 60_000);
            Assert.InRange(span(10_000, 10_100, -1), 20_000, 60_000);
        });
    }

    /// <summary>Arrays of numbers that cannot hold a pointer: the first is in the method's frame if it is small, and others are the thread's.</summary>
    private const string Numbers =
        """
        __attribute__((noinline)) static void fill(int *p, long count, int seed) { for (long i = 0; i < count; i++) p[i] = seed + i; }
        __attribute__((noinline)) static long wrong(const int *p, long count, int seed) { long n = 0; for (long i = 0; i < count; i++) n += p[i] != seed + i; return n; }

        // Several arrays, one of them in a loop, and the function itself in between
        long nested(int depth, long size)
        {
            int first[size];
            fill(first, size, depth);
            long errors = 0;
            for (int i = 1; i <= 5; i++)
            {
                int grows[size * i / 2 + 1];
                fill(grows, size * i / 2 + 1, i);
                if (depth > 0) errors += nested(depth - 1, (size * 7 + i) % 1501 + 1);
                errors += wrong(grows, size * i / 2 + 1, i);
            }
            int last[size + depth];
            fill(last, size + depth, -depth);
            return errors + wrong(first, size, depth) + wrong(last, size + depth, -depth);
        }

        __attribute__((noinline)) static long place(int *p, long size) { p[0] = p[size - 1] = 1; return (long)p; }
        long where(long size) { int room[size]; long at = place(room, size); return at + (room[0] - 1); }
        long aligned(long size) { struct { _Alignas(64) int first; int more[31]; } room[size]; return place((int *)room, 32 * size) % 64; }

        long callback(long value);
        long through(long value, long size)
        {
            int room[size], more[2 * size];
            fill(room, size, 3);
            fill(more, 2 * size, 4);
            return callback(value) + wrong(room, size, 3) + wrong(more, 2 * size, 4);
        }
        """;

    private static CompiledProgram BuildNumbers(string level = "-O2") => Build(
        Numbers,
        static options => options.ImportBindings["env"] = new ImportBinding(typeof(StartTestCallbacks).Assembly.GetName().Name!, typeof(StartTestCallbacks).FullName!),
        level);

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void ArraysOfNumbersOfAnySizeAreApart(string level)
    {
        using var program = BuildNumbers(level);
        var nested = Function<Func<int, long, long>>(program, "nested");
        OnThreads(4, i =>
        {
            foreach (long size in (ReadOnlySpan<long>)[1, 7, 100, 127, 128, 1000, 30_000])
            {
                Assert.Equal(0, nested(4, size + i));
            }

            Assert.Equal(0, Function<Func<long, long>>(program, "aligned")(1) + Function<Func<long, long>>(program, "aligned")(100));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyArraysThatMayHoldPointersNeedLocalloc(bool isInliningPlanned)
    {
        using var program = Build(
            """
            void use(volatile void *);
            struct numbers { int a; float b; short c[2]; };
            struct pointers { int a; void *p; };
            union both { double d; void *p; };
            long of_int(long n) { volatile int a[n]; use(a); return a[0]; }
            long of_short(long n) { volatile short a[n]; use(a); return a[0]; }
            long of_float(long n) { volatile float a[n]; use(a); return a[0]; }
            long of_numbers(long n) { volatile struct numbers a[n]; use(a); return a[0].a; }
            long of_rows(long n) { volatile int a[n][3]; use(a); return a[0][0]; }
            long of_bytes(long n) { volatile char a[n]; use(a); return a[0]; }
            long of_long(long n) { volatile long a[n]; use(a); return a[0]; }
            long of_pointers(long n) { volatile struct pointers a[n]; use(a); return a[0].a; }
            long of_both(long n) { volatile union both a[n]; use(a); return a[0].d; }
            long of_alloca(long n) { volatile int *a = __builtin_alloca(n * 4); use(a); return a[0]; }
            long of_two(long n) { volatile int a[n]; volatile char b[n]; use(a); use(b); return a[0] + b[0]; }
            void use(volatile void *p) { *(volatile char *)p = 0; }
            """,
            options => options.Inlining.Enabled = isInliningPlanned,
            level: "-O0");
        foreach (string function in (ReadOnlySpan<string>)["of_int", "of_short", "of_float", "of_numbers", "of_rows"])
        {
            Assert.DoesNotContain(OpCodes.Localloc, MethodCode.Of(program, function));
            Assert.Equal(MethodImplAttributes.NoInlining, program.Type("F0").GetMethod(function)!.MethodImplementationFlags & MethodImplAttributes.NoInlining);
        }

        foreach (string function in (ReadOnlySpan<string>)["of_bytes", "of_long", "of_pointers", "of_both", "of_alloca", "of_two"])
        {
            Assert.Contains(OpCodes.Localloc, MethodCode.Of(program, function));
        }
    }

    [Fact]
    public void AnArrayOfNumbersIsGivenBack()
    {
        using var program = BuildNumbers();
        var where = Function<Func<long, long>>(program, "where");
        var through = Function<Func<long, long, long>>(program, "through");
        OnThreads(1, _ =>
        {
            byte here;
            Assert.InRange((long)&here - where(10), 0, 100_000);

            // (what the thread has in use now: a return alone gives it back, not only what asks next)
            var pieces = typeof(VariableStack).GetProperty("Pieces", BindingFlags.Static | BindingFlags.NonPublic)!;
            where(5000);
            Assert.Equal(0, pieces.GetValue(null));

            // By a return, and by an exception once the next function asks
            StartTestCallbacks.OnCall = static value => value == 1 ? throw new InvalidOperationException("thrown") : value;
            long first = where(5000);
            for (int i = 0; i < 1000; i++)
            {
                Assert.Equal(first, where(5000));
                Assert.Throws<InvalidOperationException>(() => through(1, 5000));
                Assert.Equal(first, where(5000));
                Assert.Equal(7, through(7, 5000));
            }
        });
    }

    [Fact]
    public void AJumpAndATailCallGiveArraysOfNumbersBack()
    {
        using var program = Build(
            """
            typedef __INTPTR_TYPE__ word;
            int setjmp(word *) __attribute__((returns_twice));
            void longjmp(word *, int) __attribute__((noreturn));
            static word buffer[32];
            __attribute__((noinline)) static long place(int *p, long size) { p[0] = p[size - 1] = 1; return (long)p; }
            long where(long size) { int room[size]; long at = place(room, size); return at + (room[0] - 1); }
            __attribute__((noinline)) static void deep(int depth, long size)
            {
                int room[size];
                place(room, size);
                if (depth == 0) longjmp(buffer, 5);
                deep(depth - 1, size);
                place(room, size);
            }
            long jumps(long size)
            {
                int kept[size];
                kept[size / 2] = 1234;
                volatile long times = 0;
                if (setjmp(buffer) == 0 || ++times < 20)
                {
                    int more[size * 2];
                    place(more, size * 2);
                    deep(3, size);
                }
                return times * 10000 + kept[size / 2];
            }
            long next(long size, long at);
            long tail(long size, long at) { int room[size]; long here = place(room, size); __attribute__((musttail)) return next(size, at ? at - here + 1 : 0); }
            __attribute__((noinline)) long next(long size, long at) { int room[size]; long here = place(room, size); return at ? at : here; }
            """,
            level: "-O2");
        OnThreads(1, _ =>
        {
            var where = Function<Func<long, long>>(program, "where");
            foreach (long size in (ReadOnlySpan<long>)[10, 5000])
            {
                long first = where(5000);
                for (int i = 0; i < 100; i++)
                {
                    Assert.Equal(201_234, program.Call<long>("jumps", size));
                    Assert.Equal(first, where(5000));
                }
            }

            // The function's own memory is not in use any more when the one runs that it ends with
            var tail = Function<Func<long, long, long>>(program, "tail");
            long at = where(5000);
            Assert.Equal(at, tail(5000, 0));
            Assert.Equal(1, tail(5000, at));
        });
    }

    [Fact]
    public void AnExceptionGivesTheStackBack()
    {
        using var program = Build(
            """
            long callback(long value);
            void use(volatile char *p) { *p = 1; }
            long through(long value, long size) { volatile char room[5000], any[size]; use(room); use(any); return callback(value) + *room; }
            """,
            static options => options.ImportBindings["env"] = new ImportBinding(typeof(StartTestCallbacks).Assembly.GetName().Name!, typeof(StartTestCallbacks).FullName!));
        var through = Function<Func<long, long, long>>(program, "through");
        OnThreads(1, _ =>
        {
            StartTestCallbacks.OnCall = static value => value == 1 ? throw new InvalidOperationException("thrown") : value;
            for (int i = 0; i < 1000; i++)
            {
                Assert.Throws<InvalidOperationException>(() => through(1, 5000));
            }

            Assert.Equal(8, through(7, 5000));
        });
    }

    [Fact]
    public void AFunctionWithALargeFrameIsNotInlined()
    {
        // (each in a file of its own, so that the C compiler leaves the calls)
        using var program = CompiledProgram.Build(
            [
                """
                extern void use(volatile char *);
                long large(long n) { volatile char room[4000]; use(room); return n + *room; }
                long small(long n) { volatile char room[40]; use(room); return n + *room; }
                """,
                "void use(volatile char *p) { *p = 1; }",
                "extern long large(long), small(long); long both(long n) { return large(n) + small(n); }",
            ],
            new CompiledProgram.Options
            {
                ClangOptions = ["-O2"],
                Triple = Clang.TripleAArch64,
                Link = static options =>
                {
                    options.AddressModel = AddressModel.Host;
                    options.ExportAllFunctions = false;
                    options.Exports.Add("both");
                },
            });

        MethodImplAttributes FlagsOf(string function) => program.Type("F0").GetMethod(function)!.MethodImplementationFlags;
        Assert.Equal(MethodImplAttributes.NoInlining, FlagsOf("large"));
        Assert.Equal(MethodImplAttributes.AggressiveInlining, FlagsOf("small"));
        Assert.Equal(16, Function<Func<long, long>>(program, "both")(7));
    }
}
