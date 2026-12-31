using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>What <c>toolchain.json</c> says a directory was made of, for whoever looks at it.</summary>
internal sealed record ToolchainDescription(string Rilica, string[] Command, string Clang, string? ClangVersion, string Sysroot);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ToolchainDescription))]
internal sealed partial class ToolchainJson : JsonSerializerContext;

/// <summary>
/// A directory with the programs that a build calls by the names of a cross compiler's: scripts that call this tool with the
/// clang and the sysroot that were found, and links to LLVM's tools.
/// </summary>
/// <remarks>
/// A build writes the paths of its compiler into its own files and calls it again days later. So the directory is one for ever:
/// its name is made of all that is in it, another clang or another version of this tool has another directory, and nothing is
/// changed or removed. Only links to tools of LLVM that are installed later are added (<see cref="AddTools"/>).
/// </remarks>
/// <param name="Path">The directory.</param>
/// <param name="Clang">The clang that its compiler runs.</param>
/// <param name="Sysroot">The directory of the C library.</param>
internal sealed record ToolchainDirectory(string Path, string Clang, string Sysroot)
{
    /// <summary>The variable that names the directory of what this tool keeps for a user.</summary>
    public const string Variable = "RILICA_HOME";

    private const string DescriptionFile = "toolchain.json", LinkerFile = "libexec/ld.lld";

    /// <summary>What the linker of the directory is called by a build that calls it itself.</summary>
    private const string LinkerTool = $"bin/{Toolchain.Sysroot.Target}-ld";

    /// <summary>The directory of the tools, whose names no tool of the host has.</summary>
    public string Tools => System.IO.Path.Combine(Path, "bin");

    /// <summary>The name of the compiler in it.</summary>
    public const string CompilerName = $"{Toolchain.Sysroot.Target}-clang";

    /// <summary>The directory of what takes the place of the host's tools, for a build that names its compiler itself.</summary>
    public string Shims => System.IO.Path.Combine(Path, "shims");

    /// <summary>The linker as clang is told it, by whose name clang knows how to call it.</summary>
    public string Linker => System.IO.Path.Combine(Path, LinkerFile);

    /// <summary>The linker for a build, for the path of the one that clang is told.</summary>
    public static string LinkerToolOf(string linker) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(linker)) ?? "", LinkerTool);

    /// <summary>How this tool is started: by its own file, or by <c>dotnet</c> with its assembly.</summary>
    public static string[] Command { get; } =
        Environment.ProcessPath is { } program && System.IO.Path.GetFileNameWithoutExtension(program) != "dotnet"
            ? [program]
            : [Environment.ProcessPath ?? "dotnet", System.IO.Path.Combine(AppContext.BaseDirectory, "rilica.dll")];

    /// <summary>Finds a clang and makes the directory for it and a sysroot, if it is not there from an earlier time.</summary>
    /// <exception cref="ToolchainException">There is no clang, or the directory cannot be made.</exception>
    public static ToolchainDirectory Find(Sysroot sysroot, ILogger logger) =>
        Find(sysroot, Command, HomeOfUser(), ClangLocator.Candidates(Environment.GetEnvironmentVariable(ClangLocator.Variable), SearchPath), SearchPath, logger);

    /// <summary>The directories of the programs of the host.</summary>
    public static string? SearchPath => Environment.GetEnvironmentVariable("PATH");

    /// <inheritdoc cref="Find(Toolchain.Sysroot, ILogger)"/>
    /// <param name="command">How this tool is started.</param>
    /// <param name="home">The directory of what is kept for the user.</param>
    /// <param name="compilers">The compilers to look at, of which the first is taken that can be used.</param>
    /// <param name="searchPath">Where tools of LLVM are looked for that are not beside the compiler.</param>
    internal static ToolchainDirectory Find(Sysroot sysroot, string[] command, string home, IEnumerable<string> compilers, string? searchPath, ILogger logger)
    {
        var unusable = new List<string>();
        foreach (string clang in compilers)
        {
            string directory = System.IO.Path.Combine(home, "toolchains", $"{Toolchain.Sysroot.Target}-{KeyOf(sysroot, command, clang)}");
            var toolchain = new ToolchainDirectory(directory, clang, sysroot.Directory);
            if (File.Exists(System.IO.Path.Combine(directory, DescriptionFile)))
            {
                return toolchain;
            }

            string? version = ClangLocator.VersionOf(clang);
            if (!ClangLocator.IsUsable(version))
            {
                unusable.Add(version is null ? $"{clang}, which is no clang" : $"{clang} of version {version}");
                continue;
            }

            toolchain.Make(command, version, searchPath);
            logger.LogInformation("Made {Directory} for clang {Version} ({Clang})", directory, version, clang);
            return toolchain;
        }

        throw ClangLocator.NotFound(unusable);
    }

    private static string HomeOfUser()
    {
        if (Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } given)
        {
            return System.IO.Path.GetFullPath(given);
        }

        string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return data.Length > 0
            ? System.IO.Path.Combine(data, "rilica")
            : throw new ToolchainException($"there is no home directory to keep the toolchain in: name one with {Variable}");
    }

    /// <summary>The name of a directory for all that it depends on.</summary>
    private static string KeyOf(Sysroot sysroot, string[] command, string clang)
    {
        // (a link, as a compiler cache has for every compiler, is none of the file that it is to)
        var program = new FileInfo(FileSystem.RealPathOf(clang));
        string description = System.IO.Path.Combine(sysroot.Directory, "sysroot.json");
        string[] parts =
        [
            VersionOfTool,
            .. ScriptsOf("", command, clang, sysroot.Directory).SelectMany(static script => (string[])[script.Name, script.Text]),
            program.FullName, program.Length.ToString(CultureInfo.InvariantCulture), program.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
            FileSystem.RealPathOf(sysroot.Directory), File.Exists(description) ? File.ReadAllText(description) : "",
        ];
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))))[..16];
    }

    private static string VersionOfTool =>
        typeof(ToolchainDirectory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    /// <summary>The scripts of a directory, which do nothing but call this tool with what was found.</summary>
    private static IEnumerable<(string Name, string Text)> ScriptsOf(string directory, string[] command, string clang, string sysroot)
    {
        string compiler = Script(
            $"cc {CcCommand.ClangOption}{Quote(clang)} {CcCommand.SysrootOption}{Quote(sysroot)} {CcCommand.LinkerOption}{Quote(System.IO.Path.Combine(directory, LinkerFile))}");
        return
        [
            ($"bin/{CompilerName}", compiler),
            ($"bin/{Toolchain.Sysroot.Target}-cc", compiler),
            (LinkerTool, Script($"{GnuLdCommand.Name} --sysroot={Quote(sysroot)}")),
            (LinkerFile, Script(GnuLdCommand.Name)),
            ("shims/gcc", compiler),
            ("shims/cc", compiler),
            ("shims/uname", MachineName),
        ];

        // (a build that was configured with a tool that has gone since is told so, and not that there is no such file)
        string Script(string arguments) =>
            $$"""
            #!/bin/sh
            # Made by rilica: a tool of its C toolchain
            r={{Quote(command[0])}}
            f={{Quote(command[^1])}}
            [ -x "$r" ] && [ -f "$f" ] || { echo "rilica: this toolchain was made by '$f', which is gone: configure the build again with the rilica that is there now" >&2; exit 127; }
            exec "$r" {{(command.Length > 1 ? "\"$f\" " : "")}}{{arguments}} "$@"

            """;

        static string Quote(string text) => $"'{text.Replace("'", @"'\''", StringComparison.Ordinal)}'";
    }

    /// <summary>
    /// The system's <c>uname</c> with the target's processor. Makefiles choose sources and options by it: assembly for x64
    /// would not be compiled for the target. (<c>command -p</c> does not find this script again.)
    /// </summary>
    private const string MachineName =
        """
        #!/bin/sh
        # Made by rilica: says the machine of the target where the system's uname says its own
        o=$(command -p uname "$@") || exit
        printf '%s\n' "$o" | sed 's/x86_64/aarch64/g'

        """;

    private void Make(string[] command, string? version, string? searchPath)
    {
        string temporary = $"{Path}.{Guid.NewGuid():n}";
        try
        {
            foreach (var (name, text) in ScriptsOf(Path, command, Clang, Sysroot))
            {
                string file = System.IO.Path.Combine(temporary, name);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
                FileSystem.WriteScript(file, text);
            }

            AddTools(System.IO.Path.Combine(temporary, "bin"), version, searchPath);
            File.WriteAllBytes(
                System.IO.Path.Combine(temporary, DescriptionFile),
                JsonSerializer.SerializeToUtf8Bytes(new ToolchainDescription(VersionOfTool, command, Clang, version, Sysroot), ToolchainJson.Default.ToolchainDescription));

            // Several compilers may start at once, and one of them is the first
            try
            {
                Directory.Move(temporary, Path);
            }
            catch (IOException) when (File.Exists(System.IO.Path.Combine(Path, DescriptionFile)))
            {
                Directory.Delete(temporary, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolchainException($"cannot make the toolchain {Path}: {e.Message} ({Variable} names another place for it)");
        }
    }

    /// <summary>
    /// Adds links to tools of LLVM that were not installed when the directory was made. The path of the compiler stays, which
    /// a build that is configured has written down.
    /// </summary>
    /// <param name="searchPath">Where they are looked for if they are not beside the compiler.</param>
    public void AddTools(string? searchPath)
    {
        try
        {
            var description = JsonSerializer.Deserialize(File.ReadAllBytes(System.IO.Path.Combine(Path, DescriptionFile)), ToolchainJson.Default.ToolchainDescription);
            AddTools(Tools, description?.ClangVersion, searchPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // (a build does without them: the host's own tools read archives too)
        }
    }

    private void AddTools(string directory, string? version, string? searchPath)
    {
        foreach (string tool in (string[])["ar", "ranlib", "nm"])
        {
            string link = System.IO.Path.Combine(directory, $"{Toolchain.Sysroot.Target}-{tool}");
            if (!IsToProgram(link) && ClangLocator.FindTool($"llvm-{tool}", Clang, version, searchPath) is { } program)
            {
                // (there may be a link to a tool that has gone, and other commands of the build that do the same)
                string temporary = $"{link}.{Guid.NewGuid():n}";
                File.CreateSymbolicLink(temporary, program);
                File.Move(temporary, link, overwrite: true);
            }
        }

        // (File.Exists says of a link to nothing that it is there)
        static bool IsToProgram(string link) => File.Exists(link) && File.Exists(File.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName);
    }
}
