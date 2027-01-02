using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>What <c>rilica ld.lld</c> links for the inputs of a command line. The sysroot is one of empty archives.</summary>
public sealed class GnuLdInputsTests : IDisposable
{
    private readonly CommandLine _commandLine = new();
    private readonly Sysroot _sysroot;

    public GnuLdInputsTests()
    {
        foreach (string library in (string[])["libc.a", "libm.a", "libc++.a", "libc++abi.a"])
        {
            MakeArchive("sysroot/lib/" + library);
        }

        Make("sysroot/lib/crt1.o", "; ModuleID = 'crt1'\n");
        _sysroot = Sysroot.Find(_commandLine.At("sysroot"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    public void Dispose() => _commandLine.Dispose();

    private void Make(string name, string content = "; ModuleID = 'x'\n")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_commandLine.At(name))!);
        File.WriteAllText(_commandLine.At(name), content);
    }

    private void MakeArchive(string name) => Make(name, "!<arch>\n");

    private GnuLdInputs Read(params string[] arguments) => GnuLdInputs.Read(GnuLdArguments.Parse(arguments), _sysroot);

    /// <summary>The names of what is linked, relative to the directory; with a star for an archive that is linked whole.</summary>
    private string[] NamesOf(params string[] arguments) =>
        [.. Read(arguments).Sources.Select(source => (source is { IsArchive: true, WholeArchive: true } ? "*" : "") + Path.GetRelativePath(_commandLine.Directory, source.Path).Replace('\\', '/'))];

    private string ErrorOf(params string[] arguments) => Assert.Throws<ToolchainException>(() => Read(arguments)).Message;

    [Theory]
    [InlineData("Scrt1.o", "crti.o", "crtbeginS.o", "crtendS.o", "crtn.o")]
    [InlineData("rcrt1.o", "crti.o", "crtbeginS.o", "crtendS.o", "crtn.o")]
    [InlineData("SYSROOT/lib/crt1.o", "crti.o", "crtbeginT.o", "crtend.o", "crtn.o")]
    [InlineData("gcrt1.o", "crti.o", "/usr/lib/clang/22/lib/linux/clang_rt.crtbegin-aarch64.o", "/usr/lib/clang/22/lib/linux/clang_rt.crtend-aarch64.o", "crtn.o")]
    public void HasTheStartFileOfTheSysrootForThoseOfTheCompiler(string start, string init, string begin, string end, string fini)
    {
        Make("a.o");
        string[] arguments =
        [
            start.Replace("SYSROOT", _sysroot.Directory), init, begin, _commandLine.At("a.o"), "-lgcc", "--as-needed", "-lgcc_s", "--no-as-needed", "-lc",
            "/usr/lib/clang/22/lib/linux/libclang_rt.builtins-aarch64.a", end, fini,
        ];

        var inputs = Read(arguments);
        Assert.Equal((true, true), (inputs.HasStartFile, inputs.HasCLibrary));
        Assert.Equal(["sysroot/lib/crt1.o", "a.o", "sysroot/lib/libc.a"], NamesOf(arguments));
    }

    [Fact]
    public void HasTheStartFileOfALibraryForThoseOfTheCompiler()
    {
        Make("a.o");
        Make("sysroot/lib/crt1-reactor.o");
        MakeArchive("libown.a");
        string[] arguments = ["-shared", "crti.o", "crtbeginS.o", _commandLine.At("a.o"), "--whole-archive", _commandLine.At("libown.a"), "-lm", "--no-whole-archive", "-lgcc", "-lc", "crtendS.o", "crtn.o"];

        var inputs = Read(arguments);
        Assert.Equal((true, true), (inputs.HasStartFile, inputs.HasCLibrary));
        Assert.Equal(["sysroot/lib/crt1-reactor.o", "a.o", "*libown.a", "*sysroot/lib/libm.a", "sysroot/lib/libc.a"], NamesOf(arguments));
        Assert.Equal(["a.o", "libown.a"], inputs.Own.Select(static source => Path.GetFileName(source.Path)));

        Assert.False(Read("-shared", _commandLine.At("a.o")).HasStartFile);
        Assert.Equal("crt1.o starts a program, and -shared makes a library", ErrorOf("-shared", "crt1.o"));
    }

    [Fact]
    public void AddsNothingThatTheCommandLineHasNot()
    {
        Make("a.o");
        var inputs = Read(_commandLine.At("a.o"));

        Assert.Equal((false, false), (inputs.HasStartFile, inputs.HasCLibrary));
        Assert.Single(inputs.Sources);
    }

    [Fact]
    public void LinksAStartFileOfTheUsers()
    {
        Make("own/crt1.o");
        Make("own/crti.o");
        string[] arguments = [_commandLine.At("own/crt1.o"), _commandLine.At("own/crti.o"), "-lc"];

        Assert.False(Read(arguments).HasStartFile);
        Assert.Equal("cannot open none/crt1.o: No such file or directory", ErrorOf("none/crt1.o", "-lc"));
        Assert.Equal(["own/crt1.o", "own/crti.o", "sysroot/lib/libc.a"], NamesOf(arguments));
    }

    [Fact]
    public void LooksForLibrariesInTheOrderOfTheDirectories()
    {
        MakeArchive("one/libfoo.a");
        MakeArchive("two/libfoo.a");
        MakeArchive("two/libbar.a");
        MakeArchive("two/special.lib");
        MakeArchive("sysroot/opt/libbaz.a");
        Make("one/libbar.so", "GROUP ( libbar.a )");
        string one = $"-L{_commandLine.At("one")}", two = $"-L{_commandLine.At("two")}";

        Assert.Equal(["one/libfoo.a"], NamesOf(one, two, "-lfoo"));
        Assert.Equal(["two/libfoo.a"], NamesOf("-lfoo", two, one)); // (every directory is for every library)
        Assert.Equal(["two/libbar.a"], NamesOf(one, two, "-lbar"));
        Assert.Equal(["two/special.lib"], NamesOf(one, two, "-l:special.lib"));
        Assert.Equal(["sysroot/opt/libbaz.a"], NamesOf("-L=/opt", "-lbaz"));
        Assert.Equal("unable to find library -lqux", ErrorOf(one, two, "-lqux"));
        Assert.Equal("unable to find library -l:special.lib", ErrorOf(one, "-l:special.lib"));
        Assert.Contains("libbar.so is a linker script, which cannot be linked", ErrorOf(one, "-lbar"));
    }

    [Fact]
    public void TakesALibraryOfTheUsersBeforeItLeavesOneOfTheCompilersOut()
    {
        MakeArchive("own/libatomic.a");
        MakeArchive("own/libgcc.a");

        Assert.Empty(NamesOf("-latomic", "-lunwind", "-lssp", "-lssp_nonshared", "-lgcc", "-lgcc_eh", "-lgcc_s", "-lclang_rt.builtins-aarch64"));
        Assert.Equal(["own/libatomic.a"], NamesOf($"-L{_commandLine.At("own")}", "-latomic", "-lgcc"));
    }

    [Fact]
    public void HasTheCLibraryForItsParts()
    {
        Assert.Equal(["sysroot/lib/libm.a", "sysroot/lib/libc.a"], NamesOf("-lm", "-lpthread", "-ldl", "-lc"));
        Assert.True(Read("-lpthread").HasCLibrary);
        Assert.False(Read("-lm").HasCLibrary);
        Assert.Equal(["sysroot/lib/libc++.a", "sysroot/lib/libc++abi.a"], NamesOf("-lstdc++"));
        Assert.Equal(["sysroot/lib/libc++.a", "sysroot/lib/libc++abi.a"], NamesOf("-lc++", "-lc++abi"));
        Assert.Equal(["sysroot/lib/libc++abi.a"], NamesOf("-lsupc++"));
    }

    [Fact]
    public void LinksAnArchiveOnceAndWholeIfItIsWholeAnywhere()
    {
        MakeArchive("libfoo.a");
        MakeArchive("libbar.a");
        string foo = _commandLine.At("libfoo.a"), bar = _commandLine.At("libbar.a"), here = $"-L{_commandLine.Directory}";

        Assert.Equal(["libfoo.a", "libbar.a"], NamesOf(here, foo, bar, "-lfoo", foo));
        Assert.Equal(["*libfoo.a", "libbar.a"], NamesOf(foo, bar, "--whole-archive", foo));
        Assert.Equal(["*libfoo.a", "libbar.a"], NamesOf("--whole-archive", foo, "--no-whole-archive", bar, foo));
        Assert.Equal(["*libfoo.a", "libbar.a"], NamesOf("--push-state", "--whole-archive", foo, "--pop-state", bar));
    }

    [Fact]
    public void RefusesWhatIsNoInputOfALink()
    {
        string At(string name) => _commandLine.At(name);
        File.Copy(typeof(Sysroot).Assembly.Location, At("libz.so"));
        File.WriteAllText(At("app"), Launcher.TextFor("app", ofCargo: null, "0 0", []));
        Make("libc.so", "/* GNU ld script */\nGROUP ( /lib/libc.so.6 )");
        File.WriteAllBytes(At("picture.o"), [0x89, .. "PNG\r\n"u8, 0, 0]);
        File.WriteAllBytes(At("wasm.o"), [0, .. "asm"u8, 1, 0, 0, 0]);

        const string assembly = " is a .NET assembly and cannot be linked into a C program: give the library for the target as an archive (libNAME.a)";
        Assert.Equal(At("libz.so") + assembly, ErrorOf(At("libz.so")));
        Assert.Equal(At("libz.so") + assembly, ErrorOf($"-L{_commandLine.Directory}", "-lz"));
        Assert.Equal($"{At("app")} is a script that starts a program which rilica made, and no object", ErrorOf(At("app")));
        Assert.StartsWith($"{At("libc.so")} is a linker script", ErrorOf(At("libc.so")));
        Assert.Equal($"{At("picture.o")}: unknown file type", ErrorOf(At("picture.o")));
        Assert.StartsWith($"{At("wasm.o")} is an object of WebAssembly", ErrorOf(At("wasm.o")));
        Assert.Equal($"cannot open {At("none.o")}: No such file or directory", ErrorOf(At("none.o")));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(At("libz.so.1"), "libz.so");
            Assert.Equal(At("libz.so.1") + assembly, ErrorOf(At("libz.so.1")));
        }
    }

    [Fact]
    public void RefusesMachineCodeOfAnotherProcessorAndSharedObjects()
    {
        Assert.SkipWhen(Clang.Path is null, "There is no clang.");
        Make("x.c", "int f(void) { return 1; }");
        void Compile(string triple, string output) =>
            _commandLine.Run(Clang.Path!, [], $"--target={triple}", "-ffreestanding", "-c", "x.c", "-o", output).Succeeded();
        Compile("x86_64-unknown-linux-gnu", "x64.o");
        Compile("aarch64-unknown-linux-musl", "arm64.o");
        byte[] shared = File.ReadAllBytes(_commandLine.At("arm64.o"));
        shared[16] = 3; // ET_DYN
        File.WriteAllBytes(_commandLine.At("libx.so.1"), shared);

        Assert.Equal(["arm64.o"], NamesOf(_commandLine.At("arm64.o")));
        string error = ErrorOf(_commandLine.At("x64.o"));
        Assert.Contains("x86-64", error);

        // (an archive may have some for another processor, unless all of it is to be linked)
        string archive = _commandLine.Archive("libboth.a", "arm64.o", "x64.o");
        Assert.Equal(["libboth.a"], NamesOf(_commandLine.At(archive)));
        Assert.Equal(error.Replace("x64.o", "libboth.a(x64.o)"), ErrorOf("--whole-archive", _commandLine.At(archive)));
        Assert.EndsWith(": this linker is for aarch64-unknown-linux-musl", error);
        archive = _commandLine.Archive("libother.a", "x64.o");
        Assert.Equal(
            $"{_commandLine.At(archive)} has no object for aarch64-unknown-linux-musl: {error.Replace("x64.o", "libother.a(x64.o)")}",
            ErrorOf(_commandLine.At(archive)));
        Assert.EndsWith(", which cannot be linked: give the library as an archive (libNAME.a)", ErrorOf(_commandLine.At("libx.so.1")));
    }

    /// <summary>
    /// The ar of macOS leaves out what is not for macOS, and says that all is well. LLVM's has a table of symbols there as well, and
    /// makes an empty archive only where it is given nothing.
    /// </summary>
    [Fact]
    public void TellAnArchiveThatHasLostItsObjectsFromAnEmptyOne()
    {
        string Archive(string file, string table, int length)
        {
            File.WriteAllText(_commandLine.At(file), $"!<arch>\n{$"#1/{length}",-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{length + 8,-10}`\n{table.PadRight(length + 8, '\0')}");
            return _commandLine.At(file);
        }

        Assert.Equal(["libempty.a"], NamesOf(Archive("libempty.a", "__.SYMDEF", 12)));
        string lost = Archive("liblost.a", "__.SYMDEF SORTED", 20);
        Assert.StartsWith($"{lost} is empty: the ar and the libtool of macOS leave out objects that are not for macOS.", ErrorOf(lost));
    }
}
