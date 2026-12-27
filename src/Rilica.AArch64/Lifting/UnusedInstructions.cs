using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Takes out of a function what computes values that nothing uses.</summary>
internal static class UnusedInstructions
{
    /// <param name="dropped">What is to be taken out as well, whatever it does.</param>
    /// <returns>What was taken out.</returns>
    public static List<Instruction> Drop(Function function, IReadOnlySet<Instruction> dropped)
    {
        var used = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Instruction>();
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (HasEffect(instruction) && !dropped.Contains(instruction) && used.Add(instruction))
            {
                pending.Push(instruction);
            }
        }

        while (pending.TryPop(out var user))
        {
            foreach (var operand in user.Operands)
            {
                if (operand is Instruction made && used.Add(made))
                {
                    pending.Push(made);
                }
            }
        }

        var unused = new List<Instruction>();
        foreach (var block in function.Blocks)
        {
            unused.AddRange(block.Instructions.Where(instruction => !used.Contains(instruction)));
            block.Instructions.RemoveAll(instruction => !used.Contains(instruction));
        }

        return unused;
    }

    /// <summary>
    /// Whether an instruction does more than give a value. (A load does not: one whose value nobody uses need not be done.)
    /// Entering the stack does: it has the function give back what others that it calls take, also where it takes none.
    /// </summary>
    private static bool HasEffect(Instruction instruction) =>
        instruction.IsTerminator || instruction.Type.IsVoid || instruction is AtomicCmpXchgInst or AtomicRMWInst or LoadInst { Ordering: not AtomicOrdering.NotAtomic } ||
        instruction is CallInst { Callee: not Function { IsBuiltin: true } or Function { Name: MachineCodeFunctions.EnterStack } };
}
