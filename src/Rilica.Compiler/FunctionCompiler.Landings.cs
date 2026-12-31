using System.Reflection.Metadata.Ecma335;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <content>
/// Calls that an exception of the program's language may come out of, for a landing pad of the function (<see cref="Unwinding"/>).
/// Such an exception is one of the runtime's (<c>UnwindException</c>), which carries a pointer to the program's own. The call is in
/// a <c>try</c>, from <see cref="Unwinding.Begin"/> to the branch, with a <c>catch</c> of that type alone.
/// </content>
/// <remarks>
/// <para>
/// What catches it does nothing but leave. Whatever comes then is ordinary code of the method: the pad itself, which may be in
/// another method (<see cref="MethodPlan"/>) and may take memory from the stack, and before it what finds out whether the pad takes
/// the exception. One that it does not take is thrown again there. To throw it out of the handler would keep each of the frames that
/// it passes, with some kilobytes of the runtime's for each, until it is caught.
/// </para>
/// <para>
/// Exceptions of other kinds pass (the end of the program or of a thread, a <c>longjmp</c>, a trap), and nothing is cleaned up for
/// them, as nothing is for a program's <c>exit</c>. So does the exception of another program that is in the process, which a
/// callback can lead to: its pointer means nothing here.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    // What was caught, and where the program's stack pointer was before the call, in a function that moves it. (Neither holds
    // anything from one block to another)
    private int _caughtLocal = -1, _stackAtCallLocal = -1;
    private bool? _movesStack;

    /// <summary>
    /// Whether the program's stack pointer is elsewhere at a call than where the function has put it when it began: it has variables
    /// that are not in its frame. (With addresses of the host those are the method's own.)
    /// </summary>
    private bool MovesStack => _movesStack ??= !_module.UsesHostAddresses &&
        _function.Blocks.Exists(block => block.Instructions.Exists(instruction => instruction is AllocaInst alloca && !_frameOffsets.ContainsKey(alloca)));

    private void EmitBeginLanding()
    {
        if (MovesStack)
        {
            EmitLoadState(_module.StackPointer.Field);
            _il.StoreLocal(_stackAtCallLocal >= 0 ? _stackAtCallLocal : _stackAtCallLocal = NewScratch(_module.PointerType));
        }

        _il.BeginTry();
    }

    /// <summary>Ends the <c>try</c>, and goes on to one of the two blocks that follow.</summary>
    private void EmitLanding(BranchInst branch, CallInst landed)
    {
        ILLabel returned = _il.DefineLabel(), caught = _il.DefineLabel();
        if (_caughtLocal < 0)
        {
            _caughtLocal = NewScratch(CilType.Exception);
        }

        _il.Branch(ILOpCode.Leave, returned);
        _il.BeginCatch(MetadataTokens.GetToken(_module.UnwindExceptionType));
        _il.StoreLocal(_caughtLocal);
        _il.Branch(ILOpCode.Leave, caught);
        _il.EndHandler();

        // Where the exception came out of the call, what follows the call has put no value at rest into its common local
        _restsHeld = 0;

        // The exception is where the pad reads it, and the functions that it has left have given nothing of the stack back
        _il.MarkLabel(caught);
        var kept = landed.Operands[0];
        EmitAddress(kept);
        _il.LoadLocal(_caughtLocal);
        EmitOwnerOfExceptions();
        _il.EmitToken(ILOpCode.Call, _module.Ops("Caught", SigType.Int64, SigType.Class(_module.UnwindExceptionType), SigType.Object), 2, 1);
        EmitStorePointer();
        if (!_module.UsesHostAddresses)
        {
            _il.LoadLocal(MovesStack ? _stackAtCallLocal : FrameLocal);
            EmitStoreState(_module.StackPointer.Field, _module.PointerType);
        }

        if (landed.Operands is [_, Function lander, .. var asked])
        {
            // Only some exceptions are for the pad
            var target = (DefinedFunction)_program.ResolveFunction(lander)!;
            EmitValue(kept);
            foreach (var argument in asked)
            {
                EmitValue(argument);
            }

            EmitStateArgument();
            _il.EmitToken(ILOpCode.Call, _module.MethodToken(target), _module.ArgumentCount(_module.LowerStrictly(target.Type)), 1);
            _il.LoadLocal(_caughtLocal);
            _il.EmitToken(ILOpCode.Call, _module.Ops("ThrowUnlessTaken", SigType.Void, SigType.Int32, SigType.Class(_module.UnwindExceptionType)), 2, 0);
        }
        else
        {
            // One that only cleans up is entered with 0 for what it takes the exception for
            EmitAddress(kept, CilTypes.SizeOf(_module.PointerType));
            _il.LoadConstant(0);
            _il.Emit(ILOpCode.Stind_i4);
        }

        EmitEdge(branch.Parent, branch.TrueTarget, alwaysJump: true);
        _il.MarkLabel(returned);
        EmitEdge(branch.Parent, branch.FalseTarget!);
    }

    private void EmitThrowLanguageException(Value exception)
    {
        EmitValue(exception);
        EmitConvert(_module.PointerType, CilType.I8, signed: false);
        EmitOwnerOfExceptions();
        EmitThrow("Unwind", SigType.Int64, SigType.Object);
    }

    /// <summary>Pushes the object by which an exception of this run of the program is known from others that are in the process.</summary>
    private void EmitOwnerOfExceptions() => EmitLoadState(_module.MemoryObjectField ?? _module.FunctionsField);

    /// <summary>Stores a number of 64 bits as a pointer of the program's at the address below it.</summary>
    private void EmitStorePointer()
    {
        EmitConvert(CilType.I8, _module.PointerType, signed: false);
        _il.Emit(_module.PointerType == CilType.I4 ? ILOpCode.Stind_i4 : ILOpCode.Stind_i8);
    }
}
