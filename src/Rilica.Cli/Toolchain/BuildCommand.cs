using System.Text;
using Microsoft.Extensions.Logging;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>What the commands have in common that become another program: <c>rilica cc</c>, <c>env</c> and <c>make</c>.</summary>
internal static class BuildCommand
{
    /// <summary>Runs one, with its standard output and what it says otherwise.</summary>
    public static int Run(string name, Func<StreamWriter, MessageLogger, int> run)
    {
        // The console of .NET sets the terminal up for a program that reads from it, and nobody would set it back
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        var logger = MessageLogger.ForBuild($"rilica {name}", error);
        try
        {
            return Exec.IsSupported ? run(output, logger) : throw new ToolchainException("this command needs Linux or macOS");
        }
        catch (Exception e) when (e is ToolchainException or ModuleLoadException or IOException or UnauthorizedAccessException)
        {
            logger.LogError("{Message}", e.Message);
            return 1;
        }
    }

    /// <summary>Becomes a program, or tells why it cannot.</summary>
    /// <inheritdoc cref="Exec.Replace"/>
    public static int Become(string file, IReadOnlyList<string> arguments, IEnumerable<(string Name, string? Value)> environment, MessageLogger logger)
    {
        logger.LogInformation("{Command}", Shell.Line([file, .. arguments]));
        int exitCode = Exec.Replace(file, arguments, environment, out string problem);
        logger.LogError("{Message}", problem);
        return exitCode;
    }
}
