using System.Text;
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

    /// <summary>The assemblies of .NET's without a dot in their names. It loads those for any others of these names, and finds no start in them.</summary>
    private static readonly HashSet<string> s_namesOfDotNet = new(["System", "mscorlib", "netstandard", "WindowsBase"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The names for a link, or null if it is none of a program of Cargo's.</summary>
    public static CargoProgram? Of(GnuLdArguments arguments)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } name ||
            FileOfCargo.Match(Path.GetFileName(arguments.Output)) is not { Success: true, Groups: [_, var crate] } || crate.Value != name.Replace('-', '_'))
        {
            return null;
        }

        // The tests of the program are linked with the same variable and such a name, and would take its place
        // (one that is called test has names of a crate test itself)
        if (arguments.Inputs.Exists(static input => LibraryOfTests.IsMatch(input.Name)) ||
            (name != "test" && arguments.Inputs.Exists(static input => input.Name.EndsWith(".o", StringComparison.Ordinal) && File.Exists(input.Name) && HasTests(File.ReadAllBytes(input.Name)))))
        {
            return null;
        }

        string type = AssemblyNames.ClassOf(name);
        if (s_namesOfDotNet.Contains(type))
        {
            return null;
        }

        // (examples are linked where they stay)
        string directory = Path.GetDirectoryName(Path.GetFullPath(arguments.Output))!;
        return new CargoProgram(type, Path.Combine(Path.GetFileName(directory) == "deps" ? Path.GetDirectoryName(directory)! : directory, $"{type}.dll"));
    }

    /// <summary>Whether an object has names of the crate <c>test</c>: <c>_ZN4test…</c>, or as of Rust 1.97 <c>…Cs7C833VON1nb_4test…</c>.</summary>
    /// <remarks>With <c>lto = "fat"</c>, rustc has put all crates into its one object, and gives the linker none of their libraries.</remarks>
    private static bool HasTests(ReadOnlySpan<byte> data)
    {
        if (data.IndexOf("_ZN4test"u8) >= 0)
        {
            return true;
        }

        const int mostOfHash = 13;
        for (int at; (at = data.IndexOf("_4test"u8)) >= 0; data = data[(at + 1)..])
        {
            if (HashOfCrate.IsMatch(Encoding.Latin1.GetString(data[Math.Max(0, at - mostOfHash)..at])))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex("Cs[0-9A-Za-z]+\\z")]
    private static partial Regex HashOfCrate { get; }

    [GeneratedRegex("^(.+)-[0-9a-f]{16}$")]
    private static partial Regex FileOfCargo { get; }

    [GeneratedRegex("(^|/)libtest-[0-9a-f]{16}\\.rlib$")]
    private static partial Regex LibraryOfTests { get; }
}
