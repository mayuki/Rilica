using System.Collections;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Where the values of a function are held. The IR has a value for every instruction; a method should have few
/// locals, since the JIT tracks a limited number of them and optimizes the rest poorly.
/// </summary>
/// <remarks>
/// <para>
/// Two things keep the number down, as LLVM's WebAssembly back end does for a function of WebAssembly. A value that
/// is used once, by an instruction of its own block, is computed where it is used and stays on the evaluation
/// stack, unless something between the two could change what it computes. And values whose lifetimes do not
/// overlap share a local.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    [Flags]
    private enum Effects
    {
        None = 0,

        /// <summary>Reads memory or a register global: must not move across a write.</summary>
        Reads = 1,

        /// <summary>Writes memory or a register global, or calls code that may: must not move across a read or a write.</summary>
        Writes = 2,
    }

    // By the number of an instruction
    private bool[] _inlined = [];
    private int[] _position = [];
    private int[] _evaluatedAt = [];

    private bool IsInlined(Value value) => value is Instruction instruction && _inlined[instruction.Id];

    // ---- Values that stay on the stack ----

    private void PlaceOnStack()
    {
        int count = _uses.Length;
        _inlined = new bool[count];
        _position = new int[count];
        _evaluatedAt = new int[count];
        var excludedReads = new int[count];
        var excludedWrites = new int[count];

        int position = 0;
        foreach (var block in _function.Blocks)
        {
            var instructions = block.Instructions;
            int n = instructions.Count;
            int start = position;

            // How many instructions before each read and write: what lies between two of them is a difference
            var reads = new int[n + 1];
            var writes = new int[n + 1];
            for (int k = 0; k < n; k++)
            {
                var effects = EffectsOf(instructions[k]);
                reads[k + 1] = reads[k] + ((effects & Effects.Reads) != 0 ? 1 : 0);
                writes[k + 1] = writes[k] + ((effects & Effects.Writes) != 0 ? 1 : 0);
                _position[instructions[k].Id] = position++;
            }

            // From the block's end, so that an instruction's own place is known before its operands are looked at
            for (int k = n - 1; k >= 0; k--)
            {
                var user = instructions[k];
                if (!_inlined[user.Id])
                {
                    _evaluatedAt[user.Id] = start + k;
                }

                if (user is PhiInst)
                {
                    continue;
                }

                int root = _evaluatedAt[user.Id] - start;
                var userEffects = _inlined[user.Id] ? EffectsOf(user) : Effects.None;
                int aboveReads = excludedReads[user.Id] + ((userEffects & Effects.Reads) != 0 ? 1 : 0);
                int aboveWrites = excludedWrites[user.Id] + ((userEffects & Effects.Writes) != 0 ? 1 : 0);

                for (int operand = 0; operand < user.Operands.Length; operand++)
                {
                    if (OperandOf(user, operand) is not Instruction value || value.Parent != block || _uses[value.Id] != 1 ||
                        !CanStayOnStack(value) || !EmitsOperandOnce(user, operand))
                    {
                        continue;
                    }

                    // What is evaluated between the value's own place and where it would be evaluated instead,
                    // apart from the instructions it is an operand of, which follow it either way
                    int at = _position[value.Id] - start;
                    int betweenReads = reads[root] - reads[at + 1] - aboveReads;
                    int betweenWrites = writes[root] - writes[at + 1] - aboveWrites;
                    var effects = EffectsOf(value);
                    bool movable = effects == Effects.None
                        || (effects == Effects.Reads && betweenWrites == 0)
                        || (betweenReads == 0 && betweenWrites == 0);
                    if (!movable)
                    {
                        continue;
                    }

                    _inlined[value.Id] = true;
                    _evaluatedAt[value.Id] = start + root;
                    excludedReads[value.Id] = aboveReads;
                    excludedWrites[value.Id] = aboveWrites;
                }
            }
        }
    }

    /// <summary>True for an instruction that leaves one value on the stack when it is emitted.</summary>
    private bool CanStayOnStack(Instruction instruction)
    {
        if (instruction.Type.IsVoid || instruction.Type is StructType)
        {
            return false;
        }

        return instruction switch
        {
            PhiInst or AllocaInst or AtomicRMWInst or AtomicCmpXchgInst => false,

            // A call through a pointer branches on what it finds in the table: it is kept apart from an expression
            CallInst call => call.Callee is Function or InlineAsm,
            _ => true,
        };
    }

    /// <summary>
    /// True when the code of an instruction evaluates an operand exactly once, and nothing of the instruction's own
    /// effect happens before it does. Only then can the operand be computed in place.
    /// </summary>
    private bool EmitsOperandOnce(Instruction user, int operand)
    {
        switch (user.Op)
        {
            case Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.UDiv or Opcode.SDiv or Opcode.URem or Opcode.SRem
                or Opcode.And or Opcode.Or or Opcode.Xor or Opcode.Shl or Opcode.LShr or Opcode.AShr
                or Opcode.FAdd or Opcode.FSub or Opcode.FMul or Opcode.FDiv or Opcode.FRem or Opcode.FNeg
                or Opcode.ICmp or Opcode.Select or Opcode.GetElementPtr or Opcode.Load or Opcode.Store
                or Opcode.Trunc or Opcode.ZExt or Opcode.SExt or Opcode.PtrToInt or Opcode.IntToPtr or Opcode.BitCast
                or Opcode.AddrSpaceCast or Opcode.FPToUI or Opcode.FPToSI or Opcode.UIToFP or Opcode.SIToFP
                or Opcode.FPTrunc or Opcode.FPExt
                or Opcode.Br or Opcode.Switch or Opcode.IndirectBr or Opcode.Ret:
                return true;

            case Opcode.Freeze:
                return user.Type is not StructType;

            case Opcode.Call:
            {
                var call = (CallInst)user;
                switch (call.Callee)
                {
                    case InlineAsm asm:
                        return InlineAssembly.Parse(asm).Kind != InlineAssemblyKind.Nothing;

                    case Function { IsRegisterAccessor: true }:
                        return true;

                    case Function { IsIntrinsic: true } intrinsic:
                        return BaseName(intrinsic.Name!) is "memcpy" or "memmove" or "memset" or "bswap" or "ctlz" or "cttz" or "ctpop"
                            or "umin" or "umax" or "smin" or "smax" or "abs" or "fshl" or "fshr" or "ptrmask" or "expect" or "va_start";

                    default:
                        // What a call passes in memory is stored into this frame argument by argument: an argument
                        // computed in place could be a call that stores its own there
                        return OutgoingSize(call) == 0;
                }
            }

            default:
                return false;
        }
    }

    private Effects EffectsOf(Instruction instruction)
    {
        switch (instruction)
        {
            case LoadInst load:
                // A volatile load is an event of its own: it keeps its place among everything that touches memory
                return load.IsVolatile || load.Ordering != AtomicOrdering.NotAtomic ? Effects.Reads | Effects.Writes : Effects.Reads;

            case StoreInst:
                return Effects.Writes;

            case AtomicRMWInst or AtomicCmpXchgInst or FenceInst:
                return Effects.Reads | Effects.Writes;

            case AllocaInst alloca:
                return _frameOffsets.ContainsKey(alloca) ? Effects.None : Effects.Reads | Effects.Writes;

            case CallInst call:
                switch (call.Callee)
                {
                    case InlineAsm asm:
                        return InlineAssembly.Parse(asm).Kind switch
                        {
                            InlineAssemblyKind.Identity => Effects.None,
                            InlineAssemblyKind.GlobalGet => Effects.Reads,

                            // A barrier is nothing in the code, and is there so that nothing moves across it
                            _ => Effects.Reads | Effects.Writes,
                        };

                    case Function { IsRegisterAccessor: true } accessor:
                        return accessor.Name!.StartsWith(ModuleCompiler.GlobalGetPrefix, StringComparison.Ordinal) ? Effects.Reads : Effects.Writes;

                    // The size of a memory that can grow is read where the program reads it, not after a call
                    // that may have grown it
                    case Function { IsIntrinsic: true } intrinsic when _module.MemoryObjectField is not null && BaseName(intrinsic.Name!) == "wasm.memory.size":
                        return Effects.Reads;

                    case Function { IsIntrinsic: true } intrinsic:
                        return IntrinsicEffects(intrinsic.Name!);

                    default:
                        return Effects.Reads | Effects.Writes;
                }

            default:
                return Effects.None;
        }
    }

    private static Effects IntrinsicEffects(string name)
    {
        foreach (string ignored in s_ignoredIntrinsics)
        {
            if (name.StartsWith(ignored, StringComparison.Ordinal))
            {
                return Effects.None;
            }
        }

        return BaseName(name) switch
        {
            "bswap" or "bitreverse" or "ctlz" or "cttz" or "ctpop" or "umin" or "umax" or "smin" or "smax" or "abs"
                or "fshl" or "fshr" or "ptrmask" or "expect" or "expect.with.probability" or "ssa.copy" or "is.constant"
                or "objectsize" or "uadd.sat" or "usub.sat" or "sadd.sat" or "ssub.sat" or "uadd.with.overflow"
                or "usub.with.overflow" or "umul.with.overflow" or "sadd.with.overflow" or "ssub.with.overflow"
                or "smul.with.overflow" or "fmuladd" or "fabs" or "sqrt" or "floor" or "ceil" or "trunc" or "rint"
                or "nearbyint" or "round" or "copysign" or "minnum" or "maxnum" or "frameaddress" or "returnaddress"
                or "roundeven" or "minimum" or "maximum" or "minimumnum" or "maximumnum" or "fma" or "canonicalize" or "powi"
                or "lrint" or "llrint" or "lround" or "llround" or "fptosi.sat" or "fptoui.sat" or "is.fpclass" or "scmp" or "ucmp"
                or "wasm.memory.size" or "threadlocal.address" => Effects.None,
            "stacksave" => Effects.Reads,
            _ => Effects.Reads | Effects.Writes,
        };
    }

    /// <summary>True for an instruction that nothing uses and that changes nothing: it is not emitted.</summary>
    private bool IsDead(Instruction instruction) =>
        !IsUsed(instruction) && !instruction.Type.IsVoid && instruction is not (CallInst or AtomicRMWInst or AtomicCmpXchgInst or PhiInst or AllocaInst) &&
        instruction is not LoadInst { IsVolatile: true };

    // ---- Locals shared by lifetime ----

    /// <summary>
    /// Gives every value that is held in a local its local. The lifetime of a value is taken as one stretch of the
    /// function's code, from where it is first written to where it is last read or carried out of a block: two values
    /// whose stretches do not overlap share a local.
    /// </summary>
    private void AssignLocals()
    {
        // The values that need locals, numbered
        var tracked = new List<Instruction>();
        var number = new int[_uses.Length];
        Array.Fill(number, -1);
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (NeedsLocal(instruction))
                {
                    number[instruction.Id] = tracked.Count;
                    tracked.Add(instruction);
                }
            }
        }

        if (tracked.Count == 0)
        {
            return;
        }

        // Time has two ticks for each instruction: at the even one it reads its operands, at the odd one after it
        // its result is written. A value last read by an instruction can so give its local to that instruction's
        // result. An instruction that writes its result before it has read all its operands writes it a tick early.
        static int ReadAt(int position) => 2 * position;
        int values = tracked.Count, blocks = _function.Blocks.Count;
        var start = new int[values];
        var end = new int[values];
        for (int v = 0; v < values; v++)
        {
            var instruction = tracked[v];
            start[v] = end[v] = ReadAt(_evaluatedAt[instruction.Id]) + (WritesResultEarly(instruction) ? -1 : 1);
        }

        // Where each block reads values of other blocks, and what each defines
        var blockStart = new int[blocks];
        var blockEnd = new int[blocks];
        var successors = new List<int>[blocks];
        var used = new BitArray[blocks];
        var defined = new BitArray[blocks];
        var liveIn = new BitArray[blocks];
        var liveOut = new BitArray[blocks];
        for (int b = 0; b < blocks; b++)
        {
            var block = _function.Blocks[b];
            // A block begins before its first instruction reads anything, and ends after its last one has: what is
            // carried out of a block is live while the phis of a successor are written on the edge
            blockStart[b] = ReadAt(_position[block.Instructions[0].Id]) - 1;
            blockEnd[b] = ReadAt(_position[block.Terminator.Id]) + 1;
            successors[b] = [.. Successors(block.Terminator).Select(static s => s.Index).Distinct()];
            used[b] = new BitArray(values);
            defined[b] = new BitArray(values);
            liveIn[b] = new BitArray(values);
            liveOut[b] = new BitArray(values);
        }

        void Use(Value operand, int block, int at)
        {
            if (operand is Instruction source && number[source.Id] is >= 0 and var v)
            {
                end[v] = Math.Max(end[v], at);
                start[v] = Math.Min(start[v], at);
                if (source.Parent.Index != block)
                {
                    used[block][v] = true;
                }
                else if (source is PhiInst)
                {
                    // Read in the block it belongs to: it is live from the block's start
                    start[v] = Math.Min(start[v], blockStart[block]);
                }
            }
        }

        foreach (var block in _function.Blocks)
        {
            int b = block.Index;
            foreach (var instruction in block.Instructions)
            {
                if (number[instruction.Id] >= 0)
                {
                    defined[b][number[instruction.Id]] = true;
                }

                if (instruction is PhiInst phi)
                {
                    // A phi is written at the end of each predecessor, where its value for that edge is read
                    for (int i = 0; i < phi.Operands.Length; i++)
                    {
                        // The edge's copies read at the terminator's tick and write after it (EmitPhiCopies orders
                        // them where one reads what another writes)
                        int predecessor = phi.IncomingBlocks[i].Index;
                        int at = blockEnd[predecessor] - 1;
                        if (number[phi.Id] is >= 0 and var p)
                        {
                            start[p] = Math.Min(start[p], Math.Min(at + 1, blockStart[b]));
                            end[p] = Math.Max(end[p], Math.Max(at + 1, blockStart[b]));
                        }

                        if (phi.Operands[i] is Instruction source && number[source.Id] is >= 0 and var v)
                        {
                            end[v] = Math.Max(end[v], at);
                            start[v] = Math.Min(start[v], at);

                            // Read at the end of the predecessor: a value of another block is carried there
                            if (source.Parent.Index != predecessor)
                            {
                                used[predecessor][v] = true;
                            }
                            else if (source is PhiInst)
                            {
                                start[v] = Math.Min(start[v], blockStart[predecessor]);
                            }
                        }
                    }

                    continue;
                }

                int evaluated = ReadAt(_evaluatedAt[instruction.Id]);
                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    Use(OperandOf(instruction, i), b, evaluated);
                }

                if (instruction is CallInst call)
                {
                    Use(call.Callee, b, evaluated);
                }
            }
        }

        // Liveness over the blocks: what is read in a block or carried through it is carried into it
        bool changed = true;
        var scratch = new BitArray(values);
        while (changed)
        {
            changed = false;
            for (int b = blocks - 1; b >= 0; b--)
            {
                var output = liveOut[b];
                foreach (int successor in successors[b])
                {
                    output.Or(liveIn[successor]);
                }

                // in = used ∪ (out − defined)
                scratch.SetAll(false);
                scratch.Or(output);
                scratch.And(Not(defined[b], values));
                scratch.Or(used[b]);
                if (!Same(scratch, liveIn[b]))
                {
                    liveIn[b].SetAll(false);
                    liveIn[b].Or(scratch);
                    changed = true;
                }
            }
        }

        for (int b = 0; b < blocks; b++)
        {
            for (int v = 0; v < values; v++)
            {
                if (liveIn[b][v])
                {
                    start[v] = Math.Min(start[v], blockStart[b]);
                    end[v] = Math.Max(end[v], blockStart[b]);
                }

                if (liveOut[b][v])
                {
                    start[v] = Math.Min(start[v], blockEnd[b]);
                    end[v] = Math.Max(end[v], blockEnd[b]);
                }
            }
        }

        // One pass over the values by where their stretches begin; a local is free again after its value's last use
        var order = Enumerable.Range(0, values).OrderBy(v => start[v]).ThenBy(v => v).ToArray();
        var active = new PriorityQueue<int, int>();
        var free = new Dictionary<CilType, Stack<int>>();
        var slotsOf = new int[values][];
        foreach (int v in order)
        {
            // A value whose last read is before this one is written gives its local up to it
            while (active.TryPeek(out int other, out int otherEnd) && otherEnd < start[v])
            {
                active.Dequeue();
                foreach (int slot in slotsOf[other])
                {
                    if (!free.TryGetValue(_locals[slot], out var stack))
                    {
                        free[_locals[slot]] = stack = new Stack<int>();
                    }

                    stack.Push(slot);
                }
            }

            var leaves = CilTypes.Leaves(tracked[v].Type);
            var slots = new int[leaves.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                var type = CilTypes.Of(leaves[i]);
                slots[i] = free.TryGetValue(type, out var stack) && stack.Count > 0 ? stack.Pop() : NewLocal(type);
            }

            slotsOf[v] = slots;
            _slots[tracked[v]] = slots;
            active.Enqueue(v, end[v]);
        }
    }

    /// <summary>
    /// True for an instruction whose code stores its result, or the first part of it, and reads operands after that:
    /// its result must not be in the local of one of its operands.
    /// </summary>
    private static bool WritesResultEarly(Instruction instruction) =>
        instruction is AtomicRMWInst or AtomicCmpXchgInst || instruction.Type is StructType;

    private bool NeedsLocal(Instruction instruction)
    {
        if (instruction.Type.IsVoid || !IsUsed(instruction) || _inlined[instruction.Id])
        {
            return false;
        }

        // A variable of the frame is an offset from the frame's address wherever it is used
        return instruction is not AllocaInst alloca || !_frameOffsets.ContainsKey(alloca);
    }

    private static IEnumerable<BasicBlock> Successors(Instruction terminator) => terminator switch
    {
        BranchInst branch => branch.IsConditional ? [branch.TrueTarget, branch.FalseTarget!] : [branch.TrueTarget],
        SwitchInst @switch => @switch.Cases.Select(static c => c.Target).Append(@switch.DefaultTarget),
        IndirectBrInst indirect => indirect.Destinations,
        _ => [],
    };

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
