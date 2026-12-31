using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler.Merging;

/// <summary>A type, a field or a method, by the assembly that defines it and its row there.</summary>
internal readonly record struct Definition(MergedAssembly Assembly, EntityHandle Handle);

/// <summary>What was put into the assembly of a program, for the log.</summary>
/// <param name="References">The assemblies that it still refers to.</param>
internal readonly record struct MergeSummary(int Types, int Methods, IReadOnlyList<string> References);

/// <summary>
/// Puts what the assembly of a program uses of other assemblies into it, so that it refers to them no more: the types,
/// with those of their members that anything can come to, and nobody outside sees them.
/// </summary>
/// <remarks>
/// <para>
/// The program's own types, fields and methods come first and keep their rows, so the lines of its PDB stay right as they
/// are. A type of another assembly keeps its name.
/// </para>
/// <para>
/// This file finds what a token stands for (<see cref="DefinitionOf"/>), <c>AssemblyMerger.Keeping.cs</c> what is used,
/// and <c>AssemblyMerger.Writing.cs</c> writes the assembly.
/// </para>
/// </remarks>
internal sealed partial class AssemblyMerger : IDisposable
{
    private readonly MergedAssembly _program;

    /// <summary>All of them, the program's first.</summary>
    private readonly List<MergedAssembly> _assemblies;
    private readonly Dictionary<string, MergedAssembly> _byName = new(StringComparer.OrdinalIgnoreCase);

    private AssemblyMerger(byte[] program, IEnumerable<ReferenceAssembly> others)
    {
        _program = new MergedAssembly([.. program], "the program");
        _assemblies = [_program];
        foreach (var other in others)
        {
            var assembly = new MergedAssembly(other.Image, other.Path);
            _assemblies.Add(assembly);
            _byName.TryAdd(assembly.Name, assembly);
        }
    }

    public void Dispose() => _assemblies.ForEach(static assembly => assembly.Dispose());

    /// <summary>Writes the assembly of a program with what it uses of others in it.</summary>
    /// <param name="program">The assembly's file, which refers to the others.</param>
    /// <param name="programSymbols">Its Portable PDB, or null.</param>
    /// <param name="others">The others.</param>
    /// <param name="publicTypes">The names of types of the others that stay public.</param>
    /// <param name="resources">What the assembly has with it as resources, by their names.</param>
    /// <param name="symbols">Where the PDB is written to; null where there is none.</param>
    public static MergeSummary Merge(
        byte[] program, byte[]? programSymbols, IEnumerable<ReferenceAssembly> others, IEnumerable<string> publicTypes,
        IEnumerable<(string Name, byte[] Content)> resources, Stream output, SymbolsOutput? symbols)
    {
        using var merger = new AssemblyMerger(program, others);
        merger.CheckAssemblies();
        merger.KeepWhatIsUsed(publicTypes);
        return merger.Write(output, resources, programSymbols, symbols);
    }

    /// <summary>
    /// What an assembly says of all its code by an attribute of its own. It would be said of the whole program, or of
    /// nothing, and either would change what some code does.
    /// </summary>
    private static readonly string[] s_attributesOfAllCode =
        ["System.Runtime.CompilerServices.DisableRuntimeMarshallingAttribute", "System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute"];

    /// <summary>Refuses an assembly that has more than types whose code can be moved.</summary>
    private void CheckAssemblies()
    {
        foreach (var assembly in _assemblies.Skip(1))
        {
            var metadata = assembly.Metadata;
            var attributes = metadata.GetAssemblyDefinition().GetCustomAttributes()
                .Select(handle => NameOf(assembly, TypeOfConstructor(metadata, metadata.GetCustomAttribute(handle).Constructor))).ToList();
            string? refused =
                !assembly.IsOnlyIL ? "it has machine code" :
                metadata.ManifestResources.Count > 0 ? "it has resources, which its code looks for in an assembly of its own" :
                metadata.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1)).GetMethods().Count > 0 ? "it has code that is run when it is loaded (a module initializer)" :
                attributes.Contains("System.Runtime.CompilerServices.ReferenceAssemblyAttribute") ? "it is a reference assembly, which has no code" :
                attributes.Find(static name => s_attributesOfAllCode.Contains(name)) is { } attribute ? $"it has the attribute {attribute}, which is of an assembly as a whole" :
                null;
            if (refused is not null)
            {
                throw new CompileException($"{assembly.Path} cannot be put into the program's assembly: {refused}");
            }
        }
    }

    private static EntityHandle TypeOfConstructor(MetadataReader metadata, EntityHandle constructor) => constructor.Kind == HandleKind.MemberReference
        ? metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent
        : metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();

    // ---- What a token stands for ----

    private readonly Dictionary<Definition, Definition?> _definitions = [];

    /// <summary>
    /// The type or the member that a token of one of the assemblies names, where one of them defines it; null for what
    /// other assemblies have (.NET's own). A member of a generic type is the one of the type's definition.
    /// </summary>
    private Definition? DefinitionOf(MergedAssembly from, EntityHandle handle)
    {
        if (handle.Kind is HandleKind.TypeDefinition or HandleKind.FieldDefinition or HandleKind.MethodDefinition)
        {
            return new Definition(from, handle);
        }

        var key = new Definition(from, handle);
        if (!_definitions.TryGetValue(key, out var definition))
        {
            _definitions[key] = definition = handle.Kind switch
            {
                HandleKind.TypeReference => FindType(from, (TypeReferenceHandle)handle),
                HandleKind.MemberReference => FindMember(from, (MemberReferenceHandle)handle),
                _ => null,
            };
        }

        return definition;
    }

    private Definition? FindType(MergedAssembly from, TypeReferenceHandle handle)
    {
        var reference = from.Metadata.GetTypeReference(handle);
        MergedAssembly? assembly;
        TypeDefinitionHandle enclosing = default;
        switch (reference.ResolutionScope.Kind)
        {
            case HandleKind.AssemblyReference:
                var name = from.Metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name;
                assembly = _byName.GetValueOrDefault(from.Metadata.GetString(name));
                break;
            case HandleKind.TypeReference:
                var outer = DefinitionOf(from, reference.ResolutionScope);
                assembly = outer?.Assembly;
                enclosing = (TypeDefinitionHandle)(outer?.Handle ?? default(TypeDefinitionHandle));
                break;
            default:
                assembly = null;
                break;
        }

        if (assembly is null)
        {
            return null;
        }

        var type = assembly.FindType(enclosing, from.Metadata.GetString(reference.Namespace), from.Metadata.GetString(reference.Name));
        return type.IsNil ? throw IsNotThere(from, $"the type {NameOf(from, handle)}", assembly) : new Definition(assembly, type);
    }

    private Definition? FindMember(MergedAssembly from, MemberReferenceHandle handle)
    {
        var reference = from.Metadata.GetMemberReference(handle);
        if (GenericDefinitionOf(from, reference.Parent) is not { } type)
        {
            return null;
        }

        string name = from.Metadata.GetString(reference.Name);
        byte[] signature = KeyOf(from, reference.Signature);

        // (what a type inherits may be named as its own)
        for (Definition? at = type; at is { } declaring; at = GenericDefinitionOf(declaring.Assembly, TypeOf(declaring).BaseType))
        {
            if (MemberOf(declaring, reference.GetKind(), name, signature) is { } member)
            {
                return member;
            }
        }

        throw IsNotThere(from, $"{type.Assembly.NameOf((TypeDefinitionHandle)type.Handle)}.{name} as it is used", type.Assembly);
    }

    private Definition? MemberOf(Definition type, MemberReferenceKind kind, string name, byte[] signature)
    {
        var (from, metadata) = (type.Assembly, type.Assembly.Metadata);
        bool IsIt(StringHandle itsName, BlobHandle itsSignature) =>
            metadata.StringComparer.Equals(itsName, name) && KeyOf(from, itsSignature).AsSpan().SequenceEqual(signature);

        if (kind == MemberReferenceKind.Field)
        {
            foreach (var handle in TypeOf(type).GetFields())
            {
                if (metadata.GetFieldDefinition(handle) is var field && IsIt(field.Name, field.Signature))
                {
                    return new Definition(from, handle);
                }
            }

            return null;
        }

        foreach (var handle in TypeOf(type).GetMethods())
        {
            if (metadata.GetMethodDefinition(handle) is var method && IsIt(method.Name, method.Signature))
            {
                return new Definition(from, handle);
            }
        }

        return null;
    }

    /// <summary>The definition of a type, also where its name is one with the arguments of a generic type.</summary>
    private Definition? GenericDefinitionOf(MergedAssembly from, EntityHandle type)
    {
        if (type.Kind != HandleKind.TypeSpecification)
        {
            return type.IsNil ? null : DefinitionOf(from, type);
        }

        var signature = from.Metadata.GetBlobReader(from.Metadata.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
        if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
        {
            return null;
        }

        signature.ReadByte();   // whether it is a class or a value type
        return DefinitionOf(from, signature.ReadTypeHandle());
    }

    private static CompileException IsNotThere(MergedAssembly from, string what, MergedAssembly assembly) =>
        new($"{assembly.Path} does not have {what} by {from.Path}: the two are not of one version of Rilica");

    private static TypeDefinition TypeOf(Definition type) => type.Assembly.Metadata.GetTypeDefinition((TypeDefinitionHandle)type.Handle);

    // ---- Signatures of different assemblies ----

    private readonly Dictionary<string, int> _nameNumbers = new(StringComparer.Ordinal);

    /// <summary>
    /// A signature with every type in it as the number of its name: the same for the definition of a member and for what
    /// refers to it in another assembly, whose tables have other rows for the same types.
    /// </summary>
    private byte[] KeyOf(MergedAssembly from, BlobHandle signature) => SignatureTokens.Copy(from.Metadata.GetBlobReader(signature), type => NumberOf(from, type));

    private EntityHandle NumberOf(MergedAssembly from, EntityHandle type)
    {
        string name = NameOf(from, type);
        if (!_nameNumbers.TryGetValue(name, out int number))
        {
            _nameNumbers[name] = number = _nameNumbers.Count + 1;
        }

        return MetadataTokens.TypeReferenceHandle(number);
    }

    /// <summary>
    /// The name of a type. It does not say which assembly has the type: one of .NET's may be referred to in several.
    /// </summary>
    private string NameOf(MergedAssembly from, EntityHandle type)
    {
        switch (type.Kind)
        {
            case HandleKind.TypeDefinition:
                return from.NameOf((TypeDefinitionHandle)type);
            case HandleKind.TypeReference:
                var reference = from.Metadata.GetTypeReference((TypeReferenceHandle)type);
                string name = from.Metadata.GetString(reference.Name), @namespace = from.Metadata.GetString(reference.Namespace);
                return reference.ResolutionScope.Kind == HandleKind.TypeReference ? $"{NameOf(from, reference.ResolutionScope)}+{name}" :
                    @namespace.Length == 0 ? name : $"{@namespace}.{name}";
            default:
                var specification = from.Metadata.GetTypeSpecification((TypeSpecificationHandle)type);
                return Convert.ToHexString(SignatureTokens.CopyType(from.Metadata.GetBlobReader(specification.Signature), inner => NumberOf(from, inner)));
        }
    }
}
