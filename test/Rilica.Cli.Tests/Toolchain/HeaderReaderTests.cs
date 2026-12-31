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
    [InlineData("system")]
    [InlineData("lines")]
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
        Write("library.h", "struct s { int a : 1; char b[]; };\nlong double wide(struct s *s);\nextern struct t variable;\n");
        var messages = new List<string>();

        Read(_directory.FullName, ["library.h"], logger: new Collector(messages));

        Assert.Equal(
            [
                "The variable variable has no type: a structure without a definition",
                "library.h: 0 functions, 0 variables, 2 types, 0 constants",
                "wide keeps the types of the program: the result is long double",
                "s is without a (a bit-field), b (an array without a length)",
            ],
            messages.Where(static message => !message.Contains("-fsyntax-only") && !message.Contains(" -E ")));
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

    private string ProblemOf(string[] headers) => Assert.Throws<ToolchainException>(() => Read(_directory.FullName, headers)).Message;

    private static TypeDescription Read(string directory, string[] headers, string[]? flags = null, ILogger? logger = null)
    {
        Assert.SkipWhen(Clang.Path is null, "clang was not found (PATH, or RILICA_CLANG).");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        return HeaderReader.Read(
            new HeaderRequest { Headers = headers, Flags = flags ?? [], WayOfFlags = "an option", Directory = directory, Clang = Clang.Path!, ClangVersion = "a version", Sysroot = MuslSysroot.Path! },
            logger ?? NullLogger.Instance);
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
