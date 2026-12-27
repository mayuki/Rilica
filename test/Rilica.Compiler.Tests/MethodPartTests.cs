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
    [InlineData("variable_frames.c", "-O0", 1400)]
    [InlineData("variable_frames.c", "-O2", 1200)]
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

        // One whose frame has a size that is known only when it runs is no other in this
        using var variable = Build("variable_frames.c", "-O2", Clang.Triple32, shareLocals: true, instructions: 1000);
        Assert.NotEqual(0, Parts(variable));
    }
}
