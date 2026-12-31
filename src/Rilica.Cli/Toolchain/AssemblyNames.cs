using System.Globalization;

namespace Rilica.Cli.Toolchain;

/// <summary>How the types of an assembly are called whose name is that of a file.</summary>
internal static class AssemblyNames
{
    /// <summary>
    /// The namespace of an assembly: its name, if C# can write that. Otherwise every character that a name of C# cannot have
    /// becomes a <c>_</c>, dots as well (<c>lua5.4</c> is <c>lua5_4</c>, and not a <c>4</c> in a <c>lua5</c>).
    /// </summary>
    /// <remarks>Programs of C# have the result in their source: another rule would break them.</remarks>
    public static string NamespaceOf(string assemblyName)
    {
        if (ReadNamespace(assemblyName) is { } @namespace)
        {
            return @namespace;
        }

        string name = string.Concat(WithoutFormatting(assemblyName).Select(static c => IsPartOfName(c) ? c : '_'));
        return IsName(name) ? name : "_" + name;
    }

    /// <summary>Whether a text can be the name of an assembly, which is also that of its file.</summary>
    public static bool IsNameOfFile(string text) => text.Length > 0 && text.AsSpan().IndexOfAny('/', '\\') < 0;

    /// <summary>The namespace that a text is in the source of a program of C#, or null if it is none.</summary>
    public static string? ReadNamespace(string text) => WithoutFormatting(text) is var name && name.Split('.').All(IsName) ? name : null;

    /// <summary>Whether a program of C# can have a name in its source as it is.</summary>
    public static bool IsName(string name) => name.Length > 0 && (IsLetter(name[0]) || name[0] == '_') && name.All(IsPartOfName);

    /// <remarks>
    /// C# leaves these characters (Cf, as those that join the letters of Hindi or Persian) out of a name before it looks for
    /// it: a type that has one in its name is not found, even by a source that has the same one.
    /// </remarks>
    private static string WithoutFormatting(string text) => string.Concat(text.Where(static c => char.GetUnicodeCategory(c) != UnicodeCategory.Format));

    private static bool IsLetter(char c) => char.IsLetter(c) || char.GetUnicodeCategory(c) == UnicodeCategory.LetterNumber;

    private static bool IsPartOfName(char c) => IsLetter(c) || char.GetUnicodeCategory(c) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation;
}
