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
        if (_launcher is not null && File.Exists(Assembly) && !IsAssemblyOf(Assembly, Name))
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

        // (without the assembly, files of these names are not known to be of one)
        if (File.Exists(Assembly))
        {
            File.Delete(Path.ChangeExtension(Assembly, ".runtimeconfig.json"));
            File.Delete(Path.ChangeExtension(Assembly, ".pdb"));
            File.Delete(Assembly);
        }
    }

    /// <summary>Writes the file that was asked for, once the assembly is there.</summary>
    public void WriteLauncher()
    {
        if (_launcher is not null)
        {
            Launcher.Write(_launcher, Name);
        }
    }

    public void Dispose() => _temporary?.Delete(recursive: true);

    /// <summary>Whether a file is the assembly of a name.</summary>
    private static bool IsAssemblyOf(string path, string name)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(path));
            if (!image.HasMetadata)
            {
                return false;
            }

            var metadata = image.GetMetadataReader();
            return metadata.IsAssembly && metadata.GetString(metadata.GetAssemblyDefinition().Name) == name;
        }
        catch (Exception e) when (e is BadImageFormatException or IOException)
        {
            return false;
        }
    }
}
