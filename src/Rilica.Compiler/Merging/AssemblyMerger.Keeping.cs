using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Rilica.Compiler.Merging;

// Which types and members the assembly has: all of the program's, and what those come to in the others.
internal sealed partial class AssemblyMerger
{
    private readonly HashSet<Definition> _kept = [];
    private readonly Queue<Definition> _keptToFollow = [];
    private readonly HashSet<Definition> _reached = [];

    /// <summary>The types of the other assemblies that whoever refers to the assembly sees.</summary>
    private readonly HashSet<Definition> _public = [];

    /// <summary>
    /// The types of the attributes that something kept has: the runtime makes an object of one by the names of its fields
    /// and properties.
    /// </summary>
    private readonly HashSet<Definition> _attributeTypes = [];

    /// <summary>
    /// Finds what is used, by what the code, the signatures and the attributes of what is used name. What is only looked for
    /// by its name when the program runs (reflection) is not found, unless its type is one of
    /// <paramref name="publicTypes"/>.
    /// </summary>
    private void KeepWhatIsUsed(IEnumerable<string> publicTypes)
    {
        foreach (var handle in _program.Metadata.TypeDefinitions)
        {
            Keep(new Definition(_program, handle));
            if (IsVisible(_program.Metadata.GetTypeDefinition(handle).Attributes))
            {
                PublishNamed(_program, handle);
            }
        }

        foreach (string name in publicTypes)
        {
            Publish(FindPublicType(name) ?? throw new CompileException(
                $"no assembly that is put into the program's has a public type {name}, which is to stay public: {string.Join(", ", _assemblies.Skip(1).Select(static assembly => assembly.Path))}"));
        }

        while (_keptToFollow.TryDequeue(out var definition))
        {
            var (from, metadata) = (definition.Assembly, definition.Assembly.Metadata);
            switch (definition.Handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    FollowType(from, (TypeDefinitionHandle)definition.Handle);
                    break;
                case HandleKind.FieldDefinition:
                    FollowField(from, metadata.GetFieldDefinition((FieldDefinitionHandle)definition.Handle));
                    break;
                case HandleKind.MethodDefinition:
                    FollowMethod(from, metadata.GetMethodDefinition((MethodDefinitionHandle)definition.Handle));
                    break;
                case HandleKind.PropertyDefinition:
                    var property = metadata.GetPropertyDefinition((PropertyDefinitionHandle)definition.Handle);
                    ReachSignature(from, property.Signature);
                    ReachAttributes(from, property.GetCustomAttributes());
                    break;
                case HandleKind.EventDefinition:
                    var @event = metadata.GetEventDefinition((EventDefinitionHandle)definition.Handle);
                    Reach(from, @event.Type);
                    ReachAttributes(from, @event.GetCustomAttributes());
                    break;
            }
        }
    }

    private void Keep(Definition definition)
    {
        if (_kept.Add(definition))
        {
            _keptToFollow.Enqueue(definition);
        }
    }

    /// <summary>
    /// Keeps a type with what it cannot be without: its fields, which are its size and its layout, and the methods that the
    /// runtime calls and no code names. Its other methods and its static fields are kept where something names them, and its
    /// properties and events, which no code names, where somebody sees them.
    /// </summary>
    private void FollowType(MergedAssembly from, TypeDefinitionHandle handle)
    {
        var metadata = from.Metadata;
        var type = metadata.GetTypeDefinition(handle);
        if (type.IsNested)
        {
            Keep(new Definition(from, type.GetDeclaringType()));
        }

        Reach(from, type.BaseType);
        foreach (var implementation in type.GetInterfaceImplementations().Select(metadata.GetInterfaceImplementation))
        {
            Reach(from, implementation.Interface);
            ReachAttributes(from, implementation.GetCustomAttributes());
        }

        ReachParameters(from, type.GetGenericParameters());
        ReachAttributes(from, type.GetCustomAttributes());

        // (the values of an enumeration are asked for by ToString, and the runtime makes a delegate of a function pointer)
        bool isWhole = from == _program || _attributeTypes.Contains(new Definition(from, handle)) ||
            (!type.BaseType.IsNil && NameOf(from, type.BaseType) is "System.Enum" or "System.MulticastDelegate");
        foreach (var field in type.GetFields())
        {
            if (isWhole || (metadata.GetFieldDefinition(field).Attributes & FieldAttributes.Static) == 0)
            {
                Keep(new Definition(from, field));
            }
        }

        foreach (var method in type.GetMethods())
        {
            if (isWhole || IsCalledByTheRuntime(metadata, metadata.GetMethodDefinition(method)))
            {
                Keep(new Definition(from, method));
            }
        }

        if (isWhole)
        {
            foreach (var property in type.GetProperties())
            {
                Keep(new Definition(from, property));
            }

            foreach (var @event in type.GetEvents())
            {
                Keep(new Definition(from, @event));
            }
        }

        foreach (var implementation in type.GetMethodImplementations().Select(metadata.GetMethodImplementation))
        {
            Reach(from, implementation.MethodBody);
            Reach(from, implementation.MethodDeclaration);
        }
    }

    /// <summary>
    /// Whether a method may be called although no code names it: one that is called for another type's (which is not
    /// looked into), the initializer of a type, and the constructor without arguments, which <c>new T()</c> is.
    /// </summary>
    private static bool IsCalledByTheRuntime(MetadataReader metadata, MethodDefinition method)
    {
        if ((method.Attributes & MethodAttributes.Virtual) != 0 || metadata.StringComparer.Equals(method.Name, ".cctor"))
        {
            return true;
        }

        var signature = metadata.GetBlobReader(method.Signature);
        return metadata.StringComparer.Equals(method.Name, ".ctor") && signature.ReadSignatureHeader().Kind == SignatureKind.Method && signature.ReadCompressedInteger() == 0;
    }

    private void FollowField(MergedAssembly from, FieldDefinition field)
    {
        Keep(new Definition(from, field.GetDeclaringType()));
        ReachSignature(from, field.Signature);
        ReachAttributes(from, field.GetCustomAttributes());
    }

    private void FollowMethod(MergedAssembly from, MethodDefinition method)
    {
        var metadata = from.Metadata;
        Keep(new Definition(from, method.GetDeclaringType()));
        ReachSignature(from, method.Signature);
        ReachParameters(from, method.GetGenericParameters());
        ReachAttributes(from, method.GetCustomAttributes());
        foreach (var parameter in method.GetParameters())
        {
            ReachAttributes(from, metadata.GetParameter(parameter).GetCustomAttributes());
        }

        if (from.BodyOf(method) is not { } body)
        {
            return;
        }

        if (!body.LocalSignature.IsNil)
        {
            Reach(from, body.LocalSignature);
        }

        foreach (var region in body.ExceptionRegions)
        {
            Reach(from, region.CatchType);
        }

        byte[] code = body.GetILBytes()!;
        foreach (int at in CodeTokens.In(code).Offsets)
        {
            var handle = MetadataTokens.Handle(BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(at)));
            if (handle.Kind != HandleKind.UserString)
            {
                Reach(from, (EntityHandle)handle);
            }
        }
    }

    /// <summary>Keeps what a token names, and what its own name is made of; returns the token.</summary>
    private EntityHandle Reach(MergedAssembly from, EntityHandle handle)
    {
        if (handle.IsNil || !_reached.Add(new Definition(from, handle)))
        {
            return handle;
        }

        var metadata = from.Metadata;
        switch (handle.Kind)
        {
            case HandleKind.MemberReference:
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                Reach(from, member.Parent);
                ReachSignature(from, member.Signature);
                break;
            case HandleKind.MethodSpecification:
                var method = metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                Reach(from, method.Method);
                ReachSignature(from, method.Signature);
                break;
            case HandleKind.StandaloneSignature:
                ReachSignature(from, metadata.GetStandaloneSignature((StandaloneSignatureHandle)handle).Signature);
                break;
            case HandleKind.TypeSpecification:
                SignatureTokens.CopyType(metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature), type => Reach(from, type));
                break;
        }

        if (DefinitionOf(from, handle) is { } definition)
        {
            Keep(definition);
        }

        return handle;
    }

    private void ReachSignature(MergedAssembly from, BlobHandle signature) => SignatureTokens.Copy(from.Metadata.GetBlobReader(signature), type => Reach(from, type));

    private void ReachAttributes(MergedAssembly from, CustomAttributeHandleCollection attributes)
    {
        foreach (var constructor in attributes.Select(attribute => from.Metadata.GetCustomAttribute(attribute).Constructor))
        {
            Reach(from, constructor);
            for (var type = GenericDefinitionOf(from, TypeOfConstructor(from.Metadata, constructor));
                type is { } attribute && _attributeTypes.Add(attribute);
                type = GenericDefinitionOf(attribute.Assembly, TypeOf(attribute).BaseType))
            {
                // (again where it was kept before, now with all that it has)
                _kept.Add(attribute);
                _keptToFollow.Enqueue(attribute);
            }
        }
    }

    private void ReachParameters(MergedAssembly from, GenericParameterHandleCollection parameters)
    {
        foreach (var parameter in parameters.Select(from.Metadata.GetGenericParameter))
        {
            ReachAttributes(from, parameter.GetCustomAttributes());
            foreach (var constraint in parameter.GetConstraints().Select(from.Metadata.GetGenericParameterConstraint))
            {
                Reach(from, constraint.Type);
                ReachAttributes(from, constraint.GetCustomAttributes());
            }
        }
    }

    // ---- What is seen from outside ----

    private static bool IsVisible(TypeAttributes attributes) => (attributes & TypeAttributes.VisibilityMask) is
        TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem;

    private static bool IsVisible(MethodAttributes attributes) =>
        (attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    private static bool IsVisible(FieldAttributes attributes) =>
        (attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;

    private Definition? FindPublicType(string name)
    {
        int split = name.LastIndexOf('.');
        foreach (var assembly in _assemblies.Skip(1))
        {
            var type = assembly.FindType(default, split < 0 ? "" : name[..split], name[(split + 1)..]);
            if (!type.IsNil && IsVisible(assembly.Metadata.GetTypeDefinition(type).Attributes))
            {
                return new Definition(assembly, type);
            }
        }

        return null;
    }

    /// <summary>Has a type stay as public as it was, with all of its members that are.</summary>
    private void Publish(Definition type)
    {
        if (type.Assembly == _program || !IsVisible(TypeOf(type).Attributes) || !_public.Add(type))
        {
            return;
        }

        Keep(type);
        if (TypeOf(type) is { IsNested: true } nested)
        {
            Publish(new Definition(type.Assembly, nested.GetDeclaringType()));
        }

        PublishNamed(type.Assembly, (TypeDefinitionHandle)type.Handle);
    }

    /// <summary>
    /// Has the types stay public that a public type names where it is seen: a compiler that is to call a method has to
    /// know the types of its parameters.
    /// </summary>
    private void PublishNamed(MergedAssembly from, TypeDefinitionHandle handle)
    {
        var metadata = from.Metadata;
        var type = metadata.GetTypeDefinition(handle);

        EntityHandle Named(EntityHandle named)
        {
            if (named.Kind == HandleKind.TypeSpecification)
            {
                SignatureTokens.CopyType(metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)named).Signature), Named);
            }
            else if (!named.IsNil && DefinitionOf(from, named) is { } definition)
            {
                Publish(definition);
            }

            return named;
        }

        void Parameters(GenericParameterHandleCollection parameters)
        {
            foreach (var constraint in parameters.SelectMany(parameter => metadata.GetGenericParameter(parameter).GetConstraints()))
            {
                Named(metadata.GetGenericParameterConstraint(constraint).Type);
            }
        }

        Named(type.BaseType);
        Parameters(type.GetGenericParameters());
        foreach (var implementation in type.GetInterfaceImplementations())
        {
            Named(metadata.GetInterfaceImplementation(implementation).Interface);
        }

        foreach (var field in type.GetFields())
        {
            if (metadata.GetFieldDefinition(field) is var definition && IsVisible(definition.Attributes))
            {
                Keep(new Definition(from, field));
                SignatureTokens.Copy(metadata.GetBlobReader(definition.Signature), Named);
            }
        }

        foreach (var method in type.GetMethods())
        {
            if (metadata.GetMethodDefinition(method) is var definition && IsVisible(definition.Attributes))
            {
                Keep(new Definition(from, method));
                SignatureTokens.Copy(metadata.GetBlobReader(definition.Signature), Named);
                Parameters(definition.GetGenericParameters());
            }
        }

        foreach (var nested in type.GetNestedTypes())
        {
            Publish(new Definition(from, nested));
        }

        bool IsSeen(MethodDefinitionHandle accessor) => !accessor.IsNil && IsVisible(metadata.GetMethodDefinition(accessor).Attributes);
        foreach (var property in type.GetProperties())
        {
            if (metadata.GetPropertyDefinition(property).GetAccessors() is var accessors && (IsSeen(accessors.Getter) || IsSeen(accessors.Setter)))
            {
                Keep(new Definition(from, property));
            }
        }

        foreach (var @event in type.GetEvents())
        {
            if (IsSeen(metadata.GetEventDefinition(@event).GetAccessors().Adder))
            {
                Keep(new Definition(from, @event));
            }
        }
    }
}
