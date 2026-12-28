using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What a function takes of the machine's stack for nobody but itself: a variable of its own, or no memory at all.</summary>
/// <remarks>
/// <para>
/// Most functions move the stack pointer by numbers that are in the code, and what they put there are registers that they
/// keep for their callers. Where nothing that they call looks for the stack, that is as good anywhere else. Then the
/// function does not ask where the stack is, says to nobody how far it is used, and has nothing to give back when an
/// exception leaves it.
/// </para>
/// <para>
/// That is so only while nobody can tell. A program may compare an address with one of another function's frame, to see how
/// deep its calls are, or may come to the arguments of its caller by one. So a function that does more with an address in
/// its frame than load and store at a place that the code names stays where it is: that hands it on, returns it, puts it in
/// memory, compares it, or computes with it what is no number here.
/// </para>
/// <para>
/// What is stored in one place of the function and loaded in others is the value that was stored. So a register that is kept
/// is no load and no store, and the caller sees that it is as it was.
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>A load or a store of the frame.</summary>
    /// <param name="Operand">Which of the operands is the address.</param>
    /// <param name="Offset">The bytes from where the stack was at first: it is less than that.</param>
    /// <param name="Size">The bytes that are loaded or stored.</param>
    private readonly record struct FrameAccess(Instruction Instruction, int Operand, long Offset, long Size)
    {
        public long End => Offset + Size;

        public bool Overlaps(FrameAccess other) => Offset < other.End && other.Offset < End;
    }

    /// <summary>Whether something is called that finds the stack where this function has set it.</summary>
    private bool _handsStackOn;

    /// <summary>The calls that take the position of the stack in case that a signal is handled.</summary>
    private readonly List<CallInst> _callsWithPosition = [];

    /// <summary>Whether nothing of the machine's stack is left in the function.</summary>
    private bool _isOffStack;

    /// <summary>
    /// The variable that the frame is, or the position of the stack from which its places are, where the function only loads and
    /// stores at places that the code names: no other thread stores there.
    /// </summary>
    private Value? _ownFrame;

    private void TakeFrame()
    {
        if (_stackUse != StackUse.All || !HasStack || _handsStackOn || _positions.Count != 1)
        {
            return;
        }

        // (what nothing uses is no use of the frame either)
        CleanUp();
        var position = _positions.Single();
        var offsets = new Dictionary<Value, long?>(ReferenceEqualityComparer.Instance) { [position] = 0 };
        bool isMovedByNumbers = _stackWrites.TrueForAll(write => OffsetOf(write.Value) <= 0);
        if (!isMovedByNumbers || !_stacksGiven.TrueForAll(stack => ReferenceEquals(Known(stack), position)) || FindAccesses() is not var (accesses, moves))
        {
            return;
        }

        // (nor is anything lost with what a register had by chance)
        accesses = ReplaceLoads(accesses);
        var byChance = accesses.FindAll(static access => access.Instruction is StoreInst { Operands: [ConstantUndef, _] });
        _dropped.UnionWith(byChance.Select(static access => access.Instruction));
        accesses = [.. accesses.Except(byChance)];
        if (accesses.Count > 0)
        {
            if (!_context.HasFrames)
            {
                // A variable would be on the same stack
                _ownFrame = position;
                return;
            }

            MoveToVariable(accesses);
        }

        _dropped.UnionWith(moves);
        _dropped.Add((Instruction)position);
        _callsWithPosition.ForEach(static call => call.Operands = [InstructionBuilder.Constant(IRTypes.I64, 0)]);
        _isOffStack = true;

        // How far from the position a value is, if that is a number
        long? OffsetOf(Value value)
        {
            value = Known(value);
            if (!offsets.TryGetValue(value, out long? offset))
            {
                offset = value switch
                {
                    Instruction { Op: Opcode.Add, Operands: [var start, ConstantInt by] } => OffsetOf(start) + by.SExtValue,
                    GetElementPtrInst { SourceElementType: IntType { Bits: 8 }, Operands: [var start, ConstantInt by] } => OffsetOf(start) + by.SExtValue,
                    Instruction { Op: Opcode.IntToPtr or Opcode.PtrToInt, Operands: [var same] } => OffsetOf(same),
                    _ => null,
                };
                offsets.Add(value, offset);
            }

            return offset;
        }

        // The loads and stores of the frame, and what says where the stack is; null where anything else is done with an address
        // in it, or with what the caller has there
        (List<FrameAccess> Accesses, List<Instruction> Moves)? FindAccesses()
        {
            var accesses = new List<FrameAccess>();
            var moves = new List<Instruction>();
            foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
            {
                if (instruction is CallInst { Callee: Function { Name: MachineCodeFunctions.SetStack } })
                {
                    moves.Add(instruction);
                    continue;
                }

                if (OffsetOf(instruction) is not null || (instruction is CallInst call && _callsWithPosition.Contains(call)))
                {
                    continue;
                }

                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (OffsetOf(instruction.Operands[i]) is not { } offset)
                    {
                        continue;
                    }

                    var type = instruction switch
                    {
                        LoadInst { Ordering: AtomicOrdering.NotAtomic } load => load.Type,
                        StoreInst { Ordering: AtomicOrdering.NotAtomic } store when i == 1 => store.Operands[0].Type,
                        _ => null,
                    };
                    if (type is null || offset + type.Size > 0)
                    {
                        return null;
                    }

                    accesses.Add(new FrameAccess(instruction, i, offset, type.Size));
                }
            }

            return (accesses, moves);
        }

        // (only as much as the code names)
        void MoveToVariable(List<FrameAccess> accesses)
        {
            long start = accesses.Min(static access => access.Offset);
            long size = CallingConvention.AlignUp(accesses.Max(static access => access.End) - start, sizeof(ulong));
            var frame = InstructionBuilder.Allocate(_entry, IRTypes.Bytes(size), sizeof(ulong));
            _positions.Add(frame);
            _ownFrame = frame;
            var places = new Dictionary<long, Value>();
            foreach (var (instruction, operand, offset, _) in accesses)
            {
                if (!places.TryGetValue(offset, out var place))
                {
                    // (the addresses are the first that the function computes)
                    int before = _entry.Instructions.Count;
                    _build.Block = _entry;
                    place = _build.Step(frame, offset - start);
                    if (_entry.Instructions.Count > before)
                    {
                        _entry.Instructions.RemoveAt(before);
                        _entry.Instructions.Insert(1, (Instruction)place);
                    }

                    places.Add(offset, place);
                }

                instruction.Operands[operand] = place;
            }
        }
    }

    /// <summary>
    /// Finds the loads of what is stored in one place only, before each of them, which are the value that is stored, and drops
    /// the stores that nothing loads then. Returns what is left.
    /// </summary>
    private List<FrameAccess> ReplaceLoads(List<FrameAccess> accesses)
    {
        var stores = accesses.FindAll(static access => access.Instruction is StoreInst);
        var withoutBlock = new Dictionary<BasicBlock, HashSet<BasicBlock>>(ReferenceEqualityComparer.Instance);
        var left = new List<FrameAccess>();
        foreach (var load in accesses.Where(static access => access.Instruction is LoadInst))
        {
            if (stores.FindAll(load.Overlaps) is [{ Instruction: { Operands: [var value, _] } store } only] && only.Offset == load.Offset &&
                IRTypes.AreSame(value.Type, load.Instruction.Type) && IsBefore(store, load.Instruction))
            {
                _replaced.Add(load.Instruction, value);
            }
            else
            {
                left.Add(load);
            }
        }

        var loads = left.ToList();
        foreach (var store in stores)
        {
            if (loads.Exists(store.Overlaps))
            {
                left.Add(store);
            }
            else
            {
                _dropped.Add(store.Instruction);
            }
        }

        return left;

        // Whether every way to the one leads through the other
        bool IsBefore(Instruction first, Instruction second)
        {
            BasicBlock before = first.Parent, block = second.Parent;
            if (before == block)
            {
                return block.Instructions.IndexOf(first) < block.Instructions.IndexOf(second);
            }

            if (!withoutBlock.TryGetValue(before, out var reached))
            {
                withoutBlock.Add(before, reached = [_entry]);
                var pending = new Stack<BasicBlock>(before == _entry ? [] : [_entry]);
                while (pending.TryPop(out var at))
                {
                    foreach (var next in WaitingLoops.Successors(at))
                    {
                        if (next != before && reached.Add(next))
                        {
                            pending.Push(next);
                        }
                    }
                }
            }

            return !reached.Contains(block);
        }
    }
}
