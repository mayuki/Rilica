using System.CommandLine;

namespace Rilica.Cli.Toolchain;

/// <summary><c>rilica sysroot</c>: tells where the C library and its headers are, for a compiler that is called without this tool.</summary>
internal static class SysrootCommand
{
    /// <summary>The option that several commands have.</summary>
    public static Option<string?> SysrootOption() => new("--sysroot") { Description = $"The directory of the C library and its headers, as eng/musl/build.sh builds it (default: {Sysroot.Variable}, or the one that comes with rilica)" };

    public static Command Create()
    {
        var given = SysrootOption();
        var verbose = new Option<bool>("--verbose", "-v") { Description = "Say on standard error what it was built from" };
        var command = new Command("sysroot", "Print the directory of the C library and its headers that programs are linked with, for clang's --sysroot") { given, verbose };
        command.SetAction(result => Run(result.GetValue(given), result.GetValue(verbose), Console.Out, Console.Error));
        return command;
    }

    public static int Run(string? given, bool isVerbose, TextWriter output, TextWriter error)
    {
        isVerbose |= MessageLogger.IsVerboseByEnvironment;
        try
        {
            var sysroot = Sysroot.Find(given, new MessageLogger("rilica", error, isVerbose));
            output.WriteLine(sysroot.Directory);
            if (isVerbose && sysroot.Description is { } description)
            {
                error.WriteLine($"rilica: {description.Libc}, compiled by clang {description.Clang}; interface {description.Interface}; sources {description.Sources}");
            }

            return 0;
        }
        catch (ToolchainException e)
        {
            error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }
}
