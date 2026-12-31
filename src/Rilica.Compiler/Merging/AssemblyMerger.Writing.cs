using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler.Merging;

// The tables of the one assembly: every row of the others that is kept, with the tokens in it changed for the new ones.
internal sealed partial class AssemblyMerger
{
    private readonly MetadataBuilder _metadata = new();
    private readonly BlobBuilder _mappedData = new();
    private readonly BlobBuilder _code = new();

    /// <summary>The types that are written, each with the fields and methods that are.</summary>
    private readonly List<(Definition Type, List<FieldDefinitionHandle> Fields, List<MethodDefinitionHandle> Methods)> _types = [];

    /// <summary>The rows that the types and members have in the one assembly.</summary>
    private readonly Dictionary<Definition, EntityHandle> _rows = [];

    // The type parameters, whose table is in the order of their owners and not in the one in which these are written
    private readonly List<(EntityHandle Owner, MergedAssembly From, GenericParameterHandle Parameter)> _typeParameters = [];

    private MergeSummary Write(Stream output, IEnumerable<(string Name, byte[] Content)> resources, byte[]? programSymbols, SymbolsOutput? symbols)
    {
        AssignRows();

        var mvid = _metadata.ReserveGuid();
        var assembly = _program.Metadata.GetAssemblyDefinition();
        _metadata.AddModule(0, String(_program, _program.Metadata.GetModuleDefinition().Name), mvid.Handle, default, default);
        var handle = _metadata.AddAssembly(
            String(_program, assembly.Name), assembly.Version, String(_program, assembly.Culture), Blob(_program, assembly.PublicKey), assembly.Flags, assembly.HashAlgorithm);

        // First, and all of them: the PDB has the rows of those that are of the locals of the program's methods
        for (int row = 1; row <= _program.Metadata.GetTableRowCount(TableIndex.StandAloneSig); row++)
        {
            var signature = new Definition(_program, MetadataTokens.StandaloneSignatureHandle(row));
            _rows[signature] = signature.Handle;
            Expect(signature, Map(_program, signature.Handle));
        }

        AddAttributes(_program, assembly.GetCustomAttributes(), handle);
        AddVersions(handle);

        var bodies = new MethodBodyStreamEncoder(_code);
        foreach (var (type, fields, methods) in _types)
        {
            AddType(type, fields, methods);
            fields.ForEach(field => AddField(type.Assembly, field));
            methods.ForEach(method => AddMethod(type.Assembly, method, bodies));
            AddProperties(type);
            AddEvents(type);
        }

        AddTypeParameters();

        var debugDirectory = programSymbols is null || symbols is null ? null : WriteSymbols(programSymbols, symbols);
        AssemblyImage.Write(_metadata, mvid, _code, _mappedData, AddResources(resources), debugDirectory, _program.EntryPoint, output);

        var added = _types.Where(type => type.Type.Assembly != _program).ToList();
        return new(added.Count, added.Sum(static type => type.Methods.Count), [.. _references.Keys.Order(StringComparer.Ordinal)]);
    }

    private BlobBuilder? AddResources(IEnumerable<(string Name, byte[] Content)> resources)
    {
        BlobBuilder? contents = null;
        foreach (var (name, content) in resources)
        {
            contents ??= new BlobBuilder();
            contents.Align(8);
            _metadata.AddManifestResource(ManifestResourceAttributes.Public, _metadata.GetOrAddString(name), default, (uint)contents.Count);
            contents.WriteInt32(content.Length);
            contents.WriteBytes(content);
        }

        return contents;
    }

    /// <summary>The row that a table gets next.</summary>
    private int NextRow(TableIndex table) => _metadata.GetRowCount(table) + 1;

    private void AssignRows()
    {
        int types = 0, fields = 0, methods = 0;
        foreach (var assembly in _assemblies)
        {
            // (a type is after the one that it is inside of, as it has to be)
            foreach (var handle in assembly.Metadata.TypeDefinitions)
            {
                var type = new Definition(assembly, handle);
                if (!_kept.Contains(type))
                {
                    continue;
                }

                var definition = TypeOf(type);
                var keptFields = definition.GetFields().Where(field => _kept.Contains(new Definition(assembly, field))).ToList();
                var keptMethods = definition.GetMethods().Where(method => _kept.Contains(new Definition(assembly, method))).ToList();
                _types.Add((type, keptFields, keptMethods));
                _rows[type] = MetadataTokens.TypeDefinitionHandle(++types);
                keptFields.ForEach(field => _rows[new Definition(assembly, field)] = MetadataTokens.FieldDefinitionHandle(++fields));
                keptMethods.ForEach(method => _rows[new Definition(assembly, method)] = MetadataTokens.MethodDefinitionHandle(++methods));
            }
        }
    }

    /// <summary>
    /// Has the assembly say which versions of the others are in it (<c>AssemblyMetadata("Rilica.Runtime", "0.1.0+...")</c>):
    /// nothing else tells it any more, and a program is to be made again to get what was changed in them.
    /// </summary>
    private void AddVersions(AssemblyDefinitionHandle parent)
    {
        foreach (var other in _assemblies.Skip(1).Where(assembly => _types.Exists(type => type.Type.Assembly == assembly)))
        {
            var constructor = _metadata.AddMemberReference(
                GetTypeReference(FrameworkOf(_program), "System.Reflection", nameof(AssemblyMetadataAttribute)),
                _metadata.GetOrAddString(".ctor"),
                _metadata.GetOrAddBlob(Signature.Method(SigType.Void, [SigType.String, SigType.String], hasThis: true)));
            var value = new BlobBuilder();
            value.WriteUInt16(1);
            value.WriteSerializedString(other.Name);
            value.WriteSerializedString(VersionOf(other));
            value.WriteUInt16(0);
            _metadata.AddCustomAttribute(parent, constructor, _metadata.GetOrAddBlob(value));
        }
    }

    /// <summary>The assembly of .NET's that <c>System.Object</c> is in for one of the assemblies.</summary>
    private EntityHandle FrameworkOf(MergedAssembly from)
    {
        var metadata = from.Metadata;
        var root = metadata.TypeReferences.Select(metadata.GetTypeReference).First(
            type => metadata.StringComparer.Equals(type.Name, "Object") && metadata.StringComparer.Equals(type.Namespace, "System"));
        return Map(from, root.ResolutionScope);
    }

    private string VersionOf(MergedAssembly assembly)
    {
        var metadata = assembly.Metadata;
        var definition = metadata.GetAssemblyDefinition();
        foreach (var attribute in definition.GetCustomAttributes().Select(metadata.GetCustomAttribute))
        {
            if (NameOf(assembly, TypeOfConstructor(metadata, attribute.Constructor)) == "System.Reflection.AssemblyInformationalVersionAttribute")
            {
                var value = metadata.GetBlobReader(attribute.Value);
                value.ReadUInt16();
                return value.ReadSerializedString() ?? "";
            }
        }

        return definition.Version.ToString();
    }

    // ---- The rows ----

    private readonly HashSet<(string Namespace, string Name)> _names = [];

    private void AddType(Definition type, List<FieldDefinitionHandle> fields, List<MethodDefinitionHandle> methods)
    {
        var (from, metadata) = (type.Assembly, type.Assembly.Metadata);
        var definition = TypeOf(type);
        string name = metadata.GetString(definition.Name), @namespace = metadata.GetString(definition.Namespace);
        var attributes = definition.Attributes;
        if (!definition.IsNested)
        {
            if (from != _program && !_public.Contains(type))
            {
                attributes &= ~TypeAttributes.VisibilityMask;
            }

            // What the C# compiler makes for itself has the same name in each assembly
            if (!_names.Add((@namespace, name)))
            {
                if (from == _program)
                {
                    // (the program's types come first: both are its own, and one is a class that somebody has asked for)
                    string fullName = @namespace.Length == 0 ? name : $"{@namespace}.{name}";
                    throw new CompileException($"the program cannot have a class {fullName}, since the compiler makes one of that name for itself: choose another name, or another namespace for what the compiler makes");
                }

                name = $"{name}#{from.Name}";
                _names.Add((@namespace, name));
            }
        }

        var handle = _metadata.AddTypeDefinition(
            attributes,
            _metadata.GetOrAddString(@namespace),
            _metadata.GetOrAddString(name),
            Map(from, definition.BaseType),
            MetadataTokens.FieldDefinitionHandle(NextRow(TableIndex.Field)),
            MetadataTokens.MethodDefinitionHandle(NextRow(TableIndex.MethodDef)));
        Expect(type, handle);

        if (definition.GetLayout() is { IsDefault: false } layout)
        {
            _metadata.AddTypeLayout(handle, (ushort)layout.PackingSize, (uint)layout.Size);
        }

        if (definition.IsNested)
        {
            _metadata.AddNestedType(handle, (TypeDefinitionHandle)_rows[new Definition(from, definition.GetDeclaringType())]);
        }

        foreach (var implementation in definition.GetInterfaceImplementations().Select(metadata.GetInterfaceImplementation))
        {
            var row = _metadata.AddInterfaceImplementation(handle, Map(from, implementation.Interface));
            AddAttributes(from, implementation.GetCustomAttributes(), row);
        }

        foreach (var implementation in definition.GetMethodImplementations().Select(metadata.GetMethodImplementation))
        {
            _metadata.AddMethodImplementation(handle, Map(from, implementation.MethodBody), Map(from, implementation.MethodDeclaration));
        }

        AddTypeParameters(from, definition.GetGenericParameters(), handle);
        AddAttributes(from, definition.GetCustomAttributes(), handle);
    }

    private void AddField(MergedAssembly from, FieldDefinitionHandle field)
    {
        var metadata = from.Metadata;
        var definition = metadata.GetFieldDefinition(field);
        var handle = _metadata.AddFieldDefinition(definition.Attributes, String(from, definition.Name), MapSignature(from, definition.Signature));
        Expect(new Definition(from, field), handle);

        AddConstant(from, definition.GetDefaultValue(), handle);
        AddAttributes(from, definition.GetCustomAttributes(), handle);
        if (definition.GetOffset() is >= 0 and var offset)
        {
            _metadata.AddFieldLayout(handle, offset);
        }

        if (!definition.GetMarshallingDescriptor().IsNil)
        {
            _metadata.AddMarshallingDescriptor(handle, Blob(from, definition.GetMarshallingDescriptor()));
        }

        if ((definition.Attributes & FieldAttributes.HasFieldRVA) != 0)
        {
            _mappedData.Align(8);
            _metadata.AddFieldRelativeVirtualAddress(handle, _mappedData.Count);
            int size = SizeOf(metadata, definition);
            _mappedData.WriteBytes(from.DataAt(definition.GetRelativeVirtualAddress(), size).ReadBytes(size));
        }
    }

    /// <summary>The size of a field whose content the assembly's file has: that of a number, or what its type says of itself.</summary>
    private static int SizeOf(MetadataReader metadata, FieldDefinition field)
    {
        var signature = metadata.GetBlobReader(field.Signature);
        signature.ReadSignatureHeader();
        byte code = signature.ReadByte();
        return code switch
        {
            (byte)SignatureTypeCode.Boolean or (byte)SignatureTypeCode.SByte or (byte)SignatureTypeCode.Byte => 1,
            (byte)SignatureTypeCode.Char or (byte)SignatureTypeCode.Int16 or (byte)SignatureTypeCode.UInt16 => 2,
            (byte)SignatureTypeCode.Int32 or (byte)SignatureTypeCode.UInt32 or (byte)SignatureTypeCode.Single => 4,
            (byte)SignatureTypeCode.Int64 or (byte)SignatureTypeCode.UInt64 or (byte)SignatureTypeCode.Double => 8,
            (byte)SignatureTypeKind.ValueType when signature.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition } type =>
                metadata.GetTypeDefinition((TypeDefinitionHandle)type).GetLayout().Size,
            _ => throw new CompileException($"the size of the field {metadata.GetString(field.Name)}, whose content is in an assembly's file, is not known"),
        };
    }

    private void AddMethod(MergedAssembly from, MethodDefinitionHandle method, MethodBodyStreamEncoder bodies)
    {
        var metadata = from.Metadata;
        var definition = metadata.GetMethodDefinition(method);
        var handle = _metadata.AddMethodDefinition(
            definition.Attributes,
            definition.ImplAttributes,
            String(from, definition.Name),
            MapSignature(from, definition.Signature),
            AddBody(from, definition, bodies),
            MetadataTokens.ParameterHandle(NextRow(TableIndex.Param)));
        Expect(new Definition(from, method), handle);

        foreach (var parameter in definition.GetParameters().Select(metadata.GetParameter))
        {
            var row = _metadata.AddParameter(parameter.Attributes, String(from, parameter.Name), parameter.SequenceNumber);
            AddConstant(from, parameter.GetDefaultValue(), row);
            AddAttributes(from, parameter.GetCustomAttributes(), row);
            if (!parameter.GetMarshallingDescriptor().IsNil)
            {
                _metadata.AddMarshallingDescriptor(row, Blob(from, parameter.GetMarshallingDescriptor()));
            }
        }

        if ((definition.Attributes & MethodAttributes.PinvokeImpl) != 0 && definition.GetImport() is { Module.IsNil: false } import)
        {
            _metadata.AddMethodImport(handle, import.Attributes, String(from, import.Name), (ModuleReferenceHandle)Map(from, import.Module));
        }

        AddTypeParameters(from, definition.GetGenericParameters(), handle);
        AddAttributes(from, definition.GetCustomAttributes(), handle);
    }

    /// <summary>Copies the code of a method, and returns the place that it has.</summary>
    private int AddBody(MergedAssembly from, MethodDefinition method, MethodBodyStreamEncoder bodies)
    {
        if (from.BodyOf(method) is not { } body)
        {
            return -1;
        }

        byte[] code = body.GetILBytes()!;
        var (offsets, hasLocalloc) = CodeTokens.In(code);
        foreach (int at in offsets)
        {
            var token = code.AsSpan(at, 4);
            var handle = MetadataTokens.Handle(BinaryPrimitives.ReadInt32LittleEndian(token));
            BinaryPrimitives.WriteInt32LittleEndian(token, MetadataTokens.GetToken(handle.Kind == HandleKind.UserString
                ? _metadata.GetOrAddUserString(from.Metadata.GetUserString((UserStringHandle)handle))
                : Map(from, (EntityHandle)handle)));
        }

        var regions = body.ExceptionRegions;
        bool small = ExceptionRegionEncoder.IsSmallRegionCount(regions.Length) && regions.All(static region =>
            ExceptionRegionEncoder.IsSmallExceptionRegion(region.TryOffset, region.TryLength) &&
            ExceptionRegionEncoder.IsSmallExceptionRegion(region.HandlerOffset, region.HandlerLength));
        var encoded = bodies.AddMethodBody(
            code.Length,
            body.MaxStack,
            regions.Length,
            small,
            (StandaloneSignatureHandle)Map(from, body.LocalSignature),
            body.LocalVariablesInitialized ? MethodBodyAttributes.InitLocals : MethodBodyAttributes.None,
            hasLocalloc);
        new BlobWriter(encoded.Instructions).WriteBytes(code);
        foreach (var region in regions)
        {
            encoded.ExceptionRegions.Add(
                region.Kind, region.TryOffset, region.TryLength, region.HandlerOffset, region.HandlerLength, Map(from, region.CatchType), region.FilterOffset);
        }

        return encoded.Offset;
    }

    private void AddProperties(Definition type)
    {
        var (from, metadata) = (type.Assembly, type.Assembly.Metadata);
        int first = NextRow(TableIndex.Property);
        foreach (var property in TypeOf(type).GetProperties().Where(property => _kept.Contains(new Definition(from, property))).Select(metadata.GetPropertyDefinition))
        {
            var accessors = property.GetAccessors();
            var handle = _metadata.AddProperty(property.Attributes, String(from, property.Name), MapSignature(from, property.Signature));
            AddAttributes(from, property.GetCustomAttributes(), handle);
            AddAccessor(from, handle, MethodSemanticsAttributes.Getter, accessors.Getter);
            AddAccessor(from, handle, MethodSemanticsAttributes.Setter, accessors.Setter);
        }

        if (NextRow(TableIndex.Property) > first)
        {
            _metadata.AddPropertyMap((TypeDefinitionHandle)_rows[type], MetadataTokens.PropertyDefinitionHandle(first));
        }
    }

    private void AddEvents(Definition type)
    {
        var (from, metadata) = (type.Assembly, type.Assembly.Metadata);
        int first = NextRow(TableIndex.Event);
        foreach (var @event in TypeOf(type).GetEvents().Where(@event => _kept.Contains(new Definition(from, @event))).Select(metadata.GetEventDefinition))
        {
            var accessors = @event.GetAccessors();
            var handle = _metadata.AddEvent(@event.Attributes, String(from, @event.Name), Map(from, @event.Type));
            AddAttributes(from, @event.GetCustomAttributes(), handle);
            AddAccessor(from, handle, MethodSemanticsAttributes.Adder, accessors.Adder);
            AddAccessor(from, handle, MethodSemanticsAttributes.Remover, accessors.Remover);
            AddAccessor(from, handle, MethodSemanticsAttributes.Raiser, accessors.Raiser);
        }

        if (NextRow(TableIndex.Event) > first)
        {
            _metadata.AddEventMap((TypeDefinitionHandle)_rows[type], MetadataTokens.EventDefinitionHandle(first));
        }
    }

    private void AddAccessor(MergedAssembly from, EntityHandle member, MethodSemanticsAttributes semantics, MethodDefinitionHandle accessor)
    {
        if (_rows.TryGetValue(new Definition(from, accessor), out var method))
        {
            _metadata.AddMethodSemantics(member, semantics, (MethodDefinitionHandle)method);
        }
    }

    private void AddTypeParameters(MergedAssembly from, GenericParameterHandleCollection parameters, EntityHandle owner) =>
        _typeParameters.AddRange(parameters.Select(parameter => (owner, from, parameter)));

    private void AddTypeParameters()
    {
        foreach (var (owner, from, parameter) in _typeParameters.OrderBy(static parameter => CodedIndex.TypeOrMethodDef(parameter.Owner)))
        {
            var definition = from.Metadata.GetGenericParameter(parameter);
            var handle = _metadata.AddGenericParameter(owner, definition.Attributes, String(from, definition.Name), definition.Index);
            AddAttributes(from, definition.GetCustomAttributes(), handle);
            foreach (var constraint in definition.GetConstraints().Select(from.Metadata.GetGenericParameterConstraint))
            {
                var row = _metadata.AddGenericParameterConstraint(handle, Map(from, constraint.Type));
                AddAttributes(from, constraint.GetCustomAttributes(), row);
            }
        }
    }

    private void AddAttributes(MergedAssembly from, CustomAttributeHandleCollection attributes, EntityHandle parent)
    {
        foreach (var attribute in attributes.Select(from.Metadata.GetCustomAttribute))
        {
            _metadata.AddCustomAttribute(parent, Map(from, attribute.Constructor), Blob(from, attribute.Value));
        }
    }

    private void AddConstant(MergedAssembly from, ConstantHandle constant, EntityHandle parent)
    {
        if (!constant.IsNil)
        {
            var value = from.Metadata.GetConstant(constant);
            _metadata.AddConstant(parent, from.Metadata.GetBlobReader(value.Value).ReadConstant(value.TypeCode));
        }
    }

    private void Expect(Definition definition, EntityHandle row)
    {
        if (_rows[definition] != row)
        {
            throw new InvalidOperationException($"a {definition.Handle.Kind} is not at the row that its token names");
        }
    }

    // ---- The tokens ----

    private readonly Dictionary<Definition, EntityHandle> _mapped = [];
    private readonly Dictionary<string, AssemblyReferenceHandle> _references = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<StringHandle, EntityHandle> _modules = [];
    private readonly Dictionary<(EntityHandle Scope, StringHandle Namespace, StringHandle Name), EntityHandle> _typeReferences = [];
    private readonly Dictionary<(EntityHandle Parent, StringHandle Name, BlobHandle Signature), EntityHandle> _memberReferences = [];
    private readonly Dictionary<(EntityHandle Method, BlobHandle Arguments), EntityHandle> _methodSpecifications = [];
    private readonly Dictionary<BlobHandle, EntityHandle> _typeSpecifications = [];
    private readonly Dictionary<BlobHandle, EntityHandle> _standaloneSignatures = [];

    /// <summary>What a token of one of the assemblies is in the one that is written.</summary>
    private EntityHandle Map(MergedAssembly from, EntityHandle handle)
    {
        if (handle.IsNil)
        {
            return handle;
        }

        var key = new Definition(from, handle);
        if (!_mapped.TryGetValue(key, out var mapped))
        {
            _mapped[key] = mapped = MapAnew(from, handle);
        }

        return mapped;
    }

    private EntityHandle MapAnew(MergedAssembly from, EntityHandle handle)
    {
        var metadata = from.Metadata;
        switch (handle.Kind)
        {
            // (a member of a generic type with its arguments is named by that type, and so by a reference)
            case HandleKind.MemberReference when metadata.GetMemberReference((MemberReferenceHandle)handle).Parent.Kind != HandleKind.TypeSpecification && DefinitionOf(from, handle) is { } member:
                return _rows[member];
            case HandleKind.MemberReference:
                var reference = metadata.GetMemberReference((MemberReferenceHandle)handle);
                var (parent, name, signature) = (Map(from, reference.Parent), String(from, reference.Name), MapSignature(from, reference.Signature));
                return GetOrAdd(_memberReferences, (parent, name, signature), () => _metadata.AddMemberReference(parent, name, signature));

            case HandleKind.TypeDefinition or HandleKind.FieldDefinition or HandleKind.MethodDefinition or HandleKind.TypeReference when DefinitionOf(from, handle) is { } definition:
                return _rows[definition];
            case HandleKind.TypeReference:
                var type = metadata.GetTypeReference((TypeReferenceHandle)handle);
                return GetTypeReference(Map(from, type.ResolutionScope), metadata.GetString(type.Namespace), metadata.GetString(type.Name));
            case HandleKind.AssemblyReference:
                return MapAssembly(from, metadata.GetAssemblyReference((AssemblyReferenceHandle)handle));
            case HandleKind.ModuleReference:
                var module = String(from, metadata.GetModuleReference((ModuleReferenceHandle)handle).Name);
                return GetOrAdd(_modules, module, () => _metadata.AddModuleReference(module));

            case HandleKind.TypeSpecification:
                var specification = metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature;
                var named = _metadata.GetOrAddBlob(SignatureTokens.CopyType(metadata.GetBlobReader(specification), inner => Map(from, inner)));
                return GetOrAdd(_typeSpecifications, named, () => _metadata.AddTypeSpecification(named));
            case HandleKind.MethodSpecification:
                var generic = metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                var (method, arguments) = (Map(from, generic.Method), MapSignature(from, generic.Signature));
                return GetOrAdd(_methodSpecifications, (method, arguments), () => _metadata.AddMethodSpecification(method, arguments));
            case HandleKind.StandaloneSignature:
                var standalone = MapSignature(from, metadata.GetStandaloneSignature((StandaloneSignatureHandle)handle).Signature);
                return GetOrAdd(_standaloneSignatures, standalone, () => _metadata.AddStandaloneSignature(standalone));
            default:
                throw new CompileException($"{from.Path} has a token of the kind {handle.Kind}, which cannot be put into another assembly");
        }
    }

    private static EntityHandle GetOrAdd<TKey>(Dictionary<TKey, EntityHandle> rows, TKey key, Func<EntityHandle> add)
        where TKey : notnull
    {
        if (!rows.TryGetValue(key, out var handle))
        {
            rows[key] = handle = add();
        }

        return handle;
    }

    private EntityHandle GetTypeReference(EntityHandle scope, string @namespace, string name)
    {
        var (n, t) = (_metadata.GetOrAddString(@namespace), _metadata.GetOrAddString(name));
        return GetOrAdd(_typeReferences, (scope, n, t), () => _metadata.AddTypeReference(scope, n, t));
    }

    /// <summary>One reference to each assembly, to the latest version that one of the assemblies was made for.</summary>
    private AssemblyReferenceHandle MapAssembly(MergedAssembly from, AssemblyReference reference)
    {
        string name = from.Metadata.GetString(reference.Name);
        if (!_references.TryGetValue(name, out var handle))
        {
            var latest = _assemblies
                .SelectMany(static assembly => assembly.Metadata.AssemblyReferences.Select(assembly.Metadata.GetAssemblyReference)
                    .Select(reference => (Name: assembly.Metadata.GetString(reference.Name), reference.Version)))
                .Where(other => other.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Max(static other => other.Version)!;
            _references[name] = handle = _metadata.AddAssemblyReference(
                _metadata.GetOrAddString(name), latest, String(from, reference.Culture), Blob(from, reference.PublicKeyOrToken), reference.Flags, default);
        }

        return handle;
    }

    private BlobHandle MapSignature(MergedAssembly from, BlobHandle signature) =>
        _metadata.GetOrAddBlob(SignatureTokens.Copy(from.Metadata.GetBlobReader(signature), type => Map(from, type)));

    private StringHandle String(MergedAssembly from, StringHandle handle) => handle.IsNil ? default : _metadata.GetOrAddString(from.Metadata.GetString(handle));

    private BlobHandle Blob(MergedAssembly from, BlobHandle handle) => handle.IsNil ? default : _metadata.GetOrAddBlob(from.Metadata.GetBlobBytes(handle));

    // ---- The lines of the source ----

    /// <summary>
    /// The PDB of the program's assembly for the one that is written: the program's methods have the rows that they had, and
    /// so have the signatures of their locals, so its rows are right as they are. The others' methods have no lines.
    /// </summary>
    private DebugDirectoryBuilder WriteSymbols(byte[] programSymbols, SymbolsOutput symbols)
    {
        using var provider = MetadataReaderProvider.FromPortablePdbImage([.. programSymbols]);
        var program = provider.GetMetadataReader();
        var pdb = new MetadataBuilder();
        foreach (var document in program.Documents.Select(program.GetDocument))
        {
            pdb.AddDocument(pdb.GetOrAddDocumentName(program.GetString(document.Name)), default, default, pdb.GetOrAddGuid(program.GetGuid(document.Language)));
        }

        foreach (var method in program.MethodDebugInformation.Select(program.GetMethodDebugInformation))
        {
            pdb.AddMethodDebugInformation(method.Document, method.SequencePointsBlob.IsNil ? default : pdb.GetOrAddBlob(program.GetBlobBytes(method.SequencePointsBlob)));
        }

        for (int row = program.MethodDebugInformation.Count; row < _metadata.GetRowCount(TableIndex.MethodDef); row++)
        {
            pdb.AddMethodDebugInformation(default, default);
        }

        return AssemblyImage.WriteSymbols(pdb, _metadata, symbols);
    }
}
