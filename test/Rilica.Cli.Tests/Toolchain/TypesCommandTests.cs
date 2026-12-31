using System.Text;
using Rilica.Compiler.Types;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica types</c>, and what <c>rilica compile</c> makes of its description.</summary>
public sealed class TypesCommandTests : IDisposable
{
    private const string Header =
        """
        #include <stddef.h>
        #include "parts/shape.h"
        #define LENGTH(bytes) (bytes)
        /** Sums up. */
        long total(const struct shape *shapes, size_t count);
        const char *name_of(enum kind kind);
        extern const char version[];
        enum { NONE_AT_ALL = -1 };
        """;

    private const string Shape =
        """
        enum kind { ROUND, SQUARE = WITH_SQUARES };
        struct shape { enum kind kind; int sizes[4]; const struct shape *next; union { long l; char c[8]; } more; };
        """;

    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    private void WriteHeaders()
    {
        Assert.SkipWhen(Clang.Path is null, "clang was not found (PATH, or RILICA_CLANG).");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        Directory.CreateDirectory(_commandLine.At("include/parts"));
        File.WriteAllText(_commandLine.At("include/shapes.h"), Header);
        File.WriteAllText(_commandLine.At("include/parts/shape.h"), Shape);
    }

    [Fact]
    public void DescribesHeadersForCompile()
    {
        WriteHeaders();
        string bitcode = _commandLine.Compile(
            "shapes.o",
            """
            #include <shapes.h>
            const char version[] = "2.0";
            const char *name_of(enum kind kind) { return kind == SQUARE ? "square" : "round"; }
            long total(const struct shape *shapes, size_t count)
            {
                long sum = NONE_AT_ALL;
                for (; count--; shapes++)
                    for (const struct shape *s = shapes; s; s = s->next)
                        sum += s->sizes[3] + s->more.c[1];
                return sum;
            }
            """,
            "-Iinclude", "-DWITH_SQUARES=5");

        var made = _commandLine.Rilica("types", "include/shapes.h", "-o", "shapes.types.json", "--", "-DWITH_SQUARES=5").Succeeded();
        Assert.Equal(("", ""), (made.Output, made.Error));

        // (what the options of clang are is after --, wherever the others are)
        Assert.Equal(File.ReadAllText(_commandLine.At("shapes.types.json")), _commandLine.Rilica("types", "include/shapes.h", "--", "-DWITH_SQUARES=5").Succeeded().Output);

        _commandLine.Rilica(
            "compile", bitcode, "--export", "total", "--export", "name_of", "--export", "version", "--address-model", "host", "--types", "shapes.types.json",
            "--static-link", "--reference", typeof(LinuxSyscalls.LinuxSyscallHost).Assembly.Location, "--reference", typeof(Runtime.LinearMemory).Assembly.Location, "-o", "Shapes.dll").Succeeded();
        Assert.Equal(
            "10 square 2.0",
            _commandLine.Use(
                "Shapes.dll",
                """
                shape inner = new() { kind = kind.ROUND };
                inner.sizes[3] = 4;
                shape* outer = stackalloc shape[2];
                outer[0] = new() { kind = kind.SQUARE, next = &inner };
                outer[1].more.c[1] = 7;
                return $"{Exports.total(outer, 2)} {Marshal.PtrToStringUTF8((nint)Exports.name_of(outer->kind))} {Marshal.PtrToStringUTF8((nint)Exports.version())}";
                """));
    }

    [Fact]
    public void TellsWhatItDoesWhereItIsAsked()
    {
        WriteHeaders();

        var made = _commandLine.Rilica("types", "include/shapes.h", "-v", "--", "-DWITH_SQUARES=5").Succeeded();

        Assert.Contains("rilica: shapes.h: 2 functions, 1 variables, 3 types, 1 constants\n", made.Error.ReplaceLineEndings("\n"));
        Assert.Contains("-DWITH_SQUARES=5", made.Error);
        Assert.Equal(["total", "name_of"], TypeDescription.Read(Encoding.UTF8.GetBytes(made.Output), "output").Functions.Keys);
    }

    [Fact]
    public void AnErrorIsOneOfTheHeadersOrOfTheCommandLine()
    {
        WriteHeaders();

        var unknown = _commandLine.Rilica("types", "include/shapes.h", "-o", "shapes.types.json");
        Assert.Equal((1, ""), (unknown.ExitCode, unknown.Output));
        Assert.StartsWith("rilica: error: clang cannot read the headers:\n  ", unknown.Error.ReplaceLineEndings("\n"));
        Assert.Contains("use of undeclared identifier 'WITH_SQUARES'", unknown.Error);
        Assert.False(File.Exists(_commandLine.At("shapes.types.json")));

        var missing = _commandLine.Rilica("types", "missing.h");
        Assert.Equal((1, "rilica: error: there is no header missing.h"), (missing.ExitCode, missing.Error.Trim()));

        var none = _commandLine.Rilica("types", "include/shapes.h", "--clang", "no-clang");
        Assert.Equal((1, "rilica: error: --clang names no-clang, which is no program"), (none.ExitCode, none.Error.Trim()));

        Assert.NotEqual(0, _commandLine.Rilica("types", "--", "-DA").ExitCode);
    }
}
