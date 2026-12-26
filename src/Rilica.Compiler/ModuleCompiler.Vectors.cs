using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler;

internal sealed partial class ModuleCompiler
{
    // What an assembly with vectors refers to, and one without does not: made when the first vector is compiled
    private AssemblyReferenceHandle _intrinsics;
    private readonly TypeReferenceHandle[] _vectorTypes = new TypeReferenceHandle[3];
    private readonly TypeReferenceHandle[] _vectorMethods = new TypeReferenceHandle[3];

    private static int WidthIndex(int width) => width switch { 128 => 0, 256 => 1, _ => 2 };

    private TypeReferenceHandle VectorReference(TypeReferenceHandle[] references, int width, string suffix)
    {
        lock (_vectorTypes)
        {
            if (_intrinsics.IsNil)
            {
                _intrinsics = Writer.AddAssemblyReference(
                    "System.Runtime.Intrinsics", new Version(10, 0, 0, 0), [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a]);
            }

            ref var reference = ref references[WidthIndex(width)];
            if (reference.IsNil)
            {
                reference = Writer.GetTypeReference(_intrinsics, "System.Runtime.Intrinsics", $"Vector{width}{suffix}");
            }

            return reference;
        }
    }

    /// <summary>The type of an element of a vector in a signature: of an integer, the signed one where asked.</summary>
    public static SigType LaneSig(Lane lane, bool signed = false) => lane switch
    {
        Lane.U8 => signed ? SigType.Int8 : SigType.UInt8,
        Lane.U16 => signed ? SigType.Int16 : SigType.UInt16,
        Lane.U32 => signed ? SigType.Int32 : SigType.UInt32,
        Lane.U64 => signed ? SigType.Int64 : SigType.UInt64,
        Lane.F32 => SigType.Single,
        _ => SigType.Double,
    };

    /// <summary><c>Vector128&lt;T&gt;</c>, <c>Vector256&lt;T&gt;</c> or <c>Vector512&lt;T&gt;</c> in a signature.</summary>
    public SigType VectorSig(int width, SigType element) =>
        SigType.GenericValueType(VectorReference(_vectorTypes, width, "`1"), element);

    /// <summary>The token of a vector type, for the instructions that load and store a value of it.</summary>
    public int VectorToken(CilType type) => MetadataTokens.GetToken(Writer.GetTypeSpecification(Sig(type)));

    /// <summary>
    /// The token of a method of <c>Vector128</c>, <c>Vector256</c> or <c>Vector512</c>, for a call of it. A generic
    /// method is given the types it is called with, and its signature names its type parameters
    /// (<see cref="SigType.MethodParameter"/>).
    /// </summary>
    public int VectorMethod(int width, string name, SigType returns, SigType[] parameters, params SigType[] typeArguments)
    {
        var type = VectorReference(_vectorMethods, width, "");
        int method = Writer.GetMemberReference(type, name, Signature.Method(returns, parameters, typeParameters: typeArguments.Length));
        return typeArguments.Length == 0 ? method : Writer.GetMethodSpecification(method, typeArguments);
    }

    /// <summary>
    /// The token of an operator of <c>Vector128&lt;T&gt;</c> or of a wider one, of two vectors, of one, or of one and a count
    /// to shift by. The JIT has the operators' code by itself. The methods of <c>Vector128</c> that do the same
    /// (<c>Vector128.Add</c>) it has to inline: in a method of many it reaches its limit for that and calls the rest.
    /// </summary>
    public int VectorOperator(int width, string name, SigType element, int vectors, bool byCount = false)
    {
        var vector = VectorSig(width, SigType.TypeParameter(0));
        SigType[] parameters = [.. Enumerable.Repeat(vector, vectors), .. byCount ? [SigType.Int32] : (SigType[])[]];
        return Writer.GetMemberReference(Writer.GetTypeSpecification(VectorSig(width, element)), name, Signature.Method(vector, parameters));
    }

    /// <summary>A method of the runtime's helpers that is generic in the elements of its vectors.</summary>
    public int VectorOps(string name, SigType returns, SigType[] parameters, SigType element)
    {
        NoteHelperCall();
        return Writer.GetMethodSpecification(
            Writer.GetMemberReference(OpsType, name, Signature.Method(returns, parameters, typeParameters: 1)), [element]);
    }
}
