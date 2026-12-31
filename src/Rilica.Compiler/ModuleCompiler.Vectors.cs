using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler;

internal sealed partial class ModuleCompiler
{
    // What an assembly with vectors refers to, and one without does not: made when the first vector is compiled
    private AssemblyReferenceHandle _intrinsics;
    private readonly TypeReferenceHandle[] _vectorTypes = new TypeReferenceHandle[4];
    private readonly TypeReferenceHandle[] _vectorMethods = new TypeReferenceHandle[4];

    private static int WidthIndex(int width) => width switch { 128 => 0, 256 => 1, 512 => 2, _ => 3 };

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

    /// <summary><c>Vector128&lt;T&gt;</c>, <c>Vector256&lt;T&gt;</c>, <c>Vector512&lt;T&gt;</c> or <c>Vector64&lt;T&gt;</c> in a signature.</summary>
    public SigType VectorSig(int width, SigType element) =>
        SigType.GenericValueType(VectorReference(_vectorTypes, width, "`1"), element);

    /// <summary>The token of a vector type, for the instructions that load and store a value of it.</summary>
    public int VectorToken(CilType type) => MetadataTokens.GetToken(Writer.GetTypeSpecification(Sig(type)));

    /// <summary>
    /// The token of a method of <c>Vector128</c>, or of the class for another width, for a call of it. A generic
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

    /// <summary>The token of a method of Arm64's instructions (<c>AdvSimd</c>), or of whether the processor has them where none is named.</summary>
    public int ArmMethod(ArmInstructions.Method? method)
    {
        VectorReference(_vectorTypes, 128, "`1");
        var type = Writer.GetTypeReference(_intrinsics, "System.Runtime.Intrinsics.Arm", "AdvSimd");
        return method is null
            ? Writer.GetMemberReference(type, "get_IsSupported", Signature.Method(SigType.Boolean, []))
            : Writer.GetMemberReference(
                method.IsOfArm64 ? Writer.GetTypeReference(type, "", "Arm64") : type,
                method.Name,
                Signature.Method(TypeOf(method.Result), [.. method.Parameters.Select(TypeOf)]));

        SigType TypeOf(ArmInstructions.Parameter parameter) => parameter switch
        {
            { Width: 0 } => SigType.UInt8,
            { Vectors: 1 } => VectorSig(parameter.Width, LaneSig(parameter.Lane, parameter.IsSigned)),
            _ => TupleOf(parameter),
        };
    }

    /// <summary>The token of the constructor of what an instruction takes several vectors as that follow each other.</summary>
    public int ArmTuple(ArmInstructions.Parameter parameter) => Writer.GetMemberReference(
        Writer.GetTypeSpecification(TupleOf(parameter)),
        ".ctor",
        Signature.Method(SigType.Void, [.. Enumerable.Range(0, parameter.Vectors).Select(SigType.TypeParameter)], hasThis: true));

    private SigType TupleOf(ArmInstructions.Parameter parameter) => SigType.GenericValueType(
        Writer.GetTypeReference(_systemRuntime, "System", $"ValueTuple`{parameter.Vectors}"),
        [.. Enumerable.Repeat(VectorSig(parameter.Width, LaneSig(parameter.Lane, parameter.IsSigned)), parameter.Vectors)]);

    /// <summary>A method of the runtime's helpers that is generic in the elements of its vectors.</summary>
    public int VectorOps(string name, SigType returns, SigType[] parameters, SigType element)
    {
        return NoteHelperCall(Writer.GetMethodSpecification(
            Writer.GetMemberReference(OpsType, name, Signature.Method(returns, parameters, typeParameters: 1)), [element]), hasVectors: true);
    }
}
