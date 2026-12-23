using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rilica.Compiler.Rulidot;

/// <summary>
/// The assembly that libraries of C# for a kernel are written against (<c>Rulidot.Kernel.Modules</c>): the
/// attributes of their hooks, and the types that answer the kernel's imports with them. What is made of a library
/// refers to it by the name and version read here.
/// </summary>
/// <remarks>The assembly is read, not loaded.</remarks>
public sealed class KernelModuleApi
{
    /// <summary>The namespace of the attributes, of <c>ModuleImports</c> and of <c>IInputDriver</c>.</summary>
    internal const string Namespace = "Rulidot.Kernel.Modules";

    /// <summary>The namespace of the standard input driver's provider and of <c>InputImports</c>.</summary>
    internal const string InputNamespace = "Rulidot.Kernel.Modules.Input";

    private KernelModuleApi()
    {
    }

    public required string AssemblyName { get; init; }

    public required Version AssemblyVersion { get; init; }

    /// <summary>The size of the buffer that a hook is given (<c>ModuleImports.Capacity</c>): what the kernel's side reserves for it.</summary>
    public required int HookCapacity { get; init; }

    /// <summary>
    /// What the standard input driver's provider says its sources are (<c>InputProvider.SourceHash</c>), or null.
    /// A provider that takes its place says the same: the host compares it with the one beside the application.
    /// </summary>
    public string? InputSourceHash { get; private init; }

    /// <summary>Whether the assembly has what a driver of a library is given to (<c>InputImports</c>).</summary>
    internal bool HasInputImports { get; private init; }

    /// <summary>Reads the assembly.</summary>
    /// <exception cref="CompileException">The file is no assembly, or not one that libraries of hooks are written against.</exception>
    public static KernelModuleApi Read(byte[] assembly, string name = "the modules' assembly")
    {
        try
        {
            using var pe = new PEReader([.. assembly]);
            var metadata = pe.GetMetadataReader();
            if (Find(metadata, Namespace, "ModuleImports") is not { } imports || Find(metadata, Namespace, "KernelCallback") is null ||
                Constant(metadata, imports, "Capacity") is not int capacity || capacity <= 0)
            {
                throw new CompileException(
                    $"{name} has no {Namespace}.ModuleImports with its Capacity and no {Namespace}.KernelCallback: it is not the assembly that libraries of hooks are written against (Rulidot.Kernel.Modules.dll)");
            }

            var definition = metadata.GetAssemblyDefinition();
            return new KernelModuleApi
            {
                AssemblyName = metadata.GetString(definition.Name),
                AssemblyVersion = definition.Version,
                HookCapacity = capacity,
                InputSourceHash = Find(metadata, InputNamespace, "InputProvider") is { } provider ? Constant(metadata, provider, "SourceHash") as string : null,
                HasInputImports = Find(metadata, InputNamespace, "InputImports") is not null && Find(metadata, Namespace, "IInputDriver") is not null,
            };
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{name} is no assembly: {e.Message}");
        }
    }

    private static TypeDefinition? Find(MetadataReader metadata, string @namespace, string name)
    {
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (type.GetDeclaringType().IsNil && metadata.StringComparer.Equals(type.Name, name) && metadata.StringComparer.Equals(type.Namespace, @namespace))
            {
                return type;
            }
        }

        return null;
    }

    /// <summary>The value of a literal field of a type: an <c>int</c> or a <c>string</c>; null for no such field.</summary>
    private static object? Constant(MetadataReader metadata, TypeDefinition type, string field)
    {
        foreach (var handle in type.GetFields())
        {
            var definition = metadata.GetFieldDefinition(handle);
            if (!metadata.StringComparer.Equals(definition.Name, field) || definition.GetDefaultValue().IsNil)
            {
                continue;
            }

            var constant = metadata.GetConstant(definition.GetDefaultValue());
            var value = metadata.GetBlobReader(constant.Value);
            return constant.TypeCode switch
            {
                ConstantTypeCode.Int32 => value.ReadInt32(),
                ConstantTypeCode.String => value.ReadUTF16(value.Length),
                _ => null,
            };
        }

        return null;
    }
}
