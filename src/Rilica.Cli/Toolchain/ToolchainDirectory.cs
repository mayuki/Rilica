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

    private const string DescriptionFile = "toolchain.json", LinkerFile = "libexec/ld.lld", MissingCxxHeaders = "libexec/no-c++";
    private const string MacOS = "macos";
    private const string CMakeToolchain = "share/cmake/rilica.cmake", MesonCrossFile = "share/meson/cross/rilica";

    /// <summary>What the linker of the directory is called by a build that calls it itself.</summary>
    private const string LinkerTool = $"bin/{Toolchain.Sysroot.Target}-ld";

    /// <summary>
    /// The directory of the tools, whose names no tool of the host has. The exception is <c>strip</c>, which gives the files of the host
    /// to the host's: builds call it without a variable, and the host's fails for what this toolchain makes.
    /// </summary>
    public string Tools => System.IO.Path.Combine(Path, "bin");

    /// <summary>The name of the compiler in it.</summary>
    public const string CompilerName = $"{Toolchain.Sysroot.Target}-clang", CxxCompilerName = $"{Toolchain.Sysroot.Target}-clang++";

    /// <summary>The name of the strip in it, which knows that an assembly has nothing to strip.</summary>
    public const string StripName = $"{Toolchain.Sysroot.Target}-strip";

    /// <summary>The directory of what takes the place of the host's tools, for a build that names its compiler itself.</summary>
    public string Shims => System.IO.Path.Combine(Path, "shims");

    /// <summary>
    /// The directory of the tools that a build cannot have macOS's own of, or null on other systems. Its <c>ar</c> leaves every object out
    /// that is not for macOS, with no more than a warning, and by its <c>uname</c> a build would be for macOS.
    /// </summary>
    public string? ToolsOnMacOS => OperatingSystem.IsMacOS() ? System.IO.Path.Combine(Path, MacOS) : null;

    /// <summary>What CMake reads to know the target (<c>CMAKE_TOOLCHAIN_FILE</c>).</summary>
    public string CMakeFile => System.IO.Path.Combine(Path, CMakeToolchain);

    /// <summary>A directory of data as <c>XDG_DATA_DIRS</c> has them, where Meson finds the target by the name <c>rilica</c>.</summary>
    public string Data => System.IO.Path.Combine(Path, "share");

    /// <summary>The linker as clang is told it, by whose name clang knows how to call it.</summary>
    public string Linker => System.IO.Path.Combine(Path, LinkerFile);

    /// <summary>The linker for a build, for the path of the one that clang is told.</summary>
    public static string LinkerToolOf(string linker) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(linker)) ?? "", LinkerTool);

    /// <summary>Headers with the names of those of C++, which say that they are not there, for the path of the linker that clang is told.</summary>
    public static string MissingCxxHeadersOf(string linker) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(linker) ?? "", System.IO.Path.GetFileName(MissingCxxHeaders));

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

    /// <summary>The directories of a search path that are of no toolchain.</summary>
    public static string? WithoutToolchains(string? searchPath)
    {
        string[] directories = [.. searchPath?.Split(System.IO.Path.PathSeparator).Where(static directory => !File.Exists(System.IO.Path.Combine(directory, "..", DescriptionFile))) ?? []];
        return directories is [] ? null : string.Join(System.IO.Path.PathSeparator, directories); // (an empty path names the current directory)
    }

    /// <summary>Whether a build that was given this file, or this name of a compiler, was given one of a toolchain.</summary>
    public static bool IsOfOne(string file)
    {
        if (file is CompilerName or CxxCompilerName)
        {
            return true;
        }

        for (string? directory = System.IO.Path.GetDirectoryName(file); !string.IsNullOrEmpty(directory); directory = System.IO.Path.GetDirectoryName(directory))
        {
            if (File.Exists(System.IO.Path.Combine(directory, DescriptionFile)))
            {
                return true;
            }
        }

        return false;
    }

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
                unusable.Add(ClangLocator.NameOfUnusable(clang, version));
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
        if (OperatingSystem.IsMacOS() && data.Length > 0)
        {
            // That is "Library/Application Support", and Makefiles do not expect a space in the path of a compiler. So it is the one of Linux
            data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is ['/', ..] directory
                ? directory
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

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
            .. ScriptsOf("", command, clang, sysroot.Directory).Concat(FilesOf("", sysroot.Directory)).SelectMany(static file => (string[])[file.Name, file.Text]),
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
        string options = $"{CcCommand.ClangOption}{Quote(clang)} {CcCommand.SysrootOption}{Quote(sysroot)} {CcCommand.LinkerOption}{Quote(System.IO.Path.Combine(directory, LinkerFile))}";
        string compiler = Script($"{CcCommand.Name} {options}"), cxxCompiler = Script($"{CcCommand.CxxName} {options}");
        string linker = $"{GnuLdCommand.Name} {CcCommand.ClangOption}{Quote(clang)}"; // (which reads the headers of a library)
        return
        [
            ($"bin/{CompilerName}", compiler),
            ($"bin/{Toolchain.Sysroot.Target}-cc", compiler),
            ($"bin/{CxxCompilerName}", cxxCompiler),
            ($"bin/{Toolchain.Sysroot.Target}-c++", cxxCompiler),
            ($"bin/{StripName}", Script(StripCommand.Name)),
            ($"bin/{StripCommand.Name}", Script(StripCommand.Name)),
            (LinkerTool, Script($"{linker} --sysroot={Quote(sysroot)}")),
            (LinkerFile, Script(linker)),
            ("shims/gcc", compiler),
            ("shims/cc", compiler),
            ("shims/g++", cxxCompiler),
            ("shims/c++", cxxCompiler),
            ("shims/uname", MachineName),
            .. OperatingSystem.IsMacOS() ? [($"{MacOS}/uname", MachineName)] : ((string, string)[])[],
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

    /// <summary>The files that are read, and not run.</summary>
    private static IEnumerable<(string Name, string Text)> FilesOf(string directory, string sysroot)
    {
        string tools = System.IO.Path.Combine(directory, "bin");
        return [(CMakeToolchain, CMakeToolchainFor(tools, sysroot)), (MesonCrossFile, MesonCrossFileFor(tools, sysroot)), .. HeadersThatAreMissing];
    }

    /// <summary>
    /// Without it, CMake takes the processor of this machine for the target's, and finds the headers and the libraries of this
    /// machine. The programs do run here, by their scripts, which CMake only believes of a target of another processor if
    /// something is said to run them.
    /// </summary>
    private static string CMakeToolchainFor(string tools, string sysroot) =>
        $"""
        # Made by rilica: its C toolchain for CMake
        set(CMAKE_SYSTEM_NAME Linux)
        set(CMAKE_SYSTEM_PROCESSOR aarch64)
        if(NOT DEFINED CMAKE_C_COMPILER)
          set(CMAKE_C_COMPILER [==[{System.IO.Path.Combine(tools, CompilerName)}]==])
        endif()
        if(NOT DEFINED CMAKE_CXX_COMPILER)
          set(CMAKE_CXX_COMPILER [==[{System.IO.Path.Combine(tools, CxxCompilerName)}]==])
        endif()
        set(CMAKE_STRIP [==[{System.IO.Path.Combine(tools, StripName)}]==])
        set(CMAKE_CROSSCOMPILING_EMULATOR /usr/bin/env)
        list(APPEND CMAKE_SYSTEM_PREFIX_PATH [==[{sysroot}]==])
        list(APPEND CMAKE_SYSTEM_IGNORE_PREFIX_PATH / /usr /usr/local{(OperatingSystem.IsMacOS() ? " /opt/homebrew /opt/local" : "")})

        """;

    /// <remarks>Meson takes no compiler of the environment for a target of its own, and finds the archiver itself.</remarks>
    private static string MesonCrossFileFor(string tools, string sysroot)
    {
        return $"""
            # Made by rilica: its C toolchain for Meson (meson setup --cross-file rilica)
            [binaries]
            c = {Text(System.IO.Path.Combine(tools, CompilerName))}
            cpp = {Text(System.IO.Path.Combine(tools, CxxCompilerName))}
            strip = {Text(System.IO.Path.Combine(tools, StripName))}
            pkg-config = 'pkg-config'

            [properties]
            needs_exe_wrapper = false
            pkg_config_libdir = {Text(System.IO.Path.Combine(sysroot, "lib", "pkgconfig"))}

            [host_machine]
            system = 'linux'
            cpu_family = 'aarch64'
            cpu = 'aarch64'
            endian = 'little'

            """;

        static string Text(string value) => $"'{value.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("'", @"\'", StringComparison.Ordinal)}'";
    }

    /// <summary>
    /// A header for each of C++'s own (those that it has of C are there). Where it is included, clang stops, and prints what
    /// it says. <c>version</c> is none: a header is asked whether it is there before a file is included for what it tells.
    /// </summary>
    private static IEnumerable<(string Name, string Text)> HeadersThatAreMissing =>
        """
        algorithm any array atomic barrier bit bitset cassert ccomplex cctype cerrno cfenv cfloat charconv chrono cinttypes ciso646 climits clocale cmath
        codecvt compare complex concepts condition_variable coroutine csetjmp csignal cstdalign cstdarg cstdbool cstddef cstdint cstdio cstdlib cstring
        ctgmath ctime cuchar cwchar cwctype deque exception execution expected filesystem flat_map flat_set format forward_list fstream functional future
        generator initializer_list iomanip ios iosfwd iostream istream iterator latch limits list locale map mdspan memory memory_resource mutex new
        numbers numeric optional ostream print queue random ranges ratio regex scoped_allocator semaphore set shared_mutex source_location span
        spanstream sstream stack stacktrace stdexcept stdfloat stop_token streambuf string string_view strstream syncstream system_error thread tuple
        type_traits typeindex typeinfo unordered_map unordered_set utility valarray variant vector
        """.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(static name => ($"{MissingCxxHeaders}/{name}", MissingCxxHeader));

    /// <summary>(An error alone does not stop clang, which would go on with all that the program has of the header.)</summary>
    private const string MissingCxxHeader =
        """
        #error "rilica: the sysroot has no standard library of C++, which eng/libcxx/build.sh adds. To compile C++ for this machine instead, name its compiler: CXX=/usr/bin/g++"
        #include <the standard library of C++>

        """;

    /// <summary>
    /// The system's <c>uname</c> with the target's processor, and on macOS with its system. Makefiles choose sources and options by
    /// it: assembly for x64 would not be compiled for the target. (<c>command -p</c> does not find this script again.)
    /// </summary>
    private static string MachineName =>
        $"""
        #!/bin/sh
        # Made by rilica: says the machine of the target where the system's uname says its own
        o=$(command -p uname "$@") || exit
        printf '%s\n' "$o" | sed '{(OperatingSystem.IsMacOS() ? "s/Darwin/Linux/g; s/arm64/aarch64/g; s/^arm$/aarch64/; s/ arm$/ aarch64/; s/^i386$/aarch64/; s/ i386$/ aarch64/; " : "")}s/x86_64/aarch64/g'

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

            foreach (var (name, text) in FilesOf(Path, Sysroot))
            {
                string file = System.IO.Path.Combine(temporary, name);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }

            AddTools(temporary, version, searchPath);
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
            AddTools(Path, description?.ClangVersion, searchPath);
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
            string[] links = [$"bin/{Toolchain.Sysroot.Target}-{tool}", .. OperatingSystem.IsMacOS() ? [$"{MacOS}/{tool}"] : (string[])[]];
            string[] missing = [.. links.Select(link => System.IO.Path.Combine(directory, link)).Where(static link => !IsToProgram(link))];
            if (missing is not [] && ClangLocator.FindTool($"llvm-{tool}", Clang, version, searchPath) is { } program)
            {
                foreach (string link in missing)
                {
                    // (there may be a link to a tool that has gone, and other commands of the build that do the same)
                    string temporary = $"{link}.{Guid.NewGuid():n}";
                    File.CreateSymbolicLink(temporary, program);
                    File.Move(temporary, link, overwrite: true);
                }
            }
        }
    }

    /// <summary>Whether a link is to a file that is there. (<c>File.Exists</c> says of a link to nothing that it is)</summary>
    public static bool IsToProgram(string link) => File.Exists(link) && File.Exists(File.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName);
}
