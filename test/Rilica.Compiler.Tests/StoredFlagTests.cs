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
        "a == b", "a < b", "(a & b) != 0", "(a & 12) != 0", "a & b", "a + b", "(a == b) + (c < d)", "a % 3", "a % 8", "a / 2", "c", "a < b ? c : d", "p[4] + p[5]",
    ];

    private static CompiledProgram Build(string source) => CompiledProgram.Build(source, new CompiledProgram.Options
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

        // How many stores are of a local "and" itself
        static int TakenTwice(CompiledProgram program, string function)
        {
            var code = MethodCode.Of(program, function);
            return Enumerable.Range(3, code.Length - 3).Count(at =>
                (code[at] == OpCodes.Stind_I8 || code[at] == OpCodes.Stind_I4) && code[at - 1] == OpCodes.And && code[at - 2] == code[at - 3] && code[at - 2].Name!.StartsWith("ldloc"));
        }
    }

    [Fact]
    public void ANumberOfFloatingPointIsStoredWhereItIs()
    {
        using var program = Build(Functions(["a == b && c < d", "a < b"], "double"));
        Assert.Equal(1, MethodCode.Of(program, "next0").CountOf(OpCodes.Volatile, OpCodes.Stind_R8));
        Assert.Equal(0, MethodCode.Of(program, "next1").CountOf(OpCodes.Volatile, OpCodes.Stind_R8));
    }
}
