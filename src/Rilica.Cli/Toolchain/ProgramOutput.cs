using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The files that take the place of the executable file that a build asks for: the assembly, what the runtime reads beside it,
/// and under the name that was asked for a script that starts it.
/// </summary>
internal sealed class ProgramOutput : IDisposable
{
    private readonly string? _launcher;
    private readonly DirectoryInfo? _temporary;

    /// <param name="requested">The path that the command line has after <c>-o</c>.</param>
    public ProgramOutput(string requested)
    {
        // A link to /dev/null asks whether the program can be linked. (/dev/shm has files as any other directory)
        if (Path.GetDirectoryName(Path.GetFullPath(requested)) == "/dev" && File.Exists(requested))
        {
            _temporary = Directory.CreateTempSubdirectory("rilica-");
            requested = Path.Combine(_temporary.FullName, "a.dll");
        }

        // Who names an assembly wants that alone
        bool isAssembly = Path.GetExtension(requested) is ".dll" or ".exe";
        _launcher = isAssembly ? null : requested;
        Assembly = isAssembly ? requested : requested + ".dll";
        Name = Path.GetFileNameWithoutExtension(Assembly);
    }

    /// <summary>The path of the assembly.</summary>
    public string Assembly { get; }

    /// <summary>The name of the assembly.</summary>
    public string Name { get; }

    private string[] Files =>
    [
        .. _launcher is null ? (string[])[] : [_launcher],
        Assembly,
        Path.ChangeExtension(Assembly, ".runtimeconfig.json"),
        Path.ChangeExtension(Assembly, ".pdb"),
    ];

    /// <summary>Fails if the files cannot be written, or would take the place of others that no such link has made.</summary>
    /// <param name="inputs">The paths of the files that are linked.</param>
    /// <exception cref="ToolchainException">They cannot.</exception>
    public void Check(IEnumerable<string> inputs)
    {
        string requested = _launcher ?? Assembly;
        if (Directory.Exists(requested))
        {
            throw new ToolchainException($"cannot open output file {requested}: Is a directory");
        }

        if (Path.GetDirectoryName(Path.GetFullPath(requested)) is { } directory && !Directory.Exists(directory))
        {
            throw new ToolchainException($"cannot open output file {requested}: No such file or directory");
        }

        var files = Files.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        if (inputs.FirstOrDefault(input => files.Contains(Path.GetFullPath(input))) is { } same)
        {
            throw new ToolchainException($"{same} is an input, and the output would take its place");
        }

        // The build knows nothing of this file. One that is there and is none of ours is of another rule
        if (_launcher is not null && File.Exists(Assembly) && !IsOfRilica(Assembly, Name))
        {
            throw new ToolchainException($"{Assembly} already exists and was not made by this link: remove it, or give the program another name");
        }
    }

    /// <summary>Removes what an earlier link has left: an old assembly is not to be started by a new script.</summary>
    public void Remove()
    {
        if (_launcher is not null)
        {
            File.Delete(_launcher);
        }

        // (the other files are only known by the assembly to be of one of ours)
        if (File.Exists(Assembly))
        {
            if (IsOfRilica(Assembly, Name))
            {
                File.Delete(Path.ChangeExtension(Assembly, ".runtimeconfig.json"));
                File.Delete(Path.ChangeExtension(Assembly, ".pdb"));
            }

            File.Delete(Assembly);
        }
    }

    /// <summary>Writes the file that was asked for, once the assembly is there.</summary>
    public void WriteLauncher()
    {
        if (_launcher is not null)
        {
            Launcher.Write(_launcher, Assembly);
        }
    }

    public void Dispose() => _temporary?.Delete(recursive: true);

    /// <summary>Whether a file is an assembly of a name that Rilica has made of a program or a library.</summary>
    /// <remarks>It is known by its types: an attribute would be one more thing in all of them.</remarks>
    private static bool IsOfRilica(string path, string name)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(path));
            if (!image.HasMetadata || image.GetMetadataReader() is not { IsAssembly: true } metadata ||
                metadata.GetString(metadata.GetAssemblyDefinition().Name) != name)
            {
                return false;
            }

            var types = metadata.TypeDefinitions.Select(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name)).ToHashSet(StringComparer.Ordinal);
            return types.IsSupersetOf(["State", "Imports", "Exports", "DataImage", "DataRelocations"]);
        }
        catch (Exception e) when (e is BadImageFormatException or IOException)
        {
            return false;
        }
    }
}
