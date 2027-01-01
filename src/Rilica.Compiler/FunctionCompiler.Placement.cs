using System.Runtime.InteropServices;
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
    internal enum Effects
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

    /// <summary>
    /// How many values deep one is computed within others. Each is about 1 KB more on the compiler's own stack, which ten
    /// thousand numbers added one after the other used up. The programs of the benchmark have fifty at most (bzip2).
    /// </summary>
    private const int MaxDepth = 100;

    private void PlaceOnStack()
    {
        int count = _uses.Length;
        _inlined = new bool[count];
        _position = new int[count];
        _evaluatedAt = new int[count];
        var excludedReads = new int[count];
        var excludedWrites = new int[count];

        // The values that are placed where nothing computes them
        var leftOut = new bool[count];

        // How many others each value is computed within
        var depth = new int[count];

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
                    if (OperandOf(user, operand) is not Instruction value || _uses[value.Id] != 1)
                    {
                        continue;
                    }

                    // What only computes a value goes with what would have used it. A call does not, nor a volatile load:
                    // it stays where it is, with what it is computed from, and nothing uses it
                    bool isLeftOut = leftOut[user.Id] || LeavesOut(user, operand);
                    if (isLeftOut && (EffectsOf(value) & Effects.Writes) != 0)
                    {
                        _uses[value.Id] = 0;
                        continue;
                    }

                    if (value.Parent != block || depth[user.Id] == MaxDepth || !CanStayOnStack(value) || !EmitsOperandOnce(user, operand))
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
                    if (!movable || IsPlacedByLoad(value, block, start, root, writes, aboveWrites))
                    {
                        continue;
                    }

                    leftOut[value.Id] = isLeftOut;
                    depth[value.Id] = depth[user.Id] + 1;
                    _inlined[value.Id] = true;
                    _evaluatedAt[value.Id] = start + root;
                    excludedReads[value.Id] = aboveReads;
                    excludedWrites[value.Id] = aboveWrites;
                }
            }
        }
    }

    /// <summary>
    /// Whether an element that is loaded into a vector could be loaded where it is put there, but not where the vector would
    /// be computed instead, since something is stored in between. The two are one instruction together.
    /// </summary>
    private bool IsPlacedByLoad(Instruction insert, BasicBlock block, int start, int root, int[] writes, int aboveWrites)
    {
        if (insert is not { Op: Opcode.InsertElement, Operands: [_, LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } load, ConstantInt] } ||
            load.Parent != block || _uses[load.Id] != 1 || WholeBytesOf((VectorType)insert.Type) == 0)
        {
            return false;
        }

        int from = writes[_position[load.Id] - start + 1];
        return writes[_position[insert.Id] - start] == from && writes[root] - aboveWrites != from;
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

            // A call through a pointer branches on what it finds in the table: it is kept apart from an expression, as is what
            // Arm64 has an instruction for
            CallInst call => (call.Callee is Function or InlineAsm) && !IsTailCall(call) && !IsChosenByJump(call) && !IsOnArm(call),
            _ => !IsChosenByJump(instruction),
        };
    }

    /// <summary>
    /// Whether an instruction gives one of two values with a jump over the assignment of the second. It is not computed in
    /// place: what is on the stack at a jump the JIT puts into a local of its own before it, and takes from there after it.
    /// </summary>
    private static bool IsChosenByJump(Instruction instruction) => instruction switch
    {
        { Op: Opcode.Select, Type: not (VectorType or StructType) } => CilTypes.Of(instruction.Type) != CilType.I128 && instruction.Type is not IntType { Bits: 1 },
        CallInst { IntrinsicName: { } name, Type: IntType { Bits: > 16 } } =>
            BaseName(name) is "umin" or "umax" or "smin" or "smax" && CilTypes.Of(instruction.Type) != CilType.I128,
        _ => false,
    };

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
                or Opcode.FPTrunc or Opcode.FPExt or Opcode.InsertElement or Opcode.ExtractElement
                or Opcode.Br or Opcode.Switch or Opcode.IndirectBr or Opcode.Ret:
                return true;

            case Opcode.Freeze:
                return user.Type is not StructType;

            // (one that is put together of parts may take the same operand for several)
            case Opcode.ShuffleVector:
                return TakesOnce((ShuffleVectorInst)user, operand);

            case Opcode.Call:
            {
                var call = (CallInst)user;
                switch (call.Callee)
                {
                    case InlineAsm asm:
                        return InlineAssembly.Parse(asm) switch
                        {
                            { Kind: InlineAssemblyKind.Nothing } => false,

                            // (an input that no output is tied to is not taken at all, and may be a call)
                            { Kind: InlineAssemblyKind.Identity } hidden => operand == hidden.Results[0].Source,
                            { Kind: InlineAssemblyKind.StoreIdentity } hidden =>
                                hidden is { Stores: [var stored], Results: [] } && (operand == stored.Address || operand == stored.Source),
                            _ => true,
                        };

                    case Function { IsRegisterAccessor: true } or Function { IsMethodAddress: true } or Function { IsMemoryFunction: true } or Function { IsForMachineCode: true }:
                        return true;

                    // (the code takes the operands of the instruction or what the other steps give, and only that is computed for it alone)
                    case Function when IsOnArm(call):
                        return operand == call.Operands.Length - 1;

                    case Function { IsIntrinsic: true } intrinsic:
                        return BaseName(intrinsic.Name!) is "memcpy" or "memmove" or "memset" or "prefetch" or "bswap" or "ctlz" or "cttz" or "ctpop"
                            or "umin" or "umax" or "smin" or "smax" or "abs" or "fshl" or "fshr" or "ptrmask" or "expect" or "va_start"
                            or LowestBits.Name or LowestBits.OfTable or FunctionLowering.OneTable or IntegersOfTwoWords.UnsignedProduct or IntegersOfTwoWords.SignedProduct
                            or IntegersOfTwoWords.Joined or IntegersOfTwoWords.Apart
                            || (call.Type is VectorType && BaseName(intrinsic.Name!) is "sadd.sat" or "ssub.sat" or "uadd.sat" or "usub.sat")
                            || IsChecksum(intrinsic.Name!) || VectorIdioms.IsIdiom(BaseName(intrinsic.Name!));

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

    /// <summary>
    /// True for an operand that the code of an instruction does not compute: any, where there is no code of the instruction
    /// (<see cref="IsDead"/>), and one that makes no difference to what the instruction does.
    /// </summary>
    private bool LeavesOut(Instruction user, int operand) => IsDead(user) || user switch
    {
        BranchInst { IsConditional: true } branch => !BranchesOnCondition(branch),
        GetElementPtrInst gep => IsIndexOfNoSize(gep, operand),
        ICmpInst compare => HoldsForNoElement(compare),
        CallInst { IntrinsicName: { } name } => operand > 0 && BaseName(name) == "expect",
        _ => false,
    };

    /// <summary>Whether the elements that an index of a getelementptr counts have no size (an empty struct of C): each is where the first is.</summary>
    private static bool IsIndexOfNoSize(GetElementPtrInst gep, int operand)
    {
        if (operand == 0)
        {
            return false;
        }

        var type = gep.SourceElementType;
        for (int i = 2; i <= operand; i++)
        {
            type = type switch
            {
                StructType structure => structure.Elements[FieldOf(gep.Operands[i])],
                ArrayType array => array.Element,
                VectorType vector => vector.Element,
                _ => throw new CompileException($"getelementptr steps into {type}, which has no elements"),
            };
        }

        return type.Size == 0;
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
                        return InlineAssembly.Parse(asm) switch
                        {
                            { Kind: InlineAssemblyKind.Identity } identity when !IsCompilerBarrier(identity) => Effects.None,
                            { Kind: InlineAssemblyKind.MultiplyAndAdd } => Effects.None,
                            { Kind: InlineAssemblyKind.Checksum, IsBarrier: false } => Effects.None,
                            { Kind: InlineAssemblyKind.GlobalGet } => Effects.Reads,

                            // A barrier may be nothing in the code, and is there so that nothing moves across it
                            _ => Effects.Reads | Effects.Writes,
                        };

                    case Function { IsRegisterAccessor: true } accessor:
                        return accessor.Name!.StartsWith(ModuleCompiler.GlobalGetPrefix, StringComparison.Ordinal) ? Effects.Reads : Effects.Writes;

                    case Function { IsMethodAddress: true }
                        or Function { Name: MachineCodeFunctions.EnterStack or MachineCodeFunctions.Shape or MachineCodeFunctions.List or MachineCodeFunctions.HasAes or MachineCodeFunctions.HasSha2 }:
                        return Effects.None;

                    case Function { Name: "rilica.string.copy" }:
                        return Effects.Reads | Effects.Writes;

                    case Function { IsMemoryFunction: true } or Function { Name: MachineCodeFunctions.Stack }:
                        return Effects.Reads;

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

    /// <summary>Whether an intrinsic neither reads nor writes what others do.</summary>
    internal static bool IsPureIntrinsic(string name) => IntrinsicEffects(name) == Effects.None;

    internal static Effects IntrinsicEffects(string name)
    {
        if (IsIgnoredIntrinsic(name))
        {
            return Effects.None;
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
                or "wasm.memory.size" or "threadlocal.address" or "prefetch" => Effects.None,
            ChecksumLoops.Turns or CutProducts.Product or CutProducts.Factor or LowestBits.Name or LowestBits.OfTable => Effects.None,
            ChecksumLoops.Words or VectorIdioms.LoadPoints => Effects.Reads,
            VectorIdioms.StorePoints or VectorIdioms.StorePoint => Effects.Writes,
            FunctionLowering.OneTable or IntegersOfTwoWords.UnsignedProduct or IntegersOfTwoWords.SignedProduct or IntegersOfTwoWords.Joined or IntegersOfTwoWords.Apart => Effects.None,
            JumpTargets.Label or JumpTargets.Value => Effects.None,
            _ when IsChecksum(name) || VectorIdioms.IsIdiom(BaseName(name)) => Effects.None,
            var reduction when reduction.StartsWith("vector.reduce.", StringComparison.Ordinal) => Effects.None,
            "stacksave" => Effects.Reads,
            _ => Effects.Reads | Effects.Writes,
        };
    }

    /// <summary>True for an instruction that nothing uses and that changes nothing: it is not emitted.</summary>
    /// <remarks>
    /// An atomic load is not one, though what it reads is not needed: what is read after it is as new as what it read, which
    /// a program may count on where it read the same word before without an order.
    /// </remarks>
    private bool IsDead(Instruction instruction) =>
        !IsUsed(instruction) && !instruction.Type.IsVoid && instruction is not (CallInst or AtomicRMWInst or AtomicCmpXchgInst or PhiInst or AllocaInst) &&
        (EffectsOf(instruction) & Effects.Writes) == 0;

    // ---- Locals shared by lifetime ----

    /// <summary>How many locals fewer the method would have if values whose lifetimes do not overlap shared them; 0 where they do.</summary>
    /// <remarks>
    /// To the JIT a local that is written at one place is another thing than one that is written at several. The first it stores
    /// to the stack once, where it is written, if it has no register for it all the time. The second it stores each time that it
    /// takes the register away, also in a loop that only reads it (<c>lvSingleDefRegCandidate</c>, <c>lsra.cpp</c>). And it is
    /// one thing with one weight to it, whichever of the values the local holds.
    /// </remarks>
    public int LocalsNotShared { get; private set; }

    /// <summary>
    /// Gives every value that is held in a local its local. A phi and the values it takes are one local where they
    /// can be (<see cref="UnitePhis"/>). The lifetime of what a local holds is then taken as one stretch of the
    /// function's code, from where it is first written to where it is last read or carried out of a block: two
    /// whose stretches do not overlap share a local, unless each is to have its own (<see cref="LocalsNotShared"/>).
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
        var written = new int[values];
        for (int v = 0; v < values; v++)
        {
            var instruction = tracked[v];
            start[v] = end[v] = written[v] = ReadAt(_evaluatedAt[instruction.Id]) + (WritesResultEarly(instruction) ? -1 : 1);
        }

        // The last tick at which a block reads a value, by the value and the block
        var lastRead = new Dictionary<long, int>();
        void Read(int value, int block, int at)
        {
            long key = ((long)value * blocks) + block;
            if (!lastRead.TryGetValue(key, out int last) || last < at)
            {
                lastRead[key] = at;
            }
        }

        // Which blocks read a value of another
        var readIn = new List<int>?[values];
        var blockStart = new int[blocks];
        var blockEnd = new int[blocks];
        var successors = new int[blocks][];
        for (int b = 0; b < blocks; b++)
        {
            var block = _function.Blocks[b];
            // A block begins before its first instruction reads anything, and ends after its last one has: what is
            // carried out of a block is live while the phis of a successor are written on the edge
            blockStart[b] = ReadAt(_position[block.Instructions[0].Id]) - 1;
            blockEnd[b] = ReadAt(_position[block.Terminator.Id]) + 1;
            successors[b] = [.. Successors(block.Terminator).Select(static s => s.Index).Distinct()];
        }

        void Use(Value operand, int block, int at)
        {
            if (operand is Instruction source && number[source.Id] is >= 0 and var v)
            {
                end[v] = Math.Max(end[v], at);
                start[v] = Math.Min(start[v], at);
                Read(v, block, at);
                if (source.Parent.Index != block)
                {
                    (readIn[v] ??= []).Add(block);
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
                            Read(v, predecessor, at);

                            // Read at the end of the predecessor: a value of another block is carried there
                            if (source.Parent.Index != predecessor)
                            {
                                (readIn[v] ??= []).Add(predecessor);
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

        // What is read in a block or carried through it is carried into it
        var live = new Liveness(successors, [.. tracked.Select(static instruction => instruction.Parent.Index)], readIn);
        for (int v = 0; v < values; v++)
        {
            if (live.Range[v] is { Last: >= 0 } range)
            {
                start[v] = Math.Min(start[v], blockStart[range.First]);
                end[v] = Math.Max(end[v], blockStart[range.Last]);
            }

            // (a block that nothing leads to may read what none hands on)
            if (live.Ends[v] is { Last: >= 0 } ends)
            {
                start[v] = Math.Min(start[v], blockEnd[ends.First]);
                end[v] = Math.Max(end[v], blockEnd[ends.Last]);
            }
        }

        // A phi is in its block from the block's start. What is held in one local has the stretch of all of it
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is not PhiInst)
                {
                    break;
                }

                if (number[instruction.Id] is >= 0 and var p)
                {
                    written[p] = blockStart[block.Index];
                }
            }
        }

        if (HasJumps)
        {
            KeepForJumps(live.Into(0), start, end);
        }

        // (The values of an interpreter's loop have locals of their own)
        int[] united = UnitePhis(tracked, number, written, lastRead, live);
        var (changing, atRest) = FindValuesOfInterpreters(tracked, united, live);
        for (int v = 0; v < values; v++)
        {
            start[united[v]] = Math.Min(start[united[v]], start[v]);
            end[united[v]] = Math.Max(end[united[v]], end[v]);
        }

        // One pass over them by where their stretches begin; a local is free again after its value's last use
        // (Those of an interpreter's loop have the first ones, which lie near in the frame)
        int[] ofInterpreters = [.. changing];
        foreach (int v in FindValuesAcrossSeldomCalls(tracked, number, united, written, lastRead, live).Where(v => !atRest.Contains(v)))
        {
            if (changing.Count < MostSetAside)
            {
                changing.Add(v);
            }
        }

        // Of an interpreter's, the places that are written and read around calls come first, then what is at rest, by how often it is read: the
        // JIT needs an instruction more on Arm64 for a place that is more than 256 bytes from the frame's end, and longer ones on x64
        int[] reads = _fromInterpreters.Count > 0 ? CountReads(values, number, united) : [];
        var placeOf = new Dictionary<int, int>();
        if (_fromInterpreters.Count > 0)
        {
            foreach (int v in ofInterpreters)
            {
                placeOf[v] = NewLocal(TypeOf(tracked[v]));
            }

            if (_module.UsesHostAddresses && !IsFrameLocalToMethod)
            {
                _scratchLocals.Add(_frameAtRest = NewLocal(_module.PointerType));
            }
        }

        var order = Enumerable.Range(0, values).Where(v => united[v] == v)
            .OrderByDescending(v => changing.Contains(v) || atRest.Contains(v)).ThenByDescending(v => atRest.Contains(v) ? reads[v] : 0)
            .ThenBy(v => start[v]).ThenBy(v => v).ToArray();
        var slotsOf = new int[values][];
        int others = _locals.Count;
        Assign(shares: true);
        if (!_sharesLocals)
        {
            int shared = _locals.Count;
            _locals.RemoveRange(others, shared - others);
            Assign(shares: false);
            LocalsNotShared = _locals.Count - shared;
        }

        void Assign(bool shares)
        {
            var active = new PriorityQueue<int, int>();
            var free = new Dictionary<CilType, Stack<int>>();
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
                    var type = tracked[v].Type is StructType ? CilTypes.Of(leaves[i]) : TypeOf(tracked[v]);
                    slots[i] = free.TryGetValue(type, out var stack) && stack.Count > 0 ? stack.Pop() : NewLocal(type);
                }

                slotsOf[v] = slots;
                if (shares && !changing.Contains(v) && !atRest.Contains(v))
                {
                    active.Enqueue(v, end[v]);
                }
            }
        }

        for (int v = 0; v < values; v++)
        {
            _slots[tracked[v]] = slotsOf[united[v]];
        }

        if (changing.Count > 0)
        {
            foreach (int v in changing)
            {
                // (it holds nothing from one of the function's methods to another)
                int local = slotsOf[v][0], place = placeOf.TryGetValue(v, out int first) ? first : NewLocal(_locals[local]);
                _scratchLocals.Add(_placeAside[local] = place);
                _placesInMemory.Add(place);
            }

            _placesInMemory.AddRange(atRest.Select(v => slotsOf[v][0]));
            if (_fromInterpreters.Count > 0)
            {
                PlanRests(tracked, united, atRest, slotsOf);
            }

            PlanAroundCalls(tracked, number, united, written, lastRead, live, [.. changing]);
        }

        if (IsSplit)
        {
            // What a local holds where a block begins is asked where the function's methods meet
            _liveValues = tracked;
            _liveNumber = number;
            _live = live;
            foreach (int v in order)
            {
                _sharedLocals.UnionWith(slotsOf[v]);
            }
        }
    }

    /// <summary>
    /// Finds the values that are held in one local because a phi takes one of them for the other: a phi and a value
    /// of it, where neither is needed while the other is written, and so on for what each is already held with.
    /// Returns, for each value, the value that stands for all it is held with.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The variables of the source come back so. A variable that is assigned on several ways is a phi where the ways
    /// meet, and each edge into that block copies the value of its way to the phi's local; a function that carries
    /// thirty variables through hundreds of blocks (a decoder that can stop and go on at every read of its input) is
    /// then copies for the most part, and too long for the JIT to optimize. With the phi and its values in one
    /// local, an edge copies only what is no value of the kind: a constant, an argument, or a value that is needed
    /// longer.
    /// </para>
    /// <para>
    /// Two values cannot be in one local where one is needed after the other is written. In a function in SSA form
    /// that is where one is live at the place the other is defined, and a phi is defined where its block begins: an
    /// edge writes it after the block's last instruction has read, on the way that leads to the phi's block alone.
    /// Whether a value is live at a place is told exactly here, by what the blocks carry in and out and by where a
    /// block reads it last, and not by the single stretch that the sharing of locals takes for a lifetime.
    /// </para>
    /// </remarks>
    private int[] UnitePhis(List<Instruction> tracked, int[] number, int[] written, Dictionary<long, int> lastRead, Liveness live)
    {
        int values = tracked.Count, blocks = _function.Blocks.Count;

        // What is united is a tree of values: which leads to the one at its root, which that one stands for, and all that are in it
        int[] above = [.. Enumerable.Range(0, values)], standsFor = [.. above];
        var members = new List<int>?[values];
        var places = new PlacesOfValues?[values];

        // Whether a value is needed after another is written
        bool IsLiveWhereWritten(int one, int other)
        {
            Instruction value = tracked[one], definition = tracked[other];
            int block = definition.Parent.Index;
            if (definition is PhiInst)
            {
                // The phis of a block are written together
                return live.IsInto(block, one) || (value is PhiInst && value.Parent.Index == block);
            }

            bool isThere = live.IsInto(block, one) ||
                (value.Parent.Index == block && (value is PhiInst || written[one] <= written[other]));
            return isThere &&
                (live.IsOutOf(block, one) || (lastRead.TryGetValue(((long)one * blocks) + block, out int last) && last > written[other]));
        }

        int RootOf(int v)
        {
            while (above[v] != v)
            {
                v = above[v] = above[above[v]];
            }

            return v;
        }

        PlacesOfValues PlacesOf(int root)
        {
            if (places[root] is not { } known)
            {
                places[root] = known = new PlacesOfValues();
                foreach (int v in members[root]!)
                {
                    known.Add(tracked[v].Parent.Index, v);
                    foreach (int block in live.BlocksOf(v))
                    {
                        known.Add(block, v);
                    }
                }
            }

            return known;
        }

        bool AreApart(int x, int y) => IsLiveWhereWritten(x, y) || IsLiveWhereWritten(y, x);

        void Unite(int a, int b)
        {
            a = RootOf(a);
            b = RootOf(b);
            if (a == b)
            {
                return;
            }

            var (first, second) = (members[a] ??= [a], members[b] ??= [b]);
            if (first.Count * (long)second.Count <= FewPairs)
            {
                if (first.Exists(x => second.Exists(y => AreApart(x, y))))
                {
                    return;
                }
            }
            else if (PlacesOf(a).Count >= PlacesOf(b).Count ? PlacesOf(a).HasApart(PlacesOf(b), AreApart) : PlacesOf(b).HasApart(PlacesOf(a), AreApart))
            {
                return;
            }

            // The fewer are added to the others: a variable of thousands of phis is not gone through for each
            var (more, fewer) = first.Count >= second.Count ? (a, b) : (b, a);
            if (places[a] is not null || places[b] is not null)
            {
                var (large, small) = PlacesOf(a).Count >= PlacesOf(b).Count ? (PlacesOf(a), PlacesOf(b)) : (PlacesOf(b), PlacesOf(a));
                large.Add(small);
                (places[more], places[fewer]) = (large, null);
            }

            members[more]!.AddRange(members[fewer]!);
            members[fewer] = null;
            above[fewer] = more;
            standsFor[more] = standsFor[a];
        }

        // The edges that go back first: what a loop carries around is what it would copy every time
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var block in _function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction is not PhiInst phi)
                    {
                        break;
                    }

                    if (number[phi.Id] is not (>= 0 and var p))
                    {
                        continue;
                    }

                    for (int i = 0; i < phi.Operands.Length; i++)
                    {
                        bool goesBack = phi.IncomingBlocks[i].Index >= block.Index;
                        if (goesBack == (pass == 0) && phi.Operands[i] is Instruction source && number[source.Id] is >= 0 and var s &&
                            HaveTheSameLocals(phi.Type, source.Type) && TypeOf(phi) == TypeOf(source) && !(HasJumps && (live.IsInto(0, p) || live.IsInto(0, s))))
                        {
                            Unite(p, s);
                        }
                    }
                }
            }
        }

        return [.. above.Select((_, v) => standsFor[RootOf(v)])];
    }

    /// <summary>How many pairs of values are asked one by one whether one local can hold both.</summary>
    private const int FewPairs = 64;

    /// <summary>
    /// In which blocks the values are that one local holds: those that the block is entered with, and those that it defines. One that is
    /// needed where another is written is in the other's block, so of two locals with many values only those of the same block are asked.
    /// </summary>
    private sealed class PlacesOfValues
    {
        // The last value of each block, and for each value the one before it in the same block
        private readonly Dictionary<int, int> _last = [];
        private readonly List<(int Value, int Before)> _values = [];

        public int Count => _values.Count;

        public void Add(int block, int value)
        {
            ref int last = ref CollectionsMarshal.GetValueRefOrAddDefault(_last, block, out bool exists);
            _values.Add((value, exists ? last : -1));
            last = _values.Count - 1;
        }

        public void Add(PlacesOfValues others)
        {
            foreach (var (block, last) in others._last)
            {
                for (int i = last; i >= 0; i = others._values[i].Before)
                {
                    Add(block, others._values[i].Value);
                }
            }
        }

        /// <summary>Whether one of the values of another local cannot be with one of these.</summary>
        public bool HasApart(PlacesOfValues others, Func<int, int, bool> areApart)
        {
            foreach (var (block, last) in others._last)
            {
                for (int i = _last.GetValueOrDefault(block, -1); i >= 0; i = _values[i].Before)
                {
                    for (int j = last; j >= 0; j = others._values[j].Before)
                    {
                        if (areApart(_values[i].Value, others._values[j].Value))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }
    }

    private static bool HaveTheSameLocals(IRType a, IRType b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        var first = CilTypes.Leaves(a);
        var second = CilTypes.Leaves(b);
        if (first.Length != second.Length)
        {
            return false;
        }

        for (int i = 0; i < first.Length; i++)
        {
            if (CilTypes.Of(first[i]) != CilTypes.Of(second[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True for an instruction whose code stores its result, or the first part of it, and reads operands after that:
    /// its result must not be in the local of one of its operands.
    /// </summary>
    private static bool WritesResultEarly(Instruction instruction) =>
        instruction is AtomicRMWInst or AtomicCmpXchgInst || instruction.Type is StructType;

    private bool NeedsLocal(Instruction instruction)
    {
        if (instruction.Type.IsVoid || !IsUsed(instruction) || _inlined[instruction.Id] || (instruction is CallInst call && IsTailCall(call)))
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
}
