using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes what costs no more than keeping it where it is used, and not where the IR has it, before a function is compiled:
/// the result of a comparison (a jump compares by itself), the lower 32 bits of a number (half a register is there with the
/// whole), a pointer as a number or a number as a pointer (it is the same), and an address a constant number of bytes from a pointer
/// (one instruction, as a copy is).
/// </summary>
/// <remarks>
/// <para>The optimizer has each value once, where every use can take it from, and that is far from some of them. In between
/// the JIT holds it in a register, or keeps it on the stack where it has none left: in the loops of a compressor much of what
/// is written to memory was that. The back ends of LLVM move such values to their uses for the same reason (CodeGenPrepare).
/// What a value is computed from is held longer for it, which is most often held there already.</para>
/// <para>A pointer as a number, or a number as a pointer, is computed where it is used only if what it is made of is held there
/// anyway. zstd's search for a match had each pointer into its input twice so. Where the pointer is needed no more it would be held in
/// the place of the number, which gains nothing, and LZ4's best compression ran 3% more instructions for it.</para>
/// <para>A pointer that an index is added to stays, as the start of a table in a structure is. AArch64 loads from a pointer and
/// an index or from a pointer and a constant, and not from all three: what was one instruction became four in LZ4's search for
/// a match. x64 has such an address, and the loops of LZ4 read and write memory less there as well where the pointer is kept.
/// </para>
/// <para>Within a block each use has its own too. Sharing one there was tried: it is as many instructions or more.</para>
/// <para>Only where a pointer is an address of the host. In a memory of the program's own an address that several accesses
/// are near of is made once for all of them (<c>FunctionCompiler.KeptOffsets</c>).</para>
/// </remarks>
internal sealed class ValuesAtUses
{
    private readonly Function _function;

    // What uses each value, once for each time that it does. A use as a function to be called is not among them: such a
    // value stays where it is
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Value> _called = new(ReferenceEqualityComparer.Instance);

    // The copies that are put in front of an instruction, and what they stand for
    private readonly Dictionary<Instruction, List<Instruction>> _copies = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _replaced = new(ReferenceEqualityComparer.Instance);

    // The instruction that each copy is put in front of, and by the instruction its place in its block
    private readonly Dictionary<Instruction, Instruction> _placeOf = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, int> _positions = new(ReferenceEqualityComparer.Instance);
    private readonly Dominators _dominators;
    private List<int>[]? _predecessors;

    // By the block: the last of the casts whose pointer it is entered with. And how many blocks and uses may be looked at for that in
    // all: a pointer may have as many uses as there are casts of it
    private int[] _enteredFor = [];
    private int _casts, _left = 1_000_000;

    private ValuesAtUses(Function function)
    {
        _function = function;
        _dominators = new Dominators(function);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            AddUses(instruction);
            if (instruction is CallInst call)
            {
                _called.Add(call.Callee);
            }
        }
    }

    public static void Run(ModuleCompiler module, Function function)
    {
        if (module.UsesHostAddresses)
        {
            new ValuesAtUses(function).Run();
        }
    }

    private void Run()
    {
        // What uses a value comes before it here, so that a copy's own operands are copied to it after that. (A phi uses a
        // value at the end of the block that it comes from.)
        foreach (int b in _dominators.Order.Reverse())
        {
            var block = _function.Blocks[b];
            for (int i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var value = block.Instructions[i];
                if (IsCheap(value) && !_called.Contains(value) && _users.TryGetValue(value, out var users) &&
                    !(users is [var only] && only.Parent == block && only is not PhiInst) && !IsIndexed(value, users) &&
                    (value.Op is not (Opcode.PtrToInt or Opcode.IntToPtr) || IsThereAnyway(value, users)))
                {
                    CopyToUses(value, users);
                }
            }
        }

        if (_replaced.Count == 0)
        {
            return;
        }

        foreach (var block in _function.Blocks)
        {
            var code = new List<Instruction>(block.Instructions.Count);
            foreach (var instruction in block.Instructions)
            {
                if (!_replaced.Contains(instruction))
                {
                    AddWithCopies(instruction, code);
                }
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(code);
        }
    }

    private void CopyToUses(Instruction value, List<Instruction> users)
    {
        // One for each place: what several phis take from the same block is computed there once
        var copies = new Dictionary<Instruction, Instruction>(ReferenceEqualityComparer.Instance);
        foreach (var user in users.Distinct().ToArray())
        {
            Value[] operands = [.. user.Operands];
            for (int i = 0; i < operands.Length; i++)
            {
                if (operands[i] != value)
                {
                    continue;
                }

                var place = user is PhiInst phi ? phi.IncomingBlocks[i].Terminator : user;
                if (!copies.TryGetValue(place, out var copy))
                {
                    copies[place] = copy = Copy(value);
                    PutBefore(place, copy);
                    AddUses(copy);
                }

                operands[i] = copy;
            }

            user.Operands = operands;
        }

        _replaced.Add(value);
        foreach (var operand in value.Operands)
        {
            if (_users.TryGetValue(operand, out var others))
            {
                others.Remove(value);
            }
        }
    }

    private static bool IsCheap(Instruction value) => value switch
    {
        // (truth values that are compared may be comparisons themselves: each copy of one would copy all that it is made of)
        ICmpInst { Operands: [{ Type: IntType { Bits: > 1 and <= 64 } or PointerType }, _] } => true,
        { Op: Opcode.Trunc, Type: IntType { Bits: 32 }, Operands: [{ Type: IntType { Bits: 64 } }] } => true,
        { Op: Opcode.PtrToInt, Type: IntType { Bits: 64 }, Operands: [{ Type: PointerType }] } => true,
        { Op: Opcode.IntToPtr, Type: PointerType, Operands: [{ Type: IntType { Bits: 64 } }] } => true,
        GetElementPtrInst address => IsNear(address),
        _ => false,
    };

    /// <summary>
    /// Whether what a pointer or a number is cast from is needed at or after each use of the cast, for others. Then it is one value
    /// where it was two. Otherwise it would only be another of the two that is held.
    /// </summary>
    private bool IsThereAnyway(Instruction cast, List<Instruction> users)
    {
        Instruction? step = cast;
        var from = cast.Operands[0];
        while (from is GetElementPtrInst near && IsNear(near))
        {
            (step, from) = (near, near.Operands[0]);
        }

        if (from is Constant)
        {
            return true;
        }

        // Where the others read it, and all blocks that are entered with it for them
        var lastRead = new Dictionary<int, int>();
        var open = new Stack<int>();
        var predecessors = _predecessors ??= FindPredecessors();
        _casts++;
        int definedIn = (from as Instruction)?.Parent.Index ?? 0;
        foreach (var other in (_users.GetValueOrDefault(from) ?? []).Distinct())
        {
            if (other == step)
            {
                continue;
            }

            foreach (var (block, position) in PlacesOf(other, from))
            {
                if (--_left < 0)
                {
                    return false;
                }

                lastRead[block] = Math.Max(lastRead.GetValueOrDefault(block, -1), position);
                if (block != definedIn)
                {
                    Enter(block);
                }
            }
        }

        while (open.TryPop(out int block))
        {
            if (--_left < 0)
            {
                return false;
            }

            foreach (int predecessor in predecessors[block])
            {
                if (predecessor != definedIn)
                {
                    Enter(predecessor);
                }
            }
        }

        return users.Distinct().All(user => PlacesOf(user, cast).All(place =>
            --_left >= 0 && (lastRead.GetValueOrDefault(place.Block, -1) >= place.Position ||
                Array.Exists(_dominators.Successors[place.Block], successor => _enteredFor[successor] == _casts))));

        void Enter(int block)
        {
            if (_enteredFor[block] != _casts)
            {
                _enteredFor[block] = _casts;
                open.Push(block);
            }
        }
    }

    /// <summary>Where an instruction reads a value: its block, and the place in that. A phi reads at the end of the blocks that it comes from.</summary>
    private IEnumerable<(int Block, int Position)> PlacesOf(Instruction user, Value value)
    {
        if (user is PhiInst phi)
        {
            return phi.IncomingBlocks.Where((_, i) => phi.Operands[i] == value).Select(static block => (block.Index, int.MaxValue));
        }

        while (_placeOf.TryGetValue(user, out var place))
        {
            user = place;
        }

        return [(user.Parent.Index, _positions[user])];
    }

    private List<int>[] FindPredecessors()
    {
        _enteredFor = new int[_function.Blocks.Count];
        List<int>[] predecessors = [.. _function.Blocks.Select(static _ => new List<int>())];
        foreach (var block in _function.Blocks)
        {
            foreach (int successor in _dominators.Successors[block.Index])
            {
                predecessors[successor].Add(block.Index);
            }

            for (int i = 0; i < block.Instructions.Count; i++)
            {
                _positions[block.Instructions[i]] = i;
            }
        }

        return predecessors;
    }

    /// <summary>Whether a value is a pointer that one of its uses adds an index to.</summary>
    private static bool IsIndexed(Instruction value, List<Instruction> users) =>
        value is GetElementPtrInst && users.Any(user => user is GetElementPtrInst address && address.Operands[0] == value && !IsNear(address));

    private static bool IsNear(GetElementPtrInst address) => address.Type is PointerType && !FunctionCompiler.OffsetOf(address).HasVariable;

    private static Instruction Copy(Instruction value)
    {
        switch (value)
        {
            case ICmpInst compare:
                return new ICmpInst { Type = compare.Type, Op = compare.Op, Predicate = compare.Predicate, Operands = [.. compare.Operands] };

            case GetElementPtrInst address:
            {
                // From the pointer that the first of several that follow each other starts from: a loop that is unrolled has a
                // row of them, each some bytes from the one before
                long offset = 0;
                bool isInBounds = true;
                Value from = address;
                while (from is GetElementPtrInst near && IsNear(near))
                {
                    offset += FunctionCompiler.OffsetOf(near).Constant;
                    isInBounds &= near.IsInBounds;
                    from = near.Operands[0];
                }

                return new GetElementPtrInst
                {
                    Type = address.Type,
                    Op = address.Op,
                    SourceElementType = FunctionLowering.IntegerOf(8),
                    IsInBounds = isInBounds,
                    Operands = [from, new ConstantInt { Type = FunctionLowering.IntegerOf(64), Value = (ulong)offset }],
                };
            }

            default:
                return new Instruction { Type = value.Type, Op = value.Op, Operands = [.. value.Operands] };
        }
    }

    private void AddUses(Instruction user)
    {
        foreach (var operand in user.Operands)
        {
            if (operand is Instruction or Argument)
            {
                if (!_users.TryGetValue(operand, out var users))
                {
                    _users[operand] = users = [];
                }

                users.Add(user);
            }
        }
    }

    private void PutBefore(Instruction at, Instruction copy)
    {
        (copy.Parent, copy.Location) = (at.Parent, at.Location);
        _placeOf[copy] = at;
        if (!_copies.TryGetValue(at, out var copies))
        {
            _copies[at] = copies = [];
        }

        copies.Add(copy);
    }

    /// <summary>Adds an instruction behind the copies that it uses, of which each has its own in front of it.</summary>
    private void AddWithCopies(Instruction instruction, List<Instruction> code)
    {
        if (_copies.TryGetValue(instruction, out var copies))
        {
            foreach (var copy in copies)
            {
                AddWithCopies(copy, code);
            }
        }

        code.Add(instruction);
    }
}
