using System.Text.RegularExpressions;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The names of a program that Cargo links. Cargo asks for <c>deps/my_tool-0123456789abcdef</c> and has a hard link with the name <c>my-tool</c> to it
/// afterwards, one directory above. It knows nothing of the assembly beside that file, whose name an application of .NET is built with.
/// </summary>
/// <param name="Name">The name of the assembly and of its class.</param>
/// <param name="Assembly">The path of the assembly under this name, beside Cargo's link.</param>
internal sealed partial record CargoProgram(string Name, string Assembly)
{
    /// <summary>The variable that Cargo sets for rustc, and so for its linker, where it compiles a program.</summary>
    internal const string Variable = "CARGO_BIN_NAME";

    /// <summary>The names for a link, or null if it is none of a program of Cargo's.</summary>
    public static CargoProgram? Of(GnuLdArguments arguments)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } name ||
            FileOfCargo.Match(Path.GetFileName(arguments.Output)) is not { Success: true, Groups: [_, var crate] } || crate.Value != name.Replace('-', '_'))
        {
            return null;
        }

        // The tests of the program are linked with the same variable and such a name, and would take its place
        if (arguments.Inputs.Exists(static input => LibraryOfTests.IsMatch(input.Name)))
        {
            return null;
        }

        // (examples are linked where they stay)
        string directory = Path.GetDirectoryName(Path.GetFullPath(arguments.Output))!, type = AssemblyNames.ClassOf(name);
        return new CargoProgram(type, Path.Combine(Path.GetFileName(directory) == "deps" ? Path.GetDirectoryName(directory)! : directory, $"{type}.dll"));
    }

    [GeneratedRegex("^(.+)-[0-9a-f]{16}$")]
    private static partial Regex FileOfCargo { get; }

    [GeneratedRegex("(^|/)libtest-[0-9a-f]{16}\\.rlib$")]
    private static partial Regex LibraryOfTests { get; }
}
