using Microsoft.Extensions.Logging.Abstractions;
using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>The directory with the tools that a build calls. The compilers here are scripts that say which version they are.</summary>
public sealed class ToolchainDirectoryTests : IDisposable
{
    private const string Prefix = "aarch64-unknown-linux-musl-";
    private readonly CommandLine _commandLine = new();
    private readonly Sysroot _sysroot;

    public ToolchainDirectoryTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "There is no sh.");
        Directory.CreateDirectory(_commandLine.At("sysroot"));
        _sysroot = new Sysroot(_commandLine.At("sysroot"), null);
        _commandLine.Script("rilica", "printf '<%s>' \"$@\"");
    }

    public void Dispose() => _commandLine.Dispose();

    private string Clang(string name, string version) => _commandLine.Script(name, $"echo 'Some clang version {version} (x)'");

    private void Tool(string name, string version) => _commandLine.Script(name, $"echo 'a tool\nSome LLVM version {version}'");

    private ToolchainDirectory Find(params string[] compilers) =>
        ToolchainDirectory.Find(_sysroot, [_commandLine.At("rilica")], _commandLine.At("home"), compilers, _commandLine.At("path"), NullLogger.Instance);

    [Fact]
    public void HasScriptsThatCallTheToolWithWhatWasFound()
    {
        string clang = Clang("it's here/clang", "20.1.8");
        var toolchain = Find(clang);

        Assert.Equal((clang, _sysroot.Directory), (toolchain.Clang, toolchain.Sysroot));
        Assert.Equal(_commandLine.At("home/toolchains"), Path.GetDirectoryName(toolchain.Path));
        Assert.Matches("^aarch64-unknown-linux-musl-[0-9a-f]{16}$", Path.GetFileName(toolchain.Path));
        string Run(string tool) => _commandLine.Run(Path.Combine(toolchain.Path, tool), [], "-c", "a b").Succeeded().Output;
        Assert.Equal($"<cc><--rilica-clang={clang}><--rilica-sysroot={_sysroot.Directory}><--rilica-ld={toolchain.Path}/libexec/ld.lld><-c><a b>", Run($"bin/{Prefix}clang"));
        Assert.All([$"bin/{Prefix}cc", "shims/gcc", "shims/cc"], tool => Assert.Equal(Run($"bin/{Prefix}clang"), Run(tool)));
        Assert.Equal(Run($"bin/{Prefix}clang").Replace("<cc>", "<c++>"), Run($"bin/{Prefix}clang++"));
        Assert.All([$"bin/{Prefix}c++", "shims/g++", "shims/c++"], tool => Assert.Equal(Run($"bin/{Prefix}clang++"), Run(tool)));
        Assert.All([$"bin/{Prefix}strip", "bin/strip"], tool => Assert.Equal("<strip><-c><a b>", Run(tool)));
        Assert.Equal($"<ld.lld><--rilica-clang={clang}><-c><a b>", Run("libexec/ld.lld"));
        Assert.Equal($"<ld.lld><--rilica-clang={clang}><--sysroot={_sysroot.Directory}><-c><a b>", Run($"bin/{Prefix}ld"));
        Assert.Equal(Path.Combine(toolchain.Path, $"bin/{Prefix}ld"), ToolchainDirectory.LinkerToolOf(toolchain.Linker));
    }

    [Fact]
    public void TellsMesonAndCMakeOfTheTools()
    {
        string clang = Clang("clang", "20.1.8");
        var toolchain = ToolchainDirectory.Find(_sysroot, [_commandLine.At("rilica")], _commandLine.At("it's a home"), [clang], null, NullLogger.Instance);

        string cross = File.ReadAllText(Path.Combine(toolchain.Data, "meson/cross/rilica"));
        Assert.Contains($"\nc = '{Path.Combine(toolchain.Tools, Prefix + "clang").Replace("'", @"\'")}'\n", cross);
        Assert.Contains($"\npkg_config_libdir = '{_sysroot.Directory}/lib/pkgconfig'\n", cross);
        Assert.Contains($"  set(CMAKE_CXX_COMPILER [==[{Path.Combine(toolchain.Tools, Prefix + "clang++")}]==])\n", File.ReadAllText(toolchain.CMakeFile));
    }

    [Fact]
    public void IsMadeOnceForWhatItDependsOn()
    {
        string clang = Clang("clang", "20.1.8");
        var first = Find(clang);
        File.WriteAllText(Path.Combine(first.Path, "mark"), "");
        File.Delete(Path.Combine(first.Path, "libexec/ld.lld"));

        // (it is not looked at again, and nothing is written)
        Assert.Equal(first, Find(clang));
        string[] macOS = OperatingSystem.IsMacOS() ? ["macos"] : [];
        Assert.Equal(["bin", "libexec", .. macOS, "mark", "share", "shims", "toolchain.json"], Directory.GetFileSystemEntries(first.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // Another clang, one that was installed over it, another sysroot, and another tool are each another toolchain
        var paths = new List<string> { first.Path, Find(Clang("clang-20", "20.1.8")).Path };
        Clang("clang", "21.1.0");
        paths.Add(Find(clang).Path);
        File.WriteAllText(_commandLine.At("sysroot/sysroot.json"), "{}");
        paths.Add(Find(clang).Path);
        paths.Add(ToolchainDirectory.Find(_sysroot, ["dotnet", _commandLine.At("rilica.dll")], _commandLine.At("home"), [clang], null, NullLogger.Instance).Path);
        Assert.Equal(5, paths.Distinct().Count());
        Assert.Equal(5, Directory.GetDirectories(_commandLine.At("home/toolchains")).Length);
    }

    [Fact]
    public void CanBeMadeByManyAtOnce()
    {
        string clang = Clang("clang", "20.1.8");
        var toolchains = new ToolchainDirectory[8];
        Parallel.For(0, toolchains.Length, new ParallelOptions { MaxDegreeOfParallelism = toolchains.Length }, i => toolchains[i] = Find(clang));

        Assert.Single(toolchains.Distinct());
        Assert.Equal([toolchains[0].Path], Directory.GetDirectories(_commandLine.At("home/toolchains")));
    }

    [Fact]
    public void LinksToTheToolsOfItsClang()
    {
        Clang("llvm/bin/clang", "20.1.8");
        File.CreateSymbolicLink(_commandLine.At("clang"), "llvm/bin/clang");
        foreach (string tool in (string[])["llvm-ar", "llvm-ranlib"])
        {
            Tool("llvm/bin/" + tool, "20.1.8");
        }

        var toolchain = Find(_commandLine.At("clang"));
        Assert.Equal(_commandLine.At("clang"), toolchain.Clang); // (and not what it is a link to, which may be a cache)
        Assert.Equal(_commandLine.At("llvm/bin/llvm-ar"), new FileInfo(Path.Combine(toolchain.Path, $"bin/{Prefix}ar")).LinkTarget);
        string ranlib = Path.Combine(toolchain.Path, $"bin/{Prefix}ranlib"), nm = Path.Combine(toolchain.Path, $"bin/{Prefix}nm");
        Assert.Equal(_commandLine.At("llvm/bin/llvm-ranlib"), new FileInfo(ranlib).LinkTarget);
        Assert.False(File.Exists(nm));

        // Tools that are installed later are found, and other ones for those that have gone, in the directory that a build knows
        // (one that is older may not read what the compiler writes)
        Tool("path/llvm-nm-20", "20.1.0");
        Tool("path/llvm-ranlib", "19.1.7");
        File.Delete(_commandLine.At("llvm/bin/llvm-ranlib"));
        toolchain.AddTools(_commandLine.At("path"));
        Assert.Equal(_commandLine.At("path/llvm-nm-20"), new FileInfo(nm).LinkTarget);
        Assert.Equal(_commandLine.At("llvm/bin/llvm-ranlib"), new FileInfo(ranlib).LinkTarget);

        Tool("path/llvm-ranlib-20", "20.1.8");
        toolchain.AddTools(_commandLine.At("path"));
        Assert.Equal(_commandLine.At("path/llvm-ranlib-20"), new FileInfo(ranlib).LinkTarget);
        // (what is asked is the tool, and neither its place nor its name)
        File.Delete(ranlib);
        File.Delete(nm);
        Tool("llvm/bin/llvm-ranlib", "17.0.6");
        Tool("path/llvm-ranlib-20", "19.1.7");
        Tool("path/llvm-ranlib", "21.1.0");
        Tool("path/llvm-nm-20", "no");
        toolchain.AddTools(_commandLine.At("path"));
        Assert.Equal(_commandLine.At("path/llvm-ranlib"), new FileInfo(ranlib).LinkTarget);
        Assert.False(File.Exists(nm));
        Tool("path/llvm-nm-20", "20.1.8");
        toolchain.AddTools(_commandLine.At("path"));
        Assert.Equal([$"{Prefix}ar", $"{Prefix}c++", $"{Prefix}cc", $"{Prefix}clang", $"{Prefix}clang++", $"{Prefix}ld", $"{Prefix}nm", $"{Prefix}ranlib", $"{Prefix}strip", "strip"], Directory.GetFileSystemEntries(toolchain.Tools).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SaysThatTheToolIsGone()
    {
        var toolchain = Find(Clang("clang", "20.1.8"));
        File.Delete(_commandLine.At("rilica"));

        var result = _commandLine.Run(Path.Combine(toolchain.Path, $"bin/{Prefix}clang"), []);
        Assert.Equal((127, $"rilica: this toolchain was made by '{_commandLine.At("rilica")}', which is gone: configure the build again with the rilica that is there now\n"), (result.ExitCode, result.Error));
    }

    [Fact]
    public void TakesTheFirstClangThatItCanUse()
    {
        string old = Clang("old/clang", "17.0.6"), @new = Clang("new/clang", "99.0.0"), good = Clang("good/clang", "22.1.0"), other = _commandLine.Script("other/clang", "echo gcc");
        string apple = _commandLine.Script("apple/clang", "echo 'Apple clang version 21.0.0 (clang-2100.1.1.101)'"), install = OperatingSystem.IsMacOS() ? "install one (brew install llvm@22)" : "install one";
        Assert.Equal(good, Find(old, @new, other, apple, good).Clang);
        Assert.Equal(
            $"there is no clang 18 to 22, but {old} of version 17.0.6 and {@new} of version 99.0.0 and {other}, which is no clang and {apple} of version Apple 21.0.0: {install}, or name it with RILICA_CLANG",
            Assert.Throws<ToolchainException>(() => Find(old, @new, other, apple)).Message);
        Assert.Equal($"there is no clang 18 to 22: {install}, or name it with RILICA_CLANG", Assert.Throws<ToolchainException>(() => Find()).Message);
    }

    [Fact]
    public void LooksForClangOnThePath()
    {
        string clang19 = Clang("a/clang-19", "19.1.7"), clang = Clang("b/clang", "17.0.6"), clang21 = Clang("b/clang-21", "21.1.0");
        File.WriteAllText(_commandLine.At("a/clang"), "no program");
        Clang("b/clang-17", "17.0.6");
        string path = $"{_commandLine.At("none")}:{_commandLine.At("a")}:{_commandLine.At("b")}";

        Assert.Equal([clang, clang21, clang19], ClangLocatorTests.WithoutHomebrew(ClangLocator.Candidates(null, path)));
        Assert.Equal([clang19], ClangLocator.Candidates("clang-19", path));
        Assert.Equal([clang], ClangLocator.Candidates(clang, path));
        Assert.Equal("RILICA_CLANG names clang-20, which is no program", Assert.Throws<ToolchainException>(() => ClangLocator.Candidates("clang-20", path)).Message);
        Assert.Empty(ClangLocatorTests.WithoutHomebrew(ClangLocator.Candidates(null, null)));
    }
}
