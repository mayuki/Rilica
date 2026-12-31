using System.Text.Json;
using Rilica.Compiler;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// What <c>rilica.json</c> says of one output of a build: what a Makefile that knows nothing of .NET has no place for.
/// </summary>
internal sealed class TargetSettings
{
    /// <summary>The variable that names the file of the settings.</summary>
    public const string Variable = "RILICA_SETTINGS";

    /// <summary>The name of the file where no variable names one.</summary>
    public const string FileName = "rilica.json";

    /// <summary>The path of the file that says it.</summary>
    public required string File { get; init; }

    /// <summary>Whether the file names the output. Otherwise this is what it says of all.</summary>
    public bool IsTarget { get; private set; }

    public string? AssemblyName { get; private set; }
    public string? Namespace { get; private set; }

    /// <summary>The functions that a library makes public, or none if the file does not say.</summary>
    public IReadOnlyList<string> Exports { get; private set; } = [];

    /// <summary>The headers from which the public functions of a library have types of C, and what clang is given to read them.</summary>
    public IReadOnlyList<string> Headers { get; private set; } = [];
    public IReadOnlyList<string> HeaderFlags { get; private set; } = [];

    /// <summary>The path of a description of such types, from the directory of the file as the headers are.</summary>
    public string? Types { get; private set; }

    /// <summary>The functions that have no types of C.</summary>
    public IReadOnlyList<string> Untyped { get; private set; } = [];

    /// <summary>The items that are there and are of a library alone.</summary>
    public IReadOnlyList<string> ItemsOfLibrary => _itemsOfLibrary;
    private readonly List<string> _itemsOfLibrary = [];
    public bool? LinkTimeOptimization { get; private set; }
    public DebugInformation? Debug { get; private set; }

    /// <summary>The path where a copy of the assembly is to be.</summary>
    public string? CopyTo { get; private set; }

    /// <summary>The settings of an output of a link, or null if there is no file of them.</summary>
    /// <param name="output">The path that the command line has after <c>-o</c>.</param>
    /// <exception cref="ToolchainException">The file is not there, or has what is no setting.</exception>
    public static TargetSettings? Find(string output) =>
        Find(output, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable(Variable));

    /// <param name="directory">Where the link runs.</param>
    /// <param name="given">The path of the file, or null or nothing to look for one in the directory and in those above it.</param>
    internal static TargetSettings? Find(string output, string directory, string? given)
    {
        string? file = given is { Length: > 0 } ? Path.GetFullPath(given, directory) : NearestTo(directory);
        if (file is null)
        {
            return null;
        }

        if (!System.IO.File.Exists(file))
        {
            throw new ToolchainException($"{Variable} names {file}, which is not there");
        }

        // The whole file is read for every output: what is wrong in it is told by the first link, and not by the one it is about
        try
        {
            using var stream = System.IO.File.OpenRead(file);
            using var document = JsonDocument.Parse(
                stream, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false });
            return Read(document.RootElement, file, FileSystem.PathWithoutLinks(Path.GetFullPath(output, directory)));
        }
        catch (Exception e) when (e is JsonException or FormatException or
            InvalidOperationException or // (text that ends in half a character)
            ArgumentException) // (a path with a zero in it)
        {
            throw new ToolchainException($"{file}: {e.Message}");
        }
    }

    private static string? NearestTo(string directory)
    {
        for (string? at = Path.GetFullPath(directory); at is not null; at = Path.GetDirectoryName(at))
        {
            if (Path.Combine(at, FileName) is var file && System.IO.File.Exists(file))
            {
                return file;
            }
        }

        return null;
    }

    private static TargetSettings Read(JsonElement root, string file, string output)
    {
        var (defaults, target) = (new TargetSettings { File = file }, (TargetSettings?)null);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in ItemsOf(root, ""))
        {
            switch (part.Name)
            {
                case "defaults":
                    defaults.ReadItems(part.Value, "defaults: ", ofAll: true);
                    break;
                case "targets":
                    foreach (var item in ItemsOf(part.Value, "targets: "))
                    {
                        if (item.Name.Contains('\0'))
                        {
                            throw new FormatException("targets: the path of a target has the character \\u0000");
                        }

                        var settings = new TargetSettings { File = file, IsTarget = true };
                        settings.ReadItems(item.Value, $"targets: {item.Name}: ", ofAll: false);
                        string path = FileSystem.PathWithoutLinks(Path.GetFullPath(item.Name, Path.GetDirectoryName(file)!));
                        if (!names.TryAdd(path, item.Name))
                        {
                            throw new FormatException($"targets: {names[path]} and {item.Name} are the same file");
                        }

                        if (settings.CopyTo is { } copy && !copies.TryAdd(FileSystem.PathWithoutLinks(copy), item.Name))
                        {
                            throw new FormatException($"targets: {copies[FileSystem.PathWithoutLinks(copy)]} and {item.Name} have the same copyTo");
                        }

                        target = path == output ? settings : target;
                    }

                    break;
                default:
                    throw new FormatException($"unknown item '{part.Name}'");
            }
        }

        if (target is null)
        {
            return defaults;
        }

        target.Namespace ??= defaults.Namespace;
        target.LinkTimeOptimization ??= defaults.LinkTimeOptimization;
        target.Debug ??= defaults.Debug;
        return target;
    }

    private static JsonElement.ObjectEnumerator ItemsOf(JsonElement value, string where) =>
        value.ValueKind == JsonValueKind.Object ? value.EnumerateObject() : throw new FormatException($"{where}has to be an object");

    /// <param name="ofAll">Whether the items are the defaults. What only one output can have is an error there.</param>
    private void ReadItems(JsonElement items, string where, bool ofAll)
    {
        foreach (var item in ItemsOf(items, where))
        {
            var value = item.Value;
            switch (item.Name)
            {
                case "assemblyName" or "exports" or "headers" or "headerFlags" or "types" or "untyped" or "copyTo" when ofAll:
                    throw new FormatException($"{where}{item.Name} is of one target, and not of all");
                case "assemblyName":
                    AssemblyName = AssemblyNames.IsNameOfFile(Text()) ? Text() : throw Error($"a name, not '{Text()}'");
                    break;
                case "namespace":
                    Namespace = AssemblyNames.ReadNamespace(Text()) ?? throw Error($"names of C# with dots between them, not '{Text()}'");
                    break;
                case "exports":
                    Exports = AsList() ?? throw Error("a list of the names of functions");
                    break;
                case "headers":
                    Headers = AsList() ?? throw Error("a list of the paths of headers");
                    break;
                case "headerFlags":
                    HeaderFlags = AsList() ?? throw Error("a list of options for clang");
                    break;
                case "types":
                    Types = Text() is { Length: > 0 } types ? types : throw Error("the path of a type description");
                    break;
                case "untyped":
                    Untyped = AsList() ?? throw Error("a list of the names of functions or variables");
                    break;
                case "lto":
                    LinkTimeOptimization = AsBoolean() ?? throw Error("true or false");
                    break;
                case "debug":
                    Debug = AsBoolean() switch
                    {
                        true => DebugInformation.Embedded,
                        false => DebugInformation.None,
                        null when value.ValueKind == JsonValueKind.String && CompileCommand.TryParseDebug(Text(), out var debug) => debug,
                        null => throw Error("portable, embedded, none, true or false"),
                    };
                    break;
                case "copyTo":
                    CopyTo = Path.GetExtension(Text()) == ".dll"
                        ? Path.GetFullPath(Text(), Path.GetDirectoryName(File)!)
                        : throw Error($"the path of a .dll, not '{Text()}'");
                    break;
                default:
                    throw new FormatException($"{where}unknown item '{item.Name}'");
            }

            if (item.Name is "assemblyName" or "exports" or "headers" or "headerFlags" or "types" or "untyped")
            {
                _itemsOfLibrary.Add(item.Name);
            }

            string Text() => value.ValueKind == JsonValueKind.String ? Checked(value.GetString()!) : throw Error("a string");
            string[]? AsList() =>
                value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 &&
                value.EnumerateArray().All(static text => text.ValueKind == JsonValueKind.String && text.GetString()!.Length > 0)
                    ? [.. value.EnumerateArray().Select(text => Checked(text.GetString()!))]
                    : null;

            // (it ends a path and a word of a command line)
            string Checked(string text) => text.Contains('\0') ? throw Error("without the character \\u0000") : text;
            bool? AsBoolean() => value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
            FormatException Error(string expected) => new($"{where}{item.Name} has to be {expected}");
        }

        string? contradiction =
            Headers.Count > 0 && Types is not null ? "types names the types that are made of headers, and headers the headers: only one of them can be" :
            Headers.Count == 0 && HeaderFlags.Count > 0 ? "headerFlags is for headers" :
            Headers.Count == 0 && Types is null && Untyped.Count > 0 ? "untyped is for headers or types: without them, every function has the types of the program" :
            null;
        if (contradiction is not null)
        {
            throw new FormatException($"{where}{contradiction}");
        }
    }
}
