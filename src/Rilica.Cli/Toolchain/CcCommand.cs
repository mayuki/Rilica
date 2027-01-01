using System.Text;
using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica cc</c> and <c>rilica c++</c>: clang as a cross compiler whose programs are assemblies. They take the command line
/// of clang, and become clang with the target, the sysroot, the form of the objects and the linker set.
/// </summary>
internal static class CcCommand
{
    public const string Name = "cc";

    /// <summary>The name for C++, as which clang links its standard library too.</summary>
    public const string CxxName = "c++";

    /// <summary>What the scripts of a <see cref="ToolchainDirectory"/> say, so that nothing is looked for.</summary>
    public const string ClangOption = "--rilica-clang=", SysrootOption = "--rilica-sysroot=", LinkerOption = "--rilica-ld=";

    /// <summary>
    /// The variables that name directories to clang, or change its arguments. They are for programs of the host, whose headers
    /// and libraries clang would take also with a sysroot.
    /// </summary>
    public static string[] VariablesOfHost { get; } =
        ["CPATH", "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "OBJC_INCLUDE_PATH", "OBJCPLUS_INCLUDE_PATH", "LIBRARY_PATH", "CCC_OVERRIDE_OPTIONS"];

    /// <param name="name">Which of the two it is.</param>
    public static int Run(string name, IReadOnlyList<string> commandLine) => BuildCommand.Run(name, (output, logger) => Run(name, commandLine, output, logger));

    private static int Run(string name, IReadOnlyList<string> commandLine, StreamWriter output, MessageLogger logger)
    {
        if (Environment.GetEnvironmentVariable(ClangLocator.Mark) is not null)
        {
            throw new ToolchainException($"the clang that this command runs has run it again: {ClangLocator.Variable} has to name clang itself");
        }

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
                // (no note: the crate cc, which passes on rustc's, takes an option with one for not supported, and warns of each file)
                logger.LogInformation("{Option} is compiled as -flto=full", option);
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
            .. name == CxxName ? ["--driver-mode=g++"] : (string[])[],
            $"--target={Sysroot.Target}",
            .. arguments.Sysroot is null ? [$"--sysroot={sysroot}"] : (string[])[],

            // clang 18 looks for a GCC for the processor in the directories of the host too, and takes the headers and libraries
            // of its glibc before those of the sysroot. It finds none here
            $"--gcc-toolchain={arguments.Sysroot ?? sysroot}",

            // (a compilation has no use for the linker, and -Werror makes that an error)
            "--start-no-unused-arguments",
            .. arguments.MakesObjects ? ["-flto=full"] : (string[])[],
            $"--ld-path={linker}",
            "-stdlib=libc++",
            "-stdlib++-isystem", HeadersOfCxx(arguments.Sysroot ?? sysroot, linker),
            "--end-no-unused-arguments",
            .. arguments.Arguments,
        ];
        string[] variables = [.. VariablesOfHost.Where(static name => Environment.GetEnvironmentVariable(name) is not null)];
        if (variables.Length > 0)
        {
            logger.LogInformation("clang does not see these variables, which are for programs of the host: {Variables}", string.Join(' ', variables));
        }

        return BuildCommand.Become(clang, words, [(ClangLocator.Mark, "1"), .. variables.Select(static name => (name, (string?)null))], logger);
    }

    /// <summary>The headers of the standard library of C++: those of the sysroot, or else ones that say that there is none.</summary>
    /// <remarks>Without such ones clang says of a header that it is not found, as if a file of the project were missing.</remarks>
    private static string HeadersOfCxx(string sysroot, string linker)
    {
        string headers = Path.Combine(sysroot, "include", "c++", "v1");
        return Directory.Exists(headers) ? headers : ToolchainDirectory.MissingCxxHeadersOf(linker);
    }
}
