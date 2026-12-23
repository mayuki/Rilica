using System.Reflection;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The methods of a program's functions say what the JIT is to inline: a small function and one with a single
/// call are to be inlined, one the program says not to inline never is, and the rest is the JIT's to choose.
/// </summary>
public class InliningTests
{
    // Each in a file of its own, so that the C compiler leaves the calls
    private const string Library = """
        long add3(long a) { return a + 3; }
        __attribute__((noinline)) long never(long a) { return a + 4; }
        __attribute__((cold)) long seldom(long a) { return a + 5; }
        long once(long a, long *t) { t[0] += a; t[1] ^= t[0] * 3; t[2] -= t[1] >> 2; t[3] += t[2] & a; t[4] |= t[3] + 1; t[5] += t[4] * a; return t[5] + t[0]; }
        long twice(long a, long *t) { t[0] -= a; t[1] ^= t[0] * 5; t[2] += t[1] >> 3; t[3] -= t[2] & a; t[4] |= t[3] + 2; t[5] -= t[4] * a; return t[5] + t[1]; }
        long pointed(long a, long *t) { t[0] += a; t[1] ^= t[0] * 7; t[2] -= t[1] >> 1; t[3] += t[2] | a; t[4] &= t[3] + 3; t[5] += t[4] * a; return t[5] + t[2]; }
        long down(long a, long *t) { if (a <= 0) return 0; long below = down(a - 1, t); t[a & 7] += below; return below + t[(a + 1) & 7]; }
        long (*pointer)(long, long *) = pointed;
        """;

    private const string Callers = """
        extern long add3(long), never(long), seldom(long), down(long, long *);
        extern long once(long, long *), twice(long, long *), pointed(long, long *);
        extern long (*pointer)(long, long *);
        long table[8];
        long first(long a) { return add3(a) + never(a) + seldom(a) + once(a, table) + twice(a, table) + pointed(a, table); }
        long second(long a) { return add3(a) * 2 + twice(a, table) + pointer(a, table) + down(a, table) + down(a + 1, table); }
        """;

    private const MethodImplAttributes Inlining = MethodImplAttributes.AggressiveInlining | MethodImplAttributes.NoInlining;

    private static CompiledProgram Build(Action<CompilerOptions>? compile = null, StateMode state = StateMode.Static) =>
        CompiledProgram.Build([Library, Callers], new CompiledProgram.Options
        {
            ClangOptions = ["-O2"],
            // The host calls these two; what it can call has a copy that is not inlined
            Link = options =>
            {
                options.ExportAllFunctions = false;
                options.Exports.AddRange(["first", "second"]);
            },
            Compile = options =>
            {
                options.StateMode = state;
                compile?.Invoke(options);
            },
        });

    private static MethodInfo Method(CompiledProgram program, string function) => program.Type("F0").GetMethod(function)!;

    private static MethodImplAttributes Flags(CompiledProgram program, string function) =>
        Method(program, function).MethodImplementationFlags & Inlining;

    private static int CodeSize(CompiledProgram program, string function) =>
        Method(program, function).GetMethodBody()!.GetILAsByteArray()!.Length;

    [Theory]
    [InlineData(StateMode.Static)]
    [InlineData(StateMode.Instance)]
    public void TheMethodsSayWhatToInline(StateMode state)
    {
        using var program = Build(state: state);

        // (what the sizes are taken to be)
        Assert.InRange(CodeSize(program, "add3"), 1, 100);
        Assert.InRange(CodeSize(program, "once"), 101, 1000);
        Assert.InRange(CodeSize(program, "twice"), 101, 1000);
        Assert.InRange(CodeSize(program, "down"), 1, 100);

        Assert.Equal(MethodImplAttributes.AggressiveInlining, Flags(program, "add3"));
        Assert.Equal(MethodImplAttributes.AggressiveInlining, Flags(program, "once"));
        // Two calls, an address that is taken, a call of itself: the JIT's to choose
        Assert.Equal(default, Flags(program, "twice"));
        Assert.Equal(default, Flags(program, "pointed"));
        Assert.Equal(default, Flags(program, "down"));
        // What the program says of them
        Assert.Equal(MethodImplAttributes.NoInlining, Flags(program, "never"));
        Assert.Equal(MethodImplAttributes.NoInlining, Flags(program, "seldom"));
    }

    [Fact]
    public void AProgramRunsTheSameWithAndWithoutIt()
    {
        long[] expected = [];
        foreach (bool enabled in (bool[])[false, true])
        {
            using var program = Build(options => options.Inlining.Enabled = enabled);
            long[] results = [program.Call<long>("first", 5L), program.Call<long>("second", 7L), program.Call<long>("first", -3L)];
            if (!enabled)
            {
                expected = results;
                foreach (string function in (string[])["add3", "once", "never", "seldom"])
                {
                    Assert.Equal(default, Flags(program, function));
                }
            }
            else
            {
                Assert.Equal(expected, results);
            }
        }
    }

    [Fact]
    public void TheSizesAreTheOptions()
    {
        using var program = Build(options =>
        {
            options.Inlining.Small = 0;
            options.Inlining.OneCall = 0;
        });

        Assert.Equal(default, Flags(program, "add3"));
        Assert.Equal(default, Flags(program, "once"));
        Assert.Equal(MethodImplAttributes.NoInlining, Flags(program, "never"));
    }
}
