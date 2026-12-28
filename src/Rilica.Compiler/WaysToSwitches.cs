using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Lets each way to a <c>switch</c> lead there by itself, where the ways of a loop back to it meet in a block that does nothing
/// but say which values they come with, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// LLVM gives each loop one block that goes back to its start. In an interpreter, where every instruction of the program ends with
/// the jump to the next, this is one more jump for each, and one more assignment of all that the loop carries: from the end of
/// the instruction to the phis of this block, and from there to those of the start. LLVM's back ends put the start itself in the
/// place of each such jump; what remains here is one jump, and one assignment.
/// </para>
/// <para>
/// It is for the starts that end with a <c>switch</c>. Of the start of another loop the JIT knows more when one block goes
/// back to it.
/// </para>
/// </remarks>
internal static class WaysToSwitches
{
    public static void Run(Function function)
    {
        for (int i = function.Blocks.Count - 1; i > 0; i--)
        {
            if (function.Blocks[i] is { Number: 0, Terminator: BranchInst { IsConditional: false, TrueTarget: { Terminator: SwitchInst } start } } between &&
                between != start && between.Instructions.Take(between.Instructions.Count - 1).All(static instruction => instruction is PhiInst))
            {
                Join(function, between, start);
            }
        }
    }

    private static void Join(Function function, BasicBlock between, BasicBlock start)
    {
        // What comes from the block may be known only to the phis at the start, and none of its ways may lead there already. (One to a
        // landing pad keeps its block: WaysToPads)
        var before = new HashSet<BasicBlock>(ReferenceEqualityComparer.Instance);
        foreach (var block in function.Blocks)
        {
            var targets = Dominators.SuccessorsOf(block.Terminator).ToHashSet<BasicBlock>(ReferenceEqualityComparer.Instance);
            if (targets.Contains(between))
            {
                if (targets.Contains(start) || block.Terminator is IndirectBrInst or BranchInst { IsOfLanding: true })
                {
                    return;
                }

                before.Add(block);
            }

            foreach (var instruction in block.Instructions)
            {
                if (instruction is CallInst { Callee: PhiInst { Parent: var home } } && home == between)
                {
                    return;
                }

                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (instruction.Operands[i] is PhiInst { Parent: var parent } && parent == between &&
                        !(block == start && instruction is PhiInst phi && phi.IncomingBlocks[i] == between))
                    {
                        return;
                    }
                }
            }
        }

        foreach (var phi in start.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>())
        {
            var value = phi.Operands[Array.IndexOf(phi.IncomingBlocks, between)];
            var ways = phi.Operands.Zip(phi.IncomingBlocks).Where(way => way.Second != between)
                .Concat(before.Select(block => (value is PhiInst passed && passed.Parent == between ? passed.Operands[Array.IndexOf(passed.IncomingBlocks, block)] : value, block)))
                .ToArray();
            (phi.Operands, phi.IncomingBlocks) = (Array.ConvertAll(ways, static way => way.Item1), Array.ConvertAll(ways, static way => way.Item2));
        }

        foreach (var block in before)
        {
            var terminator = Redirected(block.Terminator, between, start);
            (terminator.Parent, terminator.Location) = (block, block.Terminator.Location);
            block.Instructions[^1] = terminator;
        }

        function.RemoveBlock(between);
    }

    private static Instruction Redirected(Instruction terminator, BasicBlock from, BasicBlock to)
    {
        return terminator switch
        {
            BranchInst branch => new BranchInst
            {
                Type = branch.Type, Op = branch.Op, Operands = branch.Operands, TrueWeight = branch.TrueWeight, FalseWeight = branch.FalseWeight,
                TrueTarget = Now(branch.TrueTarget), FalseTarget = branch.FalseTarget is { } other ? Now(other) : null,
            },
            SwitchInst @switch => new SwitchInst
            {
                Type = @switch.Type, Op = @switch.Op, Operands = @switch.Operands,
                DefaultTarget = Now(@switch.DefaultTarget), Cases = Array.ConvertAll(@switch.Cases, way => (way.Value, Now(way.Target))),
                IsAlwaysACase = @switch.IsAlwaysACase,
            },
            _ => throw new InvalidOperationException($"{terminator} leads to no block that can be another"),
        };

        BasicBlock Now(BasicBlock target) => target == from ? to : target;
    }
}
