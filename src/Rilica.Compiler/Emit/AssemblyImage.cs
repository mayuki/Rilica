using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Rilica.Compiler.Emit;

/// <summary>
/// The files that an assembly and its Portable PDB become once their tables are filled: that of a program
/// (<see cref="AssemblyWriter"/>), and the one that has others in it (<see cref="Merging.AssemblyMerger"/>).
/// </summary>
internal static class AssemblyImage
{
    /// <summary>Writes the assembly's file.</summary>
    /// <param name="mvid">The place of the assembly's identity in the metadata, which is filled in here.</param>
    /// <param name="debugDirectory">What says where the lines of the source are (<see cref="WriteSymbols"/>), or null.</param>
    /// <param name="entryPoint">The method that the runtime starts, or a nil handle for a library.</param>
    public static void Write(
        MetadataBuilder metadata, ReservedBlob<GuidHandle> mvid, BlobBuilder code, BlobBuilder mappedData, BlobBuilder? resources,
        DebugDirectoryBuilder? debugDirectory, MethodDefinitionHandle entryPoint, Stream output)
    {
        var kind = entryPoint.IsNil ? Characteristics.Dll : 0;
        var header = new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | kind | Characteristics.LargeAddressAware);
        var builder = new ManagedPEBuilder(
            header,
            new MetadataRootBuilder(metadata),
            code,
            mappedFieldData: mappedData,
            managedResources: resources,
            debugDirectoryBuilder: debugDirectory,
            entryPoint: entryPoint,
            flags: CorFlags.ILOnly,
            deterministicIdProvider: static content => BlobContentId.FromHash(HashOf(content))); // the same program compiles to the same file

        var image = new BlobBuilder();
        var id = builder.Serialize(image);
        new BlobWriter(mvid.Content).WriteGuid(id.Guid);
        image.WriteContentTo(output);
    }

    /// <summary>
    /// Writes the PDB into the assembly's file or to a file of its own, which the assembly then names with the PDB's
    /// identity and a checksum of it. The same program gives the same PDB: its identity is a hash of its content.
    /// </summary>
    /// <param name="pdb">The tables of the PDB, with a row for every method of the assembly.</param>
    /// <param name="metadata">The tables of the assembly, all of them filled.</param>
    public static DebugDirectoryBuilder WriteSymbols(MetadataBuilder pdb, MetadataBuilder metadata, SymbolsOutput symbols)
    {
        // The PDB's identity is a hash of its content, taken while the place of the identity in it is still zero;
        // the same hash is the checksum by which the assembly's file says which PDB is its own
        byte[] checksum = [];
        var builder = new PortablePdbBuilder(pdb, metadata.GetRowCounts(), default, content => BlobContentId.FromHash(checksum = HashOf(content)));
        var image = new BlobBuilder();
        var id = builder.Serialize(image);
        symbols.Bytes = image.Count;

        var directory = new DebugDirectoryBuilder();
        directory.AddCodeViewEntry(symbols.FileName, id, builder.FormatVersion);
        if (symbols.Output is { } output)
        {
            directory.AddPdbChecksumEntry("SHA256", [.. checksum]);
            image.WriteContentTo(output);
        }
        else
        {
            directory.AddEmbeddedPortablePdbEntry(image, builder.FormatVersion);
        }

        directory.AddReproducibleEntry();
        return directory;
    }

    private static byte[] HashOf(IEnumerable<Blob> content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var blob in content)
        {
            hash.AppendData(blob.GetBytes());
        }

        return hash.GetHashAndReset();
    }
}
