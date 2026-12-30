using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Shares dominance and loop information across the optimization passes of one function.</summary>
internal sealed class FunctionControlFlow(Function function)
{
    private Dominators? _dominators;

    public Function Function { get; } = function;

    public Dominators Dominators
    {
        get
        {
            if (_dominators is null || !Matches(_dominators.Successors))
            {
                _dominators = new Dominators(Function);
            }

            return _dominators;
        }
    }

    // A pass can retarget a jump, edit switch cases in place or renumber blocks. Dominators depends
    // only on the ordered, distinct successor indices, including those of unreachable blocks.
    private bool Matches(int[][] successors)
    {
        if (Function.Blocks.Count != successors.Length)
        {
            return false;
        }

        for (int i = 0; i < successors.Length; i++)
        {
            var terminator = Function.Blocks[i].Terminator;
            var targets = successors[i];
            bool same = terminator switch
            {
                BranchInst { TrueTarget.Index: var first, FalseTarget.Index: var second } when first != second =>
                    targets is [var a, var b] && a == first && b == second,
                BranchInst branch => targets is [var only] && only == branch.TrueTarget.Index,
                SwitchInst or IndirectBrInst => Dominators.SuccessorsOf(terminator)
                    .Select(static block => block.Index).Distinct().SequenceEqual(targets),
                _ => targets.Length == 0,
            };
            if (!same)
            {
                return false;
            }
        }

        return true;
    }
}
