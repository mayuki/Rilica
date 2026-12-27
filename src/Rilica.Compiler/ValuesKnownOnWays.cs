using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Leaves a variable what it is on a way on which it is known to be the constant that it would become, before a function is
/// compiled.
/// </summary>
/// <remarks>
/// LLVM puts the constant for a value wherever a branch has compared the two, so that <c>if (trap) { trap = …; }</c> at the end of
/// each instruction of an interpreter assigns 0 to <c>trap</c> on the way where it was 0. LLVM's back ends take such assignments
/// out again (<c>AArch64RedundantCopyElimination</c>, and the like for other processors); the JIT does not. It is done for a phi on
/// the way that the branch itself leads to, where the value was needed until then in any case, and only where what the phi makes
/// is the next value of the same variable: that is one local, and the assignment is gone.
/// </remarks>
internal static class ValuesKnownOnWays
{
    /// <summary>The most phis that lead from one to the next value of the same variable.</summary>
    private const int MostPhis = 4;

    public static void Run(Function function)
    {
        Dictionary<PhiInst, List<PhiInst>>? next = null;
        foreach (var block in function.Blocks)
        {
            foreach (var phi in PhisOf(block))
            {
                for (int i = 0; i < phi.Operands.Length; i++)
                {
                    if (phi.Operands[i] is ConstantInt constant && KnownToBe(constant, phi.IncomingBlocks[i], block) is { } known &&
                        LeadsTo(phi, known, MostPhis, next ??= NextOf(function)))
                    {
                        phi.Operands[i] = known;
                    }
                }
            }
        }
    }

    private static IEnumerable<PhiInst> PhisOf(BasicBlock block) => block.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>();

    /// <summary>The phi that is a constant wherever a block's branch leads to another.</summary>
    private static PhiInst? KnownToBe(ConstantInt constant, BasicBlock from, BasicBlock to) =>
        from.Terminator is BranchInst { IsConditional: true, Operands: [ICmpInst { Predicate: IntPredicate.Eq or IntPredicate.Ne, Operands: [PhiInst compared, ConstantInt with] } compare, ..] } branch &&
        with.Value == constant.Value && branch.TrueTarget != branch.FalseTarget &&
        to == (compare.Predicate == IntPredicate.Eq ? branch.TrueTarget : branch.FalseTarget)
            ? compared
            : null;

    /// <summary>The phis that each phi is a value of.</summary>
    private static Dictionary<PhiInst, List<PhiInst>> NextOf(Function function)
    {
        var next = new Dictionary<PhiInst, List<PhiInst>>(ReferenceEqualityComparer.Instance);
        foreach (var phi in function.Blocks.SelectMany(PhisOf))
        {
            foreach (var value in phi.Operands.OfType<PhiInst>().Distinct())
            {
                if (!next.TryGetValue(value, out var users))
                {
                    next[value] = users = [];
                }

                users.Add(phi);
            }
        }

        return next;
    }

    private static bool LeadsTo(PhiInst phi, PhiInst wanted, int steps, Dictionary<PhiInst, List<PhiInst>> next) =>
        phi == wanted || (steps > 0 && next.TryGetValue(phi, out var users) && users.Exists(user => LeadsTo(user, wanted, steps - 1, next)));
}
