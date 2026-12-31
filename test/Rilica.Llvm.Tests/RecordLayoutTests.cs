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
            $"{(record.IsTypedef ? "typedef " : "")}{(record.IsUnion ? "union" : "struct")} {record.Name} {record.Size}: {string.Join(' ', record.Members.Select(static member => $"{member.Name}@{member.Offset}+{member.Size}"))}").Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("-O2")]
    [InlineData("-O2", "-gdwarf-4")]
    [InlineData("-O2", "-fno-eliminate-unused-debug-types")]
    public void AreThoseThatTheProgramUses(params string[] options)
    {
        string[] unused = options.Contains("-fno-eliminate-unused-debug-types") ? ["struct unused 4: u@0+4"] : [];

        // (the members of a member without a name are those of the structure itself; a bit-field has no offset in bytes; nobody else can name
        // the structure of a function)
        Assert.Equal(
            [
                "struct flexible 4: count@0+4 data@4+0",
                "struct nested 4: n@0+4",
                "struct outer 16: nested@0+4 of@8+8",
                "struct tagged 32: tag@0+1 x@8+8 inner@16+4 f@20+4 i@20+4 after@28+4",
                .. unused,
                "typedef struct again 4: a@0+2 b@2+2",
                "typedef struct untagged 4: a@0+2 b@2+2",
                "typedef union choice 16: d@0+8 c@0+12",
                "union choice 16: d@0+8 c@0+12",
            ],
            LayoutsOf(Load(Source, Clang.TripleAArch64, ["-g", .. options])));
    }

    /// <summary>A header has for C what C++ has in another way, and nothing of what is in a class.</summary>
    [Theory]
    [InlineData("-gdwarf-4")]
    [InlineData("-gdwarf-5")]
    public void OfClassesAreThoseThatCCanHave(string version)
    {
        const string Classes =
            """
            struct counted { static int count; int number; void *next() { return this; } };
            struct derived : counted { int more; };
            struct Entry { long a; };
            struct Box { typedef counted Entry; typedef Box Self; Entry *entry; Self *self; struct inner { int i; } in; };
            namespace n { struct Entry { int b; }; typedef Entry other; }
            int f(void *p) { return ((counted *)p)->number + ((derived *)p)->more + ((Entry *)p)->a + ((Box *)p)->self->entry->number + ((n::other *)p)->b; }
            """;

        Assert.Equal(
            ["struct Box 24: entry@0+8 self@8+8 in@16+4", "struct Entry 8: a@0+8", "struct counted 4: number@0+4"],
            LayoutsOf(Load(Classes, Clang.TripleAArch64, "-x", "c++", version)));
    }

    [Fact]
    public void HaveThePlacesOfTheirDeclarations() =>
        Assert.Equal(
            ["part.h:7", "part.h:7"],
            Load("""
                # 7 "part.h"
                typedef struct s { int a; } t;
                t one;
                """, Clang.TripleAArch64, "-g").Records!.Select(static record => record.Place));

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
            ["struct a 4: x@0+4", "struct a 8: x@0+8"],
            LayoutsOf(ModuleLoader.LoadLinked(modules, "whole", ModuleLoader.DefaultPasses, withRecords: true)));
    }
}
