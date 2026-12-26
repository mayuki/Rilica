using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Rilica.Compiler.Merging;

/// <summary>One of the assemblies that become one, and what is looked up in it.</summary>
internal sealed class MergedAssembly : IDisposable
{
    private readonly PEReader _file;
    private readonly Dictionary<(EntityHandle Enclosing, string Namespace, string Name), TypeDefinitionHandle> _types = [];

    /// <param name="image">The assembly's file.</param>
    /// <param name="path">What the file is called in messages.</param>
    public MergedAssembly(ImmutableArray<byte> image, string path)
    {
        _file = new PEReader(image);
        Metadata = _file.GetMetadataReader();
        Path = path;
        Name = Metadata.GetString(Metadata.GetAssemblyDefinition().Name);
        foreach (var handle in Metadata.TypeDefinitions)
        {
            var type = Metadata.GetTypeDefinition(handle);
            _types.TryAdd((type.GetDeclaringType(), Metadata.GetString(type.Namespace), Metadata.GetString(type.Name)), handle);
        }
    }

    public MetadataReader Metadata { get; }
    public string Path { get; }
    public string Name { get; }

    /// <summary>Whether all of the assembly's code is CIL.</summary>
    public bool IsOnlyIL => (_file.PEHeaders.CorHeader!.Flags & CorFlags.ILOnly) != 0;

    /// <summary>The method that the runtime starts, or a nil handle for a library.</summary>
    public MethodDefinitionHandle EntryPoint =>
        MetadataTokens.EntityHandle(_file.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress) is { IsNil: false, Kind: HandleKind.MethodDefinition } method
            ? (MethodDefinitionHandle)method
            : default;

    /// <summary>A type of the assembly by its name, or a nil handle.</summary>
    /// <param name="enclosing">The type that it is inside of, or nil.</param>
    public TypeDefinitionHandle FindType(TypeDefinitionHandle enclosing, string @namespace, string name) =>
        _types.GetValueOrDefault((enclosing, @namespace, name));

    /// <summary>A type's name with its namespace and the types it is inside of.</summary>
    public string NameOf(TypeDefinitionHandle handle)
    {
        var type = Metadata.GetTypeDefinition(handle);
        string name = Metadata.GetString(type.Name), @namespace = Metadata.GetString(type.Namespace);
        return type.IsNested ? $"{NameOf(type.GetDeclaringType())}+{name}" : @namespace.Length == 0 ? name : $"{@namespace}.{name}";
    }

    /// <summary>The code of a method, or null for one that has none (abstract, or a function of another library).</summary>
    public MethodBodyBlock? BodyOf(MethodDefinition method) =>
        method.RelativeVirtualAddress == 0 ? null : _file.GetMethodBody(method.RelativeVirtualAddress);

    /// <summary>The bytes that the file has from an address on.</summary>
    public BlobReader DataAt(int address, int size) => _file.GetSectionData(address).GetReader(0, size);

    public void Dispose() => _file.Dispose();
}
