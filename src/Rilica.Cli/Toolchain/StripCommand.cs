using Rilica.Linker;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica strip</c>: the strip of a build, which has nothing to take from the files that this toolchain makes, and is the
/// system's for all others.
/// </summary>
internal static class StripCommand
{
    public const string Name = "strip";

    /// <summary>Where the system's is looked for: not on the path, where this one may be under that name.</summary>
    private const string SystemPath = "/usr/local/bin:/usr/bin:/bin";

    /// <summary>The options whose value is the next argument.</summary>
    private static readonly HashSet<string> s_withValue = new(StringComparer.Ordinal)
    {
        "-F", "-I", "-O", "-K", "-N", "-R", "--target", "--input-target", "--output-target", "--keep-symbol", "--strip-symbol", "--remove-section", "--keep-section",
    };

    public static int Run(IReadOnlyList<string> commandLine) => BuildCommand.Run(Name, (_, logger) =>
    {
        string? output = null;
        var files = new List<string>();
        for (int i = 0; i < commandLine.Count; i++)
        {
            string word = commandLine[i];
            if (word == "-o")
            {
                output = ++i < commandLine.Count ? commandLine[i] : throw new ToolchainException("-o: missing argument");
            }
            else if (word is ['-', 'o', .. var value])
            {
                output = value;
            }
            else if (s_withValue.Contains(word))
            {
                i++;
            }
            else if (word is not ['-', ..])
            {
                files.Add(word);
            }
        }

        string[] made = [.. files.Where(IsMadeHere)];
        if (made.Length < files.Count || files.Count == 0)
        {
            string system = ClangLocator.FindProgram(Name, SystemPath) ?? throw new ToolchainException($"there is no strip of the system's in {SystemPath}");
            return BuildCommand.Become(system, [.. commandLine.Where(word => !made.Contains(word))], [], logger);
        }

        if (output is not null && FileSystem.PathWithoutLinks(output) != FileSystem.PathWithoutLinks(made[0]))
        {
            // (with the mode, by which a program can be run)
            File.Delete(output);
            File.Copy(made[0], output);
        }

        return 0;
    });

    private static bool IsMadeHere(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] data = File.ReadAllBytes(path);
        return Launcher.IsOne(data) || NamedInput.IsDotnetAssembly(data) || ModuleLoader.IsBitcode(data) ||
            (Archive.IsArchive(data) && Archive.Read(data, path).Exists(static member => ModuleLoader.IsBitcode(member.Data.Span) || JoinedObjects.IsOne(member.Data.Span)));
    }
}
