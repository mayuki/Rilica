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

    /// <summary>Lets clang expand the macros of a file, with marks of where each line is from, and with the definitions of the macros.</summary>
    public Task<Result> Preprocess(string source) => Run(["-E", "-dD"], source);

    /// <summary>Lets clang describe the declarations of a file. No code is made.</summary>
    public Task<Result> Describe(string source) => Run(s_describe, source);

    /// <summary>Lets clang describe some of the declarations of a file, each by itself (<see cref="ClangAst.ReadSeveral"/>).</summary>
    /// <param name="only">What is in their names.</param>
    /// <exception cref="ToolchainException">clang takes longer than the limit, or writes more.</exception>
    public Task<Result> Describe(string source, string only, Limit limit) => Run([.. s_describe, "-Xclang", $"-ast-dump-filter={only}"], source, limit);

    private static readonly string[] s_describe = ["-fsyntax-only", "-Xclang", "-ast-dump=json"];

    /// <summary>How long clang may take, and how many bytes it may write.</summary>
    public sealed record Limit(TimeSpan Time, long Bytes);

    /// <summary>
    /// The options without those that say what clang writes and where, which a build has among its others: this reads what clang writes, and
    /// functions would be missing without a word (<c>-P</c> leaves out where they are from), or a file of the build would have another text.
    /// </summary>
    /// <param name="ofPreprocessor">Whether they are the parts of a <c>-Wp,</c>, in which <c>-MD</c> has the name of a file after it.</param>
    private static IEnumerable<string> WithoutOutputs(IReadOnlyList<string> flags, bool ofPreprocessor = false)
    {
        for (int i = 0; i < flags.Count; i++)
        {
            string flag = flags[i];
            switch (flag)
            {
                case "-o" or "--output" or "-MF" or "-MT" or "-MQ" or "-MJ":
                case "-MD" or "-MMD" when ofPreprocessor:
                    i++;
                    break;
                case "-c" or "-S" or "-E" or "-P" or "-C" or "-CC" or "-fsyntax-only":
                    break;
                case ['@', ..]:
                    // (what is in it would have to be looked at in the same way)
                    throw new ToolchainException($"{flag} names a file with options, which is not read for headers: give the options themselves");
                case ['-', 'W', 'p', ',', .. var parts]:
                    string[] others = [.. WithoutOutputs(parts.Split(','), ofPreprocessor: true)];
                    if (others.Length > 0)
                    {
                        yield return $"-Wp,{string.Join(',', others)}";
                    }

                    break;
                default:
                    if (!s_outputs.Any(output => flag.StartsWith(output, StringComparison.Ordinal)))
                    {
                        yield return flag;
                    }

                    break;
            }
        }
    }

    /// <summary>What other options begin with that say what clang writes: the names of headers for make, and macros in the place of the text.</summary>
    private static readonly string[] s_outputs = ["-o", "--output=", "-M", "-dM", "-dD", "-dN", "-dI", "-dU", "-save-temps", "--save-temps"];

    private async Task<Result> Run(string[] mode, string source, Limit? limit = null)
    {
        // (as `rilica cc` compiles, so that the types are those of the build. The last of two options counts: none of the flags
        // makes the headers those of another processor)
        string[] arguments =
        [
            "--no-default-config",
            .. WithoutOutputs(flags),
            $"--target={Sysroot.Target}", $"--sysroot={sysroot}", $"--gcc-toolchain={sysroot}", "-x", "c",
            "-w", "-ferror-limit=0", "-fno-color-diagnostics", "-fno-caret-diagnostics", "-fdiagnostics-format=clang", "-fshow-source-location", .. mode, "-",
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
        using var end = new CancellationTokenSource(limit?.Time ?? Timeout.InfiniteTimeSpan);
        var output = new MemoryStream();
        var copy = CopyAsync(process.StandardOutput.BaseStream, output, limit?.Bytes ?? Array.MaxLength, end.Token);
        try
        {
            await process.StandardInput.WriteAsync(source);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // (it has ended before it read everything, and says why)
        }

        try
        {
            await copy;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ToolchainException)
        {
            process.Kill(entireProcessTree: true);
            throw new ToolchainException($"{clang} {(exception is ToolchainException ? exception.Message : $"has not ended after {limit!.Time.TotalSeconds} seconds")}");
        }

        string[] lines = (await errors).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        await process.WaitForExitAsync();
        string[] told = [.. lines.Where(static line => line.Contains("error: ", StringComparison.Ordinal))];
        if (process.ExitCode != 0 && told.Length == 0)
        {
            throw new ToolchainException($"{clang} ended with {process.ExitCode}{(lines.Length > 0 ? $": {lines[0]}" : "")}");
        }

        return new Result(output.GetBuffer().AsMemory(0, (int)output.Length), told);
    }

    private static async Task CopyAsync(Stream from, MemoryStream to, long most, CancellationToken cancellation)
    {
        byte[] buffer = new byte[1 << 16];
        while (await from.ReadAsync(buffer, cancellation) is > 0 and var read)
        {
            if (to.Length + read > most)
            {
                throw new ToolchainException($"writes more than {most >> 20} MB");
            }

            to.Write(buffer, 0, read);
        }
    }
}
