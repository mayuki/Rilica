using System.Reflection;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A function whose method would be more than the JIT optimizes is compiled as several methods: the blocks that one
/// block leads to and no other are a method that the function's method calls. With limits that small functions
/// are past, the programs are made of such methods, and do what they did as one method each: whatever the parts
/// are, with values in locals that are shared or each in its own, and with pointers of either width.
/// </summary>
public class MethodPartTests
{
    public static TheoryData<string, string, string, bool> Programs()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (string program in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Programs"), "*.c").Select(static file => Path.GetFileName(file)!).Order(StringComparer.Ordinal))
        {
            foreach (string triple in new[] { Clang.Triple, Clang.Triple32 })
            {
                data.Add(program, "-O0", triple, true);
                data.Add(program, "-O2", triple, true);
            }

            data.Add(program, "-O1", Clang.Triple32, false);
        }

        // (structures and variable arguments that are rewritten before the function is taken apart)
        foreach (string program in new[] { "structs.c", "varargs.c", "tail_calls.c" })
        {
            data.Add(program, "-O0", Clang.TripleAArch64, true);
            data.Add(program, "-O2", Clang.TripleAArch64, true);
        }

        return data;
    }

    private static CompiledProgram Build(
        string program, string level, string triple, bool shareLocals, int instructions, Linker.AddressModel model = Linker.AddressModel.Isolated)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Programs", program);
        return CompiledProgram.Build(File.ReadAllText(path), new CompiledProgram.Options
        {
            ClangOptions = ConformanceTests.OptionsFor(program, triple, level),
            Triple = triple,
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.ShareLocals = shareLocals;
                options.MethodLimits.Instructions = instructions;
                options.MethodLimits.LocalReferences = instructions / 2;
                options.MethodLimits.Blocks = instructions / 5;
                options.MethodLimits.CodeSize = instructions * 4;
                options.MethodLimits.SmallestPart = 12;
                options.ImportBindings["env"] =
                    new ImportBinding(typeof(ConformanceHost).Assembly.GetName().Name!, typeof(ConformanceHost).FullName!);
            },
        });
    }

    private static long[] Run(CompiledProgram program)
    {
        ConformanceHost.Take();
        program.Call("run");
        return [.. ConformanceHost.Take()];
    }

    /// <summary>The methods that are parts of functions: they have the function's name and a number.</summary>
    private static int Parts(CompiledProgram program) =>
        program.Assembly.GetTypes().Sum(static type =>
            type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Count(static method => method.Name.Contains('$', StringComparison.Ordinal)));

    [Theory]
    [MemberData(nameof(Programs))]
    public void RunsTheSameInParts(string program, string level, string triple, bool shareLocals)
    {
        using var whole = Build(program, level, triple, shareLocals, instructions: 20_000);
        long[] expected = Run(whole);
        Assert.Equal(0, Parts(whole));
        foreach (int instructions in new[] { 1500, 1000, 800, 500 })
        {
            using var parted = Build(program, level, triple, shareLocals, instructions);
            Assert.Equal(expected, Run(parted));
        }
    }

    /// <summary>With addresses of the host: what a part is handed is the place of the program's data, and no mask.</summary>
    [Theory]
    [InlineData("dispatch.c", "-O0", 1000)]
    [InlineData("dispatch.c", "-O2", 800)]
    [InlineData("relocations.c", "-O0", 800)]
    [InlineData("relocations.c", "-O2", 700)]
    public void RunsTheSameInPartsWithAddressesOfTheHost(string program, string level, int instructions)
    {
        using var whole = Build(program, level, Clang.Triple, shareLocals: true, instructions: 20_000, Linker.AddressModel.Host);
        long[] expected = Run(whole);
        Assert.Equal(0, Parts(whole));
        using var parted = Build(program, level, Clang.Triple, shareLocals: true, instructions, Linker.AddressModel.Host);
        Assert.NotEqual(0, Parts(parted));
        Assert.Equal(expected, Run(parted));
    }

    [Fact]
    public void AFunctionPastTheLimitsIsSeveralMethods()
    {
        // The loop of dispatch.c: its long cases are methods, and it is called as it was
        foreach (var (level, instructions) in new[] { ("-O0", 1000), ("-O2", 800) })
        {
            using var parted = Build("dispatch.c", level, Clang.Triple32, shareLocals: true, instructions);
            Assert.True(Parts(parted) >= 3, $"{Parts(parted)} parts at {level}");
        }
    }

    /// <summary>
    /// Blocks each of which leads to all the rest: no part of them is the most that fits but the last ones, and what is before
    /// those is still too much. One thing here is reached from everywhere (what counts an error), and so are the starts of loops.
    /// </summary>
    [Theory]
    [InlineData(Linker.AddressModel.Isolated)]
    [InlineData(Linker.AddressModel.Host)]
    public void AChainOfBlocksIsSeveralMethods(Linker.AddressModel model)
    {
        var steps = Enumerable.Range(1, 40).Select(static i => $$"""
                if ((x ^ {{i}}) % 5 == 1) { y += x * {{i}}; table[y & 15] ^= x; } else x -= y >> {{(i % 7) + 1}};
                if (y % 97 == {{i}}) goto odd;
                {{(i % 8 == 0 ? $"for (int i = 0; i < (int)(x & 7); i++) {{ y = y * 31 + table[i]; if (y % 89 == {i}) goto odd; }}" : "")}}
            """);
        string source = $$"""
            static unsigned table[16];
            unsigned run(unsigned x, unsigned y)
            {
                for (int turn = 0; turn < 3; turn++)
                {
            {{string.Join('\n', steps)}}
                    continue;
            odd:
                    y ^= x * 77 + turn;
                    table[turn] += y;
                }
                return x ^ y;
            }
            """;
        CompiledProgram Build(int instructions) => CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = ["-O1"],
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.MethodLimits.Instructions = instructions;
                options.MethodLimits.SmallestPart = 12;
            },
        });
        using var whole = Build(20_000);
        Assert.Equal(0, Parts(whole));
        using var parted = Build(1200);
        Assert.InRange(Parts(parted), 2, 8);
        for (int i = 0; i < 300; i++)
        {
            Assert.Equal(whole.Call<int>("run", i * 7919, i), parted.Call<int>("run", i * 7919, i));
        }
    }
}
