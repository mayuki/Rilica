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
        var storing = function.Blocks.Where(block => block.Instructions.Exists(i => Stores(i) && !IsOwn(i))).ToHashSet();
        foreach (var loop in LoopsOf(function))
        {
            var stored = StoredInTheFrame(loop);
            var loads = LoadsAtTheSame(loop, stored);
            if (loads.Count > 0 && loop.Overlaps(storing))
            {
                LeaveThoseThatDecide(loads, loop, stored);
                if (LoadsToCount(loop, loads, stored) is { Count: > 0 } counted)
                {
                    loads.RemoveAll(load => counted.Contains(load) || PartsOf([load.Operands[0]], loop, stored).Overlaps(counted));
                    LeaveThoseThatDecide(loads, loop, stored);
                }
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
    /// The loops of a function, those within others after them. One is all the blocks from each of which there is a way to all
    /// others. What is left of it without the blocks where it is entered has those within it.
    /// </summary>
    /// <remarks>
    /// Most have one such block. The jumps of an interpreter, each of which may lead to the code of any instruction, are one
    /// loop that is entered everywhere.
    /// </remarks>
    private static IEnumerable<HashSet<BasicBlock>> LoopsOf(Function function)
    {
        var pending = new Stack<(HashSet<BasicBlock> Blocks, HashSet<BasicBlock> Entries)>([([.. function.Blocks], [])]);
        while (pending.TryPop(out var outer))
        {
            var loops = CyclesIn([.. outer.Blocks.Except(outer.Entries)]).Select(static loop => (Blocks: loop.ToHashSet(), Entries: new HashSet<BasicBlock>())).ToList();
            var loopOf = loops.SelectMany(static loop => loop.Blocks.Select(block => (block, loop))).ToDictionary();
            foreach (var block in outer.Blocks)
            {
                foreach (var next in Successors(block))
                {
                    if (loopOf.TryGetValue(next, out var loop) && !loop.Blocks.Contains(block))
                    {
                        loop.Entries.Add(next);
                    }
                }
            }

            // (one that is not entered at all is not run)
            foreach (var loop in loops.Where(static loop => loop.Entries.Count > 0))
            {
                yield return loop.Blocks;
                pending.Push(loop);
            }
        }
    }

    /// <summary>The groups of blocks from each of which there is a way to all others of its group, and back, among some blocks.</summary>
    private static IEnumerable<BasicBlock[]> CyclesIn(HashSet<BasicBlock> blocks) =>
        Cycles.Of(blocks, block => Successors(block).Where(blocks.Contains)).Where(static group => group.Length > 1 || Successors(group[0]).Contains(group[0]));

    public static IEnumerable<BasicBlock> Successors(BasicBlock block) => block.Terminator switch
    {
        BranchInst { FalseTarget: { } other } branch => [branch.TrueTarget, other],
        BranchInst branch => [branch.TrueTarget],
        SwitchInst @switch => [@switch.DefaultTarget, .. @switch.Cases.Select(static c => c.Target)],
        _ => [],
    };

    /// <summary>
    /// The loads of a loop from places where it counts itself each time before it looks there again:
    /// <c>b-&gt;data[b-&gt;position++]</c>. One that can look again and has not counted may wait there:
    /// <c>if (pending) pending--;</c>
    /// </summary>
    private HashSet<Value> LoadsToCount(HashSet<BasicBlock> loop, List<LoadInst> loads, ILookup<long, Value> stored)
    {
        var found = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var stores = loop.SelectMany(static block => block.Instructions).OfType<StoreInst>().ToLookup(static store => PlaceOf(store.Operands[1]));

        // (it may load the number once more before it adds to it)
        var all = loop.SelectMany(static block => block.Instructions).OfType<LoadInst>().ToLookup(static load => PlaceOf(load.Operands[0]));
        var users = new Lazy<ILookup<Value, Value>>(() => loop.SelectMany(static block => block.Instructions)
            .SelectMany(instruction => MadeOf(instruction, stored).Select(part => (Part: part, User: instruction)))
            .ToLookup(static use => use.Part, static use => (Value)use.User));
        foreach (var place in loads.GroupBy(static load => PlaceOf(load.Operands[0])).Where(place => stores.Contains(place.Key)))
        {
            var numbers = new HashSet<Value>(all[place.Key], ReferenceEqualityComparer.Instance);
            var pending = new Stack<Value>(numbers);
            while (pending.TryPop(out var number))
            {
                foreach (var user in users.Value[number])
                {
                    if (numbers.Add(user))
                    {
                        pending.Push(user);
                    }
                }
            }

            var counting = stores[place.Key].Where(store => numbers.Contains(store.Operands[0])).Select(static store => store.Parent).ToHashSet();
            if (counting.Count > 0)
            {
                var others = CyclesIn([.. loop.Except(counting)]).SelectMany(static blocks => blocks).ToHashSet();
                found.UnionWith(place.Where(load => !others.Contains(load.Parent)));
            }
        }

        return found;
    }

    /// <summary>
    /// Leaves those of some loads of a loop by which its branches go, without the comparisons with something else that changes
    /// in it.
    /// </summary>
    /// <param name="loads">The loads, from addresses that are the same in each round.</param>
    /// <param name="loop">The loop.</param>
    /// <param name="stored">What the loop stores in the frame.</param>
    private void LeaveThoseThatDecide(List<LoadInst> loads, HashSet<BasicBlock> loop, ILookup<long, Value> stored)
    {
        var settled = WhatFollowsFrom(loads, loop, stored);

        // (what a branch goes by is a comparison, or several that are put together, or the number of a switch)
        var comparisons = PartsOf(loop.SelectMany(static block => block.Terminator.Operands), loop, stored)
            .Where(part => settled.Contains(part) && (part is ICmpInst or FCmpInst || (part is Instruction { Parent.Terminator: SwitchInst @switch } && @switch.Operands[0] == part)));
        var deciding = PartsOf(comparisons, loop, stored);
        loads.RemoveAll(load => !deciding.Contains(load));
    }

    /// <summary>
    /// The instructions of a loop whose results come from some loads and from what is the same in each round. A number that
    /// counts the rounds comes from itself, and so is not among them. What was loaded in a round before is.
    /// </summary>
    private HashSet<Value> WhatFollowsFrom(List<LoadInst> loads, HashSet<BasicBlock> loop, ILookup<long, Value> stored)
    {
        var found = new HashSet<Value>(loads, ReferenceEqualityComparer.Instance);
        foreach (var group in Cycles.Of(loop.SelectMany(static block => block.Instructions), instruction => found.Contains(instruction) ? [] : SourcesOf(instruction)))
        {
            if (found.Contains(group[0]))
            {
                continue;
            }

            // (those that come from each other, and only hand on, have what the others are given)
            if (Array.TrueForAll(group, HandsOn))
            {
                found.UnionWith(group);
            }

            if (Array.TrueForAll(group, one => IsComputed(one) && SourcesOf(one).All(found.Contains)))
            {
                found.UnionWith(group);
            }
            else
            {
                found.ExceptWith(group);
            }
        }

        return found;

        IEnumerable<Instruction> SourcesOf(Instruction instruction) => MadeOf(instruction, stored).OfType<Instruction>().Where(source => loop.Contains(source.Parent));

        bool IsComputed(Instruction instruction) => instruction is not CallInst && !Stores(instruction) && (instruction is not LoadInst load || IsInTheFrame(load));

        // Whether it computes nothing: a register that is moved to a second one, and back in the next round, is no number that
        // the loop counts (a move of 32 bits is one that cuts the others off)
        bool HandsOn(Instruction instruction) =>
            instruction.Op is Opcode.Phi or Opcode.Trunc or Opcode.ZExt or Opcode.SExt or Opcode.BitCast || (instruction is LoadInst load && IsInTheFrame(load));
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
