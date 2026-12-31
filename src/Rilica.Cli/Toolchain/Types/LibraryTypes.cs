using Microsoft.Extensions.Logging;
using Rilica.Compiler;
using Rilica.Compiler.Types;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>
/// From where the functions of a library get types of C: from headers, which are read for it, or from a description that somebody has
/// made of them.
/// </summary>
internal sealed record LibraryTypes
{
    /// <summary>The headers, or none if there is a <see cref="File"/>.</summary>
    public IReadOnlyList<string> Headers { get; init; } = [];

    /// <summary>What clang is given to read them.</summary>
    public IReadOnlyList<string> HeaderFlags { get; init; } = [];

    /// <summary>The path of the description, or null.</summary>
    public string? File { get; init; }

    /// <summary>The directory from which the paths are, also those within the flags.</summary>
    public required string Directory { get; init; }

    /// <summary>How the user says the same, for messages.</summary>
    public required WaysToSay Ways { get; init; }

    /// <summary>How a command is told what a message advises.</summary>
    /// <param name="Flags">What gives an option to the clang that reads the headers.</param>
    /// <param name="Untyped">What leaves a function without types of C, and a structure without fields.</param>
    /// <param name="Namespace">What gives the types a namespace.</param>
    /// <param name="Types">What names the description.</param>
    public sealed record WaysToSay(string Flags, string Untyped, string Namespace, string Types);

    /// <summary>The full path of <see cref="File"/>.</summary>
    public string? FullPath => File is null ? null : Path.GetFullPath(File, Directory);

    /// <summary>What there is to do if the program is not what the types say, or null.</summary>
    public string? AdviceFor(TypesError error)
    {
        string? flags = Headers.Count > 0 ? $"{Ways.Flags} gives clang an option to read the headers with" : null;
        string? untyped = error == TypesError.Disagreement ? $"{Ways.Untyped} leaves out the types of a function or a variable, or the fields of a structure" : null;
        return flags is null ? untyped : untyped is null ? flags : $"{flags}, and {untyped}";
    }

    /// <summary>Reads the headers or the description.</summary>
    /// <param name="clang">The clang to read headers with, or null for the one that every command finds.</param>
    /// <param name="clangGivenBy">What <paramref name="clang"/> is the value of, for a message.</param>
    /// <param name="sysroot">The directory of the C library.</param>
    /// <exception cref="ToolchainException">There is no such file, or no clang, or it does not take the headers.</exception>
    /// <exception cref="CompileException">The file is no description.</exception>
    public TypeDescription Read(string? clang, string clangGivenBy, string sysroot, ILogger logger)
    {
        if (File is not null)
        {
            return ReadFile();
        }

        var compiler = ClangLocator.Find(clang, clangGivenBy);
        return HeaderReader.Read(
            new HeaderRequest
            {
                Headers = Headers,
                Flags = HeaderFlags,
                WayOfFlags = Ways.Flags,
                Directory = Directory,
                Clang = compiler.Path,
                ClangVersion = compiler.Version,
                Sysroot = sysroot,
            },
            logger);
    }

    /// <summary>Reads the <see cref="File"/>.</summary>
    /// <exception cref="ToolchainException">There is no such file.</exception>
    /// <exception cref="CompileException">The file is no description.</exception>
    public TypeDescription ReadFile() =>
        System.IO.File.Exists(FullPath)
            ? TypeDescription.Read(System.IO.File.ReadAllBytes(FullPath), Path.GetFileName(FullPath))
            : throw new ToolchainException($"there is no file {File}, which {Ways.Types} names");

    /// <summary>
    /// What is in the way of a program that imports the namespace of a library, or null: a type of the first name of the namespace. C#
    /// takes that name for the namespace.
    /// </summary>
    public string? ProblemOfNamespace(TypeDescription description, string @namespace)
    {
        string first = @namespace.Split('.')[0];
        return description.Types.ContainsKey(first)
            ? $"C# takes {first} for the namespace, also after `using {@namespace};`, and the type has to be written {@namespace}.{first}: {Ways.Namespace} gives the types another namespace"
            : null;
    }
}
