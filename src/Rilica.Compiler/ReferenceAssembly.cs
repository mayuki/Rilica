using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rilica.Compiler;

/// <summary>
/// An assembly that the program's assembly will refer to, or have a part of in itself
/// (<see cref="CompilerOptions.StaticLink"/>), as far as the compiler asks: which functions its types have. The file is read
/// with System.Reflection.Metadata and not loaded.
/// </summary>
public sealed class ReferenceAssembly
{
    private readonly Dictionary<string, HashSet<string>> _types;

    private ReferenceAssembly(string name, string path, ImmutableArray<byte> image, Dictionary<string, HashSet<string>> types) =>
        (Name, Path, Image, _types) = (name, path, image, types);

    /// <summary>The assembly's name.</summary>
    public string Name { get; }

    /// <summary>What its file is called in messages.</summary>
    public string Path { get; }

    /// <summary>The file, for a program that has what it uses of the assembly in its own (<see cref="CompilerOptions.StaticLink"/>).</summary>
    internal ImmutableArray<byte> Image { get; }

    /// <summary>The names of the public static methods of a public type (<c>Namespace.Type</c>), or null when the assembly has no such type.</summary>
    public IReadOnlySet<string>? FunctionsOf(string typeName) => _types.GetValueOrDefault(typeName);

    /// <summary>Reads an assembly.</summary>
    /// <param name="image">The assembly's file.</param>
    /// <param name="path">What the file is called in messages.</param>
    /// <exception cref="CompileException">The file is no assembly.</exception>
    public static ReferenceAssembly Read(byte[] image, string path)
    {
        try
        {
            ImmutableArray<byte> file = [.. image];
            using var pe = new PEReader(file);
            var metadata = pe.GetMetadataReader();
            var types = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var type in metadata.TypeDefinitions.Select(metadata.GetTypeDefinition))
            {
                // (a type inside of another is not one that an import can be bound to)
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public)
                {
                    continue;
                }

                const MethodAttributes PublicStatic = MethodAttributes.Public | MethodAttributes.Static;
                string @namespace = metadata.GetString(type.Namespace), name = metadata.GetString(type.Name);
                types[@namespace.Length == 0 ? name : $"{@namespace}.{name}"] = type.GetMethods()
                    .Select(metadata.GetMethodDefinition)
                    .Where(static method => (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) == PublicStatic)
                    .Select(method => metadata.GetString(method.Name))
                    .ToHashSet(StringComparer.Ordinal);
            }

            return new ReferenceAssembly(metadata.GetString(metadata.GetAssemblyDefinition().Name), path, file, types);
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            throw new CompileException($"{path} is no assembly: {e.Message}");
        }
    }
}
