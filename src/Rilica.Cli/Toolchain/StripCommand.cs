using Rilica.AArch64;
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

    /// <summary>Where the system's is looked for if the path has none, or one that has called this one.</summary>
    private const string SystemPath = "/usr/local/bin:/usr/bin:/bin";

    /// <summary>A variable that the strip has which is run in place of this one. If that runs this one again, neither would end.</summary>
    private const string Mark = "RILICA_RUNS_STRIP";

    /// <summary>The options whose value is the next argument.</summary>
    private static readonly HashSet<string> s_withValue = new(StringComparer.Ordinal)
    {
        "-F", "-I", "-O", "-K", "-N", "-R", "--target", "--input-target", "--output-target", "--keep-symbol", "--strip-symbol", "--remove-section", "--keep-section",
    };

    public static int Run(IReadOnlyList<string> commandLine) => BuildCommand.Run(Name, (_, logger) =>
    {
        string? output = null;
        var files = new List<int>();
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
                files.Add(i);
            }
        }

        if (output is not null && files.Count > 1)
        {
            throw new ToolchainException("-o: there is more than one file to strip");
        }

        int[] made = [.. files.Where(index => IsMadeHere(commandLine[index]))];
        if (made.Length < files.Count || files.Count == 0)
        {
            string? path = Environment.GetEnvironmentVariable(Mark) is null ? ToolchainDirectory.WithoutToolchains(ToolchainDirectory.SearchPath) : null;
            string system = ClangLocator.FindProgram(Name, path) ?? ClangLocator.FindProgram(Name, SystemPath)
                ?? throw new ToolchainException($"there is no strip of the system's in PATH or {SystemPath}");
            return BuildCommand.Become(system, [.. commandLine.Where((_, index) => !made.Contains(index))], [(Mark, "1")], logger);
        }

        if (output is not null)
        {
            FileSystem.Replace(commandLine[made[0]], output);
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
        return IsMadeHere(data) || (Archive.IsArchive(data) && Archive.Read(data, path).Exists(static member => IsMadeHere(member.Data) || JoinedObjects.IsOne(member.Data.Span)));
    }

    /// <summary>Whether this is of the toolchain, also an object of an assembly file: the system's strip is for the host's processor.</summary>
    private static bool IsMadeHere(ReadOnlyMemory<byte> data) =>
        ElfObject.Identify(data.Span) is { IsAArch64Object: true } || Launcher.IsOne(data.Span) || NamedInput.IsDotnetAssembly(data) || ModuleLoader.IsBitcode(data.Span);
}
