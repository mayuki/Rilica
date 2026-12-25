using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Which blocks of a function are compiled to which method, for a function whose one method would be past what the
/// JIT optimizes (<see cref="MethodLimits"/>).
/// </summary>
/// <remarks>
/// <para>
/// A part is the blocks that one block dominates: every way to them leads through that block, the part's entry. So a
/// part is entered at one place, and it is a method that the function's own method calls there; where the part's
/// code would go on at a block that is not its own, the method returns and says which. What stays in the
/// function's method is everything that no part has taken, the function's first block with it.
/// </para>
/// <para>
/// The parts are chosen by size alone: of the blocks whose parts would fit a method, those that no larger such
/// part contains, the largest first, until what is left fits as well. A large part runs longer for each time it is
/// called than a small one, as far as that can be told without running the program; what is small stays where it
/// is, and costs no call. An interpreter's loop is the function this is for: the loop and the short instructions
/// stay, and the long ones are methods.
/// </para>
/// </remarks>
internal sealed class MethodPlan
{
    /// <summary>The plan that says to compile the function as one method whatever its size: nothing else was possible.</summary>
    public static readonly MethodPlan Whole = new() { PartOf = [], Entries = [0], Costs = [], BytesPerInstruction = 0, Share = 0, Reserve = 0 };

    /// <summary>By the block: its part. 0 is the function's own method.</summary>
    public required int[] PartOf { get; init; }

    /// <summary>By the part: its entry block.</summary>
    public required int[] Entries { get; init; }

    /// <summary>By the block: what its code was when the function was compiled as one method.</summary>
    public required ILMeasure[] Costs { get; init; }

    /// <summary>The bytes an instruction of that method took, on average.</summary>
    public required double BytesPerInstruction { get; init; }

    /// <summary>The share of each limit that a method was planned to stay under.</summary>
    public required double Share { get; init; }

    /// <summary>The bytes of the frame that are kept for what the parts hand back.</summary>
    public required long Reserve { get; init; }

    public bool IsSplit => Entries.Length > 1;

    // What the call of a part adds to the function's method, and what a part has besides its blocks: an estimate,
    // since the methods are measured once they are made
    private static readonly ILMeasure s_callCost = new(24, 16, 4);
    private static readonly ILMeasure s_partCost = new(32, 24, 4);

    /// <summary>True for code that is past a share of a limit.</summary>
    public static bool IsPast(MethodLimits limits, ILMeasure measure, double bytes, double share = 1) =>
        bytes > limits.CodeSize * share || measure.Instructions > limits.Instructions * share ||
        measure.LocalReferences > limits.LocalReferences * share || measure.Blocks > limits.Blocks * share;

    /// <summary>
    /// Makes the plan of a function whose method was measured, or null where no parts make every method fit.
    /// </summary>
    public static MethodPlan? Make(Function function, ILMeasure[] costs, double bytesPerInstruction, MethodLimits limits, double share, long reserve)
    {
        var blocks = function.Blocks;
        int count = blocks.Count;
        var successors = new int[count][];
        for (int b = 0; b < count; b++)
        {
            successors[b] = [.. SuccessorsOf(blocks[b].Terminator).Select(static s => s.Index).Distinct()];
        }

        // The blocks that are reached, each after a block that leads to it
        var order = new List<int>(count);
        var numberOf = new int[count];
        Array.Fill(numberOf, -1);
        var visited = new bool[count];
        var stack = new Stack<(int Block, int Next)>();
        var postorder = new List<int>(count);
        stack.Push((0, 0));
        visited[0] = true;
        while (stack.Count > 0)
        {
            var (block, next) = stack.Pop();
            if (next < successors[block].Length)
            {
                stack.Push((block, next + 1));
                int successor = successors[block][next];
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
            numberOf[postorder[i]] = order.Count;
            order.Add(postorder[i]);
        }

        var predecessors = new List<int>[count];
        for (int b = 0; b < count; b++)
        {
            predecessors[b] = [];
        }

        foreach (int b in order)
        {
            foreach (int successor in successors[b])
            {
                predecessors[successor].Add(b);
            }
        }

        // The block that every way to a block leads through last (Cooper, Harvey and Kennedy)
        var dominator = new int[count];
        Array.Fill(dominator, -1);
        dominator[0] = 0;
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 1; i < order.Count; i++)
            {
                int block = order[i], found = -1;
                foreach (int predecessor in predecessors[block])
                {
                    if (dominator[predecessor] < 0)
                    {
                        continue;
                    }

                    found = found < 0 ? predecessor : Common(found, predecessor);
                }

                if (found != dominator[block])
                {
                    dominator[block] = found;
                    changed = true;
                }
            }
        }

        int Common(int a, int b)
        {
            while (a != b)
            {
                while (numberOf[a] > numberOf[b])
                {
                    a = dominator[a];
                }

                while (numberOf[b] > numberOf[a])
                {
                    b = dominator[b];
                }
            }

            return a;
        }

        // What a block and all it dominates come to
        var total = new ILMeasure[count];
        var whole = default(ILMeasure);
        for (int b = 0; b < count; b++)
        {
            total[b] = costs[b];
            whole += costs[b];
        }

        for (int i = order.Count - 1; i >= 1; i--)
        {
            total[dominator[order[i]]] += total[order[i]];
        }

        bool Fits(ILMeasure measure) => !IsPast(limits, measure, measure.Instructions * bytesPerInstruction, share);

        // The largest parts that fit a method, apart from what is too small to be worth a call
        var candidates = new List<int>();
        for (int i = 1; i < order.Count; i++)
        {
            int block = order[i];
            if (Fits(total[block] + s_partCost) && !Fits(total[dominator[block]] + s_partCost) &&
                total[block].Instructions >= limits.SmallestPart)
            {
                candidates.Add(block);
            }
        }

        candidates.Sort((a, b) => total[b].Instructions != total[a].Instructions
            ? total[b].Instructions.CompareTo(total[a].Instructions)
            : a.CompareTo(b));

        var entries = new List<int> { 0 };
        var rest = whole;
        foreach (int candidate in candidates)
        {
            if (Fits(rest))
            {
                break;
            }

            entries.Add(candidate);
            rest = rest - total[candidate] + s_callCost;
        }

        if (!Fits(rest) || entries.Count == 1)
        {
            return null;
        }

        // In the order of the blocks, so that the methods are in the order of the source
        entries.Sort();
        var partOfEntry = new Dictionary<int, int>();
        for (int part = 1; part < entries.Count; part++)
        {
            partOfEntry[entries[part]] = part;
        }

        var partOf = new int[count];
        foreach (int block in order)
        {
            partOf[block] = partOfEntry.TryGetValue(block, out int own) ? own : block == 0 ? 0 : partOf[dominator[block]];
        }

        // A block that nothing reaches is in the function's method, and may name a block in the middle of a part
        for (int b = 0; b < count; b++)
        {
            foreach (int successor in successors[b])
            {
                if (partOf[successor] != partOf[b] && partOf[successor] != 0 && entries[partOf[successor]] != successor)
                {
                    return null;
                }
            }
        }

        return new MethodPlan
        {
            PartOf = partOf,
            Entries = [.. entries],
            Costs = costs,
            BytesPerInstruction = bytesPerInstruction,
            Share = share,
            Reserve = reserve,
        };
    }

    private static IEnumerable<BasicBlock> SuccessorsOf(Instruction terminator) => terminator switch
    {
        BranchInst branch => branch.IsConditional ? [branch.TrueTarget, branch.FalseTarget!] : [branch.TrueTarget],
        SwitchInst @switch => @switch.Cases.Select(static c => c.Target).Append(@switch.DefaultTarget),
        IndirectBrInst indirect => indirect.Destinations,
        _ => [],
    };
}
