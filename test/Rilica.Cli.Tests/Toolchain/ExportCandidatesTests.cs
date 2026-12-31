using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Which functions a library defines for others.</summary>
public sealed class ExportCandidatesTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    private ExportCandidates Of(params string[] files) => ExportCandidates.Of(
        [.. files.Select(file => InputSource.Read(_commandLine.At(file), wholeArchive: false))],
        new Llvm.AssemblyOptions(Compiler.Compiler.IsCompiled, HasModuleLevel: true));

    [Fact]
    public void AreTheFunctionsThatALinkerWouldShow()
    {
        // (at -O0, where an alias of a function of the file alone does not take that one's place)
        string input = _commandLine.Compile("all.o",
            """
            #define VISIBLE(kind) __attribute__((visibility(#kind)))
            extern int declared(int);
            int plain(int x) { return declared(x); }
            __attribute__((weak)) int weak(int x) { return x; }
            VISIBLE(protected) int protected(int x) { return x; }
            VISIBLE(hidden) int hidden(int x) { return x; }
            VISIBLE(internal) int internal(int x) { return x; }
            static int own(int x) { return x + 1; }
            int alias(int) __attribute__((alias("own")));
            int weak_alias(int) __attribute__((weak, alias("plain")));
            VISIBLE(hidden) int hidden_alias(int) __attribute__((alias("plain")));
            VISIBLE(default) int alias_of_hidden(int) __attribute__((alias("hidden")));
            int data = 1;
            extern int alias_of_data __attribute__((alias("data")));
            static int own_data = 2;
            int *address(void) { return &own_data; }
            """,
            "-O0");

        var candidates = Of(input);

        Assert.Equal(
            [("address", false), ("alias", true), ("alias_of_hidden", true), ("plain", false), ("protected", false), ("weak", false), ("weak_alias", true)],
            candidates.Names.Select(static candidate => (candidate.Name, candidate.IsAlias)).Order());
        Assert.Equal(
            [(ExportCandidates.Data, 2), (ExportCandidates.Hidden, 3), (ExportCandidates.Local, 1)],
            candidates.LeftOut.Select(static reason => (reason.Key, reason.Value)));
    }

    [Fact]
    public void AreNotWhatTheDeclarationOfAnotherFileHides()
    {
        _commandLine.Compile("definitions.o", "int inner(void) { return 1; } int outer(void) { return 2; }");
        _commandLine.Compile("uses.o", "__attribute__((visibility(\"hidden\"))) int inner(void); int uses(void) { return inner(); }");

        Assert.Equal(["outer", "uses"], Of("definitions.o", "uses.o").Names.Select(static candidate => candidate.Name));
    }

    [Fact]
    public void AreNotTheCopiesThatEachFileHas()
    {
        File.WriteAllBytes(_commandLine.At("inline.o"), Clang.Run(
            "inline int copied(int x) { return x; } int (*pointer)(int) = copied; int shown() { return 1; }",
            "inline.cc", ["-flto=full"], Clang.TripleAArch64));

        var candidates = Of("inline.o");

        Assert.Equal(["_Z5shownv"], candidates.Names.Select(static candidate => candidate.Name));
        Assert.Equal(1, candidates.LeftOut[ExportCandidates.Inline]);
    }

    [Fact]
    public void AreNotFunctionsOfMachineCode()
    {
        File.WriteAllBytes(_commandLine.At("code.o"), Clang.Run(
            ".globl answer\n.type answer, %function\nanswer: mov w0, #42\nret\nlocal: ret\n", "code.S", [], Clang.TripleAArch64));
        string mixed = _commandLine.Compile("mixed.o", "__asm__(\".globl other\\n.type other, %function\\nother: ret\"); int c(void) { return 1; }");

        var candidates = Of("code.o", mixed);

        Assert.Equal(["c"], candidates.Names.Select(static candidate => candidate.Name));
        Assert.Equal(2, candidates.LeftOut[ExportCandidates.MachineCode]);
    }

    [Fact]
    public void SayWhichFileTheyAreFromAndAreThereOnce()
    {
        string archive = _commandLine.Archive("libtwo.a",
            _commandLine.Compile("one.o", "__attribute__((weak)) int f(void) { return 1; }"),
            _commandLine.Compile("two.o", "int f(void) { return 2; } int g(void) { return 3; }"));

        var candidates = Of(archive);

        Assert.Equal(["f", "g"], candidates.Names.Select(static candidate => candidate.Name));
        Assert.EndsWith("libtwo.a(one.o)", candidates.Names[0].Origin);
        Assert.EndsWith("libtwo.a(two.o)", candidates.Names[1].Origin);
    }

    [Fact]
    public void AreThoseThatTheLinkTakes()
    {
        const string hidden = "__attribute__((visibility(\"hidden\"))) ";
        string first = _commandLine.Archive("libfirst.a", _commandLine.Compile("first.o", hidden + "int foo(void) { return 1; } int bar(void) { return 1; }"));
        string second = _commandLine.Archive("libsecond.a", _commandLine.Compile("second.o", "int foo(void) { return 2; } int bar(void) { return 2; }"));
        string[] NamesOf(params string[] files) => [.. Of(files).Names.Select(static candidate => $"{candidate.Name} {candidate.Origin.Split('/', '\\')[^1]}").Order()];

        Assert.Equal(["bar libfirst.a(first.o)"], NamesOf(first, second));
        Assert.Equal(["bar libsecond.a(second.o)", "foo libsecond.a(second.o)"], NamesOf(second, first));

        // An object goes before every archive, and of two objects a definition that is not weak
        Assert.Equal(["bar second.o", "foo second.o"], NamesOf(first, "second.o"));
        Assert.Equal(["bar second.o"], NamesOf(_commandLine.Compile("weak.o", hidden + "__attribute__((weak)) int foo(void) { return 3; } __attribute__((weak)) int bar(void) { return 3; }"), "second.o"));
        Assert.Equal(["bar second.o"], NamesOf("second.o", "weak.o"));

        _commandLine.Rilica("library", first, second, "--export-pattern", "*", "-o", "Two.dll").Succeeded();
        _commandLine.Rilica("library", first, second, "--export", "foo", "-o", "Two.dll").Succeeded();
        Assert.Contains("matches 'foo'", _commandLine.Rilica("library", first, second, "--export-pattern", "foo", "-o", "Two.dll").Error);
    }

    [Fact]
    public void HaveNamesOfCSharp()
    {
        string input = _commandLine.Compile("names.o", "int dollar(void) __asm__(\"d$x\"); int dollar(void) { return 1; } int part(void) __asm__(\"foo.bar\"); int part(void) { return 2; } int plain(void) { return 3; }");
        var candidates = Of(input);
        Assert.Equal(["plain"], candidates.Names.Select(static candidate => candidate.Name));
        Assert.Equal(2, candidates.LeftOut[ExportCandidates.Unnameable]);
    }

    [Fact]
    public void AreForThisTarget()
    {
        File.WriteAllBytes(_commandLine.At("other.o"), Clang.Run("int f(void) { return 1; }", "other.c", ["-flto=full"], "x86_64-unknown-linux-gnu"));
        var result = _commandLine.Rilica("library", "other.o", "--list");
        Assert.Equal((1, "", "rilica: error: other.o is for x86_64-unknown-linux-gnu: this linker is for aarch64-unknown-linux-musl"), (result.ExitCode, result.Output, result.Error.TrimEnd()));
    }

    [Fact]
    public void AreListedInTheSameWayHoweverTheLibraryIsLinked()
    {
        string archive = _commandLine.Archive("libtwo.a",
            _commandLine.Compile("one.o", "int b(void) { return 1; } int a(int x) { return x; }"),
            _commandLine.Compile("two.o", """extern int b(void); int c(void) { return b(); } int d(void) __attribute__((alias("c")));"""));

        string[] plain = _commandLine.Rilica("library", archive, "--list").Succeeded().Lines;
        Assert.Equal(["a", "b", "c", "d"], plain);
        Assert.Equal(plain, _commandLine.Rilica("library", archive, "--list", "--lto").Succeeded().Lines);

        _commandLine.Rilica("index", archive).Succeeded();
        Assert.Equal(plain, _commandLine.Rilica("library", archive, "--list").Succeeded().Lines);
        Assert.Contains("d\tlibtwo.a(two.o)\talias", _commandLine.Rilica("library", archive, "--list", "-v").Succeeded().Lines);
    }
}
