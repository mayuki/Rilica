using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Gives a loop into whose middle a <c>switch</c> leads as well one entry, before a function is compiled: the ways into its middle lead through a copy of
/// its blocks, which goes on at the loop's start.
/// </summary>
/// <remarks>
/// <para>
/// A decoder that returns where its input ends goes on there by a <c>switch</c> whose cases are inside of its loops (bzip2's
/// <c>BZ2_decompress</c>), and Duff's device begins so. The JIT takes for a loop only what one block enters (flowgraph.cpp,
/// <c>FlowGraphNaturalLoops::Find</c>). Of any other it does not know that it runs often, and what the loop computes with has no more
/// right to a register than what the function only saves at its end. LLVM's back ends do count such a loop. The passes of this compiler that are
/// for loops go by the same as the JIT (<see cref="Dominators.Loops"/>).
/// </para>
/// <para>
/// The copy runs from where the loop is entered up to its next turn: no more is done than before. What it costs is code. A loop into which a
/// condition leads that skips a part of the first turn stays as it is: FLAC's reader of numbers (<c>goto process_tail</c>) made FLAC's decoder take
/// 1.026 of its time on an Apple M4 with one entry, for a jump more in each turn, and nothing was found that gained by it.
/// </para>
/// </remarks>
internal sealed class EntriesOfLoops
{
    /// <summary>The most instructions that are copied for one loop.</summary>
    private const int MostCopied = 1000;

    private readonly Function _function;

    // How large the function may become
    private readonly int _mostInstructions, _mostBlocks;

    // The starts of the loops that were looked at, and all of the copies: a loop in one runs for what is left of one turn of the loop around it
    private readonly HashSet<BasicBlock> _left = [];

    private EntriesOfLoops(Function function, MethodLimits limits)
    {
        // (well within what the JIT optimizes: an instruction names about one local, and past the limits a function is compiled as several methods)
        (_function, _mostInstructions, _mostBlocks) = (function, limits.LocalReferences * 3 / 4, limits.Blocks / 2);
    }

    /// <returns>How many loops have fewer entries than before.</returns>
    public static int Run(FunctionControlFlow flow, MethodLimits limits)
    {
        var function = flow.Function;
        var entries = new EntriesOfLoops(function, limits);
        if (function.Blocks.Count >= entries._mostBlocks || SizeOf(function) >= entries._mostInstructions || !function.Blocks.Exists(static block => block.Terminator is SwitchInst))
        {
            return 0;
        }

        // A way back to a block that not every way leads through is one around such a loop
        var dominators = flow.Dominators;
        if (!dominators.Order.Any(block => dominators.Successors[block].Any(to => !dominators.IsBefore(block, to) && !dominators.IsDominatedBy(block, to))))
        {
            return 0;
        }

        int divided = 0;
        while (entries.DivideOne())
        {
            divided++;
        }

        return divided;
    }

    /// <summary>Finds a loop with several entries, one of them from a <c>switch</c>, that is in no other such loop, and leaves it one.</summary>
    private bool DivideOne()
    {
        var blocks = _function.Blocks;
        int[][] successors = Dominators.SuccessorsOf(_function);
        var predecessors = new List<int>[blocks.Count];
        for (int i = 0; i < predecessors.Length; i++)
        {
            predecessors[i] = [];
        }

        var isReached = new bool[blocks.Count];
        isReached[0] = true;
        var next = new Stack<int>([0]);
        while (next.TryPop(out int block))
        {
            foreach (int successor in successors[block])
            {
                predecessors[successor].Add(block);
                if (!isReached[successor])
                {
                    isReached[successor] = true;
                    next.Push(successor);
                }
            }
        }

        var regions = new Stack<IReadOnlyList<int>>([[.. Enumerable.Range(0, blocks.Count).Where(block => isReached[block])]]);
        while (regions.TryPop(out var region))
        {
            foreach (var loop in LoopsAmong(region, successors))
            {
                // It starts where the program comes to it on its way, and not from a `switch`. (If there are several such places or none it is the first of the
                // program's blocks: what encloses the others is before them)
                var inside = loop.ToHashSet();
                var entries = loop.FindAll(block => predecessors[block].Exists(from => !inside.Contains(from)));
                int start = entries.Find(block => predecessors[block].Exists(from => !inside.Contains(from) && !IsFromSwitch(from))) is > 0 and var found
                    ? found : entries.FirstOrDefault();
                if (entries.Remove(start) && entries.Exists(block => predecessors[block].Exists(from => !inside.Contains(from) && IsFromSwitch(from))) &&
                    _left.Add(blocks[start]) && Divide(inside, start, entries, successors))
                {
                    return true;
                }

                // The loops in it are those that are left without its start
                loop.Remove(start);
                regions.Push(loop);
            }
        }

        return false;

        // (also by way of blocks that nothing else leads to, such as a test in front of the loop)
        bool IsFromSwitch(int block)
        {
            while (blocks[block].Terminator is not SwitchInst && predecessors[block] is [var from])
            {
                block = from;
            }

            return blocks[block].Terminator is SwitchInst;
        }
    }

    /// <summary>The largest sets of some blocks in which every block leads to every other without leaving the set (Tarjan's algorithm).</summary>
    private static List<List<int>> LoopsAmong(IReadOnlyList<int> region, int[][] successors)
    {
        var loops = new List<List<int>>();
        var numberOf = region.ToDictionary(static block => block, static _ => -1);
        var lowest = new Dictionary<int, int>();
        var isOpen = new HashSet<int>();
        var open = new Stack<int>();
        var visits = new Stack<(int Block, int Next)>();
        foreach (int first in region)
        {
            if (numberOf[first] < 0)
            {
                visits.Push((first, 0));
            }

            while (visits.TryPop(out var visit))
            {
                var (block, next) = visit;
                if (next == 0)
                {
                    numberOf[block] = lowest[block] = lowest.Count;
                    open.Push(block);
                    isOpen.Add(block);
                }
                else if (isOpen.Contains(successors[block][next - 1]))
                {
                    lowest[block] = Math.Min(lowest[block], lowest[successors[block][next - 1]]);
                }

                for (; next < successors[block].Length; next++)
                {
                    int successor = successors[block][next];
                    if (numberOf.TryGetValue(successor, out int number) && number < 0)
                    {
                        visits.Push((block, next + 1));
                        visits.Push((successor, 0));
                        break;
                    }

                    if (isOpen.Contains(successor))
                    {
                        lowest[block] = Math.Min(lowest[block], number);
                    }
                }

                if (next == successors[block].Length && lowest[block] == numberOf[block])
                {
                    var loop = new List<int>();
                    do
                    {
                        loop.Add(open.Pop());
                        isOpen.Remove(loop[^1]);
                    }
                    while (loop[^1] != block);
                    if (loop.Count > 1 || successors[block].Contains(block))
                    {
                        loop.Sort();
                        loops.Add(loop);
                    }
                }
            }
        }

        return loops;
    }

    /// <summary>Copies what is reached from some entries of a loop before the loop's start is, and has all that comes to them from outside go to the copies.</summary>
    private bool Divide(HashSet<int> loop, int start, List<int> entries, int[][] successors)
    {
        var reached = new SortedSet<int>(entries);
        var next = new Stack<int>(entries);
        while (next.TryPop(out int from))
        {
            foreach (int successor in successors[from])
            {
                if (successor != start && loop.Contains(successor) && reached.Add(successor))
                {
                    next.Push(successor);
                }
            }
        }

        var before = _function.Blocks.ToArray();
        var blocks = reached.Select(block => before[block]).ToList();
        var inside = loop.Select(block => before[block]).ToHashSet();
        int size = blocks.Sum(static block => block.Instructions.Count);
        if (size > MostCopied || before.Length + blocks.Count > _mostBlocks || SizeOf(_function) + size > _mostInstructions || !blocks.TrueForAll(CanBeCopied))
        {
            return false;
        }

        // A jump to an address that a program has computed goes where it went. (It may name a block whose address nothing takes)
        var isCopiedToo = blocks.ToHashSet();
        if (Array.Exists(before, block => block.Terminator is IndirectBrInst jump && !inside.Contains(block) && Dominators.SuccessorsOf(jump).Any(isCopiedToo.Contains)))
        {
            return false;
        }

        // What other blocks take of these: each value may need a phi wherever the ways out of the loop lead
        var taken = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var parts = new List<ExtractValueInst>();
        foreach (var user in before.SelectMany(static block => block.Instructions))
        {
            foreach (var value in user.Operands.OfType<Instruction>().Where(value => value.Parent != user.Parent && isCopiedToo.Contains(value.Parent)))
            {
                if (value.Type.IsAggregate)
                {
                    if (user is not ExtractValueInst part)
                    {
                        return false;
                    }

                    parts.Add(part);
                    taken.Add(part);
                }
                else if (!isCopiedToo.Contains(user.Parent))
                {
                    taken.Add(value);
                }
            }
        }

        int exits = blocks.SelectMany(block => successors[block.Index]).Distinct().Count(block => !reached.Contains(block));
        if (SizeOf(_function) + size + ((long)taken.Count * exits) > _mostInstructions)
        {
            return false;
        }

        // (what an instruction gives of several values, such as `cmpxchg`, is no value that a phi may have: it is taken apart where it is made)
        foreach (var part in parts)
        {
            var whole = (Instruction)part.Operands[0];
            part.Parent.Instructions.Remove(part);
            part.Parent = whole.Parent;
            part.Parent.Instructions.Insert(part.Parent.Instructions.IndexOf(whole) + 1, part);
        }

        var copyOf = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        foreach (var block in blocks)
        {
            var copy = _function.InsertBlock(_function.Blocks.Count, new BasicBlock { Type = block.Type });
            copyOf[block] = copy;
            _left.Add(copy);
        }

        foreach (var block in blocks)
        {
            var copy = (BasicBlock)copyOf[block];
            foreach (var instruction in block.Instructions)
            {
                var other = Copy(instruction, Target);
                (other.Parent, copyOf[instruction]) = (copy, other);
                copy.Instructions.Add(other);
            }
        }

        // What comes from outside comes to the copies, and what comes from the blocks to both
        foreach (var block in before)
        {
            bool isCopied = copyOf.ContainsKey(block);
            foreach (var phi in PhisOf(block))
            {
                var ways = phi.Operands.Zip(phi.IncomingBlocks).ToList();
                var copied = ways.Where(way => copyOf.ContainsKey(way.Second)).Select(way => (Now(way.First), Target(way.Second)));
                if (isCopied)
                {
                    SetWays((PhiInst)copyOf[phi], [.. ways.Where(way => !inside.Contains(way.Second)), .. copied]);
                    SetWays(phi, [.. ways.Where(way => inside.Contains(way.Second))]);
                }
                else
                {
                    SetWays(phi, [.. ways, .. copied]);
                }
            }

            if (isCopied)
            {
                foreach (var instruction in ((BasicBlock)copyOf[block]).Instructions.Where(static instruction => instruction is not PhiInst))
                {
                    instruction.Operands = Array.ConvertAll(instruction.Operands, Now);
                    if (instruction is CallInst call)
                    {
                        call.Callee = Now(call.Callee);
                    }
                }
            }
            else if (!inside.Contains(block) && Dominators.SuccessorsOf(block.Terminator).Any(copyOf.ContainsKey))
            {
                var terminator = Copy(block.Terminator, Target);
                terminator.Parent = block;
                block.Instructions[^1] = terminator;
            }
        }

        Join(blocks, copyOf);
        return true;

        Value Now(Value value) => copyOf.GetValueOrDefault(value, value);
        BasicBlock Target(BasicBlock block) => (BasicBlock)Now(block);
    }

    private static int SizeOf(Function function) => function.Blocks.Sum(static block => block.Instructions.Count);

    // (a block with a number is one whose address is taken, and what is allocated twice would be two variables)
    private static bool CanBeCopied(BasicBlock block) => block is { Number: 0, Terminator: not (IndirectBrInst or BranchInst { IsOfLanding: true }) } &&
        !block.Instructions.Exists(static instruction => instruction is AllocaInst or LandingPadInst or UnsupportedInst);

    /// <summary>Has whatever takes a value of the blocks take that of the copy on the ways that lead through the copy, with phis where such ways meet others.</summary>
    private void Join(List<BasicBlock> blocks, Dictionary<Value, Value> copyOf)
    {
        // For each block, those that every way from it leads to that some other way leads to as well: where a value of it is met by others
        var dominators = new Dominators(_function);
        var ways = new List<BasicBlock>[_function.Blocks.Count];
        for (int i = 0; i < ways.Length; i++)
        {
            ways[i] = [];
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var target in Dominators.SuccessorsOf(block.Terminator))
            {
                ways[target.Index].Add(block);
            }
        }

        var frontiers = new Dictionary<int, HashSet<int>>();
        foreach (int block in dominators.Order)
        {
            foreach (var from in ways[block].Where(from => ways[block].Count > 1 && dominators[from.Index] >= 0))
            {
                for (int at = from.Index; at != dominators[block]; at = dominators[at])
                {
                    (frontiers.TryGetValue(at, out var frontier) ? frontier : frontiers[at] = []).Add(block);
                }
            }
        }

        var users = new Dictionary<Value, List<(Instruction User, int Operand)>>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in blocks.SelectMany(static block => block.Instructions))
        {
            (users[instruction], users[copyOf[instruction]]) = ([], []);
        }

        foreach (var user in dominators.Order.SelectMany(block => _function.Blocks[block].Instructions))
        {
            for (int i = user is CallInst ? -1 : 0; i < user.Operands.Length; i++)
            {
                if (users.TryGetValue(i < 0 ? ((CallInst)user).Callee : user.Operands[i], out var of))
                {
                    of.Add((user, i));
                }
            }
        }

        var made = new List<PhiInst>();
        foreach (var value in blocks.SelectMany(static block => block.Instructions))
        {
            var copy = (Instruction)copyOf[value];
            var elsewhere = users[value].Where(use => IsPast(use, value)).Concat(users[copy].Where(use => IsPast(use, copy))).ToList();
            if (elsewhere.Count > 0)
            {
                JoinOne(value, copy, elsewhere);
            }
        }

        // (at last, since the blocks' instructions are gone through until then)
        foreach (var phi in made)
        {
            phi.Parent.Instructions.Insert(0, phi);
        }

        bool IsPast((Instruction, int) use, Instruction value) => PlaceOf(use) is var place && dominators[place] >= 0 && !dominators.IsDominatedBy(place, value.Parent.Index);

        void JoinOne(Instruction value, Instruction copy, List<(Instruction User, int Operand)> uses)
        {
            var phis = new Dictionary<int, PhiInst>();
            var next = new Stack<int>([value.Parent.Index, copy.Parent.Index]);
            while (next.TryPop(out int from))
            {
                foreach (int meet in frontiers.GetValueOrDefault(from, []))
                {
                    if (phis.TryAdd(meet, new PhiInst { Type = value.Type, Op = Opcode.Phi, IncomingBlocks = [], Parent = _function.Blocks[meet], Location = value.Location }))
                    {
                        next.Push(meet);
                    }
                }
            }

            // Those of them that something takes
            var needed = new Stack<PhiInst>();
            var isNeeded = new HashSet<PhiInst>();
            foreach (var use in uses)
            {
                var now = AtEndOf(PlaceOf(use));
                if (use.Operand < 0)
                {
                    ((CallInst)use.User).Callee = now;
                }
                else
                {
                    use.User.Operands[use.Operand] = now;
                }
            }

            while (needed.TryPop(out var phi))
            {
                SetWays(phi, [.. ways[phi.Parent.Index].Select(from => (dominators[from.Index] >= 0 ? AtEndOf(from.Index) : value, from))]);
                made.Add(phi);
            }

            Value AtEndOf(int block)
            {
                for (int at = block; ; at = dominators[at])
                {
                    if (at == value.Parent.Index || at == copy.Parent.Index)
                    {
                        return at == value.Parent.Index ? value : copy;
                    }

                    if (phis.TryGetValue(at, out var phi))
                    {
                        if (isNeeded.Add(phi))
                        {
                            needed.Push(phi);
                        }

                        return phi;
                    }

                    if (at == 0)
                    {
                        throw new InvalidOperationException($"{_function.Name}: not every way to block {block} computes {value}");
                    }
                }
            }
        }
    }

    /// <summary>The block in which an operand is taken; for a phi's the one at whose end it is.</summary>
    private static int PlaceOf((Instruction User, int Operand) use) => (use.User is PhiInst phi ? phi.IncomingBlocks[use.Operand] : use.User.Parent).Index;

    private static IEnumerable<PhiInst> PhisOf(BasicBlock block) => block.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>();

    private static void SetWays(PhiInst phi, (Value Value, BasicBlock From)[] ways) =>
        (phi.Operands, phi.IncomingBlocks) = (Array.ConvertAll(ways, static way => way.Value), Array.ConvertAll(ways, static way => way.From));

    private static Instruction Copy(Instruction instruction, Converter<BasicBlock, BasicBlock> target)
    {
        var copy = instruction switch
        {
            BranchInst branch => new BranchInst
            {
                Type = branch.Type, Op = branch.Op, Operands = [.. branch.Operands], TrueWeight = branch.TrueWeight, FalseWeight = branch.FalseWeight,
                TrueTarget = target(branch.TrueTarget), FalseTarget = branch.FalseTarget is { } other ? target(other) : null,
            },
            SwitchInst @switch => new SwitchInst
            {
                Type = @switch.Type, Op = @switch.Op, Operands = [.. @switch.Operands],
                DefaultTarget = target(@switch.DefaultTarget), Cases = Array.ConvertAll(@switch.Cases, way => (way.Value, target(way.Target))),
                IsAlwaysACase = @switch.IsAlwaysACase,
            },
            _ => instruction.Copy(),
        };
        copy.Location = instruction.Location;
        return copy;
    }
}
