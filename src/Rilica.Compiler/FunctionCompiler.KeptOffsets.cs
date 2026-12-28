using System.Collections;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// The offsets that masked pointers are, kept. An access makes of its pointer an offset of the memory
/// (<see cref="EmitOffsetOfPointer"/>), and where that is a mask, the JIT finds some of the accesses of a method that
/// mask the same pointer and not all. So a pointer that several accesses go through has a local for its offset: an
/// access makes the offset and writes the local, and an access that every way reaches with the local written reads
/// it instead.
/// </summary>
/// <remarks>
/// <para>
/// Only a mask is worth it. A pointer that is cut to 32 bits or widened from them becomes an offset by a move
/// between registers, which a processor makes while it renames them, at no cost in time: kept, a kernel ran 1.6%
/// fewer instructions in no fewer cycles, and its methods had the locals to hold.
/// </para>
/// <para>
/// Which accesses those are is the question of available expressions, asked of the blocks. What a block leaves kept
/// is what it was entered with, apart from the pointers it defines itself (a phi, or what a loop computes anew: the
/// local has the offset of the value before), and what its own accesses keep; what it is entered with is what all
/// of its predecessors leave, and nothing in the function's first block.
/// </para>
/// <para>
/// A local read where it was not written would be an address that nothing has checked. So the code that follows the
/// plan does not trust it. An access keeps an offset only where the code is run on every way through its block
/// (<see cref="Emit.ILBuilder.IsStraight"/>), which the builder knows of the code it was given and not of what the
/// plan expected; and every access that the plan said would keep one has to have come by, in its block, with the
/// offset kept when it has: otherwise the compiler stops and says that it is wrong, since the blocks after it were
/// planned to read what would not be there. The locals of such a method are also zeroed
/// (<see cref="Emit.MethodDef.InitLocals"/>): what the JIT cannot tell is written before it is read is then an
/// offset inside the memory, and not what the stack had.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    // The pointers whose offsets are kept, numbered, and the local of each (-1 until the code first needs it)
    private Dictionary<Value, int>? _keptOffsets;
    private int[] _offsetLocals = [];

    // By the number of an access: whether the offset it makes is kept for the accesses after it
    private bool[] _keepsOffset = [];

    // By the block: the offsets that are kept on every way into it, and how many of its accesses keep one
    private BitArray[] _offsetsKeptInto = [];
    private int[] _keepingAccesses = [];

    // By the block: the offsets whose locals its code reads (by loads and stores, which the plan knows, and by all else that
    // takes an address), and those that it or a block after it reads as they are where it begins (made once that is asked
    // for, when all blocks are emitted: OffsetHeldAt)
    private BitArray[] _offsetsRead = [];
    private BitArray[]? _offsetsReadAfter;

    // While a block is emitted: what is kept now, and how many of its keeping accesses are still to come
    private BitArray? _offsetsKeptNow, _offsetsReadNow;
    private int _keepingAccessesLeft;

    /// <summary>True for a pointer whose offset is made where it is used: no constant, and no variable of the frame.</summary>
    private static bool HasOffsetToKeep(Value pointer) => pointer is Argument || pointer is Instruction and not AllocaInst;

    /// <summary>
    /// Finds the pointers whose offsets are worth a local, the accesses that write it, and what each block is
    /// entered with.
    /// </summary>
    private void PlanKeptOffsets()
    {
        if (!_module.MasksAddresses)
        {
            return;
        }

        int count = _uses.Length, blocks = _function.Blocks.Count;

        // What is emitted: an instruction in its own place, and what is computed where such a one uses it. What is
        // computed only on some ways through its block (the later halves of a branch's condition, and what an exception passes)
        // keeps nothing.
        var emitted = new bool[count];
        var lazy = new bool[count];
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (!_inlined[instruction.Id] && !IsDead(instruction))
                {
                    MarkEmitted(instruction, emitted);
                }
            }

            if (block.Terminator is BranchInst { IsOfLanding: true })
            {
                // (what is behind the call has not run where an exception comes out of it)
                for (int i = block.Instructions.Count - 1; block.Instructions[i] is not CallInst { IntrinsicName: Unwinding.Begin }; i--)
                {
                    MarkLazy(block.Instructions[i], isWhole: true, lazy);
                }
            }
            else if (block.Terminator is BranchInst branch && BranchesOnCondition(branch))
            {
                MarkLazyHalves(branch.Operands[0], isLazy: false, lazy);
            }
        }

        // The pointers that two accesses or more go through
        var accesses = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is LoadInst or StoreInst && emitted[instruction.Id] &&
                    OperandOf(instruction, PointerIndex(instruction)) is var pointer && HasOffsetToKeep(pointer))
                {
                    accesses[pointer] = accesses.GetValueOrDefault(pointer) + 1;
                }
            }
        }

        var numbers = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        foreach (var (pointer, times) in accesses)
        {
            if (times > 1)
            {
                numbers[pointer] = numbers.Count;
            }
        }

        if (numbers.Count == 0)
        {
            return;
        }

        // Of each block: the pointers it defines, those its accesses keep the offsets of, and how often it goes
        // through each
        int n = numbers.Count;
        var defined = new BitArray[blocks];
        var kept = new BitArray[blocks];
        var leaves = new BitArray[blocks];
        var entered = new BitArray[blocks];
        var predecessors = new List<int>[blocks];
        var through = new Dictionary<(int Block, int Pointer), int>();
        for (int b = 0; b < blocks; b++)
        {
            defined[b] = new BitArray(n);
            kept[b] = new BitArray(n);
            leaves[b] = new BitArray(n, true);
            entered[b] = new BitArray(n);
            predecessors[b] = [];
        }

        foreach (var block in _function.Blocks)
        {
            int b = block.Index;
            foreach (int successor in Successors(block.Terminator).Select(static s => s.Index).Distinct())
            {
                predecessors[successor].Add(b);
            }

            foreach (var instruction in block.Instructions)
            {
                if (numbers.TryGetValue(instruction, out int own))
                {
                    defined[b][own] = true;
                }

                if (instruction is LoadInst or StoreInst && emitted[instruction.Id] &&
                    numbers.TryGetValue(OperandOf(instruction, PointerIndex(instruction)), out int number))
                {
                    through[(b, number)] = through.GetValueOrDefault((b, number)) + 1;
                    if (!lazy[instruction.Id])
                    {
                        kept[b][number] = true;
                    }
                }
            }
        }

        // What every way into a block has kept: the most that holds, found from all of it downwards
        var scratch = new BitArray(n);
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int b = 0; b < blocks; b++)
            {
                // (the first block is entered from outside, and a block that nothing leads to is never entered)
                scratch.SetAll(b != 0 && predecessors[b].Count > 0);
                if (b != 0)
                {
                    foreach (int predecessor in predecessors[b])
                    {
                        scratch.And(leaves[predecessor]);
                    }
                }

                entered[b].SetAll(false);
                entered[b].Or(scratch);
                scratch.And(Not(defined[b], n));
                scratch.Or(kept[b]);
                if (!Same(scratch, leaves[b]))
                {
                    leaves[b].SetAll(false);
                    leaves[b].Or(scratch);
                    changed = true;
                }
            }
        }

        // A local is worth it for an offset that some access reads: one that finds it kept when its block is
        // entered, or that follows another of its block
        var isRead = new bool[n];
        bool any = false;
        foreach (var ((b, number), times) in through)
        {
            bool onEntry = entered[b][number] && !defined[b][number];
            if (onEntry || (times > 1 && kept[b][number]))
            {
                isRead[number] = any = true;
            }
        }

        if (!any)
        {
            return;
        }

        _keptOffsets = new(ReferenceEqualityComparer.Instance);
        foreach (var (pointer, number) in numbers)
        {
            if (isRead[number])
            {
                _keptOffsets[pointer] = number;
            }
        }

        _offsetLocals = new int[n];
        Array.Fill(_offsetLocals, -1);
        _keepsOffset = new bool[count];
        _keepingAccesses = new int[blocks];
        _offsetsKeptInto = entered;
        _offsetsRead = new BitArray[blocks];
        for (int b = 0; b < blocks; b++)
        {
            _offsetsRead[b] = new BitArray(n);
        }

        foreach (var block in _function.Blocks)
        {
            entered[block.Index].And(Not(defined[block.Index], n));
            foreach (var instruction in block.Instructions)
            {
                if (instruction is LoadInst or StoreInst && emitted[instruction.Id] && !lazy[instruction.Id] &&
                    _keptOffsets.ContainsKey(OperandOf(instruction, PointerIndex(instruction))))
                {
                    _keepsOffset[instruction.Id] = true;
                    _keepingAccesses[block.Index]++;
                }
            }
        }
    }

    /// <summary>
    /// Whether the local of a kept offset holds one at the start of a block that is read from it there or later; null for a local
    /// that is of no kept offset.
    /// </summary>
    private bool? OffsetHeldAt(BasicBlock block, int local)
    {
        int number = Array.IndexOf(_offsetLocals, local);
        if (number < 0)
        {
            return null;
        }

        if (_offsetsReadAfter is null)
        {
            int count = _function.Blocks.Count;
            _offsetsReadAfter = new BitArray[count];
            for (int b = 0; b < count; b++)
            {
                _offsetsReadAfter[b] = new BitArray(_offsetLocals.Length);
            }

            var read = new BitArray(_offsetLocals.Length);
            for (bool changed = true; changed;)
            {
                changed = false;
                for (int b = count - 1; b >= 0; b--)
                {
                    read.SetAll(false);
                    read.Or(_offsetsRead[b]);
                    foreach (var successor in Successors(_function.Blocks[b].Terminator))
                    {
                        read.Or(_offsetsReadAfter[successor.Index]);
                    }

                    read.And(_offsetsKeptInto[b]);
                    if (!Same(read, _offsetsReadAfter[b]))
                    {
                        _offsetsReadAfter[b].SetAll(false);
                        _offsetsReadAfter[b].Or(read);
                        changed = true;
                    }
                }
            }
        }

        return _offsetsReadAfter[block.Index][number];
    }

    /// <summary>Marks an instruction that is emitted, and what its code computes in place of its operands.</summary>
    private void MarkEmitted(Instruction instruction, bool[] emitted)
    {
        emitted[instruction.Id] = true;

        // (a store to a barrier's word computes nothing)
        if (instruction is StoreInst store && IsBarrierWord(store.Operands[1]))
        {
            return;
        }

        for (int i = 0; i < instruction.Operands.Length; i++)
        {
            if (OperandOf(instruction, i) is Instruction operand && _inlined[operand.Id] && !emitted[operand.Id] && !LeavesOut(instruction, i))
            {
                MarkEmitted(operand, emitted);
            }
        }
    }

    /// <summary>
    /// Marks what a branch's condition computes on some ways only, as <see cref="EmitJumpIf"/> emits it: of a
    /// condition that is two, everything of the second, and of the first what is lazy in it.
    /// </summary>
    private void MarkLazyHalves(Value condition, bool isLazy, bool[] lazy)
    {
        if (HalvesOf(condition) is var (first, second, _))
        {
            MarkLazyHalves(first, isLazy, lazy);
            MarkLazyHalves(second, isLazy: true, lazy);
        }
        else if (NegatedCondition(condition) is { } negated)
        {
            MarkLazyHalves(negated, isLazy, lazy);
        }
        else if (isLazy)
        {
            MarkLazy(condition, isWhole: false, lazy);
        }
    }

    /// <summary>Marks what is computed in the place of a value, or for an instruction as a whole.</summary>
    private void MarkLazy(Value value, bool isWhole, bool[] lazy)
    {
        if (value is Instruction instruction && (isWhole || _inlined[instruction.Id]))
        {
            lazy[instruction.Id] = true;
            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                MarkLazy(OperandOf(instruction, i), isWhole: false, lazy);
            }
        }
    }

    /// <summary>
    /// Begins a block, after its label: what is kept is what every way into it has kept. The block before is
    /// checked unless its code is of no use anyway (an instruction of the function was not compiled).
    /// </summary>
    private void BeginKeptOffsets(BasicBlock block, bool isChecked)
    {
        if (_keptOffsets is null)
        {
            return;
        }

        if (isChecked)
        {
            CheckKeptOffsets();
        }

        _il.BeginStretch();
        _offsetsKeptNow = new BitArray(_offsetsKeptInto[block.Index]);
        _offsetsReadNow = _offsetsRead[block.Index];
        _keepingAccessesLeft = _keepingAccesses[block.Index];
    }

    /// <summary>
    /// Ends a block: every access that was to keep an offset has. One that did not come by would leave the blocks
    /// after it reading a local that was not written.
    /// </summary>
    private void CheckKeptOffsets()
    {
        if (_keepingAccessesLeft != 0)
        {
            throw new InvalidOperationException(
                $"'{_function.Name}': the accesses that keep the offsets of pointers are not those that were planned ({_keepingAccessesLeft} left)");
        }
    }

    /// <summary>
    /// Pushes the offset of a pointer whose offset is kept, as wide as an address of the host: from its local where
    /// the local is written on every way here, and made of the pointer where not. An access that the plan chose
    /// keeps what it makes.
    /// </summary>
    private void EmitKeptOffset(Value pointer, int number, Instruction? access)
    {
        bool keeps = access is not null && _keepsOffset[access.Id];
        if (_offsetLocals[number] < 0)
        {
            // (a block that reads the local may come before the blocks that write it)
            _offsetLocals[number] = NewLocal(CilType.Ptr);
        }

        int local = _offsetLocals[number];
        if (_offsetsKeptNow![number])
        {
            _il.LoadLocal(local);
            _offsetsReadNow![number] = true;
        }
        else
        {
            EmitValue(pointer);
            EmitOffsetOfPointer();
            if (keeps)
            {
                // The blocks after this one count on it: it has to be run on every way through this one
                if (!_il.IsStraight)
                {
                    throw new InvalidOperationException(
                        $"'{_function.Name}': an access that was to keep the offset of a pointer is not on every way through its block");
                }

                _il.StoreLocal(local);
                _il.LoadLocal(local);
                _offsetsKeptNow[number] = true;
            }
        }

        if (keeps)
        {
            _keepingAccessesLeft--;
        }
    }

    private static BitArray Not(BitArray bits, int length)
    {
        var result = new BitArray(bits);
        result.Not();
        return result;
    }

    private static bool Same(BitArray a, BitArray b)
    {
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }
}
