using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes what a counter or a pointer is next, where that is only handed on to a phi, behind the last use of what it is now in the same block, before a function
/// is compiled.
/// </summary>
/// <remarks>
/// For <c>found[n++] = x</c> LLVM has the sum in front of the store. In this order both numbers are there at once: they need two locals and two registers, and a
/// copy on the way on. The other way round the phi, the sum, and the next phi are one local, and the sum is one instruction on it.
/// </remarks>
internal static class StepsAfterUses
{
    public static void Run(Function function)
    {
        List<(Instruction Step, Instruction From)>? steps = null;
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (FromOf(instruction) is { } from)
            {
                (steps ??= []).Add((instruction, from));
            }
        }

        if (steps is null)
        {
            return;
        }

        // What is taken by anything but phis has to be where it is
        var taken = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var handedOn = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var usedElsewhere = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            (instruction is PhiInst ? handedOn : taken).UnionWith(instruction.Operands);
            usedElsewhere.UnionWith(instruction.Operands.Where(operand => operand is Instruction { Parent: var block } && (block != instruction.Parent || instruction is PhiInst)));
        }

        // (and the present number is there behind the block anyway if another block needs it)
        steps.RemoveAll(step => taken.Contains(step.Step) || !handedOn.Contains(step.Step) || (step.From.Parent == step.Step.Parent && usedElsewhere.Contains(step.From)));
        foreach (var inBlock in steps.GroupBy(static step => step.Step.Parent))
        {
            var instructions = inBlock.Key.Instructions;
            foreach (var (step, from) in inBlock)
            {
                // (to the block's end: what is computed of the present number may itself be left to an instruction further down that uses it. A comparison is left to the
                // jump so, behind which there is no place)
                int at = instructions.IndexOf(step), last = instructions.FindLastIndex(user => Array.IndexOf(user.Operands, from) >= 0);
                if (last > at && last < instructions.Count - 1 && !(instructions[last] is ICmpInst && instructions[^1].Operands.Contains(instructions[last])))
                {
                    instructions.RemoveAt(at);
                    instructions.Insert(instructions.Count - 1, step);
                }
            }
        }
    }

    /// <summary>What a number or a pointer is a constant step away from, if an instruction computes one so.</summary>
    private static Instruction? FromOf(Instruction instruction) => instruction switch
    {
        { Op: Opcode.Add or Opcode.Sub, Type: IntType, Operands: [Instruction from, ConstantInt] } => from,
        GetElementPtrInst { Type: PointerType, Operands: [Instruction from, ConstantInt] } => from,
        _ => null,
    };
}
