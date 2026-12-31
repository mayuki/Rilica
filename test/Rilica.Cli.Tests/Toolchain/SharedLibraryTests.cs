using System.Reflection;
using System.Runtime.Loader;
using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary><c>rilica ld.lld -shared</c>: class libraries in the place of shared ones.</summary>
public sealed class SharedLibraryTests : IDisposable
{
    /// <summary>What clang 18 has before and after the inputs of a shared library.</summary>
    private const string Begin = "--sysroot=<sysroot> -EL -z relro --hash-style=gnu --build-id --eh-frame-hdr -m aarch64linux -shared ";
    private const string Start = " crti.o crtbeginS.o -L<sysroot>/lib -plugin-opt=mcpu=generic ";
    private const string End = " -lgcc --as-needed -lgcc_s --no-as-needed -lc -lgcc --as-needed -lgcc_s --no-as-needed crtendS.o crtn.o";

    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    /// <summary>The path of a file as the lines have it, and so the messages, on every system.</summary>
    private string At(string name) => $"{_commandLine.Directory}/{name}";

    private void Links(string output, string inputs) => _commandLine.Links($"{Begin}-o <dir>/{output}{Start}{inputs}{End}");

    private string ErrorOf(string line) => _commandLine.ErrorOfLink(line);

    /// <summary>What the functions are of which a library shows some.</summary>
    private void CompileVisibilities() => _commandLine.Compile("kinds.o",
        """
        int plain(void) { return 1; }
        __attribute__((weak)) int weak(void) { return 2; }
        __attribute__((visibility("protected"))) int guarded(void) { return 3; }
        __attribute__((visibility("hidden"))) int hidden(void) { return 4; }
        static int own(void) { return 5; }
        int other_name(void) __attribute__((alias("own")));
        int data = 6;
        int declared(void);
        int uses(void) { return declared(); }
        """);

    [Fact]
    public void MakesTheFileThatIsAskedForAndOneForCSharp()
    {
        _commandLine.Compile("words.o",
            """
            #include <stdlib.h>
            #include <string.h>
            static int started;
            __attribute__((constructor)) static void start(void) { started = 40; }
            int words_started(void) { return ++started; }
            char *words_twice(const char *text) { char *result = malloc(2 * strlen(text) + 1); return strcat(strcpy(result, text), text); }
            void words_free(char *text) { free(text); }
            """,
            "-fPIC");
        Links("libwords.so.1.2", "-soname libwords.so.1 <dir>/words.o");

        Assert.Equal(["libwords.dll", "libwords.so.1.2", "words.c", "words.o"], _commandLine.Files);
        byte[] library = File.ReadAllBytes(At("libwords.dll"));
        Assert.Equal(library, File.ReadAllBytes(At("libwords.so.1.2")));
        Assert.Equal(["words_free", "words_started", "words_twice"], _commandLine.ExportsOf("libwords.dll"));

        byte[] user = CSharp.CompileLibrary(
            "User",
            """
            using System.Runtime.InteropServices;
            using static libwords.Exports;
            public static class User
            {
                public static unsafe string Run()
                {
                    fixed (byte* text = "ab"u8)
                    {
                        var twice = words_twice(text);
                        string result = $"{Marshal.PtrToStringUTF8((nint)twice)} {words_started()} {words_started()}";
                        words_free(twice);
                        return result;
                    }
                }
            }
            """,
            library);
        var context = new AssemblyLoadContext("user", isCollectible: true);
        context.LoadFromStream(new MemoryStream(library));
        Assert.Equal("abab 41 42", context.LoadFromStream(new MemoryStream(user)).GetType("User")!.GetMethod("Run")!.Invoke(null, null));
        context.Unload();

        // Another version takes the place of the assembly by its name, and the first one stays as it is
        _commandLine.Compile("words.o", "int words_new(void) { return 1; }");
        Links("libwords.so.2", "<dir>/words.o");
        Assert.Equal(["words_new"], _commandLine.ExportsOf("libwords.dll"));
        Assert.Equal(library, File.ReadAllBytes(At("libwords.so.1.2")));
    }

    [Theory]
    [InlineData("libz.so.1.3.1", "libz")]
    [InlineData("foo.so", "foo")]
    [InlineData("plugin", "plugin")]
    [InlineData("lib.sound.so", "lib.sound")]
    [InlineData("a.so.b.so", "a")]
    [InlineData("_x.cpython-313-aarch64-linux-gnu.so", "_x.cpython-313-aarch64-linux-gnu")]
    [InlineData("libfoo-1.2.so.0", "libfoo-1.2")]
    [InlineData("Foo.Bar.dll", "Foo.Bar")]
    [InlineData(".so", ".so")]
    [InlineData("", "")]
    public void NamesTheAssemblyAfterTheFile(string file, string name) => Assert.Equal(name, LibraryOutput.NameOf(file));

    [Theory]
    [InlineData("")]
    [InlineData("--rilica-lto ")]
    public void ShowsWhatAnElfFileWouldShow(string options)
    {
        CompileVisibilities();
        _commandLine.Compile("helper.o", "int helper(void) { return 7; }\nint declared(void) { return helper(); }");
        _commandLine.Archive("libhelper.a", "helper.o");
        _commandLine.Compile("extra.o", "int extra(void) { return 8; }");
        _commandLine.Archive("libextra.a", "extra.o");

        string[] own = ["guarded", "other_name", "plain", "uses", "weak"];
        Links("libkinds.so", options + "<dir>/kinds.o <dir>/libhelper.a <dir>/libextra.a");
        Assert.Equal(own, _commandLine.ExportsOf("libkinds.dll"));

        // Archives that are linked whole are shown, unless they are not to be
        const string whole = "<dir>/kinds.o --whole-archive <dir>/libhelper.a <dir>/libextra.a --no-whole-archive";
        Links("libkinds.so", options + whole);
        Assert.Equal([.. ((string[])[.. own, "declared", "extra", "helper"]).Order(StringComparer.Ordinal)], _commandLine.ExportsOf("libkinds.dll"));
        Links("libkinds.so", $"{options}--exclude-libs libhelper.a:libother.a {whole}");
        Assert.Equal([.. ((string[])[.. own, "extra"]).Order(StringComparer.Ordinal)], _commandLine.ExportsOf("libkinds.dll"));
        Links("libkinds.so", $"{options}--exclude-libs=ALL {whole}");
        Assert.Equal(own, _commandLine.ExportsOf("libkinds.dll"));
    }

    [Fact]
    public void LeavesOutWhatAVersionScriptHides()
    {
        _commandLine.Compile("names.o", "int foo(void) { return 1; } int foo_internal(void) { return 2; } int bar(void) { return 3; } __attribute__((visibility(\"hidden\"))) int hid(void) { return 4; }");
        File.WriteAllText(At("a.map"), "V1 { global: foo; hid; missing; local: *_internal; };");
        Links("libnames.so", "--version-script <dir>/a.map <dir>/names.o");
        Assert.Equal(["bar", "foo"], _commandLine.ExportsOf("libnames.dll"));

        File.WriteAllText(At("b.map"), "V2 { global: foo; local: *; } V1;");
        Links("libnames.so", "--version-script=<dir>/b.map <dir>/names.o");
        Assert.Equal(["foo"], _commandLine.ExportsOf("libnames.dll"));

        Assert.Equal("cannot open none.map: No such file or directory", ErrorOf(Begin + "--version-script=none.map -o <dir>/libnames.so crti.o <dir>/names.o -lc"));
        Assert.DoesNotContain("libnames.dll", _commandLine.Files);
    }

    [Fact]
    public void ShowsTheNamedFunctionsAlone()
    {
        CompileVisibilities();
        _commandLine.Compile("helper.o", "int declared(void) { return 7; }\nint helper(void) { return 8; }");
        _commandLine.Archive("libhelper.a", "helper.o");
        File.WriteAllText(At("names"), "# of the archive\nhelper\nplain\n");
        File.WriteAllText(At("all.map"), "{ local: *; };");

        Links("libkinds.so", "--rilica-export=hidden --rilica-export plain --rilica-export-file=<dir>/names --version-script=<dir>/all.map <dir>/kinds.o <dir>/libhelper.a");
        Assert.Equal(["helper", "hidden", "plain"], _commandLine.ExportsOf("libkinds.dll"));

        Assert.Contains("missing", ErrorOf(Begin + "--rilica-export=missing -o <dir>/libkinds.so crti.o <dir>/kinds.o <dir>/libhelper.a -lc"));
    }

    [Fact]
    public void MayShowNothing()
    {
        // (as the libraries by which scripts find out whether there can be shared ones)
        _commandLine.Compile("nothing.o", "static int f(void) { return 1; } int data = 1;");
        Links("libnothing.so", "<dir>/nothing.o");
        using var image = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(At("libnothing.so")));
        Assert.True(image.HasMetadata);

        if (!OperatingSystem.IsWindows())
        {
            _commandLine.Links(Begin + "-o /dev/null crti.o <dir>/nothing.o -lc");
            Assert.StartsWith("undefined symbols:\n  missing", ErrorOf($"{Begin}-o /dev/null crti.o <dir>/{_commandLine.Compile("bad.o", "int missing(void); int f(void) { return missing(); }")} -lc"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaysBesideAProgramOfItsName(bool isProgramFirst)
    {
        // Both have a tool.dll. The configure of zlib links two such files one after the other, and takes any message for a failure
        _commandLine.Compile("main.o", "#include <stdio.h>\nint main(void) { puts(\"program\"); return 0; }", "-g");
        _commandLine.Compile("library.o", "int run(void) { return 1; }", "-g");
        void Program() => _commandLine.Links("--sysroot=<sysroot> --rilica-debug=portable -o <dir>/tool crt1.o <dir>/main.o -lc");
        void Library(string options = "") => Links("tool.so", options + "--rilica-debug=portable <dir>/library.o");
        if (isProgramFirst)
        {
            Program();
            Library();
        }
        else
        {
            Library();
            Program();
        }

        Assert.Equal("program\n", _commandLine.Run(CommandLine.Dotnet, [], "tool.dll").Succeeded().Output);
        Assert.Equal(["run"], _commandLine.ExportsOf("tool.so", "tool"));
        Assert.Equal(["tool", "tool.dll", "tool.pdb", "tool.runtimeconfig.json", "tool.so"], FilesOf("tool"));

        Library("--rilica-assembly-name=ToolLibrary ");
        Assert.Equal(["run"], _commandLine.ExportsOf("ToolLibrary.dll"));
        Assert.Equal("ToolLibrary", AssemblyName.GetAssemblyName(At("tool.so")).Name);
        Assert.Equal(["ToolLibrary.dll", "ToolLibrary.pdb"], FilesOf("ToolLibrary"));
        Assert.Equal("program\n", _commandLine.Run(CommandLine.Dotnet, [], "tool.dll").Succeeded().Output);
    }

    private IEnumerable<string> FilesOf(string name) => _commandLine.Files.Where(file => file == name || file.StartsWith(name + ".", StringComparison.Ordinal));

    [Fact]
    public void WritesTheAssemblyAloneWhereItIsAskedFor()
    {
        _commandLine.Compile("f.o", "int f(void) { return 1; }");
        Links("My.Lib.dll", "--rilica-namespace=Other <dir>/f.o");
        Assert.Equal(["My.Lib.dll"], FilesOf("My.Lib"));
        Assert.Equal(["f"], _commandLine.ExportsOf("My.Lib.dll", "Other"));

        Assert.EndsWith("/My.Lib.dll has the name My.Lib", ErrorOf(Begin + "--rilica-assembly-name=Your.Lib -o <dir>/My.Lib.dll crti.o <dir>/f.o -lc"));
        Assert.Equal("--rilica-assembly-name takes a name, not 'a/b'", ErrorOf(Begin + "--rilica-assembly-name=a/b -o <dir>/x.so crti.o <dir>/f.o -lc"));
    }

    [Fact]
    public void ReplacesOnlyWhatSuchALinkHasMade()
    {
        _commandLine.Compile("f.o", "int f(void) { return 1; }");
        File.WriteAllText(At("libf.dll"), "something else");
        const string link = Begin + "-o <dir>/libf.so crti.o <dir>/f.o -lc";
        Assert.EndsWith("libf.dll already exists and was not made by this link: remove it, or give the output another name", ErrorOf(link));
        Assert.Equal("something else", File.ReadAllText(At("libf.dll")));

        File.Delete(At("libf.dll"));
        _commandLine.Links(link);
        _commandLine.Links(link);
        Assert.Equal(["libf.dll", "libf.so"], FilesOf("libf"));

        // An assembly that was asked for itself is replaced whatever it is, but not what is beside another's
        File.WriteAllText(At("Other.dll"), "something else");
        File.WriteAllText(At("Other.pdb"), "its symbols");
        Links("Other.dll", "<dir>/f.o");
        Assert.Equal("its symbols", File.ReadAllText(At("Other.pdb")));
        Links("Other.dll", "<dir>/f.o");
        Assert.Equal("its symbols", File.ReadAllText(At("Other.pdb")));

        // Nothing is left of the last link when one fails
        _commandLine.Compile("f.o", "int g(void); int f(void) { return g(); }");
        ErrorOf(link);
        Assert.Empty(FilesOf("libf"));
    }

    [Fact]
    public void LeavesTheFilesOfAnotherVersionWhereALinkFails()
    {
        _commandLine.Compile("f.o", "int f(void) { return 1; }", "-g");
        _commandLine.Compile("g.o", "int g(void); int f(void) { return g(); }");
        Links("libf.so.2", "--rilica-debug=portable <dir>/f.o");
        ErrorOf(Begin + "-o <dir>/libf.so.1 crti.o <dir>/g.o -lc");
        Assert.Equal(["libf.dll", "libf.pdb", "libf.so.2"], FilesOf("libf"));

        // (and what it had made itself is gone, with its symbols)
        ErrorOf(Begin + "-o <dir>/libf.so.2 crti.o <dir>/g.o -lc");
        Assert.Empty(FilesOf("libf"));
    }

    [Fact]
    public void DoesNotWriteIntoWhatALinkOfItsNamesLeadsTo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "An ordinary user makes no symbolic links there.");
        _commandLine.Compile("f.o", "int f(void) { return 1; }", "-g");
        File.WriteAllText(At("mine"), "mine");
        File.CreateSymbolicLink(At("libf.pdb"), "mine");
        Links("libf.so", "--rilica-debug=portable <dir>/f.o");
        Assert.Equal("mine", File.ReadAllText(At("mine")));
        Assert.Null(new FileInfo(At("libf.pdb")).LinkTarget);
    }

    [Fact]
    public void SaysWhatALibraryLacks()
    {
        _commandLine.Compile("f.o", "#include <string.h>\nint missing(void); int f(const char *text) { return missing() + strlen(text); }");
        Assert.Equal(
            $"undefined symbols:\n  missing (referenced by {At("f.o")})\nnote: a library for .NET takes no symbols from the program that loads it: all that it uses has to be linked into it",
            ErrorOf(Begin + "-o <dir>/libf.so crti.o crtbeginS.o <dir>/f.o -lc crtendS.o crtn.o"));

        // Without the C library a function that nothing defines is an error too, and what needs none is a library of functions alone
        string error = ErrorOf(Begin + "-o <dir>/libf.so <dir>/f.o");
        Assert.StartsWith("undefined symbols:\n", error);
        Assert.Contains($"\n  strlen (referenced by {At("f.o")})", error);
        Assert.EndsWith("\nnote: the command line has no -lc (-nodefaultlibs or -nolibc)", error);
        _commandLine.Compile("add.o", "int add(int a, int b) { return a + b; }");
        _commandLine.Links(Begin + "-o <dir>/libadd.so <dir>/add.o");
        Assert.Equal(["add"], _commandLine.ExportsOf("libadd.dll"));

        Assert.Equal("a library that uses the C library needs its start file, which -nostartfiles leaves out", ErrorOf(Begin + "-o <dir>/libadd.so <dir>/add.o -lc"));
        Assert.Equal("Scrt1.o starts a program, and -shared makes a library", ErrorOf(Begin + "-o <dir>/libadd.so Scrt1.o crti.o <dir>/add.o -lc"));

        // A library that was made is none to link with
        Links("libadd.so", "<dir>/add.o");
        _commandLine.Compile("main.o", "int add(int, int); int main(void) { return add(1, 2); }");
        Assert.Contains("libadd.so is a .NET assembly and cannot be linked into a C program", ErrorOf("--sysroot=<sysroot> -o <dir>/app crt1.o <dir>/main.o -L<dir> -ladd -lc"));
    }

    [Fact]
    public void TellsTheLineOfCompileThatDoesTheSame()
    {
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        _commandLine.Compile("f.o", "#include <stdlib.h>\nvoid *f(void) { return malloc(1); } int g(void) __attribute__((alias(\"h\"))); __attribute__((visibility(\"hidden\"))) int h(void) { return 1; }");
        File.WriteAllText(At("f.map"), "{ local: x*; };");
        string[] line = [.. (Begin + "--version-script=<dir>/f.map -o <dir>/libf-1.so.2.3 crti.o <dir>/f.o -lc").Replace("<sysroot>", MuslSysroot.Path).Replace("<dir>", _commandLine.Directory).Split(' ')];
        string error = _commandLine.RilicaWith([("RILICA_VERBOSE", "1")], ["ld.lld", .. line]).Succeeded().Error;
        Assert.Contains("\nrilica ld.lld: Public functions (2): f g (alias)\n", error.ReplaceLineEndings("\n"));
        Assert.Contains("\nrilica ld.lld: Not public: 1 hidden\n", error.ReplaceLineEndings("\n"));

        byte[] library = File.ReadAllBytes(At("libf-1.so.2.3"));
        File.Delete(At("libf-1.so.2.3"));
        const string before = "rilica ld.lld: This does the same as: rilica ";
        string compile = error.Split('\n').Single(static line => line.StartsWith(before, StringComparison.Ordinal)).Trim()[before.Length..];
        _commandLine.Rilica(compile.Replace("'", "").Split(' ')).Succeeded();
        Assert.Equal(library, File.ReadAllBytes(At("libf-1.so.2.3")));
    }
}
