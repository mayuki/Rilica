using Rilica.Llvm;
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

    /// <summary>Where a jump goes that is not compiled is not known to the compiler: what is behind it is looked at all the same.</summary>
    [Fact]
    public void ReportsWhatIsBehindAJumpThatIsNotSupported()
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            long jumps(long v)
            {
                __asm__ goto("unknown.jump %l1" : : "r"(v) : : there);
                return v;
            there:
                __asm__("i64.popcnt" : "=r"(v) : "0"(v));
                return v;
            }
            """));

        Assert.Contains(error.Problems, static p => p.Message.Contains("CallBr"));
        Assert.Contains(error.Problems, static p => p.Message.Contains("i64.popcnt"));
        Assert.Equal(2, error.Problems.Count);
    }

    [Fact]
    public void ReportsATypeThatIsNotSupportedWhereverItIs()
    {
        // A number of 8 bits for the exponent and 7 for the digits, in a signature, in a body, in a call: the functions that
        // have nothing of it are not named
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            __attribute__((noinline)) __bf16 same(__bf16 v) { return v; }
            void moves(__bf16 *to, __bf16 *from) { *to = same(*from); }
            long fine(long v) { return v + 1; }
            extern long host(__bf16 v);
            long asks(__bf16 *v) { return host(*v); }
            """,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64, ClangOptions = ["-march=armv8.2-a+bf16"] }));

        Assert.Contains(error.Problems, p => p.Function == "same" && p.Message.Contains("bfloat"));
        Assert.Contains(error.Problems, p => p.Function == "moves" && p.Message.Contains("bfloat"));
        Assert.Contains(error.Problems, p => p.Function == "asks" && p.Message.Contains("bfloat"));
        Assert.DoesNotContain(error.Problems, p => p.Function == "fine");
    }

    [Fact]
    public void ReportsAVectorOfSuchATypeWhoseKindsAreAskedFor()
    {
        var module = ModuleLoader.Load(
            """
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            define <4 x i1> @kinds(<4 x bfloat> %v) {
              %is = call <4 x i1> @llvm.is.fpclass.v4bf16(<4 x bfloat> %v, i32 3)
              ret <4 x i1> %is
            }
            declare <4 x i1> @llvm.is.fpclass.v4bf16(<4 x bfloat>, i32 immarg)
            """u8.ToArray(),
            "kinds.ll");
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build([module]));
        Assert.Contains(error.Problems, p => p.Function == "kinds" && p.Message.Contains("bfloat"));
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

    [Theory]
    [InlineData(Clang.Triple, "-O0")]
    [InlineData(Clang.Triple, "-O2")]
    [InlineData(Clang.Triple32, "-O2")]
    public void ReportsTheLandingPadsOfExceptionsByTheirName(string triple, string optimization)
    {
        // A destructor that runs as an exception passes, and code that takes one: for WebAssembly
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            struct guard { ~guard(); long value; };
            extern "C" long may_throw(long);
            extern "C" long passes(long v) { guard g{v}; return may_throw(v) + g.value; }
            extern "C" long takes(long v) { try { return may_throw(v); } catch (...) { return 1; } }
            extern "C" long fine(long v) { return may_throw(v) + 1; }
            """,
            new CompiledProgram.Options { Triple = triple, ClangOptions = ["-xc++", "-fexceptions", "-fcxx-exceptions", optimization] }));

        Assert.All(error.Problems, static p => Assert.Contains(p.Function, new[] { "passes", "takes" }));
        Assert.Contains(error.Problems, static p => p.Function == "passes" && p.Message.StartsWith("the instruction 'landingpad' is not supported: ", StringComparison.Ordinal));
        Assert.Contains(error.Problems, static p => p.Function == "takes" && p.Message.StartsWith("the instruction 'landingpad' is not supported: ", StringComparison.Ordinal));
        Assert.All(error.Problems, static p => Assert.Matches("^the instruction '(landingpad|resume)' is not supported: .* aarch64-unknown-linux-musl only$", p.Message));
    }
}
