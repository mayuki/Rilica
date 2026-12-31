using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>What a function was when it was compiled as one method, of which the plan for several is made.</summary>
/// <param name="Costs">By the block: what its code was.</param>
/// <param name="BytesPerInstruction">The bytes that an instruction took, on average.</param>
/// <param name="Locals">How many locals and parameters the method had.</param>
internal sealed record MeasuredFunction(ILMeasure[] Costs, double BytesPerInstruction, int Locals)
{
    /// <summary>Whether the JIT optimizes the method: it is in several for its helpers alone (<see cref="MethodLimits.Locals"/>).</summary>
    public bool IsOptimizedWhole { get; init; }

    /// <summary>The bytes of the frame that are kept for what the parts hand back.</summary>
    public long Reserve { get; init; }

    /// <summary>Whether memory that a block allocates is the method's, and gone when that returns.</summary>
    public bool OwnsAllocas { get; init; }

    /// <summary>Whether the function may be called again before it has returned (<see cref="ModuleCompiler.IsRecursive"/>).</summary>
    public bool IsRecursive { get; init; }

    /// <summary>Whether the methods are to have no more helpers than the JIT inlines, besides being within the other limits.</summary>
    public bool CountsHelpers { get; private init; } = true;

    /// <summary>The same without a count of the helpers.</summary>
    public MeasuredFunction WithoutHelpers() => this with { Costs = [.. Costs.Select(static cost => cost with { Temporaries = 0 })], CountsHelpers = false };
}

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
    /// <summary>The share of each limit that methods are planned to stay under at first.</summary>
    public const double FirstShare = 0.95;

    /// <summary>The plan that says to compile the function as one method whatever its size: nothing else was possible.</summary>
    public static readonly MethodPlan Whole = new() { PartOf = [], Frequencies = [], Entries = [0], Measured = new([], 0, 0), Share = 0 };

    /// <summary>By the block: its part. 0 is the function's own method.</summary>
    public required int[] PartOf { get; init; }

    /// <summary>By the block: how often it runs, as far as that can be told.</summary>
    public required double[] Frequencies { get; init; }

    /// <summary>By the part: its entry block.</summary>
    public required int[] Entries { get; init; }

    /// <summary>What the function was when it was compiled as one method.</summary>
    public required MeasuredFunction Measured { get; init; }

    /// <summary>The share of each limit that a method was planned to stay under.</summary>
    public required double Share { get; init; }

    /// <summary>Whether the JIT is to put the likeliest parts into the function's method again.</summary>
    public bool InlinesParts => !Measured.IsRecursive;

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

    /// <summary>How many locals and parameters a part is taken to have before it is made. (Those of seven programs had 2 to 168.)</summary>
    private const int LocalsOfPart = 60;

    /// <summary>
    /// How much of <see cref="MethodLimits.Locals"/> what is left of a function is planned to take, and how much a part may.
    /// The estimate is rough, so what is cut is cut to well below the limit. A loop that LLVM has unrolled is one block, of
    /// which there are no smaller parts: by itself it still has more room than with the rest of the function.
    /// </summary>
    public const double RoomOfRest = 0.8, RoomOfPart = 1.25;

    /// <summary>The share of the limits that code takes: of the one that it is nearest to, or furthest past. It is past that above 1.</summary>
    /// <param name="locals">How many locals and parameters its method has.</param>
    /// <param name="room">How much of <see cref="MethodLimits.Locals"/> it may take.</param>
    public static double ShareOf(MethodLimits limits, ILMeasure measure, double bytes, int locals, double room = 1) => Math.Max(
        Math.Max(Math.Max(bytes / limits.CodeSize, (double)measure.Instructions / limits.Instructions), (double)measure.Temporaries / limits.TemporariesBeside(locals, room)),
        Math.Max((double)measure.LocalReferences / limits.LocalReferences, (double)measure.Blocks / limits.Blocks));

    /// <summary>
    /// Makes the plan of a function whose method was measured, or null where no parts make every method fit.
    /// </summary>
    public static MethodPlan? Make(Function function, MeasuredFunction measured, MethodLimits limits, double share)
    {
        var (costs, bytesPerInstruction, locals) = measured;
        var blocks = function.Blocks;
        int count = blocks.Count;
        var dominators = new Dominators(function);
        var order = dominators.Order;

        // A block that allocates memory of the method's, or that dominates one, is in no part: all of a part's memory ends with
        // its method
        var allocates = new bool[count];
        if (measured.OwnsAllocas)
        {
            for (int i = order.Count - 1; i >= 1; i--)
            {
                allocates[order[i]] |= blocks[order[i]].Instructions.Exists(static instruction => instruction is AllocaInst);
                allocates[dominators[order[i]]] |= allocates[order[i]];
            }
        }

        bool Fits(ILMeasure measure) => ShareOf(limits, measure, measure.Instructions * bytesPerInstruction, locals, RoomOfRest) <= share;
        bool FitsPart(ILMeasure measure) => ShareOf(limits, measure + s_partCost, (measure + s_partCost).Instructions * bytesPerInstruction, LocalsOfPart, RoomOfPart) <= share;
        var frequencies = BlockFrequencies.Of(function, dominators);
        double methodCost = measured.IsRecursive ? MethodCostOfRecursive : MethodCost;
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
            Measured = measured,
            Share = share,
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
                if (!isTaken[block] && !allocates[block] && FitsPart(total[block]) &&
                    (dominators[block] == 0 || allocates[dominators[block]] || !FitsPart(total[dominators[block]])) && total[block].Instructions >= limits.SmallestPart)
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
                if (!EndsWithTailCall(blocks[block]) && !allocates[block] && FitsPart(total[block]) && total[block].Instructions >= limits.SmallestPart)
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
                Add(measure.Temporaries, whole.Temporaries, limits.TemporariesBeside(locals, RoomOfRest));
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
