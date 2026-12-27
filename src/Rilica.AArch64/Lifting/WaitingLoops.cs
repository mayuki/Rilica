using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// The loops of a function that wait for another thread, or for the handler of a signal, by looking at a place in memory
/// again and again. A processor comes to see what is stored there, whichever load the machine code has. Here it takes a
/// volatile one, for two reasons: .NET's JIT may do any other once, before the loop, and before a volatile one the compiler
/// looks for signals (<c>SignalLooks</c>), whose handlers run nowhere else in a loop without system calls.
/// </summary>
/// <remarks>
/// <para>
/// The JIT does so where the address stays the same in the loop and the loop stores nothing, wherever that would be. So all
/// such loads of such loops are made volatile. Where another thread has no part in it, that is one more load in each round,
/// which the machine code has as well.
/// </para>
/// <para>
/// In a loop that does store something, and counts its rounds while it waits, the load is done in each round as it is, and
/// only the signal would be missing. There it is made volatile if a branch of the loop goes by what it loads and by nothing
/// else that changes in the loop: one that ends the loop, or one to what is done about the signal. A loop that computes may
/// load the number of its rounds each time (<c>i &lt; c-&gt;limit</c>, <c>b-&gt;position &lt; b-&gt;limit</c>), as what it
/// stores could change that. It takes twice as long with volatile loads, and does not wait for anything.
/// </para>
/// <para>
/// So a loop with a store does not see what a handler has written if it looks at another place in each round, as one does that
/// goes through a table of flags.
/// </para>
/// <para>
/// The loop may be one of the caller too, with a function in it that is a load and little else, which the JIT puts in place of
/// the call. Such a function is taken for the inside of a loop as a whole. One with many loads (it compares two strings, say)
/// is not, and on Arm64 there is a barrier after a volatile load whose address may be odd. So a loop of a caller around a
/// function that finds the place through more than three others does not see what is stored there. Of one that stores
/// something as well, only the loads are taken that it gives back.
/// </para>
/// </remarks>
internal sealed class WaitingLoops
{
    /// <summary>The most loads of a function that is taken for the inside of a loop.</summary>
    private const int Few = 4;

    /// <summary>
    /// The variables of the function where no other thread stores: that with the registers that functions hand each other,
    /// whose first is <c>x0</c>, and what the places of the frame are numbers of bytes from. It may have neither.
    /// </summary>
    private readonly Value? _registers, _frame;

    private WaitingLoops(Value? registers, Value? frame) => (_registers, _frame) = (registers, frame);

    /// <summary>Makes the loads volatile that are to be done in each round of a loop.</summary>
    /// <param name="function">The function.</param>
    /// <param name="registers">The variable with the registers that functions hand each other, where the function has it.</param>
    /// <param name="frame">What the places of the function's frame are numbers of bytes from, where it stores at no other.</param>
    public static void KeepLoads(Function function, Value? registers, Value? frame) => new WaitingLoops(registers, frame).KeepLoads(function);

    private void KeepLoads(Function function)
    {
        var predecessors = function.Blocks.ToDictionary(static block => block, static _ => new List<BasicBlock>());
        var storing = function.Blocks.Where(block => block.Instructions.Exists(i => Stores(i) && !IsOwn(i))).ToHashSet();
        foreach (var ways in WaysBack(function.Blocks[0], predecessors).GroupBy(static way => way.To, static way => way.From))
        {
            var loop = LoopOf(ways.Key, ways, predecessors);
            var stored = StoredInTheFrame(loop);
            var loads = LoadsAtTheSame(loop, stored);
            if (loads.Count > 0 && loop.Overlaps(storing))
            {
                var counted = LoadsToCount(loop, ways.Key, predecessors, loads, stored);
                loads.RemoveAll(load => counted.Contains(load) || PartsOf([load.Operands[0]], loop, stored).Overlaps(counted));
                var deciding = WhatDecides(loop, loads, stored);
                loads.RemoveAll(load => !deciding.Contains(load));
            }

            loads.ForEach(static load => load.IsVolatile = true);
        }

        HashSet<BasicBlock> all = [.. function.Blocks];
        var storedInAll = StoredInTheFrame(all);
        if (LoadsAtTheSame(all, storedInAll) is { Count: <= Few } few)
        {
            // (a function that also stores something computes more often than it waits, if only what it hands on in registers)
            if (function.Blocks.Exists(static block => block.Instructions.Exists(Stores)))
            {
                var given = WhatIsGiven(all, storedInAll);
                few.RemoveAll(load => !given.Contains(load));
            }

            few.ForEach(static load => load.IsVolatile = true);
        }
    }

    /// <summary>The place that an address is: what it is a constant number of bytes from, and that number.</summary>
    private static (Value From, long Offset) PlaceOf(Value address)
    {
        long offset = 0;
        while (address is Instruction { Op: Opcode.GetElementPtr or Opcode.Add or Opcode.IntToPtr or Opcode.PtrToInt } made)
        {
            if (made.Operands is [_, ConstantInt step] && made is not GetElementPtrInst { SourceElementType: not IntType { Bits: 8 } })
            {
                offset += step.SExtValue;
            }
            else if (made.Operands.Length > 1)
            {
                break;
            }

            address = made.Operands[0];
        }

        return (address, offset);
    }

    /// <summary>Whether what an instruction loads or stores is in a variable of the function where no other thread stores.</summary>
    private bool IsOwn(Instruction instruction)
    {
        var address = instruction switch
        {
            LoadInst load => load.Operands[0],
            StoreInst store => store.Operands[1],
            _ => null,
        };
        return address is not null && PlaceOf(address).From is var from && (from == _registers || from == _frame);
    }

    private bool IsInTheFrame(LoadInst load) => _frame is not null && PlaceOf(load.Operands[0]).From == _frame;

    /// <summary>What some blocks store at the places of the frame.</summary>
    private ILookup<long, Value> StoredInTheFrame(HashSet<BasicBlock> blocks) =>
        blocks.SelectMany(static block => block.Instructions).OfType<StoreInst>()
            .Select(static store => (Place: PlaceOf(store.Operands[1]), Value: store.Operands[0]))
            .Where(store => _frame is not null && store.Place.From == _frame)
            .ToLookup(static store => store.Place.Offset, static store => store.Value);

    /// <summary>The loads of a loop from an address that is the same in each round.</summary>
    private List<LoadInst> LoadsAtTheSame(HashSet<BasicBlock> loop, ILookup<long, Value> stored) =>
        [.. loop.SelectMany(static block => block.Instructions).OfType<LoadInst>().Where(load => !IsOwn(load) && IsTheSame(load.Operands[0], loop, stored))];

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

    /// <summary>The blocks of a loop, by its first and those that lead back there.</summary>
    private static HashSet<BasicBlock> LoopOf(BasicBlock first, IEnumerable<BasicBlock> last, Dictionary<BasicBlock, List<BasicBlock>> predecessors) =>
        Reach([first, .. last], null, block => block == first ? [] : predecessors[block]);

    /// <summary>The blocks that some lead to, step by step.</summary>
    /// <param name="from">These, which count as well.</param>
    /// <param name="among">The blocks to stay in, if not all.</param>
    /// <param name="next">Where a block leads.</param>
    private static HashSet<BasicBlock> Reach(IEnumerable<BasicBlock> from, HashSet<BasicBlock>? among, Func<BasicBlock, IEnumerable<BasicBlock>> next)
    {
        var found = from.ToHashSet();
        var pending = new Stack<BasicBlock>(found);
        while (pending.TryPop(out var block))
        {
            foreach (var other in next(block))
            {
                if (among?.Contains(other) != false && found.Add(other))
                {
                    pending.Push(other);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// The loads of a loop from places where it counts itself in each round in which it has looked:
    /// <c>b-&gt;data[b-&gt;position++]</c>. One that has rounds in which it looks and does not count may wait in these:
    /// <c>if (pending) pending--;</c>
    /// </summary>
    private HashSet<Value> LoadsToCount(
        HashSet<BasicBlock> loop, BasicBlock first, Dictionary<BasicBlock, List<BasicBlock>> predecessors, List<LoadInst> loads, ILookup<long, Value> stored)
    {
        var found = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var stores = loop.SelectMany(static block => block.Instructions).OfType<StoreInst>().ToLookup(static store => PlaceOf(store.Operands[1]));
        foreach (var place in loads.GroupBy(static load => PlaceOf(load.Operands[0])).Where(place => stores.Contains(place.Key)))
        {
            var numbers = Grow([.. place], loop, (instruction, before) => MadeOf(instruction, stored).Any(before.Contains));
            var counting = stores[place.Key].Where(store => numbers.Contains(store.Operands[0])).Select(static store => store.Parent).ToHashSet();
            if (counting.Count > 0)
            {
                var others = loop.Except(counting).ToHashSet();
                var rounds = Reach(predecessors[first].Where(others.Contains), others, block => block == first ? [] : predecessors[block]);
                rounds.IntersectWith(Reach(others.Contains(first) ? [first] : [], others, Successors));
                found.UnionWith(place.Where(load => !rounds.Contains(load.Parent)));
            }
        }

        return found;
    }

    /// <summary>
    /// The instructions of a loop by which its branches go, without the comparisons with something else that changes in it.
    /// </summary>
    /// <param name="loop">The loop.</param>
    /// <param name="loads">The loads of the loop from an address that is the same in each round.</param>
    /// <param name="stored">What the loop stores in the frame.</param>
    private HashSet<Value> WhatDecides(HashSet<BasicBlock> loop, List<LoadInst> loads, ILookup<long, Value> stored)
    {
        var settled = WhatFollowsFrom(loads, loop, stored);

        // (what a branch goes by is a comparison, or several that are put together, or the number of a switch)
        var comparisons = PartsOf(loop.SelectMany(static block => block.Terminator.Operands), loop, stored)
            .Where(part => settled.Contains(part) && (part is ICmpInst or FCmpInst || (part is Instruction { Parent.Terminator: SwitchInst @switch } && @switch.Operands[0] == part)));
        return PartsOf(comparisons, loop, stored);
    }

    /// <summary>
    /// The instructions of a loop whose results come from some loads and from what is the same in each round. A number that
    /// counts the rounds comes from itself, and so is not among them. What was loaded in a round before is.
    /// </summary>
    private HashSet<Value> WhatFollowsFrom(List<LoadInst> loads, HashSet<BasicBlock> loop, ILookup<long, Value> stored) =>
        Grow([.. loads], loop, (instruction, before) =>
            instruction is not CallInst && !Stores(instruction) && (instruction is not LoadInst load || IsInTheFrame(load))
            && WhatGoesInto(instruction, loop, stored).All(part => part is not Instruction made || !loop.Contains(made.Parent) || before.Contains(made)));

    /// <summary>
    /// What an instruction computes its result of, or what it only hands on. That is found through others that do so as well,
    /// of which one may come from the other: a register that is moved to a second one, and back in the next round.
    /// </summary>
    private IEnumerable<Value> WhatGoesInto(Instruction instruction, HashSet<BasicBlock> loop, ILookup<long, Value> stored)
    {
        var seen = new HashSet<Instruction> { instruction };
        var pending = new Stack<Instruction>(seen);
        while (pending.TryPop(out var at))
        {
            foreach (var value in MadeOf(at, stored))
            {
                if (!HandsOn(instruction) || value is not Instruction before || !loop.Contains(before.Parent) || !HandsOn(before))
                {
                    yield return value;
                }
                else if (seen.Add(before))
                {
                    pending.Push(before);
                }
            }
        }

        // (a move of 32 bits is one that cuts the others off)
        bool HandsOn(Instruction instruction) =>
            instruction.Op is Opcode.Phi or Opcode.Trunc or Opcode.ZExt or Opcode.SExt or Opcode.BitCast || (instruction is LoadInst load && IsInTheFrame(load));
    }

    /// <summary>Adds instructions of a loop to some values, as long as there are any that belong to them for those that are there.</summary>
    private static HashSet<Value> Grow(HashSet<Value> values, HashSet<BasicBlock> loop, Func<Instruction, HashSet<Value>, bool> belongs)
    {
        bool isMore;
        do
        {
            isMore = false;
            foreach (var instruction in loop.SelectMany(static block => block.Instructions))
            {
                isMore |= !values.Contains(instruction) && belongs(instruction, values) && values.Add(instruction);
            }
        }
        while (isMore);

        return values;
    }

    /// <summary>
    /// The instructions of a function whose results it gives back, whole or as the answer to a question about them. What is
    /// computed from them is no more a sign that somebody waits for.
    /// </summary>
    private HashSet<Value> WhatIsGiven(HashSet<BasicBlock> all, ILookup<long, Value> stored)
    {
        var given = new List<Value>();
        foreach (var instruction in all.SelectMany(static block => block.Instructions))
        {
            if (instruction.Op == Opcode.Ret)
            {
                given.AddRange(instruction.Operands);
            }
            else if (instruction is StoreInst store && _registers is not null && PlaceOf(store.Operands[1]) == (_registers, 0))
            {
                given.Add(store.Operands[0]);
            }
        }

        return PartsOf(given, all, stored, static part =>
            part is LoadInst || part.Op is Opcode.Trunc or Opcode.ZExt or Opcode.SExt or Opcode.BitCast or Opcode.Phi or Opcode.Select or Opcode.ICmp or Opcode.And);
    }

    /// <summary>The instructions of some blocks that values are made of.</summary>
    /// <param name="values">The values.</param>
    /// <param name="blocks">The blocks.</param>
    /// <param name="stored">What these blocks store in the frame.</param>
    /// <param name="isPassed">Whether what an instruction is made of counts as well. Without it, all does.</param>
    private HashSet<Value> PartsOf(IEnumerable<Value> values, HashSet<BasicBlock> blocks, ILookup<long, Value> stored, Func<Instruction, bool>? isPassed = null)
    {
        var found = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var places = new HashSet<long>();
        var pending = new Stack<Value>(values);
        while (pending.TryPop(out var part))
        {
            if (part is Instruction made && blocks.Contains(made.Parent) && found.Add(made) && isPassed?.Invoke(made) != false
                && (made is not LoadInst load || !IsInTheFrame(load) || places.Add(PlaceOf(load.Operands[0]).Offset)))
            {
                foreach (var before in MadeOf(made, stored))
                {
                    pending.Push(before);
                }
            }
        }

        return found;
    }

    /// <summary>What an instruction makes its result of: its operands, and of a load from the frame, what is stored there.</summary>
    private IEnumerable<Value> MadeOf(Instruction instruction, ILookup<long, Value> stored) =>
        instruction is LoadInst load && IsInTheFrame(load) ? stored[PlaceOf(load.Operands[0]).Offset] : instruction.Operands;

    /// <summary>
    /// Whether the JIT takes an instruction for one after which something else may be in memory. (It does so with a call as
    /// well, unless it makes the function one with its caller.)
    /// </summary>
    private static bool Stores(Instruction instruction) =>
        instruction is StoreInst or AtomicCmpXchgInst or AtomicRMWInst or FenceInst or LoadInst { Ordering: not AtomicOrdering.NotAtomic };

    /// <summary>Whether a value is the same in each round of a loop.</summary>
    private bool IsTheSame(Value value, HashSet<BasicBlock> loop, ILookup<long, Value> stored)
    {
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Value>([value]);
        while (pending.TryPop(out var part))
        {
            if (part is not Instruction made || !loop.Contains(made.Parent) || !seen.Add(part))
            {
                continue;
            }

            // (of a place whose address is loaded in the loop, the JIT could do both loads before it, but not where that is what
            // the loop has put into the frame, or what a function gave back that it calls, and not what this one was given)
            if (part is PhiInst or CallInst || (part is LoadInst load && IsOwn(load) && (IsInTheFrame(load) ? MadeOf(load, stored).Any() : load.Parent.Index > 0)))
            {
                return false;
            }

            Array.ForEach(made.Operands, pending.Push);
        }

        return true;
    }
}
