using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>What <c>eng/musl/build.sh</c> says of the sysroot that it built (<c>sysroot.json</c>).</summary>
/// <param name="Format">The version of the form of the file.</param>
/// <param name="Interface">
/// The version of what the C library and Rilica agree on (<c>eng/musl/INTERFACE</c>): Rilica.LinuxSyscalls, and the names that the compiler
/// gives a meaning to.
/// </param>
/// <param name="Libc">The C library, for whoever reads it.</param>
/// <param name="Clang">The version of the clang that compiled the library.</param>
/// <param name="Sources">The SHA-256 of what it was built from, which the tests compare with the files of the repository.</param>
internal sealed record SysrootDescription(int Format, string? Target, int? Interface, string? Libc, string? Clang, string? Sources);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SysrootDescription))]
internal sealed partial class SysrootJson : JsonSerializerContext;

/// <summary>The C library that programs and libraries are linked with, and its headers.</summary>
/// <param name="Directory">Its directory, as an absolute path.</param>
/// <param name="Description">What it says of itself, or null for one that was built before it did.</param>
internal sealed record Sysroot(string Directory, SysrootDescription? Description)
{
    public const string Target = "aarch64-unknown-linux-musl";

    /// <summary>The variable that names a sysroot to use in place of the one that comes with the tool.</summary>
    public const string Variable = "RILICA_MUSL_SYSROOT";

    /// <summary>The file beside a tool of a build of the repository that says where <c>eng/musl/build.sh</c> writes to.</summary>
    /// <remarks>
    /// Not a copy of the sysroot, which would be an old one as soon as the script is run again.
    /// </remarks>
    public const string LocationFile = "sysroot.location";

    private const int Format = 1;
    private const string BuildScript = "eng/musl/build.sh";

    /// <summary>The version of the interface that this tool was built with.</summary>
    public static int Interface { get; } = int.Parse(
        typeof(Sysroot).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static attribute => attribute.Key == "MuslInterface").Value!,
        System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The path of a file of the library (<c>libc.a</c>, <c>crt1.o</c>).</summary>
    public string PathOf(string name) => Path.Combine(Directory, "lib", name);

    /// <summary>Finds the sysroot: the one that is given, that of the environment, or the one that comes with the tool.</summary>
    /// <param name="given">The directory that the command line names, or null.</param>
    /// <param name="logger">Is told which one it is.</param>
    /// <exception cref="ToolchainException">There is none, or it is not for this tool.</exception>
    public static Sysroot Find(string? given, ILogger logger) =>
        Find(given, Environment.GetEnvironmentVariable(Variable), AppContext.BaseDirectory, logger);

    /// <inheritdoc cref="Find(string?, ILogger)"/>
    /// <param name="fromEnvironment">The value of <see cref="Variable"/>, or null.</param>
    /// <param name="toolDirectory">The directory of the tool.</param>
    internal static Sysroot Find(string? given, string? fromEnvironment, string toolDirectory, ILogger logger)
    {
        // Who names one means that one, and is not given another
        foreach (var (directory, source) in new[] { (given, "--sysroot"), (fromEnvironment, Variable) })
        {
            if (!string.IsNullOrEmpty(directory))
            {
                return IsSysroot(directory)
                    ? Read(directory, source, logger)
                    : throw new ToolchainException($"{source} names {directory}, which has no lib/libc.a: a sysroot that {BuildScript} built is expected");
            }
        }

        string bundled = Path.Combine(toolDirectory, "sysroot", "aarch64-linux-musl");
        if (IsSysroot(bundled))
        {
            return Read(bundled, "it comes with rilica", logger);
        }

        string location = Path.Combine(toolDirectory, LocationFile);
        if (!File.Exists(location))
        {
            throw new ToolchainException($"there is no C library: {bundled} does not exist. Name a sysroot with --sysroot or {Variable}");
        }

        string built = File.ReadAllText(location).Trim();
        return IsSysroot(built)
            ? Read(built, $"{BuildScript} built it", logger)
            : throw new ToolchainException($"there is no C library in {built}: {BuildScript} builds it");
    }

    private static bool IsSysroot(string directory) => File.Exists(Path.Combine(directory, "lib", "libc.a"));

    private static Sysroot Read(string directory, string source, ILogger logger)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        logger.LogInformation("The sysroot is {Directory} ({Source})", directory, source);

        string path = Path.Combine(directory, "sysroot.json");
        if (!File.Exists(path))
        {
            logger.LogWarning("{Directory} does not say what it was built from, and may be too old for this rilica: run {Script} again", directory, BuildScript);
            return new Sysroot(directory, null);
        }

        SysrootDescription? description;
        try
        {
            description = JsonSerializer.Deserialize(File.ReadAllBytes(path), SysrootJson.Default.SysrootDescription);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new ToolchainException($"{path} cannot be read: {e.Message}");
        }

        // (an unknown form may mean anything by the rest)
        const string rebuild = $"run {BuildScript} of the version that this rilica is of";
        string? problem =
            description is not { Format: Format } ? $"has a sysroot.json of a form that this rilica does not know: {rebuild}" :
            description.Target != Target ? $"is for {description.Target}, and not for {Target}" :
            description.Interface != Interface ? $"has version {description.Interface} of the interface between the C library and rilica, and not version {Interface}: {rebuild}" :
            MajorOf(description.Clang) is not { } clang ? $"does not say which clang compiled it: {rebuild}" :
            clang > ModuleLoader.LlvmMajorVersion ? $"was compiled by clang {description.Clang}, whose bitcode is too new for this rilica (LLVM {ModuleLoader.LlvmMajorVersion}): build it with an older clang (RILICA_CLANG)" :
            null;
        return problem is null ? new Sysroot(directory, description) : throw new ToolchainException($"the sysroot {directory} {problem}");
    }

    private static int? MajorOf(string? version) => int.TryParse(version?.Split('.')[0], out int major) ? major : null;
}
