using System.Collections;
using Rilica.Compiler.Emit;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <content>
/// A function with places that a <c>longjmp</c> goes back to (<see cref="JumpTargets"/>). A jump is an exception of the
/// runtime's. All the function's blocks are in one <c>try</c>, whose filter takes a jump that goes to this call of the
/// function; what handles it notes which place and which value, and goes to the first block again, which goes on from
/// there. The filter runs before any method between the two is left, so a jump that goes nowhere leaves nothing.
/// </content>
/// <remarks>
/// <para>
/// A <c>try</c> is entered at its first instruction and nowhere else, which is why the function's first block looks at
/// the place: it is entered with none when the function is called. And it is left by <c>leave</c> alone, so a return
/// keeps its value in a local and leaves to the one <c>ret</c> after the handler.
/// </para>
/// <para>
/// A local of the method keeps what it holds when an exception is caught, so a value is there after a jump if nothing
/// else was given its local meanwhile. A value that is used after a jump is one that the first block is entered with
/// by the ways that the blocks say; what they do not say is that every call may come back to the first block. So such a
/// value has a local for itself from the function's start to its end (<see cref="KeepForJumps"/>). It holds what the
/// value was last given. That is what a variable of C has that was not written between the noting and the jump, and
/// what the code of a processor has, where a compiler keeps every such value in memory across a call of <c>setjmp</c>.
/// </para>
/// <para>
/// Such a function is one method, is inlined nowhere, and has no call that must be a tail call: its frame is what a
/// jump goes back to.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>The variable whose address says which call of the function a place is of; null for a function without places.</summary>
    private AllocaInst? _jumpAnchor;

    // What the handler has taken from a jump, and the value that a return leaves with
    private int _jumpLabelLocal = -1, _jumpValueLocal = -1, _jumpStackLocal = -1, _returnLocal = -1;
    private ILLabel _jumpsBegin, _jumpsReturn;

    private bool HasJumps => _jumpAnchor is not null;

    private void FindJumps()
    {
        const string Save = "llvm." + JumpTargets.Save;
        _jumpAnchor = _function.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<CallInst>()
            .FirstOrDefault(static call => call.IntrinsicName == Save)?.Operands[1] as AllocaInst;
        if (HasJumps)
        {
            _jumpLabelLocal = NewLocal(CilType.I4);
            _jumpValueLocal = NewLocal(CilType.I4);
            _jumpStackLocal = NewLocal(CilType.I8);
        }
    }

    /// <summary>Begins the code of the blocks.</summary>
    private void BeginJumps()
    {
        if (HasJumps)
        {
            _module.NoteNeverInlined();
            _jumpsBegin = _il.BeginTry();
            _jumpsReturn = _il.DefineLabel();
        }
    }

    /// <summary>Ends the code of the blocks: what takes a jump, and the return.</summary>
    private void EndJumps()
    {
        if (!HasJumps)
        {
            return;
        }

        _il.BeginFilter();
        EmitJumpFrame();
        _il.EmitToken(ILOpCode.Call, _module.Ops("IsJumpTo", SigType.Int32, SigType.Object, SigType.Int64), 2, 1);
        _il.EndFilter();
        foreach (var (helper, type, local) in (ReadOnlySpan<(string, SigType, int)>)
            [("JumpLabel", SigType.Int32, _jumpLabelLocal), ("JumpValue", SigType.Int32, _jumpValueLocal), ("JumpStack", SigType.Int64, _jumpStackLocal)])
        {
            if (local != _jumpStackLocal)
            {
                _il.Emit(ILOpCode.Dup);
            }

            _il.EmitToken(ILOpCode.Call, _module.Ops(helper, type, SigType.Object), 1, 1);
            _il.StoreLocal(local);
        }

        _il.Branch(ILOpCode.Leave, _jumpsBegin);
        _il.EndHandler();

        _il.MarkLabel(_jumpsReturn);
        if (_returnLocal >= 0)
        {
            _il.LoadLocal(_returnLocal);
        }

        EmitFrameRelease();
        _il.Emit(ILOpCode.Ret);
    }

    /// <summary>In the prologue: no place is asked for when the function is called.</summary>
    private void EmitNoJump(ILBuilder prologue)
    {
        if (HasJumps)
        {
            prologue.LoadConstant(0);
            prologue.Emit(ILOpCode.Dup);
            prologue.StoreLocal(_jumpLabelLocal);
            prologue.StoreLocal(_jumpValueLocal);
            prologue.LoadConstant(0L);
            prologue.StoreLocal(_jumpStackLocal);
        }
    }

    /// <summary>A return: out of the <c>try</c> that the function's blocks are in, to the code that returns.</summary>
    private void EmitReturnFromTry(Instruction instruction, ILLabel end)
    {
        if (instruction.Operands.Length == 1)
        {
            var attributes = _function.ReturnAttributes;
            EmitTyped(
                instruction.Operands[0],
                attributes.ZeroExtend ? Extension.Zero : attributes.SignExtend ? Extension.Sign : Extension.Any);
        }

        EmitLeave(instruction.Operands.Length == 1 ? CilTypes.Of(instruction.Operands[0].Type) : CilType.Void, end);
    }

    /// <summary>Leaves the <c>try</c> with the value of the function, if it has one, that is on the stack.</summary>
    private void EmitLeave(CilType type, ILLabel end)
    {
        if (type != CilType.Void)
        {
            if (_returnLocal < 0)
            {
                _returnLocal = NewLocal(type);
            }

            _il.StoreLocal(_returnLocal);
        }

        _il.Branch(ILOpCode.Leave, end);
    }

    /// <summary>
    /// Pushes what tells this call of the function from every other in the process: where a variable of its frame is in
    /// the host. The program's own pointer to it would not do: two programs beside each other have each a memory, and
    /// a frame of one is where a frame of the other is.
    /// </summary>
    private void EmitJumpFrame()
    {
        EmitAddress(_jumpAnchor!);
        _il.Emit(ILOpCode.Conv_u8);
    }

    /// <summary>Notes a place in the buffer: this call of the function, which of its places, and how far the stack is taken.</summary>
    private void EmitSaveJump(CallInst call)
    {
        EmitAddress(call.Operands[0]);
        EmitJumpFrame();
        EmitValue(call.Operands[2]);
        if (_module.UsesHostAddresses)
        {
            EmitRegionTop();
        }
        else
        {
            EmitLoadState(_module.StackPointer.Field);
            EmitConvert(_module.PointerType, CilType.I8, signed: false);
        }

        Ops("SaveJump", CilType.Void, CilType.Ptr, CilType.I8, CilType.I4, CilType.I8);
    }

    /// <summary>
    /// After a jump: gives the stack back as far as it was taken when the place was noted. The functions that the jump
    /// left have given nothing back.
    /// </summary>
    private void EmitRestoreAfterJump()
    {
        if (_module.UsesHostAddresses)
        {
            EmitRestoreRegion(() => _il.LoadLocal(_jumpStackLocal));
        }
        else
        {
            _il.LoadLocal(_jumpStackLocal);
            EmitConvert(CilType.I8, _module.PointerType, signed: false);
            EmitStoreState(_module.StackPointer.Field, _module.PointerType);
        }
    }

    /// <summary>
    /// Has every value that the function's first block is entered with keep its local: it is one of those that are
    /// used after a jump, and a jump may come while any other value is live.
    /// </summary>
    private static void KeepForJumps(BitArray kept, int[] start, int[] end)
    {
        for (int v = 0; v < kept.Length; v++)
        {
            if (kept[v])
            {
                (start[v], end[v]) = (int.MinValue, int.MaxValue);
            }
        }
    }
}
