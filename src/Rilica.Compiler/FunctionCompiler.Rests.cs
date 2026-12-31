using System.Numerics;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <summary>What the code reads of the values that an interpreter's loop has at rest in memory (FunctionCompiler.Interpreters.cs).</summary>
/// <remarks>
/// <para>
/// The JIT loads a local whose address is known elsewhere each time that it is read. An instruction of the program that is interpreted
/// reads the same one a few times, and what is before the loop does so with what it has just computed for it: QuickJS builds the frame of
/// each call of its program so.
/// </para>
/// <para>
/// So a value at rest has a common local besides, which the first of several reads fills, or the instruction that computes the value. It is
/// read up to the next call and not beyond: it is never needed after one, takes none of the registers that calls keep, and is never
/// stored. The address of the function's frame is treated as such a value.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>The bit of the frame's address among the values at rest. The others have those below, and those that none is left for are loaded each time.</summary>
    private const ulong FrameAsRest = 1UL << 63;

    /// <summary>By a value at rest: its bit. All that are held in one place have the same.</summary>
    private readonly Dictionary<Instruction, int> _restOf = [];

    /// <summary>By the bit: the place in memory and the common local, or -1 if nothing reads that.</summary>
    private readonly int[] _restPlaces = new int[64], _restLocals = new int[64];

    /// <summary>By the block of the function's own method: which of them are in their common locals where it begins.</summary>
    private ulong[] _restsInto = [];

    /// <summary>By the instruction: which of them are put into their common locals before it.</summary>
    private readonly Dictionary<Instruction, ulong> _restsFetched = [];

    /// <summary>The instructions that call something, themselves or in what they take: after them none is in its common local.</summary>
    private readonly HashSet<Instruction> _restsLost = [];

    /// <summary>By the instruction that computes a value at rest: the common local that it puts it into as well.</summary>
    private readonly Dictionary<Instruction, int> _restsKept = [];
    private Instruction? _lastRestKept;

    /// <summary>Which of them are in their common locals where the code is that is being emitted.</summary>
    private ulong _restsHeld;

    /// <summary>The frame's address at rest, or -1 if there is none, and whether anything reads it.</summary>
    private int _frameAtRest = -1;
    private bool _isFrameAtRest;

    /// <summary>Finds where each value at rest is in its common local.</summary>
    /// <param name="tracked">The values that have locals.</param>
    /// <param name="united">By the value: the one that stands for all that are held in its local.</param>
    /// <param name="atRest">The values at rest, by what stands for them.</param>
    /// <param name="slotsOf">By what stands for a value: its locals.</param>
    private void PlanRests(List<Instruction> tracked, int[] united, HashSet<int> atRest, int[][] slotsOf)
    {
        // (where the code has two ways, one for Arm64, the one that is not taken would fetch what the other reads)
        if (_stepsOf.Count > 0 || _function.Blocks.Exists(static block => block.Instructions.Exists(static i => i is CallInst call && IsOnArm(call))))
        {
            return;
        }

        var bits = new Dictionary<int, int>();
        foreach (int v in atRest.Order().Take(63))
        {
            _restPlaces[bits[v] = bits.Count] = slotsOf[v][0];
        }

        for (int v = 0; v < tracked.Count; v++)
        {
            if (bits.TryGetValue(united[v], out int bit))
            {
                _restOf[tracked[v]] = bit;
            }
        }

        ulong MaskOf(Value value) => value switch
        {
            AllocaInst alloca when _frameOffsets.ContainsKey(alloca) => _frameAtRest >= 0 ? FrameAsRest : 0,
            Instruction instruction when _restOf.TryGetValue(instruction, out int bit) => 1UL << bit,
            _ => 0,
        };

        // What each instruction that is emitted by itself reads, with those that are operands of it, and what of it several times; and whether it
        // calls something, or an operand of it does, before or after others are computed
        Dictionary<int, ulong> reads = [], repeated = [];
        HashSet<int> calling = [], callingWithin = [];
        foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions).Where(static instruction => instruction is not PhiInst))
        {
            int at = _evaluatedAt[instruction.Id];
            if (instruction is CallInst { Callee: var callee })
            {
                NoteRead(callee);
            }

            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                NoteRead(OperandOf(instruction, i));
            }

            if (instruction is BranchInst { IsOfLanding: true })
            {
                // Where an exception came out of the call before it, nothing after that call has run
                calling.Add(at);
                callingWithin.Add(at);
            }

            if (instruction is CallInst call && (IsRealCall(call) || (EffectsOf(call) & Effects.Writes) != 0))
            {
                calling.Add(at);
                if (_inlined[instruction.Id])
                {
                    callingWithin.Add(at);
                }
            }

            void NoteRead(Value value)
            {
                if (MaskOf(value) is not 0 and var read)
                {
                    ulong before = reads.GetValueOrDefault(at);
                    reads[at] = before | read;
                    repeated[at] = repeated.GetValueOrDefault(at) | (before & read);
                }
            }
        }

        // The edges in the function's own method: what the phis read and write. A phi in the place of its value is left as it is
        var dominators = new Dominators(_function);
        int[] own = [.. dominators.Order.Where(block => !IsSplit || _plan!.PartOf[block] == 0)];
        var isOwn = own.ToHashSet();
        var edges = new List<(int From, int To, ulong Reads, ulong Writes)>();
        foreach (int from in dominators.Order)
        {
            foreach (int to in dominators.Successors[from].Where(isOwn.Contains))
            {
                ulong read = 0, written = isOwn.Contains(from) ? 0 : ulong.MaxValue;
                foreach (var phi in _function.Blocks[to].Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>())
                {
                    ulong target = MaskOf(phi), source = MaskOf(phi.Operands[Array.IndexOf(phi.IncomingBlocks, _function.Blocks[from])]);
                    if (target == 0 || target != source)
                    {
                        read |= source;
                        written |= target;
                    }
                }

                edges.Add((from, to, read, written));
            }
        }

        // Which are read again before the next call, by the instruction after which that is so
        var outOf = edges.ToLookup(static edge => edge.From);
        var neededInto = new ulong[_function.Blocks.Count];
        var neededAfter = new Dictionary<int, ulong>();
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = own.Length - 1; i >= 0; i--)
            {
                ulong needed = 0;
                foreach (var (_, to, read, written) in outOf[own[i]])
                {
                    needed |= (neededInto[to] & ~written) | read;
                }

                foreach (var instruction in Enumerable.Reverse(EmittedIn(own[i])))
                {
                    int at = _evaluatedAt[instruction.Id];
                    ulong computed = MaskOf(instruction);
                    neededAfter[at] = needed = calling.Contains(at) ? needed & computed : needed;
                    needed = (needed & ~computed) | reads.GetValueOrDefault(at);
                }

                changed |= neededInto[own[i]] != needed;
                neededInto[own[i]] = needed;
            }
        }

        // Which are there, whichever way led to a block. (The result of a call is there after it)
        var into = edges.ToLookup(static edge => edge.To);
        var heldOutOf = new ulong[_function.Blocks.Count];
        Array.Fill(heldOutOf, ulong.MaxValue);
        _restsInto = new ulong[_function.Blocks.Count];
        ulong used = 0;
        for (bool changed = true, isLast = false; !isLast;)
        {
            isLast = !changed;
            changed = false;
            foreach (int block in own)
            {
                ulong held = block == 0 ? FrameAsRest : ulong.MaxValue;
                foreach (var (from, _, _, written) in into[block])
                {
                    held &= heldOutOf[from] & ~written;
                }

                _restsInto[block] = held;
                foreach (var instruction in EmittedIn(block))
                {
                    int at = _evaluatedAt[instruction.Id];
                    bool calls = calling.Contains(at);
                    ulong computed = MaskOf(instruction), again = calls ? 0 : reads.GetValueOrDefault(at) & neededAfter[at] & ~computed;
                    ulong fetched = callingWithin.Contains(at) ? 0 : (again | repeated.GetValueOrDefault(at)) & ~held;
                    held = calls ? 0 : held | fetched;
                    held = (neededAfter[at] & computed) != 0 ? held | computed : held & ~computed;
                    if (isLast)
                    {
                        used |= fetched | (neededAfter[at] & computed);
                        if (calls)
                        {
                            _restsLost.Add(instruction);
                        }

                        if (fetched != 0)
                        {
                            _restsFetched[instruction] = fetched;
                        }

                        if ((neededAfter[at] & computed) != 0)
                        {
                            _restsKept[instruction] = BitOperations.TrailingZeroCount(computed);
                        }
                    }
                }

                changed |= heldOutOf[block] != held;
                heldOutOf[block] = held;
            }
        }

        for (int bit = 0; bit < bits.Count; bit++)
        {
            _restLocals[bit] = (used >> bit & 1) != 0 ? NewScratch(_locals[_restPlaces[bit]]) : -1;
        }

        foreach (var (instruction, bit) in _restsKept)
        {
            _restsKept[instruction] = _restLocals[bit];
        }

        IEnumerable<Instruction> EmittedIn(int block) =>
            _function.Blocks[block].Instructions.Where(instruction => instruction is not PhiInst && !_inlined[instruction.Id] && !IsDead(instruction));
    }

    private void BeginRests(BasicBlock block) => _restsHeld = _part == 0 && _restsInto.Length > 0 ? _restsInto[block.Index] : 0;

    /// <summary>Before an instruction: puts those values at rest into their common locals that it reads and something after it.</summary>
    private void EmitFetchedRests(Instruction instruction)
    {
        if (!_restsFetched.TryGetValue(instruction, out ulong fetched))
        {
            return;
        }

        _restsHeld |= fetched;
        if ((fetched & FrameAsRest) != 0)
        {
            _isFrameAtRest = true;
            _il.LoadLocal(_frameAtRest);
            _il.StoreLocal(FrameLocal);
            fetched &= ~FrameAsRest;
        }

        for (; fetched != 0; fetched &= fetched - 1)
        {
            int bit = BitOperations.TrailingZeroCount(fetched);
            _il.LoadLocal(_restPlaces[bit]);
            _il.StoreLocal(_restLocals[bit]);
        }
    }

    /// <summary>After an instruction: what a call leaves of them, and the value that it has computed itself.</summary>
    private void EndRests(Instruction instruction)
    {
        if (_restsLost.Contains(instruction))
        {
            _restsHeld = 0;
        }

        if (!_restOf.TryGetValue(instruction, out int bit))
        {
            return;
        }

        _restsHeld &= ~(1UL << bit);
        if (_restsKept.TryGetValue(instruction, out int local))
        {
            if (_lastRestKept != instruction)
            {
                // What computed it wrote its place alone (a choice, for one)
                _il.LoadLocal(_restPlaces[bit]);
                _il.StoreLocal(local);
            }

            _restsHeld |= 1UL << bit;
        }
    }

    /// <summary>The local that a value is read from where the code is that is being emitted.</summary>
    private int LocalToRead(Instruction value) => _restsHeld != 0 && _restOf.TryGetValue(value, out int bit) && (_restsHeld >> bit & 1) != 0 ? _restLocals[bit] : SlotsOf(value)[0];
}
