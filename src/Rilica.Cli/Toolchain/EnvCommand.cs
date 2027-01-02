using Microsoft.Extensions.Logging;
using Rilica.Llvm;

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
                    output.WriteLine($"Usage: {Usage}\n\nRuns COMMAND with CC, CXX, STRIP and PATH set for a build with rilica, or without COMMAND prints the variables for a shell.");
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
    /// <exception cref="ModuleLoadException">The linker of the build could not load libLLVM.</exception>
    public static ToolchainDirectory Find(MessageLogger logger)
    {
        // The linker reports this too, but a `configure` script hides that: it only says that the library is missing for which it
        // has tried a link. (`rilica cc` leaves it to the linker, whose message clang passes on)
        ModuleLoader.LoadLibrary();

        var toolchain = ToolchainDirectory.Find(Sysroot.Find(given: null, logger), logger);
        toolchain.AddTools(ToolchainDirectory.SearchPath);
        if (toolchain.ToolsOnMacOS is { } tools && !ToolchainDirectory.IsToProgram(Path.Combine(tools, "ar")))
        {
            throw new ToolchainException($"there is no llvm-ar for {toolchain.Clang}, and the ar of macOS leaves out objects that are not for macOS: `{ClangLocator.HowToInstallOnMacOS}` installs both");
        }

        return toolchain;
    }

    /// <summary>The variables that tell a build of the toolchain.</summary>
    /// <param name="hasShims">Whether <c>gcc</c>, <c>cc</c>, <c>g++</c>, <c>c++</c> and <c>uname</c> are those of the toolchain too.</param>
    public static List<(string Name, string? Value)> VariablesOf(ToolchainDirectory toolchain, bool hasShims, ILogger logger)
    {
        var variables = new List<(string, string?)>
        {
            ("PATH", string.Join(':', [.. hasShims ? [toolchain.Shims] : (string[])[], toolchain.Tools, .. toolchain.ToolsOnMacOS is { } tools ? [tools] : (string[])[], Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin"])),
            ("CC", CompilerOf(toolchain, logger)),
            ("CXX", PathOrNameOf(toolchain, ToolchainDirectory.CxxCompilerName)),
            ("STRIP", PathOrNameOf(toolchain, ToolchainDirectory.StripName)),
            ("RILICA_TOOLCHAIN", toolchain.Path),

            // (the default of the specification, which a program does not look at any more once there is a value)
            ("XDG_DATA_DIRS", $"{toolchain.Data}:{(Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } data ? data : "/usr/local/share:/usr/share")}"),
        };

        // (the libraries that pkg-config knows are those of the host. The directory need not be there: nothing is found then)
        AddIfNotSet("PKG_CONFIG_LIBDIR", Path.Combine(toolchain.Sysroot, "lib", "pkgconfig"));
        AddIfNotSet("CMAKE_TOOLCHAIN_FILE", toolchain.CMakeFile);
        return variables;

        void AddIfNotSet(string name, string value)
        {
            if (Environment.GetEnvironmentVariable(name) is null)
            {
                variables.Add((name, value));
            }
        }
    }

    /// <summary>The compiler as a Makefile can write it, which does not quote it.</summary>
    private static string CompilerOf(ToolchainDirectory toolchain, ILogger logger)
    {
        string compiler = PathOrNameOf(toolchain, ToolchainDirectory.CompilerName);
        if (compiler == ToolchainDirectory.CompilerName)
        {
            logger.LogWarning(
                "The path {Path} has characters that Makefiles do not expect. The compiler is given by its name, which works while PATH has it: {Variable} can name another place",
                toolchain.Path, ToolchainDirectory.Variable);
        }

        return compiler;
    }

    private static string PathOrNameOf(ToolchainDirectory toolchain, string tool) =>
        Path.Combine(toolchain.Tools, tool) is var path && Shell.Quote(path) == path ? path : tool;
}
