using System.Reflection.Metadata;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Addresses of elements whose index has 32 bits. Arm64 loads and stores with such an index in one instruction, which extends
/// it to 64 bits and multiplies it by the element's size.
/// </summary>
/// <remarks>
/// <para>The JIT uses that where the index is the second operand of the addition (<c>Lowering::TryCreateAddrMode</c> takes
/// the first as the base). But of two operands it computes the one first that takes more registers, and swaps them for it
/// (<c>Compiler::gtSetEvalOrder</c>): then an index computed in place, of two values, is the first, and is extended by an
/// instruction of its own. In a loop that goes from one element to the next by an index that was loaded, as zlib's search
/// for a match does along its chains, every turn waits for it.</para>
/// <para>An index that is a local is not swapped. To put it in one is not enough, since the JIT puts what is stored back in
/// the place of the local where the next statement is its only use (<c>Compiler::fgForwardSub</c>). So another statement
/// that uses it is between the two, and one that leaves no code: a checked conversion that cannot overflow, of which nothing
/// takes the result, is gone before the JIT orders operands (<c>Compiler::fgOptimizeCast</c>).</para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    // The instruction whose value is computed now, with all that is computed in place for it
    private Instruction? _emitted;

    /// <summary>
    /// Pushes the address of an element whose index is computed of the element that was loaded before it, in the way that has
    /// the JIT leave the index to the instruction. False where the JIT does so anyway, or cannot: nothing is pushed then.
    /// </summary>
    /// <remarks>The index is held in the local that the load is about to write, and that the element before is in. What was
    /// there is not needed any more, so that this takes no register: x64, which has every such address in the instruction,
    /// gets no other code for it, or one copy less.</remarks>
    private bool TryEmitElementAddress(Value pointer, LoadInst load)
    {
        // (what is loaded may be extended on the way)
        var written = IsInlined(load) && _emitted is { Op: Opcode.ZExt or Opcode.SExt } extension && extension.Operands[0] == load ? _emitted : load;
        var indices = new List<(Value Index, long Size)>(1);
        if (pointer is not GetElementPtrInst { Type: PointerType } element || !IsInlined(element) || !NeedsLocal(written) ||
            CilTypes.Of(written.Type) != CilType.I4 || OffsetOf(element, indices) is not (0, true) ||
            indices is not [(Instruction { Op: Opcode.ZExt or Opcode.SExt } extended, var size)] || size != load.Type.StoreSize || !IsInlined(extended) ||
            extended.Operands[0] is not Instruction { Type: IntType { Bits: 32 } } index || RegistersOf(index) <= RegistersOf(element.Operands[0]))
        {
            return false;
        }

        int held = SlotsOf(written)[0];
        if (!Takes(index, held))
        {
            // (one that no other element leads to has other work beside it, and on x64 it would take a register more)
            return false;
        }

        bool isSigned = extended.Op == Opcode.SExt;
        EmitValue(element.Operands[0]);
        EmitValue(index);
        _il.StoreLocal(held);
        _il.LoadLocal(held);
        _il.Emit(isSigned ? ILOpCode.Conv_ovf_i8 : ILOpCode.Conv_ovf_u8_un);
        _il.Emit(ILOpCode.Pop);
        _il.LoadLocal(held);
        _il.Emit(isSigned ? ILOpCode.Conv_i8 : ILOpCode.Conv_u8);
        if (size != 1)
        {
            EmitPointerConstant(size);
            _il.Emit(ILOpCode.Mul);
        }

        _il.Emit(ILOpCode.Add);
        _il.Emit(ILOpCode.Conv_u);
        return true;
    }

    /// <summary>Whether a value that is computed in place is computed from what a local holds.</summary>
    private bool Takes(Value value, int local) => value is Instruction instruction &&
        (IsInlined(instruction) ? instruction.Operands.Any(operand => Takes(operand, local)) : instruction is not AllocaInst && SlotsOf(instruction)[0] == local);

    /// <summary>
    /// How many registers it takes to compute a value where it is used, as the JIT reckons it: two that take as many are one
    /// more together, and one of two that take different numbers is computed while nothing else is held. A constant is in the
    /// instruction, but for one of more than 16 bits: that is made once and held for all that use it.
    /// </summary>
    private int RegistersOf(Value value) => value switch
    {
        ConstantInt { SExtValue: < -0xFFFF or > 0xFFFF } => 1,
        IR.Constant => 0,
        Instruction { Operands: [var left, var right] } both when IsInlined(both) && both.Op is >= Opcode.Add and <= Opcode.Xor or Opcode.GetElementPtr =>
            RegistersOf(left) is var one && RegistersOf(right) is var other && one == other ? one + 1 : Math.Max(one, other),
        Instruction { Operands: [var from] } instruction when IsInlined(instruction) && instruction.Op is Opcode.Load or Opcode.Trunc or Opcode.ZExt or Opcode.SExt =>
            Math.Max(RegistersOf(from), 1),
        _ => 1,
    };
}
