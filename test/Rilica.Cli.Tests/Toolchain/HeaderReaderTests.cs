using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rilica.Cli.Toolchain;
using Rilica.Cli.Toolchain.Types;
using Rilica.Compiler.Types;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>What is read out of C headers, whatever version of clang reads them.</summary>
public sealed class HeaderReaderTests : IDisposable
{
    /// <summary>The headers of the tests, each with the description that is expected of it.</summary>
    private static readonly string s_headers = Path.Combine(AppContext.BaseDirectory, "Toolchain", "Headers");

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rilica-headers-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData("functions")]
    [InlineData("types")]
    [InlineData("names")]
    [InlineData("callbacks")]
    [InlineData("system")]
    [InlineData("lines")]
    [InlineData("macros")]
    public void DescribesAHeader(string name)
    {
        var description = Read(s_headers, [$"{name}.h"]);

        string expected = File.ReadAllText(Path.Combine(s_headers, $"{name}.types.json"));
        Assert.Equal(expected, Encoding.UTF8.GetString((description with { Source = null }).ToJson()));
    }

    [Fact]
    public void SaysWhatADescriptionWasMadeOf()
    {
        Write("include/library.h", "#include \"parts/part.h\"\n#include <stddef.h>\n#include <other.h>\n#include <system.h>\nint function(size_t size);\n");
        Write("include/parts/part.h", "#line 1 \"part.in\"\nint of_part(void);\n");
        Write("other/other.h", "int of_other(void);\n");
        Write("system/system.h", "int of_system(void);\n");
        string[] flags = ["-Iother", "-isystem", "system"];

        var description = Read(_directory.FullName, ["include/library.h"], flags);

        Assert.Equal(["of_part", "of_other", "function"], description.Functions.Keys);
        var source = Assert.IsType<DescribedSource>(description.Source);
        Assert.Equal(["include/library.h"], source.Headers);
        Assert.Equal(flags, source.Flags);
        Assert.Equal("a version", source.Clang);

        // (a path that leads elsewhere says nothing but the name)
        Assert.Equal(["library.h", "parts/part.h", "part.in", "other.h"], source.Files.Select(static file => file.Path));
        Assert.Equal([true, true, false, true], source.Files.Select(static file => file.Hash is not null));
    }

    [Fact]
    public void ReadsHeadersInTheOrderInWhichTheyAreNamed()
    {
        Write("first.h", "#pragma once\n#include <third.h>\ntypedef struct { int a; } type;\nint first(type *a);\n");
        Write("second.h", "int second(type *a);\n");
        Write("third.h", "#pragma once\nint third(void);\n");

        // (the third one is named, though another one includes it as one of the system's)
        var description = Read(_directory.FullName, ["first.h", "second.h", "third.h"], ["-isystem", "."]);

        Assert.Equal("first.h, second.h, third.h", description.Name);
        Assert.Equal(["third", "first", "second"], description.Functions.Keys);
        Assert.Equal("clang cannot read the headers:", ProblemOf(["second.h", "first.h"]).Split('\n')[0]);
    }

    [Fact]
    public void ReadsAHeaderAsTheBuildDoes()
    {
        Write("library.h",
            """
            #ifndef SIZE
            #error "define SIZE"
            #endif
            typedef struct { char data[SIZE]; } block;
            void fill(block *of);
            """);

        Assert.Equal(12, Assert.IsType<DescribedRecord>(Read(_directory.FullName, ["library.h"], ["-DSIZE=12"]).Types["block"]).Size);
        Assert.Equal(
            """
            clang cannot read the headers:
              library.h:2:2: error: "define SIZE"
              library.h:4:28: error: use of undeclared identifier 'SIZE'
              note: they may need options of the build, such as -I or -D: an option gives them to clang
            """,
            ProblemOf(["library.h"]).Replace(Path.Combine(_directory.FullName, "library.h").Replace('\\', '/'), "library.h"));
    }

    [Fact]
    public void TellsWhatIsMissing()
    {
        Write("library.h", "#include \"missing.h\"\n");

        Assert.Equal("there is no header other.h", ProblemOf(["other.h"]));
        Assert.Contains("fatal error: 'missing.h' file not found", ProblemOf(["library.h"]));
    }

    [Fact]
    public void TellsOfWhatIsLeftOut()
    {
        Write("library.h", "struct s { int a : 1; char b[]; };\nlong double wide(struct s *s);\nextern struct t variable;\n#define ONE 1\n#define TYPE long\n#define NOTHING\n");
        var messages = new List<string>();

        Read(_directory.FullName, ["library.h"], logger: new Collector(messages));

        Assert.Equal(
            [
                "The variable variable has no type: a structure without a definition",
                "library.h: 0 functions, 0 variables, 2 types, 1 constants",
                "wide keeps the types of the program: the result is long double",
                "s is without a (a bit-field), b (an array without a length)",
                "1 of the 2 macros that can have a value are constants",
            ],
            messages.Where(static message => !message.Contains("-fsyntax-only") && !message.Contains(" -E ")));
    }

    /// <summary>A build gives clang options that say what it writes, such as the file with the names of the headers for make.</summary>
    [Fact]
    public void OptionsForWhatClangWritesHaveNoEffect()
    {
        Write("include/part.h", "int function(char of[SIZE]);\n");
        Write("library.h", "#include <part.h>\n");

        var description = Read(
            _directory.FullName, ["library.h"],
            [
                "-P", "-c", "-MMD", "-MP", "-MF", "part.d", "-MTpart.o", "-Wp,-MD,other.d", "-Wp,-P,-DSIZE=1,-MMD,third.d", "-o", "part.o", "-opart.o", "--output=part.o", "--output", "part.o",
                "-dM", "-save-temps", "-E", "-Iinclude",
            ]);

        Assert.Equal(["function"], description.Functions.Keys);
        Assert.Equal(["library.h", "part.h"], _directory.GetFiles("*", SearchOption.AllDirectories).Select(static file => file.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>The size of a structure is the one of the build, for the one processor that there is.</summary>
    [Fact]
    public void OptionsDoNotChangeTheTarget()
    {
        Write("library.h", "typedef struct { char data[\n#ifdef __aarch64__\n32\n#else\n4\n#endif\n]; } block;\n");

        var description = Read(_directory.FullName, ["library.h"], ["--target=x86_64-unknown-linux-gnu", "-target", "x86_64-unknown-linux-gnu", "-xc++", "--sysroot=nowhere"]);

        Assert.Equal(32, Assert.IsType<DescribedRecord>(description.Types["block"]).Size);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-###")]
    [InlineData("-DX -fuse-line-directives")]
    public void TellsOfOptionsWithWhichClangDoesNotReadTheHeaders(string flags)
    {
        Write("library.h", "int function(void);\n");

        Assert.Equal($"clang does something else than read the headers with one of these options: {Shell.Line(flags.Split(' '))}", ProblemOf(["library.h"], flags.Split(' ')));
    }

    [Fact]
    public void TellsOfAFileOfOptions()
    {
        Write("library.h", "int function(void);\n");
        Write("options", "-o library.h");

        Assert.Equal("@options names a file with options, which is not read for headers: give the options themselves", ProblemOf(["library.h"], ["@options"]));
    }

    [Fact]
    public void AMacroWithTheNameOfATypeOfCIsNoneToTheQuestions()
    {
        Write("library.h", "typedef struct { int a; } s;\nint function(s *of);\n#define int long\n#define struct union\n#define char int\n");

        var description = Read(_directory.FullName, ["library.h"]);

        Assert.Equal(new CType.Basic(BasicType.I32), description.Functions["function"].Returns);
        Assert.Equal(4, Assert.IsType<DescribedRecord>(description.Types["s"]).Size);
    }

    [Fact]
    public void MacrosAreThoseOfTheOwnFilesAfterAllHeaders()
    {
        Write("first.h", "#include <system.h>\n#include \"part.h\"\n#define FIRST (PART + OF_SYSTEM)\n#define AGAIN 1\n#define enum struct\n#define typedef extern\n");
        Write("part.h", "#define PART 40\n");
        Write("second.h", "#undef AGAIN\n#define AGAIN 2\n");
        Write("system/system.h", "#define OF_SYSTEM 2\n");

        var description = Read(_directory.FullName, ["first.h", "second.h"], ["-isystem", "system", "-DOF_THE_BUILD=1", "-fno-show-source-location", "-fdiagnostics-format=msvc"]);

        Assert.Equal([("PART", 40), ("FIRST", 42), ("AGAIN", 2)], description.Constants.Select(static constant => (constant.Key, (int)constant.Value.Value)));
    }

    /// <summary>A text that was never meant to be an expression can have clang do anything: the types are there without the constants.</summary>
    [Fact]
    public void WithoutTheValuesOfTheMacrosThereAreStillTypes()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The clang of the test is a script for a shell.");
            return;
        }

        Write("library.h", "enum { MEMBER = 3 };\n#define ONE 1\nint function(void);\n");
        Write("clang", $"#!/bin/sh\ncase \"$*\" in *-ast-dump-filter=*) exec sleep 100;; esac\nexec {Clang.Path} \"$@\"\n");
        File.SetUnixFileMode(Path.Combine(_directory.FullName, "clang"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var messages = new List<string>();

        var request = RequestFor(_directory.FullName, ["library.h"]);
        var slow = HeaderReader.Read(request with { Clang = Path.Combine(_directory.FullName, "clang"), LimitOfMacros = new(TimeSpan.FromSeconds(1), 1000) }, new Collector(messages));
        var large = HeaderReader.Read(request with { LimitOfMacros = new(TimeSpan.FromMinutes(1), 1000) }, new Collector(messages));

        Assert.All([slow, large], static description =>
        {
            Assert.Equal(["function"], description.Functions.Keys);
            Assert.Equal(["MEMBER"], description.Constants.Keys);
        });
        Assert.Equal(
            [$"The macros of the headers do not become constants: {_directory.FullName}/clang has not ended after 1 seconds", $"The macros of the headers do not become constants: {Clang.Path} writes more than 0 MB"],
            messages.Where(static message => message.Contains("do not become")));
    }

    /// <summary>The code of a function can be nested deeper than the stack is, and the places in it still count: clang names a file only where it changes.</summary>
    [Fact]
    public void AFunctionInAHeaderCanBeOfAnyDepth()
    {
        const int Depth = 100_000;
        string within = string.Concat(Enumerable.Repeat("""{"kind":"IfStmt","range":{"begin":{},"end":{}},"inner":[{"kind":"Condition","type":{"qualType":"int"}},""", Depth));
        string json =
            """{ "kind": "TranslationUnitDecl", "inner": [{ "kind": "FunctionDecl", "loc": { "file": "a.h" }, "name": "deep", "inner": [{ "kind": "CompoundStmt", "inner": [""" + within +
            """{ "kind": "ReturnStmt", "range": { "begin": { "spellingLoc": { "file": "b.h" } }, "end": {} } }""" + string.Concat(Enumerable.Repeat("]}", Depth)) +
            """] }] }, { "kind": "FunctionDecl", "loc": { "line": 1 }, "name": "next" }] }""";

        Assert.Equal([("deep", "a.h"), ("next", "b.h")], ClangAst.Read(Encoding.UTF8.GetBytes(json)).Select(static node => (node.Name!, node.File!)));
    }

    [Fact]
    public void WhatHasAValueOfATypeThatIsTooLargeIsLeftOut()
    {
        Write("library.h",
            """
            struct large { char data[3000000000L]; };
            struct outer { struct large *to; struct large large; };
            struct large make(int n);
            int take(int n, struct large large);
            int point(struct large *large);
            extern struct large several[2];
            """);

        var description = Read(_directory.FullName, ["library.h"]);

        Assert.Equal(["point"], description.Functions.Keys);
        Assert.Equal(
            ["make: the result is a structure that is too large", "take: parameter 2 'large' is a structure that is too large"],
            description.Skipped.Select(static function => $"{function.Key}: {function.Value}"));
        Assert.Empty(description.Variables);
    }

    [Fact]
    public void FindsOwnDeclarationsInAPathOfAnyName()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A name there has no such characters.");
        Write("a \"b\" é\\c/part.h", "int function(void);\n");
        Write("library.h", "#include <part.h>\n");

        Assert.Equal(["function"], Read(_directory.FullName, ["library.h"], ["-I", "a \"b\" é\\c"]).Functions.Keys);
    }

    private void Write(string name, string text)
    {
        string path = Path.Combine(_directory.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string ProblemOf(string[] headers, string[]? flags = null) => Assert.Throws<ToolchainException>(() => Read(_directory.FullName, headers, flags)).Message;

    private static TypeDescription Read(string directory, string[] headers, string[]? flags = null, ILogger? logger = null) =>
        HeaderReader.Read(RequestFor(directory, headers) with { Flags = flags ?? [] }, logger ?? NullLogger.Instance);

    private static HeaderRequest RequestFor(string directory, string[] headers)
    {
        Assert.SkipWhen(Clang.Path is null, "clang was not found (PATH, or RILICA_CLANG).");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        return new HeaderRequest { Headers = headers, WayOfFlags = "an option", Directory = directory, Clang = Clang.Path!, ClangVersion = "a version", Sysroot = MuslSysroot.Path! };
    }

    /// <summary>Keeps what is logged.</summary>
    private sealed class Collector(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            messages.Add(formatter(state, exception));
    }
}
