using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// The loops of a function that wait for another thread by looking at a place in memory again and again. A processor
/// comes to see what is stored there, whichever load the machine code has. .NET's JIT may do such a load once, before the
/// loop, unless it is a volatile one; and then the loop does not end.
/// </summary>
/// <remarks>
/// <para>
/// It does so where the address stays the same in the loop and the loop stores nothing, wherever that would be. So only the
/// loads of such loops are made volatile. Where another thread has no part in it, that is one more load in each round, which
/// the machine code has as well.
/// </para>
/// <para>
/// The loop may be one of the caller too, with a function in it that is a load and little else, which the JIT puts in place of
/// the call. Such a function is taken for the inside of a loop as a whole. One with many loads (it compares two strings, say)
/// is not, and on Arm64 there is a barrier after a volatile load whose address may be odd. So a loop of a caller around a
/// function that finds the place through more than three others does not see what is stored there.
/// </para>
/// </remarks>
internal static class WaitingLoops
{
    /// <summary>The most loads of a function that is taken for the inside of a loop.</summary>
    private const int Few = 4;

    /// <summary>Makes the loads volatile that are to be done in each round of a loop.</summary>
    /// <param name="function">The function.</param>
    /// <param name="own">The variables of functions where no other thread stores: that with the registers for others, and the frame.</param>
    public static void KeepLoads(Function function, ReadOnlySpan<Value?> own)
    {
        var predecessors = function.Blocks.ToDictionary(static block => block, static _ => new List<BasicBlock>());
        var storing = function.Blocks.Where(static block => block.Instructions.Exists(Stores)).ToHashSet();
        foreach (var (last, first) in WaysBack(function.Blocks[0], predecessors))
        {
            if (LoopOf(first, last, predecessors, storing) is { } loop)
            {
                LoadsAtTheSame(loop, own).ForEach(static load => load.IsVolatile = true);
            }
        }

        if (storing.Count == 0 && LoadsAtTheSame([.. function.Blocks], own) is { Count: <= Few } loads)
        {
            loads.ForEach(static load => load.IsVolatile = true);
        }
    }

    /// <summary>The loads of a loop from an address that is the same in each round.</summary>
    private static List<LoadInst> LoadsAtTheSame(HashSet<BasicBlock> loop, ReadOnlySpan<Value?> own)
    {
        var loads = new List<LoadInst>();
        foreach (var load in loop.SelectMany(static block => block.Instructions).OfType<LoadInst>())
        {
            if (!own.Contains(load.Operands[0] is GetElementPtrInst { Operands: [var from, ..] } ? from : load.Operands[0]) && IsTheSame(load.Operands[0], loop))
            {
                loads.Add(load);
            }
        }

        return loads;
    }

    /// <summary>
    /// The branches that lead back to a block on the way to them, from the block and to it. Notes for each block those that
    /// lead to it.
    /// </summary>
    private static List<(BasicBlock From, BasicBlock To)> WaysBack(BasicBlock entry, Dictionary<BasicBlock, List<BasicBlock>> predecessors)
    {
        var found = new List<(BasicBlock, BasicBlock)>();
        var isOnTheWay = new Dictionary<BasicBlock, bool> { [entry] = true };
        var way = new Stack<(BasicBlock Block, IEnumerator<BasicBlock> Next)>([(entry, Successors(entry).GetEnumerator())]);
        while (way.TryPeek(out var at))
        {
            if (!at.Next.MoveNext())
            {
                isOnTheWay[way.Pop().Block] = false;
                continue;
            }

            var next = at.Next.Current;
            predecessors[next].Add(at.Block);
            if (isOnTheWay.TryAdd(next, true))
            {
                way.Push((next, Successors(next).GetEnumerator()));
            }
            else if (isOnTheWay[next])
            {
                found.Add((at.Block, next));
            }
        }

        return found;
    }

    public static IEnumerable<BasicBlock> Successors(BasicBlock block) => block.Terminator switch
    {
        BranchInst { FalseTarget: { } other } branch => [branch.TrueTarget, other],
        BranchInst branch => [branch.TrueTarget],
        SwitchInst @switch => [@switch.DefaultTarget, .. @switch.Cases.Select(static c => c.Target)],
        _ => [],
    };

    /// <summary>The blocks of a loop, by its first and its last; null where one of them stores something.</summary>
    private static HashSet<BasicBlock>? LoopOf(
        BasicBlock first, BasicBlock last, Dictionary<BasicBlock, List<BasicBlock>> predecessors, HashSet<BasicBlock> storing)
    {
        var loop = new HashSet<BasicBlock> { first, last };
        var pending = new Stack<BasicBlock>(loop);
        while (pending.TryPop(out var block))
        {
            if (storing.Contains(block))
            {
                return null;
            }

            foreach (var before in block == first ? [] : predecessors[block])
            {
                if (loop.Add(before))
                {
                    pending.Push(before);
                }
            }
        }

        return loop;
    }

    /// <summary>
    /// Whether the JIT takes an instruction for one after which something else may be in memory. (It does so with a call as
    /// well, unless it makes the function one with its caller.)
    /// </summary>
    private static bool Stores(Instruction instruction) =>
        instruction is StoreInst or AtomicCmpXchgInst or AtomicRMWInst or FenceInst or LoadInst { Ordering: not AtomicOrdering.NotAtomic };

    /// <summary>Whether a value is the same in each round of a loop.</summary>
    private static bool IsTheSame(Value value, HashSet<BasicBlock> loop)
    {
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Value>([value]);
        while (pending.TryPop(out var part))
        {
            if (part is not Instruction made || !loop.Contains(made.Parent) || !seen.Add(part))
            {
                continue;
            }

            // (of a place whose address is loaded in the loop, the JIT could do both loads before it)
            if (part is PhiInst or CallInst)
            {
                return false;
            }

            Array.ForEach(made.Operands, pending.Push);
        }

        return true;
    }
}
