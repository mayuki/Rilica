using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Rilica.Cli.Toolchain.Types;

namespace Rilica.Cli.Toolchain;

/// <summary>The files that take the place of the ELF file that a build asks for.</summary>
internal abstract class LinkOutput : IDisposable
{
    private readonly DirectoryInfo? _temporary;

    /// <param name="requested">The path that the command line has after <c>-o</c>.</param>
    protected LinkOutput(string requested)
    {
        // A link to /dev/null asks whether there is anything against it
        if (FileSystem.IsDevice(requested))
        {
            _temporary = Directory.CreateTempSubdirectory("rilica-");
            requested = Path.Combine(_temporary.FullName, "a.dll");
        }

        Requested = requested;
    }

    /// <summary>The file that the build asks for.</summary>
    protected string Requested { get; }

    /// <summary>Whether that is the name of an assembly. Who asks for one wants that alone.</summary>
    /// <remarks>
    /// Not <c>.exe</c>: Meson gives that name to the programs by which it tries a compiler, on every system, and starts them.
    /// </remarks>
    protected bool IsAssemblyRequested => Path.GetExtension(Requested) == ".dll";

    /// <summary>The path of the assembly.</summary>
    public abstract string Assembly { get; }

    /// <summary>The name of the assembly.</summary>
    public abstract string Name { get; }

    /// <summary>The path of a copy of the assembly that is not for the build, or null (<see cref="TargetSettings.CopyTo"/>).</summary>
    public string? CopyTo { get; init; }

    /// <summary>The path of the file with the lines of the source, where it is one of its own.</summary>
    public abstract string Symbols { get; }

    /// <summary>The path of what the runtime reads to start the assembly, or null if it is a library.</summary>
    protected abstract string? RuntimeConfiguration { get; }

    /// <summary>The path of the description of the types that the link writes, or null if it writes none.</summary>
    protected virtual string? WrittenTypes => null;

    /// <summary>All files that a link can write beside what the build asks for, and that itself.</summary>
    protected abstract IEnumerable<string> Files { get; }

    /// <summary>Fails if the files cannot be written, or would take the place of others that no such link has made.</summary>
    /// <param name="inputs">The paths of the files that are linked.</param>
    /// <exception cref="ToolchainException">They cannot.</exception>
    public virtual void Check(IEnumerable<string> inputs, ILogger logger)
    {
        if (Directory.Exists(Requested))
        {
            throw new ToolchainException($"cannot open output file {Requested}: Is a directory");
        }

        if (Path.GetDirectoryName(Path.GetFullPath(Requested)) is { } directory && !Directory.Exists(directory))
        {
            throw new ToolchainException($"cannot open output file {Requested}: No such file or directory");
        }

        var files = Files.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        if (inputs.FirstOrDefault(input => files.Contains(Path.GetFullPath(input))) is { } same)
        {
            throw new ToolchainException($"{same} is an input, and the output would take its place");
        }

        if (Directory.Exists(CopyTo))
        {
            throw new ToolchainException($"cannot copy the assembly to {CopyTo}: Is a directory");
        }

        if (CopyTo is not null)
        {
            if (WrittenTypes is not null)
            {
                DescriptionFile.CheckRoom(CopyOfTypes, Name);
            }

            var copies = FilesToCopy(hasSymbols: true).Select(static file => FileSystem.PathWithoutLinks(file.To)).ToHashSet(StringComparer.Ordinal);
            if (inputs.FirstOrDefault(input => copies.Contains(FileSystem.PathWithoutLinks(input))) is { } replaced)
            {
                throw new ToolchainException($"cannot copy the assembly to {CopyTo}: {replaced} is an input, and the copy would take its place");
            }
        }
    }

    /// <summary>Removes what an earlier link has left, so that nothing is left if this one fails.</summary>
    public abstract void Remove();

    /// <summary>
    /// Removes what is left where the link writes a file beside the assembly: of one that is a link to another, the other would
    /// be overwritten.
    /// </summary>
    /// <param name="hasSymbols">Whether the link writes <see cref="Symbols"/>.</param>
    public void MakeRoom(bool hasSymbols)
    {
        if (RuntimeConfiguration is { } configuration)
        {
            File.Delete(configuration);
        }

        if (hasSymbols)
        {
            File.Delete(Symbols);
        }
    }

    /// <summary>Writes the other files, once the assembly is there.</summary>
    public abstract void Finish(ILogger logger);

    /// <summary>Copies the assembly, with the files that go with it, to where the settings of the build want it.</summary>
    /// <param name="hasSymbols">Whether the link has written <see cref="Symbols"/>.</param>
    public void Copy(bool hasSymbols, ILogger logger)
    {
        if (CopyTo is null)
        {
            return;
        }

        // (of the program itself one or the other file can be the same, by its own name or by way of a link)
        var copies = FilesToCopy(hasSymbols)
            .Where(static file => FileSystem.PathWithoutLinks(file.From) != FileSystem.PathWithoutLinks(file.To))
            .Select(static file => (file.From, file.To, Temporary: $"{file.To}.{Guid.NewGuid():N}"))
            .ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(CopyTo)!);
        try
        {
            foreach (var (from, _, temporary) in copies)
            {
                File.Copy(from, temporary);
            }

            // Files of their own: a process that runs the earlier assembly has that mapped into its memory
            foreach (var (_, to, temporary) in copies)
            {
                File.Move(temporary, to, overwrite: true);
            }
        }
        catch
        {
            foreach (var (_, _, temporary) in copies)
            {
                File.Delete(temporary);
            }

            throw;
        }

        if (WrittenTypes is null)
        {
            RemoveTypes(CopyOfTypes);
        }

        if (copies.Count > 0)
        {
            logger.LogInformation("Copied the assembly to {Path}", CopyTo);
        }
    }

    private IEnumerable<(string From, string To)> FilesToCopy(bool hasSymbols)
    {
        yield return (Assembly, CopyTo!);
        if (RuntimeConfiguration is { } configuration)
        {
            yield return (configuration, Path.ChangeExtension(CopyTo!, ".runtimeconfig.json"));
        }

        // (the assembly names the file of its symbols, which so keeps its name)
        if (hasSymbols)
        {
            yield return (Symbols, Path.Combine(Path.GetDirectoryName(CopyTo!)!, Path.GetFileName(Symbols)));
        }

        if (WrittenTypes is { } types)
        {
            yield return (types, CopyOfTypes);
        }
    }

    private string CopyOfTypes => DescriptionFile.PathOf(CopyTo!, Name);

    /// <summary>Removes a description of the types that an earlier link has written.</summary>
    protected virtual void RemoveTypes(string path)
    {
    }

    public void Dispose() => _temporary?.Delete(recursive: true);

    /// <summary>What a file is that has the name of an assembly to write.</summary>
    protected enum Earlier
    {
        /// <summary>One that Rilica has not made, or not under this name.</summary>
        Other,
        Library,
        Program,
    }

    /// <summary>
    /// What the file is that has the name of this link's assembly, or null if there is none. The build knows nothing of the
    /// file: one that is no assembly of Rilica's of that name is of another rule.
    /// </summary>
    /// <exception cref="ToolchainException">It is not of such a link.</exception>
    protected Earlier? EarlierAt(string path) =>
        !File.Exists(path) ? null :
        KindOf(path) is not Earlier.Other and var kind ? kind :
        throw new ToolchainException($"{path} already exists and was not made by this link: remove it, or give the output another name");

    /// <summary>Removes the file of symbols if it is that of an assembly, and not another program's that has the name.</summary>
    protected void RemoveSymbolsOf(string assembly)
    {
        if (File.Exists(Symbols) && AreSymbolsOf(assembly))
        {
            File.Delete(Symbols);
        }
    }

    private bool AreSymbolsOf(string assembly)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(assembly));
            using var symbols = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Symbols));
            return symbols.GetMetadataReader().DebugMetadataHeader is { } header &&
                image.ReadDebugDirectory().Any(entry => entry.Type == DebugDirectoryEntryType.CodeView &&
                    new BlobContentId(header.Id) == new BlobContentId(image.ReadCodeViewDebugDirectoryData(entry).Guid, entry.Stamp));
        }
        catch (Exception e) when (e is BadImageFormatException or IOException)
        {
            return false;
        }
    }

    /// <summary>What a file is that is there.</summary>
    /// <remarks>
    /// An assembly of Rilica's is known by its types: an attribute would be one more thing in all of them. Its name is that of this link, or that of
    /// the file, which it has where the last link was told no other.
    /// </remarks>
    protected Earlier KindOf(string path)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(path));
            if (image.HasMetadata && image.GetMetadataReader() is { IsAssembly: true } metadata &&
                metadata.GetString(metadata.GetAssemblyDefinition().Name) is var name && (name == Name || name == Path.GetFileNameWithoutExtension(path)) &&
                metadata.TypeDefinitions.Select(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name)).ToHashSet(StringComparer.Ordinal)
                    .IsSupersetOf(["State", "Imports", "Exports", "DataImage", "DataRelocations"]))
            {
                return image.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress != 0 ? Earlier.Program : Earlier.Library;
            }
        }
        catch (Exception e) when (e is BadImageFormatException or IOException)
        {
        }

        return Earlier.Other;
    }
}
