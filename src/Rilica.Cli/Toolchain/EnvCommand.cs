using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary><c>rilica env</c>: runs a command, such as a script that configures a build, with the toolchain in its environment.</summary>
internal static class EnvCommand
{
    public const string Name = "env";

    private const string Usage = "rilica env [--shims] [--] [COMMAND [ARG...]]";

    public static int Run(IReadOnlyList<string> commandLine) => BuildCommand.Run(Name, (output, logger) =>
    {
        // Only what is before the command is this one's
        bool hasShims = false;
        int start = 0;
        for (; start < commandLine.Count && commandLine[start].StartsWith('-'); start++)
        {
            switch (commandLine[start])
            {
                case "--shims":
                    hasShims = true;
                    continue;
                case "--help":
                    output.WriteLine($"Usage: {Usage}\n\nRuns COMMAND with CC and PATH set for a build with rilica, or without COMMAND prints the variables for a shell.");
                    return 0;
                case "--":
                    start++;
                    break;
                default:
                    throw new ToolchainException($"unknown option '{commandLine[start]}': {Usage}");
            }

            break;
        }

        var variables = VariablesOf(Find(logger), hasShims, logger);
        if (start < commandLine.Count)
        {
            return BuildCommand.Become(commandLine[start], [.. commandLine.Skip(start + 1)], variables, logger);
        }

        foreach (var (name, value) in variables)
        {
            output.WriteLine($"export {name}={Shell.Quote(value!)}");
        }

        return 0;
    });

    /// <summary>The toolchain for a build, with every tool that there is.</summary>
    public static ToolchainDirectory Find(MessageLogger logger)
    {
        var toolchain = ToolchainDirectory.Find(Sysroot.Find(given: null, logger), logger);
        toolchain.AddTools(ToolchainDirectory.SearchPath);
        return toolchain;
    }

    /// <summary>The variables that tell a build of the toolchain.</summary>
    /// <param name="hasShims">Whether <c>gcc</c>, <c>cc</c> and <c>uname</c> are those of the toolchain too.</param>
    public static List<(string Name, string? Value)> VariablesOf(ToolchainDirectory toolchain, bool hasShims, ILogger logger)
    {
        var variables = new List<(string, string?)>
        {
            ("PATH", string.Join(':', [.. hasShims ? [toolchain.Shims] : (string[])[], toolchain.Tools, Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin"])),
            ("CC", CompilerOf(toolchain, logger)),
            ("RILICA_TOOLCHAIN", toolchain.Path),
        };

        // (the libraries that pkg-config knows are those of the host. The directory need not be there: nothing is found then)
        const string libraries = "PKG_CONFIG_LIBDIR";
        if (Environment.GetEnvironmentVariable(libraries) is null)
        {
            variables.Add((libraries, Path.Combine(toolchain.Sysroot, "lib", "pkgconfig")));
        }

        return variables;
    }

    /// <summary>The compiler as a Makefile can write it, which does not quote it.</summary>
    private static string CompilerOf(ToolchainDirectory toolchain, ILogger logger)
    {
        string compiler = Path.Combine(toolchain.Tools, ToolchainDirectory.CompilerName);
        if (Shell.Quote(compiler) == compiler)
        {
            return compiler;
        }

        logger.LogWarning(
            "The path {Path} has characters that Makefiles do not expect. The compiler is given by its name, which works while PATH has it: {Variable} can name another place",
            toolchain.Path, ToolchainDirectory.Variable);
        return ToolchainDirectory.CompilerName;
    }
}
