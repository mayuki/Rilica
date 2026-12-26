using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <summary>
/// The calls that a program says must be tail calls (<c>musttail</c>): a call with the prefix <c>tail.</c>, and a
/// <c>ret</c> after it.
/// </summary>
/// <remarks>
/// <para>
/// The JIT makes a jump of such a call where the callee's arguments take no more of the stack than the caller's, and
/// those of the call are of the same types in LLVM's IR. Where it cannot (the method has <c>localloc</c>), the runtime
/// makes the call after the method has returned; Native AOT has nothing for that, and makes an ordinary call. A method
/// with the prefix is optimized from its first call on, and is inlined nowhere.
/// </para>
/// <para>
/// A call that is only marked <c>tail</c> has no prefix. The program does not depend on it, and the prefix would cost the
/// inlining.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>
    /// Whether a call is compiled to a tail call. An import is not called so, since the host's code does not go on with
    /// the chain, and neither is a function that turns out to return something else.
    /// </summary>
    private bool IsTailCall(CallInst call) => call.IsMustTail && !HasJumps && call.Callee switch
    {
        InlineAsm or Function { IsBuiltin: true } => false,
        Function function => _program.ResolveFunction(function) is DefinedFunction target && ReturnsAsThis(target.Type),
        GlobalAlias alias when _program.ResolveFunction(alias) is { } target => target is DefinedFunction && ReturnsAsThis(target.Type),
        _ => ReturnsAsThis(call.FunctionType),
    };

    private bool ReturnsAsThis(FunctionType type) => _module.LowerStrictly(type).Return == _module.LowerStrictly(_type).Return;

    /// <summary>The tail call that a return belongs to, which has returned already.</summary>
    private bool IsAfterTailCall(Instruction instruction)
    {
        var instructions = instruction.Parent.Instructions;
        return instructions.Count > 1 && instructions[^1] == instruction && instructions[^2] is CallInst call && IsTailCall(call);
    }

    /// <summary>
    /// What a call that must be a tail call cannot have: this function's frame is given up before the callee runs, and what
    /// the call would pass in it with it.
    /// </summary>
    private void CheckTailCall(CallInst call, Action<string, Instruction> report)
    {
        if (Array.Exists(call.ArgumentAttributes, static attributes => attributes.ByValType is not null))
        {
            report("a call that must be a tail call (musttail) and passes a structure in memory (byval) is not supported", call);
        }

        if (call.Parent.Instructions is not [.., CallInst last, { Op: Opcode.Ret }] || last != call)
        {
            report("a call that must be a tail call (musttail) and that no return follows is not supported", call);
        }

        if (HasJumps)
        {
            // (the frame would be given up, and it is what a jump goes back to)
            report("a call that must be a tail call (musttail) in a function that calls setjmp is not supported", call);
        }
    }

    /// <summary>Ends the function with a call whose arguments are on the stack: the frame is not there any more when the callee runs.</summary>
    private void EmitTailCall(ILOpCode operation, int token, int pops, int pushes)
    {
        EmitFrameRelease();
        _il.Emit(ILOpCode.Tail);
        _il.EmitToken(operation, token, pops, pushes);
        _il.Emit(ILOpCode.Ret);
    }
}
