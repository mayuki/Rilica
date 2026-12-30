using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes a value in the branch that uses it, and not before the jump that may lead past it, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>The optimizer computes ahead what is cheap, so that it can make one condition of two or has the value for both ways
/// (SimplifyCFG), and leaves it to a back end to put it where it is needed (LLVM's MachineSink). The JIT leaves a value where the
/// CIL has it. In the loops of a compressor, which look at several places for a match and find none in most of them, much was
/// computed for nothing, and stored on the stack as well where there was no register for it.</para>
/// <para>What a value is computed from is held up to the branch for it. To leave it where that would take more registers was
/// tried in four ways and made no difference that was the same for two programs.</para>
/// </remarks>
internal sealed class ValuesInBranches
{
    private readonly Function _function;
    private readonly Dominators _dominators;

    // Common dominator of the final use sites seen so far. A phi uses each input on its incoming edge.
    private readonly int[] _common;

    // By the block, all loops that it is in, by their first blocks
    private readonly HashSet<int>[] _loops;
    private readonly int[] _entries;
    private readonly Dictionary<(int, int), bool> _isPassed = [];

    private ValuesInBranches(Function function, Dominators dominators)
    {
        _function = function;
        _dominators = dominators;
        _common = new int[FunctionCompiler.NumberInstructions(function)];
        Array.Fill(_common, -1);
        _entries = new int[function.Blocks.Count];
        _loops = new HashSet<int>[function.Blocks.Count];
        foreach (int b in _dominators.Order)
        {
            _loops[b] = [];
            foreach (int successor in _dominators.Successors[b])
            {
                _entries[successor]++;
            }

            foreach (var instruction in function.Blocks[b].Instructions)
            {
                // A phi uses its inputs on their incoming edges, including back edges.
                if (instruction is PhiInst)
                {
                    AddUses(instruction, b);
                }
            }
        }

        foreach (var loop in _dominators.Loops())
        {
            foreach (int b in loop.Blocks)
            {
                _loops[b].Add(loop.Header);
            }
        }
    }

    public static void Run(ModuleCompiler module, FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (module.UsesHostAddresses && function.Blocks.Count > 2)
        {
            new ValuesInBranches(function, flow.Dominators).Run();
        }
    }

    private void Run()
    {
        // What uses a value comes before it here: what only that needs goes with it
        foreach (int b in _dominators.Order.Reverse())
        {
            bool branches = _dominators.Successors[b].Length >= 2;

            var code = _function.Blocks[b].Instructions;
            bool isWritten = false;
            for (int i = code.Count - 1; i >= 0; i--)
            {
                var value = code[i];
                if (branches && PlaceOf(value, b, isWritten) is { } to)
                {
                    code.RemoveAt(i);
                    Put(value, to);
                }

                // Ordinary SSA uses precede their definitions in this traversal.
                if (value is not PhiInst)
                {
                    AddUses(value, value.Parent.Index);
                }

                if (branches)
                {
                    isWritten |= Writes(value);
                }
            }
        }
    }

    /// <summary>The block in which a value should be computed instead of its own, or null if it stays.</summary>
    private int? PlaceOf(Instruction value, int block, bool isWritten)
    {
        bool isLoad = value is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } && !isWritten;
        int to = _common[value.Id];
        if (to < 0 || to == block || !(isLoad || IsComputed(value)))
        {
            return null;
        }

        while (to != block && !_loops[to].IsSubsetOf(_loops[block]))
        {
            to = _dominators[to];
        }

        // (nothing is written on the way of a load if that is one jump)
        return to != block && IsPassed(block, to) && (!isLoad || (_dominators[to] == block && _entries[to] == 1)) ? to : null;
    }

    /// <summary>Whether some way leads from a block to the end of the function, or to the block again, and not through another.</summary>
    private bool IsPassed(int block, int other)
    {
        if (_isPassed.TryGetValue((block, other), out bool known))
        {
            return known;
        }

        var visited = new HashSet<int> { other };
        var next = new Stack<int>([block]);
        while (next.TryPop(out int from))
        {
            if (_function.Blocks[from].Terminator.Op == Opcode.Ret || Array.IndexOf(_dominators.Successors[from], block) >= 0)
            {
                return _isPassed[(block, other)] = true;
            }

            foreach (int successor in _dominators.Successors[from])
            {
                if (visited.Add(successor))
                {
                    next.Push(successor);
                }
            }
        }

        return _isPassed[(block, other)] = false;
    }

    private void Put(Instruction value, int to)
    {
        var block = _function.Blocks[to];
        block.Instructions.Insert(block.Instructions.FindIndex(static each => each is not PhiInst), value);
        value.Parent = block;
    }

    /// <summary>Whether an instruction gives a value of its operands, and does and reads nothing else.</summary>
    internal static bool IsComputed(Instruction value) => value switch
    {
        CallInst call => call.IntrinsicName is { } name && FunctionCompiler.IsPureIntrinsic(name),
        PhiInst or AllocaInst or LoadInst or AtomicRMWInst or AtomicCmpXchgInst or { Op: Opcode.VAArg or Opcode.Unsupported } => false,
        _ => !value.Type.IsVoid,
    };

    private static bool Writes(Instruction instruction) => instruction switch
    {
        CallInst call => call.IntrinsicName is not { } name || !FunctionCompiler.IsPureIntrinsic(name),
        LoadInst load => load.IsVolatile || load.Ordering != AtomicOrdering.NotAtomic,
        _ => instruction is StoreInst or AtomicRMWInst or AtomicCmpXchgInst or FenceInst or { Op: Opcode.VAArg or Opcode.Unsupported },
    };

    private void AddUses(Instruction user, int block)
    {
        for (int i = 0; i < user.Operands.Length; i++)
        {
            Add(user.Operands[i], user is PhiInst phi ? phi.IncomingBlocks[i].Index : block);
        }

        if (user is CallInst call)
        {
            Add(call.Callee, block);
        }

        void Add(Value operand, int at)
        {
            // (a phi may name a block that nothing leads to, which is on no way)
            if (operand is Instruction definition && _dominators[at] >= 0)
            {
                ref int common = ref _common[definition.Id];
                common = common < 0 ? at : _dominators.Common(common, at);
            }
        }
    }
}
