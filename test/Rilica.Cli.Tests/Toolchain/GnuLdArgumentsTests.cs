using Rilica.Cli.Toolchain;
using Rilica.Compiler;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>The command line of GNU ld, as <c>rilica ld.lld</c> reads it.</summary>
public sealed class GnuLdArgumentsTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    private static GnuLdArguments Parse(params string[] arguments) => GnuLdArguments.Parse(arguments);

    private static string ErrorOf(params string[] arguments) => Assert.Throws<ToolchainException>(() => Parse(arguments)).Message;

    [Theory]
    [InlineData("-o", "app")]
    [InlineData("-oapp")]
    [InlineData("--output", "app")]
    [InlineData("--output=app")]
    public void ReadsTheOutputInEveryForm(params string[] arguments) => Assert.Equal("app", Parse(arguments).Output);

    [Fact]
    public void TakesALongNameWithOneDashUnlessItBeginsWithO()
    {
        Assert.Equal("/s", Parse("-sysroot=/s").Sysroot);
        Assert.Equal("/s", Parse("-sysroot", "/s").Sysroot);
        Assert.True(Parse("-shared").IsShared);
        Assert.Equal("utput=app", Parse("-output=app").Output); // (as GNU ld has it)
    }

    [Fact]
    public void KeepsTheOrderOfTheInputsAndWhichAreWhole()
    {
        var arguments = Parse(
            "a.o", "--whole-archive", "-lfoo", "--push-state", "--no-whole-archive", "b.a", "--pop-state", "-l", "bar", "--no-whole-archive", "--library=c", "-L", "x", "-Ly", "--library-path=z");

        Assert.Equal(
            [
                new GnuLdInput("a.o", IsLibrary: false, WholeArchive: false),
                new GnuLdInput("foo", IsLibrary: true, WholeArchive: true),
                new GnuLdInput("b.a", IsLibrary: false, WholeArchive: false),
                new GnuLdInput("bar", IsLibrary: true, WholeArchive: true),
                new GnuLdInput("c", IsLibrary: true, WholeArchive: false),
            ],
            arguments.Inputs);
        Assert.Equal(["x", "y", "z"], arguments.LibraryDirectories);
        Assert.Equal("--pop-state without a --push-state before it", ErrorOf("--pop-state"));
    }

    [Fact]
    public void TellsWhatHasNoEffect()
    {
        string[] words =
        [
            "-EL", "-z", "relro", "-znow", "--hash-style=gnu", "--build-id", "--build-id=sha1", "-m", "aarch64linux", "-maarch64elf", "-pie", "-dynamic-linker", "/lib/ld.so",
            "-plugin-opt=O2", "-(", "-)", "-O1", "-O", "2", "-s", "-S", "-x", "-X", "-rpath", "/lib", "-rpath=/lib", "-soname", "libx.so.1", "-hlibx.so.1", "-E", "-export-dynamic",
            "--threads", "--threads=4", "-Map", "app.map", "-Map=app.map", "-M", "--color-diagnostics=always", "--icf=all", "--version-script=x.map", "-mllvm", "-x",
            "--sort-common", "--sort-common=descending", "--sort-section", "alignment", "--sort-section=name", "--verbose", "--stats", "-t", "--trace", "--print-gc-sections", "--fix-cortex-a53-843419", "-w",
        ];
        var arguments = Parse(words);

        Assert.Empty(arguments.Inputs);
        Assert.Equal("a.out", arguments.Output);
        Assert.Contains("-z relro", arguments.WithoutEffect);
        Assert.Contains("-znow", arguments.WithoutEffect);
        Assert.Contains("-dynamic-linker /lib/ld.so", arguments.WithoutEffect);
        Assert.Contains("-Map=app.map", arguments.WithoutEffect);
        Assert.Contains("--version-script=x.map", arguments.WithoutEffect);
        Assert.Empty(Parse("--version-script=x.map", "--exclude-libs", "ALL", "-shared").WithoutEffect);
    }

    [Theory]
    [InlineData("unknown argument '--foo'", "--foo")]
    [InlineData("unknown argument '--foo=1'", "--foo=1")]
    [InlineData("unknown argument '--e'", "--e")]
    [InlineData("unknown argument '-sx'", "-sx")]
    [InlineData("-m elf_x86_64: this linker is for aarch64-unknown-linux-musl", "-m", "elf_x86_64")]
    [InlineData("--gc-sections=1: this argument takes no value", "--gc-sections=1")]
    [InlineData("-o: missing argument", "a.o", "-o")]
    [InlineData("--sysroot: missing argument", "--sysroot")]
    [InlineData("cannot open an output file without a name: No such file or directory", "a.o", "-o", "")]
    [InlineData("cannot open an output file without a name: No such file or directory", "a.o", "--output=")]
    [InlineData("cannot open an input without a name: No such file or directory", "a.o", "")]
    [InlineData("-T x.ld is not supported: the layout of a .NET assembly cannot be chosen", "-T", "x.ld")]
    [InlineData("-Ttext=0x1000 is not supported: the layout of a .NET assembly cannot be chosen", "-Ttext=0x1000")]
    [InlineData("--defsym=a=b is not supported", "--defsym=a=b")]
    [InlineData("--wrap malloc is not supported", "--wrap", "malloc")]
    [InlineData("-u main is not supported", "-u", "main")]
    [InlineData("-z muldefs is not supported: every symbol has one definition", "-z", "muldefs")]
    [InlineData("--unresolved-symbols=ignore-all is not supported: a symbol that nothing defines is an error", "--unresolved-symbols=ignore-all")]
    [InlineData("-e start is not supported: a program starts with the start file of the C library", "-e", "start")]
    [InlineData("--rilica-debug takes portable, embedded or none", "--rilica-debug=full")]
    [InlineData("--rilica-namespace takes names of C# with dots between them, not 'my-app'", "--rilica-namespace=my-app")]
    public void RefusesWhatItCannotDo(string message, params string[] arguments) => Assert.Equal(message, ErrorOf(arguments));

    [Fact]
    public void ReadsItsOwnOptions()
    {
        var arguments = Parse("--rilica-lto", "--rilica-debug", "--rilica-namespace=My.App", "--rilica-assembly-name=App");

        Assert.True(arguments.LinkTimeOptimization);
        Assert.Equal((DebugInformation.Embedded, "My.App", "App"), (arguments.Debug, arguments.Namespace, arguments.AssemblyName));
        Assert.Equal(DebugInformation.Portable, Parse("--rilica-debug=portable").Debug);
        Assert.Null(Parse().Debug);
    }

    [Fact]
    public void ReadsWhatIsPublicOfALibrary()
    {
        var arguments = Parse("-shared", "--rilica-export=a", "--rilica-export", "b", "--rilica-export-file=names", "--version-script", "x.map", "--version-script=y.map", "--exclude-libs=liba.a,libb.a:libc.a");

        Assert.True(arguments.IsShared);
        Assert.Equal(["a", "b"], arguments.Exports);
        Assert.Equal(["names"], arguments.ExportFiles);
        Assert.Equal(["x.map", "y.map"], arguments.VersionScripts);
        Assert.Equal(["liba.a", "libb.a", "libc.a"], arguments.ExcludedLibraries);
    }

    [Fact]
    public void ReadsWhatHasTheTypesOfALibrary()
    {
        string[] words = ["--rilica-header=a.h", "--rilica-header", "b.h", "--rilica-header-flag=-DX=1", "--rilica-header-flag=-Iinc", "--rilica-untyped=f"];
        var arguments = Parse(["-shared", "--rilica-clang=/bin/clang", .. words]);

        Assert.Equal("/bin/clang", arguments.Clang);
        Assert.Empty(arguments.WithoutEffect);
        var types = arguments.TypesOfLibrary()!;
        Assert.Equal(["a.h", "b.h"], types.Headers);
        Assert.Equal(["-DX=1", "-Iinc"], types.HeaderFlags);
        Assert.Equal((null, Directory.GetCurrentDirectory()), (types.File, types.Directory));
        Assert.Equal(["f"], arguments.Untyped);
        Assert.Equal(Path.GetFullPath("a.json"), Parse("-shared", "--rilica-types=a.json").TypesOfLibrary()!.FullPath);
        Assert.Null(Parse("-shared").TypesOfLibrary());

        // (LDFLAGS are of the programs too)
        Assert.Equal(["--rilica-header=a.h", "--rilica-header b.h", .. words[3..]], Parse(words).WithoutEffect);
    }

    [Theory]
    [InlineData("--rilica-types names the types that are made of headers, and --rilica-header the headers: only one of them can be", "--rilica-header=a.h", "--rilica-types=a.json")]
    [InlineData("--rilica-header-flag is for --rilica-header: there is no header to read", "--rilica-header-flag=-DX")]
    [InlineData("--rilica-header-flag is for --rilica-header: there is no header to read", "--rilica-header-flag=-DX", "--rilica-types=a.json")]
    [InlineData("--rilica-untyped is for --rilica-header or --rilica-types: without them, every function has the types of the program", "--rilica-untyped=f")]
    public void RefusesTypesThatContradictEachOther(string message, params string[] arguments) =>
        Assert.Equal(message, Assert.Throws<ToolchainException>(() => Parse(["-shared", .. arguments]).TypesOfLibrary()).Message);

    [Fact]
    public void TakesARuntimePathForADirectoryAndRefusesASymbolFile()
    {
        File.WriteAllText(_commandLine.At("symbols"), "");

        Assert.Equal(["-R/no/such/directory", $"-R {_commandLine.Directory}"], Parse("-R/no/such/directory", "-R", _commandLine.Directory).WithoutEffect);
        Assert.Contains(" is not supported: the symbols of a file cannot be used without linking it", ErrorOf("-R", _commandLine.At("symbols")));
    }

    [Theory]
    [InlineData("a b\n\tc", "a", "b", "c")]
    [InlineData("'a b' \"c \\\" d\" e\\ f", "a b", "c \" d", "e f")]
    [InlineData("a'b'c '' \"\"", "abc", "", "")]
    [InlineData("'a\\b' \"a\\\\b\"", "ab", "a\\b")]
    [InlineData("  \n")]
    public void ReadsTheQuotesOfAResponseFile(string text, params string[] words) => Assert.Equal(words, ResponseFile.Split(text));

    [Fact]
    public void ReadsResponseFilesInTheirPlace()
    {
        File.WriteAllText(_commandLine.At("inner"), "b.o");
        // (a backslash is none of a path there)
        File.WriteAllText(_commandLine.At("outer"), $"-o app\n@{_commandLine.At("inner").Replace('\\', '/')}");
        File.WriteAllText(_commandLine.At("endless"), $"@{_commandLine.At("endless").Replace('\\', '/')}");

        var arguments = Parse("a.o", $"@{_commandLine.At("outer")}", "c.o", "@none");

        Assert.Equal("app", arguments.Output);
        Assert.Equal(["a.o", "b.o", "c.o", "@none"], arguments.Inputs.Select(static input => input.Name));
        ErrorOf($"@{_commandLine.At("endless")}");
    }
}
