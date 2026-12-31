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
        if (IsNamespace(assemblyName))
        {
            return assemblyName;
        }

        string name = string.Concat(assemblyName.Select(static c => IsPartOfName(c) ? c : '_'));
        return IsName(name) ? name : "_" + name;
    }

    /// <summary>Whether a text is one or more names of C# with dots between them.</summary>
    public static bool IsNamespace(string text) => text.Split('.').All(IsName);

    private static bool IsName(string name) => name.Length > 0 && !char.IsDigit(name[0]) && name.All(IsPartOfName);

    private static bool IsPartOfName(char c) => char.IsLetterOrDigit(c) || c == '_';
}
