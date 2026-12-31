using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Takes the blocks that no way from a function's start leads to out of it, before the other passes look at them.</summary>
/// <remarks>
/// In such a block a value may be computed from itself (<c>%n = add i32 %n, 1</c>), as every way that leads there has computed it before. A pass
/// that goes from a value to what it is computed from, or to what takes it, went round without end. Clang leaves none after it has optimized.
/// </remarks>
internal static class UnreachedBlocks
{
    public static void Run(Function function)
    {
        var blocks = function.Blocks;
        var reached = new HashSet<BasicBlock>(ReferenceEqualityComparer.Instance) { blocks[0] };
        var next = new Stack<BasicBlock>(reached);
        while (next.TryPop(out var block))
        {
            foreach (var target in Dominators.SuccessorsOf(block.Terminator))
            {
                if (reached.Add(target))
                {
                    next.Push(target);
                }
            }
        }

        if (reached.Count == blocks.Count)
        {
            return;
        }

        foreach (var phi in reached.SelectMany(static block => block.Instructions.OfType<PhiInst>()).Where(phi => !Array.TrueForAll(phi.IncomingBlocks, reached.Contains)))
        {
            phi.Operands = [.. phi.Operands.Where((_, i) => reached.Contains(phi.IncomingBlocks[i]))];
            phi.IncomingBlocks = Array.FindAll(phi.IncomingBlocks, reached.Contains);
        }

        function.SetBlocks([.. blocks.Where(reached.Contains)]);
    }
}
