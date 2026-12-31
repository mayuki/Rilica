using System.Diagnostics;
using Rilica.IR;
using Rilica.Llvm;

namespace Rilica.TestSupport;

/// <summary>Runs the host's clang for the tests: C to LLVM bitcode for the target the toolkit compiles.</summary>
public static class Clang
{
    /// <summary>The triple of the front end, as the kernel is built: pointers of 64 bits.</summary>
    public const string Triple = "wasm64-unknown-unknown";

    /// <summary>The triple of a program of 32-bit pointers, as most programs other than a kernel are built.</summary>
    public const string Triple32 = "wasm32-unknown-unknown";

    /// <summary>The triple of a program for Linux on AArch64, whose calling convention is another than WebAssembly's.</summary>
    public const string TripleAArch64 = "aarch64-unknown-linux-musl";

    private static readonly Lazy<string?> s_path = new(Find);

    private static readonly Lazy<string[]> s_nativeOptions = new(FindNativeOptions);

    /// <summary>The path of clang, or null when the host has none.</summary>
    public static string? Path => s_path.Value;

    /// <summary>What a program for the host itself is compiled and linked with, besides what it needs of its own.</summary>
    public static string[] NativeOptions => s_nativeOptions.Value;

    private static string[] FindNativeOptions()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return [];
        }

        // Which SDK there is xcrun knows, and a clang that is not Apple's does not: Homebrew's looks for that of the
        // system's version, which the tools of Xcode may be behind
        using var process = Process.Start(new ProcessStartInfo("xcrun", ["--show-sdk-path"]) { RedirectStandardOutput = true })!;
        string path = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 ? ["-isysroot", path] : throw new InvalidOperationException($"xcrun failed ({process.ExitCode})");
    }

    private static string? Find()
    {
        string? fromEnvironment = Environment.GetEnvironmentVariable("RILICA_CLANG");
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            return fromEnvironment;
        }

        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            foreach (string name in new[] { "clang", "clang.exe" })
            {
                string candidate = System.IO.Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return Toolchain.IsRequired ? throw new InvalidOperationException("clang was not found (PATH, or RILICA_CLANG)") : null;
    }

    /// <summary>Compiles C source to bitcode and returns the file's bytes.</summary>
    public static byte[] CompileToBitcode(string source, params string[] options) => CompileToBitcode(source, Triple, options);

    /// <summary>Compiles C source to bitcode for a triple and returns the file's bytes.</summary>
    public static byte[] CompileToBitcode(string source, string triple, string[] options) =>
        Run(source, "input.c", ["-O2", "-ffreestanding", "-fno-builtin", "-nostdlib", "-emit-llvm", .. options], triple);

    /// <summary>Assembles a file of WebAssembly assembly to an object, as a kernel's build does its .S files.</summary>
    public static byte[] Assemble(string source, string triple = Triple) => Run(source, "input.S", [], triple);

    /// <summary>Runs clang on a source file for a triple with the options given and no others, and returns the object's bytes.</summary>
    public static byte[] Run(string source, string inputName, string[] options, string triple)
    {
        string clang = Path ?? throw new InvalidOperationException("clang was not found (PATH, or RILICA_CLANG)");
        string directory = Directory.CreateTempSubdirectory("rilica-test-").FullName;
        try
        {
            string input = System.IO.Path.Combine(directory, inputName);
            string output = System.IO.Path.Combine(directory, "output.o");
            File.WriteAllText(input, source);

            var start = new ProcessStartInfo(clang)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            foreach (string argument in (string[])[$"--target={triple}", "-c", .. options, "-o", output, input])
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"clang failed ({process.ExitCode}):\n{errors}");
            }

            return File.ReadAllBytes(output);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Compiles C source and reads the module.</summary>
    public static Module CompileToModule(string source, params string[] options) => CompileToModule(source, Triple, options);

    /// <summary>Compiles C source for a triple and reads the module.</summary>
    public static Module CompileToModule(string source, string triple, string[] options, bool withRecords = false) =>
        ModuleLoader.Load(CompileToBitcode(source, triple, options), "input.c", withRecords: withRecords);
}
