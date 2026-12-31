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

    /// <summary>
    /// A variable that the strip has which is run in place of this one: the paths of those that were run so. One that calls this one
    /// again is not run a second time, since neither would end.
    /// </summary>
    private const string Mark = "RILICA_RUNS_STRIP";

    /// <summary>The options of one letter that have a value, in the same argument or in the next.</summary>
    private const string LettersWithValue = "FIOKNRo";

    /// <summary>The long options whose value is the next argument if it is not behind a <c>=</c>.</summary>
    private static readonly HashSet<string> s_withValue = new(StringComparer.Ordinal)
    {
        "--target", "--input-target", "--output-target", "--output-file", "--keep-symbol", "--strip-symbol", "--remove-section", "--keep-section", "--remove-relocations",
    };

    public static int Run(IReadOnlyList<string> arguments) => BuildCommand.Run(Name, (_, logger) =>
    {
        var commandLine = ResponseFile.Expand(arguments);
        string? output = null;
        var files = new List<int>();
        for (int i = 0; i < commandLine.Count; i++)
        {
            if (commandLine[i] is not ['-', ..])
            {
                files.Add(i);
            }
            else if (OptionWithValue(commandLine[i]) is var (option, value))
            {
                value ??= ++i < commandLine.Count ? commandLine[i] : throw new ToolchainException($"{option}: missing argument");
                output = option is "-o" or "--output-file" ? value : output;
            }
        }

        int[] made = [.. files.Where(index => IsMadeHere(commandLine[index]))];
        if (made is [])
        {
            // (with the arguments as they are: they can have options that only that strip knows)
            return RunSystems(arguments, logger);
        }

        if (output is not null && files.Count > 1)
        {
            throw new ToolchainException("-o: there is more than one file to strip");
        }

        if (made.Length < files.Count)
        {
            return RunSystems([.. commandLine.Where((_, index) => !made.Contains(index))], logger);
        }

        if (output is not null)
        {
            FileSystem.Replace(commandLine[made[0]], output);
        }

        return 0;
    });

    /// <summary>An option that has a value, and the value if it is in the same argument.</summary>
    private static (string Option, string? Value)? OptionWithValue(string argument)
    {
        if (argument.StartsWith("--", StringComparison.Ordinal))
        {
            return argument.Split('=', 2) is [var option, .. var rest] && s_withValue.Contains(option) ? (option, rest is [var value] ? value : null) : null;
        }

        // Letters without a value can be before it: `-so FILE`
        int letter = argument.AsSpan(1).IndexOfAny(LettersWithValue) + 1;
        return letter == 0 ? null : ($"-{argument[letter]}", letter + 1 < argument.Length ? argument[(letter + 1)..] : null);
    }

    private static int RunSystems(IReadOnlyList<string> arguments, MessageLogger logger)
    {
        string[] ran = Environment.GetEnvironmentVariable(Mark)?.Split(Path.PathSeparator) ?? [];
        string system = ClangLocator.FindPrograms(Name, ToolchainDirectory.WithoutToolchains(ToolchainDirectory.SearchPath))
            .Concat(ClangLocator.FindPrograms(Name, SystemPath))
            .FirstOrDefault(program => !ran.Contains(program))
            ?? throw new ToolchainException($"there is no strip of the system's in PATH or {SystemPath}");
        return BuildCommand.Become(system, arguments, [(Mark, string.Join(Path.PathSeparator, [.. ran, system]))], logger);
    }

    private static bool IsMadeHere(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            // A program of the host can be of gigabytes with its debug information: its beginning says that it is one
            byte[] data = new byte[64];
            using (var file = File.OpenRead(path))
            {
                data = data[..file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false)];
            }

            if (Archive.IsArchive(data))
            {
                return Archive.Read(path).Exists(static member => IsMadeHere(member.Data) || JoinedObjects.IsOne(member.Data.Span));
            }

            return IsMadeHere(data.AsSpan().StartsWith("MZ"u8) ? File.ReadAllBytes(path) : data);
        }
        catch (Exception e) when (e is LinkException or IOException or UnauthorizedAccessException)
        {
            return false; // (what is wrong with it is told by the system's)
        }
    }

    /// <summary>Whether this is of the toolchain, also an object of an assembly file: the system's strip is for the host's processor.</summary>
    /// <param name="data">The file, or its beginning if it does not begin as an assembly of .NET.</param>
    private static bool IsMadeHere(ReadOnlyMemory<byte> data) =>
        ElfObject.Identify(data.Span) is { IsAArch64Object: true } || Launcher.IsOne(data.Span) || NamedInput.IsDotnetAssembly(data) || ModuleLoader.IsBitcode(data.Span);
}
