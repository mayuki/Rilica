using System.Diagnostics;
using System.Text.RegularExpressions;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>Finds clang, whose bitcode libLLVM is to read, and the tools of LLVM that belong to it.</summary>
internal static partial class ClangLocator
{
    /// <summary>The variable that names the clang to use.</summary>
    public const string Variable = "RILICA_CLANG";

    /// <summary>A variable that the programs have which are run as clang. A script that runs this tool again would never end.</summary>
    public const string Mark = "RILICA_RUNS_CLANG";

    /// <summary>The oldest version that programs are compiled with.</summary>
    public const int OldestVersion = 18;

    /// <remarks>Apple's has version numbers of its own, which do not say what its bitcode is.</remarks>
    [GeneratedRegex(@"(Apple )?clang version (\d+)[0-9.]*")]
    private static partial Regex VersionPattern { get; }

    [GeneratedRegex(@"LLVM version (\d+)[0-9.]*")]
    private static partial Regex VersionOfToolPattern { get; }

    /// <summary>
    /// The compilers to look at, the first of a version that can be used being the one: the one that is asked for, or the
    /// <c>clang</c> of the path and then those with a version in their names, the newest first. On macOS the last are those of
    /// Homebrew, which it has on no path, and the system's is left out: it is Apple's, and only a program that asks for the
    /// installation of Apple's tools where they are missing.
    /// </summary>
    /// <param name="given">The value of <see cref="Variable"/>, or null.</param>
    /// <param name="searchPath">The value of <c>PATH</c>.</param>
    /// <param name="givenBy">What <paramref name="given"/> is the value of, for a message.</param>
    /// <exception cref="ToolchainException">The one that is asked for is not there.</exception>
    public static IEnumerable<string> Candidates(string? given, string? searchPath, string givenBy = Variable)
    {
        if (!string.IsNullOrEmpty(given))
        {
            return [FindProgram(given, searchPath) ?? throw new ToolchainException($"{givenBy} names {given}, which is no program")];
        }

        int[] versions = [.. Enumerable.Range(OldestVersion, ModuleLoader.LlvmMajorVersion - OldestVersion + 1).Reverse()];
        var ofPath = versions.Select(static version => $"clang-{version}").Prepend("clang").Select(name => FindProgram(name, searchPath)).OfType<string>();
        return OperatingSystem.IsMacOS()
            ? [.. ofPath.Where(static clang => clang != "/usr/bin/clang"), .. versions.SelectMany(Homebrew.DirectoriesOf).Select(static directory => ProgramAt(Path.Combine(directory, "bin", "clang"))).OfType<string>()]
            : ofPath;
    }

    /// <summary>The clang that a command line names, or that every command takes.</summary>
    /// <param name="given">The one of the command line, or null.</param>
    /// <param name="givenBy">The option that names it, for a message.</param>
    /// <exception cref="ToolchainException">It is not there, or cannot be used.</exception>
    public static (string Path, string Version) Find(string? given, string givenBy) => Find(
        given is not null
            ? Candidates(given, ToolchainDirectory.SearchPath, givenBy)
            : Candidates(Environment.GetEnvironmentVariable(Variable), ToolchainDirectory.SearchPath));

    /// <summary>Finds a compiler that can be used, with its version.</summary>
    /// <param name="compilers">The compilers to look at.</param>
    /// <exception cref="ToolchainException">There is none.</exception>
    public static (string Path, string Version) Find(IEnumerable<string> compilers)
    {
        var unusable = new List<string>();
        foreach (string clang in compilers)
        {
            string? version = VersionOf(clang);
            if (IsUsable(version))
            {
                return (clang, version!);
            }

            unusable.Add(NameOfUnusable(clang, version));
        }

        throw NotFound(unusable);
    }

    /// <summary>What a message calls a compiler that cannot be used.</summary>
    /// <param name="version">Its version, or null for what is no clang.</param>
    public static string NameOfUnusable(string clang, string? version) => version is null ? $"{clang}, which is no clang" : $"{clang} of version {version}";

    /// <summary>Why nothing was found, with what was found and cannot be used.</summary>
    public static ToolchainException NotFound(IReadOnlyCollection<string> unusable) => new(
        $"there is no clang {OldestVersion} to {ModuleLoader.LlvmMajorVersion}{(unusable.Count > 0 ? $", but {string.Join(" and ", unusable)}" : "")}: " +
        $"install one{(OperatingSystem.IsMacOS() ? $" ({HowToInstallOnMacOS})" : "")}, or name it with {Variable}");

    /// <summary>The command that installs clang and the tools that belong to it.</summary>
    public static string HowToInstallOnMacOS { get; } = $"brew install {Homebrew.FormulaOf(ModuleLoader.LlvmMajorVersion)}";

    /// <summary>The version that a compiler says it has, or null if it is no clang.</summary>
    public static string? VersionOf(string clang) => VersionOf(clang, VersionPattern);

    private static string? VersionOf(string program, Regex pattern)
    {
        try
        {
            using var process = Process.Start(
                new ProcessStartInfo(program, ["--version"]) { RedirectStandardOutput = true, RedirectStandardError = true, Environment = { [Mark] = "1" } })!;
            var error = process.StandardError.ReadToEndAsync();
            var match = pattern.Match(process.StandardOutput.ReadToEnd());
            process.WaitForExit();
            error.Wait();
            string version = match.Value[(match.Value.LastIndexOf(' ') + 1)..];
            return !match.Success ? null : match.Value.StartsWith("Apple", StringComparison.Ordinal) ? $"Apple {version}" : version;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Whether programs can be compiled with a version: libLLVM reads no bitcode of a later one.</summary>
    public static bool IsUsable(string? version) => MajorOf(version) is >= OldestVersion and <= ModuleLoader.LlvmMajorVersion;

    private static int? MajorOf(string? version) => int.TryParse(version?.Split('.')[0], out int major) ? major : null;

    /// <summary>
    /// A tool of LLVM (<c>llvm-ar</c>): the one beside a compiler, or one on the path. One that is older than the compiler may not
    /// read what that writes, and a build without one takes the host's, which need not read it.
    /// </summary>
    public static string? FindTool(string name, string clang, string? version, string? searchPath)
    {
        // (the directory of a link is the one that stays where Homebrew has another patch of a version)
        string[] directories = [Path.GetDirectoryName(Path.GetFullPath(clang))!, Path.GetDirectoryName(FileSystem.RealPathOf(clang))!];
        return ((string?[])[.. directories.Select(directory => ProgramAt(Path.Combine(directory, name))), FindProgram($"{name}-{MajorOf(version)}", searchPath), FindProgram(name, searchPath)])
            .OfType<string>().FirstOrDefault(program => MajorOf(VersionOf(program, VersionOfToolPattern)) >= MajorOf(version));
    }

    /// <summary>The path of a program that is named as a shell takes it: by its path, or by a name that is looked for.</summary>
    public static string? FindProgram(string name, string? searchPath)
    {
        if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            return ProgramAt(Path.GetFullPath(name));
        }

        return FindPrograms(name, searchPath).FirstOrDefault();
    }

    /// <summary>The paths of all programs of a name, in the order of the path.</summary>
    public static IEnumerable<string> FindPrograms(string name, string? searchPath) =>
        searchPath?.Split(Path.PathSeparator).Select(directory => ProgramAt(Path.GetFullPath(Path.Combine(directory, name)))).OfType<string>() ?? [];

    /// <summary>The path of the program that a path names, or null. On Windows the name need not have its <c>.exe</c>.</summary>
    private static string? ProgramAt(string path) =>
        OperatingSystem.IsWindows() && IsProgram($"{path}.exe") ? $"{path}.exe" : IsProgram(path) ? path : null;

    private static bool IsProgram(string path) => File.Exists(path) &&
        (OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
}
