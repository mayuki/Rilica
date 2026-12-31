using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// .NET 10's JIT for Arm64 makes one instruction of two stores side by side, and moves what computes the second before the first. Where that reads the
/// flags of the processor it is moved without what sets them (dotnet/runtime#135521). So a value that may be read from the flags is computed on its own
/// before it is stored, which the JIT does not move.
/// </summary>
public class StoredFlagTests
{
    // (what the JIT computes from the flags; each is stored behind and before what was stored just now)
    private static readonly string[] s_fromFlags =
    [
        "a == b && c < d", "a == b || c < d", "(a == b) & (c < d) & (a < d)", "(a == b && c < d) ^ 1", "-(a == b || c < d)", "(a == b && c < d) + a",
        "a % 2", "(a % 2) * 8 + b", "(a & ~b) == 0", "(a & 6) == 6", "(int)a == (int)b && (int)c < (int)d", "(int)a % 2",
        "(double)a < (double)b && c < d",
    ];

    private static readonly string[] s_others =
    [
        "p[4] == p[5]", "p[4] < b", "(p[4] & p[5]) != 0", "(p[4] & 12) != 0", "a & b", "a + b", "(p[4] == p[5]) + (p[6] < p[7])", "a % 3", "a % 8", "a / 2", "c", "a < b ? c : d",
        "p[4] + p[5]", "p[4 + (a == b && c < d)]",
    ];

    private static CompiledProgram Build(params string[] sources) => CompiledProgram.Build(sources, new CompiledProgram.Options
    {
        ClangOptions = ["-O2", "-ffp-contract=off"],
        Triple = Clang.TripleAArch64,
        Link = static options => options.AddressModel = Rilica.Linker.AddressModel.Host,
        Initialize = false,
    });

    private static string Functions(IEnumerable<string> expressions, string type) => string.Concat(expressions.Select((expression, i) =>
        $$"""
        __attribute__((noinline)) void next{{i}}({{type}} *p, {{type}} r, long a, long b, long c, long d) { p[0] = r; p[1] = {{expression}}; }
        __attribute__((noinline)) void before{{i}}({{type}} *p, {{type}} r, long a, long b, long c, long d) { p[1] = r; p[0] = {{expression}}; }

        """));

    [Theory]
    [InlineData("long")]
    [InlineData("int")]
    [InlineData("double")]
    public void AValueReadFromTheFlagsIsStoredBesideAnother(string type)
    {
        string calls = string.Concat(s_fromFlags.Select((expression, i) =>
            $$"""
            {
                volatile {{type}} right = {{expression}};
                {{type}} p[2];
                next{{i}}(p, 7, a, b, c, d);
                if (p[0] != 7 || p[1] != right) return {{(2 * i) + 1}};
                before{{i}}(p, 7, a, b, c, d);
                if (p[1] != 7 || p[0] != right) return {{(2 * i) + 2}};
            }

            """));
        using var program = Build(
            $$"""
            {{Functions(s_fromFlags, type)}}
            int check(long a, long b, long c, long d) { {{calls}} return 0; }
            """);
        Check(program);
    }

    private static void Check(CompiledProgram program)
    {
        var check = program.Type("Exports").GetMethod("check")!.CreateDelegate<Func<long, long, long, long, int>>();

        // (the fault is one of optimized code, which .NET makes of a method that has been called for a while)
        var time = Stopwatch.StartNew();
        int least = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 700 : 0;
        do
        {
            foreach (var (a, b, c, d) in (ReadOnlySpan<(long, long, long, long)>)[(1, 1, 1, 2), (1, 2, 1, 2), (1, 1, 2, 1), (-3, 3, 5, 5), (6, 7, 0, 9), (-7, -7, 1, 0), (0, 0, 0, 0)])
            {
                Assert.Equal(0, check(a, b, c, d));
            }
        }
        while (time.ElapsedMilliseconds < least);
    }

    [Theory]
    [InlineData("long")]
    [InlineData("int")]
    public void OnlySuchAValueIsComputedOnItsOwn(string type)
    {
        using var fromFlags = Build(Functions(s_fromFlags, type));
        using var others = Build(Functions(s_others, type));
        Assert.All(s_fromFlags.Index(), each => Assert.Equal((1, 1), (TakenTwice(fromFlags, $"next{each.Index}"), TakenTwice(fromFlags, $"before{each.Index}"))));
        Assert.All(s_others.Index(), each => Assert.Equal((0, 0), (TakenTwice(others, $"next{each.Index}"), TakenTwice(others, $"before{each.Index}"))));
    }

    // How many stores are of a local "and" itself, or of a number of floating point made of that
    private static int TakenTwice(CompiledProgram program, string function)
    {
        OpCode[] code = [.. MethodCode.Of(program, function).Where(static each => !each.Name!.StartsWith("conv.r"))];
        return Enumerable.Range(3, code.Length - 3).Count(at =>
            code[at].Name!.StartsWith("stind") && code[at - 1] == OpCodes.And && code[at - 2] == code[at - 3] && code[at - 2].Name!.StartsWith("ldloc"));
    }

    [Fact]
    public void ANumberMadeIntoFloatingPointIsComputedOnItsOwn()
    {
        using var program = Build(Functions(["a == b && c < d", "p[4] < p[5]"], "double"));
        Assert.Equal((1, 0), (TakenTwice(program, "next0"), TakenTwice(program, "next1")));
        Assert.Equal(0, MethodCode.Of(program, "next0").CountOf(OpCodes.Volatile, OpCodes.Stind_R8));
    }

    // What one function computes and another stores: the parameters and what the function in the other module makes of them, and what it is given
    private static readonly (string Parameters, string Value, string Given)[] s_ofTwo =
    [
        ("long x, long y", "x", "a == b && c < d, 0"), ("long x, long y", "x & y", "a == b, c < d"), ("long x, long y", "x & (y == 3)", "a == b, c"),
        ("long x, long y", "x == 0", "a & ~b, 0"), ("long x, long y", "x == y", "a & ~b, 0"), ("long x, long y", "x + y == 0", "a, b"),
        ("long x, long m", "(x & m) == m", "a, 6"), ("long x, long m", "x % m", "a, 2"), ("long x, long y", "-x == y", "a, 0"),
        ("long x, long y", "x + (y == 0)", "a, b & ~c"), ("long x, long y", "x + y", "a % 2, b"), ("long x, long y", "x < y", "a + b, 0"),
    ];

    [Theory]
    [InlineData("long")]
    [InlineData("int")]
    [InlineData("double")]
    public void AValueOfAnotherFunctionIsStoredBesideAnother(string type)
    {
        // (the JIT inlines them, as no compiler of C does over two modules)
        string of(Func<(string Parameters, string Value, string Given), int, string> text) => string.Concat(s_ofTwo.Select(text));
        using var program = Build(
            $$"""
            {{of((each, i) => $"void put{i}({type} *, long, long); long get{i}(long, long); long right{i}(long, long);\n")}}
            {{of((each, i) => $$"""
                __attribute__((noinline)) void puts{{i}}({{type}} *p, {{type}} r, long a, long b, long c, long d) { p[0] = r; put{{i}}(p, {{each.Given}}); }
                __attribute__((noinline)) void gets{{i}}({{type}} *p, {{type}} r, long a, long b, long c, long d) { p[0] = r; p[1] = get{{i}}({{each.Given}}); }

                """)}}
            int check(long a, long b, long c, long d)
            {
                {{type}} p[2];
                {{of((each, i) => $$"""
                    puts{{i}}(p, 7, a, b, c, d);
                    if (p[0] != 7 || p[1] != right{{i}}({{each.Given}})) return {{(2 * i) + 1}};
                    gets{{i}}(p, 7, a, b, c, d);
                    if (p[0] != 7 || p[1] != right{{i}}({{each.Given}})) return {{(2 * i) + 2}};

                    """)}}
                return 0;
            }
            """,
            of((each, i) =>
                $$"""
                void put{{i}}({{type}} *p, {{each.Parameters}}) { p[1] = {{each.Value}}; }
                long get{{i}}({{each.Parameters}}) { return {{each.Value}}; }
                __attribute__((noinline, optnone)) long right{{i}}({{each.Parameters}}) { return {{each.Value}}; }

                """));
        Assert.All(s_ofTwo.Index(), each => Assert.Equal((1, 1), (TakenTwice(program, $"put{each.Index}"), TakenTwice(program, $"gets{each.Index}"))));
        Check(program);
    }

    [Fact]
    public void OnlyWhatIsMadeOfAComparisonIsTakenForOneInAnotherFunction()
    {
        using var program = Build(
            """
            void compared(long *p, long x); void through(long *p, long x); void plain(long *p, long x); void number(double *p, double x); void chosen(double *p, double x);
            long isLess(long a, long b); long handedOn(long a, long b); long sum(long a, long b); long loaded(long *p);
            void calls(long *p, double *q, long a, long b, double c, double d)
            {
                compared(p, a < b); through(p, a % 2); plain(p, a + b); plain(p, p[4]); number(q, (double)(a < b)); chosen(q, a < b ? c : d);
            }
            void results(long *p, long a, long b) { p[0] = isLess(a, b); p[1] = handedOn(a, b); p[2] = sum(a, b); p[3] = loaded(p); }
            """,
            """
            void compared(long *p, long x) { p[1] = x; }
            void last(long *p, long x);
            void through(long *p, long x) { last(p, x + 1); }
            void plain(long *p, long x) { p[1] = x; }
            void number(double *p, double x) { p[1] = x; }
            void chosen(double *p, double x) { p[1] = x; }
            long isLess(long a, long b) { return a < b; }
            long sum(long a, long b) { return a + b; }
            long loaded(long *p) { return p[p[0] < p[1]]; }
            """,
            """
            long isLess(long a, long b);
            void last(long *p, long x) { p[1] = x; }
            long handedOn(long a, long b) { return isLess(b, a) + 1; }
            """);
        Assert.Equal((1, 1, 0), (TakenTwice(program, "compared"), TakenTwice(program, "last"), TakenTwice(program, "plain")));
        Assert.Equal(2, TakenTwice(program, "results"));
        Assert.Equal(0, MethodCode.Of(program, "number").CountOf(OpCodes.Volatile, OpCodes.Stind_R8));
        Assert.Equal(1, MethodCode.Of(program, "chosen").CountOf(OpCodes.Volatile, OpCodes.Stind_R8));
    }

    /// <summary>Of a function that gives two values in registers (<c>ResultsInRegisters</c>), which the JIT inlines, either may be a comparison.</summary>
    [Fact]
    public void ComparisonsThatOneFunctionGivesAreStoredBesideEachOther()
    {
        using var program = Build(
            """
            struct both { long first, second; };
            __attribute__((noinline)) static struct both compared(long a, long b, long c, long d) { return (struct both){ a == b && c < d, a % 2 }; }
            __attribute__((noinline)) static struct both computed(long a, long b, long c, long d) { return (struct both){ a + b, c * d }; }
            __attribute__((noinline)) void compares(long *p, long a, long b, long c, long d) { struct both r = compared(a, b, c, d); p[0] = r.first; p[1] = r.second; }
            __attribute__((noinline)) void computes(long *p, long a, long b, long c, long d) { struct both r = computed(a, b, c, d); p[0] = r.first; p[1] = r.second; }
            int check(long a, long b, long c, long d)
            {
                volatile long first = a == b && c < d, second = a % 2;
                long p[2];
                compares(p, a, b, c, d);
                if (p[0] != first || p[1] != second) return 1;
                computes(p, a, b, c, d);
                return p[0] != a + b || p[1] != c * d ? 2 : 0;
            }
            """);
        Assert.Equal(typeof(UInt128), program.Type("F0").GetMethod("compared")!.ReturnType);

        // (in the function that gives them: its callers have a local then)
        Assert.Equal((2, 0), (TakenTwice(program, "compared"), TakenTwice(program, "computed")));
        Check(program);
    }

    /// <summary>A pointer that holds one of two functions is a comparison with one of them, and two calls that the JIT inlines.</summary>
    [Fact]
    public void WhatEitherOfTwoFunctionsGivesIsTakenForAComparison()
    {
        using var program = Build(
            """
            extern long (*compares)(long, long), (*computes)(long, long);
            void compared(long *p, long a, long b) { p[1] = compares(a, b); }
            void computed(long *p, long a, long b) { p[1] = computes(a, b); }
            """,
            """
            static long isLess(long a, long b) { return a < b; }
            static long sum(long a, long b) { return a + b; }
            static long product(long a, long b) { return a * b; }
            long (*compares)(long, long) = sum, (*computes)(long, long) = sum;
            void choose(void) { compares = isLess; computes = product; }
            """);
        Assert.Equal(2, MethodCode.Of(program, "compared").CountOf(OpCodes.Call));
        Assert.Equal((1, 0), (TakenTwice(program, "compared"), TakenTwice(program, "computed")));
    }

    [Fact]
    public void AValueThatWasReadBeforeIsNotTakenTwice()
    {
        // (what is written to a local takes the place of its one use only)
        using var program = Build("void both(long *p, long a, long b, long c, long d) { long x = a == b && c < d; p[0] = x; p[1] = x; }");
        Assert.Equal(1, TakenTwice(program, "both"));
    }
}
