namespace Rilica.Compiler;

/// <summary>A type of the host whose static methods are the functions of an import module.</summary>
/// <param name="AssemblyName">The assembly the type is in.</param>
/// <param name="TypeName">The type's full name (<c>Namespace.Type</c>).</param>
public sealed record ImportBinding(string AssemblyName, string TypeName);

public sealed class CompilerOptions
{
    /// <summary>The name of the assembly that is written.</summary>
    public string AssemblyName { get; set; } = "Rilica.Generated";

    public Version AssemblyVersion { get; set; } = new(1, 0, 0, 0);

    /// <summary>The namespace of the generated types; the assembly's name when null.</summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// Whether several threads run the program's code at once. When they do not (a kernel for one CPU, whose tasks
    /// take turns), an atomic operation is compiled as the plain one and a fence as nothing.
    /// </summary>
    public bool Atomics { get; set; }

    /// <summary>
    /// Import modules whose functions are static methods of a type of the host: a call of such an import is a call
    /// of the method named as the import. The functions of other modules are called through pointers that the host
    /// stores before it starts the program.
    /// </summary>
    public Dictionary<string, ImportBinding> ImportBindings { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a value that is used once is computed where it is used and kept on the evaluation stack. Off, every
    /// value has a local: for looking into the compiler, not for use.
    /// </summary>
    public bool KeepValuesOnStack { get; set; } = true;

    /// <summary>Whether values whose lifetimes do not overlap share a local. Off, every value has its own.</summary>
    public bool ShareLocals { get; set; } = true;

    /// <summary>The number of functions a generated class holds.</summary>
    public int FunctionsPerClass { get; set; } = 2048;

    /// <summary>The name and version of the assembly that has the runtime (<c>Rilica.Runtime</c>).</summary>
    public string RuntimeAssemblyName { get; set; } = "Rilica.Runtime";

    public Version RuntimeAssemblyVersion { get; set; } = new(0, 1, 0, 0);
}
