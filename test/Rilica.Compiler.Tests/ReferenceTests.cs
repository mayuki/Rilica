using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The assemblies whose types answer a program's imports, given to the compiler to look into: an import that its type
/// does not have is told then, and not by the runtime when the function that calls it is first run.
/// </summary>
public class ReferenceTests
{
    private static readonly string s_assembly = typeof(TestHost).Assembly.GetName().Name!;

    private static CompiledProgram Build(string source, Type type, bool isGiven = true) => CompiledProgram.Build(
        source,
        new CompiledProgram.Options
        {
            Compile = options =>
            {
                options.ImportBindings["env"] = new ImportBinding(type.Assembly.GetName().Name!, type.FullName!);
                if (isGiven)
                {
                    options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(type.Assembly.Location), type.Assembly.Location));
                }
            },
        });

    private const string Complete = "extern int there(int); int f(int v) { return there(v) * 2; }";
    private const string Incomplete = "extern int there(int), missing(int), hidden(int); int f(int v) { return there(v) + missing(v) + hidden(v); }";

    [Fact]
    public void AProgramWhoseImportsAreThereIsCompiled()
    {
        using var program = Build(Complete, typeof(TestHost));

        Assert.Equal(8, program.Call<int>("f", 3));
    }

    [Fact]
    public void TellsEveryImportThatItsTypeDoesNotHave()
    {
        var error = Assert.Throws<CompileException>(() => Build(Incomplete, typeof(TestHost)));

        Assert.Equal(
            $"""
            {typeof(TestHost).FullName} ({s_assembly}) has no public static method for these imports of the module 'env':
              missing (referenced by input.c)
              hidden (referenced by input.c)
            """,
            error.Message,
            ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void WithoutTheReferenceNothingIsLookedAt()
    {
        using var program = Build(Incomplete, typeof(TestHost), isGiven: false);

        Assert.Throws<MissingMethodException>(() => program.Call<int>("f", 3));
    }

    [Fact]
    public void AMethodOfAnInstanceIsNone()
    {
        var error = Assert.Throws<CompileException>(() => Build(Complete, typeof(InstanceHost)));

        Assert.Contains("there (referenced by input.c)", error.Message);
    }

    [Theory]
    [InlineData("None.Such")]
    [InlineData("Rilica.Compiler.Tests.InvisibleHost")]
    public void TellsATypeThatIsNotThere(string typeName)
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(Complete, new CompiledProgram.Options
        {
            Compile = options =>
            {
                options.ImportBindings["env"] = new ImportBinding(s_assembly, typeName);
                options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(TestHost).Assembly.Location), "tests.dll"));
            },
        }));

        Assert.Contains($"tests.dll has no public type {typeName}", error.Message);
    }

    [Fact]
    public void TellsItTogetherWithWhatIsNotCompiled()
    {
        var error = Assert.Throws<CompileException>(() => Build(Incomplete + " void g(void) { __asm__(\"i64.popcnt\"); }", typeof(TestHost)));

        Assert.Equal("g", Assert.Single(error.Problems).Function);
        Assert.Contains("i64.popcnt", error.Message);
        Assert.Contains("missing (referenced by input.c)", error.Message);
    }

    [Fact]
    public void AFileThatIsNoAssemblyIsAnError() =>
        Assert.Contains("x.dll", Assert.Throws<CompileException>(() => ReferenceAssembly.Read([1, 2, 3], "x.dll")).Message);
}

#pragma warning disable IDE1006 // The names are the imports'
/// <summary>What the programs of <see cref="ReferenceTests"/> import.</summary>
public static class TestHost
{
    public static int there(int value) => value + 1;

    internal static int hidden(int value) => value;
}

public sealed class InstanceHost
{
    public int there(int value) => value;
}

internal static class InvisibleHost
{
    public static int there(int value) => value;
}
