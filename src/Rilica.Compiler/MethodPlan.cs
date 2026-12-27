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
/// <para>
/// Where all of these are taken and what is left still does not fit, only the largest is, and then the largest of what is left
/// without it, and so on. So a chain of blocks, each of which leads to all the rest, is taken apart from its end: the last of
/// them are a part, those before them are the next, and each part returns to the function's method, which calls the one that
/// comes after it.
/// </para>
/// </remarks>
internal sealed class MethodPlan
{
    /// <summary>The plan that says to compile the function as one method whatever its size: nothing else was possible.</summary>
    public static readonly MethodPlan Whole = new() { PartOf = [], Entries = [0], Costs = [], BytesPerInstruction = 0, Share = 0, Reserve = 0, OwnsAllocas = false };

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

    /// <summary>Whether what a block allocates is its method's memory.</summary>
    public required bool OwnsAllocas { get; init; }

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
    /// <param name="ownsAllocas">Whether memory that a block allocates is the method's, and gone when that returns.</param>
    public static MethodPlan? Make(Function function, ILMeasure[] costs, double bytesPerInstruction, MethodLimits limits, double share, long reserve, bool ownsAllocas)
    {
        var blocks = function.Blocks;
        int count = blocks.Count;
        var dominators = new Dominators(function);
        var order = dominators.Order;

        // A block that allocates memory of the method's, or that dominates one, is in no part: all of a part's memory ends with
        // its method
        var allocates = new bool[count];
        if (ownsAllocas)
        {
            for (int i = order.Count - 1; i >= 1; i--)
            {
                allocates[order[i]] |= blocks[order[i]].Instructions.Exists(static instruction => instruction is AllocaInst);
                allocates[dominators[order[i]]] |= allocates[order[i]];
            }
        }

        bool Fits(ILMeasure measure) => !IsPast(limits, measure, measure.Instructions * bytesPerInstruction, share);
        if ((ChooseAtOnce() ?? ChooseOneByOne()) is not { } entries)
        {
            return null;
        }

        // In the order of the blocks, so that the methods are in the order of the source
        int[] inOrder = [.. entries.Order()];
        int[] partOf = Array.ConvertAll(EntriesOf(entries), entry => Array.BinarySearch(inOrder, entry));

        // A block that nothing reaches is in the function's method, and may name a block in the middle of a part
        for (int b = 0; b < count; b++)
        {
            foreach (int successor in dominators.Successors[b])
            {
                if (partOf[successor] != partOf[b] && partOf[successor] != 0 && inOrder[partOf[successor]] != successor)
                {
                    return null;
                }
            }
        }

        return new MethodPlan
        {
            PartOf = partOf,
            Entries = inOrder,
            Costs = costs,
            BytesPerInstruction = bytesPerInstruction,
            Share = share,
            Reserve = reserve,
            OwnsAllocas = ownsAllocas,
        };

        // What a block and all it dominates come to, with a call for each of the parts that there are. (A block that ends with a
        // call that must be a tail call is in no part: a part returns to the function's method)
        ILMeasure[] Totals(HashSet<int> entries)
        {
            ILMeasure[] total = [.. costs];
            for (int i = order.Count - 1; i >= 1; i--)
            {
                int block = order[i];
                if (!EndsWithTailCall(blocks[block]))
                {
                    total[dominators[block]] += entries.Contains(block) ? s_callCost : total[block];
                }
            }

            return total;
        }

        // The largest parts that fit a method, apart from what is too small to be worth a call, the largest first
        List<int> Candidates(HashSet<int> entries, ILMeasure[] total)
        {
            var candidates = new List<int>();
            var isTaken = new bool[count];
            for (int i = 1; i < order.Count; i++)
            {
                int block = order[i];
                if (EndsWithTailCall(blocks[block]))
                {
                    continue;
                }

                isTaken[block] = isTaken[dominators[block]] || entries.Contains(block);
                if (!isTaken[block] && !allocates[block] && Fits(total[block] + s_partCost) &&
                    (allocates[dominators[block]] || !Fits(total[dominators[block]] + s_partCost)) && total[block].Instructions >= limits.SmallestPart)
                {
                    candidates.Add(block);
                }
            }

            candidates.Sort((a, b) => total[b].Instructions != total[a].Instructions
                ? total[b].Instructions.CompareTo(total[a].Instructions)
                : a.CompareTo(b));
            return candidates;
        }

        HashSet<int>? ChooseAtOnce()
        {
            var entries = new HashSet<int> { 0 };
            var total = Totals(entries);
            var rest = costs.Aggregate(static (sum, cost) => sum + cost);
            foreach (int candidate in Candidates(entries, total))
            {
                if (Fits(rest))
                {
                    break;
                }

                entries.Add(candidate);
                rest = rest - total[candidate] + s_callCost;
            }

            return Fits(rest) && entries.Count > 1 ? entries : null;
        }

        HashSet<int>? ChooseOneByOne()
        {
            var entries = new HashSet<int> { 0 };
            while (true)
            {
                int[] entryOf = EntriesOf(entries);
                var rest = default(ILMeasure);
                for (int b = 0; b < count; b++)
                {
                    rest += entryOf[b] == 0 ? costs[b] : default;
                }

                for (int part = 1; part < entries.Count; part++)
                {
                    rest += s_callCost;
                }

                if (Fits(rest))
                {
                    return entries.Count > 1 ? entries : null;
                }

                if (Candidates(entries, Totals(entries)) is not [var largest, ..])
                {
                    return null;
                }

                entries.Add(largest);
                AddWhatPartsLeadTo(entries);
            }
        }

        // A block in a part that contained another: what leads to it may have gone into that one. Such a block is an entry of a
        // part as well
        void AddWhatPartsLeadTo(HashSet<int> entries)
        {
            for (bool changes = true; changes;)
            {
                changes = false;
                int[] entryOf = EntriesOf(entries);
                foreach (int block in order)
                {
                    foreach (int successor in dominators.Successors[block])
                    {
                        if (entryOf[successor] != entryOf[block] && entryOf[successor] != 0 && !entries.Contains(successor))
                        {
                            entries.Add(successor);
                            changes = true;
                        }
                    }
                }
            }
        }

        // By the block: the entry of the part that it is in
        int[] EntriesOf(HashSet<int> entries)
        {
            var entryOf = new int[count];
            foreach (int block in order)
            {
                entryOf[block] = entries.Contains(block) ? block : block == 0 || EndsWithTailCall(blocks[block]) ? 0 : entryOf[dominators[block]];
            }

            return entryOf;
        }
    }

    private static bool EndsWithTailCall(BasicBlock block) => block.Instructions is [.., CallInst { IsMustTail: true }, _];
}
