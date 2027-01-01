using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Rilica.Compiler.Emit;

internal sealed class TypeDef
{
    public required string Namespace { get; init; }
    public required string Name { get; init; }
    public required TypeAttributes Attributes { get; init; }
    public EntityHandle BaseType { get; init; }

    /// <summary>The size of an explicit layout in bytes, or -1.</summary>
    public int LayoutSize { get; init; } = -1;

    /// <summary>
    /// The greatest alignment that a type of <see cref="LayoutSize"/> has, or 0 for the runtime's default. The runtime makes the size a multiple
    /// of the alignment, so that a type which is only a size has 1.
    /// </summary>
    public int LayoutPack { get; init; } = 1;

    /// <summary>The constructor of an attribute that the type has, and the number that is its one argument, or null for none; or null.</summary>
    public (EntityHandle Constructor, int? Argument)? Attribute { get; set; }

    public List<FieldDef> Fields { get; } = [];
    public List<MethodDef> Methods { get; } = [];
    public List<PropertyDef> Properties { get; } = [];
    public TypeDefinitionHandle Handle { get; set; }
}

/// <summary>A property that is read by a method of its type.</summary>
internal sealed class PropertyDef
{
    public required string Name { get; init; }
    public required byte[] Signature { get; init; }
    public required MethodDef Getter { get; init; }
}

internal sealed class FieldDef
{
    public required string Name { get; init; }
    public required FieldAttributes Attributes { get; init; }
    public required byte[] Signature { get; init; }

    /// <summary>Where the field is in a type of an explicit layout, or -1.</summary>
    public int Offset { get; init; } = -1;

    /// <summary>The value of a literal field. It may be set until the assembly is written.</summary>
    public object? Constant { get; set; }

    /// <summary>The bytes of a field whose content is part of the image (a field with an RVA).</summary>
    public byte[]? Data { get; init; }

    /// <summary>The constructor of an attribute that the field has, one without arguments; nil for none.</summary>
    public EntityHandle Attribute { get; set; }

    public FieldDefinitionHandle Handle { get; set; }
    public int Token => MetadataTokens.GetToken(Handle);
}

/// <summary>A parameter as whoever calls the method by a compiler of .NET's sees it.</summary>
/// <param name="IsOptional">Whether it may be left out, and is null or all zeros then.</param>
/// <param name="Attribute">The constructor of an attribute that the parameter has, one without arguments; nil for none.</param>
internal readonly record struct ParameterDef(string Name, bool IsOptional = false, EntityHandle Attribute = default);

internal sealed class MethodDef
{
    public required string Name { get; init; }
    public required MethodAttributes Attributes { get; init; }
    public MethodImplAttributes ImplAttributes { get; set; } = MethodImplAttributes.IL | MethodImplAttributes.Managed;
    public required byte[] Signature { get; init; }

    /// <summary>The names of all parameters, or nothing for a method whose parameters have none.</summary>
    public IReadOnlyList<ParameterDef> Parameters { get; init; } = [];

    public ILBody? Body { get; set; }
    public byte[]? LocalsSignature { get; set; }

    /// <summary>How many locals <see cref="LocalsSignature"/> has.</summary>
    public int LocalCount { get; set; }

    /// <summary>
    /// Whether the locals are zero when the method is entered. They are not unless this says so: the code writes
    /// every local before it reads it, and a method is not made to clear what it will write.
    /// </summary>
    public bool InitLocals { get; set; }

    /// <summary>
    /// Which line of the source the code is from, from each of these offsets on, in the order of the code; null for
    /// a method that is of no source.
    /// </summary>
    public SequencePoint[]? SequencePoints { get; set; }

    public MethodDefinitionHandle Handle { get; set; }
    public int Token => MetadataTokens.GetToken(Handle);
}

/// <summary>
/// A place in a method's code from which on the code is of a line of a file of the source, or of no line (a null
/// document): a sequence point of a Portable PDB.
/// </summary>
/// <param name="Offset">The offset in the method's code.</param>
/// <param name="Document">The path of the file, or null for code that is of no line.</param>
/// <param name="Line">The line, from 1.</param>
/// <param name="Column">The column, from 1.</param>
internal readonly record struct SequencePoint(int Offset, string? Document, int Line, int Column);

/// <summary>Where the lines of the source are written to, as a Portable PDB.</summary>
/// <param name="FileName">The name of the PDB's file, which the assembly names.</param>
/// <param name="Output">The stream the PDB is written to, or null: it is put into the assembly's own file.</param>
internal sealed record SymbolsOutput(string FileName, Stream? Output)
{
    /// <summary>What was written, for the log.</summary>
    public int Methods { get; set; }
    public int Points { get; set; }
    public int Documents { get; set; }
    public int Bytes { get; set; }
}

/// <summary>
/// Writes an assembly with System.Reflection.Metadata. Types, fields and methods are declared first, so that every
/// one has its token before any code is generated; the code of a method can then name any other.
/// </summary>
/// <remarks>
/// Reflection.Emit is not used: it needs a runtime that can load what it references, and the tool is meant to be
/// compiled ahead of time. Here a reference is a name and a signature.
/// </remarks>
internal sealed class AssemblyWriter
{
    private readonly MetadataBuilder _metadata = new();
    private readonly List<TypeDef> _types = [];
    private readonly List<TypeDef> _lateTypes = [];
    private readonly string _name;
    private readonly Version _version;
    private readonly Lock _lock = new();

    private readonly Dictionary<(EntityHandle, string, string), TypeReferenceHandle> _typeReferences = [];
    private readonly Dictionary<(EntityHandle, string, string), MemberReferenceHandle> _memberReferences = [];
    private readonly Dictionary<string, int> _standaloneSignatures = new(StringComparer.Ordinal);
    private readonly Dictionary<(int, string), int> _methodSpecifications = [];
    private readonly Dictionary<string, TypeSpecificationHandle> _typeSpecifications = new(StringComparer.Ordinal);
    private readonly List<(string Name, byte[] Content)> _resources = [];
    private readonly List<(EntityHandle Constructor, string Key, string Value)> _assemblyMetadata = [];
    private readonly Dictionary<string, int> _userStrings = new(StringComparer.Ordinal);
    private bool _handlesAssigned;

    /// <summary>What an attribute without arguments has: a prolog, and the number of its named arguments.</summary>
    private static readonly byte[] s_noArguments = [1, 0, 0, 0];

    private int _nextMethodRow;

    public AssemblyWriter(string name, Version version)
    {
        _name = name;
        _version = version;
    }

    public AssemblyReferenceHandle AddAssemblyReference(string name, Version version, ImmutableArray<byte> publicKeyToken = default) =>
        _metadata.AddAssemblyReference(
            _metadata.GetOrAddString(name),
            version,
            default,
            publicKeyToken.IsDefaultOrEmpty ? default : _metadata.GetOrAddBlob(publicKeyToken),
            default,
            default);

    public TypeReferenceHandle GetTypeReference(EntityHandle scope, string @namespace, string name)
    {
        lock (_lock)
        {
            var key = (scope, @namespace, name);
            if (!_typeReferences.TryGetValue(key, out var handle))
            {
                handle = _metadata.AddTypeReference(scope, _metadata.GetOrAddString(@namespace), _metadata.GetOrAddString(name));
                _typeReferences[key] = handle;
            }

            return handle;
        }
    }

    /// <summary>A reference to a method or a field of another type, by its name and signature.</summary>
    public int GetMemberReference(EntityHandle parent, string name, byte[] signature)
    {
        lock (_lock)
        {
            var key = (parent, name, Convert.ToHexString(signature));
            if (!_memberReferences.TryGetValue(key, out var handle))
            {
                handle = _metadata.AddMemberReference(parent, _metadata.GetOrAddString(name), _metadata.GetOrAddBlob(signature));
                _memberReferences[key] = handle;
            }

            return MetadataTokens.GetToken(handle);
        }
    }

    /// <summary>A generic method with the types it is called with, for a call of it.</summary>
    public int GetMethodSpecification(int method, IReadOnlyList<SigType> arguments)
    {
        lock (_lock)
        {
            byte[] signature = Signature.MethodArguments(arguments);
            var key = (method, Convert.ToHexString(signature));
            if (!_methodSpecifications.TryGetValue(key, out int token))
            {
                token = MetadataTokens.GetToken(
                    _metadata.AddMethodSpecification(MetadataTokens.EntityHandle(method), _metadata.GetOrAddBlob(signature)));
                _methodSpecifications[key] = token;
            }

            return token;
        }
    }

    /// <summary>A type that only a signature can name (a generic type with its arguments), for a token or a member's parent.</summary>
    public TypeSpecificationHandle GetTypeSpecification(SigType type)
    {
        lock (_lock)
        {
            byte[] signature = Signature.Type(type);
            string key = Convert.ToHexString(signature);
            if (!_typeSpecifications.TryGetValue(key, out var handle))
            {
                _typeSpecifications[key] = handle = _metadata.AddTypeSpecification(_metadata.GetOrAddBlob(signature));
            }

            return handle;
        }
    }

    /// <summary>
    /// Adds <c>[assembly: AssemblyMetadata(key, value)]</c>: what the assembly says of itself to whatever reads it.
    /// </summary>
    /// <param name="framework">The reference to the assembly that has the attribute (<c>System.Runtime</c>).</param>
    public void AddAssemblyMetadata(AssemblyReferenceHandle framework, string key, string value)
    {
        var attribute = GetTypeReference(framework, "System.Reflection", "AssemblyMetadataAttribute");
        int constructor = GetMemberReference(attribute, ".ctor", Signature.Method(SigType.Void, [SigType.String, SigType.String], hasThis: true));
        _assemblyMetadata.Add((MetadataTokens.EntityHandle(constructor), key, value));
    }

    /// <summary>Makes a type with one field as many of it, one after another (<c>[InlineArray(count)]</c>).</summary>
    /// <param name="framework">The reference to the assembly that has the attribute (<c>System.Runtime</c>).</param>
    public void MakeInlineArray(AssemblyReferenceHandle framework, TypeDef type, int count)
    {
        var attribute = GetTypeReference(framework, "System.Runtime.CompilerServices", "InlineArrayAttribute");
        type.Attribute = (MetadataTokens.EntityHandle(GetMemberReference(attribute, ".ctor", Signature.Method(SigType.Void, [SigType.Int32], hasThis: true))), count);
    }

    /// <summary>Makes a structure one that C# has as <c>readonly struct</c>.</summary>
    /// <param name="framework">The reference to the assembly that has the attribute (<c>System.Runtime</c>).</param>
    /// <param name="type">The structure.</param>
    public void MakeReadOnly(AssemblyReferenceHandle framework, TypeDef type)
    {
        var attribute = GetTypeReference(framework, "System.Runtime.CompilerServices", "IsReadOnlyAttribute");
        type.Attribute = (MetadataTokens.EntityHandle(GetMemberReference(attribute, ".ctor", Signature.Method(SigType.Void, [], hasThis: true))), null);
    }

    /// <summary>Makes a static field one that each thread has for itself, zero at first (<see cref="ThreadStaticAttribute"/>).</summary>
    /// <param name="framework">The reference to the assembly that has the attribute (<c>System.Runtime</c>).</param>
    /// <param name="field">The field.</param>
    public void MakeThreadStatic(AssemblyReferenceHandle framework, FieldDef field)
    {
        var attribute = GetTypeReference(framework, "System", nameof(ThreadStaticAttribute));
        field.Attribute = MetadataTokens.EntityHandle(GetMemberReference(attribute, ".ctor", Signature.Method(SigType.Void, [], hasThis: true)));
    }

    /// <summary>Adds a resource that the assembly's file holds (a manifest resource), public and by its name.</summary>
    public void AddResource(string name, byte[] content) => _resources.Add((name, content));

    /// <summary>The token of a signature that stands alone: that of a <c>calli</c>, or of a method's locals.</summary>
    public int GetStandaloneSignature(byte[] signature)
    {
        lock (_lock)
        {
            string key = Convert.ToHexString(signature);
            if (!_standaloneSignatures.TryGetValue(key, out int token))
            {
                token = MetadataTokens.GetToken(_metadata.AddStandaloneSignature(_metadata.GetOrAddBlob(signature)));
                _standaloneSignatures[key] = token;
            }

            return token;
        }
    }

    public int GetUserString(string value)
    {
        lock (_lock)
        {
            if (!_userStrings.TryGetValue(value, out int token))
            {
                token = MetadataTokens.GetToken(_metadata.GetOrAddUserString(value));
                _userStrings[value] = token;
            }

            return token;
        }
    }

    public TypeDef DefineType(string @namespace, string name, TypeAttributes attributes, EntityHandle baseType, int layoutSize = -1, int layoutPack = 1)
    {
        if (_handlesAssigned)
        {
            throw new InvalidOperationException("types are declared before code is generated");
        }

        var type = new TypeDef { Namespace = @namespace, Name = name, Attributes = attributes, BaseType = baseType, LayoutSize = layoutSize, LayoutPack = layoutPack };

        // Row 1 of the table is <Module>
        type.Handle = MetadataTokens.TypeDefinitionHandle(_types.Count + 2);
        _types.Add(type);
        return type;
    }

    /// <summary>
    /// Gives every field and method declared so far its token. After this only the last type can get more methods
    /// (<see cref="AddLateMethod"/>): their rows follow all others.
    /// </summary>
    public void AssignHandles()
    {
        int field = 1, method = 1;
        foreach (var type in _types)
        {
            foreach (var f in type.Fields)
            {
                f.Handle = MetadataTokens.FieldDefinitionHandle(field++);
            }

            foreach (var m in type.Methods)
            {
                m.Handle = MetadataTokens.MethodDefinitionHandle(method++);
            }
        }

        _nextMethodRow = method;
        _handlesAssigned = true;
    }

    /// <summary>
    /// Adds a type without members while code is being generated: a size, that a local variable has. Its row follows
    /// those of the types that were declared, whose members can still become more (<see cref="AddLateMethod"/>).
    /// </summary>
    public TypeDef AddLateType(string @namespace, string name, TypeAttributes attributes, EntityHandle baseType, int layoutSize)
    {
        lock (_lock)
        {
            var type = new TypeDef { Namespace = @namespace, Name = name, Attributes = attributes, BaseType = baseType, LayoutSize = layoutSize };
            type.Handle = MetadataTokens.TypeDefinitionHandle(_types.Count + _lateTypes.Count + 2);
            _lateTypes.Add(type);
            return type;
        }
    }

    /// <summary>Adds a method to the last type while code is being generated.</summary>
    public MethodDef AddLateMethod(MethodDef method)
    {
        lock (_lock)
        {
            method.Handle = MetadataTokens.MethodDefinitionHandle(_nextMethodRow++);
            _types[^1].Methods.Add(method);
            return method;
        }
    }

    /// <summary>Takes the methods that were added last (<see cref="AddLateMethod"/>) away again: nothing has called them.</summary>
    public void DropLateMethods(int count)
    {
        lock (_lock)
        {
            var methods = _types[^1].Methods;
            methods.RemoveRange(methods.Count - count, count);
            _nextMethodRow -= count;
        }
    }

    /// <param name="symbols">Where the lines of the source are written to; null, they are not written.</param>
    public void Write(Stream output, SymbolsOutput? symbols = null)
    {
        var code = new BlobBuilder();
        var localSignatures = new List<int>();
        var mappedData = new BlobBuilder();
        var bodies = new MethodBodyStreamEncoder(code);

        var mvid = _metadata.ReserveGuid();
        _metadata.AddModule(0, _metadata.GetOrAddString(_name + ".dll"), mvid.Handle, default, default);
        _metadata.AddAssembly(_metadata.GetOrAddString(_name), _version, default, default, 0, AssemblyHashAlgorithm.None);
        _metadata.AddTypeDefinition(
            default,
            default,
            _metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));

        foreach (var (constructor, key, value) in _assemblyMetadata)
        {
            // A prolog, the two strings of the constructor, and the count of named arguments
            var blob = new BlobBuilder();
            blob.WriteUInt16(1);
            blob.WriteSerializedString(key);
            blob.WriteSerializedString(value);
            blob.WriteUInt16(0);
            _metadata.AddCustomAttribute(EntityHandle.AssemblyDefinition, constructor, _metadata.GetOrAddBlob(blob));
        }

        int fieldRow = 1, methodRow = 1, propertyRow = 1, parameterRow = 1;
        foreach (var type in _types.Concat(_lateTypes))
        {
            var handle = _metadata.AddTypeDefinition(
                type.Attributes,
                _metadata.GetOrAddString(type.Namespace),
                _metadata.GetOrAddString(type.Name),
                type.BaseType,
                MetadataTokens.FieldDefinitionHandle(fieldRow),
                MetadataTokens.MethodDefinitionHandle(methodRow));
            if (handle != type.Handle)
            {
                throw new InvalidOperationException($"type {type.Name} is not at the row its token names");
            }

            if (type.LayoutSize >= 0)
            {
                _metadata.AddTypeLayout(handle, (ushort)type.LayoutPack, (uint)type.LayoutSize);
            }

            if (type.Attribute is var (typeAttribute, argument))
            {
                // A prolog, the number, and no named arguments
                var blob = new BlobBuilder();
                blob.WriteUInt16(1);
                if (argument is { } number)
                {
                    blob.WriteInt32(number);
                }

                blob.WriteUInt16(0);
                _metadata.AddCustomAttribute(handle, typeAttribute, _metadata.GetOrAddBlob(blob));
            }

            foreach (var field in type.Fields)
            {
                var fieldHandle = _metadata.AddFieldDefinition(field.Attributes, _metadata.GetOrAddString(field.Name), _metadata.GetOrAddBlob(field.Signature));
                if (fieldHandle != field.Handle)
                {
                    throw new InvalidOperationException($"field {field.Name} is not at the row its token names");
                }

                fieldRow++;
                if (!field.Attribute.IsNil)
                {
                    _metadata.AddCustomAttribute(fieldHandle, field.Attribute, _metadata.GetOrAddBlob(s_noArguments));
                }

                if (field.Offset >= 0)
                {
                    _metadata.AddFieldLayout(fieldHandle, field.Offset);
                }

                if (field.Constant is not null)
                {
                    _metadata.AddConstant(fieldHandle, field.Constant);
                }

                if (field.Data is not null)
                {
                    mappedData.Align(8);
                    _metadata.AddFieldRelativeVirtualAddress(fieldHandle, mappedData.Count);
                    mappedData.WriteBytes(field.Data);
                }
            }

            foreach (var method in type.Methods)
            {
                int offset = -1;
                StandaloneSignatureHandle locals = default;
                if (method.Body is { } body)
                {
                    locals = method.LocalsSignature is null
                        ? default
                        : (StandaloneSignatureHandle)MetadataTokens.EntityHandle(GetStandaloneSignature(method.LocalsSignature));

                    var attributes = method.InitLocals ? MethodBodyAttributes.InitLocals : MethodBodyAttributes.None;
                    bool small = ExceptionRegionEncoder.IsSmallRegionCount(body.Regions.Length) && Array.TrueForAll(
                        body.Regions,
                        static r => ExceptionRegionEncoder.IsSmallExceptionRegion(r.Try, r.TryEnd - r.Try) && ExceptionRegionEncoder.IsSmallExceptionRegion(r.Handler, r.End - r.Handler));
                    var encoded = bodies.AddMethodBody(body.Code.Length, body.MaxStack, body.Regions.Length, small, locals, attributes);
                    new BlobWriter(encoded.Instructions).WriteBytes(body.Code);
                    foreach (var region in body.Regions)
                    {
                        int tryLength = region.TryEnd - region.Try, handlerLength = region.End - region.Handler;
                        if (region.CatchType != 0)
                        {
                            encoded.ExceptionRegions.AddCatch(region.Try, tryLength, region.Handler, handlerLength, MetadataTokens.EntityHandle(region.CatchType));
                        }
                        else if (region.Filter >= 0)
                        {
                            encoded.ExceptionRegions.AddFilter(region.Try, tryLength, region.Handler, handlerLength, region.Filter);
                        }
                        else
                        {
                            encoded.ExceptionRegions.AddFinally(region.Try, tryLength, region.Handler, handlerLength);
                        }
                    }

                    offset = encoded.Offset;
                }

                var methodHandle = _metadata.AddMethodDefinition(
                    method.Attributes,
                    method.ImplAttributes,
                    _metadata.GetOrAddString(method.Name),
                    _metadata.GetOrAddBlob(method.Signature),
                    offset,
                    MetadataTokens.ParameterHandle(parameterRow));
                if (methodHandle != method.Handle)
                {
                    throw new InvalidOperationException($"method {method.Name} is not at the row its token names");
                }

                for (int i = 0; i < method.Parameters.Count; i++, parameterRow++)
                {
                    var (name, isOptional, parameterAttribute) = method.Parameters[i];
                    var parameter = _metadata.AddParameter(
                        isOptional ? ParameterAttributes.Optional | ParameterAttributes.HasDefault : ParameterAttributes.None, _metadata.GetOrAddString(name), i + 1);
                    if (isOptional)
                    {
                        _metadata.AddConstant(parameter, null);
                    }

                    if (!parameterAttribute.IsNil)
                    {
                        _metadata.AddCustomAttribute(parameter, parameterAttribute, _metadata.GetOrAddBlob(s_noArguments));
                    }
                }

                methodRow++;
                localSignatures.Add(locals.IsNil ? 0 : MetadataTokens.GetRowNumber(locals));
            }

            if (type.Properties.Count > 0)
            {
                _metadata.AddPropertyMap(handle, MetadataTokens.PropertyDefinitionHandle(propertyRow));
                foreach (var property in type.Properties)
                {
                    var propertyHandle = _metadata.AddProperty(PropertyAttributes.None, _metadata.GetOrAddString(property.Name), _metadata.GetOrAddBlob(property.Signature));
                    _metadata.AddMethodSemantics(propertyHandle, MethodSemanticsAttributes.Getter, property.Getter.Handle);
                    propertyRow++;
                }
            }
        }

        // The resources lie one after another, each its length in four bytes and its bytes, at offsets of 8
        BlobBuilder? resources = null;
        foreach (var (name, content) in _resources)
        {
            resources ??= new BlobBuilder();
            resources.Align(8);
            _metadata.AddManifestResource(ManifestResourceAttributes.Public, _metadata.GetOrAddString(name), default, (uint)resources.Count);
            resources.WriteInt32(content.Length);
            resources.WriteBytes(content);
        }

        var debugDirectory = symbols is null ? null : WriteSymbols(symbols, localSignatures);
        AssemblyImage.Write(_metadata, mvid, code, mappedData, resources, debugDirectory, EntryPoint?.Handle ?? default, output);
    }

    /// <summary>The method that the runtime starts, or null for a library.</summary>
    public MethodDef? EntryPoint { get; set; }

    // ---- The lines of the source (a Portable PDB) ----

    /// <summary>The language of a document: C (<c>CorSym_LanguageType_C</c>).</summary>
    private static readonly Guid s_languageC = new("63A08714-FC37-11D2-904C-00C04FA302A1");

    /// <summary>
    /// Writes the Portable PDB: the files of the source, and for each method the lines its code is from
    /// (<see cref="AssemblyImage.WriteSymbols"/>).
    /// </summary>
    /// <param name="localSignatures">For each method, in the order of their rows, the row of the signature of its locals, or 0.</param>
    private DebugDirectoryBuilder WriteSymbols(SymbolsOutput symbols, List<int> localSignatures)
    {
        var pdb = new MetadataBuilder();
        var language = pdb.GetOrAddGuid(s_languageC);
        var documents = new Dictionary<string, DocumentHandle>(StringComparer.Ordinal);
        DocumentHandle Document(string path)
        {
            if (!documents.TryGetValue(path, out var handle))
            {
                // (No hash of the file's content: the IR that the C compiler writes has none that the reader is given)
                documents[path] = handle = pdb.AddDocument(pdb.GetOrAddDocumentName(path), default, default, language);
            }

            return handle;
        }

        // A row for every method, in the order of the methods' own rows
        int row = 0;
        var blob = new BlobBuilder();
        foreach (var type in _types)
        {
            foreach (var method in type.Methods)
            {
                int localSignature = localSignatures[row++];
                if (method.SequencePoints is not { Length: > 0 } points || !EncodeSequencePoints(blob, localSignature, points, Document, out var document))
                {
                    pdb.AddMethodDebugInformation(default, default);
                    continue;
                }

                pdb.AddMethodDebugInformation(document, pdb.GetOrAddBlob(blob));
                symbols.Methods++;
                symbols.Points += points.Length;
            }
        }

        symbols.Documents = documents.Count;
        return AssemblyImage.WriteSymbols(pdb, _metadata, symbols);
    }

    /// <summary>
    /// Encodes the sequence points of a method (Portable PDB, Sequence Points Blob): each as its distance in the code
    /// from the one before it and the difference of its line and column from those of the last one that has a line.
    /// </summary>
    /// <param name="document">
    /// The document all the points are in, which the method's row then names; nil when they are in several, and each
    /// change of document is then a record of the blob.
    /// </param>
    /// <returns>False when no point has a line: the method has no row of its own then.</returns>
    private static bool EncodeSequencePoints(
        BlobBuilder blob, int localSignature, ReadOnlySpan<SequencePoint> points, Func<string, DocumentHandle> documentOf, out DocumentHandle document)
    {
        DocumentHandle first = default;
        bool several = false;
        foreach (var point in points)
        {
            if (point.Document is not null)
            {
                var handle = documentOf(point.Document);
                if (first.IsNil)
                {
                    first = handle;
                }
                else if (handle != first)
                {
                    several = true;
                }
            }
        }

        document = several ? default : first;
        if (first.IsNil)
        {
            return false;
        }

        blob.Clear();
        blob.WriteCompressedInteger(localSignature);
        if (several)
        {
            blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(first));
        }

        var current = first;
        int previousOffset = -1, previousLine = -1, previousColumn = -1;
        foreach (var point in points)
        {
            if (point.Offset <= previousOffset)
            {
                throw new InvalidOperationException("the sequence points of a method are in the order of its code, one at an offset");
            }

            if (point.Document is not null && documentOf(point.Document) is var handle && handle != current)
            {
                // (An offset of zero after the first record is what tells this record from a sequence point)
                if (previousOffset < 0)
                {
                    throw new InvalidOperationException("the first sequence point is in the method's first document");
                }

                blob.WriteCompressedInteger(0);
                blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(handle));
                current = handle;
            }

            blob.WriteCompressedInteger(previousOffset < 0 ? point.Offset : point.Offset - previousOffset);
            previousOffset = point.Offset;
            if (point.Document is null)
            {
                // Of no line: both differences are zero
                blob.WriteCompressedInteger(0);
                blob.WriteCompressedInteger(0);
                continue;
            }

            // The point is one column wide, on one line: where it ends is not known
            blob.WriteCompressedInteger(0);
            blob.WriteCompressedInteger(1);
            if (previousLine < 0)
            {
                blob.WriteCompressedInteger(point.Line);
                blob.WriteCompressedInteger(point.Column);
            }
            else
            {
                blob.WriteCompressedSignedInteger(point.Line - previousLine);
                blob.WriteCompressedSignedInteger(point.Column - previousColumn);
            }

            previousLine = point.Line;
            previousColumn = point.Column;
        }

        return true;
    }
}
