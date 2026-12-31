using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Which block every way to a block of a function leads through: the blocks that dominate it. What is computed in one of
/// those is there in the block.
/// </summary>
internal sealed class Dominators
{
    private IReadOnlyList<(int Header, IReadOnlyList<int> Latches, IReadOnlySet<int> Blocks)>? _loops;
    private readonly int[] _numberOf;
    private readonly int[] _of;
    private readonly List<int>[] _predecessors;

    public Dominators(Function function)
    {
        int count = function.Blocks.Count;
        Successors = SuccessorsOf(function);

        var order = new List<int>(count);
        _numberOf = new int[count];
        Array.Fill(_numberOf, -1);
        var visited = new bool[count];
        var stack = new Stack<(int Block, int Next)>();
        var postorder = new List<int>(count);
        stack.Push((0, 0));
        visited[0] = true;
        while (stack.Count > 0)
        {
            var (block, next) = stack.Pop();
            if (next < Successors[block].Length)
            {
                stack.Push((block, next + 1));
                int successor = Successors[block][next];
                if (!visited[successor])
                {
                    visited[successor] = true;
                    stack.Push((successor, 0));
                }
            }
            else
            {
                postorder.Add(block);
            }
        }

        for (int i = postorder.Count - 1; i >= 0; i--)
        {
            _numberOf[postorder[i]] = order.Count;
            order.Add(postorder[i]);
        }

        Order = order;
        var predecessors = _predecessors = new List<int>[count];
        for (int b = 0; b < count; b++)
        {
            predecessors[b] = [];
        }

        foreach (int b in order)
        {
            foreach (int successor in Successors[b])
            {
                predecessors[successor].Add(b);
            }
        }

        // The block that every way to a block leads through last (Cooper, Harvey and Kennedy)
        _of = new int[count];
        Array.Fill(_of, -1);
        _of[0] = 0;
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 1; i < order.Count; i++)
            {
                int block = order[i], found = -1;
                foreach (int predecessor in predecessors[block])
                {
                    if (_of[predecessor] < 0)
                    {
                        continue;
                    }

                    found = found < 0 ? predecessor : Common(found, predecessor);
                }

                if (found != _of[block])
                {
                    _of[block] = found;
                    changed = true;
                }
            }
        }
    }

    /// <summary>By the block: those that it leads to, each once.</summary>
    public int[][] Successors { get; }

    /// <summary>The blocks that are reached, each after a block that leads to it, and after all that dominate it.</summary>
    public IReadOnlyList<int> Order { get; }

    /// <summary>Whether a block comes before another in <see cref="Order"/>.</summary>
    public bool IsBefore(int block, int other) => _numberOf[block] < _numberOf[other];

    /// <summary>
    /// The last of the blocks that every way to a block leads through before it; for the function's first block that
    /// block, and -1 for one that nothing reaches.
    /// </summary>
    public int this[int block] => _of[block];

    /// <summary>The last block that every way to either of two blocks leads through, which may be one of them.</summary>
    public int Common(int a, int b)
    {
        while (a != b)
        {
            while (_numberOf[a] > _numberOf[b])
            {
                a = _of[a];
            }

            while (_numberOf[b] > _numberOf[a])
            {
                b = _of[b];
            }
        }

        return a;
    }

    /// <summary>Whether every way to a block leads through another, or to that itself. None does to one that nothing reaches.</summary>
    public bool IsDominatedBy(int block, int by) => _of[block] >= 0 && Common(block, by) == by;

    /// <summary>
    /// The loops that are entered by one block alone, by that: the blocks that lead back to it, and all from which one of those
    /// is reached without it.
    /// </summary>
    public IReadOnlyList<(int Header, IReadOnlyList<int> Latches, IReadOnlySet<int> Blocks)> Loops() =>
        _loops ??= FindLoops().ToArray();

    private IEnumerable<(int Header, IReadOnlyList<int> Latches, IReadOnlySet<int> Blocks)> FindLoops()
    {
        foreach (int header in Order)
        {
            List<int>? latches = null;
            foreach (int predecessor in _predecessors[header])
            {
                if (IsDominatedBy(predecessor, header))
                {
                    (latches ??= []).Add(predecessor);
                }
            }

            if (latches is null)
            {
                continue;
            }

            var blocks = new HashSet<int> { header };
            var next = new Stack<int>(latches);
            while (next.TryPop(out int block))
            {
                if (blocks.Add(block))
                {
                    foreach (int predecessor in _predecessors[block])
                    {
                        next.Push(predecessor);
                    }
                }
            }

            yield return (header, latches, blocks);
        }
    }

    /// <summary>
    /// The blocks of the innermost loop that a block is in. Where it is in none that is entered by one block alone, those are all on the
    /// ways from the block back to it, and none if there is no such way.
    /// </summary>
    public IReadOnlySet<int> InnermostLoopOf(int block)
    {
        IReadOnlySet<int>? innermost = null;
        foreach (var (_, _, blocks) in Loops())
        {
            if (blocks.Contains(block) && (innermost is null || blocks.Count < innermost.Count))
            {
                innermost = blocks;
            }
        }

        if (innermost is null)
        {
            var onWays = Reached(block, from => Successors[from]);
            onWays.IntersectWith(Reached(block, from => _predecessors[from]));
            innermost = onWays;
        }

        return innermost;

        static HashSet<int> Reached(int block, Func<int, IEnumerable<int>> next)
        {
            var reached = new HashSet<int>();
            var left = new Stack<int>([block]);
            while (left.TryPop(out int from))
            {
                foreach (int to in next(from))
                {
                    if (reached.Add(to))
                    {
                        left.Push(to);
                    }
                }
            }

            return reached;
        }
    }

    /// <summary>Whether some way leads from a block back to it.</summary>
    public bool IsInLoop(int block)
    {
        var visited = new HashSet<int>();
        var next = new Stack<int>([block]);
        while (next.TryPop(out int from))
        {
            foreach (int successor in Successors[from])
            {
                if (successor == block)
                {
                    return true;
                }

                if (visited.Add(successor))
                {
                    next.Push(successor);
                }
            }
        }

        return false;
    }

    // Liveness also uses these edges and can skip the dominator tree.
    internal static int[][] SuccessorsOf(Function function)
    {
        var successors = new int[function.Blocks.Count][];
        for (int b = 0; b < successors.Length; b++)
        {
            var terminator = function.Blocks[b].Terminator;
            successors[b] = terminator switch
            {
                BranchInst { TrueTarget.Index: var first, FalseTarget.Index: var second } when first != second => [first, second],
                BranchInst branch => [branch.TrueTarget.Index],
                SwitchInst or IndirectBrInst => [.. SuccessorsOf(terminator).Select(static target => target.Index).Distinct()],
                _ => [],
            };
        }

        return successors;
    }

    internal static IEnumerable<BasicBlock> SuccessorsOf(Instruction terminator) => terminator switch
    {
        BranchInst branch => branch.IsConditional ? [branch.TrueTarget, branch.FalseTarget!] : [branch.TrueTarget],
        SwitchInst @switch => @switch.Cases.Select(static c => c.Target).Append(@switch.DefaultTarget),
        IndirectBrInst indirect => indirect.Destinations,
        _ => [],
    };
}
