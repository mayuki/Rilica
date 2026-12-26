using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Calls that must be tail calls (<c>musttail</c>): the caller's frame is given up before the callee runs. (What a chain
/// of such calls computes is checked by the conformance program <c>tail_calls.c</c>; here is what C for the host cannot
/// say, and what the methods look like.)
/// </summary>
public class TailCallTests
{
    // A chain of so many calls takes at least 16 MB of a thread's stack where the frames stay: no thread here has that
    private const int Far = 1_000_000;

    private const string AArch64 = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private const string Wasm64 = """
        target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm64-unknown-unknown"

        """;

    private static CompiledProgram.Options OptionsOf(AddressModel model, string triple = Clang.TripleAArch64) => new()
    {
        ClangOptions = triple == Clang.TripleAArch64 ? ["-O1"] : ["-O1", "-mtail-call"],
        Triple = triple,
        Link = options => options.AddressModel = model,
        Compile = static options => options.ImportBindings["env"] =
            new ImportBinding(typeof(TailCallHost).Assembly.GetName().Name!, typeof(TailCallHost).FullName!),
    };

    private static CompiledProgram BuildIr(string ir, AddressModel model) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(ir), "input.ll")], OptionsOf(model));

    public static TheoryData<string, AddressModel> Models() => new()
    {
        { AArch64, AddressModel.Isolated },
        { AArch64, AddressModel.Host },
        { Wasm64, AddressModel.Isolated },
        { Wasm64, AddressModel.Host },
    };

    [Theory]
    [MemberData(nameof(Models))]
    public void AFunctionPassesItsVariableArgumentsOn(string target, AddressModel model)
    {
        // (what the last of them reads of it is in the test below)
        using var program = BuildIr(target +
            """
            define i64 @first(i64 %n, ...) noinline {
              %end = icmp eq i64 %n, 0
              br i1 %end, label %last, label %next
            last:
              %a = musttail call i64 (i64, ...) @sum(i64 %n, ...)
              ret i64 %a
            next:
              %m = sub i64 %n, 1
              %b = musttail call i64 (i64, ...) @first(i64 %m, ...)
              ret i64 %b
            }
            define i64 @sum(i64 %n, ...) noinline {
              ret i64 77
            }
            define i64 @run(i64 %n) {
              %r = call i64 (i64, ...) @first(i64 %n, i64 5, i64 6)
              ret i64 %r
            }
            """, model);
        Assert.Equal(77, program.Call<long>("run", (long)Far));
    }

    [Theory]
    [InlineData(Clang.TripleAArch64, AddressModel.Isolated)]
    [InlineData(Clang.TripleAArch64, AddressModel.Host)]
    [InlineData(Clang.Triple, AddressModel.Isolated)]
    [InlineData(Clang.Triple, AddressModel.Host)]
    public void WhatIsPassedOnIsReadByTheLast(string triple, AddressModel model)
    {
        // C has no way to pass variable arguments on, and an assembly-like thunk in IR has no way to read them: the
        // thunk is linked with a function of C that does
        string target = triple == Clang.TripleAArch64 ? AArch64 : Wasm64;
        var options = OptionsOf(model, triple);
        using var program = CompiledProgram.Build(
            [
                ModuleLoader.Load(Encoding.UTF8.GetBytes(target +
                    """
                    declare i64 @sum(i32, ...)
                    @through = global ptr @sum
                    define i64 @thunk(i32 %n, ...) noinline {
                      %r = musttail call i64 (i32, ...) @sum(i32 %n, ...)
                      ret i64 %r
                    }
                    define i64 @pointed(i32 %n, ...) noinline {
                      %f = load ptr, ptr @through
                      %r = musttail call i64 (i32, ...) %f(i32 %n, ...)
                      ret i64 %r
                    }
                    """), "input.ll"),
                Clang.CompileToModule(
                    """
                    long long sum(int n, ...)
                    {
                        __builtin_va_list list;
                        __builtin_va_start(list, n);
                        long long s = 0;
                        for (int i = 0; i < n; i++) s = s * 10 + (i & 1 ? (long long)__builtin_va_arg(list, double) : __builtin_va_arg(list, int));
                        __builtin_va_end(list);
                        return s;
                    }
                    extern long long thunk(int n, ...), pointed(int n, ...);
                    long long run(void) { return thunk(4, 1, 2.0, 3, 4.0) * 10000 + pointed(3, 5, 6.0, 7); }
                    """, triple, options.ClangOptions),
            ],
            options);
        Assert.Equal(1234_0567, program.Call<long>("run"));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void ResultsAndArgumentsOfManyKindsGoThroughAChain(string target, AddressModel model)
    {
        using var program = BuildIr(target +
            """
            @table = global [2 x ptr] [ptr @three, ptr @three_too]

            ; A result in memory, by a call through a pointer
            define { i64, i64, i64 } @three(i64 %n, i64 %a, i64 %b, i64 %c) noinline {
              %end = icmp eq i64 %n, 0
              br i1 %end, label %last, label %next
            last:
              %r0 = insertvalue { i64, i64, i64 } poison, i64 %a, 0
              %r1 = insertvalue { i64, i64, i64 } %r0, i64 %b, 1
              %r2 = insertvalue { i64, i64, i64 } %r1, i64 %c, 2
              ret { i64, i64, i64 } %r2
            next:
              %m = sub i64 %n, 1
              %i = and i64 %n, 1
              %p = getelementptr ptr, ptr @table, i64 %i
              %f = load ptr, ptr %p
              %d = add i64 %a, %n
              %r = musttail call { i64, i64, i64 } %f(i64 %m, i64 %b, i64 %c, i64 %d)
              ret { i64, i64, i64 } %r
            }
            define { i64, i64, i64 } @three_too(i64 %n, i64 %a, i64 %b, i64 %c) noinline {
              %r = musttail call { i64, i64, i64 } @three(i64 %n, i64 %a, i64 %b, i64 %c)
              ret { i64, i64, i64 } %r
            }
            define i64 @run_three(i64 %n) {
              %r = call { i64, i64, i64 } @three(i64 %n, i64 1, i64 2, i64 3)
              %a = extractvalue { i64, i64, i64 } %r, 0
              %b = extractvalue { i64, i64, i64 } %r, 1
              %c = extractvalue { i64, i64, i64 } %r, 2
              %ab = xor i64 %a, %b
              %abc = add i64 %ab, %c
              ret i64 %abc
            }

            ; Vectors, more than there are registers for, and an array of numbers
            define <4 x i32> @turn(i64 %n, <4 x i32> %a, <4 x i32> %b, <4 x i32> %c, <4 x i32> %d, <4 x i32> %e, <4 x i32> %f, <4 x i32> %g, <4 x i32> %h, <4 x i32> %i, [2 x double] %z) noinline {
              %end = icmp eq i64 %n, 0
              br i1 %end, label %last, label %next
            last:
              %z0 = extractvalue [2 x double] %z, 0
              %zi = fptosi double %z0 to i32
              %r0 = insertelement <4 x i32> %a, i32 %zi, i32 3
              ret <4 x i32> %r0
            next:
              %m = sub i64 %n, 1
              %x0 = extractvalue [2 x double] %z, 0
              %x1 = extractvalue [2 x double] %z, 1
              %y = fadd double %x0, 1.0
              %z1 = insertvalue [2 x double] poison, double %x1, 0
              %z2 = insertvalue [2 x double] %z1, double %y, 1
              %j = add <4 x i32> %a, %i
              %r = musttail call <4 x i32> @turn(i64 %m, <4 x i32> %b, <4 x i32> %c, <4 x i32> %d, <4 x i32> %e, <4 x i32> %f, <4 x i32> %g, <4 x i32> %h, <4 x i32> %i, <4 x i32> %j, [2 x double] %z2)
              ret <4 x i32> %r
            }
            define i32 @run_turn(i64 %n) {
              %v = insertelement <4 x i32> <i32 1, i32 2, i32 3, i32 4>, i32 7, i32 0
              %w = insertelement <4 x i32> <i32 5, i32 6, i32 7, i32 8>, i32 9, i32 1
              %r = call <4 x i32> @turn(i64 %n, <4 x i32> %v, <4 x i32> %w, <4 x i32> %v, <4 x i32> %w, <4 x i32> %v, <4 x i32> %w, <4 x i32> %v, <4 x i32> %w, <4 x i32> %v, [2 x double] [double 1.0, double 2.0])
              %a = extractelement <4 x i32> %r, i32 0
              %b = extractelement <4 x i32> %r, i32 1
              %d = extractelement <4 x i32> %r, i32 3
              %ab = xor i32 %a, %b
              %abd = add i32 %ab, %d
              ret i32 %abd
            }
            """, model);

        long a = 1, b = 2, c = 3;
        for (long n = Far; n > 0; n--)
        {
            (a, b, c) = (b, c, a + n);
        }

        Assert.Equal((a ^ b) + c, program.Call<long>("run_three", (long)Far));

        int[] first = [7, 5, 7, 5, 7, 5, 7, 5, 7], second = [2, 9, 2, 9, 2, 9, 2, 9, 2];
        double z0 = 1, z1 = 2;
        for (long n = Far; n > 0; n--)
        {
            first = [.. first[1..], first[0] + first[8]];
            second = [.. second[1..], second[0] + second[8]];
            (z0, z1) = (z1, z0 + 1);
        }

        Assert.Equal((first[0] ^ second[0]) + (int)z0, program.Call<int>("run_turn", (long)Far));
    }

    [Theory]
    [InlineData(Clang.TripleAArch64, AddressModel.Isolated)]
    [InlineData(Clang.TripleAArch64, AddressModel.Host)]
    [InlineData(Clang.Triple, AddressModel.Isolated)]
    [InlineData(Clang.Triple, AddressModel.Host)]
    public void VariablesOfASizeKnownOnlyAtRunTimeAreGivenUpToo(string triple, AddressModel model)
    {
        using var program = CompiledProgram.Build(
            """
            static void (*volatile change)(char *, int);
            static void fill(char *p, int n) { for (int i = 0; i < 100; i++) p[i] = (char)(n + i); }
            static __attribute__((noinline)) long long sum(int n, long long s)
            {
                if (n == 0) return s;
                char bytes[100 + n % 50];
                change(bytes, n);
                __attribute__((musttail)) return sum(n - 1, s + bytes[99]);
            }
            long long run(int n) { change = fill; return sum(n, 0); }
            """,
            OptionsOf(model, triple));

        long expected = 0;
        for (int n = Far; n > 0; n--)
        {
            // (a char is signed for WebAssembly, and is not on AArch64)
            expected += triple == Clang.TripleAArch64 ? (byte)(n + 99) : (sbyte)(n + 99);
        }

        Assert.Equal(expected, program.Call<long>("run", Far));
    }

    private const string Callers = """
        long long g(long long v);
        extern long long host(long long v);
        long long must(long long v) { __attribute__((musttail)) return g(v + 1); }
        long long may(long long v) { return g(v + 1); }
        long long asks(long long v) { __attribute__((musttail)) return host(v + 1); }
        """;

    private const string Callee = "long long g(long long v) { return v * 3; }";

    [Theory]
    [InlineData(Clang.TripleAArch64)]
    [InlineData(Clang.Triple)]
    public void OnlyWhatMustBeATailCallHasThePrefix(string triple)
    {
        // The JIT inlines no method that has it, so a call that is only allowed to be one goes without
        using var program = CompiledProgram.Build([Callers, Callee], OptionsOf(AddressModel.Host, triple));
        var must = MethodCode.Of(program, "must");
        int tail = Array.IndexOf(must, OpCodes.Tailcall);
        Assert.Equal([OpCodes.Tailcall, OpCodes.Call, OpCodes.Ret], must[tail..]);
        Assert.DoesNotContain(OpCodes.Tailcall, MethodCode.Of(program, "may"));
        Assert.Equal(33, program.Call<long>("must", 10L));
        Assert.Equal(33, program.Call<long>("may", 10L));

        // The host's code does not go on with the chain
        Assert.DoesNotContain(OpCodes.Tailcall, MethodCode.Of(program, "asks"));
        Assert.Equal(1011, program.Call<long>("asks", 10L));
    }

    [Fact]
    public void WhatMakesATailCallIsNotToBeInlined()
    {
        var options = OptionsOf(AddressModel.Host);
        options.Link = static options =>
        {
            options.ExportAllFunctions = false;
            options.Exports.AddRange(["outer"]);
        };
        using var program = CompiledProgram.Build([Callers, Callee, "extern long long must(long long), may(long long); long long outer(long long v) { return must(v) + may(v); }"], options);
        const MethodImplAttributes Inlining = MethodImplAttributes.AggressiveInlining | MethodImplAttributes.NoInlining;
        MethodImplAttributes FlagsOf(string function) => program.Type("F0").GetMethod(function)!.MethodImplementationFlags & Inlining;
        Assert.Equal(MethodImplAttributes.NoInlining, FlagsOf("must"));
        Assert.Equal(MethodImplAttributes.AggressiveInlining, FlagsOf("may"));
        Assert.Equal(MethodImplAttributes.AggressiveInlining, FlagsOf("g"));
    }

    [Fact]
    public void ReportsAStructureThatWouldBeInTheFrameThatIsGivenUp()
    {
        // For WebAssembly a structure by value is a copy in the caller's frame, which LLVM's own back end refuses too
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            """
            struct three { long long a, b, c; };
            __attribute__((noinline)) long long last(int n, struct three t) { return t.a + n; }
            long long passes(int n, struct three t) { t.a += n; __attribute__((musttail)) return last(n, t); }
            long long fine(int n, struct three t) { return last(n, t); }
            """,
            OptionsOf(AddressModel.Isolated, Clang.Triple)));
        var problem = Assert.Single(error.Problems);
        Assert.Equal("passes", problem.Function);
        Assert.Contains("musttail", problem.Message);
        Assert.Contains("byval", problem.Message);
    }

    [Theory]
    [InlineData(UnsupportedCalls.Warn)]
    [InlineData(UnsupportedCalls.Error)]
    [InlineData(UnsupportedCalls.Ignore)]
    public void TellsOfAVariableWhoseAddressGoesToTheCallee(UnsupportedCalls calls)
    {
        // For AArch64 clang makes a copy of the structure, a variable of the caller, and passes its address (clang 22):
        // the callee reads what is left of it, natively as well
        const string Source = """
            struct three { long long a, b, c; };
            __attribute__((noinline)) long long last(int n, struct three t) { return t.a + n; }
            long long passes(int n, struct three t) { t.a += n; __attribute__((musttail)) return last(n, t); }
            long long inside(int n, long long *p) { long long v[4] = { n }; __attribute__((musttail)) return inside(n + 1, &v[2]); }
            long long fine(int n, long long *p) { p[1] = n; __attribute__((musttail)) return inside(n, p + 1); }
            """;
        var log = new WarningLog();
        var options = OptionsOf(AddressModel.Host);
        options.ClangOptions = ["-O0", "-g", "-Wno-return-stack-address"];
        options.Log = log;
        options.Compile = options => options.UnsupportedCalls = calls;
        if (calls == UnsupportedCalls.Error)
        {
            var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(Source, options));
            Assert.Equal(["inside", "passes"], error.Problems.Select(static problem => problem.Function).Order());
            Assert.All(error.Problems, static problem => Assert.Contains("musttail", problem.Message));
            return;
        }

        using var program = CompiledProgram.Build(Source, options);
        if (calls == UnsupportedCalls.Ignore)
        {
            Assert.Empty(log.Messages);
            return;
        }

        Assert.Equal(2, log.Messages.Count);
        Assert.Matches(@"^passes \(.*input\.c:3\) .*variable of its own.*musttail", log.Messages[0]);
        Assert.Matches(@"^inside \(.*input\.c:4\) .*variable of its own.*musttail", log.Messages[1]);
    }
}

/// <summary>What the programs of <see cref="TailCallTests"/> import.</summary>
public static class TailCallHost
{
    public static long host(long value) => value + 1000;
}
