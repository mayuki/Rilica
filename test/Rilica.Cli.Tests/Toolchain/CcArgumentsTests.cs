using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>What <c>rilica cc</c> gives clang of a command line.</summary>
public sealed class CcArgumentsTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    /// <summary>The contents of the response files that were made.</summary>
    private readonly List<string> _made = [];

    public void Dispose() => _commandLine.Dispose();

    private CcArguments Parse(params string[] arguments) => CcArguments.Parse(arguments, content =>
    {
        _made.Add(content);
        return "/made";
    });

    [Fact]
    public void LeavesWhatIsClangsAsItIs()
    {
        string[] arguments =
        [
            "-O2", "-g", "-fPIC", "-pthread", "-DA=-fno-lto", "-I", "include", "-Wl,-rpath,/lib", "-Xlinker", "--gc-sections", "-flto", "-flto=full", "-fno-fat-lto-objects",
            "-c", "a.c", "-o", "a.o", "-MMD", "-MF", "a.d", "@none", "--config=x.cfg", "-",
        ];
        var parsed = Parse(arguments);

        Assert.Equal(arguments, parsed.Arguments);
        Assert.True(parsed.MakesObjects);
        Assert.Null(parsed.Sysroot);
        Assert.False(parsed.AsksForLinker);
    }

    [Theory]
    [InlineData("-flto=thin")]
    [InlineData("-flto=auto")]
    [InlineData("-flto=jobserver")]
    public void MakesOneKindOfBitcode(string option)
    {
        var parsed = Parse("-c", option, "a.c");
        Assert.Equal(["-c", "a.c"], parsed.Arguments);
        Assert.Equal([option], parsed.OtherLinkTimeOptimization);
    }

    [Theory]
    [InlineData("-fno-lto")]
    [InlineData("-ffat-lto-objects")]
    public void MakesNoMachineCode(string option)
    {
        var parsed = Parse("-c", option, "a.c");
        Assert.Equal(["-c", "a.c"], parsed.Arguments);
        Assert.Equal([option], parsed.MachineCode);
    }

    [Fact]
    public void SaysNothingOfPositions() => Assert.Equal(["-static", "-Wl,-no-pie", "-Xlinker", "-no-pie", "a.o"], Parse("-static", "-no-pie", "-Wl,-no-pie", "-Xlinker", "-no-pie", "a.o").Arguments);

    [Fact]
    public void TakesNoOtherLinker() => Assert.Equal(["a.o"], Parse("-fuse-ld=lld", "--ld-path=/usr/bin/ld.lld", "a.o").Arguments);

    [Theory]
    [InlineData("-E")]
    [InlineData("-M")]
    [InlineData("-MM")]
    [InlineData("-S")]
    [InlineData("-fsyntax-only")]
    public void KnowsWhatMakesNoObject(string option) => Assert.False(Parse(option, "a.c").MakesObjects);

    [Theory]
    [InlineData("--target=aarch64-unknown-linux-musl")]
    [InlineData("--target=aarch64-linux-musl")]
    [InlineData("-target", "arm64-alpine-linux-musl")]
    [InlineData("--target", "aarch64-linux-musl")]
    public void TakesItsOwnTarget(params string[] target) => Assert.Equal(["-c", "a.c"], Parse(["-c", .. target, "a.c"]).Arguments);

    [Theory]
    [InlineData("--target=x86_64-linux-gnu")]
    [InlineData("--target=aarch64-linux-gnu")]
    [InlineData("-target", "aarch64-apple-darwin")]
    [InlineData("-target", "armv7-linux-musleabihf")]
    public void RefusesAnotherTarget(params string[] target) =>
        Assert.Equal($"this compiler is for aarch64-unknown-linux-musl, not {target[^1].Replace("--target=", "")}", Assert.Throws<ToolchainException>(() => Parse(target)).Message);

    [Theory]
    [InlineData("-mbig-endian")]
    [InlineData("-EB")]
    public void RefusesTheOtherOrderOfBytes(string option) =>
        Assert.Equal($"this compiler is for aarch64-unknown-linux-musl, and has no {option}", Assert.Throws<ToolchainException>(() => Parse(option, "a.c")).Message);

    [Fact]
    public void KnowsAValueFromAnArgument()
    {
        // (a file may have any name, and what the preprocessor is told is its own)
        string[] arguments = ["-o", "-fno-lto", "-include", "--target=x", "-Xclang", "-S", "-MF", "-E", "--", "-fno-lto", "-S"];
        var parsed = Parse(arguments);

        Assert.Equal(arguments, parsed.Arguments);
        Assert.True(parsed.MakesObjects);
        Assert.Empty(parsed.MachineCode);
        Assert.Equal(["-o"], Parse("-o").Arguments);
    }

    [Fact]
    public void FindsTheSysrootAndTheQuestionForTheLinker()
    {
        Assert.Equal("/s", Parse("--sysroot=/s").Sysroot);
        var parsed = Parse("--sysroot", "/s", "a.c");
        Assert.Equal("/s", parsed.Sysroot);
        Assert.Equal(["--sysroot", "/s", "a.c"], parsed.Arguments);

        // (a Makefile has an empty variable there, and clang would take the root of the host)
        parsed = Parse("--sysroot=", "--sysroot", "", "a.c");
        Assert.Null(parsed.Sysroot);
        Assert.Equal(["a.c"], parsed.Arguments);

        Assert.True(Parse("-print-prog-name=ld").AsksForLinker);
        Assert.False(Parse("-print-prog-name=ar").AsksForLinker);
    }

    [Fact]
    public void WritesAResponseFileAnewOnlyIfItLosesSomething()
    {
        string plain = "@" + _commandLine.At("plain"), changed = "@" + _commandLine.At("changed");
        File.WriteAllText(_commandLine.At("plain"), "-O2 -c");
        File.WriteAllText(_commandLine.At("inner"), "-fno-lto b.c");
        File.WriteAllText(_commandLine.At("changed"), $"-DX='a \"b\\\\' @{_commandLine.At("inner").Replace('\\', '/')} -E");

        var parsed = Parse(plain, changed, "a.c");
        Assert.Equal([plain, "@/made", "a.c"], parsed.Arguments);
        Assert.Equal(["-DX=a \"b\\", "b.c", "-E"], ResponseFile.Split(Assert.Single(_made)));
        Assert.Equal(["-fno-lto"], parsed.MachineCode);
        Assert.False(parsed.MakesObjects);

        // (where there can be no such file, the arguments are in its place)
        Assert.Equal([plain, "-DX=a \"b\\", "b.c", "-E", "a.c"], CcArguments.Parse([plain, changed, "a.c"], static _ => null).Arguments);
    }
}
