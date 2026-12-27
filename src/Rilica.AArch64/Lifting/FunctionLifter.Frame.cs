using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What a function takes of the machine's stack for nobody but itself: a variable of its own, or no memory at all.</summary>
/// <remarks>
/// <para>
/// Most functions move the stack pointer by numbers that are in the code, and what they put there are registers that they
/// keep for their callers, and some rows of a picture. Where nothing that they call looks for the stack, all of it is as good
/// anywhere else. Then the function does not ask where the stack is, says to nobody how far it is used, and has nothing to
/// give back when an exception leaves it.
/// </para>
/// <para>
/// What is stored in one place of the function and loaded in others is the value that was stored, as long as the function
/// gives no address of its frame away. So a register that is kept is no load and no store, and its caller sees that it is as
/// it was.
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>A load or a store of the frame, or something else that has an address of it.</summary>
    /// <param name="Operand">Which of the operands is the address.</param>
    /// <param name="Offset">The bytes from where the stack was at first: it is less than that.</param>
    /// <param name="Size">The bytes that are loaded or stored; 0 for something else.</param>
    private readonly record struct FrameUse(Instruction Instruction, int Operand, long Offset, long Size = 0)
    {
        public long End => Offset + Size;

        public bool Overlaps(FrameUse other) => Offset < other.End && other.Offset < End;
    }

    /// <summary>Whether something is called that finds the stack where this function has set it.</summary>
    private bool _handsStackOn;

    /// <summary>The calls that take the position of the stack in case that a signal is handled.</summary>
    private readonly List<CallInst> _callsWithPosition = [];

    /// <summary>Whether nothing of the machine's stack is left in the function.</summary>
    private bool _isOffStack;

    /// <summary>The variable that the frame is where no address in it goes elsewhere: no other thread stores there.</summary>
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
        if (!isMovedByNumbers || !_stacksGiven.TrueForAll(stack => ReferenceEquals(Known(stack), position)) || FindUses() is not var (accesses, others, moves))
        {
            return;
        }

        if (others.Count == 0)
        {
            accesses = ReplaceLoads(accesses);
        }

        // (nor is anything lost with what a register had by chance)
        var byChance = accesses.FindAll(static access => access.Instruction is StoreInst { Operands: [ConstantUndef, _] });
        _dropped.UnionWith(byChance.Select(static access => access.Instruction));
        accesses = [.. accesses.Except(byChance)];
        if (accesses.Count + others.Count > 0 && !_context.HasFrames)
        {
            return;
        }

        PlaceUses(accesses, others);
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

        // All that is done with the frame; null where it is not only the function's own
        (List<FrameUse> Accesses, List<FrameUse> Others, List<Instruction> Moves)? FindUses()
        {
            List<FrameUse> accesses = [], others = [];
            var moves = new List<Instruction>();
            var given = _given.Select(static given => given.Store).ToHashSet<Instruction>(ReferenceEqualityComparer.Instance);
            foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
            {
                if (OffsetOf(instruction) is not null || (instruction is CallInst call && _callsWithPosition.Contains(call)))
                {
                    continue;
                }

                if (instruction is CallInst { Callee: Function { Name: MachineCodeFunctions.SetStack } })
                {
                    moves.Add(instruction);
                    continue;
                }

                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (OffsetOf(instruction.Operands[i]) is not { } offset)
                    {
                        continue;
                    }

                    long size = instruction switch
                    {
                        LoadInst { Ordering: AtomicOrdering.NotAtomic } load => load.Type.Size,
                        StoreInst { Ordering: AtomicOrdering.NotAtomic } store when i == 1 => store.Operands[0].Type.Size,
                        _ => 0,
                    };
                    var use = new FrameUse(instruction, i, offset, size);
                    if (use.End > 0 || (size == 0 && offset == 0 && _function.TakesRegisters))
                    {
                        // What the caller has there: arguments, or whatever is above them
                        return null;
                    }

                    if (size > 0)
                    {
                        accesses.Add(use);
                    }
                    else if (given.Contains(instruction))
                    {
                        // An address that is below the caller's stack is nothing to it
                        moves.Add(instruction);
                    }
                    else
                    {
                        others.Add(use);
                    }
                }
            }

            return (accesses, others, moves);
        }

        void PlaceUses(List<FrameUse> accesses, List<FrameUse> others)
        {
            if (accesses.Count + others.Count == 0)
            {
                return;
            }

            // With an address that goes elsewhere, all that the function has taken may be used, and it may be computed with as one
            // of a stack. Else it is only what the code names
            bool isWhole = others.Count > 0;
            long start = accesses.Concat(others).Min(static use => use.Offset), end = isWhole ? 0 : accesses.Max(static use => use.End);
            if (isWhole)
            {
                start = Math.Min(start, _stackWrites.Select(write => OffsetOf(write.Value)!.Value).Append(OffsetOf(_stackAtEntry!)!.Value).Min());
            }

            int align = isWhole ? CallingConvention.StackAlign : sizeof(ulong);
            var frame = InstructionBuilder.Allocate(_entry, IRTypes.Bytes(CallingConvention.AlignUp(end - start, align)), align);
            start = isWhole ? -CallingConvention.AlignUp(-start, align) : start;
            _positions.Add(frame);
            _ownFrame = isWhole ? null : frame;
            var places = new Dictionary<(long, bool), Value>();
            foreach (var (instruction, operand, offset, _) in accesses.Concat(others))
            {
                instruction.Operands[operand] = PlaceOf(offset, instruction.Operands[operand].Type is PointerType);
            }

            // (the addresses are the first that the function computes)
            Value PlaceOf(long offset, bool isPointer)
            {
                if (places.TryGetValue((offset, isPointer), out var place))
                {
                    return place;
                }

                var pointer = isPointer ? frame : PlaceOf(offset, isPointer: true);
                int before = _entry.Instructions.Count;
                _build.Block = _entry;
                place = isPointer ? _build.Step(frame, offset - start) : _build.NumberOf(pointer);
                if (_entry.Instructions.Count > before)
                {
                    _entry.Instructions.RemoveAt(before);
                    _entry.Instructions.Insert(1 + places.Count(static known => known.Value is not AllocaInst), (Instruction)place);
                }

                places.Add((offset, isPointer), place);
                return place;
            }
        }
    }

    /// <summary>
    /// Finds the loads of what is stored in one place only, before each of them, which are the value that is stored, and drops
    /// the stores that nothing loads then. Returns what is left.
    /// </summary>
    private List<FrameUse> ReplaceLoads(List<FrameUse> accesses)
    {
        var stores = accesses.FindAll(static access => access.Instruction is StoreInst);
        var withoutBlock = new Dictionary<BasicBlock, HashSet<BasicBlock>>(ReferenceEqualityComparer.Instance);
        var left = new List<FrameUse>();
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
