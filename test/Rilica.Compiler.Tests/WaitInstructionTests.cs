using System.Diagnostics;
using System.Reflection;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Tests of threads that wait in a loop without a call: not beside other tests, which run clang. On macOS the signal
/// by which the runtime stops such a thread for a garbage collection is lost when a child process ends at that moment
/// (https://github.com/dotnet/runtime/issues/134669). It is not sent again, so the collection waits for the loop, and
/// the loop for a thread that the collection has stopped. (Each test here waits for its own clang before its loop
/// begins.)
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class WaitingLoopCollection;

/// <summary>
/// The instructions of AArch64 by which C code waits for another thread (<c>yield</c>, <c>wfe</c>, <c>isb</c>) or orders
/// what it does for one (<c>dmb</c>, <c>dsb</c>), as assembly and as the functions of <c>arm_acle.h</c>.
/// </summary>
[Collection(typeof(WaitingLoopCollection))]
public class WaitInstructionTests
{
    private static CompiledProgram Build(string source, AddressModel model = AddressModel.Host) => CompiledProgram.Build(source, new CompiledProgram.Options
    {
        Triple = Clang.TripleAArch64,
        Link = options => options.AddressModel = model,
    });

    /// <summary>The methods that a function's code calls, by their names.</summary>
    private static List<string> CallsOf(CompiledProgram program, string function)
    {
        var method = program.Type("F0").GetMethod(function)!;
        byte[] code = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<string>();
        for (int i = 0; i + 4 < code.Length; i++)
        {
            int token = BitConverter.ToInt32(code, i + 1);
            if (code[i] == 0x28 && token >> 24 is 0x0A or 0x06)
            {
                try
                {
                    calls.Add(method.Module.ResolveMethod(token)!.Name);
                    i += 4;
                }
                catch (ArgumentException)
                {
                    // (a byte of an operand that looks like an opcode)
                }
            }
        }

        return calls;
    }

    [Theory]
    [InlineData("""__asm__ volatile("yield");""")]
    [InlineData("""__asm__ volatile("yield" ::: "memory");""")]
    [InlineData("""__asm__ volatile("wfe");""")]
    [InlineData("""__asm__ volatile("isb");""")]
    [InlineData("""__asm__ volatile("isb\n" ::: "memory", "cc");""")]
    [InlineData("""__asm__ volatile("isb sy");""")]
    [InlineData("""__asm__ volatile("ISB  SY");""")]
    [InlineData("""__asm__ volatile("isb;");""")]
    [InlineData("""__asm__ volatile(" isb; // wait a little");""")]
    [InlineData("""__asm__ volatile("# wait; a little\n\tisb /* all\n of it */ sy\n");""")]
    [InlineData("__builtin_arm_yield();")]
    [InlineData("__builtin_arm_wfe();")]
    [InlineData("__builtin_arm_isb(15);")]
    public void AnInstructionThatWaitsIsAPauseOfTheProcessors(string wait)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build($"int wait(int value) {{ {wait} return value + 1; }}", model);
            Assert.Equal([nameof(Ops.Pause)], CallsOf(program, "wait"));
            Assert.Equal(6, program.Call<int>("wait", 5));
        }
    }

    [Theory]
    [InlineData("""__asm__ volatile("sev");""")]
    [InlineData("""__asm__ volatile("sevl" ::: "memory");""")]
    [InlineData("__builtin_arm_sev();")]
    [InlineData("__builtin_arm_sevl();")]
    [InlineData("__builtin_arm_nop();")]
    [InlineData("""__asm__ volatile("" ::: "memory");""")]
    [InlineData("""__asm__ volatile("// nothing" ::: "memory");""")]
    [InlineData("""__asm__ volatile("sev; # and nothing else" ::: "memory");""")]
    [InlineData("""__asm__ volatile("" : "+r" (value) :: "memory");""")]
    [InlineData("""int other = value; __asm__ volatile("" : "+r" (value), "+r" (other) :: "memory");""")]
    [InlineData("""int other = value; __asm__ volatile("" : "+r" (value), "+r" (other), "+m" (value) :: "memory");""")]
    public void WhatIsNoInstructionIsABarrierForTheJitWhereSeveralThreadsMayCall(string barrier)
    {
        // (no thread sleeps in wfe, so sev has none to wake)
        string source = $"int pass(int value) {{ {barrier} return value + 1; }}";
        using var program = Build(source);
        Assert.Equal([nameof(Ops.ReadBarrier)], CallsOf(program, "pass"));
        Assert.Equal(6, program.Call<int>("pass", 5));

        using var isolated = Build(source, AddressModel.Isolated);
        Assert.Empty(CallsOf(isolated, "pass"));
        Assert.Equal(6, isolated.Call<int>("pass", 5));
    }

    [Theory]
    [InlineData("""__asm__("" : "+r" (value));""")]
    [InlineData("""__asm__ volatile("" : "+r" (value));""")]
    [InlineData("""__asm__ volatile("" :: "r" (value));""")]
    [InlineData("""__asm__("# forget what %0 is; it may be anything" : "=r" (value) : "0" (value));""")]
    [InlineData("""__asm__("/* %0 */\n\t;" : "+r" (value));""")]
    [InlineData("""int other = value; __asm__ volatile("" : "+r" (value), "+r" (other));""")]
    public void HidingAValueFromTheCompilerIsNoBarrier(string hiding)
    {
        using var program = Build($"int pass(int value) {{ {hiding} return value + 1; }}");
        Assert.Empty(CallsOf(program, "pass"));
        Assert.Equal(6, program.Call<int>("pass", 5));
    }

    [Theory]
    [InlineData("""__asm__ volatile("" : "+r" (early) :: "memory");""")]
    [InlineData("""int other = 1; __asm__ volatile("" : "+r" (early), "+r" (other) :: "memory");""")]
    public void ABarrierKeepsItsPlaceAmongTheLoadsAroundIt(string assembly)
    {
        // The value that passes through the barrier was read before it, and the other is read after it
        using var program = Build(
            $$"""
            int first, second;
            int both(void)
            {
                int early = first;
                {{assembly}}
                return second * 100 + early;
            }
            """);

        var body = program.Type("F0").GetMethod("both")!;
        byte[] code = body.GetMethodBody()!.GetILAsByteArray()!;
        const byte Call = 0x28, LoadInt32 = 0x4A;
        int barrier = Enumerable.Range(0, code.Length - 4).First(i => code[i] == Call && BitConverter.ToInt32(code, i + 1) >> 24 == 0x0A &&
            body.Module.ResolveMethod(BitConverter.ToInt32(code, i + 1))!.Name == nameof(Ops.ReadBarrier));
        Assert.Contains(LoadInt32, code[..barrier]);
        Assert.Contains(LoadInt32, code[(barrier + 5)..]);
        Assert.Equal(0, program.Call<int>("both"));
    }

    [Theory]
    [InlineData("""__asm__ volatile("dmb ish" ::: "memory");""")]
    [InlineData("""__asm__ volatile("dmb ishld" ::: "memory");""")]
    [InlineData("""__asm__ volatile("DMB SY" ::: "memory");""")]
    [InlineData("""__asm__ volatile("dsb ishst" ::: "memory");""")]
    [InlineData("__builtin_arm_dmb(11);")]
    [InlineData("__builtin_arm_dsb(15);")]
    public void ABarrierIsAFullOneWhereSeveralThreadsRunTheProgram(string barrier)
    {
        string source = $"long counter; long add(long by) {{ counter += by; {barrier} return counter; }}";
        using var program = Build(source);
        Assert.Equal([nameof(Ops.FullBarrier)], CallsOf(program, "add").Where(static name => name.Contains("Barrier")));
        Assert.Equal(5L, program.Call<long>("add", 5L));

        using var alone = Build(source, AddressModel.Isolated);
        Assert.DoesNotContain(CallsOf(alone, "add"), static name => name.Contains("Barrier"));
        Assert.Equal(5L, alone.Call<long>("add", 5L));
    }

    [Theory]
    [InlineData("""__asm__ volatile("yield" ::: "memory");""", true)]
    [InlineData("""__asm__ volatile("isb" ::: "memory");""", true)]
    [InlineData("""__asm__ volatile("wfe");""", true)]
    [InlineData("""__asm__ volatile("dmb ishld" ::: "memory");""", false)]
    [InlineData("__builtin_arm_yield();", true)]
    [InlineData("""__asm__ volatile("" ::: "memory");""", false)]
    [InlineData("""__asm__ volatile("" : "+r" (turns) :: "memory");""", false)]
    [InlineData("""__asm__ volatile("" : "+m" (turns) :: "memory");""", false)]
    [InlineData("""__asm__ volatile("sev" ::: "memory");""", false)]
    [InlineData("__builtin_arm_nop();", false)]
    [InlineData("__atomic_signal_fence(__ATOMIC_SEQ_CST);", false)]
    public void WhatALoopWaitsForIsReadAgainInEachTurn(string wait, bool isPause)
    {
        // Without optimizations the runtime's method is a call that stays one, across which the JIT takes no load anyway
        bool isOptimized = typeof(Ops).Assembly.GetCustomAttribute<DebuggableAttribute>() is not { IsJITOptimizerDisabled: true };
        Assert.SkipUnless(isOptimized || !isPause, "A Debug build of Rilica.Runtime does not show whether Ops.Pause has its barrier.");

        // The load is a plain one, which the C compiler keeps in the loop for the sake of the instruction. The JIT is not
        // to take it out of the loop either: the thread would wait for ever. (The variable is not static. clang 22 knows
        // of such a one that yield does not write it, and takes the load out itself.)
        using var program = Build(
            $$"""
            int flag;
            void set(int value) { __atomic_store_n(&flag, value, __ATOMIC_RELEASE); }
            long wait(void) { long turns = 0; while (!flag) { {{wait}} turns++; } return turns; }
            """);

        long turns = -1;
        var waiting = new Thread(() => turns = program.Call<long>("wait")) { IsBackground = true };
        waiting.Start();

        // (long enough for the loop to be compiled with optimizations)
        Thread.Sleep(300);
        program.Call<object?>("set", 1);
        Assert.True(waiting.Join(TimeSpan.FromSeconds(30)), "The thread does not see what it waits for.");
        Assert.InRange(turns, 1, long.MaxValue);
    }

    [Fact]
    public void ThreadsTakeTurns()
    {
        // Two threads take turns. Each waits by another instruction, and reads again after it
        using var program = Build(
            """
            static int turn;
            static long sum;
            long total(void) { return sum; }
            void play(int mine, long rounds)
            {
                for (long i = 0; i < rounds; i++)
                {
                    while (__atomic_load_n(&turn, __ATOMIC_ACQUIRE) != mine)
                    {
                        if (mine) __asm__ volatile("yield" ::: "memory"); else __asm__ volatile("wfe");
                    }
                    sum = sum * 3 + mine;
                    __asm__ volatile("dmb ish" ::: "memory");
                    *(volatile int *)&turn = !mine;
                }
            }
            """);

        const long Rounds = 2000;
        var other = new Thread(() => program.Call<object?>("play", 1, Rounds)) { IsBackground = true };
        other.Start();
        program.Call<object?>("play", 0, Rounds);
        Assert.True(other.Join(TimeSpan.FromSeconds(60)));

        long expected = 0;
        for (long i = 0; i < 2 * Rounds; i++)
        {
            expected = unchecked((expected * 3) + (i % 2));
        }

        Assert.Equal(expected, program.Call<long>("total"));
    }

    [Theory]
    [InlineData("""__asm__ volatile("yield\n yield");""", "yield")]
    [InlineData("""__asm__ volatile("sevl; wfe");""", "sevl")]
    [InlineData("""__asm__ volatile("dmb");""", "dmb")]
    [InlineData("""__asm__ volatile("dmb all" ::: "memory");""", "dmb all")]
    [InlineData("""__asm__ volatile("dmb; ish" ::: "memory");""", "dmb; ish")]
    [InlineData("""__asm__ volatile("isb /* sy");""", "isb /* sy")]
    [InlineData("""__asm__ volatile("/* nothing");""", "/* nothing")]
    [InlineData("""__asm__ volatile("wfi");""", "wfi")]
    [InlineData("""__asm__ volatile("# wait\n wfi");""", "wfi")]
    [InlineData("""__asm__ volatile("hint #1 // yield");""", "hint #1")]
    [InlineData("""__asm__ volatile("yield" :: "r" (value));""", "yield")]
    [InlineData("""__asm__ volatile("msr tpidr_el0, %0" :: "r" ((long)value));""", "msr tpidr_el0")]
    [InlineData("""long now; __asm__ volatile("mrs %0, cntvct_el0" : "=r" (now)); value += now;""", "cntvct_el0")]
    [InlineData("""int other; __asm__ volatile("" : "=r" (other)); value += other;""", "(constraints: =r)")]
    [InlineData("""int other; __asm__ volatile("" : "+r" (value), "=r" (other)); value += other;""", "(constraints: =r,=r,0)")]
    public void AnythingElseIsReported(string assembly, string named)
    {
        var error = Assert.Throws<CompileException>(() => Build($"int wait(int value) {{ {assembly} return value + 1; }}"));
        var problem = Assert.Single(error.Problems);
        Assert.Equal("wait", problem.Function);
        Assert.Contains("inline assembly", problem.Message, StringComparison.Ordinal);
        Assert.Contains(named, problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("return __builtin_thread_pointer();", "llvm.thread.pointer")]
    [InlineData("""void *pointer; __asm__("mrs %0, tpidr_el0" : "=r" (pointer)); return pointer;""", "mrs $0, tpidr_el0")]
    public void TheThreadPointerIsReportedWithoutTheLibraryThatHasIt(string body, string named)
    {
        var error = Assert.Throws<CompileException>(() => Build($"void *where(void) {{ {body} }}\nint fine(void) {{ return 1; }}"));
        var problem = Assert.Single(error.Problems);
        Assert.Equal("where", problem.Function);
        Assert.Contains(named, problem.Message, StringComparison.Ordinal);
        Assert.Contains("musl", problem.Message, StringComparison.Ordinal);
    }
}
