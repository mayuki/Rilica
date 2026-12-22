using System.Reflection;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Memory barriers. A program says one as a fence, or (as a kernel does whose WebAssembly toolchain drops fences)
/// as an atomic operation that changes nothing on a word of its stack. Either is compiled as the barrier it is
/// where several threads run the program, and as nothing where one does; the word is then no variable at all.
/// </summary>
public class BarrierTests
{
    private const string Source = """
        long counter;
        static inline void stack_barrier(void) { int word = 0; (void)__atomic_fetch_or(&word, 0, __ATOMIC_SEQ_CST); }
        long bump(long by) { counter += by; stack_barrier(); return counter; }
        long full(long by) { counter += by; __atomic_thread_fence(__ATOMIC_SEQ_CST); return counter; }
        long ordered(long by) { counter += by; __atomic_thread_fence(__ATOMIC_ACQ_REL); return counter; }
        int kept(void) { int word = 5; return __atomic_fetch_or(&word, 0, __ATOMIC_SEQ_CST) + word; }
        """;

    private static CompiledProgram Build(bool atomics) => CompiledProgram.Build(Source, new CompiledProgram.Options
    {
        ClangOptions = ["-O1", "-matomics"],
        Compile = options => options.Atomics = atomics,
    });

    /// <summary>The names of what a method's code calls and of the fields it reads and writes.</summary>
    private static (List<string> Calls, List<string> Fields) References(CompiledProgram program, string function)
    {
        var method = program.Type("F0").GetMethod(function)!;
        byte[] code = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<string>();
        var fields = new List<string>();
        for (int i = 0; i + 4 < code.Length; i++)
        {
            int token = BitConverter.ToInt32(code, i + 1);
            try
            {
                switch (code[i])
                {
                    case 0x28 when token >> 24 is 0x0A or 0x06:
                        calls.Add(method.Module.ResolveMethod(token)!.Name);
                        i += 4;
                        break;
                    case 0x7E or 0x80 when token >> 24 is 0x04:
                        fields.Add(method.Module.ResolveField(token)!.Name);
                        i += 4;
                        break;
                }
            }
            catch (ArgumentException)
            {
                // (a byte of an operand that looks like an opcode)
            }
        }

        return (calls, fields);
    }

    [Fact]
    public void AnAtomicNothingOnAWordOfTheStackIsABarrierAndNoVariable()
    {
        using var program = Build(atomics: true);
        var (calls, fields) = References(program, "bump");

        // The barrier, and nothing of a frame: the stack pointer is not read
        Assert.Equal([nameof(Ops.FullBarrier)], calls);
        Assert.DoesNotContain("__stack_pointer", fields);
        Assert.Equal(5L, program.Call<long>("bump", 5L));
        Assert.Equal(12L, program.Call<long>("bump", 7L));
    }

    [Fact]
    public void WhereOneThreadRunsTheProgramABarrierIsNothing()
    {
        using var program = Build(atomics: false);
        foreach (string function in (string[])["bump", "full", "ordered"])
        {
            var (calls, fields) = References(program, function);
            Assert.Empty(calls);
            Assert.DoesNotContain("__stack_pointer", fields);
            Assert.Equal(3L, program.Call<long>(function, 3L) - program.Call<long>(function, 0L) + 3L);
        }
    }

    [Fact]
    public void AFenceIsTheBarrierOfItsOrdering()
    {
        using var program = Build(atomics: true);

        // Sequentially consistent: nothing moves across it. Weaker: loads stay before it and stores after it,
        // which costs nothing on a processor that orders them so itself
        Assert.Equal([nameof(Ops.FullBarrier)], References(program, "full").Calls);
        Assert.Equal([nameof(Ops.ReadBarrier), nameof(Ops.WriteBarrier)], References(program, "ordered").Calls);
        Assert.Equal(1L, program.Call<long>("full", 1L));
        Assert.Equal(3L, program.Call<long>("ordered", 2L));
    }

    [Fact]
    public void AWordThatIsReadIsAVariableStill()
    {
        foreach (bool atomics in (bool[])[true, false])
        {
            using var program = Build(atomics);
            Assert.Equal(10, program.Call<int>("kept"));
        }
    }
}
