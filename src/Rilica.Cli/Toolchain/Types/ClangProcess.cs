using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>Runs clang on C that it reads from its standard input, as the target of a build, for what it says of the declarations.</summary>
/// <param name="clang">The path of the compiler.</param>
/// <param name="sysroot">The directory of the C library.</param>
/// <param name="flags">What a build gives the compiler to read the headers.</param>
/// <param name="directory">The directory from which paths in the flags are.</param>
internal sealed class ClangProcess(string clang, string sysroot, IReadOnlyList<string> flags, string directory, ILogger logger)
{
    /// <param name="Output">What it wrote to its standard output.</param>
    /// <param name="Errors">The lines of its errors.</param>
    public sealed record Result(ReadOnlyMemory<byte> Output, IReadOnlyList<string> Errors);

    /// <summary>Lets clang expand the macros of a file, with marks of where each line is from.</summary>
    public Task<Result> Preprocess(string source) => Run(["-E"], source);

    /// <summary>Lets clang describe the declarations of a file. No code is made.</summary>
    public Task<Result> Describe(string source) => Run(["-fsyntax-only", "-Xclang", "-ast-dump=json"], source);

    /// <summary>What the options for other files begin with: that of the object, and those with the names of the headers for make.</summary>
    private static readonly string[] s_outputs = ["-o", "-M", "-Wp,-M"];

    /// <summary>
    /// The options without those that say what clang writes and where, which a build has among its others: this reads what clang writes, and
    /// functions would be missing without a word (<c>-P</c> leaves out where they are from).
    /// </summary>
    private static IEnumerable<string> WithoutOutputs(IReadOnlyList<string> flags)
    {
        for (int i = 0; i < flags.Count; i++)
        {
            string flag = flags[i];
            if (flag is "-o" or "-MF" or "-MT" or "-MQ" or "-MJ")
            {
                i++;
            }
            else if (flag is not ("-c" or "-S" or "-E" or "-P" or "-fsyntax-only") && !s_outputs.Any(output => flag.StartsWith(output, StringComparison.Ordinal)))
            {
                yield return flag;
            }
        }
    }

    private async Task<Result> Run(string[] mode, string source)
    {
        // (as `rilica cc` compiles, so that the types are those of the build)
        string[] arguments =
        [
            "--no-default-config", $"--target={Sysroot.Target}", $"--sysroot={sysroot}", $"--gcc-toolchain={sysroot}", "-x", "c",
            .. WithoutOutputs(flags),
            "-w", "-ferror-limit=0", "-fno-color-diagnostics", "-fno-caret-diagnostics", .. mode, "-",
        ];
        logger.LogInformation("{Command}", Shell.Line([clang, .. arguments]));
        var start = new ProcessStartInfo(clang, arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment[ClangLocator.Mark] = "1";
        foreach (string variable in CcCommand.VariablesOfHost)
        {
            start.Environment.Remove(variable);
        }

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        try
        {
            await process.StandardInput.WriteAsync(source);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // (it has ended before it read everything, and says why)
        }

        await copy;
        string[] lines = (await errors).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        await process.WaitForExitAsync();
        string[] told = [.. lines.Where(static line => line.Contains("error: ", StringComparison.Ordinal))];
        if (process.ExitCode != 0 && told.Length == 0)
        {
            throw new ToolchainException($"{clang} ended with {process.ExitCode}{(lines.Length > 0 ? $": {lines[0]}" : "")}");
        }

        return new Result(output.GetBuffer().AsMemory(0, (int)output.Length), told);
    }
}
