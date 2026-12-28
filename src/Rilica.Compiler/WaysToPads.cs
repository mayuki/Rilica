using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Keeps the ways apart that lead on from a call that an exception may come out of, while a function is rewritten.
/// </summary>
/// <remarks>
/// <para>
/// A block that ends with a call and with where an exception of it goes (<see cref="Unwinding"/>) is unlike every other: what is
/// behind the call runs on one of its two ways only. The rewritings know nothing of that, and what a phi takes from a block, or
/// what is to be there before a loop, they compute in front of its last instruction, as is right everywhere else.
/// </para>
/// <para>
/// So each of the two ways has a block of its own, before anything is rewritten, wherever it leads to a phi or to a block that
/// others lead to as well: what belongs to the way is computed there. What is still computed behind the call when all is done and
/// is needed on the way to the pad goes in front of the call, and the blocks that nothing has used go again.
/// </para>
/// </remarks>
internal sealed class WaysToPads
{
    private readonly Function _function;

    // The blocks that were made for one way each
    private readonly HashSet<BasicBlock> _made = new(ReferenceEqualityComparer.Instance);

    private WaysToPads(Function function) => _function = function;

    /// <summary>Gives the ways their blocks. Null for a function that takes no exceptions.</summary>
    public static WaysToPads? Divide(Function function)
    {
        if (!function.Blocks.Exists(static block => block.Terminator is BranchInst { IsOfLanding: true }))
        {
            return null;
        }

        var ways = new WaysToPads(function);
        ways.Divide();
        return ways;
    }

    private void Divide()
    {
        int[] entries = CountEntries();
        var blocks = new List<BasicBlock>(_function.Blocks.Count);
        foreach (var block in _function.Blocks)
        {
            blocks.Add(block);
            if (block.Terminator is not BranchInst { IsOfLanding: true, FalseTarget: { } normal, TrueTarget: var pad } branch)
            {
                continue;
            }

            // (that the call returns is what is likely: that way follows)
            normal = Way(block, normal);
            SetTargets(branch, Way(block, pad), normal);
        }

        _function.SetBlocks(blocks);

        BasicBlock Way(BasicBlock from, BasicBlock to)
        {
            if (entries[to.Index] == 1 && to.Instructions[0] is not PhiInst)
            {
                return to;
            }

            var way = new BasicBlock { Type = new LabelType() };
            way.Instructions.Add(new BranchInst { Type = new VoidType(), Op = Opcode.Br, TrueTarget = to, Parent = way, Location = from.Terminator.Location });
            ComesFrom(to, from, way);
            _made.Add(way);
            blocks.Add(way);
            return way;
        }
    }

    /// <summary>
    /// Has the way to each pad find what it needs, whether the call returned or not, and takes the blocks out again that have
    /// nothing in them.
    /// </summary>
    public void Join()
    {
        PutBeforeCalls();

        int[] entries = CountEntries();
        var empty = new HashSet<BasicBlock>(ReferenceEqualityComparer.Instance);
        foreach (var block in _function.Blocks)
        {
            if (block.Terminator is BranchInst { IsOfLanding: true, FalseTarget: { } normal, TrueTarget: var pad } branch)
            {
                var (toPad, toNormal) = (EndOf(pad), EndOf(normal));
                if (toPad == toNormal)
                {
                    continue;
                }

                Leave(block, pad, toPad);
                Leave(block, normal, toNormal);
                SetTargets(branch, toPad, toNormal);
            }
        }

        if (empty.Count > 0)
        {
            _function.SetBlocks([.. _function.Blocks.Where(block => !empty.Contains(block))]);
        }

        // Where a way leads to when its block is taken out, if that can be
        BasicBlock EndOf(BasicBlock way) =>
            _made.Contains(way) && entries[way.Index] == 1 && way.Instructions is [BranchInst { IsConditional: false, TrueTarget: var target }] && target != way ? target : way;

        void Leave(BasicBlock from, BasicBlock way, BasicBlock to)
        {
            if (to != way)
            {
                ComesFrom(to, way, from);
                empty.Add(way);
            }
        }
    }

    /// <summary>
    /// Puts what is computed behind a call that an exception may come out of in front of it, where it is needed when one does.
    /// </summary>
    private void PutBeforeCalls()
    {
        Dictionary<Value, List<(Instruction User, BasicBlock At)>>? users = null;
        foreach (var block in _function.Blocks)
        {
            var code = block.Instructions;
            if (block.Terminator is not BranchInst { IsOfLanding: true, TrueTarget: var pad } branch)
            {
                continue;
            }

            // The call is the first that does something. (Before it is what it takes)
            int begin = code.FindLastIndex(static instruction => instruction is CallInst { IntrinsicName: Unwinding.Begin });
            int call = code.FindIndex(begin + 1, static instruction => !ValuesInBranches.IsComputed(instruction));
            if (begin < 0 || code.Count - call <= 3)
            {
                continue;
            }

            users ??= FindUsers();
            HashSet<BasicBlock>? behindPad = null;
            var needed = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
            for (int i = code.Count - 2; i > begin; i--)
            {
                var value = code[i];
                if (value == branch.Operands[0] || !users.TryGetValue(value, out var uses) || !uses.Exists(use => IsForPad(use.User, use.At, i)))
                {
                    continue;
                }

                if (i >= call && !CanBeEarly(value))
                {
                    throw new CompileException($"what a landing pad needs is computed by '{value}', which is behind the call that the exception came out of");
                }

                needed.Add(value);
            }

            if (needed.Count > 0)
            {
                Instruction[] early = [.. code.Where(needed.Contains)];
                code.RemoveAll(needed.Contains);
                code.InsertRange(begin, early);
            }

            // (what is in front of the call has been computed, wherever it is. In a loop a value may be there from the time before, on a way
            // on which the call has thrown since: so it is the ways that count, and not what comes before what)
            bool IsForPad(Instruction user, BasicBlock at, int index) =>
                at != block ? index > call && (behindPad ??= BlocksBehind(pad, block)).Contains(at) :
                user.Parent == block ? needed.Contains(user) : index > call && user.Parent == pad;
        }

        // The blocks that a way leads to without coming through a block again
        static HashSet<BasicBlock> BlocksBehind(BasicBlock first, BasicBlock without)
        {
            var found = new HashSet<BasicBlock>(ReferenceEqualityComparer.Instance);
            var next = new Stack<BasicBlock>([first]);
            while (next.TryPop(out var block))
            {
                if (block != without && found.Add(block))
                {
                    foreach (var successor in Dominators.SuccessorsOf(block.Terminator))
                    {
                        next.Push(successor);
                    }
                }
            }

            return found;
        }

        // (a division by nothing ends the program, and the call may be what keeps it from there)
        static bool CanBeEarly(Instruction value) => ValuesInBranches.IsComputed(value) &&
            (value.Op is not (Opcode.SDiv or Opcode.UDiv or Opcode.SRem or Opcode.URem) || value.Operands[1] is ConstantInt { IsZero: false });
    }

    /// <summary>What uses each value, and in which block it is needed: for a phi, the one that it comes from.</summary>
    private Dictionary<Value, List<(Instruction User, BasicBlock At)>> FindUsers()
    {
        var users = new Dictionary<Value, List<(Instruction, BasicBlock)>>(ReferenceEqualityComparer.Instance);
        foreach (var block in _function.Blocks)
        {
            foreach (var user in block.Instructions)
            {
                for (int i = 0; i < user.Operands.Length; i++)
                {
                    Add(user.Operands[i], user, user is PhiInst phi ? phi.IncomingBlocks[i] : block);
                }

                if (user is CallInst call)
                {
                    Add(call.Callee, user, block);
                }
            }
        }

        return users;

        void Add(Value value, Instruction user, BasicBlock at)
        {
            if (value is Instruction)
            {
                if (!users.TryGetValue(value, out var known))
                {
                    users[value] = known = [];
                }

                known.Add((user, at));
            }
        }
    }

    /// <summary>By the block: how many others lead to it.</summary>
    private int[] CountEntries()
    {
        int[] entries = new int[_function.Blocks.Count];
        foreach (var block in _function.Blocks)
        {
            foreach (var successor in Dominators.SuccessorsOf(block.Terminator).Distinct())
            {
                entries[successor.Index]++;
            }
        }

        return entries;
    }

    private static void ComesFrom(BasicBlock block, BasicBlock before, BasicBlock now)
    {
        foreach (var phi in block.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>())
        {
            phi.IncomingBlocks = Array.ConvertAll(phi.IncomingBlocks, from => from == before ? now : from);
        }
    }

    private static void SetTargets(BranchInst branch, BasicBlock pad, BasicBlock normal) =>
        branch.Parent.Instructions[^1] = new BranchInst
        {
            Type = branch.Type, Op = branch.Op, Operands = branch.Operands, TrueWeight = branch.TrueWeight, FalseWeight = branch.FalseWeight,
            TrueTarget = pad, FalseTarget = normal, Parent = branch.Parent, Location = branch.Location,
        };
}
