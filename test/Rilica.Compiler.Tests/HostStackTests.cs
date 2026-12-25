using System.Reflection;
using System.Reflection.Emit;
using Rilica.Linker;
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
                OpCodes.Ldloca_S, OpCodes.Conv_U, OpCodes.Ldarg_0, OpCodes.Volatile, OpCodes.Stind_I8,
                OpCodes.Ldloca_S, OpCodes.Conv_U, OpCodes.Ldc_I4_8, OpCodes.Add, OpCodes.Ldarg_1, OpCodes.Volatile, OpCodes.Stind_I8,
                OpCodes.Ldloca_S, OpCodes.Conv_U, OpCodes.Volatile, OpCodes.Ldind_I8,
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
