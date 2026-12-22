using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Rilica.Compiler.Rulidot;

/// <summary>
/// A type that answers one of a program's import modules, as Rulidot's host has them: its public static
/// <c>Open()</c> gives an object for an instance of the program, and that object's public methods are the module's
/// functions, each named as the import and of its signature (<c>int</c>, <c>long</c>, <c>float</c>,
/// <c>double</c>). The program's code calls those methods with nothing in between. The type's assembly is merged
/// into the program's afterwards: the host looks the type up there.
/// </summary>
/// <remarks>
/// The assembly is read, not loaded: a reference is a name and a signature, and the tool need not be able to run
/// what it compiles against.
/// </remarks>
public sealed class ImportProvider
{
    /// <summary>The key of the assembly metadata by which an assembly names what it provides: the import module, "=", the type.</summary>
    public const string MetadataKey = "Rulidot.ImportProvider";

    private ImportProvider()
    {
    }

    /// <summary>The import module the type answers.</summary>
    public required string Module { get; init; }

    /// <summary>The assembly the type is in.</summary>
    public required string AssemblyName { get; init; }

    public required Version AssemblyVersion { get; init; }

    /// <summary>The type's full name (<c>Namespace.Type</c>).</summary>
    public required string TypeName { get; init; }

    /// <summary>The SHA-256 of the assembly's file: other code of the provider is another program for its host.</summary>
    public required byte[] AssemblyHash { get; init; }

    /// <summary>The type <c>Open()</c> returns: its namespace, then its name after those of the types it is nested in.</summary>
    internal string OpenedNamespace { get; private init; } = "";

    internal ImmutableArray<string> OpenedNames { get; private init; }

    /// <summary>True when no type derives from the opened type: its methods are called without a look at the object's type.</summary>
    internal bool IsOpenedSealed { get; private init; }

    /// <summary>The opened type's public methods of the kinds an import can be, by name.</summary>
    internal Dictionary<string, List<ProviderMethod>> Methods { get; } = new(StringComparer.Ordinal);

    /// <summary>The opened type's full name as code names it (<c>Namespace.Outer.Inner</c>), for messages.</summary>
    public string OpenedTypeName => (OpenedNamespace.Length > 0 ? OpenedNamespace + "." : "") + string.Join('.', OpenedNames);

    /// <summary>The method that answers an import of a name and a signature, or null.</summary>
    internal ProviderMethod? Find(string name, FunctionSignature signature)
    {
        if (Methods.TryGetValue(name, out var candidates))
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Signature.Equals(signature))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>The providers an assembly names in its metadata (<see cref="MetadataKey"/>).</summary>
    /// <exception cref="CompileException">The file is no assembly, or names a provider that is not one.</exception>
    public static IReadOnlyList<ImportProvider> ReadAll(byte[] assembly, string name = "the provider's assembly")
    {
        try
        {
            using var pe = new PEReader([.. assembly]);
            var metadata = pe.GetMetadataReader();
            var providers = new List<ImportProvider>();
            foreach (string value in AssemblyMetadata.Read(metadata, MetadataKey))
            {
                int equals = value.IndexOf('=');
                if (equals <= 0 || equals == value.Length - 1)
                {
                    throw new CompileException($"{name}: the assembly metadata {MetadataKey} is \"{value}\", not MODULE=TYPE");
                }

                providers.Add(Read(metadata, assembly, value[..equals], value[(equals + 1)..], name));
            }

            return providers;
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{name} is no assembly: {e.Message}");
        }
    }

    /// <summary>A provider by the module it answers and its type's name, of an assembly that does not name it itself.</summary>
    public static ImportProvider Read(byte[] assembly, string module, string typeName, string name = "the provider's assembly")
    {
        try
        {
            using var pe = new PEReader([.. assembly]);
            return Read(pe.GetMetadataReader(), assembly, module, typeName, name);
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{name} is no assembly: {e.Message}");
        }
    }

    private static ImportProvider Read(MetadataReader metadata, byte[] assembly, string module, string typeName, string name)
    {
        TypeDefinitionHandle providerHandle = default;
        foreach (var handle in metadata.TypeDefinitions)
        {
            var candidate = metadata.GetTypeDefinition(handle);
            if (candidate.GetDeclaringType().IsNil && FullName(metadata, candidate) == typeName)
            {
                providerHandle = handle;
                break;
            }
        }

        if (providerHandle.IsNil)
        {
            throw new CompileException($"{name} has no type {typeName}, which it is to answer the imports of \"{module}\" with");
        }

        // public static T Open(), where T is a class of this assembly
        TypeDefinitionHandle openedHandle = default;
        foreach (var handle in metadata.GetTypeDefinition(providerHandle).GetMethods())
        {
            var method = metadata.GetMethodDefinition(handle);
            if (!metadata.StringComparer.Equals(method.Name, "Open") ||
                (method.Attributes & (MethodAttributes.Static | MethodAttributes.MemberAccessMask)) != (MethodAttributes.Static | MethodAttributes.Public))
            {
                continue;
            }

            var signature = metadata.GetBlobReader(method.Signature);
            var header = signature.ReadSignatureHeader();
            if (header.IsGeneric || header.IsInstance || signature.ReadCompressedInteger() != 0)
            {
                continue;
            }

            if (signature.ReadSignatureTypeCode() == SignatureTypeCode.TypeHandle && signature.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition } opened)
            {
                openedHandle = (TypeDefinitionHandle)opened;
            }
        }

        if (openedHandle.IsNil)
        {
            throw new CompileException(
                $"{typeName} of {name} has no public static method Open() that gives an object of a class of the same assembly with the functions of \"{module}\"");
        }

        var openedType = metadata.GetTypeDefinition(openedHandle);
        var names = new List<string>();
        var outer = openedType;
        while (true)
        {
            names.Insert(0, metadata.GetString(outer.Name));
            if (outer.GetDeclaringType().IsNil)
            {
                break;
            }

            outer = metadata.GetTypeDefinition(outer.GetDeclaringType());
        }

        var definition = metadata.GetAssemblyDefinition();
        var provider = new ImportProvider
        {
            Module = module,
            AssemblyName = metadata.GetString(definition.Name),
            AssemblyVersion = definition.Version,
            TypeName = typeName,
            AssemblyHash = SHA256.HashData(assembly),
            OpenedNamespace = metadata.GetString(outer.Namespace),
            OpenedNames = [.. names],
            IsOpenedSealed = (openedType.Attributes & TypeAttributes.Sealed) != 0,
        };

        foreach (var handle in openedType.GetMethods())
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
                (method.Attributes & (MethodAttributes.Static | MethodAttributes.SpecialName)) != 0)
            {
                continue;
            }

            if (ReadSignature(metadata.GetBlobReader(method.Signature)) is { } signature)
            {
                string methodName = metadata.GetString(method.Name);
                if (!provider.Methods.TryGetValue(methodName, out var overloads))
                {
                    provider.Methods[methodName] = overloads = [];
                }

                overloads.Add(new ProviderMethod(methodName, signature, (method.Attributes & MethodAttributes.Virtual) != 0));
            }
        }

        return provider;
    }

    private static string FullName(MetadataReader metadata, TypeDefinition type)
    {
        string @namespace = metadata.GetString(type.Namespace), name = metadata.GetString(type.Name);
        return @namespace.Length > 0 ? @namespace + "." + name : name;
    }

    /// <summary>The signature of an instance method whose parameters and result are all of the types an import has; else null.</summary>
    private static FunctionSignature? ReadSignature(BlobReader signature)
    {
        static CilType? Of(SignatureTypeCode code) => code switch
        {
            SignatureTypeCode.Void => CilType.Void,
            SignatureTypeCode.Int32 => CilType.I4,
            SignatureTypeCode.Int64 => CilType.I8,
            SignatureTypeCode.Single => CilType.R4,
            SignatureTypeCode.Double => CilType.R8,
            _ => null,
        };

        var header = signature.ReadSignatureHeader();
        if (header.IsGeneric || !header.IsInstance)
        {
            return null;
        }

        int count = signature.ReadCompressedInteger();
        if (Of(signature.ReadSignatureTypeCode()) is not { } returns)
        {
            return null;
        }

        var parameters = new CilType[count];
        for (int i = 0; i < count; i++)
        {
            if (Of(signature.ReadSignatureTypeCode()) is not { } parameter || parameter == CilType.Void)
            {
                return null;
            }

            parameters[i] = parameter;
        }

        return new FunctionSignature(returns, parameters);
    }
}

/// <summary>A method of a provider's object that can answer an import.</summary>
internal sealed record ProviderMethod(string Name, FunctionSignature Signature, bool IsVirtual);
