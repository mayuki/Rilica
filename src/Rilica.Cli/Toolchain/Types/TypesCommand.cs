using System.CommandLine;
using Rilica.Compiler;
using Rilica.Compiler.Types;

namespace Rilica.Cli.Toolchain.Types;

/// <summary><c>rilica types</c>: writes the description of what C headers declare that <c>rilica compile --types</c> reads.</summary>
internal static class TypesCommand
{
    public const string Name = "types";

    /// <summary>Takes the words after <c>--</c> off a command line, which are clang's.</summary>
    public static (string[] Own, string[] Flags) Split(string[] commandLine) => Array.IndexOf(commandLine, "--") switch
    {
        < 0 => (commandLine, []),
        var end => (commandLine[..end], commandLine[(end + 1)..]),
    };

    /// <param name="flags">What the command line has for clang.</param>
    public static Command Create(string[] flags)
    {
        var headers = new Argument<string[]>("headers") { Description = "The headers that a program includes to use the library", Arity = ArgumentArity.OneOrMore };
        var output = new Option<string?>("--output", "-o") { Description = "The file to write (NAME.types.json; default: standard output)" };
        var sysroot = SysrootCommand.SysrootOption();
        var clang = ClangOption();
        var verbose = new Option<bool>("--verbose", "-v") { Description = "Say on standard error what is not described, and how clang is run" };
        var command = new Command(Name, "Describe the functions, structures, enumerations and constants of C headers for `rilica compile --types`. What follows -- is given to clang: rilica types foo.h -o foo.types.json -- -Iinclude -DFOO=1")
        {
            headers, output, sysroot, clang, verbose,
        };
        command.SetAction(result => Run(
            result.GetRequiredValue(headers), flags, result.GetValue(output), result.GetValue(sysroot), result.GetValue(clang),
            new MessageLogger("rilica", Console.Error, result.GetValue(verbose) || MessageLogger.IsVerboseByEnvironment), Console.Error));
        return command;
    }

    /// <summary>The option that several commands have.</summary>
    public static Option<string?> ClangOption() => new(ClangOptionName) { Description = $"The clang that reads the headers, version {ClangLocator.OldestVersion} to {Llvm.ModuleLoader.LlvmMajorVersion} (default: {ClangLocator.Variable}, or the one on the path)" };

    private const string ClangOptionName = "--clang";

    private static int Run(string[] headers, string[] flags, string? output, string? sysroot, string? clang, MessageLogger logger, TextWriter error)
    {
        try
        {
            var compiler = FindClang(clang);
            var description = HeaderReader.Read(
                new HeaderRequest
                {
                    Headers = headers,
                    Flags = flags,
                    Directory = Directory.GetCurrentDirectory(),
                    Clang = compiler.Path,
                    ClangVersion = compiler.Version,
                    Sysroot = Sysroot.Find(sysroot, logger).Directory,
                },
                logger);
            byte[] text = description.ToJson();
            if (output is not null)
            {
                File.WriteAllBytes(output, text);
            }
            else
            {
                using var standardOutput = Console.OpenStandardOutput();
                standardOutput.Write(text);
            }

            return 0;
        }
        catch (Exception e) when (e is ToolchainException or CompileException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }

    /// <summary>The clang that a command line names, or that every command takes.</summary>
    private static (string Path, string Version) FindClang(string? given) => ClangLocator.Find(
        given is not null
            ? ClangLocator.Candidates(given, ToolchainDirectory.SearchPath, ClangOptionName)
            : ClangLocator.Candidates(Environment.GetEnvironmentVariable(ClangLocator.Variable), ToolchainDirectory.SearchPath));
}
