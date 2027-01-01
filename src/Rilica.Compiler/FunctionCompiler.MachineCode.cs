using Rilica.Compiler.Emit;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <content>
/// What functions that were machine code ask of the compiler (<see cref="MachineCodeFunctions"/>): a stack that is one
/// piece of memory, whose position they read and write as machine code does its stack pointer.
/// </content>
/// <remarks>
/// <para>
/// A program with a memory of its own has one, that of C's variables, and the position is its stack pointer. A function
/// that begins with the machine's stack (<see cref="MachineCodeFunctions.EnterStack"/>) has it begin below its own frame, so
/// it writes the stack pointer whether it calls anything or not, and keeps what it was for its return. One that takes the
/// registers of a machine goes on with its caller's: what it reads there is what the caller has put there, and what it
/// writes below is the next that is free. A frame of its own would be between the two, so it has none.
/// </para>
/// <para>
/// Where pointers are addresses of the host, the frames are on the stack of the thread, and the machine's stack is another
/// memory (<c>MachineStack</c>). Its position is no local of a method, and the runtime does not take it back when an exception
/// leaves the function: all blocks of a function that begins with it are in one <c>try</c>, whose <c>finally</c> does, and so
/// are the calls of its parts where it is several methods. That is as well why a <c>longjmp</c>, which is an exception, has
/// nothing to say of it.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>
    /// What is added to the address of a <c>va_list</c> that a function gets for its variable arguments, so that it can tell
    /// it from that of the arguments themselves, which are at multiples of 8 (<see cref="MachineCodeFunctions.List"/>).
    /// </summary>
    internal const int ListMark = 1;

    private bool _entersMachineStack;
    private int _machineStackLocal = -1;
    private ILLabel _machineStackReturn;

    /// <summary>Whether the function has to give back what it takes of the machine's stack, which is no part of its frame.</summary>
    private bool KeepsMachineStack => _entersMachineStack && _module.UsesHostAddresses;

    /// <summary>Whether the function is one between whose caller's stack and its own there is to be nothing.</summary>
    private bool HasNoFrame => _function.TakesRegisters && !_module.UsesHostAddresses;

    private void FindMachineStack()
    {
        _entersMachineStack = _function.Blocks
            .SelectMany(static block => block.Instructions)
            .Any(static instruction => instruction is CallInst { Callee: Function { Name: MachineCodeFunctions.EnterStack } });
        if (KeepsMachineStack)
        {
            _machineStackLocal = NewLocal(CilType.I8);
        }
    }

    /// <summary>A check of what the passes before have made of the function: nothing that needs a frame, where there may be none.</summary>
    private void CheckFrame()
    {
        if (HasNoFrame && (_frameSize > 0 || _needsEntryStack))
        {
            throw new InvalidOperationException($"{_function.Name}, which was machine code, has a frame of its own ({_frameSize} bytes)");
        }
    }

    /// <summary>In the prologue: notes where the stack of the machine was when the function was called.</summary>
    private void EmitEnterMachineStack(ILBuilder prologue)
    {
        if (KeepsMachineStack)
        {
            prologue.EmitToken(ILOpCode.Call, _module.MachineStack("Enter", SigType.Int64), 0, 1);
            prologue.StoreLocal(_machineStackLocal);
        }
    }

    private void BeginMachineStack()
    {
        if (KeepsMachineStack)
        {
            _module.NoteNeverInlined();
            _il.BeginTry();
            _machineStackReturn = _il.DefineLabel();
        }
    }

    private void EndMachineStack()
    {
        if (!KeepsMachineStack)
        {
            return;
        }

        _il.BeginFinally();
        _il.LoadLocal(_machineStackLocal);
        _il.EmitToken(ILOpCode.Call, _module.MachineStack("set_Position", SigType.Void, SigType.Int64), 1, 0);
        _il.EndFinally();
        _il.MarkLabel(_machineStackReturn);
        if (_returnLocal >= 0)
        {
            _il.LoadLocal(_returnLocal);
        }

        _il.Emit(ILOpCode.Ret);
    }

    private void EmitForMachineCode(CallInst call, string name)
    {
        switch (name)
        {
            case MachineCodeFunctions.EnterStack:
                if (KeepsMachineStack)
                {
                    _il.LoadLocal(_machineStackLocal);
                }
                else
                {
                    // (the frame's lower end, which the prologue has made the stack pointer)
                    _il.LoadLocal(FrameLocal);
                    EmitConvert(_module.PointerType, CilType.I8, signed: false);
                }

                StoreResult(call);
                break;

            case MachineCodeFunctions.Stack:
                if (_module.UsesHostAddresses)
                {
                    _il.EmitToken(ILOpCode.Call, _module.MachineStack("get_Position", SigType.Int64), 0, 1);
                }
                else
                {
                    EmitLoadState(_module.StackPointer.Field);
                    EmitConvert(_module.PointerType, CilType.I8, signed: false);
                }

                StoreResult(call);
                break;

            case MachineCodeFunctions.SetStack:
                EmitValue(call.Operands[0]);
                if (_module.UsesHostAddresses)
                {
                    _il.EmitToken(ILOpCode.Call, _module.MachineStack("set_Position", SigType.Void, SigType.Int64), 1, 0);
                }
                else
                {
                    EmitConvert(CilType.I8, _module.PointerType, signed: false);
                    EmitStoreState(_module.StackPointer.Field, _module.PointerType);
                }

                break;

            case MachineCodeFunctions.Call:
            {
                var signature = _module.RegistersSignature;
                EmitValue(call.Operands[0]);
                EmitTableEntry(call.Operands[1], _module.TypeId(signature));
                _il.Emit(ILOpCode.Ldind_i);
                EmitStateArgumentBelow(CilType.Ptr);
                _il.EmitToken(ILOpCode.Calli, _module.CalliToken(signature), _module.ArgumentCount(signature) + 1, 0);
                break;
            }

            case MachineCodeFunctions.Shape:
                EmitLoadState(_module.FunctionsField);
                EmitValue(call.Operands[0]);
                _il.EmitToken(ILOpCode.Callvirt, _module.ShapeOfTable, 2, 1);
                StoreResult(call);
                break;

            case MachineCodeFunctions.List:
                EmitValue(call.Operands[0]);
                EmitPointerConstant(ListMark);
                _il.Emit(ILOpCode.Add);
                StoreResult(call);
                break;

            case MachineCodeFunctions.HasAes or MachineCodeFunctions.HasSha2:
                _il.EmitToken(ILOpCode.Call, _module.MachineCpu(name == MachineCodeFunctions.HasAes ? "get_HasAes" : "get_HasSha2", SigType.Boolean), 0, 1);
                StoreResult(call);
                break;

            case MachineCodeFunctions.Illegal:
                _il.EmitToken(ILOpCode.Call, _module.MachineCpu("Refuse", SigType.Void), 0, 0);
                break;

            case MachineCodeFunctions.Expect:
            {
                var isExpected = _il.DefineLabel();
                EmitValue(call.Operands[0]);
                EmitValue(call.Operands[1]);
                _il.Branch(ILOpCode.Beq, isExpected);
                EmitUnreachable();
                _il.MarkLabel(isExpected);
                break;
            }

            case MachineCodeFunctions.Clock or MachineCodeFunctions.ClockFrequency:
                _il.EmitToken(ILOpCode.Call, _module.MachineCpu(name == MachineCodeFunctions.Clock ? "get_Clock" : "get_ClockFrequency", SigType.Int64), 0, 1);
                StoreResult(call);
                break;

            case MachineCodeFunctions.Identity:
                EmitValue(call.Operands[0]);
                _il.EmitToken(ILOpCode.Call, _module.MachineCpu("Identity", SigType.Int64, SigType.Int32), 1, 1);
                StoreResult(call);
                break;

            case MachineCodeFunctions.SetPointControl:
                EmitValue(call.Operands[0]);
                _il.EmitToken(ILOpCode.Call, _module.MachineCpu("SetPointControl", SigType.Void, SigType.Int64), 1, 0);
                break;

            default:
                throw new CompileException($"nothing is known by the name '{name}'");
        }
    }
}
