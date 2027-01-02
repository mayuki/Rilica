using Rilica.Cli.Toolchain;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>What <c>rilica cargo</c> tells cargo. The cargo and the rustc of these tests are scripts; <see cref="RustTests"/> has the real ones.</summary>
public sealed class CargoCommandTests : IDisposable
{
    private const string OfTarget = "CARGO_TARGET_AARCH64_UNKNOWN_LINUX_MUSL_", Flags = "-Clinker-plugin-lto -Clink-self-contained=no -Csplit-debuginfo=off";

    /// <summary>The variables that a test sets itself, or that the machine may have.</summary>
    private static readonly (string Name, string? Value)[] s_none =
    [
        .. ((string[])[
            "RUSTC", "CARGO_BUILD_RUSTC", "RUSTFLAGS", "CARGO_ENCODED_RUSTFLAGS", $"{OfTarget}RUSTFLAGS", "CARGO_BUILD_RUSTFLAGS",
            "RUSTDOCFLAGS", "CARGO_ENCODED_RUSTDOCFLAGS", $"{OfTarget}RUSTDOCFLAGS", "CARGO_BUILD_RUSTDOCFLAGS", $"{OfTarget}LINKER",
            "CC", "CXX", "CMAKE_TOOLCHAIN_FILE", "RUSTC_BOOTSTRAP", "CARGO_BUILD_TARGET", "CARGO_UNSTABLE_BUILD_STD", "CARGO_UNSTABLE_BUILD_STD_FEATURES",
            "CC_aarch64_unknown_linux_musl", "CXX_aarch64_unknown_linux_musl", "AR_aarch64_unknown_linux_musl", "CMAKE_TOOLCHAIN_FILE_aarch64_unknown_linux_musl",
        ]).Select(static name => (name, (string?)null)),
    ];

    private readonly CommandLine _commandLine = new();

    public CargoCommandTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rilica cargo needs Linux or macOS.");
        Assert.SkipWhen(MuslSysroot.Path is null, CommandLine.NoSysroot);
        HasRust(ModuleLoader.LlvmVersion);

        // (a crate's configuration is in a file beside it)
        _commandLine.Script("bin/cargo", """
            case "$*" in
                *"config get"*) printf '<%s>' "$@" > question; cat "${0%/*}/configuration" 2>/dev/null; exit ;;
            esac
            printf '<%s>' "$@" > arguments
            env > variables
            exit 7
            """);
    }

    public void Dispose() => _commandLine.Dispose();

    private void HasRust(string llvm) =>
        _commandLine.Script("bin/rustc", $"""printf '%s\n' 'rustc 1.2.3 (0 2020-01-01)' 'release: 1.2.3' "host: $*" 'LLVM version: {llvm}' """);

    private void Configuration(string json) => File.WriteAllText(_commandLine.At("bin/configuration"), json);

    private CommandLine.Result Cargo((string Name, string? Value)[] environment, params string[] arguments) =>
        _commandLine.RilicaWith([.. s_none, ("PATH", $"{_commandLine.At("bin")}:{Environment.GetEnvironmentVariable("PATH")}"), .. environment], ["cargo", .. arguments]);

    /// <summary>Runs it, and returns the variables that cargo has.</summary>
    private Dictionary<string, string> VariablesOf(params (string Name, string? Value)[] environment)
    {
        var result = Cargo(environment, "build");
        Assert.Equal((7, "", ""), (result.ExitCode, result.Output, result.Error));
        return File.ReadLines(_commandLine.At("variables")).Select(static line => line.Split('=', 2)).Where(static parts => parts.Length == 2).ToDictionary(static parts => parts[0], static parts => parts[1]);
    }

    [Fact]
    public void NamesTheTargetAndItsCompilersAndTheLibraryToBuild()
    {
        var variables = VariablesOf(("CC", "gcc"), ("CXX", null));
        string linker = variables[$"{OfTarget}LINKER"], tools = Path.GetDirectoryName(linker)!;
        Assert.Matches($"^{_commandLine.At("home")}/toolchains/[^/]*/bin/aarch64-unknown-linux-musl-clang$", linker);
        Assert.StartsWith(tools + ":", variables["PATH"]);
        Assert.Equal(
            ("aarch64-unknown-linux-musl", "1", "std,panic_unwind,panic_abort", "panic-unwind"),
            (variables["CARGO_BUILD_TARGET"], variables["RUSTC_BOOTSTRAP"], variables["CARGO_UNSTABLE_BUILD_STD"], variables["CARGO_UNSTABLE_BUILD_STD_FEATURES"]));
        Assert.Equal((Flags, Flags), (variables[$"{OfTarget}RUSTFLAGS"], variables[$"{OfTarget}RUSTDOCFLAGS"]));
        Assert.Equal(
            (linker, linker + "++", $"{tools}/../share/cmake/rilica.cmake"),
            (variables["CC_aarch64_unknown_linux_musl"], variables["CXX_aarch64_unknown_linux_musl"], variables["CMAKE_TOOLCHAIN_FILE_aarch64_unknown_linux_musl"].Replace("/share/", "/bin/../share/")));
        Assert.Equal(File.Exists($"{tools}/aarch64-unknown-linux-musl-ar") ? $"{tools}/aarch64-unknown-linux-musl-ar" : null, variables.GetValueOrDefault("AR_aarch64_unknown_linux_musl"));

        // (build scripts are of this machine, and so is the C that they have)
        Assert.Equal("gcc", variables["CC"]);
        Assert.DoesNotContain("CXX", variables);

        variables = VariablesOf(("CC_aarch64_unknown_linux_musl", "mine"), ("CARGO_BUILD_TARGET", "other"), ("CARGO_UNSTABLE_BUILD_STD", "core"));
        Assert.Equal(("mine", "other", "core"), (variables["CC_aarch64_unknown_linux_musl"], variables["CARGO_BUILD_TARGET"], variables["CARGO_UNSTABLE_BUILD_STD"]));
    }

    [Fact]
    public void GivesTheArgumentsWithThoseForTheStandardLibrary()
    {
        const string Optimized = "<--config><profile.dev.package.core.opt-level=3><--config><profile.dev.package.alloc.opt-level=3>" +
            "<--config><profile.dev.package.std.opt-level=3><--config><profile.dev.package.compiler_builtins.opt-level=3>";
        string ArgumentsOf(params string[] arguments)
        {
            Assert.Equal(7, Cargo([], arguments).ExitCode);
            return File.ReadAllText(_commandLine.At("arguments")).Replace(Optimized, "<...>");
        }

        Assert.Equal("<...><run><--><a b><+c>", ArgumentsOf("run", "--", "a b", "+c"));
        Assert.Equal("<+1.2.3><...><build>", ArgumentsOf("+1.2.3", "build"));
        Assert.Equal("<...>", ArgumentsOf());

        // (cargo takes those before its command for replaced by those behind it)
        Assert.Equal("<...><--config><a.toml><build>", ArgumentsOf("--config", "a.toml", "build"));
        Assert.Equal("<-C><run><-v><build><...><--release><--config><a.toml>", ArgumentsOf("-C", "run", "-v", "build", "--release", "--config", "a.toml"));
        Assert.Equal("<+1.2.3><test><...><a><--config=b>", ArgumentsOf("+1.2.3", "test", "a", "--config=b"));
        Assert.Equal("<...><run><--><--config><b>", ArgumentsOf("run", "--", "--config", "b"));

        // (the program's, and those of a command that is not cargo's)
        Assert.Equal("<...><--config><a.toml><run><--bin><b><c><--config=d>", ArgumentsOf("--config", "a.toml", "run", "--bin", "b", "c", "--config=d"));
        Assert.Equal("<run><...><--bin><b><--config=d><c>", ArgumentsOf("run", "--bin", "b", "--config=d", "c"));
        Assert.Equal("<...><deny><--config><deny.toml><check>", ArgumentsOf("deny", "--config", "deny.toml", "check"));
    }

    [Fact]
    public void AsksForTheConfigurationThatTheCommandHas()
    {
        string QuestionFor(params string[] arguments)
        {
            Assert.Equal(7, Cargo([], arguments).ExitCode);
            return File.ReadAllText(_commandLine.At("question")).Replace("<config><get><--format><json-value>", "");
        }

        Assert.Equal("<+1.2.3><-Zunstable-options>", QuestionFor("+1.2.3", "build", "--release", "--", "--config", "a"));
        Assert.Equal("<-Zunstable-options><-C><dir><--config><a.toml><--config=b>", QuestionFor("-v", "--config", "a.toml", "-C", "dir", "--config=b", "build"));
        Assert.Equal("<-Zunstable-options><-Cdir><--config><b>", QuestionFor("-Cdir", "--config", "a", "build", "-p", "c", "--config", "b"));
        Assert.Equal("<-Zunstable-options>", QuestionFor("run", "a", "--config", "b"));
        Assert.Equal("<-Zunstable-options>", QuestionFor("deny", "--config", "b"));
    }

    /// <summary>Cargo takes flags from one place alone, and those that somebody has set are for the program.</summary>
    [Fact]
    public void AddsItsFlagsToThoseThatCargoWouldTake()
    {
        // (cargo joins the variable of a configuration with what the files say)
        Assert.Equal((Flags, Flags), FlagsWith("{}"));
        Assert.Equal((null, Flags), FlagsWith("""{"build":{"rustflags":["--cfg","of_build"]}}"""));
        Assert.Equal(Flags, VariablesOf()["CARGO_BUILD_RUSTFLAGS"]);
        Assert.Equal((Flags, null), FlagsWith("""{"build":{"rustdocflags":"--cfg of_build"},"target":{"aarch64-unknown-linux-musl":{"rustflags":["-Ca"]}}}"""));
        Assert.Equal((Flags, null), FlagsWith("""{"build":{"rustflags":["-Ca"],"rustdocflags":["-Ca"]},"target":{"aarch64-unknown-linux-musl":{"rustflags":"--cfg a"}}}"""));
        Assert.Equal((null, Flags), FlagsWith("""{"build":{"rustflags":["-Ca"],"rustdocflags":[]},"target":{"aarch64-unknown-linux-musl":{"rustflags":[],"rustdocflags":""}}}"""));
        Assert.Equal((Flags, Flags), FlagsWith("""{"target":{"cfg(unix)":{"rustflags":"--cfg a"},"x86_64-unknown-linux-gnu":{"linker":"a"}}}"""));

        Configuration("""{"build":{"rustflags":["-Ca"]}}""");
        Assert.Equal(Flags, VariablesOf(($"{OfTarget}RUSTFLAGS", ""))["CARGO_BUILD_RUSTFLAGS"]);
        var variables = VariablesOf(($"{OfTarget}RUSTFLAGS", "--cfg mine"), ("CARGO_BUILD_RUSTFLAGS", "--cfg of_build"), ("CARGO_BUILD_RUSTDOCFLAGS", "--cfg of_doc"));
        Assert.Equal(($"--cfg mine {Flags}", "--cfg of_build"), (variables[$"{OfTarget}RUSTFLAGS"], variables["CARGO_BUILD_RUSTFLAGS"]));
        Assert.Equal((null, $"--cfg of_doc {Flags}"), (variables.GetValueOrDefault($"{OfTarget}RUSTDOCFLAGS"), variables["CARGO_BUILD_RUSTDOCFLAGS"]));

        variables = VariablesOf(("RUSTFLAGS", "--cfg mine"), ("RUSTDOCFLAGS", "--cfg of_doc"));
        Assert.Equal(($"--cfg mine {Flags}", $"--cfg of_doc {Flags}"), (variables["RUSTFLAGS"], variables["RUSTDOCFLAGS"]));

        string separated = Flags.Replace(' ', '\x1f');
        Assert.Equal($"--cfg\x1fmine\x1f{separated}", VariablesOf(("RUSTFLAGS", "--cfg other"), ("CARGO_ENCODED_RUSTFLAGS", "--cfg\x1fmine"))["CARGO_ENCODED_RUSTFLAGS"]);
        Assert.Equal(separated, VariablesOf(("CARGO_ENCODED_RUSTFLAGS", ""))["CARGO_ENCODED_RUSTFLAGS"]);

        (string?, string?) FlagsWith(string configuration)
        {
            Configuration(configuration);
            var variables = VariablesOf();
            return (variables.GetValueOrDefault($"{OfTarget}RUSTFLAGS"), variables.GetValueOrDefault($"{OfTarget}RUSTDOCFLAGS"));
        }
    }

    /// <summary>Only cargo knows whether a condition holds. Where it does, the flags of the build are not taken.</summary>
    [Fact]
    public void AddsItsFlagsToThoseOfEachConditionToo()
    {
        Configuration("""
            {"build":{"rustflags":["-Ca"]},"target":{
                "cfg(unix)":{"rustflags":["-Cb"]},"cfg(target_os = \"linux\")":{"rustflags":"-Cc -Cd"},"cfg(windows)":{"runner":"e"},"x86_64-unknown-linux-gnu":{"rustflags":["-Cf"]}}}
            """);
        Assert.Equal(Flags, VariablesOf()["CARGO_BUILD_RUSTFLAGS"]);
        Assert.EndsWith(
            "<profile.dev.package.compiler_builtins.opt-level=3>" +
            $"<--config><target.\"cfg(unix)\".rustflags=[\"{Flags.Replace(" ", "\",\"")}\"]>" +
            $"<--config><target.\"cfg(target_os = \\u0022linux\\u0022)\".rustflags=\"-Cc -Cd {Flags}\"><build>",
            File.ReadAllText(_commandLine.At("arguments")));
    }

    [Fact]
    public void DoesNotGiveBuildScriptsTheCompilersOfAShellThatHasThoseOfTheTarget()
    {
        string tools = Path.GetDirectoryName(VariablesOf()[$"{OfTarget}LINKER"])!;
        var variables = VariablesOf(("CC", $"{tools}/aarch64-unknown-linux-musl-clang"), ("CXX", "aarch64-unknown-linux-musl-clang++"), ("CMAKE_TOOLCHAIN_FILE", $"{tools}/../share/cmake/rilica.cmake"));
        Assert.All(["CC", "CXX", "CMAKE_TOOLCHAIN_FILE"], name => Assert.DoesNotContain(name, variables));
    }

    [Fact]
    public void SaysThatRustIsTooNewBeforeItCompiles()
    {
        HasRust("99.1.2");
        var result = Cargo([], "+new", "build");
        Assert.Equal((1, ""), (result.ExitCode, result.Output));
        Assert.StartsWith("rilica cargo: error: Rust 1.2.3 has LLVM 99.1.2, whose bitcode rilica cannot read: ", result.Error);
        Assert.Contains($"rustup toolchain install {CargoCommand.SuitableRust} --component rust-src", result.Error);
        Assert.False(File.Exists(_commandLine.At("arguments")));

        // (what does not compile needs no rustc)
        Assert.Equal(7, Cargo([], "fmt").ExitCode);

        // (the one that cargo runs)
        string old = _commandLine.Script("old", "echo 'LLVM version: 15.0.1'");
        Assert.Equal(7, Cargo([("RUSTC", old)], "build").ExitCode);
        Assert.Equal(7, Cargo([("CARGO_BUILD_RUSTC", old)], "build").ExitCode);
        Configuration($$$"""{"build":{"rustc":"{{{old}}}"}}""");
        Assert.Equal(7, Cargo([], "build").ExitCode);
    }

    [Fact]
    public void RunsNoProgramOfTheCurrentDirectory()
    {
        _commandLine.Script("rustc", "touch ran");
        _commandLine.Script("cargo", "touch ran");
        Assert.Equal(7, Cargo([], "build").ExitCode);
        Assert.False(File.Exists(_commandLine.At("ran")));
    }

    /// <summary>A shell that has <c>rilica env --shims</c> has a <c>cc</c> that compiles for the target, and rustc links build scripts by <c>cc</c>.</summary>
    [Fact]
    public void LeavesOutTheShimsOfAShell()
    {
        string tools = Path.GetDirectoryName(VariablesOf()[$"{OfTarget}LINKER"])!, shims = Path.Combine(tools, "../shims"), path = $"{_commandLine.At("bin")}:/usr/bin:/bin";
        Assert.Equal($"{tools}:{path}", VariablesOf(("PATH", $"{shims}:{tools}:{path}"))["PATH"]);
    }

    /// <summary>A later LLVM of this tool's reads the bitcode of later versions of Rust, which the message then has to name.</summary>
    [Fact]
    public void NamesARustForItsLlvm() => Assert.Equal(("1.101.0", 23), (CargoCommand.SuitableRust, ModuleLoader.LlvmMajorVersion));

    [Fact]
    public void LeavesItToCargoToSayWhatIsMissing()
    {
        File.Delete(_commandLine.At("bin/rustc"));
        File.Delete(_commandLine.At("bin/cargo"));
        string clang = ClangLocator.Find(null, "").Path;
        var result = _commandLine.RilicaWith([.. s_none, ("PATH", _commandLine.At("bin")), (ClangLocator.Variable, clang)], "cargo", "build");
        Assert.Equal((127, "rilica cargo: error: cannot run cargo: No such file or directory\n"), (result.ExitCode, result.Error));
    }
}
