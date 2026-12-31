using Microsoft.Extensions.Logging;
using Rilica.Cli.Toolchain.Types;
using Rilica.Compiler.Types;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The files of a library: the assembly under the name that was asked for (<c>libfoo.so.1.2</c>), and a copy that a project of
/// .NET can refer to (<c>libfoo.dll</c>).
/// </summary>
/// <remarks>
/// Both are files, and none is a link to the other: a Makefile makes links to the file it asked for, copies it and installs it,
/// and knows nothing of the other.
/// </remarks>
internal sealed class LibraryOutput : LinkOutput
{
    public const string AdviceForName = "-Wl,--rilica-assembly-name=NAME gives the library another name";

    /// <summary>The assembly by its name, where that is not the file that was asked for.</summary>
    private readonly string? _copy;

    /// <param name="requested">The path that the command line has after <c>-o</c>.</param>
    /// <param name="name">The name of the assembly, or null for that of the file.</param>
    /// <exception cref="ToolchainException">The file is one of another assembly.</exception>
    public LibraryOutput(string requested, string? name)
        : base(requested)
    {
        string nameOfFile = NameOf(Path.GetFileName(Requested));
        if (IsAssemblyRequested && name is not null && name != nameOfFile && Requested == requested)
        {
            throw new ToolchainException($"the library cannot have the name {name}: the assembly in {requested} has the name {nameOfFile}");
        }

        Name = name ?? nameOfFile;
        _copy = IsAssemblyRequested ? null : Path.Combine(Path.GetDirectoryName(Requested) ?? "", Name + ".dll");
    }

    public override string Assembly => Requested;

    public override string Name { get; }

    public override string Symbols => Path.Combine(Path.GetDirectoryName(Requested) ?? "", Name + ".pdb");

    /// <summary>From where the functions have types of C, or null.</summary>
    public LibraryTypes? Types { get; init; }

    /// <summary>The types that were read from the headers, which are written beside the assembly.</summary>
    public TypeDescription? Description { get; set; }

    /// <summary>The path of the description of the types, whether this link writes it or was given it, or null if there are none.</summary>
    public string? PathOfTypes => WrittenTypes ?? Types?.FullPath;

    protected override string? RuntimeConfiguration => null;

    protected override string? WrittenTypes => Types is { Headers.Count: > 0 } ? PlaceOfTypes : null;

    private string PlaceOfTypes => DescriptionFile.PathOf(Requested, Name);

    protected override IEnumerable<string> Files => [Requested, .. _copy is null ? (string[])[] : [_copy], Symbols, PlaceOfTypes];

    /// <summary>Whether a program of the library's name is there, whose assembly and symbols stay.</summary>
    public bool IsBesideItsProgram => _copy is not null && EarlierAt(_copy) == Earlier.Program;

    /// <summary>The name of a file without <c>.so</c> and the version after it, or without <c>.dll</c>.</summary>
    internal static string NameOf(string file)
    {
        if (Path.GetExtension(file) == ".dll")
        {
            return Path.GetFileNameWithoutExtension(file);
        }

        for (int i = 1; (i = i < file.Length ? file.IndexOf(".so", i, StringComparison.Ordinal) : -1) > 0; i++)
        {
            if (i + 3 == file.Length || file[i + 3] == '.')
            {
                return file[..i];
            }
        }

        return file;
    }

    public override void Check(IEnumerable<string> inputs, ILogger logger)
    {
        base.Check(inputs.Concat(Types?.Headers.Select(header => Path.GetFullPath(header, Types.Directory)) ?? []), logger);
        _ = IsBesideItsProgram;
        if (PathOfTypes is { } description && Path.GetFullPath(description) == Path.GetFullPath(Requested))
        {
            throw new ToolchainException($"{Requested} would be both the assembly and the description of its types: give the output another name");
        }

        if (WrittenTypes is { } types)
        {
            DescriptionFile.CheckRoom(types, Name);
        }

        // .NET looks for the assembly that a program refers to by its name
        if (CopyTo is not null && Path.GetFileNameWithoutExtension(CopyTo) != Name)
        {
            throw new ToolchainException($"cannot copy the assembly to {CopyTo}: its name is {Name}, so the file has to be {Name}.dll, or assemblyName has to be set");
        }
    }

    public override void Remove()
    {
        // The copy may be of another version of the library (libfoo.so.2 beside libfoo.so.1), which stays if this link fails, and so do its
        // types. (Beside a program of the name there is no copy)
        string assembly = _copy ?? Requested;
        bool isLibrary = File.Exists(assembly) && KindOf(assembly) == Earlier.Library;
        if (_copy is null || (isLibrary ? IsCopyOfRequested(_copy) : File.Exists(Requested)))
        {
            RemoveTypes(PlaceOfTypes);
            if (isLibrary)
            {
                RemoveSymbolsOf(assembly);
                File.Delete(assembly);
            }
        }

        File.Delete(Requested);
    }

    protected override void RemoveTypes(string path) => DescriptionFile.Remove(path, Name, given: Types?.FullPath);

    private bool IsCopyOfRequested(string copy) => File.Exists(Requested) && File.ReadAllBytes(Requested).AsSpan().SequenceEqual(File.ReadAllBytes(copy));

    public override void Finish(ILogger logger)
    {
        // (what is there can be of another version of the library, whose assembly this one replaces)
        RemoveTypes(PlaceOfTypes);
        if (WrittenTypes is { } types)
        {
            DescriptionFile.Write(types, Name, Description!);
            logger.LogInformation("Wrote {Types}, the types of the headers", types);
        }

        if (_copy is null)
        {
            return;
        }

        // (the program may have been linked meanwhile)
        if (IsBesideItsProgram)
        {
            // Said only to whom asks: scripts that configure a build make both, and take a linker that says anything for one that failed
            logger.LogInformation("{Copy} is a program's, and the library is in {Requested} alone. {Advice}", _copy, Requested, AdviceForName);
            return;
        }

        File.Delete(_copy); // (it may be a link to another file)
        File.Copy(Requested, _copy);
        logger.LogInformation("Wrote {Copy}, the same assembly for projects of .NET", _copy);
    }
}
