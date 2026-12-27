using System.Runtime.InteropServices;
using LLVMSharp.Interop;

namespace Rilica.Llvm;

/// <summary>The module that has nothing but the assembly, and what LLVM's code generator makes of it.</summary>
internal sealed unsafe partial class AssemblyOutliner
{
    /// <summary>
    /// The features of a function that says nothing of them. (What the assembler is given for all takes every instruction,
    /// since what is between functions does not say either.)
    /// </summary>
    private const string OrdinaryFeatures = "+fp-armv8,+neon", AllFeatures = "+all";

    /// <summary>Makes an object of some pieces, or gives null with what LLVM has against them.</summary>
    private byte[]? Assemble(IReadOnlyList<Piece> pieces, string? moduleAssembly, out string[] errors)
    {
        _diagnostics.Take();
        using var name = new MarshaledString("assembly");
        LLVMModuleRef module = LLVM.ModuleCreateWithNameInContext(name, _module.Context);
        try
        {
            module.Target = _module.Target;
            module.DataLayout = _module.DataLayout;
            if (moduleAssembly is not null)
            {
                SetModuleAssembly(module, moduleAssembly);
            }

            foreach (var piece in pieces)
            {
                if (!(piece.IsFunction ? CopyFunction(module, piece) : MakeFunction(module, piece)))
                {
                    errors = ["an operand is a constant of a kind that is not supported"];
                    return null;
                }
            }

            byte[]? code = Generate(module, out string? failure);
            errors = [.. _diagnostics.Take(), .. failure is null ? Array.Empty<string>() : [failure]];
            return errors.Length == 0 ? code : null;
        }
        finally
        {
            module.Dispose();
        }
    }

    private static byte[]? Generate(LLVMModuleRef module, out string? failure)
    {
        using var triple = new MarshaledString(module.Target);
        using var processor = new MarshaledString("generic");
        using var features = new MarshaledString(AllFeatures);
        LLVMTarget* target;
        sbyte* message;
        if (LLVM.GetTargetFromTriple(triple, &target, &message) != 0)
        {
            failure = Take(message);
            return null;
        }

        LLVMTargetMachineRef machine = LLVM.CreateTargetMachine(
            target, triple, processor, features, LLVMCodeGenOptLevel.LLVMCodeGenLevelDefault, LLVMRelocMode.LLVMRelocStatic, LLVMCodeModel.LLVMCodeModelDefault);
        try
        {
            LLVMOpaqueMemoryBuffer* buffer;
            if (LLVM.TargetMachineEmitToMemoryBuffer(machine, module, LLVMCodeGenFileType.LLVMObjectFile, &message, &buffer) != 0)
            {
                failure = Take(message);
                return null;
            }

            failure = null;
            byte[] code = new ReadOnlySpan<byte>(LLVM.GetBufferStart(buffer), (int)LLVM.GetBufferSize(buffer)).ToArray();
            LLVM.DisposeMemoryBuffer(buffer);
            return code;
        }
        finally
        {
            LLVM.DisposeTargetMachine(machine);
        }

        static string Take(sbyte* message)
        {
            string text = Marshal.PtrToStringUTF8((nint)message) ?? "";
            LLVM.DisposeMessage(message);
            return text;
        }
    }

    // ---- Functions ----

    /// <summary>
    /// The type of the function that is made of a call: its results are those of the assembly, and where that may go on at
    /// several places, first the number of the place (0 for the one that follows it).
    /// </summary>
    private LLVMTypeRef FunctionTypeOf(LLVMValueRef call)
    {
        LLVMTypeRef type = LLVM.GetCalledFunctionType(call);
        var result = type.ReturnType;
        if (call.InstructionOpcode == LLVMOpcode.LLVMCallBr)
        {
            var place = _module.Context.Int32Type;
            result = result.Kind == LLVMTypeKind.LLVMVoidTypeKind ? place : _module.Context.GetStructType([place, result], Packed: false);
        }

        bool[] stays = StayingOperands(call);
        return LLVMTypeRef.CreateFunction(result, [.. type.GetParamTypes().Where((_, i) => !stays[i])]);
    }

    /// <summary>Makes the function that has one piece of inline assembly in it, and returns what that gives.</summary>
    private bool MakeFunction(LLVMModuleRef module, Piece piece)
    {
        var call = piece.Site;
        LLVMTypeRef type = LLVM.GetCalledFunctionType(call);
        var function = module.AddFunction(piece.Name, FunctionTypeOf(call));
        function.Visibility = LLVMVisibility.LLVMHiddenVisibility;
        AddAttribute(function, "nounwind");
        SetProcessor(function, call.InstructionParent.Parent);

        bool[] stays = StayingOperands(call);
        var arguments = new LLVMValueRef[stays.Length];
        uint next = 0;
        for (int i = 0; i < arguments.Length; i++)
        {
            if (!stays[i])
            {
                arguments[i] = function.GetParam(next++);
            }
            else if (Copy(module, call.GetOperand((uint)i)) is { } constant)
            {
                arguments[i] = constant;
            }
            else
            {
                return false;
            }
        }

        var context = _module.Context;
        using var builder = context.CreateBuilder();
        builder.PositionAtEnd(context.AppendBasicBlock(function, ""));
        if (call.InstructionOpcode != LLVMOpcode.LLVMCallBr)
        {
            var result = CopyAttributes(call, builder.BuildCall2(type, CalledValue(call), arguments));
            _ = type.ReturnType.Kind == LLVMTypeKind.LLVMVoidTypeKind ? builder.BuildRetVoid() : builder.BuildRet(result);
            return true;
        }

        // Each place that it goes on at is a return with the place's number
        var places = new LLVMBasicBlockRef[LLVM.GetCallBrNumIndirectDests(call) + 1];
        for (int i = 0; i < places.Length; i++)
        {
            places[i] = context.AppendBasicBlock(function, "");
        }

        LLVMValueRef jump;
        using (var unnamed = new MarshaledString(""))
        {
            fixed (LLVMBasicBlockRef* others = places.AsSpan(1))
            {
                fixed (LLVMValueRef* first = arguments)
                {
                    jump = LLVM.BuildCallBr(
                        builder, type, CalledValue(call), places[0], (LLVMOpaqueBasicBlock**)others, (uint)places.Length - 1,
                        (LLVMOpaqueValue**)first, (uint)arguments.Length, null, 0, unnamed);
                }
            }
        }

        CopyAttributes(call, jump);
        for (int i = 0; i < places.Length; i++)
        {
            builder.PositionAtEnd(places[i]);
            var place = LLVMValueRef.CreateConstInt(context.Int32Type, (ulong)i);
            if (type.ReturnType.Kind == LLVMTypeKind.LLVMVoidTypeKind)
            {
                builder.BuildRet(place);
                continue;
            }

            var both = LLVMValueRef.CreateConstNull(FunctionTypeOf(call).ReturnType);
            builder.BuildRet(builder.BuildInsertValue(builder.BuildInsertValue(both, place, 0), jump, 1));
        }

        return true;
    }

    /// <summary>Copies a function that is nothing but assembly, which has even its return in it (<c>naked</c>).</summary>
    private bool CopyFunction(LLVMModuleRef module, Piece piece)
    {
        // (another piece may have the address of it, and has declared it then)
        var function = Declare(module, piece.Site);
        function.Linkage = piece.Site.Linkage;
        function.Visibility = piece.Site.Visibility;
        AddAttribute(function, "naked");
        AddAttribute(function, "nounwind");
        SetProcessor(function, piece.Site);

        var context = _module.Context;
        using var builder = context.CreateBuilder();
        builder.PositionAtEnd(context.AppendBasicBlock(function, ""));
        foreach (var instruction in InstructionsOf(piece.Site))
        {
            if (instruction.InstructionOpcode == LLVMOpcode.LLVMUnreachable)
            {
                break;
            }

            if (instruction.InstructionOpcode != LLVMOpcode.LLVMCall || !IsAssembly(instruction))
            {
                return false;
            }

            var arguments = new LLVMValueRef[LLVM.GetNumArgOperands(instruction)];
            for (int i = 0; i < arguments.Length; i++)
            {
                var operand = instruction.GetOperand((uint)i);
                if (LLVM.IsConstant(operand) == 0 || Copy(module, operand) is not { } constant)
                {
                    return false;
                }

                arguments[i] = constant;
            }

            CopyAttributes(instruction, builder.BuildCall2(LLVM.GetCalledFunctionType(instruction), CalledValue(instruction), arguments));
        }

        builder.BuildUnreachable();
        return true;
    }

    private void AddAttribute(LLVMValueRef function, string name) =>
        function.AddAttributeAtIndex(LLVMAttributeIndex.LLVMAttributeFunctionIndex, _module.Context.CreateEnumAttribute(LLVMContextRef.GetEnumAttributeKindForName(name), 0));

    /// <summary>Has the assembler know the instructions that it knew in the function that the assembly is from.</summary>
    private void SetProcessor(LLVMValueRef function, LLVMValueRef from)
    {
        foreach (string name in s_processorAttributes)
        {
            var attribute = (LLVMOpaqueAttributeRef*)ProcessorAttribute(from, name);
            if (attribute is null && name == "target-features")
            {
                using var kind = new MarshaledString(name);
                using var value = new MarshaledString(OrdinaryFeatures);
                attribute = LLVM.CreateStringAttribute(_module.Context, kind, (uint)kind.Length, value, (uint)value.Length);
            }

            if (attribute is not null)
            {
                LLVM.AddAttributeAtIndex(function, LLVMAttributeIndex.LLVMAttributeFunctionIndex, attribute);
            }
        }
    }

    private static LLVMValueRef CopyAttributes(LLVMValueRef from, LLVMValueRef to)
    {
        for (uint i = 0; i < LLVM.GetNumArgOperands(from); i++)
        {
            foreach (nint attribute in AttributesOf(from, i))
            {
                LLVM.AddCallSiteAttribute(to, (LLVMAttributeIndex)(i + 1), (LLVMOpaqueAttributeRef*)attribute);
            }
        }

        return to;
    }

    // ---- Constants ----

    /// <summary>
    /// A constant as another module has it: that of a number is the same, and a variable or a function is declared there by its
    /// name. Null for one that no assembler has a text for.
    /// </summary>
    private LLVMValueRef? Copy(LLVMModuleRef module, LLVMValueRef constant)
    {
        if (LLVM.IsAGlobalValue(constant) is not null)
        {
            return Declare(module, constant);
        }

        if (LLVM.IsABlockAddress(constant) is not null)
        {
            return null;
        }

        if (LLVM.IsAConstantExpr(constant) is null)
        {
            return constant;
        }

        var operands = new LLVMValueRef[constant.OperandCount];
        for (int i = 0; i < operands.Length; i++)
        {
            if (Copy(module, constant.GetOperand((uint)i)) is not { } operand)
            {
                return null;
            }

            operands[i] = operand;
        }

        LLVMTypeRef type = constant.TypeOf;
        return constant.ConstOpcode switch
        {
            LLVMOpcode.LLVMGetElementPtr => LLVMValueRef.CreateConstGEP2(LLVM.GetGEPSourceElementType(constant), operands[0], operands.AsSpan(1)),
            LLVMOpcode.LLVMPtrToInt => LLVMValueRef.CreateConstPtrToInt(operands[0], type),
            LLVMOpcode.LLVMIntToPtr => LLVMValueRef.CreateConstIntToPtr(operands[0], type),
            LLVMOpcode.LLVMTrunc => LLVMValueRef.CreateConstTrunc(operands[0], type),
            LLVMOpcode.LLVMAdd => LLVMValueRef.CreateConstAdd(operands[0], operands[1]),
            LLVMOpcode.LLVMSub => LLVMValueRef.CreateConstSub(operands[0], operands[1]),
            _ => (LLVMValueRef?)null,
        };
    }

    private LLVMValueRef Declare(LLVMModuleRef module, LLVMValueRef value)
    {
        if (value.Name.Length == 0)
        {
            value.Name = $"unnamed.{_unnamed++}";
        }

        string name = value.Name;
        LLVMTypeRef type = LLVM.GlobalGetValueType(value);
        LLVMValueRef declared;
        if (type.Kind == LLVMTypeKind.LLVMFunctionTypeKind)
        {
            declared = module.GetNamedFunction(name);
            declared = declared.Handle != 0 ? declared : module.AddFunction(name, type);
        }
        else
        {
            declared = module.GetNamedGlobal(name);
            declared = declared.Handle != 0 ? declared : module.AddGlobal(type, name);
            declared.IsThreadLocal = LLVM.IsAGlobalVariable(value) is not null && value.IsThreadLocal;
        }

        if (value.Linkage == LLVMLinkage.LLVMExternalWeakLinkage)
        {
            declared.Linkage = LLVMLinkage.LLVMExternalWeakLinkage;
        }

        return declared;
    }

    private int _unnamed;
}
