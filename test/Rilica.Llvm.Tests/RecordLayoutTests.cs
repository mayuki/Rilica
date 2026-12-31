using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.Llvm.Tests;

/// <summary>The layouts of structures and unions that debug information has (<see cref="Module.Records"/>).</summary>
public class RecordLayoutTests
{
    private const string Source =
        """
        struct tagged { char tag; long x; struct { int inner; union { float f; int i; }; }; int bits : 3; int : 2; int after; };
        typedef struct { short a, b; } untagged;
        typedef const untagged again;
        typedef union choice { double d; char c[12]; } choice;
        struct outer { struct nested { int n; } nested; struct tagged *of; };
        struct flexible { int count; char data[]; };
        struct hidden;
        struct unused { int u; };
        typedef struct flexible *pointer;
        extern int use(const void *);
        choice global;
        void f(struct outer *outer, struct hidden *hidden) { use(hidden); use(outer); }
        int g(void *p) { return ((again *)p)->b + ((pointer)p)->count; }
        int h(void) { struct ofFunction { long a; } local = { 1 }; return use(&local); }
        """;

    private static Module Load(string source, string triple, params string[] options) =>
        Clang.CompileToModule(source, triple, options, withRecords: true);

    private static List<string> LayoutsOf(Module module) =>
        [.. module.Records!.Select(static record =>
            $"{(record.IsTypedef ? "typedef " : "")}{(record.IsUnion ? "union" : "struct")} {record.Name} {record.Size}: {string.Join(' ', record.Members.Select(static member => $"{member.Name}@{member.Offset}"))}").Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("-O2")]
    [InlineData("-O2", "-gdwarf-4")]
    [InlineData("-O2", "-fno-eliminate-unused-debug-types")]
    public void AreThoseThatTheProgramUses(params string[] options)
    {
        string[] unused = options.Contains("-fno-eliminate-unused-debug-types") ? ["struct unused 4: u@0"] : [];

        // (the members of a member without a name are those of the structure itself; a bit-field has no offset in bytes; nobody else can name
        // the structure of a function)
        Assert.Equal(
            [
                "struct flexible 4: count@0 data@4",
                "struct nested 4: n@0",
                "struct outer 16: nested@0 of@8",
                "struct tagged 32: tag@0 x@8 inner@16 f@20 i@20 after@28",
                .. unused,
                "typedef struct again 4: a@0 b@2",
                "typedef struct untagged 4: a@0 b@2",
                "typedef union choice 16: d@0 c@0",
                "union choice 16: d@0 c@0",
            ],
            LayoutsOf(Load(Source, Clang.TripleAArch64, ["-g", .. options])));
    }

    [Fact]
    public void AreNoneWithoutDebugInformationOrWhereNobodyAsks()
    {
        Assert.Null(Load(Source, Clang.TripleAArch64).Records);
        Assert.Empty(Load(Source, Clang.TripleAArch64, "-gline-tables-only").Records!);
        Assert.Null(Clang.CompileToModule(Source, "-g").Records);
    }

    [Fact]
    public void AreThoseOfEveryModuleOfALink()
    {
        var modules = new[] { "struct a { int x; }; struct a one;", "struct a { long x; }; struct a two; int f(void *p) { return ((struct b { char c, y; } *)p)->y; }" }
            .Select((source, i) => new ModuleSource($"{i}.c", Clang.CompileToBitcode(source, Clang.TripleAArch64, ["-g"]))).ToList();

        Assert.Equal(
            ["struct a 4: x@0", "struct a 8: x@0"],
            LayoutsOf(ModuleLoader.LoadLinked(modules, "whole", ModuleLoader.DefaultPasses, withRecords: true)));
    }
}
