using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Rilica.Compiler.Emit;
using Rilica.Compiler.Merging;

namespace Rilica.Compiler.Profiles;

/// <summary>
/// Writes how often the ways of an assembly's methods were taken, in the form that .NET's compilers ahead of time read (<c>.mibc</c>).
/// </summary>
/// <remarks>
/// That form has no description but .NET's own code (<c>MIbcProfileParser.cs</c>, and <c>MibcEmitter.cs</c> of <c>dotnet-pgo</c>): an assembly
/// whose global method <c>AssemblyDictionary</c> names, by assembly, methods that are nothing but lists. Such a list loads the token of a
/// method, then its records as constants between two strings, and ends with a <c>pop</c>. A record is a mask of the fields that
/// follow, where in the code the way begins, its kind, how many numbers it has, where the way ends, and the number.
/// </remarks>
internal sealed class ProfileWriter
{
    /// <summary>A count of 64 bits for the way from one block to another (<c>PgoInstrumentationKind.EdgeLongCount</c>).</summary>
    private const int CountOfWay = 0x182;

    /// <summary>All four fields of a record follow.</summary>
    private const int AllFields = 15;

    /// <summary>How many methods one list has: each is read by itself.</summary>
    private const int MethodsOfList = 200;

    private readonly MetadataBuilder _metadata = new();
    private readonly BlobBuilder _code = new();
    private readonly MethodBodyStreamEncoder _bodies;
    private readonly MetadataReader _assembly;
    private readonly string _name;
    private readonly Dictionary<EntityHandle, EntityHandle> _types = [];
    private readonly Dictionary<EntityHandle, EntityHandle> _assemblies = [];

    private ProfileWriter(MetadataReader assembly)
    {
        _assembly = assembly;
        _name = assembly.GetString(assembly.GetAssemblyDefinition().Name);
        _bodies = new(_code);
    }

    /// <param name="assembly">The assembly whose methods these are.</param>
    public static void Write(MetadataReader assembly, IReadOnlyList<(MethodDefinitionHandle Method, CountedWay[] Ways)> methods, Stream output) =>
        new ProfileWriter(assembly).Write(methods, output);

    private void Write(IReadOnlyList<(MethodDefinitionHandle Method, CountedWay[] Ways)> methods, Stream output)
    {
        var mvid = _metadata.ReserveGuid();
        _metadata.AddModule(0, _metadata.GetOrAddString(_name + ".mibc"), mvid.Handle, default, default);
        _metadata.AddAssembly(_metadata.GetOrAddString(_name + ".mibc"), new(0, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.None);
        _metadata.AddTypeDefinition(
            default, default, _metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var lists = new InstructionEncoder(new());
        int number = 0;
        foreach (var some in methods.Chunk(MethodsOfList))
        {
            var list = new InstructionEncoder(new());
            foreach (var (method, ways) in some)
            {
                AddMethod(list, method, ways);
            }

            // (a list is of the methods of one assembly that name types of no other, as its name says)
            lists.LoadString(_metadata.GetOrAddUserString(_name + ";"));
            lists.OpCode(ILOpCode.Ldtoken);
            lists.Token(DefineMethod($"Assemblies_{_name};_{++number}", list));
            lists.OpCode(ILOpCode.Pop);
        }

        DefineMethod("AssemblyDictionary", lists);
        AssemblyImage.Write(_metadata, mvid, _code, new(), null, null, default, output);
    }

    private void AddMethod(InstructionEncoder list, MethodDefinitionHandle method, CountedWay[] ways)
    {
        var definition = _assembly.GetMethodDefinition(method);
        list.OpCode(ILOpCode.Ldtoken);
        list.Token(_metadata.AddMemberReference(
            TypeOf(definition.GetDeclaringType()),
            _metadata.GetOrAddString(_assembly.GetString(definition.Name)),
            _metadata.GetOrAddBlob(SignatureTokens.Copy(_assembly.GetBlobReader(definition.Signature), TypeOf))));
        list.LoadString(_metadata.GetOrAddUserString("InstrumentationDataStart"));
        foreach (var (from, to, count) in ways)
        {
            list.LoadConstantI4(AllFields);
            list.LoadConstantI4(from);
            list.LoadConstantI4(CountOfWay);
            list.LoadConstantI4(1);
            list.LoadConstantI4(to);
            if (count <= int.MaxValue)
            {
                list.LoadConstantI4((int)count);
            }
            else
            {
                list.LoadConstantI8(count);
            }
        }

        list.LoadString(_metadata.GetOrAddUserString("InstrumentationDataEnd"));
        list.OpCode(ILOpCode.Pop);
    }

    private MethodDefinitionHandle DefineMethod(string name, InstructionEncoder code)
    {
        code.OpCode(ILOpCode.Ret);
        return _metadata.AddMethodDefinition(
            MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL, _metadata.GetOrAddString(name),
            _metadata.GetOrAddBlob(Signature.Method(SigType.Void, [])), _bodies.AddMethodBody(code), MetadataTokens.ParameterHandle(1));
    }

    /// <summary>A type that the assembly has or refers to, as the profile refers to it.</summary>
    private EntityHandle TypeOf(EntityHandle handle)
    {
        if (_types.TryGetValue(handle, out var known))
        {
            return known;
        }

        EntityHandle scope;
        StringHandle space, name;
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var type = _assembly.GetTypeDefinition((TypeDefinitionHandle)handle);
            (space, name) = (type.Namespace, type.Name);
            scope = type.IsNested ? TypeOf(type.GetDeclaringType()) : AssemblyOf(EntityHandle.AssemblyDefinition);
        }
        else
        {
            var type = _assembly.GetTypeReference((TypeReferenceHandle)handle);
            (space, name) = (type.Namespace, type.Name);
            scope = type.ResolutionScope.Kind == HandleKind.TypeReference ? TypeOf(type.ResolutionScope) : AssemblyOf(type.ResolutionScope);
        }

        return _types[handle] = _metadata.AddTypeReference(scope, _metadata.GetOrAddString(_assembly.GetString(space)), _metadata.GetOrAddString(_assembly.GetString(name)));
    }

    /// <summary>The assembly itself or one that it refers to, as the profile refers to it.</summary>
    private EntityHandle AssemblyOf(EntityHandle handle)
    {
        if (!_assemblies.TryGetValue(handle, out var known))
        {
            if (handle.Kind == HandleKind.AssemblyDefinition)
            {
                known = _metadata.AddAssemblyReference(_metadata.GetOrAddString(_name), _assembly.GetAssemblyDefinition().Version, default, default, default, default);
            }
            else
            {
                var reference = _assembly.GetAssemblyReference((AssemblyReferenceHandle)handle);
                known = _metadata.AddAssemblyReference(
                    _metadata.GetOrAddString(_assembly.GetString(reference.Name)), reference.Version, default,
                    _metadata.GetOrAddBlob(_assembly.GetBlobBytes(reference.PublicKeyOrToken)), reference.Flags, default);
            }

            _assemblies[handle] = known;
        }

        return known;
    }
}
