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
/// <para>
/// The assembly is read, not loaded: a reference is a name and a signature, and the tool need not be able to run
/// what it compiles against.
/// </para>
/// <para>
/// The object that <c>Open()</c> gives is of a class of the provider's own assembly, or of another assembly that
/// is merged into the program's as well: the provider that is made of libraries of hooks
/// (<see cref="KernelModules"/>) opens an object of the assembly those libraries are written against. That
/// assembly is then read for the methods, and whoever reads the provider says where it is.
/// </para>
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

    /// <summary>The assembly that has the type <c>Open()</c> returns: the provider's own, or another.</summary>
    public string OpenedAssemblyName { get; private init; } = "";

    public Version OpenedAssemblyVersion { get; private init; } = new();

    /// <summary>The SHA-256 of that assembly's file where it is another than the provider's; else null.</summary>
    public byte[]? OpenedAssemblyHash { get; private init; }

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
    /// <param name="assembly">The assembly's file.</param>
    /// <param name="name">What the assembly is called in messages.</param>
    /// <param name="resolve">
    /// Gives the file of another assembly by its name, or null: asked where a provider opens an object of a class
    /// that is not of its own assembly.
    /// </param>
    /// <exception cref="CompileException">The file is no assembly, or names a provider that is not one.</exception>
    public static IReadOnlyList<ImportProvider> ReadAll(byte[] assembly, string name = "the provider's assembly", Func<string, byte[]?>? resolve = null)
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

                providers.Add(Read(metadata, assembly, value[..equals], value[(equals + 1)..], name, resolve));
            }

            return providers;
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{name} is no assembly: {e.Message}");
        }
    }

    /// <summary>A provider by the module it answers and its type's name, of an assembly that does not name it itself.</summary>
    public static ImportProvider Read(
        byte[] assembly, string module, string typeName, string name = "the provider's assembly", Func<string, byte[]?>? resolve = null)
    {
        try
        {
            using var pe = new PEReader([.. assembly]);
            return Read(pe.GetMetadataReader(), assembly, module, typeName, name, resolve);
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{name} is no assembly: {e.Message}");
        }
    }

    private static ImportProvider Read(MetadataReader metadata, byte[] assembly, string module, string typeName, string name, Func<string, byte[]?>? resolve)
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

        // public static T Open(), where T is a class of this assembly or of one it refers to
        EntityHandle openedHandle = default;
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

            if (signature.ReadSignatureTypeCode() == SignatureTypeCode.TypeHandle &&
                signature.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition or HandleKind.TypeReference } opened)
            {
                openedHandle = opened;
            }
        }

        if (openedHandle.IsNil)
        {
            throw new CompileException(
                $"{typeName} of {name} has no public static method Open() that gives an object of a class with the functions of \"{module}\"");
        }

        var definition = metadata.GetAssemblyDefinition();
        string assemblyName = metadata.GetString(definition.Name);
        if (openedHandle.Kind == HandleKind.TypeDefinition)
        {
            return ReadOpened(metadata, (TypeDefinitionHandle)openedHandle, new ImportProvider
            {
                Module = module,
                AssemblyName = assemblyName,
                AssemblyVersion = definition.Version,
                TypeName = typeName,
                AssemblyHash = SHA256.HashData(assembly),
                OpenedAssemblyName = assemblyName,
                OpenedAssemblyVersion = definition.Version,
            });
        }

        // A class of another assembly, by its name and the names of the types it is nested in: read there
        var names = new List<string>();
        var reference = metadata.GetTypeReference((TypeReferenceHandle)openedHandle);
        while (true)
        {
            names.Insert(0, metadata.GetString(reference.Name));
            if (reference.ResolutionScope.Kind != HandleKind.TypeReference)
            {
                break;
            }

            reference = metadata.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);
        }

        string openedName = (reference.Namespace.IsNil ? "" : metadata.GetString(reference.Namespace) + ".") + string.Join('.', names);
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
        {
            throw new CompileException($"{typeName} of {name} opens an object of {openedName}, which is of no assembly that a reference names");
        }

        string openedAssembly = metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name);
        byte[] other = resolve?.Invoke(openedAssembly) ?? throw new CompileException(
            $"{typeName} of {name} opens an object of {openedName} of the assembly {openedAssembly}, which is not at hand: it is to be given as a provider's assembly too, or to lie beside {name}");
        try
        {
            using var pe = new PEReader([.. other]);
            var otherMetadata = pe.GetMetadataReader();
            TypeDefinitionHandle found = default;
            foreach (var handle in otherMetadata.TypeDefinitions)
            {
                if (IsNamed(otherMetadata, handle, metadata.GetString(reference.Namespace), names))
                {
                    found = handle;
                    break;
                }
            }

            if (found.IsNil)
            {
                throw new CompileException($"{typeName} of {name} opens an object of {openedName}, which the assembly {openedAssembly} does not have");
            }

            var otherDefinition = otherMetadata.GetAssemblyDefinition();
            return ReadOpened(otherMetadata, found, new ImportProvider
            {
                Module = module,
                AssemblyName = assemblyName,
                AssemblyVersion = definition.Version,
                TypeName = typeName,
                AssemblyHash = SHA256.HashData(assembly),
                OpenedAssemblyName = otherMetadata.GetString(otherDefinition.Name),
                OpenedAssemblyVersion = otherDefinition.Version,
                OpenedAssemblyHash = SHA256.HashData(other),
            });
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{openedAssembly}, of which {typeName} of {name} opens an object, is no assembly: {e.Message}");
        }
    }

    /// <summary>Whether a type is the one of a namespace and of a name after those of the types it is nested in.</summary>
    private static bool IsNamed(MetadataReader metadata, TypeDefinitionHandle handle, string @namespace, List<string> names)
    {
        var type = metadata.GetTypeDefinition(handle);
        for (int i = names.Count - 1; i >= 0; i--)
        {
            if (!metadata.StringComparer.Equals(type.Name, names[i]))
            {
                return false;
            }

            if (i == 0)
            {
                return type.GetDeclaringType().IsNil && metadata.StringComparer.Equals(type.Namespace, @namespace);
            }

            if (type.GetDeclaringType().IsNil)
            {
                return false;
            }

            type = metadata.GetTypeDefinition(type.GetDeclaringType());
        }

        return false;
    }

    /// <summary>Completes a provider with the type of the object it opens: the type's names and its methods that an import can be.</summary>
    private static ImportProvider ReadOpened(MetadataReader metadata, TypeDefinitionHandle openedHandle, ImportProvider identity)
    {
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

        var provider = new ImportProvider
        {
            Module = identity.Module,
            AssemblyName = identity.AssemblyName,
            AssemblyVersion = identity.AssemblyVersion,
            TypeName = identity.TypeName,
            AssemblyHash = identity.AssemblyHash,
            OpenedAssemblyName = identity.OpenedAssemblyName,
            OpenedAssemblyVersion = identity.OpenedAssemblyVersion,
            OpenedAssemblyHash = identity.OpenedAssemblyHash,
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
