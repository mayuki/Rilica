using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

internal sealed partial class FunctionCompiler
{
    private int _indexLocal = -1;

    private void EmitCall(CallInst call)
    {
        var (before, after) = _aroundCalls.GetValueOrDefault(call, ([], []));
        EmitSetAside(before);
        EmitCallItself(call);
        EmitBringBack(after);
        if (_restsHeld != 0 && IsRealCall(call))
        {
            // (also what the same expression still reads: a common local that is needed after a call takes a register that calls keep)
            _restsHeld = 0;
        }
    }

    private void EmitCallItself(CallInst call)
    {
        switch (call.Callee)
        {
            case InlineAsm asm:
                EmitInlineAssembly(call, asm);
                break;

            case Function { IsIntrinsic: true }:
                EmitIntrinsic(call);
                break;

            // The functions that stand for a register global: the call is the access
            case Function function when function.Name!.StartsWith(ModuleCompiler.GlobalGetPrefix, StringComparison.Ordinal):
                EmitLoadState(_module.GetRegisterGlobal(function.Name[ModuleCompiler.GlobalGetPrefix.Length..]).Field);
                StoreResult(call);
                break;

            case Function function when function.Name!.StartsWith(ModuleCompiler.GlobalSetPrefix, StringComparison.Ordinal):
            {
                var global = _module.GetRegisterGlobal(function.Name[ModuleCompiler.GlobalSetPrefix.Length..]);
                EmitValue(call.Operands[0]);
                EmitStoreState(global.Field, global.Type);
                break;
            }

            case Function { IsMethodAddress: true }:
                EmitMethodAddress(call);
                break;

            case Function { IsCallByRegisters: true }:
                EmitCallByRegisters(call);
                break;

            case Function { IsMemoryFunction: true } function:
                // (the third is always how many bytes there are, in the program's own size of addresses)
                for (int i = 0; i < call.Operands.Length; i++)
                {
                    if (call.Operands[i].Type is PointerType)
                    {
                        EmitAddress(call.Operands[i]);
                    }
                    else
                    {
                        EmitValue(call.Operands[i], Extension.Zero);
                        if (i == 2)
                        {
                            EmitConvert(CilTypes.Of(call.Operands[i].Type), CilType.I8, signed: false);
                        }
                    }
                }

                _il.EmitToken(ILOpCode.Call, _module.MemoryFunctionToken(function.Name!), call.Operands.Length, 1);
                StoreResult(call);
                break;

            case Function { IsForMachineCode: true } function:
                EmitForMachineCode(call, function.Name!);
                break;

            case Function function:
            {
                var target = _program.ResolveFunction(function);
                if (target is null)
                {
                    // A weak symbol that nothing defines, or a name that is no function: the program checks before
                    // it calls, and a call that happens all the same stops it
                    _il.EmitToken(ILOpCode.Ldstr, _module.Writer.GetUserString(function.Name!), 0, 1);
                    EmitThrow("UndefinedFunction", SigType.String);
                    break;
                }

                // The library's look for signals (SignalLooks): nothing as long as its variable is 0
                if (_module.SignalLook is var (look, number) && look == function && !call.IsMustTail)
                {
                    var nothing = _il.DefineLabel();
                    EmitAddress(number);
                    EmitLoadFromAddress(number.ValueType, number.ValueType.Align, isVolatile: true);
                    _il.Branch(ILOpCode.Brfalse, nothing);
                    EmitDirectCall(call, target);
                    _il.MarkLabel(nothing);
                    break;
                }

                EmitDirectCall(call, target);
                break;
            }

            // Another name of a function: the function need not be in the table for it, as it would have to be for a
            // call through the name's value
            case GlobalAlias alias when _program.ResolveFunction(alias) is { } target:
                EmitDirectCall(call, target);
                break;

            default:
                EmitIndirectCall(call);
                break;
        }
    }

    /// <summary>The address of the method of a function that the call names, or 0 where one thread at a time runs the program.</summary>
    private void EmitMethodAddress(CallInst call)
    {
        if (call.Operands is not [Function function] || _program.ResolveFunction(function) is not DefinedFunction target || CilTypes.Of(call.Type) != CilType.I8)
        {
            throw new CompileException($"'{call.Callee.Name}' takes a function of the program, by its name, and gives an address of 64 bits");
        }

        if (_module.RunsOnSeveralThreads)
        {
            _il.EmitToken(ILOpCode.Ldftn, _module.MethodToken(target), 0, 1);
            _il.Emit(ILOpCode.Conv_u8);
        }
        else
        {
            _il.LoadConstant(0L);
        }

        StoreResult(call);
    }

    /// <summary>Calls the method that finds out what type the function of the first argument has (<c>ModuleCompiler.ByRegisters.cs</c>).</summary>
    private void EmitCallByRegisters(CallInst call)
    {
        var signature = _module.LowerStrictly(call.FunctionType);
        for (int i = 0; i < signature.Parameters.Length; i++)
        {
            EmitValue(call.Operands[i]);
        }

        EmitStateArgument();
        _il.EmitToken(ILOpCode.Call, _module.CallByRegistersToken(signature), _module.ArgumentCount(signature), signature.Return == CilType.Void ? 0 : 1);
        EmitCallResult(call, signature.Return);
    }

    private void EmitDirectCall(CallInst call, FunctionTarget target)
    {
        var signature = _module.LowerStrictly(target.Type);
        EmitArguments(call, _module.Lowered(target.Type));
        EmitStateArgument();
        if (IsTailCall(call))
        {
            EmitTailCall(ILOpCode.Call, _module.TailCalledToken((DefinedFunction)target), _module.ArgumentCount(signature), signature.Return == CilType.Void ? 0 : 1);
            return;
        }

        int token = target is DefinedFunction defined ? _module.MethodToken(defined) : _module.ImportToken((ImportedFunction)target);
        _il.EmitToken(ILOpCode.Call, token, _module.ArgumentCount(signature), signature.Return == CilType.Void ? 0 : 1);
        if (target is DefinedFunction callee)
        {
            NoteIfCompared(callee);
        }

        EmitCallResult(call, signature.Return);
    }

    /// <summary>The type a call's arguments are passed as: the callee's own where the callee is known.</summary>
    private FunctionType CalleeTypeOf(CallInst call) => call.Callee switch
    {
        Function function when _program.ResolveFunction(function) is { } target => _module.Lowered(target.Type),
        GlobalAlias alias when _program.ResolveFunction(alias) is { } target => _module.Lowered(target.Type),
        _ => _module.Lowered(call.FunctionType),
    };

    private void EmitIndirectCall(CallInst call)
    {
        var signature = _module.LowerStrictly(call.FunctionType);
        if (_module.CalleesOf(call) is [var one, var other] && !IsTailCall(call))
        {
            EmitCallOfTwo(call, signature, one, other);
            return;
        }

        int typeId = _module.TypeId(signature);
        EmitArguments(call, _module.Lowered(call.FunctionType), mayBeForeign: true);
        ILLabel? machineCode = call.ForMachineCode is null ? null : _il.DefineLabel();
        EmitTableEntry(call.Callee, typeId, machineCode);
        _il.Emit(ILOpCode.Ldind_i);
        EmitStateArgumentBelow(CilType.Ptr);
        int calli = _module.CalliToken(signature), pops = _module.ArgumentCount(signature) + 1, pushes = signature.Return == CilType.Void ? 0 : 1;
        if (IsTailCall(call))
        {
            _module.NoteTailCall();
            EmitTailCall(ILOpCode.Calli, calli, pops, pushes);
            if (machineCode is { } returning)
            {
                EmitCallOfMachineCode(call.ForMachineCode!, returning, isTailCall: true);
            }

            return;
        }

        _il.EmitToken(ILOpCode.Calli, calli, pops, pushes);
        if (machineCode is { } way)
        {
            var end = _il.DefineLabel();
            _il.Branch(ILOpCode.Br, end);
            EmitCallOfMachineCode(call.ForMachineCode!, way);
            _il.MarkLabel(end);
        }

        EmitCallResult(call, signature.Return);
    }

    /// <summary>
    /// The way of a call whose pointer is of machine code, which has no type: calls what gives it the arguments in registers.
    /// On the stack are those of the call, and the entry of the table (and not the state: <see cref="EmitStateArgumentBelow"/>).
    /// </summary>
    /// <param name="isTailCall">Whether the call is the last that the function does (<see cref="EmitTailCall"/>).</param>
    private void EmitCallOfMachineCode(Function function, ILLabel way, bool isTailCall = false)
    {
        var target = (DefinedFunction)_program.ResolveFunction(function)!;
        var signature = _module.LowerStrictly(target.Type);
        _il.MarkLabel(way);
        _il.Emit(ILOpCode.Pop);
        _il.LoadLocal(_indexLocal);
        EmitStateArgument();
        int token = _module.MethodToken(target), pops = _module.ArgumentCount(signature), pushes = signature.Return == CilType.Void ? 0 : 1;
        if (isTailCall)
        {
            EmitTailCall(ILOpCode.Call, token, pops, pushes);
        }
        else
        {
            _il.EmitToken(ILOpCode.Call, token, pops, pushes);
        }
    }

    /// <summary>Pushes the address of the function table's entry that a pointer is of. One that has no function of the type is a trap.</summary>
    /// <param name="machineCode">Where to go on if the function is machine code (<see cref="CallInst.ForMachineCode"/>), or null if that is a trap too.</param>
    private void EmitTableEntry(Value pointer, int typeId, ILLabel? machineCode = null)
    {
        // The pointer is a number in the function table, or where pointers are addresses of the host that of an entry: it must
        // hold a function of the type called. An address is not looked at itself. What is no address of the program's is
        // read as by any other access, null above all
        if (_indexLocal < 0)
        {
            _indexLocal = NewScratch(CilType.I8);
        }

        var fail = _il.DefineLabel();
        var ok = _il.DefineLabel();
        EmitValue(pointer);
        EmitConvert(_module.PointerType, CilType.I8, signed: false);
        if (_module.UsesHostAddresses && pointer is Instruction { Op: Opcode.IntToPtr, Operands: [Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: 32 } }] }] })
        {
            // (WebAssembly's instruction takes 32 bits also where addresses have 64)
            EmitLoadState(_module.PlaceOfTableField);
            _il.LoadConstant(_module.TableSize);
            _il.EmitToken(ILOpCode.Call, _module.PointerOfLowerHalfToken, 3, 1);
        }

        _il.StoreLocal(_indexLocal);
        if (_module.TableField is { } table)
        {
            EmitLoadState(table);
            _il.LoadLocal(_indexLocal);
            _il.Emit(ILOpCode.Conv_u);
            _il.LoadConstant(4);
            _il.Emit(ILOpCode.Shl);
            _il.Emit(ILOpCode.Add);
            _il.LoadLocal(_indexLocal);
            _il.LoadConstant((long)_module.TableSize);
            _il.Branch(ILOpCode.Bge_un, fail);
        }
        else
        {
            _il.LoadLocal(_indexLocal);
            _il.Emit(ILOpCode.Conv_u);
        }

        _il.Emit(ILOpCode.Dup);
        _il.LoadConstant(8);
        _il.Emit(ILOpCode.Add);
        _il.Emit(ILOpCode.Ldind_i4);
        _il.LoadConstant(typeId);
        _il.Branch(ILOpCode.Beq, ok);
        if (machineCode is { } way)
        {
            _il.Emit(ILOpCode.Dup);
            _il.LoadConstant(8);
            _il.Emit(ILOpCode.Add);
            _il.Emit(ILOpCode.Ldind_i4);
            _il.LoadConstant(_module.TypeId(_module.RegistersSignature));
            _il.Branch(ILOpCode.Beq, way);
        }

        _il.MarkLabel(fail);
        _il.Emit(ILOpCode.Pop);
        _il.LoadLocal(_indexLocal);
        EmitLoadState(_module.PlaceOfTableField);
        _il.LoadConstant(_module.TableSize);
        if (_module.IndirectCallTrapTakesType)
        {
            _il.LoadConstant(typeId);
        }

        _il.EmitToken(ILOpCode.Call, _module.IndirectCallTrapToken, _module.IndirectCallTrapTakesType ? 4 : 3, 1);
        _il.Emit(ILOpCode.Throw);

        _il.MarkLabel(ok);
    }

    /// <summary>Calls one of two functions by its name, after a look at which of them the pointer is.</summary>
    private void EmitCallOfTwo(CallInst call, FunctionSignature signature, DefinedFunction one, DefinedFunction other)
    {
        var isOne = _il.DefineLabel();
        var end = _il.DefineLabel();
        int arguments = _module.ArgumentCount(signature), results = signature.Return == CilType.Void ? 0 : 1;
        EmitArguments(call, _module.Lowered(call.FunctionType));
        EmitValue(call.Callee);
        if (_module.UsesHostAddresses)
        {
            EmitWithAddress(_program.Evaluate(one.Function), _module.PointerType);
        }
        else
        {
            EmitConvert(_module.PointerType, CilType.I4, signed: false);
            _il.LoadConstant(one.TableIndex);
        }

        _il.Branch(ILOpCode.Beq, isOne);

        // (the state is pushed on each way, so that it is not on the stack at the branch: EmitStateArgumentBelow)
        EmitStateArgument();
        _il.EmitToken(ILOpCode.Call, _module.MethodToken(other), arguments, results);
        _il.Branch(ILOpCode.Br, end);

        _il.MarkLabel(isOne);
        EmitStateArgument();
        _il.EmitToken(ILOpCode.Call, _module.MethodToken(one), arguments, results);
        NoteIfCompared(one, other);

        _il.MarkLabel(end);
        EmitCallResult(call, signature.Return);
    }

    /// <summary>After a call: notes that its result may be made of a comparison, where that is so of one of the functions that it may have been of.</summary>
    private void NoteIfCompared(params ReadOnlySpan<DefinedFunction> callees)
    {
        bool isCompared = false;
        foreach (var callee in callees)
        {
            isCompared |= _module.Compared.Contains(callee.Function);
        }

        if (isCompared)
        {
            _il.NoteCompared();
        }
    }

    /// <summary>Makes of what the callee returned the value the call is of, and stores it.</summary>
    private void EmitCallResult(CallInst call, CilType returned)
    {
        var expected = CilTypes.Of(call.Type);
        if (expected == CilType.Void)
        {
            if (returned != CilType.Void)
            {
                _il.Emit(ILOpCode.Pop);
            }

            return;
        }

        if (returned == CilType.Void)
        {
            EmitDefault(expected);
        }
        else if (returned != expected)
        {
            if (IsInteger(returned) && IsInteger(expected))
            {
                EmitConvert(returned, expected, signed: false);
            }
            else
            {
                _il.Emit(ILOpCode.Pop);
                EmitDefault(expected);
            }
        }

        StoreResult(call);
    }

    private static bool IsInteger(CilType type) => type is CilType.I4 or CilType.I8 or CilType.I128;

    private void EmitDefault(CilType type)
    {
        switch (type)
        {
            case CilType.R4:
                _il.LoadConstant(0f);
                break;
            case CilType.R8:
                _il.LoadConstant(0d);
                break;
            case var vector when CilTypes.IsVector(vector):
                EmitVectorBytes(vector, new byte[CilTypes.SizeOf(vector)]);
                break;
            default:
                EmitInteger(UInt128.Zero, type);
                break;
        }
    }

    // ---- Arguments ----

    /// <summary>The size of a pointer of the program in bytes.</summary>
    private int PointerSize => _module.PointerType == CilType.I4 ? 4 : 8;

    /// <summary>The type and layout of what a variadic argument occupies in the caller's buffer.</summary>
    private (long Size, int Align) VariadicSlot(CallInst call, int argument)
    {
        // A structure is passed as the address of a copy
        if (argument < call.ArgumentAttributes.Length && call.ArgumentAttributes[argument].ByValType is not null)
        {
            return (PointerSize, PointerSize);
        }

        // Narrow integers are promoted to 32 bits before they are passed
        var type = call.Operands[argument].Type;
        long size = Math.Max(type.StoreSize, 4);
        return (size, (int)Math.Max(type.Align, 4));
    }

    private long VariadicSize(CallInst call, FunctionType calleeType)
    {
        if (!calleeType.IsVarArg || call.IsMustTail)
        {
            return 0;
        }

        long offset = 0;
        for (int i = calleeType.Params.Length; i < call.Operands.Length; i++)
        {
            var (size, align) = VariadicSlot(call, i);
            offset = AlignUp(offset, align) + size;
        }

        // (a callee that reads what was not passed reads something in a memory of its own, wherever that is)
        return _module.UsesHostAddresses ? Math.Max(offset, FunctionLowering.LeastList) : offset;
    }

    /// <summary>The bytes of the frame a call needs for what it passes in memory.</summary>
    private long OutgoingSize(CallInst call)
    {
        long size = AlignUp(VariadicSize(call, CalleeTypeOf(call)), 16);
        foreach (var attributes in call.ArgumentAttributes)
        {
            if (attributes.ByValType is { } type)
            {
                size = AlignUp(size, Math.Max(16, attributes.ByValAlign)) + type.Size;
            }
        }

        return size;
    }

    /// <summary>What the bytes a call passes in memory are aligned to: as the arguments that are there are.</summary>
    private int OutgoingAlign(CallInst call)
    {
        int align = 1;
        for (int i = CalleeTypeOf(call) is { IsVarArg: true } type ? type.Params.Length : call.Operands.Length; i < call.Operands.Length; i++)
        {
            align = Math.Max(align, VariadicSlot(call, i).Align);
        }

        foreach (var attributes in call.ArgumentAttributes)
        {
            if (attributes.ByValType is { } copied)
            {
                align = Math.Max(align, Math.Max(attributes.ByValAlign, copied.Align));
            }
        }

        return align;
    }

    /// <summary>
    /// Pushes the arguments of a call as the callee's type takes them. Where the call's own type is another, an
    /// argument too many is dropped, one too few is zero, and an integer of another width is converted.
    /// </summary>
    /// <param name="mayBeForeign">Whether the callee may be a method of the program's caller.</param>
    private void EmitArguments(CallInst call, FunctionType calleeType, bool mayBeForeign = false)
    {
        int fixedCount = calleeType.Params.Length;
        long copies = AlignUp(VariadicSize(call, calleeType), 16);
        for (int i = 0; i < fixedCount; i++)
        {
            var target = CilTypes.Of(calleeType.Params[i]);
            if (i < call.Operands.Length)
            {
                EmitArgument(call, i, target, ref copies, mayBeForeign);
            }
            else
            {
                EmitDefault(target);
            }
        }

        if (!calleeType.IsVarArg)
        {
            // An argument the callee does not take is still computed, where computing it is part of the program
            for (int i = fixedCount; i < call.Operands.Length; i++)
            {
                EmitDiscarded(call.Operands[i]);
            }

            return;
        }

        if (call.IsMustTail && _function.FunctionType.IsVarArg)
        {
            // Such a call passes on what this function was given
            _il.LoadArgument(VarArgsParameter);
            return;
        }

        if (call.Operands.Length <= fixedCount && !_module.UsesHostAddresses)
        {
            // No variadic arguments: the callee has nothing to read
            EmitPointerConstant(0);
            return;
        }

        // The variadic arguments are stored one after the other at the frame's start, each aligned as its type, and
        // the callee gets the address of the first
        long offset = 0;
        for (int i = fixedCount; i < call.Operands.Length; i++)
        {
            var (size, align) = VariadicSlot(call, i);
            offset = AlignUp(offset, align);
            EmitFrame();
            if (offset != 0)
            {
                EmitPointerConstant(offset);
                _il.Emit(ILOpCode.Add);
            }

            EmitAddressOfOffset();

            var value = call.Operands[i];
            bool byValue = i < call.ArgumentAttributes.Length && call.ArgumentAttributes[i].ByValType is not null;
            if (byValue)
            {
                EmitArgument(call, i, _module.PointerType, ref copies);
                _il.Emit(_module.PointerType == CilType.I4 ? ILOpCode.Stind_i4 : ILOpCode.Stind_i8);
            }
            else if (value.Type.StoreSize < 4)
            {
                EmitArgument(call, i, CilType.I4, ref copies);
                KeepFromStoreBefore(CilType.I4);
                _il.Emit(ILOpCode.Stind_i4);
            }
            else
            {
                EmitArgument(call, i, CilTypes.Of(value.Type), ref copies);
                EmitStoreToAddress(value.Type, align, isVolatile: false);
            }

            offset += size;
        }

        EmitFrame();
    }

    private void EmitArgument(CallInst call, int index, CilType target, ref long copies, bool mayBeForeign = false)
    {
        var value = call.Operands[index];
        var attributes = index < call.ArgumentAttributes.Length ? call.ArgumentAttributes[index] : default;
        if (attributes.ByValType is { } type)
        {
            // The callee gets the address of a copy in this frame, which it may change
            copies = AlignUp(copies, Math.Max(16, attributes.ByValAlign));
            if (type.Size > 0)
            {
                EmitFrame();
                EmitPointerConstant(copies);
                _il.Emit(ILOpCode.Add);
                EmitAddressOfOffset();
                EmitAddress(value);
                EmitCopyBlock(type.Size);
            }

            EmitFrame();
            EmitPointerConstant(copies);
            _il.Emit(ILOpCode.Add);
            copies += type.Size;
            EmitConvert(_module.PointerType, target, signed: false);
            return;
        }

        // (the calling convention has a truth value as a byte of 0 or 1, by which a bool of .NET goes. The program's own functions look at
        // its one bit, as they do at the bits of every narrow integer)
        bool isTruth = mayBeForeign && value.Type is IntType { Bits: 1 };
        var extension = attributes.ZeroExtend || isTruth ? Extension.Zero : attributes.SignExtend ? Extension.Sign : Extension.Any;
        var from = CilTypes.Of(value.Type);
        if (from == target)
        {
            EmitTyped(value, extension);
        }
        else if (IsInteger(from) && IsInteger(target))
        {
            EmitValue(value, extension == Extension.Any ? Extension.Zero : extension);
            EmitConvert(from, target, signed: extension == Extension.Sign);
        }
        else
        {
            EmitDiscarded(value);
            EmitDefault(target);
        }
    }

    /// <summary>Evaluates a value that is kept on the stack and that nothing takes, for what evaluating it does.</summary>
    private void EmitDiscarded(Value value)
    {
        if (IsInlined(value))
        {
            EmitValue(value);
            _il.Emit(ILOpCode.Pop);
        }
    }

    /// <summary>Copies a constant number of bytes between the two host addresses on the stack (destination, source).</summary>
    private void EmitCopyBlock(long size)
    {
        if (size <= int.MaxValue)
        {
            if (size > FirstByteFirst)
            {
                // The first byte before the block (FirstByteFirst): the ranges do not overlap, so it is the byte
                // that the block puts there
                int source = AddressLocal;
                _il.StoreLocal(source);
                _il.Emit(ILOpCode.Dup);
                _il.LoadLocal(source);
                _il.Emit(ILOpCode.Ldind_u1);
                _il.Emit(ILOpCode.Stind_i1);
                _il.LoadLocal(source);
            }

            _il.LoadConstant((int)size);
            _il.Unaligned(1);
            _il.Emit(ILOpCode.Cpblk);
        }
        else
        {
            _il.LoadConstant(size);
            _il.EmitToken(ILOpCode.Call, _module.MemoryCopyToken, 3, 0);
        }
    }

    // ---- Inline assembly ----

    /// <summary>Whether assembly without an instruction is a barrier in the code (<see cref="ModuleCompiler.KeepsCompilerBarriers"/>).</summary>
    private bool IsCompilerBarrier(InlineAssembly assembly) => assembly.IsBarrier && _module.KeepsCompilerBarriers;

    private void EmitCompilerBarrier(InlineAssembly assembly)
    {
        if (IsCompilerBarrier(assembly))
        {
            EmitCompilerBarrier();
        }
    }

    /// <summary>
    /// What the JIT takes no load across. It is no instruction on x64. (On Arm64 it is <c>dmb ishld</c>, more than is asked
    /// for: .NET has no barrier that is for the JIT alone.)
    /// </summary>
    private void EmitCompilerBarrier() => Ops("ReadBarrier", CilType.Void);

    private void EmitInlineAssembly(CallInst call, InlineAsm asm)
    {
        var parsed = InlineAssembly.Parse(asm);
        switch (parsed.Kind)
        {
            case InlineAssemblyKind.Nothing:
                EmitCompilerBarrier(parsed);
                break;

            case InlineAssemblyKind.Identity:
                EmitValue(call.Operands[parsed.Results[0].Source]);
                EmitCompilerBarrier(parsed);
                StoreResult(call);
                break;

            case InlineAssemblyKind.StoreIdentity:
                foreach (var (address, source) in parsed.Stores)
                {
                    EmitAddress(call.Operands[address]);
                    EmitValue(call.Operands[source]);
                    EmitStoreToAddress(call.Operands[source].Type, 1, isVolatile: false);
                }

                EmitCompilerBarrier(parsed);
                if (parsed.Results is [var result])
                {
                    EmitValue(call.Operands[result.Source]);
                    StoreResult(call);
                }

                break;

            case InlineAssemblyKind.GlobalGet:
                EmitLoadState(_module.GetRegisterGlobal(parsed.Global!).Field);
                StoreResult(call);
                break;

            case InlineAssemblyKind.GlobalSet:
            {
                var global = _module.GetRegisterGlobal(parsed.Global!);
                EmitValue(call.Operands[0]);
                EmitStoreState(global.Field, global.Type);
                break;
            }

            case InlineAssemblyKind.MultiplyAndAdd:
                foreach (var factor in call.Operands.AsSpan(0, 2))
                {
                    EmitValue(factor);
                    if (TypeOf(factor) == CilType.I8)
                    {
                        _il.Emit(ILOpCode.Conv_u4);
                    }

                    _il.Emit(ILOpCode.Conv_u8);
                }

                _il.Emit(ILOpCode.Mul);
                EmitValue(call.Operands[2]);
                _il.Emit(ILOpCode.Add);
                StoreResult(call);
                break;

            case InlineAssemblyKind.Checksum:
                // What it writes is the low half of a register, whose upper half is zero then
                EmitChecksum(parsed.Instruction!, call.Operands[parsed.Sources.Sum], call.Operands[parsed.Sources.Data]);
                EmitConvert(CilType.I4, CilTypes.Of(call.Type), signed: false);
                StoreResult(call);
                break;

            case InlineAssemblyKind.Pause:
                Ops("Pause", CilType.Void);
                break;

            case InlineAssemblyKind.Fence:
                EmitFence();
                break;

            case InlineAssemblyKind.ThreadPointer:
                EmitThreadPointer($"inline assembly (\"{asm.AsmString.Trim()}\")");
                EmitConvert(_module.PointerType, CilTypes.Of(call.Type), signed: false);
                StoreResult(call);
                break;
        }
    }
}
