using System.Reflection;
using System.Runtime.Loader;
using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica library</c>: assemblies for C# of libraries of C.</summary>
public sealed class LibraryCommandTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    /// <summary>A library of two files that uses the C library, with a function that no other needs.</summary>
    private string WordsLibrary() => _commandLine.Archive(
        "libwords.a",
        _commandLine.Compile("words.o",
            """
            #include <stdlib.h>
            #include <string.h>
            extern int longer(const char *a, const char *b);
            static int calls;
            char *words_join(const char *a, const char *b)
            {
                char *joined = malloc(strlen(a) + strlen(b) + 1);
                calls++;
                return joined ? strcat(strcpy(joined, a), b) : 0;
            }
            void words_free(char *text) { free(text); }
            int words_calls(void) { return calls; }
            const char *words_longest(const char *a, const char *b) { return longer(a, b) ? a : b; }
            """),
        _commandLine.Compile("longer.o", "#include <string.h>\nint longer(const char *a, const char *b) { return strlen(a) > strlen(b); }"),
        _commandLine.Compile("unused.o", "int words_unused(void) { return 1; }"));

    [Fact]
    public void MakesOneFileThatCSharpCalls()
    {
        _commandLine.Rilica("library", WordsLibrary(), "-o", "Words.dll",
            "--export", "words_join", "--export", "words_free", "--export", "words_calls", "--export", "words_longest").Succeeded();

        Assert.Equal(["words_calls", "words_free", "words_join", "words_longest"], _commandLine.ExportsOf("Words.dll"));

        // (as a program does that has nothing but this file)
        byte[] library = File.ReadAllBytes(_commandLine.At("Words.dll"));
        byte[] user = CSharp.CompileLibrary(
            "User",
            """
            using System.Runtime.InteropServices;
            using static Words.Exports;
            public static class User
            {
                public static unsafe string Run()
                {
                    fixed (byte* a = "left, "u8, b = "right"u8)
                    {
                        var joined = words_join(a, b);
                        string text = Marshal.PtrToStringUTF8((nint)joined)!;
                        words_free(joined);
                        words_free(words_join(a, b));
                        return $"{text}; {Marshal.PtrToStringUTF8((nint)words_longest(a, b))}; {words_calls()}";
                    }
                }
            }
            """,
            library);
        var context = new AssemblyLoadContext("user", isCollectible: true);
        context.LoadFromStream(new MemoryStream(library));
        Assert.Equal("left, right; left, ; 2", context.LoadFromStream(new MemoryStream(user)).GetType("User")!.GetMethod("Run")!.Invoke(null, null));
        context.Unload();
    }

    [Fact]
    public void IsWhatCompileMakesOfTheLineThatItTells()
    {
        var made = _commandLine.Rilica("library", WordsLibrary(), "-o", "Words.dll", "--export", "words_join", "--malloc", "musl", "-v").Succeeded();
        byte[] library = File.ReadAllBytes(_commandLine.At("Words.dll"));
        const string Before = "rilica: This does the same as: rilica ";
        string line = made.Error.Split('\n').Single(static line => line.StartsWith(Before, StringComparison.Ordinal)).Trim()[Before.Length..];
        Assert.Contains("malloc-musl.o", line);

        File.Delete(_commandLine.At("Words.dll"));
        // (no path here has a space in it. Those of Windows are in quotes, for their backslashes)
        _commandLine.Rilica(line.Replace("'", "").Split(' ')).Succeeded();

        Assert.Equal(library, File.ReadAllBytes(_commandLine.At("Words.dll")));
    }

    [Fact]
    public void ReadsTheIndexOfTheCLibrary()
    {
        string library = WordsLibrary();
        string sysroot = _commandLine.At("sysroot");
        Directory.CreateDirectory(Path.Combine(sysroot, "lib"));
        File.Copy(Path.Combine(MuslSysroot.Path!, "sysroot.json"), Path.Combine(sysroot, "sysroot.json"));
        foreach (string file in (string[])["libc.a", "crt1-reactor.o"])
        {
            File.Copy(MuslSysroot.PathOf(file), Path.Combine(sysroot, "lib", file));
        }

        _commandLine.Rilica("index", Path.Combine(sysroot, "lib", "libc.a")).Succeeded();
        var made = _commandLine.Rilica("library", library, "-o", "Words.dll", "--export", "words_join", "--sysroot", sysroot, "-v").Succeeded();

        Assert.Matches(@"Read \d+/1\d\d\d members of .*libc\.a using its index", made.Error);
    }

    [Fact]
    public void TakesNamesFromFilesAndPatterns()
    {
        string library = WordsLibrary();
        File.WriteAllText(_commandLine.At("names.txt"), "# what is public\nwords_join  # makes a text\n\n  words_free\n");

        _commandLine.Rilica("library", library, "-o", "Files.dll", "--export-file", "names.txt", "--export", "words_free").Succeeded();
        Assert.Equal(["words_free", "words_join"], _commandLine.ExportsOf("Files.dll"));

        _commandLine.Rilica("library", library, "-o", "Patterns.dll", "--export-pattern", "words_[cf]*", "--export-pattern", "long?r").Succeeded();
        Assert.Equal(["longer", "words_calls", "words_free"], _commandLine.ExportsOf("Patterns.dll"));
    }

    [Theory]
    [InlineData("My.Lib.dll", null, "My.Lib")]
    [InlineData("lua5.4.dll", null, "lua5_4")]
    [InlineData("words.dll", "Text.Words", "Text.Words")]
    public void NamesTheTypesAfterTheFile(string file, string? option, string @namespace)
    {
        _commandLine.Rilica(["library", WordsLibrary(), "-o", file, "--export", "words_calls", .. option is null ? [] : (string[])["--namespace", option]]).Succeeded();

        Assert.Equal(["words_calls"], _commandLine.ExportsOf(file, @namespace));
        Assert.Equal(Path.GetFileNameWithoutExtension(file), AssemblyName.GetAssemblyName(_commandLine.At(file)).Name);
    }

    [Fact]
    public void ShowsNothingButWhatIsNamedAlsoWithLinkTimeOptimization()
    {
        _commandLine.Rilica("library", WordsLibrary(), "-o", "Words.dll", "--whole-archive", "--lto", "--export-pattern", "words_*").Succeeded();

        Assert.Equal(["words_calls", "words_free", "words_join", "words_longest", "words_unused"], _commandLine.ExportsOf("Words.dll"));
    }

    [Fact]
    public void SaysWhereCompileHasAnotherOrder()
    {
        string archive = _commandLine.Archive("libw.a", _commandLine.Compile("inner.o", "__attribute__((weak)) int w(void) { return 2; }"));
        string input = _commandLine.Compile("w.o", "__attribute__((weak)) int w(void) { return 1; }");

        const string exception = "rilica: This does the same, except that it links the archives of --whole-archive before the other files: rilica compile ";
        Assert.Contains(exception, _commandLine.Rilica("library", input, archive, "--whole-archive", "--export", "w", "-o", "W.dll", "-v").Succeeded().Error);
        const string same = "rilica: This does the same as: rilica compile ";
        Assert.Contains(same, _commandLine.Rilica("library", archive, input, "--whole-archive", "--export", "w", "-o", "W.dll", "-v").Succeeded().Error);
    }

    [Fact]
    public void SaysWhatIsMissingOfAThinArchive()
    {
        File.WriteAllText(_commandLine.At("libthin.a"), $"!<thin>\n{"gone.o/",-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{100,-10}`\n");

        string error = _commandLine.Rilica("library", "libthin.a", "--list").Error;
        Assert.StartsWith("rilica: error: cannot open a member of the thin archive libthin.a: ", error);
        Assert.Contains("gone.o", error);
    }

    [Fact]
    public void WritesTheLinesOfTheSource()
    {
        string library = _commandLine.Compile("lines.o", "int one(void) { return 1; }", "-g");

        _commandLine.Rilica("library", library, "-o", "Lines.dll", "--export", "one", "--debug", "portable").Succeeded();

        Assert.True(File.Exists(_commandLine.At("Lines.pdb")));
    }

    [Fact]
    public void LinksWithTheLibrariesThatArePartOfTheCLibrary()
    {
        // (as a build finds them: libm.a is there, and nothing is in it)
        string[] libraries = [.. ((string[])["m", "rt", "pthread", "crypt", "util", "xnet", "resolv", "dl"]).Select(static name => MuslSysroot.PathOf($"lib{name}.a"))];
        string input = _commandLine.Compile("root.o", "#include <math.h>\ndouble root(double x) { return cbrt(x); }");

        _commandLine.Rilica(["library", input, .. libraries, "-o", "Root.dll", "--export", "root"]).Succeeded();

        Assert.Equal(["root"], _commandLine.ExportsOf("Root.dll"));
    }

    // ---- Errors ----

    [Fact]
    public void AsksForTheFunctionsToMakePublic()
    {
        var refused = _commandLine.Rilica("library", WordsLibrary(), "-o", "Words.dll");

        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("The inputs define 6: longer, words_calls, words_free, words_join, words_longest, ... (--list prints them all)", refused.Error);
        Assert.False(File.Exists(_commandLine.At("Words.dll")));

        // (an object without any says why)
        string hidden = _commandLine.Compile("hidden.o", """__attribute__((visibility("hidden"))) int a(void) { return 1; } int b;""");
        Assert.Contains("The inputs define none for others (1 data, 1 hidden)", _commandLine.Rilica("library", hidden, "-o", "Hidden.dll").Error);
    }

    [Theory]
    [InlineData(1, "the exported symbol 'words_split' is not defined", "-o", "Words.dll", "--export", "words_split")]
    [InlineData(1, "matches 'split_*'", "-o", "Words.dll", "--export-pattern", "split_*")]
    [InlineData(1, "has a [ without its ]", "-o", "Words.dll", "--export-pattern", "[")]
    [InlineData(1, "cannot read the names of functions", "-o", "Words.dll", "--export-file", "nowhere.txt")]
    [InlineData(1, "there is no directory", "-o", "nowhere/Words.dll", "--export", "words_join")]
    [InlineData(2, "no output file", "--export", "words_join")]
    [InlineData(2, "a class library is a file named NAME.dll", "-o", "libwords.so", "--export", "words_join")]
    [InlineData(2, "a class library is a file named NAME.dll", "-o", ".dll", "--export", "words_join")]
    [InlineData(2, "--namespace takes", "-o", "Words.dll", "--namespace", "a-b", "--export", "words_join")]
    [InlineData(2, "--malloc takes", "-o", "Words.dll", "--malloc", "mine", "--export", "words_join")]
    [InlineData(2, "--debug takes", "-o", "Words.dll", "--debug", "full", "--export", "words_join")]
    [InlineData(2, "--list writes no assembly", "--list", "-o", "Words.dll")]
    [InlineData(2, "--list writes no assembly", "--list", "--export", "words_join")]
    [InlineData(2, "--list writes no assembly", "--list", "--header", "words.h")]
    [InlineData(2, "--types names the types that are made of headers", "-o", "Words.dll", "--header", "words.h", "--types", "words.types.json")]
    [InlineData(2, "--header-flag is for --header", "-o", "Words.dll", "--header-flag=-DX", "--export", "words_join")]
    [InlineData(2, "--untyped is for --header or --types", "-o", "Words.dll", "--untyped", "words_join", "--export", "words_join")]
    [InlineData(1, "there is no header words.h", "-o", "Words.dll", "--header", "words.h")]
    [InlineData(1, "--clang names nowhere/clang, which is no program", "-o", "Words.dll", "--header", "words.h", "--clang", "nowhere/clang")]
    public void SaysWhatIsWrong(int exitCode, string message, params string[] options)
    {
        var refused = _commandLine.Rilica(["library", WordsLibrary(), .. options]);

        Assert.Equal(exitCode, refused.ExitCode);
        Assert.StartsWith("rilica: error: ", refused.Error);
        Assert.Contains(message, refused.Error);
        Assert.False(File.Exists(_commandLine.At("Words.dll")));
    }

    [Fact]
    public void RefusesAFileThatNoProgramIsLinkedWith()
    {
        string library = WordsLibrary();
        _commandLine.Rilica("library", library, "-o", "Words.dll", "--export", "words_join").Succeeded();
        File.Copy(_commandLine.At("Words.dll"), _commandLine.At("libwords.so"));
        File.WriteAllBytes(_commandLine.At("host.o"), Clang.Run("int a;", "host.c", [], "x86_64-unknown-linux-gnu"));
        File.WriteAllBytes(_commandLine.At("web.o"), Clang.Run("int a;", "web.c", [], Clang.Triple));
        File.WriteAllBytes(_commandLine.At("noise.o"), [0, 1, 2, 3]);

        foreach (var (input, message) in new[]
        {
            ("Words.dll", "Words.dll is a .NET assembly and cannot be linked into a C program: give the library for the target as an archive (libNAME.a)"),
            ("libwords.so", "libwords.so is a .NET assembly and cannot be linked into a C program"),
            ("host.o", "host.o is an object for x86-64: this linker is for aarch64-unknown-linux-musl"),
            ("web.o", "web.o is an object of WebAssembly: this linker is for aarch64-unknown-linux-musl"),
            ("noise.o", "noise.o: unknown file type"),
            ("nowhere.a", "cannot open nowhere.a: No such file or directory"),
        })
        {
            var refused = _commandLine.Rilica("library", library, input, "-o", "Other.dll", "--export", "words_join");
            Assert.Equal((1, true), (refused.ExitCode, refused.Error.StartsWith($"rilica: error: {message}", StringComparison.Ordinal)));
        }

        Assert.False(File.Exists(_commandLine.At("Other.dll")));
    }

    [Fact]
    public void RefusesALibraryThatCallsWhatNothingDefines()
    {
        string input = _commandLine.Compile("calls.o", "extern int missing(void); int call(void) { return missing(); }");

        var refused = _commandLine.Rilica("library", input, "-o", "Calls.dll", "--export", "call");

        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("missing", refused.Error);
        Assert.False(File.Exists(_commandLine.At("Calls.dll")));
    }
}
