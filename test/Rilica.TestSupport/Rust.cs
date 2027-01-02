using System.ComponentModel;
using System.Diagnostics;
using Rilica.Llvm;

namespace Rilica.TestSupport;

/// <summary>
/// Compiles the Rust programs of the tests by the host's cargo and rustc (<c>RUSTUP_TOOLCHAIN</c> selects another toolchain than
/// rustup's default). The standard library is compiled with the program, as bitcode, and nothing is downloaded.
/// </summary>
public static class Rust
{
    private const string Target = "aarch64-unknown-linux-musl";

    private static readonly Lazy<(string? Library, string? Missing)> s_library = new(FindLibrary);

    /// <summary>Why the tests cannot run here, or null.</summary>
    public static string? Missing => s_library.Value.Missing;

    private static (string? Library, string? Missing) FindLibrary()
    {
        try
        {
            // (the version of the LLVM that it writes bitcode by, which an older one may not read)
            string version = Run("rustc", ["-vV"]).Split('\n').FirstOrDefault(static line => line.StartsWith("LLVM version: ", StringComparison.Ordinal))?["LLVM version: ".Length..].Trim() ?? "unknown";
            if (!Version.TryParse(version, out var llvm) || llvm.Major > Version.Parse(ModuleLoader.LlvmVersion).Major)
            {
                return (null, $"The LLVM of rustc is {version}, newer than Rilica's ({ModuleLoader.LlvmVersion}): RUSTUP_TOOLCHAIN names another rustc.");
            }

            string library = Path.Combine(Run("rustc", ["--print", "sysroot"]).Trim(), "lib", "rustlib", "src", "rust", "library");
            return Directory.Exists(Path.Combine(library, "vendor")) ? (library, null)
                : (null, "The sources of Rust's standard library are not there (rustup component add rust-src).");
        }
        catch (Win32Exception)
        {
            return (null, "There is no rustc.");
        }
        catch (InvalidOperationException e)
        {
            return (null, $"rustc does not work: {e.Message}");
        }
    }

    /// <summary>Compiles a program, or a library with a C interface (<c>staticlib</c>), and returns the path of cargo's output.</summary>
    /// <param name="directory">An empty directory for it.</param>
    /// <param name="name">Its name, which no other test uses.</param>
    /// <param name="flags">Options for rustc.</param>
    /// <param name="environment">Variables for what rustc starts.</param>
    public static string Build(string directory, string name, string source, bool isLibrary, string[] flags, params (string Name, string Value)[] environment)
    {
        string[] offline = Write(directory, name, source, isLibrary);
        Run(
            "cargo",
            [
                "build", "--release", "--target", Target, "-Zbuild-std=std,panic_unwind", "-Zbuild-std-features=panic-unwind", .. offline,
                "--manifest-path", Path.Combine(directory, "Cargo.toml"), "--target-dir", Output,
            ],
            [
                // (what is asked for here is not in a stable rustc)
                ("RUSTC_BOOTSTRAP", "1"),
                ("CARGO_ENCODED_RUSTFLAGS", string.Join('\x1f', [.. flags, "-Clinker-plugin-lto", "-Ctarget-feature=-outline-atomics"])),
                .. environment,
            ]);
        return PathOf(name, isLibrary);
    }

    /// <summary>Writes a crate, and returns the options by which cargo finds what it depends on among the crates of the standard library.</summary>
    /// <param name="more">What its <c>Cargo.toml</c> has besides.</param>
    public static string[] Write(string directory, string name, string source, bool isLibrary, string more = "")
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        File.WriteAllText(Path.Combine(directory, "src", isLibrary ? "lib.rs" : "main.rs"), source);
        File.WriteAllText(
            Path.Combine(directory, "Cargo.toml"),
            $"""
            [package]
            name = "{name}"
            version = "0.1.0"
            edition = "2021"
            {(isLibrary ? "[lib]\ncrate-type = [\"staticlib\", \"rlib\"]" : "")}
            {more}
            """);

        string vendored = Path.Combine(s_library.Value.Library!, "vendor").Replace('\\', '/');
        return ["--offline", "--config", "source.crates-io.replace-with='vendored'", "--config", $"source.vendored.directory='{vendored}'"];
    }

    /// <summary>
    /// The directory of cargo's output. The library is compiled once for all of the tests, and for the next time that they run.
    /// </summary>
    public static string Output => Path.Combine(Artifacts, "rust-tests");

    /// <summary>The path of what cargo makes of a crate.</summary>
    public static string PathOf(string name, bool isLibrary) => Path.Combine(Output, Target, "release", isLibrary ? $"lib{name}.a" : name);

    private static string Artifacts
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Rilica.slnx")))
            {
                directory = directory.Parent;
            }

            return Path.Combine(directory?.FullName ?? Path.GetTempPath(), "artifacts");
        }
    }

    private static string Run(string command, string[] arguments, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo(command, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        process.WaitForExit();
        return process.ExitCode == 0 ? output.Result : throw new InvalidOperationException($"{command} ended with {process.ExitCode}: {error.Result}");
    }
}
