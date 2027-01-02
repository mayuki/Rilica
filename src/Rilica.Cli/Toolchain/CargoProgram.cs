using System.Text;
using System.Text.RegularExpressions;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The names of a program that Cargo links. Cargo asks for <c>deps/my_tool-0123456789abcdef</c>, or as of Rust 1.100 for
/// <c>build/my-package/0123456789abcdef/out/my_tool</c>, and has a hard link with the name <c>my-tool</c> to it afterwards, in the directory that has
/// <c>deps</c> or <c>build</c> in it. It knows nothing of the assembly beside that file, whose name an application of .NET is built with.
/// </summary>
/// <param name="Name">The name of the assembly and of its class.</param>
/// <param name="Assembly">The path of the assembly under this name, beside Cargo's link.</param>
/// <param name="Place">Where the file that Cargo asks for is, as seen from its link: a directory with a slash behind it.</param>
internal sealed partial record CargoProgram(string Name, string Assembly, string Place)
{
    /// <summary>The variable that Cargo sets for rustc, and so for its linker, where it compiles a program.</summary>
    internal const string Variable = "CARGO_BIN_NAME";

    /// <summary>The assemblies of .NET's without a dot in their names. It loads those for any others of these names, and finds no start in them.</summary>
    private static readonly HashSet<string> s_namesOfDotNet = new(["System", "mscorlib", "netstandard", "WindowsBase"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The names for a link, or null if it is none of a program of Cargo's.</summary>
    public static CargoProgram? Of(GnuLdArguments arguments)
    {
        string output = Path.GetFullPath(arguments.Output);
        var (directory, file) = (Path.GetDirectoryName(output)!, Path.GetFileName(output));
        var unit = DirectoryOfUnit.Match(directory.Replace('\\', '/'));
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } name ||
            (unit.Success ? file : FileOfCargo.Match(file).Groups[1].Value) != name.Replace('-', '_'))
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
        bool isOfDotNet = s_namesOfDotNet.Contains(type);
        if (unit is { Success: true, Groups: [_, var above, var place, var hash] })
        {
            // (nothing else tells the linker that it is an example, whose link is in a directory of its own. Cargo keeps rustc's messages
            // in this file, and there is always one before the link, because Cargo asks for it: --force-warn=unused_crate_dependencies)
            bool isExample = File.Exists(Path.Combine(directory, "..", "fingerprint", $"output-example-{name}"));
            type = isOfDotNet ? $"{file}-{hash}" : type;
            return new CargoProgram(type, Path.Combine(above.Value, isExample ? "examples" : "", $"{type}.dll"), $"{(isExample ? "../" : "")}{place}/");
        }

        if (isOfDotNet)
        {
            return null;
        }

        // (examples are linked where they stay)
        bool isInDeps = Path.GetFileName(directory) == "deps";
        return new CargoProgram(type, Path.Combine(isInDeps ? Path.GetDirectoryName(directory)! : directory, $"{type}.dll"), isInDeps ? "deps/" : "");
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

    /// <summary>The name of a file that Cargo asks for, up to Rust 1.99. Later versions give only tests one with a hash.</summary>
    [GeneratedRegex("^(.+)-[0-9a-f]{16}$")]
    private static partial Regex FileOfCargo { get; }

    /// <summary>The directory that a program of a package is linked in, as of Rust 1.100.</summary>
    [GeneratedRegex("^(.*)/(build/[^/]+/([0-9a-f]{16})/out)$")]
    private static partial Regex DirectoryOfUnit { get; }

    [GeneratedRegex("(^|/)libtest-[0-9a-f]{16}\\.rlib$")]
    private static partial Regex LibraryOfTests { get; }
}
