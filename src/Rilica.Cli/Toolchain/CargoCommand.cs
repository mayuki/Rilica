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

    /// <summary>The newest version of Rust whose LLVM is not newer than this tool's (<see cref="ModuleLoader.LlvmMajorVersion"/>).</summary>
    internal const string NewestRust = "1.98.0";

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

    private const string VariableOfTarget = "aarch64_unknown_linux_musl", CargoOfTarget = "CARGO_TARGET_AARCH64_UNKNOWN_LINUX_MUSL_";

    public static int Run(IReadOnlyList<string> commandLine) => BuildCommand.Run(Name, (_, logger) =>
    {
        // (rustup's: another version than the directory's)
        string[] version = commandLine is [['+', ..] given, ..] ? [given] : [];
        ThrowIfTooNew(version);
        return BuildCommand.Become("cargo", [.. version, .. WithOptimized([.. commandLine.Skip(version.Length)])], VariablesOf(EnvCommand.Find(logger), version), logger);
    });

    /// <remarks>rustc would say that the standard library's crates do not fit together, or the linker that it cannot read them, after minutes.</remarks>
    private static void ThrowIfTooNew(string[] version)
    {
        string compiler = ValueOf("RUSTC") is { Length: > 0 } given ? given : "rustc";
        string[] lines = Ask(compiler, [.. compiler == "rustc" ? version : [], "-vV"])?.Split('\n', StringSplitOptions.TrimEntries) ?? [];
        string? release = ItemOf("release: "), llvm = ItemOf("LLVM version: ");
        if (int.TryParse(llvm?.Split('.')[0], out int major) && major > ModuleLoader.LlvmMajorVersion)
        {
            throw new ToolchainException(
                $"Rust {release} has LLVM {llvm}, whose bitcode rilica cannot read: {NewestRust} is the newest version with LLVM {ModuleLoader.LlvmMajorVersion}. " +
                $"Install it by `rustup toolchain install {NewestRust} --component rust-src`, and name it: rilica cargo +{NewestRust} ...");
        }

        // (what is no rustc is cargo's to report)
        string? ItemOf(string name) => Array.Find(lines, line => line.StartsWith(name, StringComparison.Ordinal))?[name.Length..];
    }

    /// <summary>The arguments with those for the standard library.</summary>
    /// <remarks>Cargo takes <c>--config</c> before its command or behind it, and forgets those before it if there is one behind it.</remarks>
    private static string[] WithOptimized(string[] arguments)
    {
        int command = 0;
        while (command < arguments.Length && arguments[command].StartsWith('-'))
        {
            command += arguments[command] is "--config" or "--color" or "--explain" or "-C" or "-Z" ? 2 : 1;
        }

        int place = arguments.Skip(command + 1).TakeWhile(static argument => argument != "--").Any(static argument => argument == "--config" || argument.StartsWith("--config=", StringComparison.Ordinal))
            ? command + 1 : 0;
        return [.. arguments[..place], .. s_optimized, .. arguments[place..]];
    }

    private static List<(string Name, string? Value)> VariablesOf(ToolchainDirectory toolchain, string[] version)
    {
        var variables = new List<(string, string?)>
        {
            ("PATH", string.Join(':', toolchain.Tools, Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin")),
            ($"{CargoOfTarget}LINKER", Path.Combine(toolchain.Tools, ToolchainDirectory.CompilerName)),
            FlagsFor("RUSTFLAGS", "build.rustflags", version),

            // (of the tests in the documentation, which rustdoc compiles)
            FlagsFor("RUSTDOCFLAGS", "build.rustdocflags", version),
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
        // nightly versions, which the first variable makes others take. Both ways to panic are there for whichever the profile names, and
        // the feature that is left out is that of backtraces, which an assembly has none for
        AddIfNotSet("RUSTC_BOOTSTRAP", "1");
        AddIfNotSet("CARGO_UNSTABLE_BUILD_STD", "std,panic_unwind,panic_abort");
        AddIfNotSet("CARGO_UNSTABLE_BUILD_STD_FEATURES", "");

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

    /// <summary>The variable by which cargo is told flags, with those that it would take without this command.</summary>
    /// <remarks>
    /// Cargo takes them from one place alone: the variable with the separators, the one without, the configuration of the target, or that of the
    /// build. So they are added to the first of these that there is, and those of the build's configuration are repeated for the target.
    /// </remarks>
    private static (string Name, string? Value) FlagsFor(string name, string configuration, string[] version)
    {
        string encoded = $"CARGO_ENCODED_{name}", ofTarget = $"{CargoOfTarget}{name}";
        if (ValueOf(encoded) is { } separated)
        {
            return (encoded, string.Join('\x1f', [.. separated.Length > 0 ? [separated] : (string[])[], .. s_flags]));
        }

        if (ValueOf(name) is { } given)
        {
            return (name, string.Join(' ', [given, .. s_flags]));
        }

        return (ofTarget, string.Join(' ', [ValueOf(ofTarget) ?? "", .. FlagsOfBuild(configuration, version), .. s_flags]).Trim());
    }

    private static string[] FlagsOfBuild(string configuration, string[] version)
    {
        // (it ends with an error if there are none)
        string? json = Ask("cargo", [.. version, "-Zunstable-options", "config", "get", "--format", "json-value", configuration], ("RUSTC_BOOTSTRAP", "1"));
        try
        {
            using var document = JsonDocument.Parse(json ?? "[]");
            return document.RootElement is { ValueKind: JsonValueKind.Array } flags ? [.. flags.EnumerateArray().Select(static flag => flag.ToString())] : [document.RootElement.ToString()];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? ValueOf(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>What a program writes, or null if it is not there or fails.</summary>
    private static string? Ask(string program, string[] arguments, params (string Name, string Value)[] environment)
    {
        try
        {
            var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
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
