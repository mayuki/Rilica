using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Rilica.Compiler.Emit;
using Rilica.Compiler.Types;

namespace Rilica.Compiler;

// The variable arguments of an export that has the types of the description. The program's function takes the address of an area that has
// them, and the method the values: `curl_easy_setopt(curl, CURLoption.CURLOPT_URL, url)` as in C. There is no second method that takes the
// address: C# would prefer it for every value that is a pointer, and the function would read its arguments from where the value points to.
internal sealed partial class ModuleCompiler
{
    private const string NameOfVariableArgument = "VariableArgument";

    /// <summary>The type of a variable argument in C#: 8 bytes, to which the values that C can take convert. Null if no typed export takes any.</summary>
    private TypeDef? _variableArgument;

    /// <summary>The conversions of C# to that type, and what each has a value of.</summary>
    private readonly List<(MethodDef Method, BasicType From)> _conversions = [];

    /// <summary>
    /// What converts to a variable argument, besides pointers and the enumerations of the description. Each integer has a conversion of its
    /// own: a <c>byte</c> converts to <c>int</c> and to <c>uint</c>, and C# would not choose. A <c>float</c> becomes a <c>double</c>, as in C.
    /// </summary>
    private static readonly BasicType[] s_variableArguments =
        [BasicType.Bool, BasicType.I8, BasicType.U8, BasicType.I16, BasicType.U16, BasicType.I32, BasicType.U32, BasicType.I64, BasicType.U64, BasicType.F64];

    private SigType VariableArgumentSig => SigType.ValueType(_variableArgument!.Handle);

    /// <summary><c>ReadOnlySpan&lt;VariableArgument&gt;</c>.</summary>
    private SigType VariableArgumentsSig => SpanOfVariableArguments("ReadOnlySpan`1");

    private SigType SpanOfVariableArguments(string name) => SigType.GenericValueType(Writer.GetTypeReference(_systemRuntime, "System", name), VariableArgumentSig);

    private void DefineVariableArgument()
    {
        if (!_typedExports.Values.Any(static function => function.IsVariadic))
        {
            return;
        }

        _variableArgument = Writer.DefineType(
            _namespace, NameOfVariableArgument, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit,
            Writer.GetTypeReference(_systemRuntime, "System", "ValueType"));
        _variableArgument.Fields.Add(new FieldDef { Name = "_value", Attributes = FieldAttributes.Private, Signature = Signature.Field(SigType.Int64) });

        // (a pointer is the integer that its address is)
        Define(s_pointer, BasicType.U64);
        foreach (var type in s_variableArguments)
        {
            Define(Sig(type), type);
        }

        foreach (var (name, type) in _description!.Types)
        {
            if (type is DescribedEnum enumeration)
            {
                Define(SigType.ValueType(_describedTypes[name].Handle), enumeration.Type);
            }
        }

        void Define(SigType from, BasicType type)
        {
            var method = new MethodDef
            {
                Name = "op_Implicit",
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                Signature = Signature.Method(VariableArgumentSig, [from]),
                Parameters = [new ParameterDef("value")],
            };
            _variableArgument.Methods.Add(method);
            _conversions.Add((method, type));
        }
    }

    /// <summary>The parameter for the variable arguments: <c>params ReadOnlySpan&lt;VariableArgument&gt; arguments</c>.</summary>
    private ParameterDef VariableArgumentsParameter(string name)
    {
        var attribute = Writer.GetTypeReference(_systemRuntime, "System.Runtime.CompilerServices", "ParamCollectionAttribute");
        return new ParameterDef(name, Attribute: MetadataTokens.EntityHandle(Writer.GetMemberReference(attribute, ".ctor", Signature.Method(SigType.Void, [], hasThis: true))));
    }

    private void EmitConversions()
    {
        foreach (var (method, from) in _conversions)
        {
            // Integers are widened to all 8 bytes, so that C can read a long where C# has passed an int
            var il = new ILBuilder();
            il.LoadLocalAddress(0);
            if (from == BasicType.F64)
            {
                il.LoadArgumentAddress(0);
                il.Emit(ILOpCode.Ldind_i8);
            }
            else
            {
                il.LoadArgument(0);
                if (from == BasicType.Bool)
                {
                    // (a truth value of .NET may be any byte)
                    il.LoadConstant(0);
                    il.Emit(ILOpCode.Cgt_un);
                }

                il.Emit(from is BasicType.I8 or BasicType.I16 or BasicType.I32 or BasicType.I64 ? ILOpCode.Conv_i8 : ILOpCode.Conv_u8);
            }

            il.EmitToken(ILOpCode.Stfld, _variableArgument!.Fields[0].Token, 2, 0);
            il.LoadLocal(0);
            il.Emit(ILOpCode.Ret);
            method.LocalsSignature = Signature.Locals([VariableArgumentSig]);
            method.LocalCount = 1;
            method.Body = il.Assemble();
        }
    }

    /// <summary>Copies the variable arguments of a typed export to an area as the program's function reads it.</summary>
    /// <returns>The local that has the address of the area.</returns>
    private int EmitArea(ILBuilder il, MethodDef method, int argument, Func<SigType, int> addLocal)
    {
        int length = addLocal(SigType.Int32), area = addLocal(SigType.Int64);
        var arguments = Writer.GetTypeSpecification(VariableArgumentsSig);
        var span = Writer.GetTypeSpecification(SpanOfVariableArguments("Span`1"));

        // (members of a generic type are named with its parameter)
        var spanOfAny = SigType.GenericValueType(Writer.GetTypeReference(_systemRuntime, "System", "Span`1"), SigType.TypeParameter(0));

        il.LoadArgumentAddress(argument);
        il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(arguments, "get_Length", Signature.Method(SigType.Int32, [], hasThis: true)), 1, 1);
        il.StoreLocal(length);

        // The function may read more than was passed (LeastList). That has to be zero: C# passes an empty span for a lone `null`, which it
        // takes for an array. And the area has to be at a multiple of 16, as values of 16 bytes are, of which .NET guarantees only 8
        method.InitLocals = true;
        il.LoadLocal(length);
        il.LoadConstant(FunctionLowering.LeastList / 8);
        il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(MathType, "Max", Signature.Method(SigType.Int32, [SigType.Int32, SigType.Int32])), 2, 1);
        il.LoadConstant(1);
        il.Emit(ILOpCode.Add);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant(8);
        il.Emit(ILOpCode.Mul);
        il.Emit(ILOpCode.Localloc);
        il.Emit(ILOpCode.Conv_u8);
        il.LoadConstant(8L);
        il.Emit(ILOpCode.Add);
        il.LoadConstant(-16L);
        il.Emit(ILOpCode.And);
        il.StoreLocal(area);

        il.LoadArgumentAddress(argument);
        il.LoadLocal(area);
        il.Emit(ILOpCode.Conv_u);
        il.LoadLocal(length);
        il.EmitToken(ILOpCode.Newobj, Writer.GetMemberReference(span, ".ctor", Signature.Method(SigType.Void, [s_pointer, SigType.Int32], hasThis: true)), 2, 1);
        il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(arguments, "CopyTo", Signature.Method(SigType.Void, [spanOfAny], hasThis: true)), 2, 0);
        return area;
    }
}
