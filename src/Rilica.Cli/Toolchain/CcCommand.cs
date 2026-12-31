using System.Text;
using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica cc</c>: clang as a cross compiler whose programs are assemblies. It takes the command line of clang, and becomes
/// clang with the target, the sysroot, the form of the objects and the linker set.
/// </summary>
internal static class CcCommand
{
    public const string Name = "cc";

    /// <summary>What the scripts of a <see cref="ToolchainDirectory"/> say, so that nothing is looked for.</summary>
    public const string ClangOption = "--rilica-clang=", SysrootOption = "--rilica-sysroot=", LinkerOption = "--rilica-ld=";

    /// <summary>
    /// The variables that name directories to clang, or change its arguments. They are for programs of the host, whose headers
    /// and libraries clang would take also with a sysroot.
    /// </summary>
    private static readonly string[] s_variablesOfHost =
        ["CPATH", "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "OBJC_INCLUDE_PATH", "OBJCPLUS_INCLUDE_PATH", "LIBRARY_PATH", "CCC_OVERRIDE_OPTIONS"];

    public static int Run(IReadOnlyList<string> commandLine)
    {
        // The console of .NET sets the terminal up for a program that reads from it, and nobody would set it back
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        var logger = MessageLogger.ForBuild($"rilica {Name}", error);
        try
        {
            if (!Exec.IsSupported)
            {
                throw new ToolchainException("this command needs Linux");
            }

            if (Environment.GetEnvironmentVariable(ClangLocator.Mark) is not null)
            {
                throw new ToolchainException($"the clang that this command runs has run it again: {ClangLocator.Variable} has to name clang itself");
            }

            return Run(commandLine, output, logger);
        }
        catch (ToolchainException e)
        {
            logger.LogError("{Message}", e.Message);
            return 1;
        }
    }

    private static int Run(IReadOnlyList<string> commandLine, StreamWriter output, MessageLogger logger)
    {
        string? clang = null, sysroot = null, linker = null;
        int own = 0;
        for (; own < commandLine.Count; own++)
        {
            string option = commandLine[own];
            if (option.StartsWith(ClangOption, StringComparison.Ordinal))
            {
                clang = option[ClangOption.Length..];
            }
            else if (option.StartsWith(SysrootOption, StringComparison.Ordinal))
            {
                sysroot = option[SysrootOption.Length..];
            }
            else if (option.StartsWith(LinkerOption, StringComparison.Ordinal))
            {
                linker = option[LinkerOption.Length..];
            }
            else
            {
                break;
            }
        }

        var arguments = CcArguments.Parse([.. commandLine.Skip(own)], static content => Exec.MakeFile("rilica-arguments", Encoding.UTF8.GetBytes(content)));
        if (clang is null || sysroot is null || linker is null)
        {
            var toolchain = ToolchainDirectory.Find(Sysroot.Find(arguments.Sysroot, logger), logger);
            (clang, sysroot, linker) = (toolchain.Clang, toolchain.Sysroot, toolchain.Linker);
        }

        if (arguments.AsksForLinker)
        {
            // (clang would name the linker of the host)
            output.WriteLine(ToolchainDirectory.LinkerToolOf(linker));
            return 0;
        }

        if (arguments.MakesObjects)
        {
            foreach (string option in arguments.OtherLinkTimeOptimization.Distinct())
            {
                logger.Note($"{option} is compiled as -flto=full");
            }

            foreach (string option in arguments.MachineCode.Distinct())
            {
                logger.LogWarning("{Option} is ignored: objects for Rilica are always LLVM bitcode", option);
            }
        }

        string[] words =
        [
            // A file beside clang may have arguments for programs of the host
            "--no-default-config",
            $"--target={Sysroot.Target}",
            .. arguments.Sysroot is null ? [$"--sysroot={sysroot}"] : (string[])[],

            // clang 18 looks for a GCC for the processor in the directories of the host too, and takes the headers and libraries
            // of its glibc before those of the sysroot. It finds none here
            $"--gcc-toolchain={arguments.Sysroot ?? sysroot}",

            // (a compilation has no use for the linker, and -Werror makes that an error)
            "--start-no-unused-arguments",
            .. arguments.MakesObjects ? ["-flto=full"] : (string[])[],
            $"--ld-path={linker}",
            "--end-no-unused-arguments",
            .. arguments.Arguments,
        ];
        string[] variables = [.. s_variablesOfHost.Where(static name => Environment.GetEnvironmentVariable(name) is not null)];
        if (variables.Length > 0)
        {
            logger.LogInformation("clang does not see these variables, which are for programs of the host: {Variables}", string.Join(' ', variables));
        }

        logger.LogInformation("{Command}", Shell.Line([clang, .. words]));
        int exitCode = Exec.Replace(clang, words, [(ClangLocator.Mark, "1"), .. variables.Select(static name => (name, (string?)null))], out string problem);
        logger.LogError("{Message}", problem);
        return exitCode;
    }
}
