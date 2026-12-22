using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rilica.Compiler.Rulidot;

/// <summary>A custom section of the program's description: a name, and bytes that the host reads by it.</summary>
public sealed record CustomSection(string Name, byte[] Content);

/// <summary>What an assembly for Rulidot's host is made with.</summary>
public sealed class RulidotOptions
{
    /// <summary>The runtime the assembly is for: its identity, and what its host knows an assembly of its compiler by.</summary>
    public required RulidotRuntime Runtime { get; init; }

    /// <summary>
    /// The types that answer import modules, of assemblies that are merged into the program's afterwards: the
    /// program's code calls the methods of the object each gives an instance of the program.
    /// </summary>
    public List<ImportProvider> Providers { get; } = [];

    /// <summary>
    /// Custom sections of the description, for what the host reads beside the program: a kernel's initramfs
    /// (<c>unkernel.initrd</c>), command line (<c>unkernel.cmdline</c>) and data disk (<c>unkernel.datadisk</c>).
    /// </summary>
    public List<CustomSection> CustomSections { get; } = [];
}

/// <summary>
/// The <c>Rulidot.Runtime</c> an assembly is made for. Its host takes an assembly only as one of its own compiler's
/// source (<see cref="CompilerSourceHash"/>): an assembly is made for one build of the runtime's source, and made
/// again when that changes.
/// </summary>
/// <param name="AssemblyName">The runtime's assembly name.</param>
/// <param name="Version">The runtime's assembly version.</param>
/// <param name="CompilerSourceHash">
/// What the runtime says identifies its compiler (the assembly metadata <c>Rulidot.CompilerSourceHash</c>).
/// </param>
public sealed record RulidotRuntime(string AssemblyName, Version Version, string CompilerSourceHash)
{
    /// <summary>The key of the assembly metadata by which the runtime names the hash of its compiler's source.</summary>
    public const string CompilerSourceHashKey = "Rulidot.CompilerSourceHash";

    /// <summary>Reads the runtime's identity from its assembly, without loading it.</summary>
    /// <exception cref="CompileException">The file is no assembly, or does not say what its compiler's source is.</exception>
    public static RulidotRuntime Read(byte[] assembly, string name = "the runtime's assembly")
    {
        try
        {
            using var pe = new PEReader([.. assembly]);
            var metadata = pe.GetMetadataReader();
            var definition = metadata.GetAssemblyDefinition();
            string? hash = AssemblyMetadata.Read(metadata, CompilerSourceHashKey).FirstOrDefault();
            if (string.IsNullOrEmpty(hash))
            {
                throw new CompileException(
                    $"{name} does not say what its compiler's source is (the assembly metadata {CompilerSourceHashKey}): it is no build of Rulidot.Runtime that a saved assembly can be made for");
            }

            return new RulidotRuntime(metadata.GetString(definition.Name), definition.Version, hash);
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{name} is no assembly: {e.Message}");
        }
    }
}

/// <summary>Reads <c>[assembly: AssemblyMetadata(key, value)]</c> from an assembly's metadata.</summary>
internal static class AssemblyMetadata
{
    public static IEnumerable<string> Read(MetadataReader metadata, string key)
    {
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            StringHandle typeName;
            switch (attribute.Constructor.Kind)
            {
                case HandleKind.MemberReference:
                    var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
                    if (parent.Kind != HandleKind.TypeReference)
                    {
                        continue;
                    }

                    typeName = metadata.GetTypeReference((TypeReferenceHandle)parent).Name;
                    break;
                case HandleKind.MethodDefinition:
                    typeName = metadata.GetTypeDefinition(metadata.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType()).Name;
                    break;
                default:
                    continue;
            }

            if (!metadata.StringComparer.Equals(typeName, "AssemblyMetadataAttribute"))
            {
                continue;
            }

            // A prolog of two bytes, then the two strings of the constructor
            var value = metadata.GetBlobReader(attribute.Value);
            if (value.Length < 4 || value.ReadUInt16() != 1)
            {
                continue;
            }

            string? name = value.ReadSerializedString(), text = value.ReadSerializedString();
            if (name == key && text is not null)
            {
                yield return text;
            }
        }
    }
}
