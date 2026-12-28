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
/// Each part costs a call as often as it runs, which <see cref="BlockFrequencies"/> estimates, and takes its size off the
/// function's method. So the parts are those that take most for what they cost, and no more of them than are needed for what is
/// left to fit. An interpreter's loop is the function this is for: the loop stays with what is short or likely, and what is long
/// and less likely are methods, whole instructions of the interpreter or the unlikely ways in them.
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
    public static readonly MethodPlan Whole = new() { PartOf = [], Frequencies = [], Entries = [0], Costs = [], BytesPerInstruction = 0, Share = 0, Reserve = 0, OwnsAllocas = false, InlinesParts = false };

    /// <summary>By the block: its part. 0 is the function's own method.</summary>
    public required int[] PartOf { get; init; }

    /// <summary>By the block: how often it runs, as far as that can be told.</summary>
    public required double[] Frequencies { get; init; }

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

    /// <summary>Whether the JIT is to put the likeliest parts into the function's method again.</summary>
    public required bool InlinesParts { get; init; }

    public bool IsSplit => Entries.Length > 1;

    /// <summary>
    /// What a method costs besides its calls, in runs of the function's most frequent block. A larger number makes fewer and larger
    /// parts, more of them where the function runs often. (With 0.001 whole instructions of an interpreter were parts where only their less likely
    /// ways had to be: PCRE2 ran up to 15% more instructions.)
    /// </summary>
    private const double MethodCost = 0.0002;

    /// <summary>
    /// The same for a function that calls itself, by way of others too, none of whose parts is inlined again. An interpreter that does so for each
    /// call of its program is entered about as often as it runs an instruction, and pays each time for the registers and the frame of all its code:
    /// QuickJS's calls took 1.10 of the time on an Apple M4 with the smaller parts, and 1.13 with them inlined, though they ran none of them. And
    /// each level of a recursion has the frame, which is several times as large with the locals of the parts in it.
    /// </summary>
    private const double MethodCostOfRecursive = 0.001;

    // What the call of a part adds to the function's method, and what a part has besides its blocks: an estimate,
    // since the methods are measured once they are made
    private static readonly ILMeasure s_callCost = new(24, 16, 4);
    private static readonly ILMeasure s_partCost = new(32, 24, 4);

    /// <summary>The share of the limits that code takes: of the one that it is nearest to, or furthest past. It is past that above 1.</summary>
    public static double ShareOf(MethodLimits limits, ILMeasure measure, double bytes) => Math.Max(
        Math.Max(bytes / limits.CodeSize, (double)measure.Instructions / limits.Instructions),
        Math.Max((double)measure.LocalReferences / limits.LocalReferences, (double)measure.Blocks / limits.Blocks));

    /// <summary>
    /// Makes the plan of a function whose method was measured, or null where no parts make every method fit.
    /// </summary>
    /// <param name="ownsAllocas">Whether memory that a block allocates is the method's, and gone when that returns.</param>
    /// <param name="isRecursive">Whether the function may be called again before it has returned (<see cref="ModuleCompiler.IsRecursive"/>).</param>
    public static MethodPlan? Make(
        Function function, ILMeasure[] costs, double bytesPerInstruction, MethodLimits limits, double share, long reserve, bool ownsAllocas, bool isRecursive)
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

        bool Fits(ILMeasure measure) => ShareOf(limits, measure, measure.Instructions * bytesPerInstruction) <= share;
        var frequencies = BlockFrequencies.Of(function, dominators);
        double methodCost = isRecursive ? MethodCostOfRecursive : MethodCost;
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
            Frequencies = frequencies,
            Entries = inOrder,
            Costs = costs,
            BytesPerInstruction = bytesPerInstruction,
            Share = share,
            Reserve = reserve,
            OwnsAllocas = ownsAllocas,
            InlinesParts = !isRecursive,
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

        // Those that take most off the limits for what they cost, no more of them than are needed, or null where all are not enough
        HashSet<int>? ChooseAtOnce()
        {
            var total = Totals([0]);
            var whole = costs.Aggregate(static (sum, cost) => sum + cost);

            // What a part takes off the limits that the function is past, and what it costs: a call each time it runs, and a method
            double most = frequencies.Max();
            var sizes = new double[count];
            for (int i = 1; i < order.Count; i++)
            {
                int block = order[i];
                if (!EndsWithTailCall(blocks[block]) && !allocates[block] && Fits(total[block] + s_partCost) && total[block].Instructions >= limits.SmallestPart)
                {
                    sizes[block] = SizeOf(total[block] - s_callCost);
                }
            }

            double SizeOf(ILMeasure measure)
            {
                double size = 0;
                Add(measure.Instructions * bytesPerInstruction, whole.Instructions * bytesPerInstruction, limits.CodeSize);
                Add(measure.Instructions, whole.Instructions, limits.Instructions);
                Add(measure.LocalReferences, whole.LocalReferences, limits.LocalReferences);
                Add(measure.Blocks, whole.Blocks, limits.Blocks);
                return size;

                void Add(double part, double all, double limit) => size += all > limit * share ? part / limit : 0;
            }

            // The parts that are worth most in all if size is worth so much: of each part itself and of those in it together the better
            List<int> Choose(double worth)
            {
                var best = new double[count];
                var isTaken = new bool[count];
                for (int i = order.Count - 1; i >= 1; i--)
                {
                    int block = order[i];
                    double own = sizes[block] > 0 ? (sizes[block] * worth) - (frequencies[block] / most) - methodCost : 0;
                    if (own > best[block])
                    {
                        best[block] = own;
                        isTaken[block] = true;
                    }

                    best[dominators[block]] += best[block];
                }

                var parts = new List<int>();
                var isInside = new bool[count];
                for (int i = 1; i < order.Count; i++)
                {
                    int block = order[i];
                    bool isIn = isInside[dominators[block]];
                    if (isTaken[block] && !isIn)
                    {
                        parts.Add(block);
                    }

                    isInside[block] = isIn || isTaken[block];
                }

                return parts;
            }

            ILMeasure Rest(List<int> parts)
            {
                var rest = whole;
                foreach (int part in parts)
                {
                    rest = rest - total[part] + s_callCost;
                }

                return rest;
            }

            // The least that size has to be worth for what is left to fit
            double low = 0, high = 1;
            while (!Fits(Rest(Choose(high))))
            {
                low = high;
                high *= 4;
                if (high > 1e9)
                {
                    return null;
                }
            }

            for (int i = 0; i < 40; i++)
            {
                double middle = (low + high) / 2;
                if (Fits(Rest(Choose(middle))))
                {
                    high = middle;
                }
                else
                {
                    low = middle;
                }
            }

            // Those of them that are not needed stay, first those that run most often
            var chosen = Choose(high);
            var left = Rest(chosen);
            foreach (int part in chosen.OrderByDescending(part => frequencies[part]).ToArray())
            {
                if (Fits(left + total[part] - s_callCost))
                {
                    chosen.Remove(part);
                    left = left + total[part] - s_callCost;
                }
            }

            return chosen.Count == 0 ? null : [0, .. chosen];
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
