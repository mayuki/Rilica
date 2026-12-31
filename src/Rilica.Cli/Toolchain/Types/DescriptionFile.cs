using System.Text.Json;
using Rilica.Compiler.Types;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>
/// The file beside a library's assembly that says which types were made of its headers (<c>NAME.types.json</c>), for people to read and
/// for <c>rilica compile --types</c>.
/// </summary>
/// <remarks>
/// It is written again with every link, and removed by one without headers: it would not be of the assembly any more. The name is also the
/// one that somebody would give a description of one's own, so the file says that a link has made it, and no other is touched.
/// </remarks>
internal static class DescriptionFile
{
    /// <summary>The path of the file of a library.</summary>
    /// <param name="besideAssembly">The path of the assembly.</param>
    /// <param name="library">The name of the assembly.</param>
    public static string PathOf(string besideAssembly, string library) => Path.Combine(Path.GetDirectoryName(besideAssembly) ?? "", $"{library}.types.json");

    /// <summary>Fails if the file is there and no link of the library has written it.</summary>
    /// <exception cref="ToolchainException">It is.</exception>
    public static void CheckRoom(string path, string library)
    {
        if (Directory.Exists(path))
        {
            throw new ToolchainException($"cannot write the types of the headers to {path}: Is a directory");
        }

        if (File.Exists(path) && !IsWritten(path, library))
        {
            throw new ToolchainException($"{path} already exists and was not made by this link, which writes the types of the headers there: remove it, or give it another name");
        }
    }

    public static void Write(string path, string library, TypeDescription description)
    {
        // (it may be a link to another file)
        File.Delete(path);
        File.WriteAllBytes(path, (description with { Source = description.Source! with { Library = library } }).ToJson());
    }

    /// <summary>Removes the file if an earlier link of the library has written it.</summary>
    /// <param name="given">The path of the description that this link is given, which stays, or null.</param>
    public static void Remove(string path, string library, string? given)
    {
        if (File.Exists(path) && (given is null || !FileSystem.AreSame(given, path)) && IsWritten(path, library))
        {
            File.Delete(path);
        }
    }

    private static bool IsWritten(string path, string library)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root &&
                root.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object &&
                source.TryGetProperty("library", out var name) && name.ValueKind == JsonValueKind.String && name.ValueEquals(library);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            // (one that cannot be read is of somebody else, and nothing to a link that writes none)
            return false;
        }
    }
}
