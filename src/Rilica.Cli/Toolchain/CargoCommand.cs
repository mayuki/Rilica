using System.Diagnostics;
using System.Text.Json;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica cargo</c>: cargo that builds for the toolchain's target, with its linker, its compilers for the C of crates, and Rust's standard
/// library as bitcode. Cargo is told by variables of the environment where it can be, so that the crate stays as it is.
/// </summary>
internal static class CargoCommand
{
    public const string Name = "cargo";

    /// <summary>A version of Rust whose LLVM is not newer than this tool's (<see cref="ModuleLoader.LlvmMajorVersion"/>), and that it was tried with.</summary>
    internal const string SuitableRust = "1.101.0";

    /// <summary>
    /// What rustc needs to leave its output to the linker as bitcode. Its own C library and start files are machine code, and so are those of
    /// its unwinder. Debug information beside the program would be taken out of ELF files that are none.
    /// </summary>
    private static readonly string[] s_flags = ["-Clinker-plugin-lto", "-Clink-self-contained=no", "-Csplit-debuginfo=off"];

    /// <summary>
    /// Crates of the standard library that are optimized in a build without optimization too, as they are in the library that rustup installs.
    /// Without it, <c>compiler_builtins</c> is machine code with landing pads, and <c>core</c> has atomic operations of 16 bytes, for any order.
    /// </summary>
    /// <remarks>(There is no variable for the profile of a package.)</remarks>
    private static readonly string[] s_optimized =
        [.. ((string[])["core", "alloc", "std", "compiler_builtins"]).SelectMany(static name => (string[])["--config", $"profile.dev.package.{name}.opt-level=3"])];

    /// <summary>The commands of cargo that compile, by the names that it has for them.</summary>
    private static readonly string[] s_compiling =
        ["build", "b", "check", "c", "test", "t", "run", "r", "bench", "rustc", "doc", "d", "rustdoc", "fix", "install", "package", "publish"];

    /// <summary>The options whose value is the next argument: those before the command, and those of <c>cargo run</c>.</summary>
    private static readonly string[] s_withValue =
    [
        "--config", "--color", "--explain", "-C", "-Z", "-p", "--package", "--bin", "--example", "-F", "--features", "-j", "--jobs", "--profile", "--target", "--target-dir",
        "-m", "--manifest-path", "--message-format", "--lockfile-path", "--artifact-dir",
    ];

    private const string VariableOfTarget = "aarch64_unknown_linux_musl", CargoOfTarget = "CARGO_TARGET_AARCH64_UNKNOWN_LINUX_MUSL_";

    public static int Run(IReadOnlyList<string> commandLine) => BuildCommand.Run(Name, (_, logger) =>
    {
        // (rustup's: another version than the directory's)
        string[] version = commandLine is [['+', ..] given, ..] ? [given] : [];
        var arguments = Arguments.Of([.. commandLine.Skip(version.Length)]);

        // (all of it, for cargo ends with an error for a key that is not there; what it cannot read, it reports itself when it runs)
        string? json = Ask("cargo", [.. version, "-Zunstable-options", .. arguments.Configuration, "config", "get", "--format", "json-value"], ("RUSTC_BOOTSTRAP", "1"));
        using var configuration = JsonDocument.Parse(json is ['{', ..] ? json : "{}");
        if (arguments.Compiles)
        {
            ThrowIfTooNew(ValueOf("RUSTC") ?? ValueOf("CARGO_BUILD_RUSTC") ?? ItemOf(configuration.RootElement, "build", "rustc")?.ToString(), version);
        }

        List<string> options = [.. s_optimized];
        var variables = VariablesOf(EnvCommand.Find(logger), configuration.RootElement, options);
        return BuildCommand.Become("cargo", [.. version, .. arguments.With(options)], variables, logger);
    });

    /// <param name="Given">All of them.</param>
    /// <param name="Compiles">Whether the command is one that compiles.</param>
    /// <param name="Place">Where options for the configuration have an effect.</param>
    /// <param name="Configuration">The options that say what cargo's configuration is.</param>
    private sealed record Arguments(string[] Given, bool Compiles, int Place, string[] Configuration)
    {
        /// <remarks>
        /// Cargo takes <c>--config</c> before its command or behind it, and forgets those before it if there is one behind it. Arguments of a
        /// command that is not cargo's own are left alone.
        /// </remarks>
        public static Arguments Of(string[] given)
        {
            List<string> directory = [], before = [], behind = [];
            int command = -1;
            bool compiles = false;
            for (int i = 0; i < given.Length && given[i] != "--"; i++)
            {
                if (given[i].StartsWith('-'))
                {
                    int length = s_withValue.Contains(given[i]) && i + 1 < given.Length ? 2 : 1;
                    var kind = given[i].StartsWith("-C", StringComparison.Ordinal) ? directory : command < 0 ? before : behind;
                    if (kind == directory || given[i].StartsWith("--config", StringComparison.Ordinal))
                    {
                        kind.AddRange(given.AsSpan(i, length));
                    }

                    i += length - 1;
                }
                else if (command < 0)
                {
                    command = i;
                    if (!(compiles = s_compiling.Contains(given[i])))
                    {
                        break;
                    }
                }
                else if (given[command] is "run" or "r")
                {
                    break; // (the rest is the program's)
                }
            }

            return new Arguments(given, compiles, behind is [] ? 0 : command + 1, [.. directory, .. behind is [] ? before : behind]);
        }

        public string[] With(List<string> options) => [.. Given[..Place], .. options, .. Given[Place..]];
    }

    /// <remarks>rustc would say that the standard library's crates do not fit together, or the linker that it cannot read them, after minutes.</remarks>
    private static void ThrowIfTooNew(string? compiler, string[] version)
    {
        string[] lines = (compiler is null or "" ? Ask("rustc", [.. version, "-vV"]) : Ask(compiler, ["-vV"]))?.Split('\n', StringSplitOptions.TrimEntries) ?? [];
        string? release = LineOf("release: "), llvm = LineOf("LLVM version: ");
        if (int.TryParse(llvm?.Split('.')[0], out int major) && major > ModuleLoader.LlvmMajorVersion)
        {
            throw new ToolchainException(
                $"Rust {release} has LLVM {llvm}, whose bitcode rilica cannot read: it needs a version of Rust with LLVM {ModuleLoader.LlvmMajorVersion} or older, such as {SuitableRust}. " +
                $"Install it by `rustup toolchain install {SuitableRust} --component rust-src`, and name it: rilica cargo +{SuitableRust} ...");
        }

        // (what is no rustc is cargo's to report)
        string? LineOf(string name) => Array.Find(lines, line => line.StartsWith(name, StringComparison.Ordinal))?[name.Length..];
    }

    private static List<(string Name, string? Value)> VariablesOf(ToolchainDirectory toolchain, JsonElement configuration, List<string> options)
    {
        var variables = new List<(string, string?)>
        {
            // (not `rilica env --shims`, whose `cc` is the toolchain's: build scripts are linked by it)
            ("PATH", string.Join(':', toolchain.Tools, ToolchainDirectory.WithoutToolchains(ToolchainDirectory.SearchPath) ?? "/usr/bin:/bin")),
            ($"{CargoOfTarget}LINKER", Path.Combine(toolchain.Tools, ToolchainDirectory.CompilerName)),
            FlagsFor("RUSTFLAGS", configuration, options),

            // (of the tests in the documentation, which rustdoc compiles)
            FlagsFor("RUSTDOCFLAGS", configuration, options),
        };

        // What `rilica env` set for a whole shell is also the compiler of what runs on this machine, as build scripts do
        foreach (string name in (string[])["CC", "CXX", "CMAKE_TOOLCHAIN_FILE"])
        {
            if (ValueOf(name) is { } value && ToolchainDirectory.IsOfOne(value))
            {
                variables.Add((name, null));
            }
        }

        AddIfNotSet("CARGO_BUILD_TARGET", Sysroot.Target);

        // The library that rustup installs is machine code, which has thread-local sections and landing pads. The option to compile it is one of
        // nightly versions, which the first variable makes others take. Both ways to panic are there for whichever the profile names. Its
        // features are without that of backtraces, which an assembly has none for, and with the one that has Cargo tell rustc where the crate
        // of a panic that unwinds is: as of Rust 1.100, each crate is in a directory of its own
        AddIfNotSet("RUSTC_BOOTSTRAP", "1");
        AddIfNotSet("CARGO_UNSTABLE_BUILD_STD", "std,panic_unwind,panic_abort");
        AddIfNotSet("CARGO_UNSTABLE_BUILD_STD_FEATURES", "panic-unwind");

        // (the crates cc and cmake look for these before the names without the target)
        AddIfNotSet($"CC_{VariableOfTarget}", Path.Combine(toolchain.Tools, ToolchainDirectory.CompilerName));
        AddIfNotSet($"CXX_{VariableOfTarget}", Path.Combine(toolchain.Tools, ToolchainDirectory.CxxCompilerName));
        AddIfNotSet($"CMAKE_TOOLCHAIN_FILE_{VariableOfTarget}", toolchain.CMakeFile);
        if (Path.Combine(toolchain.Tools, $"{Sysroot.Target}-ar") is var archiver && File.Exists(archiver))
        {
            AddIfNotSet($"AR_{VariableOfTarget}", archiver);
        }

        return variables;

        void AddIfNotSet(string name, string value)
        {
            if (ValueOf(name) is null)
            {
                variables.Add((name, value));
            }
        }
    }

    /// <summary>The variable by which cargo is told flags, besides those that it takes without this command.</summary>
    /// <remarks>
    /// Cargo takes them from one place alone: the variable with the separators, the one without, the configuration of the target, or that of the
    /// build. So they are added to the first of these that there is. Cargo itself joins the variable of a configuration with what its files say.
    /// </remarks>
    /// <param name="options">Receives options for cargo, where a variable is not enough.</param>
    private static (string Name, string? Value) FlagsFor(string name, JsonElement configuration, List<string> options)
    {
        string encoded = $"CARGO_ENCODED_{name}", ofTarget = $"{CargoOfTarget}{name}", ofBuild = $"CARGO_BUILD_{name}", key = name.ToLowerInvariant();
        if (ValueOf(encoded) is { } separated)
        {
            return (encoded, string.Join('\x1f', [.. separated.Length > 0 ? [separated] : (string[])[], .. s_flags]));
        }

        if (ValueOf(name) is not null)
        {
            return WithOurs(name);
        }

        // (none is as if the key were not there)
        bool isForTarget = ValueOf(ofTarget) is { Length: > 0 } || FlagsAt(configuration, "target", Sysroot.Target, key) is not null;
        if (isForTarget || (ValueOf(ofBuild) is null or "" && FlagsAt(configuration, "build", key) is null))
        {
            return WithOurs(ofTarget);
        }

        // Those of the build are taken unless a condition of the configuration holds that has flags, which cargo knows. So each of them has these too
        foreach (var target in ItemOf(configuration, "target")?.EnumerateObject().Where(target => target.Name.StartsWith("cfg(", StringComparison.Ordinal)) ?? [])
        {
            if (FlagsAt(target.Value, key) is { } flags)
            {
                // (a list is joined with the one that is there, and words in one string replace those that are there)
                string value = flags.ValueKind == JsonValueKind.Array ? $"[{string.Join(',', s_flags.Select(Quoted))}]" : Quoted(string.Join(' ', [flags.ToString(), .. s_flags]));
                options.AddRange("--config", $"target.{Quoted(target.Name)}.{key}={value}");
            }
        }

        return WithOurs(ofBuild);

        static JsonElement? FlagsAt(JsonElement configuration, params ReadOnlySpan<string> keys) =>
            ItemOf(configuration, keys) is { } flags && (flags.ValueKind == JsonValueKind.Array ? flags.GetArrayLength() > 0 : flags.ToString().Length > 0) ? flags : null;

        static (string, string?) WithOurs(string variable) => (variable, string.Join(' ', [ValueOf(variable) ?? "", .. s_flags]).TrimStart());

        // (a string of JSON is one of TOML)
        static string Quoted(string text) => $"\"{JsonEncodedText.Encode(text)}\"";
    }

    /// <summary>What a configuration has at a path of keys.</summary>
    private static JsonElement? ItemOf(JsonElement configuration, params ReadOnlySpan<string> keys)
    {
        foreach (string key in keys)
        {
            if (configuration.ValueKind != JsonValueKind.Object || !configuration.TryGetProperty(key, out configuration))
            {
                return null;
            }
        }

        return configuration;
    }

    private static string? ValueOf(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>What a program writes, or null if it is not there or fails.</summary>
    private static string? Ask(string program, string[] arguments, params (string Name, string Value)[] environment)
    {
        // (.NET would take a file of this name in the current directory first)
        if ((program.Contains('/') ? program : ClangLocator.FindPrograms(program, ToolchainDirectory.SearchPath).FirstOrDefault()) is not { } file)
        {
            return null;
        }

        try
        {
            var start = new ProcessStartInfo(file, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }

            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            error.Wait();
            return process.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
