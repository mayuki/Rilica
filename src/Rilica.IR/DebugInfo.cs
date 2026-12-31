namespace Rilica.IR;

/// <summary>A file of source that debug information names (LLVM's <c>DIFile</c>).</summary>
public sealed class SourceFile
{
    private string? _path;

    /// <summary>The file's name as the compiler was given it: absolute, or relative to <see cref="Directory"/>.</summary>
    public required string Name { get; init; }

    /// <summary>The directory the compiler ran in, or an empty string.</summary>
    public string Directory { get; init; } = "";

    /// <summary>
    /// The file's path: the name in the directory, with <c>.</c> and <c>..</c> taken out. A build outside its sources
    /// names a file as <c>../linux/kernel/fork.c</c> in the build's directory.
    /// </summary>
    public string Path => _path ??= Combine(Directory, Name);

    public override string ToString() => Path;

    private static string Combine(string directory, string name)
    {
        // By the text alone: the path is one of the machine the program was compiled on, which need not be this one
        bool backslashes = !directory.Contains('/') && !name.Contains('/') && (directory.Contains('\\') || name.Contains('\\'));
        char separator = backslashes ? '\\' : '/';
        string path = directory.Length == 0 || IsRooted(name) ? name : $"{directory.TrimEnd('/', '\\')}{separator}{name}";
        if (!path.Contains("./", StringComparison.Ordinal) && !path.Contains(".\\", StringComparison.Ordinal))
        {
            return path;
        }

        var kept = new List<string>();
        foreach (string part in path.Split('/', '\\'))
        {
            if (part == "." || (part.Length == 0 && kept.Count > 0))
            {
                continue;
            }

            if (part == ".." && kept.Count > 0 && kept[^1] is not ("" or "..") && !IsDrive(kept[^1]))
            {
                kept.RemoveAt(kept.Count - 1);
                continue;
            }

            kept.Add(part);
        }

        string result = string.Join(separator, kept);
        return result.Length == 0 && path.Length > 0 ? separator.ToString() : result;
    }

    private static bool IsRooted(string name) =>
        name.Length > 0 && (name[0] is '/' or '\\' || (name.Length > 1 && IsDrive(name[..2])));

    private static bool IsDrive(string part) => part.Length == 2 && part[1] == ':' && char.IsAsciiLetter(part[0]);
}

/// <summary>
/// Where in the source an instruction is from (LLVM's <c>DILocation</c>). The code of a function that the C
/// compiler put into another has two places: where it was written, and through <see cref="InlinedAt"/> where it
/// was put, which is in the function the instruction is in.
/// </summary>
public sealed class DebugLocation
{
    /// <summary>The file of the scope the location is in, or null when the scope names none.</summary>
    public SourceFile? File { get; init; }

    /// <summary>The line, from 1; 0 for code that is of no line of its own.</summary>
    public required int Line { get; init; }

    /// <summary>The column, from 1, or 0 when it is not known.</summary>
    public int Column { get; init; }

    /// <summary>
    /// For code of a function that was put into another: the call it stands in place of. Null for code that was
    /// written in the function it is in.
    /// </summary>
    public DebugLocation? InlinedAt { get; init; }

    /// <summary>The place in the function that the instruction is in: this one, or that of the outermost call that brought the code there.</summary>
    public DebugLocation Outermost
    {
        get
        {
            var location = this;
            while (location.InlinedAt is { } caller)
            {
                location = caller;
            }

            return location;
        }
    }

    public override string ToString() => InlinedAt is null ? $"{File}:{Line}:{Column}" : $"{File}:{Line}:{Column} (in {InlinedAt})";
}

/// <summary>The layout that the C compiler gave a structure or a union, as debug information has it.</summary>
/// <param name="Name">The name after <c>struct</c> or <c>union</c>, or that of a typedef.</param>
/// <param name="IsTypedef">Whether the name is that of a typedef. A type that has both kinds of name is there once with each.</param>
/// <param name="Size">The bytes that a value has.</param>
/// <param name="Members">
/// The members without the bit-fields, in the order of the source. The place of a member without a name is taken by its own members.
/// </param>
/// <param name="Place">The file and the line of the declaration, or null if nothing says them.</param>
public sealed record RecordLayout(string Name, bool IsTypedef, bool IsUnion, long Size, IReadOnlyList<RecordMember> Members, string? Place);

/// <param name="Offset">Where the member is in the type, in bytes.</param>
/// <param name="Size">How many bytes it has.</param>
public readonly record struct RecordMember(string Name, long Offset, long Size);
