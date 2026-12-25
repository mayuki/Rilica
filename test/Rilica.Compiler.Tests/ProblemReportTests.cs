using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A program that has something the compiler does not compile is not compiled, and the compiler says everything
/// that it found, not the first thing: what a new kind of program lacks is then known from one run.
/// </summary>
public class ProblemReportTests
{
    [Fact]
    public void ReportsEverythingThatIsNotSupportedAtOnce()
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            long first(long v) { __asm__("i64.popcnt" : "=r"(v) : "0"(v)); return v; }
            long fine(long v) { return v + 1; }
            long second(long v)
            {
                __asm__("i64.clz" : "=r"(v) : "0"(v));
                __asm__("i64.popcnt" : "=r"(v) : "0"(v));
                return v;
            }
            """,
            new CompiledProgram.Options { ClangOptions = ["-g"] }));

        // Each function with each thing it has, once
        Assert.Equal(3, error.Problems.Count);
        Assert.Contains(error.Problems, p => p.Function == "first" && p.Message.Contains("i64.popcnt"));
        Assert.Contains(error.Problems, p => p.Function == "second" && p.Message.Contains("i64.popcnt"));
        var clz = Assert.Single(error.Problems, p => p.Message.Contains("i64.clz"));
        Assert.Equal("second", clz.Function);
        Assert.EndsWith("input.c", clz.Module);
        Assert.Equal(5, clz.Line);
        Assert.DoesNotContain(error.Problems, p => p.Function == "fine");

        // The message counts the functions by what they have
        Assert.Contains("i64.popcnt", error.Message);
        Assert.Contains("i64.clz", error.Message);
        Assert.Contains("first", error.Message);
        Assert.Contains("second", error.Message);
        Assert.DoesNotContain("fine", error.Message);
    }

    [Fact]
    public void ReportsATypeThatIsNotSupportedWhereverItIs()
    {
        // A vector of more than 512 bits, in a signature, in a body, in a call: the functions that have nothing of it are not named
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            typedef long wide __attribute__((vector_size(128)));
            __attribute__((noinline)) wide twice(wide v) { return v + v; }
            long narrow(wide *v) { return twice(*v)[0]; }
            long fine(long v) { return v + 1; }
            extern wide host(wide v);
            long asks(void) { wide v = { 1, 2, 3, 4 }; return host(v)[1]; }
            """));

        Assert.Contains(error.Problems, p => p.Function == "twice" && p.Message.Contains("<16 x i64>"));
        Assert.Contains(error.Problems, p => p.Function == "narrow" && p.Message.Contains("<16 x i64>"));
        Assert.Contains(error.Problems, p => p.Function == "asks" && p.Message.Contains("<16 x i64>"));
        Assert.DoesNotContain(error.Problems, p => p.Function == "fine");
    }

    [Fact]
    public void ReportsAnIntrinsicThatIsNotSupportedByItsName()
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            void *where(void) { return __builtin_thread_pointer(); }
            long fine(long v) { return v + 1; }
            """));

        var problem = Assert.Single(error.Problems);
        Assert.Equal("where", problem.Function);
        Assert.Contains("llvm.thread.pointer", problem.Message);
    }
}
