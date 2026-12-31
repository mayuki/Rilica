using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Gives an end of its own to a way through a loop that always leads to the loop's end, where others get there by a condition: a few
/// instructions and the jump back, which are then what the way ends with.
/// </summary>
/// <remarks>
/// <para>LLVM's loops have one end, where the counter is stepped and compared (<c>k++; } while (k &lt;= n)</c>), and each
/// <c>continue</c> goes there. A C compiler places it in front of the loop's start, so that no turn takes more jumps than the one to the
/// end or the one back to the start. The JIT does not: it takes a condition for true half of the time (fgopt.cpp,
/// <c>ThreeOptLayout</c>), and then as much is won where the way that always gets to the end is followed by it. Each
/// <c>continue</c> takes two jumps then, to the end and from there to the start, and an Apple M4 starts no more than one a cycle.</para>
/// <para>With an end of its own that way takes one jump, and there is no way left that the common end would have to follow. It is placed
/// before the start then, as long as the way from there to the start needs no block for values that move between registers.</para>
/// </remarks>
internal sealed class EndsOfLoops
{
    /// <summary>How many instructions the end of a loop may have, its phis and its jump not counted.</summary>
    private const int MostInstructions = 4;

    /// <summary>From how many places the end may be reached.</summary>
    private const int MostWays = 8;

    /// <summary>
    /// With how many numbers and pointers a loop may be entered for the common end to be taken for one that is placed before the start: with
    /// more some of them are in the frame, and are loaded on the way back (Arm64 has 26 registers for them).
    /// </summary>
    private const int MostHeld = 24;

    /// <summary>
    /// With how many a loop may be entered at all. Which of the values are in the frame changes with the order of the blocks, and in a function that
    /// holds so many a jump less is soon paid for by loads: LZ4's best compression, entered with 42 to 51, ran 5% more instructions.
    /// </summary>
    private const int MostHeldAtAll = 36;

    /// <summary>
    /// How often the ways that get an end are taken at least, for once that the likeliest of the others is, where only the first of
    /// them gain. (The likeliest may be the one that the end follows without this, and then it takes a jump more.)
    /// </summary>
    private const double Least = 0.8;

    private readonly Function _function;

    /// <summary>The blocks that go to each block, in no order.</summary>
    private readonly Dictionary<BasicBlock, List<BasicBlock>> _entries = [];

    /// <summary>By what the ends of loops compute: the instructions that use it.</summary>
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>How often a block runs, and how often it goes to the target for which its condition is true, for once that it runs.</summary>
    private readonly Dictionary<BasicBlock, (double Runs, double True)> _frequencies = [];

    private Dictionary<BasicBlock, int>? _held;

    private EndsOfLoops(Function function, Dominators dominators, HashSet<BasicBlock> ends)
    {
        _function = function;
        double[] frequencies = BlockFrequencies.Of(function, dominators, out var shares);
        foreach (var block in function.Blocks)
        {
            _entries[block] = [];
        }

        foreach (var block in function.Blocks)
        {
            foreach (int successor in dominators.Successors[block.Index])
            {
                _entries[function.Blocks[successor]].Add(block);
            }

            // (a block that nothing leads to has no shares)
            double isTrue = block.Terminator is BranchInst { IsConditional: true } branch && shares[block.Index] is { } share
                ? share[Array.IndexOf(dominators.Successors[block.Index], branch.TrueTarget.Index)] : 1;
            _frequencies[block] = (frequencies[block.Index], isTrue);
            if (ends.Contains(block))
            {
                block.Instructions.ForEach(instruction => _users[instruction] = []);
            }
        }

        foreach (var block in function.Blocks)
        {
            block.Instructions.ForEach(AddUser);
        }
    }

    public static void Run(Function function) => Run(new FunctionControlFlow(function));

    public static void Run(FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (function.Blocks.Count < 3)
        {
            return;
        }

        // An end that is the start of a loop itself, one within this one or none but itself, stays: what it computes comes back to it, and a copy
        // would be a second way into that loop
        var dominators = flow.Dominators;
        var all = dominators.Loops();
        var starts = all.Select(static loop => loop.Header).ToHashSet();
        var loops = all.SelectMany(loop => loop.Latches.Where(latch => !starts.Contains(latch)).Select(latch => (End: function.Blocks[latch], Start: function.Blocks[loop.Header])))
            .Where(static loop => CodeOf(loop.End) is not null).ToList();
        if (loops.Count > 0)
        {
            var ends = new EndsOfLoops(function, dominators, [.. loops.Select(static loop => loop.End)]);
            foreach (var (end, start) in loops)
            {
                ends.Divide(end, start);
            }
        }
    }

    /// <summary>What a block computes if it is an end that can be there more than once: its phis, and what comes after them, without the jump.</summary>
    private static (List<PhiInst> Phis, List<Instruction> Code)? CodeOf(BasicBlock end)
    {
        // (a block with a number is one whose address is taken)
        if (end.Number != 0 || end.Terminator is not BranchInst { FalseTarget: { } other } jump || jump.TrueTarget == other)
        {
            return null;
        }

        var phis = PhisOf(end).ToList();
        return end.Instructions.Count - phis.Count - 1 <= MostInstructions && end.Instructions[phis.Count..^1] is var code && code.TrueForAll(IsCopied)
            ? (phis, code) : null;
    }

    private static IEnumerable<PhiInst> PhisOf(BasicBlock block) => block.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>();

    private void Divide(BasicBlock end, BasicBlock start)
    {
        if (CodeOf(end) is not var (phis, _) || end.Terminator is not BranchInst jump)
        {
            return;
        }

        var after = jump.TrueTarget == start ? jump.FalseTarget! : jump.TrueTarget;
        var ways = _entries[end].OrderBy(static way => way.Index).ToList();
        if (after == end || ways.Count is < 2 or > MostWays || !ways.TrueForAll(way => way != end && way.Terminator is BranchInst branch && branch.TrueTarget != branch.FalseTarget))
        {
            return;
        }

        // The conditions share the end. Where there are none, the last way keeps it
        var divided = ways.FindAll(static way => way.Terminator is BranchInst { IsConditional: false });
        if (divided.Count == ways.Count)
        {
            divided.RemoveAt(divided.Count - 1);
        }
        else if (divided.Count == 0 || !IsWorthIt(ways, end, start))
        {
            return;
        }

        // What the end computes may be used elsewhere only by phis, or where nothing but the end leads: there by a phi then
        var left = end.Instructions.FindAll(value => _users[value].Exists(user => IsUsedElsewhere(user, value)));
        if (left.Count > 0 && _entries[after] is not [_])
        {
            return;
        }

        foreach (var value in left)
        {
            var phi = new PhiInst { Type = value.Type, Op = Opcode.Phi, Operands = [value], IncomingBlocks = [end], Parent = after, Location = value.Location };
            _users[phi] = [.. _users[value].Where(user => IsUsedElsewhere(user, value))];
            foreach (var user in _users[phi])
            {
                user.Operands = [.. user.Operands.Select((operand, i) => operand == value && !(user is PhiInst other && other.IncomingBlocks[i] == end) ? phi : operand)];
                if (user is CallInst call && call.Callee == value)
                {
                    call.Callee = phi;
                }
            }

            _users[value] = [.. _users[value].Where(user => user.Parent == end || user is PhiInst), phi];
            after.Instructions.Insert(0, phi);
        }

        JumpBackIfTrue(end, start, after);
        foreach (var way in divided)
        {
            GiveEnd(way, end, phis, start, after);
        }

        bool IsUsedElsewhere(Instruction user, Value value) => user.Parent != end &&
            (user is not PhiInst phi || phi.Operands.Zip(phi.IncomingBlocks).Any(from => from.First == value && from.Second != end));
    }

    /// <summary>
    /// Whether the ways that always get to an end are taken often enough: each time they are, a jump less is taken. The other ways take one
    /// less if the end is before the start, all but the one that it would follow otherwise, and that one takes one more if it is not.
    /// </summary>
    private bool IsWorthIt(List<BasicBlock> ways, BasicBlock end, BasicBlock start)
    {
        double always = 0, most = 0, others = 0;
        foreach (var way in ways)
        {
            var branch = (BranchInst)way.Terminator;
            var (runs, isTrue) = _frequencies[way];
            double taken = runs * (!branch.IsConditional ? 1 : branch.TrueTarget == end ? isTrue : 1 - isTrue);
            if (!branch.IsConditional)
            {
                always += taken;
            }
            else
            {
                (most, others) = taken > most ? (taken, others + most) : (most, others + taken);
            }
        }

        if (_held is null)
        {
            int[] into = ValuesAtUses.HeldInto(_function);
            _held = _function.Blocks.ToDictionary(static block => block, block => into[block.Index]);
        }

        int held = _held[start];
        return held <= MostHeldAtAll && (others > 0 && held <= MostHeld ? always + (others / 2) >= most / 2 : always >= Least * most);
    }

    /// <summary>
    /// Turns the condition of an end round, so that it is true where the loop goes on: where neither of the two targets comes next,
    /// the JIT makes a jump that is taken if the condition is true, and one for the other target after it.
    /// </summary>
    private void JumpBackIfTrue(BasicBlock end, BasicBlock start, BasicBlock after)
    {
        var jump = (BranchInst)end.Terminator;
        if (jump.TrueTarget == start || jump.Operands[0] is not ICmpInst condition || condition.Parent != end || _users[condition].Count > 1)
        {
            return;
        }

        var opposite = new ICmpInst
        {
            Type = condition.Type,
            Op = condition.Op,
            Operands = condition.Operands,
            Parent = end,
            Location = condition.Location,
            Predicate = condition.Predicate switch
            {
                IntPredicate.Eq => IntPredicate.Ne,
                IntPredicate.Ne => IntPredicate.Eq,
                IntPredicate.Ugt => IntPredicate.Ule,
                IntPredicate.Ule => IntPredicate.Ugt,
                IntPredicate.Uge => IntPredicate.Ult,
                IntPredicate.Ult => IntPredicate.Uge,
                IntPredicate.Sgt => IntPredicate.Sle,
                IntPredicate.Sle => IntPredicate.Sgt,
                IntPredicate.Sge => IntPredicate.Slt,
                _ => IntPredicate.Sge,
            },
        };
        end.Instructions[end.Instructions.IndexOf(condition)] = opposite;
        end.Instructions[^1] = new BranchInst
        {
            Type = jump.Type,
            Op = jump.Op,
            Operands = [opposite],
            TrueTarget = start,
            FalseTarget = after,
            TrueWeight = jump.FalseWeight,
            FalseWeight = jump.TrueWeight,
            Parent = end,
            Location = jump.Location,
        };
        _users[opposite] = [end.Terminator];
        _users[end.Terminator] = [];
        _frequencies[end] = (_frequencies[end].Runs, 1 - _frequencies[end].True);
        AddUser(opposite);
    }

    /// <summary>Puts a block between a way and what follows an end, and in it what the end does.</summary>
    private void GiveEnd(BasicBlock way, BasicBlock end, List<PhiInst> phis, BasicBlock start, BasicBlock after)
    {
        var last = way.Terminator;
        var own = _function.InsertBlock(way.Index + 1, new BasicBlock { Type = end.Type });
        way.Instructions[^1] = new BranchInst { Type = last.Type, Op = last.Op, TrueTarget = own, Parent = way, Location = last.Location };

        // The phis are there too, though of one value each: they are stored before the loop's condition then, and not on the way back
        // after it, which would need a block of its own
        var now = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        foreach (var phi in phis)
        {
            int from = Array.IndexOf(phi.IncomingBlocks, way);
            Add(phi, new PhiInst { Type = phi.Type, Op = phi.Op, Operands = [phi.Operands[from]], IncomingBlocks = [way] });
            phi.Operands = [.. phi.Operands.Where((_, i) => i != from)];
            phi.IncomingBlocks = [.. phi.IncomingBlocks.Where((_, i) => i != from)];
        }

        foreach (var instruction in end.Instructions[phis.Count..])
        {
            var copy = Copy(instruction);
            copy.Operands = Array.ConvertAll(instruction.Operands, Now);
            Add(instruction, copy);
        }

        foreach (var phi in (IEnumerable<PhiInst>)[.. PhisOf(start), .. PhisOf(after)])
        {
            int from = Array.IndexOf(phi.IncomingBlocks, end);
            phi.Operands = [.. phi.Operands, Now(phi.Operands[from])];
            phi.IncomingBlocks = [.. phi.IncomingBlocks, own];
        }

        double runs = _frequencies[way].Runs;
        _frequencies[own] = (runs, _frequencies[end].True);
        _frequencies[end] = (_frequencies[end].Runs - runs, _frequencies[end].True);
        _entries[own] = [way];
        _entries[end].Remove(way);
        _entries[start].Add(own);
        _entries[after].Add(own);

        Value Now(Value value) => now.GetValueOrDefault(value, value);

        void Add(Instruction instruction, Instruction copy)
        {
            (copy.Parent, copy.Location, now[instruction]) = (own, instruction.Location, copy);
            own.Instructions.Add(copy);
            AddUser(copy);
        }
    }

    private void AddUser(Instruction user)
    {
        foreach (var value in user is CallInst call ? user.Operands.Append(call.Callee) : user.Operands)
        {
            if (_users.TryGetValue(value, out var users))
            {
                users.Add(user);
            }
        }
    }

    private static bool IsCopied(Instruction instruction) => instruction is ICmpInst or FCmpInst or GetElementPtrInst or
        LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } || instruction.GetType() == typeof(Instruction);

    private static Instruction Copy(Instruction instruction) => instruction switch
    {
        ICmpInst compare => new ICmpInst { Type = compare.Type, Op = compare.Op, Predicate = compare.Predicate },
        FCmpInst compare => new FCmpInst { Type = compare.Type, Op = compare.Op, Predicate = compare.Predicate },
        LoadInst load => new LoadInst { Type = load.Type, Op = load.Op, Align = load.Align },
        GetElementPtrInst element => new GetElementPtrInst
        {
            Type = element.Type,
            Op = element.Op,
            SourceElementType = element.SourceElementType,
            IsInBounds = element.IsInBounds,
        },
        BranchInst branch => new BranchInst
        {
            Type = branch.Type,
            Op = branch.Op,
            TrueTarget = branch.TrueTarget,
            FalseTarget = branch.FalseTarget,
            TrueWeight = branch.TrueWeight,
            FalseWeight = branch.FalseWeight,
        },
        _ => new Instruction { Type = instruction.Type, Op = instruction.Op },
    };
}
