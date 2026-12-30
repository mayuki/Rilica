using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes what costs no more than keeping it where it is used, and not where the IR has it, before a function is compiled:
/// the result of a comparison (a jump compares by itself), the lower 32 bits of a number (half a register is there with the
/// whole), a pointer as a number or a number as a pointer (it is the same), and an address a constant number of bytes from a pointer
/// (one instruction, as a copy is). And the address of an element that is loaded and stored, which the instructions compute themselves
/// from the pointer and the index.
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
/// But it is computed at its uses, by one instruction more in each, in a loop that calls often and holds more than the ten registers
/// that a call keeps: it would be loaded from the stack there, by one instruction too, and what the loop changes went to the stack
/// with it. The decoder of arithmetic codes in libjpeg-turbo had nine such pointers in registers, and its counters in memory.</para>
/// <para>The address of an element (<c>&amp;p[i]</c>) that is only loaded from and stored to, as in <c>p[i] += x</c>, is in none of the
/// instructions if it is held: it is made by one or two of its own. Each access has the pointer and the index otherwise, and the index is
/// held in the place of the address.</para>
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

    // Scratch space belongs to one pass. A cast can exhaust the search budget with work still on the stack.
    private Dictionary<int, int>? _lastRead;
    private Stack<int>? _open;
    private Dictionary<Instruction, Instruction>? _copiesAt;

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

    private ValuesAtUses(Function function, Dominators? dominators = null)
    {
        _function = function;
        _dominators = dominators ?? new Dominators(function);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            AddUses(instruction);
            if (instruction is CallInst call)
            {
                _called.Add(call.Callee);
            }
        }
    }

    public static void Run(ModuleCompiler module, FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (module.UsesHostAddresses)
        {
            new ValuesAtUses(function, flow.Dominators).Run();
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
                if (_called.Contains(value) || !_users.TryGetValue(value, out var users) || (users is [var only] && only.Parent == block && only is not PhiInst))
                {
                    continue;
                }

                if (IsCheap(value) ? IsIndexed(value, users) ? IsHeldOverCalls(value, users) : value.Op is not (Opcode.PtrToInt or Opcode.IntToPtr) || IsThereAnyway(value, users)
                    : value is GetElementPtrInst element && IsPartOfAll(element, users) && LeavesRegisters(users) && IsThereAnyway(value, users))
                {
                    CopyToUses(value, users);
                }
            }
        }

        if (_replaced.Count == 0)
        {
            return;
        }

        var code = new List<Instruction>();
        foreach (var block in _function.Blocks)
        {
            code.Clear();
            code.EnsureCapacity(block.Instructions.Count);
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
        var copies = _copiesAt ??= new Dictionary<Instruction, Instruction>(ReferenceEqualityComparer.Instance);
        copies.Clear();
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
        while (cast is not GetElementPtrInst && from is GetElementPtrInst near && IsNear(near))
        {
            (step, from) = (near, near.Operands[0]);
        }

        if (from is Constant)
        {
            return true;
        }

        // Where the others read it, and all blocks that are entered with it for them
        var lastRead = _lastRead ??= [];
        var open = _open ??= new Stack<int>();
        lastRead.Clear();
        open.Clear();
        var predecessors = _predecessors ??= FindPredecessors();
        _casts++;
        int definedIn = (from as Instruction)?.Parent.Index ?? 0;
        foreach (var other in (_users.GetValueOrDefault(from) ?? []).Distinct())
        {
            // (the address of an element reads its pointer wherever it is computed: in a loop it is needed for the next turn)
            if (other == step && cast is not GetElementPtrInst)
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

    // Arm64 has 26 registers for a method's numbers and pointers. What the count takes for held may still be computed where it is used
    private const int MostHeld = 30;

    /// <summary>By the block: how many numbers and pointers it is entered with.</summary>
    private int[]? _held;

    /// <summary>
    /// Whether the blocks of some instructions are entered with no more than there are registers for. The pointer that an index is added
    /// to is held longer where each access adds it, and is in memory for all of a loop where there is no register left: LZ4's best
    /// compression ran 3% more instructions so.
    /// </summary>
    private bool LeavesRegisters(List<Instruction> users)
    {
        _held ??= CountHeld();
        return users.TrueForAll(user => _held[user.Parent.Index] <= MostHeld);
    }

    /// <summary>By the block: whether it is in a loop whose calls leave no register for the tables in structures; null for one in no loop.</summary>
    private bool?[]? _isFull;

    /// <summary>
    /// Whether a pointer that an index is added to would be in memory over the calls of the loops that use it, and is a constant away
    /// from one that is held there for others, or that several such pointers are computed from: one is held in the place of all then.
    /// </summary>
    private bool IsHeldOverCalls(Instruction address, List<Instruction> users)
    {
        _isFull ??= FindFullLoops();
        return IsInFullLoop(users) && (IsThereAnyway(address, users) || _users[address.Operands[0]].Exists(other =>
            --_left >= 0 && other != address && other is GetElementPtrInst near && IsNear(near) && _users.TryGetValue(near, out var others) && IsInFullLoop(others)));

        bool IsInFullLoop(List<Instruction> users) =>
            users.Exists(user => _isFull[user.Parent.Index] is true) && users.TrueForAll(user => _isFull[user.Parent.Index] is not false);
    }

    private bool?[] FindFullLoops()
    {
        int[] held = _held ??= CountHeld();
        double[] frequencies = BlockFrequencies.Of(_function, _dominators);
        var loops = _dominators.Loops();
        var around = new List<int>?[held.Length];
        for (int loop = 0; loop < loops.Count; loop++)
        {
            foreach (int block in loops[loop].Blocks)
            {
                (around[block] ??= []).Add(loop);
            }
        }

        // The count of what is held has no addresses that are copied to their uses, so those that would stay come to it
        int[] tables = new int[loops.Count];
        foreach (var address in _function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (address is GetElementPtrInst near && IsNear(near) && _users.TryGetValue(near, out var users) && IsIndexed(near, users))
            {
                foreach (int loop in users.SelectMany(user => around[user.Parent.Index] ?? []).Distinct())
                {
                    tables[loop] += loops[loop].Blocks.Contains(near.Parent.Index) ? 0 : 1;
                }
            }
        }

        // (a loop comes after those around it: in one without calls, what they hold may still have a register)
        bool?[] isFull = new bool?[held.Length];
        for (int loop = 0; loop < loops.Count; loop++)
        {
            var (header, _, blocks) = loops[loop];
            var calls = TablesBeforeLoops.CallsOf(_function, header, blocks, frequencies);
            bool isLoopFull = calls.Any(block => held[block] + tables[loop] > TablesBeforeLoops.MostOverCalls);
            foreach (int block in blocks)
            {
                isFull[block] = isLoopFull || (calls.Count > 0 && isFull[block] is true);
            }
        }

        return isFull;
    }

    /// <summary>By the block: how many numbers and pointers it is entered with.</summary>
    internal static int[] HeldInto(Function function) => CountHeld(function, Dominators.SuccessorsOf(function));

    private int[] CountHeld() => CountHeld(_function, _dominators.Successors);

    // Counting live values needs neither the map of instruction users nor the set of callees.
    private static int[] CountHeld(Function function, int[][] successors)
    {
        int[] held = new int[function.Blocks.Count];
        var numbers = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        List<int> definedIn = [];
        List<List<int>?> readIn = [];
        foreach (var block in function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                var phi = instruction as PhiInst;
                held[block.Index] += phi is not null && IsNumber(phi) ? 1 : 0;
                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    // (what is copied to its uses is held nowhere)
                    var value = instruction.Operands[i];
                    int at = phi is null ? block.Index : phi.IncomingBlocks[i].Index, from = value is Instruction definition ? definition.Parent.Index : -1;
                    if (from == at || !IsNumber(value) || (value is Instruction copied && IsCheap(copied)))
                    {
                        continue;
                    }

                    if (!numbers.TryGetValue(value, out int number))
                    {
                        numbers[value] = number = definedIn.Count;
                        definedIn.Add(from);
                        readIn.Add([]);
                    }

                    if (readIn[number] is { } blocks && (blocks is [] || blocks[^1] != at))
                    {
                        blocks.Add(at);
                    }
                }
            }
        }

        var live = new Liveness(successors, [.. definedIn], [.. readIn]);
        for (int number = 0; number < definedIn.Count; number++)
        {
            foreach (int block in live.BlocksOf(number))
            {
                held[block]++;
            }
        }

        return held;

        static bool IsNumber(Value value) => value is (Instruction or Argument) and { Type: IntType { Bits: <= 64 } or PointerType };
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

    /// <summary>
    /// Whether all that uses the address of an element are loads and stores of the element, whose instructions multiply the index and add
    /// it to the pointer themselves. The index is held then, and not the address.
    /// </summary>
    private static bool IsPartOfAll(GetElementPtrInst element, List<Instruction> users)
    {
        var indices = new List<(Value Index, long Size)>(1);
        return element.Type is PointerType && element.Operands[0] is not Constant && FunctionCompiler.OffsetOf(element, indices) is (0, true) &&
            indices is [(_, (1 or 2 or 4 or 8) and var size)] && users.TrueForAll(user => user switch
            {
                LoadInst { Ordering: AtomicOrdering.NotAtomic, Type: not VectorType } load => load.Type.StoreSize == size,
                StoreInst { Ordering: AtomicOrdering.NotAtomic, Operands: [{ Type: not VectorType } stored, _] } => stored != element && stored.Type.StoreSize == size,
                _ => false,
            });
    }

    private static bool IsNear(GetElementPtrInst address) => address.Type is PointerType && !FunctionCompiler.OffsetOf(address).HasVariable;

    private static Instruction Copy(Instruction value)
    {
        switch (value)
        {
            case ICmpInst compare:
                return new ICmpInst { Type = compare.Type, Op = compare.Op, Predicate = compare.Predicate, Operands = [.. compare.Operands] };

            case GetElementPtrInst element when !IsNear(element):
                return new GetElementPtrInst
                {
                    Type = element.Type,
                    Op = element.Op,
                    SourceElementType = element.SourceElementType,
                    IsInBounds = element.IsInBounds,
                    Operands = [.. element.Operands],
                };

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
