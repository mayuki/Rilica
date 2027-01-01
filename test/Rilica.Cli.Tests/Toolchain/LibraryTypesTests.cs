using System.Reflection;
using System.Runtime.Loader;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Libraries whose functions have the types of their headers: by <c>rilica ld.lld -shared</c> and by <c>rilica library</c>.</summary>
public sealed class LibraryTypesTests : IDisposable
{
    private const string Header =
        """
        #ifndef INC_POINT_H
        #define INC_POINT_H
        #include <stdint.h>
        #include "coordinate.h"
        #define POINT_STEP 400
        #define POINT_VERSION "1.0"
        struct point { coordinate x, y; const struct point *next; };
        coordinate point_sum(const struct point *point);
        uint8_t point_flags(int first, ...);
        void point_move(struct point *point, coordinate by);
        int point_elsewhere(void);
        #endif
        """;

    private const string Source =
        """
        #include <stdarg.h>
        #include <stddef.h>
        #include "point.h"
        coordinate point_sum(const struct point *p) { return p ? p->x + p->y + point_sum(p->next) : 0; }
        uint8_t point_flags(int first, ...) { va_list list; va_start(list, first); int second = va_arg(list, int); va_end(list); return first + second; }
        void point_move(struct point *point, coordinate by) { point->x += by; }
        void *undeclared(void) { return NULL; }
        """;

    /// <summary>What the tests of the C library's types ask of an assembly: the call that needs them.</summary>
    private const string Call =
        """
        point last = new() { x = 1, y = 2 }, first = new() { x = 30, next = &last };
        Exports.point_move(&first, Constants.POINT_STEP);
        return $"{Exports.point_sum(&first)} {Exports.point_flags(250, 5)}" + (Constants.POINT_VERSION == "1.0" ? "" : " another version");
        """;

    private readonly CommandLine _commandLine = new();

    /// <summary>The file that <c>RILICA_SETTINGS</c> names, or null.</summary>
    private string? _settings;

    public void Dispose() => _commandLine.Dispose();

    private string At(string name) => _commandLine.At(name);

    private void Write(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        File.WriteAllText(At(name), text);
    }

    /// <summary>Writes the headers, one of them in a directory of its own, and compiles the source.</summary>
    private void Compile()
    {
        Write("include/point.h", Header);
        Write("include/base/coordinate.h", "#ifdef SHORT\ntypedef short coordinate;\n#else\ntypedef long coordinate;\n#endif\n");
        _commandLine.Compile("point.o", Source, "-Iinclude", "-Iinclude/base");
    }

    /// <summary>Links as clang starts the linker: in this process, which is faster, unless a file has settings for the link.</summary>
    /// <param name="words">The words of the line, in which <c>&lt;dir></c> stands for the directory.</param>
    private (int ExitCode, string Output, string Error) Link(params string[] words)
    {
        words = [$"--rilica-clang={Clang.Path}", "--sysroot=<sysroot>", .. words];
        if (_settings is null)
        {
            return _commandLine.Link(words);
        }

        var (exitCode, output, error) = _commandLine.RilicaWith(
            [("RILICA_SETTINGS", _settings), ("RILICA_CLANG", "nowhere")],
            ["ld.lld", .. words.Select(word => word.Replace("<sysroot>", MuslSysroot.Path).Replace("<dir>", _commandLine.Directory))]);
        return (exitCode, output, error);
    }

    private (int ExitCode, string Output, string Error) LinkLibrary(string output, params string[] words) =>
        Link(["-shared", "-o", $"<dir>/{output}", .. words, "crti.o", "<dir>/point.o", "-lc", "crtn.o"]);

    /// <summary>Links without a word: scripts that configure a build take a linker that says something for one that failed.</summary>
    private void Links(string output, params string[] words) => Assert.Equal((0, "", ""), LinkLibrary(output, words));

    private static string ErrorOf((int ExitCode, string Output, string Error) result)
    {
        Assert.Equal((1, ""), (result.ExitCode, result.Output));
        return result.Error.ReplaceLineEndings("\n").TrimEnd();
    }

    /// <summary>What `rilica library` says of a line that it cannot do.</summary>
    private string ErrorOfLibrary(params string[] words)
    {
        var result = _commandLine.Rilica(["library", .. words]);
        return ErrorOf((result.ExitCode, result.Output, result.Error));
    }

    /// <summary>The type of a parameter of a function of an assembly.</summary>
    private string ParameterOf(string assembly, string function, string @namespace)
    {
        var context = new AssemblyLoadContext("library", isCollectible: true);
        try
        {
            var method = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(At(assembly)))).GetType($"{@namespace}.Exports")!.GetMethod(function)!;
            return method.GetParameters()[0].ParameterType.Name;
        }
        finally
        {
            context.Unload();
        }
    }

    private const string OfHeader = "--rilica-header=<dir>/include/point.h";
    private static readonly string[] s_flags = ["--rilica-header-flag=-I<dir>/include/base"];

    [Fact]
    public void AreThoseOfTheHeadersThatTheCommandLineNames()
    {
        Compile();
        Links("libpoint.so.1", [OfHeader, .. s_flags]);

        Assert.Equal("433 255", _commandLine.Use("libpoint.dll", Call));
        Assert.Equal(["libpoint.dll", "libpoint.so.1", "libpoint.types.json", "point.c", "point.o"], _commandLine.Files);

        // The same without the headers has no types, and no description of any beside it
        Links("libpoint.so.1");
        Assert.Equal("Void*", ParameterOf("libpoint.dll", "point_sum", "libpoint"));
        Assert.Equal(["libpoint.dll", "libpoint.so.1", "point.c", "point.o"], _commandLine.Files);
    }

    [Fact]
    public void AreThoseThatTheSettingsOfTheOutputName()
    {
        Compile();
        Directory.CreateDirectory(At("build"));
        _settings = "settings/of/point.json";
        void Set(string items) => Write(
            _settings, $$"""{ "targets": { "../../build/libpoint.so": { "assemblyName": "Point", "copyTo": "../../dist/Point.dll", "namespace": "Points", {{items}} } } }""");
        string[] InBuild() => [.. Directory.GetFiles(At("build")).Concat(Directory.GetFiles(At("dist"))).Select(file => Path.GetRelativePath(_commandLine.Directory, file).Replace('\\', '/')).Order(StringComparer.Ordinal)];

        // (the paths are from the file, and not from where the link runs)
        Set(""" "headers": ["../../include/point.h"], "headerFlags": ["-I../../include/base"], "untyped": ["point_move"] """);
        Links("build/libpoint.so");
        Assert.Equal(["build/Point.dll", "build/Point.types.json", "build/libpoint.so", "dist/Point.dll", "dist/Point.types.json"], InBuild());
        Assert.Equal(File.ReadAllBytes(At("build/Point.types.json")), File.ReadAllBytes(At("dist/Point.types.json")));
        Assert.Equal(("point*", "Void*"), (ParameterOf("dist/Point.dll", "point_sum", "Points"), ParameterOf("dist/Point.dll", "point_move", "Points")));

        Set(""" "types": "types.json" """);
        Assert.Equal("rilica ld.lld: error: there is no file types.json, which types in rilica.json names", ErrorOf(LinkLibrary("build/libpoint.so")));

        // (the message says what has an effect on these headers, and not the option of the linker, which is for its own)
        Set(""" "headers": ["../../include/point.h"] """);
        Assert.Contains("such as -I or -D: headerFlags in rilica.json gives them to clang", ErrorOf(LinkLibrary("build/libpoint.so")));
        Set(""" "headers": ["../../include/point.h"], "headerFlags": ["-I../../include/base"], "untyped": ["point_move"] """);

        // What the command line names is in the place of what the file does
        Links("build/libpoint.so", [OfHeader, .. s_flags]);
        Assert.Equal("Void*", ParameterOf("build/Point.dll", "point_move", "Points"));
        Assert.Contains("--rilica-header-flag is for --rilica-header: for the headers of ", ErrorOf(LinkLibrary("build/libpoint.so", s_flags)));

        // Somebody's own description stays as it is, also where the link would write one
        byte[] description = File.ReadAllBytes(At("dist/Point.types.json"));
        File.WriteAllBytes(At("build/Point.types.json"), description);
        Set(""" "types": "../../build/Point.types.json" """);
        Links("build/libpoint.so");
        Links("build/libpoint.so");
        Assert.Equal("point*", ParameterOf("dist/Point.dll", "point_move", "Points"));
        Assert.Equal(description, File.ReadAllBytes(At("build/Point.types.json")));
        Assert.Equal(["build/Point.dll", "build/Point.types.json", "build/libpoint.so", "dist/Point.dll"], InBuild());
    }

    [Fact]
    public void DoNotTakeThePlaceOfAFileOfAnother()
    {
        Compile();
        string own = _commandLine.Rilica("types", "include/point.h", "--", "-Iinclude/base").Succeeded().Output;
        Write("libpoint.types.json", own);
        Links("libpoint.so");

        Assert.Equal(
            $"rilica ld.lld: error: {Path.Combine(_commandLine.Directory, "libpoint.types.json")} already exists and was not made by this link, which writes the types of the headers there: remove it, or give it another name",
            ErrorOf(LinkLibrary("libpoint.so", [OfHeader, .. s_flags])));
        Assert.StartsWith(
            "rilica: error: libpoint.types.json already exists",
            ErrorOfLibrary("point.o", "--header", "include/point.h", "--header-flag=-Iinclude/base", "-o", "libpoint.dll"));
        Assert.Equal(own, File.ReadAllText(At("libpoint.types.json")));

        // A library of another version, whose link fails, leaves the files of this one
        File.Delete(At("libpoint.types.json"));
        Links("libpoint.so.1", [OfHeader, .. s_flags]);
        Assert.Contains("clang cannot read the headers", ErrorOf(LinkLibrary("libpoint.so.2", OfHeader)));
        Assert.Equal("433 255", _commandLine.Use("libpoint.dll", Call));
        Assert.True(File.Exists(At("libpoint.types.json")));
        Links("libpoint.so.2");
        Assert.False(File.Exists(At("libpoint.types.json")));
    }

    [Fact]
    public void DoNotRemoveADescriptionThatIsNotOfTheLink()
    {
        Compile();
        string[] line = ["library", "point.o", "-o", "Point.dll"];
        _commandLine.Rilica([.. line, "--header", "include/point.h", "--header-flag=-Iinclude/base"]).Succeeded();
        byte[] description = File.ReadAllBytes(At("Point.types.json"));

        // By a name that this file system may take for the same, or that is a link to it
        string given = File.Exists(At("point.types.json")) ? "point.types.json" : "link.json";
        if (given == "link.json")
        {
            File.CreateSymbolicLink(At(given), "Point.types.json");
        }

        _commandLine.Rilica([.. line, "--types", given]).Succeeded();
        Assert.Equal(description, File.ReadAllBytes(At("Point.types.json")));

        // Of a library whose link failed beside a program of its name, the types stay for the other version
        _commandLine.Compile("main.o", "int main(void) { return 0; }");
        Assert.Equal((0, "", ""), Link("-o", "<dir>/tool", "crt1.o", "crti.o", "<dir>/main.o", "-lc", "crtn.o"));
        Links("tool.so.1", [OfHeader, .. s_flags]);
        Assert.Contains("clang cannot read the headers", ErrorOf(LinkLibrary("tool.so.2", OfHeader)));
        Assert.True(File.Exists(At("tool.types.json")));
    }

    [Fact]
    public void AreNoFileOfTheLinkItself()
    {
        Compile();
        string header = File.ReadAllText(At("include/point.h"));
        Assert.EndsWith("is an input, and the output would take its place", ErrorOf(LinkLibrary("include/point.h", [OfHeader, .. s_flags])));
        Assert.Equal(header, File.ReadAllText(At("include/point.h")));
        Assert.EndsWith(
            "Point.types.json would be both the assembly and the description of its types: give the output another name",
            ErrorOf(LinkLibrary("Point.types.json", [OfHeader, "--rilica-assembly-name=Point", .. s_flags])));

        Directory.CreateDirectory(At("libpoint.types.json"));
        Assert.EndsWith("libpoint.types.json: Is a directory", ErrorOf(LinkLibrary("libpoint.so", [OfHeader, .. s_flags])));
        Assert.Equal(["point.c", "point.o"], _commandLine.Files);

        // (without headers it is nothing to the link)
        Links("libpoint.so");
    }

    /// <summary>LDFLAGS are of every link of a build.</summary>
    [Fact]
    public void AreNothingToAProgram()
    {
        Compile();
        _commandLine.Compile("main.o", "int main(void) { return 0; }");
        string[] program = ["-o", $"{_commandLine.Directory}/app", "crt1.o", "crti.o", $"{_commandLine.Directory}/main.o", "-lc", "crtn.o"];
        Assert.Equal((0, "", ""), Link([OfHeader, "--rilica-untyped=f", .. s_flags, .. program]));
        Assert.Contains(
            "These arguments have no effect on an assembly: --rilica-header=include/point.h --rilica-types=a.json\n",
            _commandLine.RilicaWith([("RILICA_VERBOSE", "1")], ["ld.lld", $"--sysroot={MuslSysroot.Path}", "--rilica-header=include/point.h", "--rilica-types=a.json", .. program]).Succeeded().Error.ReplaceLineEndings("\n"));
        Assert.False(File.Exists(At("app.types.json")));
    }

    [Fact]
    public void AreAnErrorWhereTheProgramIsAnother()
    {
        Compile();
        string error = ErrorOf(LinkLibrary("libpoint.so", [OfHeader, "--rilica-header-flag=-DSHORT", .. s_flags]));
        Assert.StartsWith("rilica ld.lld: error: the header and the compiled code disagree about 'point_sum':\n  the result is i16 in point.h, and i64 in the program\n", error);
        Assert.EndsWith(
            "\n  note: -Wl,--rilica-header-flag=-DNAME gives clang an option to read the headers with, and " +
            "untyped in rilica.json (or -Wl,--rilica-untyped=NAME) leaves out the types of a function or a variable, or the fields of a structure",
            error);
        Assert.Equal(["point.c", "point.o"], _commandLine.Files);

        // What is not to be compared is no error
        Links("libpoint.so", [OfHeader, "--rilica-header-flag=-DSHORT", "--rilica-untyped=point_sum", "--rilica-untyped=point_move", .. s_flags]);

        Write("other.h", "int other(void);");
        error = ErrorOf(LinkLibrary("libpoint.so", "--rilica-header=<dir>/other.h"));
        Assert.Contains("none of the 4 exported functions is declared in other.h", error);
        Assert.EndsWith("gives clang an option to read the headers with", error);
        Assert.Contains(
            "note: they may need options of the build, such as -I or -D: -Wl,--rilica-header-flag=-DNAME gives them to clang",
            ErrorOf(LinkLibrary("libpoint.so", OfHeader)));
    }

    /// <summary>A function has a pointer to a structure whatever that is like: only debug information says more.</summary>
    [Theory]
    [InlineData("<dir>/wide.o")]
    [InlineData("--rilica-lto", "<dir>/wide.o")]
    [InlineData("--rilica-export=value_of", "<dir>/libwide.a")]
    public void HaveTheStructuresOfTheProgramWhereItHasDebugInformation(params string[] inputs)
    {
        Write("wide.h", "struct wide {\n#ifdef WIDE\nlong extra;\n#endif\nint value; };\nint value_of(const struct wide *w);\n");
        const string Program = "#include \"wide.h\"\nint value_of(const struct wide *w) { return w->value; }\n";
        string[] line = ["-shared", "-o", "<dir>/libwide.so", "--rilica-header=<dir>/wide.h", "crti.o", .. inputs, "-lc", "crtn.o"];
        _commandLine.Compile("wide.o", Program, "-I.", "-DWIDE");
        _commandLine.Archive("libwide.a", "wide.o");
        Assert.Equal((0, "", ""), Link(line));

        _commandLine.Compile("wide.o", Program, "-I.", "-DWIDE", "-g");
        _commandLine.Archive("libwide.a", "wide.o");
        Assert.StartsWith(
            """
            rilica ld.lld: error: the header and the compiled code disagree about 'wide':
              its size is 4 in wide.h, and 16 in the program
              'value' is at 0 in wide.h, and at 8 in the program
              only the program has 'extra'
              the program has it in ./wide.h:1
              note: 
            """.ReplaceLineEndings("\n"),
            // (clang has the path as the system writes it)
            ErrorOf(Link(line)).Replace(@".\wide.h", "./wide.h"));
        Assert.Equal((0, "", ""), Link(["--rilica-header-flag=-DWIDE", .. line]));
        Assert.Equal((0, "", ""), Link(["--rilica-untyped=wide", .. line]));
    }

    [Fact]
    public void AreThoseOfStructuresByValue()
    {
        Write("vector.h", """
            struct vector { float x, y, z; };
            struct range { const char *text; int length; };
            struct matrix { struct vector rows[3]; };
            struct names { const char *first[1]; union { const char *text; void *any; } second; };
            struct vector scaled(struct vector v, double by);
            struct range without_first(struct range r);
            struct matrix diagonal(struct vector v);
            float sum(struct matrix m, struct range unused, struct vector v);
            struct names swapped(struct names n);
            """);
        _commandLine.Compile("vector.o", """
            #include "vector.h"
            struct vector scaled(struct vector v, double by) { return (struct vector){ v.x * by, v.y * by, v.z * by }; }
            struct range without_first(struct range r) { return (struct range){ r.text + 1, r.length - 1 }; }
            struct matrix diagonal(struct vector v) { return (struct matrix){ { { v.x }, { 0, v.y }, { 0, 0, v.z } } }; }
            float sum(struct matrix m, struct range unused, struct vector v) { return m.rows[0].x + m.rows[1].y + m.rows[2].z + v.x; }
            struct names swapped(struct names n) { return (struct names){ { n.second.text }, { n.first[0] } }; }
            """, "-I.", "-g");
        Assert.Equal((0, "", ""), Link("-shared", "-o", "<dir>/libvector.so", "--rilica-header=<dir>/vector.h", "crti.o", "<dir>/vector.o", "-lc", "crtn.o"));

        Assert.Equal("(2, 4, 6) bc 12.5 0 True", _commandLine.Use("libvector.dll", """
            var twice = Exports.scaled(new vector { x = 1, y = 2, z = 3 }, 2);
            var diagonal = Exports.diagonal(twice);
            fixed (byte* text = "abc"u8)
            {
                var rest = Exports.without_first(new range { text = text, length = 3 });
                names names = default;
                names.second.text = text;
                names = Exports.swapped(names);
                return System.FormattableString.Invariant(
                    $"({twice.x}, {twice.y}, {twice.z}) {System.Text.Encoding.ASCII.GetString(rest.text, rest.length)} {Exports.sum(diagonal, rest, new vector { x = 0.5f })} {diagonal.rows[0].y} {*(byte**)&names == text && names.second.any == null}");
            }
            """));
    }

    [Fact]
    public void AreThoseOfABuildWithItsClang()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The toolchain of `rilica cc` is of scripts for a shell.");
        Compile();
        Write("point.c", Source);
        var made = _commandLine.Rilica(
            "cc", "-shared", "-fPIC", "-O2", "-Iinclude", "-Iinclude/base", "-Wl,--rilica-header=include/point.h,--rilica-header-flag=-Iinclude/base", "point.c", "-o", "libpoint.so").Succeeded();

        Assert.Equal(("", ""), (made.Output, made.Error));
        Assert.Equal("433 255", _commandLine.Use("libpoint.dll", Call));
    }

    [Fact]
    public void SayWhichFunctionsOfAnArchiveArePublic()
    {
        Compile();
        _commandLine.Archive("libpoint.a", "point.o");
        string[] line = ["library", "libpoint.a", "--header", "include/point.h", "--header-flag=-Iinclude/base", "-o", "Point.dll"];
        var made = _commandLine.Rilica(line).Succeeded();

        // (neither what the header does not declare nor what the archive does not have)
        Assert.Equal(["point_flags", "point_move", "point_sum"], _commandLine.ExportsOf("Point.dll"));
        Assert.Equal(("", ""), (made.Output, made.Error));
        Assert.Equal("433 255", _commandLine.Use("Point.dll", Call));
        byte[] library = File.ReadAllBytes(At("Point.dll")), description = File.ReadAllBytes(At("Point.types.json"));

        // The line of `rilica compile` that it tells makes the same of the description
        string error = _commandLine.Rilica([.. line, "--untyped", "point_move", "-v"]).Succeeded().Error;
        Assert.Contains("rilica: 2 of the 3 exported functions have the types of point.h; point_move: as was asked for", error);
        Assert.Equal(description, File.ReadAllBytes(At("Point.types.json")));
        byte[] withUntyped = File.ReadAllBytes(At("Point.dll"));
        Assert.NotEqual(library, withUntyped);
        const string Before = "rilica: This does the same as: rilica ";
        string compile = error.Split('\n').Single(static line => line.StartsWith(Before, StringComparison.Ordinal)).Trim()[Before.Length..];
        _commandLine.Rilica(compile.Replace("'", "").Split(' ')).Succeeded();
        Assert.Equal(withUntyped, File.ReadAllBytes(At("Point.dll")));

        // Names say which functions are public as without headers
        _commandLine.Rilica([.. line, "--export", "undeclared", "--export", "point_sum"]).Succeeded();
        Assert.Equal(["point_sum", "undeclared"], _commandLine.ExportsOf("Point.dll"));
        _commandLine.Rilica("library", "libpoint.a", "--export", "point_sum", "-o", "Point.dll").Succeeded();
        Assert.False(File.Exists(At("Point.types.json")));

        Write("other.h", "int other(void);");
        Assert.Equal(
            "rilica: error: no function to make public: other.h declares none that the inputs define for others. The inputs define 4: point_flags, point_move, point_sum, undeclared (--list prints them all)",
            ErrorOfLibrary("libpoint.a", "--header", "other.h", "-o", "Point.dll"));
    }

    /// <summary>What hides functions from the users of a shared library does not hide them from those of an archive.</summary>
    [Fact]
    public void SayWhichHiddenFunctionsArePublic()
    {
        Write("include/point.h", Header);
        Write("include/base/coordinate.h", "typedef long coordinate;\n");
        _commandLine.Compile("point.o", Source, "-Iinclude", "-Iinclude/base", "-fvisibility=hidden");

        _commandLine.Rilica("library", "point.o", "--header", "include/point.h", "--header-flag=-Iinclude/base", "-o", "Point.dll").Succeeded();

        Assert.Equal(["point_flags", "point_move", "point_sum"], _commandLine.ExportsOf("Point.dll"));
        Assert.Equal("433 255", _commandLine.Use("Point.dll", Call));
    }

    /// <summary>C# gives its methods to C as the types of functions that the headers have, wherever those are.</summary>
    [Fact]
    public void AreThoseOfCallbacks()
    {
        Write("each.h", """
            typedef struct { const char *name; short weight; } item;
            typedef _Bool (*keeps)(const item *of, void *user);
            typedef struct { keeps keep; void (*free)(void *user); } rule;
            void *by_option(int option, ...);
            int each(const item *items, int count, rule by, signed char (*weigh)(short weight, unsigned char of));
            int each_kept(const item *items, int count, const rule *by, void *user);
            keeps heavy(void);
            """);
        _commandLine.Compile("each.o", """
            #include <stdarg.h>
            #include "each.h"
            static keeps s_keep;
            void *by_option(int option, ...) { va_list list; va_start(list, option); if (option == 1) s_keep = va_arg(list, keeps); va_end(list); return (void *)s_keep; }
            int each(const item *items, int count, rule by, signed char (*weigh)(short, unsigned char)) {
                int sum = 0; for (int i = 0; i < count; i++) if ((by.keep ? by.keep : s_keep)(items + i, 0)) sum += weigh(items[i].weight, 200 + i); return sum; }
            int each_kept(const item *items, int count, const rule *by, void *user) { int n = 0; for (int i = 0; i < count; i++) n += by->keep(items + i, user); if (by->free) by->free(user); return n; }
            static _Bool is_heavy(const item *of, void *user) { return of->weight >= (user ? *(int *)user : 100); }
            keeps heavy(void) { return is_heavy; }
            """, "-I.");

        var made = _commandLine.Rilica("library", "each.o", "--header", "each.h", "-v", "-o", "Each.dll").Succeeded();

        Assert.Contains("C# can give its methods to 3 of the 3 types of functions of each.h\n", made.Error.ReplaceLineEndings("\n"));
        Assert.Equal("True -56 0 -189 | 1 2 True 1", _commandLine.Use("Each.dll", """
            item* items = stackalloc item[3] { new() { weight = 50 }, new() { weight = 150 }, new() { weight = 250 } };
            bool isFirst = Exports.by_option(1, new keeps(&Light)) == (void*)new keeps(&Light);
            int light = Exports.each(items, 3, default, new(&Weigh)), none = Exports.each(items, 0, default, null);
            rule heavy = new() { keep = Exports.heavy(), free = new(&Free) };
            int weights = Exports.each(items, 3, heavy, new(&Weigh));
            int freed = 0;
            rule counted = new() { keep = new(&Light), free = new(&Free) };
            int kept = Exports.each_kept(items, 3, &counted, &freed);
            return $"{isFirst} {light} {none} {weights} | {kept} {Exports.each_kept(items, 3, &heavy, null)} {counted.keep != heavy.keep} {freed}";

            static bool Light(item* of, void* user) => of->weight < 100;

            // (200 + 0 is -56, and of 201 + 3 * 150 and 202 + 3 * 250 the lowest bytes are -117 and -72)
            static sbyte Weigh(short weight, byte of) => (sbyte)(weight == 50 ? of : of + 3 * weight);
            static void Free(void* user) { if (user != null) ++*(int*)user; }
            """));
    }

    /// <summary>C# takes the first name of a namespace for that, wherever a type has the name too.</summary>
    [Fact]
    public void AreToldWhereTheNamespaceHasTheNameOfOne()
    {
        Compile();
        string[] line = ["library", "point.o", "--header", "include/point.h", "--header-flag=-Iinclude/base", "-o", "point.dll"];
        Assert.Equal(
            "rilica: warning: C# takes point for the namespace, also after `using point;`, and the type has to be written point.point: --namespace NAME gives the types another namespace",
            _commandLine.Rilica(line).Succeeded().Error.TrimEnd());
        Assert.Equal("", _commandLine.Rilica([.. line, "--namespace", "Points"]).Succeeded().Error);

        // (a linker says nothing)
        Links("point.so", [OfHeader, .. s_flags]);
    }
}
