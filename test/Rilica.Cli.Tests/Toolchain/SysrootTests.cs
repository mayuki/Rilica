using Microsoft.Extensions.Logging;
using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Which sysroot the tool takes, and which it refuses.</summary>
public sealed class SysrootTests : IDisposable
{
    private static readonly string Description =
        $$"""{ "format": 1, "target": "aarch64-unknown-linux-musl", "interface": {{Sysroot.Interface}}, "libc": "musl 1.2.6", "clang": "18.1.3", "sources": "0123" }""";

    private readonly CommandLine _commandLine = new();
    private readonly StringWriter _messages = new();

    public void Dispose() => _commandLine.Dispose();

    /// <summary>Makes what looks like a sysroot, and returns its directory.</summary>
    private string Make(string name) => Make(name, Description);

    private string Make(string name, string? description)
    {
        string directory = _commandLine.At(name);
        Directory.CreateDirectory(Path.Combine(directory, "lib"));
        File.WriteAllText(Path.Combine(directory, "lib", "libc.a"), "!<arch>\n");
        if (description is not null)
        {
            File.WriteAllText(Path.Combine(directory, "sysroot.json"), description);
        }

        return directory;
    }

    private Sysroot Find(string? given, string? fromEnvironment) =>
        Sysroot.Find(given, fromEnvironment, _commandLine.Directory, new MessageLogger("rilica", _messages, isVerbose: false));

    private string ProblemWith(string? given, string? fromEnvironment = null) => Assert.Throws<ToolchainException>(() => Find(given, fromEnvironment)).Message;

    [Fact]
    public void TakesTheOneThatIsNamedMostDirectly()
    {
        string built = Make("built");
        File.WriteAllText(_commandLine.At("sysroot.location"), built + "\n");
        Assert.Equal(built, Find(null, null).Directory);

        string bundled = Make(Path.Combine("sysroot", "aarch64-linux-musl"));
        Assert.Equal(bundled, Find(null, null).Directory);
        Assert.Equal(bundled, Find("", "").Directory);

        string fromEnvironment = Make("environment"), given = Make("given");
        Assert.Equal(fromEnvironment, Find(null, fromEnvironment).Directory);
        Assert.Equal(given, Find(given, fromEnvironment).Directory);
        Assert.Equal(given, Find(given + Path.DirectorySeparatorChar, null).Directory);
        Assert.Empty(_messages.ToString());
    }

    [Fact]
    public void TakesNoOtherForOneThatIsNamedAndNotThere()
    {
        Make(Path.Combine("sysroot", "aarch64-linux-musl"));
        string nowhere = _commandLine.At("nowhere");

        Assert.StartsWith($"--sysroot names {nowhere}", ProblemWith(nowhere));
        Assert.StartsWith($"RILICA_MUSL_SYSROOT names {nowhere}", ProblemWith(null, nowhere));
    }

    [Fact]
    public void SaysHowToGetOne()
    {
        Assert.Contains("--sysroot or RILICA_MUSL_SYSROOT", ProblemWith(null));

        File.WriteAllText(_commandLine.At("sysroot.location"), _commandLine.At("nowhere"));
        Assert.EndsWith("eng/musl/build.sh builds it", ProblemWith(null));
    }

    [Theory]
    [InlineData("\"format\": 1", "\"format\": 2", "of a form that this rilica does not know")]
    [InlineData("aarch64-", "riscv64-", "is for riscv64-unknown-linux-musl")]
    [InlineData("\"interface\": ", "\"interface\": 1000", "has version 1000")]
    [InlineData("18.1.3", "99.0.0", "was compiled by clang 99.0.0")]
    [InlineData("18.1.3", "", "does not say which clang")]
    [InlineData("\"format\"", "format", "cannot be read")]
    public void RefusesOneThatIsNotForThisTool(string text, string replacement, string problem) =>
        Assert.Contains(problem, ProblemWith(Make("given", Description.Replace(text, replacement))));

    [Fact]
    public void WarnsOfOneThatDoesNotSayWhatItIs()
    {
        string old = Make("old", description: null);

        var sysroot = Find(old, null);

        Assert.Equal(old, sysroot.Directory);
        Assert.Null(sysroot.Description);
        Assert.StartsWith($"rilica: warning: {old} does not say what it was built from", _messages.ToString());
    }

    [Fact]
    public void TheCommandPrintsTheDirectoryAlone()
    {
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);

        var plain = _commandLine.Rilica("sysroot").Succeeded();
        Assert.Equal([Path.GetFullPath(MuslSysroot.Path)], plain.Lines);
        Assert.Empty(plain.Error);

        var verbose = _commandLine.RilicaWith([("RILICA_MUSL_SYSROOT", null)], "sysroot", "--sysroot", MuslSysroot.Path, "-v").Succeeded();
        Assert.Equal(plain.Output, verbose.Output);
        Assert.Contains("musl 1.2.6", verbose.Error);
    }

    [Fact]
    public void TheToolOfTheRepositoryKnowsWhereItIsBuilt()
    {
        string location = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, Sysroot.LocationFile)).Trim();

        Assert.Equal(Path.Combine("artifacts", "musl-sysroot", "aarch64"), Path.GetRelativePath(RepositoryRoot, location));
    }

    private static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(directory!.FullName, "Rilica.slnx")))
            {
                directory = directory.Parent;
            }

            return directory.FullName;
        }
    }

    [Fact]
    public void TheMajorVersionOfLlvmIsThatOfTheLibrary() =>
        Assert.Equal(Llvm.ModuleLoader.LlvmMajorVersion, Version.Parse(Llvm.ModuleLoader.LlvmVersion).Major);

    // ---- What the tests ask of the sysroot that they run with ----

    [Fact]
    public void TheScriptAndTheTestsMakeTheSameNumberOfTheSources()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no shell of its own.");
        string sources = _commandLine.At("sources");
        Directory.CreateDirectory(Path.Combine(sources, "src", "a"));
        foreach (string name in (string[])["build.sh", "B", "a", "src/a/b.c", "src/a-b.c", "src/.hidden"])
        {
            File.WriteAllText(Path.Combine(sources, name), name);
        }

        // (the line of the script itself)
        string line = File.ReadLines(Path.Combine(RepositoryRoot, "eng", "musl", "build.sh")).Single(static line => line.StartsWith("sources=\"$(", StringComparison.Ordinal));
        var result = _commandLine.Run("sh", [("here", sources), ("digest", OperatingSystem.IsMacOS() ? "shasum -a 256" : "sha256sum")], "-c", $"{line}\necho \"${{sources%% *}}\"").Succeeded();

        Assert.Equal(result.Lines.Single(), MuslSysroot.SourcesIn(sources));
    }

    [Fact]
    public void TellsASysrootThatIsOlderThanItsSources()
    {
        Assert.True(MuslSysroot.IsBuiltFrom(Make("same"), "0123"));
        Assert.False(MuslSysroot.IsBuiltFrom(Make("other"), "4567"));
        Assert.False(MuslSysroot.IsBuiltFrom(Make("old", description: null), "0123"));
        Assert.True(MuslSysroot.IsBuiltFrom(Make("own", Description.Replace("1.2.6", "1.2.6 (RILICA_MUSL_SOURCE)")), "4567"));
    }
}
