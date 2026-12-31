using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Rilica.IR;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>The modules of a link that LLVM links into one and optimizes as one (<c>--lto</c>).</summary>
public sealed class LinkTimeOptimizationTests : IDisposable
{
    private const string Program = "extern long scale(long); long compute(void) { return scale(14); }";
    private const string Library = "long scale(long value) { return value * 3; }";

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-lto-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string At(string name) => Path.Combine(_directory, name);

    private string Object(string name, string source)
    {
        File.WriteAllBytes(At(name), Clang.CompileToBitcode(source));
        return At(name);
    }

    private static int Rilica(params string[] arguments) => (int)typeof(CompileCommand).Assembly.EntryPoint!.Invoke(null, [arguments])!;

    /// <summary>How many bytes the code of a function's method is.</summary>
    private static int CodeSizeOf(string assembly, string function)
    {
        using var image = new PEReader(File.OpenRead(assembly));
        var metadata = image.GetMetadataReader();
        var method = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).Single(definition =>
            metadata.GetString(definition.Name) == function && metadata.GetString(metadata.GetTypeDefinition(definition.GetDeclaringType()).Name) == "F0");
        return image.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!.Length;
    }

    private static long Compute(string assemblyPath, string name)
    {
        var context = new AssemblyLoadContext(name, isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(assemblyPath)));
            using var memory = LinearMemory.Allocate(1 << 20);
            assembly.GetType($"{name}.Module")!.GetMethod("Initialize")!.Invoke(null, [memory]);
            return (long)assembly.GetType($"{name}.Exports")!.GetMethod("compute")!.Invoke(null, [])!;
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void WhatAModuleCallsOfAnotherIsCompiledAsOneWithItWhenAskedTo()
    {
        string program = Object("program.o", Program), library = Object("library.o", Library);

        Assert.Equal(0, Rilica("compile", program, library, "-o", At("apart.dll"), "--export-all"));
        Assert.Equal(0, Rilica("compile", program, library, "-o", At("whole.dll"), "--export-all", "--lto"));

        // The program is the same one; the call across the modules is a call, and is the constant it comes to once
        // LLVM has seen both
        Assert.Equal(42, Compute(At("apart.dll"), "apart"));
        Assert.Equal(42, Compute(At("whole.dll"), "whole"));
        Assert.True(CodeSizeOf(At("whole.dll"), "compute") < CodeSizeOf(At("apart.dll"), "compute"));
    }

    [Fact]
    public void AVariableOfAThreadIsOneInAllModules()
    {
        string program = Object("program.o", "extern _Thread_local long total; long add(long); long compute(void) { total = 5; add(3); return total * add(1); }");
        string library = Object("library.o", "_Thread_local long total = 1; static _Thread_local long calls[4] = { 2 }; long add(long value) { total += value; return ++calls[0]; }");
        foreach (string[] options in new[] { [], new[] { "--lto" } })
        {
            string name = $"threads{options.Length}";
            Assert.Equal(0, Rilica(["compile", program, library, "-o", At(name + ".dll"), "--export-all", "--address-model", "host", .. options]));
            var context = new AssemblyLoadContext(name, isCollectible: true);
            var compute = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(At(name + ".dll")))).GetType($"{name}.Exports")!
                .GetMethod("compute")!.CreateDelegate<Func<long>>();
            Assert.Equal((9 - 1) * 4, compute());
            Assert.Equal((9 - 1) * 6, compute());
            long ofAnother = 0;
            var other = new Thread(() => ofAnother = compute());
            other.Start();
            other.Join();
            Assert.Equal((9 - 1) * 4, ofAnother);
            context.Unload();
        }
    }

    [Fact]
    public void ALinkThatLlvmRefusesIsReportedAndNothingIsWritten()
    {
        string first = Object("first.o", Library), second = Object("second.o", "long scale(long value) { return value * 4; }");

        Assert.Equal(1, Rilica("compile", first, second, "-o", At("program.dll"), "--export-all", "--lto"));
        Assert.False(File.Exists(At("program.dll")));
    }

    [Fact]
    public void OnlyWhatIsCertainlyOfTheProgramIsLinkedByLlvm()
    {
        var program = new InputMember("program.o", Clang.CompileToBitcode(Program));
        var library = new InputMember("library.o", Clang.CompileToBitcode(Library));
        var assembly = new InputMember("entry.o", Clang.Assemble("\t.section\t.rodata.word,\"\",@\n\t.globl\tword\nword:\n\t.asciz\t\"rilica\"\n\t.size\tword, 7\n"));
        var unused = new InputMember("extra.a(unused.o)", Clang.CompileToBitcode("long unused(long value) { return value; }"));
        List<InputSource> sources =
        [
            new("entry.o", IsArchive: false, WholeArchive: true, [assembly]),
            new("program.a", IsArchive: true, WholeArchive: true, [program, library]),
            new("extra.a", IsArchive: true, WholeArchive: false, [unused]),
        ];

        var apart = InputFiles.Load(sources);
        Assert.Equal([1, 2, 1], apart.Select(static input => input.Modules.Count));

        var whole = InputFiles.Load(sources, Llvm.ModuleLoader.DefaultPasses);

        // The object of assembly is no IR, and a member of an archive that is not given whole may be no part of the
        // program: both are left as they are. The two modules of the archive given whole are one, where the first was
        Assert.Equal([1, 1, 1], whole.Select(static input => input.Modules.Count));
        Assert.Equal("entry.o", whole[0].Modules[0].Name);
        Assert.Equal("extra.a(unused.o)", whole[2].Modules[0].Name);
        var one = whole[1].Modules[0];
        Assert.Equal(InputFiles.LinkedModuleName, one.Name);
        Assert.All(new[] { "compute", "scale" }, name => Assert.False(one.Functions.Single(f => f.Name == name).IsDeclaration));
        Assert.DoesNotContain(one.Functions.Single(f => f.Name == "compute").Blocks.SelectMany(static b => b.Instructions), static i => i is CallInst);
    }

    [Theory]
    [InlineData(false, "warning(\"no processes\")")]
    [InlineData(true, "warning(\"no processes\")")]
    [InlineData(false, "section(\"dontcall-warn no processes\")")] // (as the headers of the sysroot have it)
    [InlineData(true, "section(\"dontcall-warn no processes\")")]
    public void AMarkOfAFunctionThatCannotWorkIsNotLostWhereAnotherModuleDeclaresItWithout(bool isFirst, string mark)
    {
        string plain = Object("plain.o", "int fork(void); int a(void) { return fork(); }");
        string marked = Object("marked.o", $"__attribute__(({mark})) int fork(void); int b(void) {{ return fork(); }}");
        string[] inputs = isFirst ? [marked, plain] : [plain, marked];

        Assert.Equal(0, Rilica(["compile", .. inputs, "-o", At("program.dll"), "--export-all", "--lto"]));
        Assert.Equal(1, Rilica(["compile", .. inputs, "-o", At("program.dll"), "--export-all", "--lto", "--unsupported-calls", "error"]));
    }
}
