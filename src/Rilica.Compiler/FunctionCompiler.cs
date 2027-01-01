using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>How the bits of a narrow integer above its width have to be when a value is used.</summary>
internal enum Extension
{
    /// <summary>They are not looked at.</summary>
    Any,

    /// <summary>They are zero.</summary>
    Zero,

    /// <summary>They are copies of the sign bit.</summary>
    Sign,
}

/// <summary>
/// Compiles one function of the IR to the code of a method.
/// </summary>
/// <remarks>
/// <para>
/// A value of the IR is held in a local of the method, or is an argument of it. An integer narrower than its CIL
/// type has no defined bits above its width: they are made zero or copies of the sign where an operation looks at
/// them (<see cref="Extension"/>), and not before.
/// </para>
/// <para>
/// A pointer is an offset into the program's memory. An access adds the memory's address to the pointer: after
/// masking it where pointers have 64 bits, and as it is where they have 32, so that no pointer of the program reaches
/// outside what the memory reserves. Where the program's pointers are the host's addresses
/// (<see cref="ModuleCompiler.UsesHostAddresses"/>), an access is of the pointer as it is, and it is a constant that
/// the memory's address, there the place of the program's data, is added to.
/// </para>
/// <para>
/// Variables whose address is taken (<c>alloca</c>) are in a frame on the program's own stack, which is in the
/// memory: the stack pointer less the frame's size when the function is entered. The frame also has the space for
/// what calls pass in memory: the arguments of variadic calls, and the copies of structures passed by value. Where
/// pointers are the host's addresses the program has no stack: the frame is on that of the thread.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    private readonly ModuleCompiler _module;
    private readonly LinkedProgram _program;
    private readonly Function _function;

    /// <summary>The function's type as it is compiled: with no aggregate in it (<see cref="FunctionLowering"/>).</summary>
    private readonly FunctionType _type;
    private ILBuilder _il = new();
    private readonly List<CilType> _locals = [];
    private readonly Dictionary<Instruction, int[]> _slots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AllocaInst, long> _frameOffsets = new(ReferenceEqualityComparer.Instance);
    private readonly int[] _uses;
    // By the block: where its code begins in that of its method, before the prologue is put in front
    private int[] _blockStarts = [];
    private ILLabel[] _labels = [];

    // Locals of the prologue; -1 until the function needs them
    private int _memoryLocal = -1, _maskLocal = -1, _frameLocal = -1, _frameAddressLocal = -1, _entryStackLocal = -1;
    private long _frameSize;
    private int _frameAlign;
    private bool _needsEntryStack;
    private bool _callsOut;

    private readonly bool _sharesLocals;

    /// <param name="plan">How the function is compiled as several methods; null: as one.</param>
    /// <param name="sharesLocals">Whether values whose lifetimes do not overlap share a local.</param>
    public FunctionCompiler(ModuleCompiler module, Function function, MethodPlan? plan = null, bool sharesLocals = true)
    {
        _plan = plan;
        _sharesLocals = sharesLocals;
        _module = module;
        _program = module.Program;
        _function = function;
        _type = module.Lowered(function.FunctionType);

        int count = NumberInstructions(function);
        _uses = new int[count];
        _marks = module.WritesLines ? [] : null;
        _addressBase = new Value?[count];
        _displacement = new long[count];
        _omittedConstant = new long[count];
        _accessed = new long[count];
        FindJumps();
        FindMachineStack();
    }

    /// <summary>
    /// Assigns dense IDs for one pass. Renumber after changing the set of instructions
    /// and before allocating the next pass's tables. Moving an instruction preserves its ID.
    /// </summary>
    internal static int NumberInstructions(Function function)
    {
        int count = 0;
        foreach (var block in function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                instruction.Id = count++;
            }
        }

        return count;
    }

    private int VarArgsParameter => _type.Params.Length;

    /// <summary>The number of the argument that is the state, where the state is an object.</summary>
    private int StateArgument => _type.Params.Length + (_type.IsVarArg ? 1 : 0);

    private readonly Dictionary<CilType, int> _stateTemporaries = [];

    /// <summary>Pushes a field of the program's state.</summary>
    private void EmitLoadState(FieldDef field, ILBuilder? il = null)
    {
        il ??= _il;
        if (_module.HasStateArgument)
        {
            il.LoadArgument(StateArgument);
            il.EmitToken(ILOpCode.Ldfld, field.Token, 1, 1);
        }
        else
        {
            il.EmitToken(ILOpCode.Ldsfld, field.Token, 0, 1);
        }
    }

    /// <summary>Stores the value on the stack into a field of the program's state.</summary>
    private void EmitStoreState(FieldDef field, CilType type, ILBuilder? il = null)
    {
        il ??= _il;
        if (!_module.HasStateArgument)
        {
            il.EmitToken(ILOpCode.Stsfld, field.Token, 1, 0);
            return;
        }

        // The object comes before the value on the stack, and the value is there already
        if (!_stateTemporaries.TryGetValue(type, out int temporary))
        {
            _stateTemporaries[type] = temporary = NewScratch(type);
        }

        il.StoreLocal(temporary);
        il.LoadArgument(StateArgument);
        il.LoadLocal(temporary);
        il.EmitToken(ILOpCode.Stfld, field.Token, 2, 0);
    }

    /// <summary>Pushes the state for a call of a method of the program, where the state is an argument.</summary>
    private void EmitStateArgument()
    {
        if (_module.HasStateArgument)
        {
            _il.LoadArgument(StateArgument);
        }
    }

    /// <summary>
    /// Pushes the state for a call of a method of the program under the value that is on top of the stack: the address to
    /// call, which is found by branches. The state is pushed after them, and not before with the arguments, because it is
    /// an object. What is on the stack at a branch becomes a local of the JIT's own, and those of objects that the JIT does
    /// not track are zeroed when the method is entered: all of the frame from the first of them to the last, at every call,
    /// whichever way the method goes. It tracks none in a method that is too large for it to optimize, and the 1,024 most
    /// used in any other. FFmpeg's <c>ff_h264_filter_mb_fast</c>, which calls through pointers in 22 places, zeroed 14 KiB
    /// for each macroblock.
    /// </summary>
    /// <param name="top">The type of the value on top.</param>
    private void EmitStateArgumentBelow(CilType top)
    {
        if (!_module.HasStateArgument)
        {
            return;
        }

        if (!_stateTemporaries.TryGetValue(top, out int temporary))
        {
            _stateTemporaries[top] = temporary = NewScratch(top);
        }

        _il.StoreLocal(temporary);
        _il.LoadArgument(StateArgument);
        _il.LoadLocal(temporary);
    }

    /// <summary>
    /// Compiles the function to the method's code. What the function has that is not compiled is reported to the
    /// module (<see cref="ModuleCompiler.Report"/>), all of it as far as it can be told, and the method is then left
    /// without code.
    /// </summary>
    public void Compile(MethodDef method)
    {
        // What no analysis gets past is found first, so that all of it is reported and not the first of it
        if (!CheckValues())
        {
            return;
        }

        PlanMaskLanes();
        PlanAddresses();
        Analyze();
        FindZeroExtendedPhis();
        PlanKeptOffsets();
        PlanThreadLocals();

        _labels = new ILLabel[_function.Blocks.Count];
        BeginParts();
        BeginJumps();
        BeginMachineStack();
        _blockStarts = new int[_labels.Length];
        bool failed = false;

        // The code begins as that of the line the function is defined at, which the prologue is of
        _markedLine = IsLine(_function.Location) ? _function.Location : null;
        foreach (var block in _function.Blocks)
        {
            if (IsSplit)
            {
                EnterPart(_plan!.PartOf[block.Index]);
            }

            _blockStarts[block.Index] = _il.Count;
            _il.MarkLabel(_labels[block.Index]);
            BeginKeptOffsets(block, isChecked: !failed);
            BeginThreadLocals(block);
            BeginRests(block);
            bool atBlockStart = true;
            foreach (var instruction in block.Instructions)
            {
                BeginSteps(instruction);

                // A value kept on the stack is emitted where it is used
                if (_inlined[instruction.Id] || IsDead(instruction))
                {
                    continue;
                }

                try
                {
                    if (instruction is not PhiInst)
                    {
                        MarkLine(instruction, atBlockStart);
                        atBlockStart = false;
                    }

                    _emitted = instruction;
                    EmitFetchedRests(instruction);
                    EmitInstruction(instruction);
                    EndRests(instruction);
                }
                catch (Exception e) when (e is CompileException or LinkException)
                {
                    // The code is of no use any more; the instructions that follow are still looked at. (A constant
                    // that the linked program has no value for is the linker's to tell, and is one more finding.)
                    _module.Report(_function, e.Message, instruction.Line);
                    failed = true;
                }
                catch (Exception) when (failed)
                {
                    // (what an instruction left undone can make a later one stumble: that is no finding)
                }
            }
        }

        if (failed)
        {
            return;
        }

        CheckKeptOffsets();
        EndJumps();
        int blocksEnd = _il.Count;
        if (IsSplit)
        {
            EndParts(method);
        }

        EndMachineStack();
        int end = _il.Count;
        EmitPrologue();
        int moved = _il.Count - end;
        var types = new SigType[_locals.Count];
        for (int i = 0; i < types.Length; i++)
        {
            types[i] = i == _frameVariable ? SigType.ValueType(_module.FrameType(FrameVariableSize))
                : i == _regionVariable ? SigType.ValueType(_module.FrameType(FirstRegion))
                : _module.Sig(_locals[i]);
        }

        if (_frameVariable >= 0)
        {
            _module.NoteFrame(FrameVariableSize);
        }

        if (_hasOwnRegion)
        {
            // The address of its region tells its memory from that of others, and has to be below the frames of what calls it
            _module.NoteNeverInlined();
        }

        foreach (var made in IsSplit ? _parts.Select(part => (part.Method ?? method, part.Il)) : [(method, _il)])
        {
            // A value has the same local in every method of the function until here. A part has only those that its code names: the JIT
            // inlines no method that has very many. (The frame is not among them: the parts are given its address)
            var (definition, il) = made;
            var own = types;
            if (definition != method)
            {
                int[] used = [.. il.Locals()];
                il.RenumberLocals(used);
                own = Array.ConvertAll(used, local => types[local]);
            }

            definition.Body = il.Assemble();
            definition.InitLocals = _keptOffsets is not null;
            definition.SequencePoints = SequencePointsOf(definition.Body);
            definition.LocalsSignature = own.Length > 0 ? Signature.Locals(own) : null;
            definition.LocalCount = own.Length;
        }

        PlanNext(method, blocksEnd, moved);
    }

    // ---- What is not compiled ----

    /// <summary>
    /// Looks at every instruction for what the analysis of the function could not get past: an instruction, a type
    /// of value or inline assembly that is not supported. Reports all of it, and returns whether there was none.
    /// </summary>
    private bool CheckValues()
    {
        bool ok = true;
        void Report(string message, Instruction at)
        {
            _module.Report(_function, message, at.Line);
            ok = false;
        }

        void CheckType(IRType type, Instruction at)
        {
            if (type.Kind is TypeKind.Void or TypeKind.Label or TypeKind.Metadata or TypeKind.Function)
            {
                return;
            }

            foreach (var leaf in CilTypes.Leaves(type))
            {
                try
                {
                    CilTypes.Of(leaf);
                    if (type is StructType && IsMask(leaf))
                    {
                        // (its elements are as wide as what made it, which a structure's element does not say)
                        throw new CompileException($"a structure with a value of type {leaf} is not supported");
                    }
                }
                catch (CompileException e)
                {
                    Report(e.Message, at);
                }
            }
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is UnsupportedInst { Place: { } place } ofMachineCode)
                {
                    // (what it is says it all: it is no instruction of the IR)
                    _module.Report(_function, ofMachineCode.Description, instruction.Line, place, ofMachineCode.Note);
                    ok = false;
                    continue;
                }

                if (instruction is UnsupportedInst unsupported)
                {
                    Report($"the instruction '{unsupported.Description}' is not supported", instruction);
                    continue;
                }

                // (for the one target that has them the linker has made ordinary code of these: Unwinding)
                if (instruction.Op is Opcode.LandingPad or Opcode.Resume)
                {
                    Report(
                        $"the instruction '{(instruction.Op == Opcode.Resume ? "resume" : "landingpad")}' is not supported: "
                        + "functions that exceptions pass or that catch them are compiled for aarch64-unknown-linux-musl only",
                        instruction);
                    continue;
                }

                if (instruction is CallInst { IsMustTail: true } tail)
                {
                    CheckTailCall(tail, Report);
                }

                CheckType(instruction.Type, instruction);
                if (instruction is AllocaInst { AllocatedType: UnsupportedType { IsScalable: true } allocated })
                {
                    CheckType(allocated, instruction);
                }
                else if (instruction is GetElementPtrInst { SourceElementType: UnsupportedType { IsScalable: true } stepped })
                {
                    CheckType(stepped, instruction);
                }

                foreach (var operand in instruction.Operands)
                {
                    if (operand is not (BasicBlock or MetadataValue or Function))
                    {
                        CheckType(operand.Type, instruction);
                    }
                }

                if (instruction is CallInst { Callee: InlineAsm asm } && InlineAssembly.TryParse(asm) is null)
                {
                    try
                    {
                        InlineAssembly.Parse(asm);
                    }
                    catch (CompileException e)
                    {
                        Report(e.Message, instruction);
                    }
                }
            }
        }

        return ok;
    }

    // ---- Analysis ----

    private void Analyze()
    {
        long outgoing = 0;
        int outgoingAlign = 1;
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (OperandOf(instruction, i) is Instruction used)
                    {
                        _uses[used.Id]++;
                    }
                }

                if (instruction is CallInst call)
                {
                    if (call.Callee is Instruction callee)
                    {
                        _uses[callee.Id]++;
                    }

                    // (a landing pad may have a function called to say whether it takes what came)
                    _callsOut |= call.IntrinsicName == Unwinding.Landed;
                    if (IsRealCall(call))
                    {
                        _callsOut = true;
                        outgoing = Math.Max(outgoing, OutgoingSize(call));
                        outgoingAlign = Math.Max(outgoingAlign, OutgoingAlign(call));
                    }
                }
            }
        }

        // The frame: what calls pass in memory first, then the variables
        FindBarrierWords();
        _frameAlign = Math.Max(LeastFrameAlign, outgoingAlign);
        long offset = AlignUp(outgoing, 16);
        foreach (var instruction in _function.Blocks[0].Instructions)
        {
            if (instruction is AllocaInst alloca && IsStatic(alloca) && !IsBarrierWord(alloca))
            {
                long size = alloca.AllocatedType.Size * (long)((ConstantInt)alloca.Operands[0]).ZExtValue;
                offset = AlignUp(offset, alloca.Align);
                _frameOffsets[alloca] = offset;
                offset += size;
                _frameAlign = Math.Max(_frameAlign, alloca.Align);
            }
        }

        if (IsSplit)
        {
            // What the parts hand back to the function's method
            _handedBase = AlignUp(offset, 16);
            offset = _handedBase + _plan!.Measured.Reserve;
        }

        _frameSize = AlignUp(offset, 16);
        PlaceValues();

        // A frame aligned beyond 16 bytes, or a variable of a size known only when the function runs, moves the
        // stack pointer by an amount that the return cannot compute: the entry's value is kept. (On the thread's stack
        // the former is an address that is rounded, and nothing is given back.) And what the parts of the function hand
        // over is known only once all of its code is there, with its returns
        _needsEntryStack = (_frameAlign > 16 || _entersMachineStack || IsSplit) && !_module.UsesHostAddresses;
        bool mayHoldPointers = false;
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is AllocaInst alloca && !_frameOffsets.ContainsKey(alloca))
                {
                    _needsEntryStack = true;
                    mayHoldPointers |= MayHoldPointer(alloca.AllocatedType);
                    _hasOwnRegion = _module.UsesHostAddresses && !mayHoldPointers;
                }
                else if (instruction is CallInst { IntrinsicName: { } name } && name.StartsWith("llvm.stackrestore", StringComparison.Ordinal))
                {
                    _needsEntryStack = true;
                }
            }
        }

        CheckFrame();
    }

    private void PlaceValues()
    {
        if (_module.Options.KeepValuesOnStack)
        {
            PlaceOnStack();
        }
        else
        {
            // Every value is evaluated where its instruction is
            _inlined = new bool[_uses.Length];
            _position = new int[_uses.Length];
            _evaluatedAt = new int[_uses.Length];
            int position = 0;
            foreach (var block in _function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    _position[instruction.Id] = _evaluatedAt[instruction.Id] = position++;
                }
            }
        }

        PlanSteps();
        if (_module.Options.ShareLocals)
        {
            AssignLocals();
        }
    }

    /// <summary>Whether a variable has its place in the function's frame, and not one of its own each time that the code comes to it.</summary>
    internal static bool IsStatic(AllocaInst alloca) => alloca.Operands[0] is ConstantInt && alloca.Parent.Index == 0;

    /// <summary>True for a call that runs code of another function, which may use the stack.</summary>
    internal static bool IsRealCall(CallInst call) => call.Callee is not InlineAsm && call.IntrinsicName is null;

    /// <summary>
    /// True for a call that the JIT calls something for, so that no value stays in most of the registers: also a copy or a fill of as many bytes as the program computes.
    /// </summary>
    private static bool LeavesFewRegisters(CallInst call) =>
        IsRealCall(call) || (call.IntrinsicName is { } name && BaseName(name) is "memcpy" or "memmove" or "memset" && call.Operands[2] is not ConstantInt { ZExtValue: <= 256 });

    private static long AlignUp(long value, long align) => align <= 1 ? value : (value + align - 1) / align * align;

    private bool HasFrame => _frameSize > 0 || _needsEntryStack;

    // ---- Locals ----

    private int NewLocal(CilType type)
    {
        _locals.Add(type);
        return _locals.Count - 1;
    }

    // Locals that hold a value while one instruction is emitted, by their type: those that are free now, and all of them
    private readonly Dictionary<CilType, Stack<int>> _freeScratch = [];
    private readonly HashSet<int> _scratchLocals = [];

    /// <summary>
    /// A local for a value that is written and read again within the code of one instruction, until it is given
    /// back: an instruction that is emitted meanwhile (an operand that is computed where it is used) gets another.
    /// </summary>
    private int RentScratch(CilType type)
    {
        if (_freeScratch.TryGetValue(type, out var free) && free.Count > 0)
        {
            return free.Pop();
        }

        return NewScratch(type);
    }

    /// <summary>
    /// A local of its own for a value that is written and read again within the code of one instruction: the same one for several
    /// instructions would make the JIT keep them in one register.
    /// </summary>
    private int NewScratch(CilType type)
    {
        int local = NewLocal(type);
        _scratchLocals.Add(local);
        return local;
    }

    private void ReturnScratch(CilType type, int local)
    {
        if (!_freeScratch.TryGetValue(type, out var free))
        {
            _freeScratch[type] = free = new Stack<int>();
        }

        free.Push(local);
    }

    private int MemoryLocal => _memoryLocal >= 0 ? _memoryLocal : _memoryLocal = NewLocal(CilType.Ptr);

    private int MaskLocal => _maskLocal >= 0 ? _maskLocal : _maskLocal = NewLocal(CilType.I8);

    private int FrameLocal => _frameLocal >= 0 ? _frameLocal : _frameLocal = NewLocal(_module.PointerType);

    /// <summary>Pushes a constant of the type of the program's pointers: an offset, a size, a mask.</summary>
    private void EmitPointerConstant(long value, ILBuilder? il = null)
    {
        il ??= _il;
        if (_module.PointerType == CilType.I4)
        {
            il.LoadConstant(unchecked((int)value));
        }
        else
        {
            il.LoadConstant(value);
        }
    }

    /// <summary>The local with the frame's address in the host, which the prologue computes from the three before it.</summary>
    private int FrameAddressLocal
    {
        get
        {
            if (_frameAddressLocal < 0)
            {
                if (!_module.UsesHostAddresses)
                {
                    _ = MemoryLocal;
                }

                if (_module.MasksAddresses)
                {
                    _ = MaskLocal;
                }

                _ = FrameLocal;
                _frameAddressLocal = NewLocal(CilType.Ptr);
            }

            return _frameAddressLocal;
        }
    }

    /// <summary>The locals that hold an instruction's value: one for a scalar, one for each element of a pair.</summary>
    private int[] SlotsOf(Instruction instruction)
    {
        if (!_slots.TryGetValue(instruction, out int[]? slots))
        {
            var leaves = CilTypes.Leaves(instruction.Type);
            slots = new int[leaves.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = NewLocal(instruction.Type is StructType ? CilTypes.Of(leaves[i]) : TypeOf(instruction));
            }

            _slots[instruction] = slots;
        }

        return slots;
    }

    private bool IsUsed(Instruction instruction) => _uses[instruction.Id] > 0;

    /// <summary>Stores the value on the stack as an instruction's result, or drops it when nothing uses it.</summary>
    private void StoreResult(Instruction instruction)
    {
        if (_inlined[instruction.Id])
        {
            // It is an operand of what is being emitted, and is left on the stack for it
            return;
        }

        if (IsUsed(instruction))
        {
            if (_restsKept.TryGetValue(instruction, out int local))
            {
                _il.Emit(ILOpCode.Dup);
                _il.StoreLocal(local);
                _lastRestKept = instruction;
            }

            _il.StoreLocal(SlotsOf(instruction)[0]);
        }
        else
        {
            _il.Emit(ILOpCode.Pop);
            if (instruction is LoadInst { Ordering: AtomicOrdering.Acquire or AtomicOrdering.SequentiallyConsistent })
            {
                // Of a load whose value is dropped the JIT keeps only that the address is touched: on Arm64 it is then no
                // load that later ones wait for (seen with .NET 11.0.1)
                EmitFence(AtomicOrdering.Acquire);
            }
        }
    }

    // ---- The prologue and the return ----

    private void EmitPrologue()
    {
        var prologue = new ILBuilder();
        if (_marks is not null && IsLine(_function.Location))
        {
            Mark(_function.Location, prologue);
        }

        if (_memoryLocal >= 0)
        {
            EmitLoadState(_module.MemoryField, prologue);
            prologue.StoreLocal(_memoryLocal);
        }

        if (_maskLocal >= 0)
        {
            EmitLoadState(_module.MaskField, prologue);
            prologue.StoreLocal(_maskLocal);
        }

        // (before the frame, which is the last local: a part has all but that)
        EmitPlacesInMemory(prologue);
        EmitNoJump(prologue);
        EmitEnterMachineStack(prologue);
        if (_module.UsesHostAddresses)
        {
            EmitFrameOnThreadStack(prologue);
        }
        else if (HasFrame || _frameLocal >= 0)
        {
            var stack = _module.StackPointer.Field;
            EmitLoadState(stack, prologue);
            if (_needsEntryStack)
            {
                prologue.Emit(ILOpCode.Dup);
                prologue.StoreLocal(EntryStackLocal);
            }

            if (_frameSize > 0)
            {
                EmitPointerConstant(_frameSize, prologue);
                prologue.Emit(ILOpCode.Sub);
            }

            if (_frameAlign > 16)
            {
                EmitPointerConstant(-(long)_frameAlign, prologue);
                prologue.Emit(ILOpCode.And);
            }

            // A function that calls nothing leaves the stack pointer where it is: nothing else looks at it meanwhile
            if (_callsOut || _needsEntryStack)
            {
                prologue.Emit(ILOpCode.Dup);
                EmitStoreState(stack, _module.PointerType, prologue);
            }

            prologue.StoreLocal(FrameLocal);
            if (_frameAddressLocal >= 0)
            {
                // The frame's address is made once, here, for every access of a variable in it
                prologue.LoadLocal(_frameLocal);
                EmitAddressOfOffset(prologue);
                prologue.StoreLocal(_frameAddressLocal);
            }
        }

        _il.Prepend(prologue);
    }

    /// <summary>Gives the frame back before a return. The value returned, if any, is on the stack and stays there.</summary>
    private void EmitFrameRelease()
    {
        if (_module.UsesHostAddresses)
        {
            EmitRegionRelease();
            return;
        }

        if (!HasFrame)
        {
            return;
        }

        var stack = _module.StackPointer.Field;
        if (_needsEntryStack)
        {
            _il.LoadLocal(EntryStackLocal);
            EmitStoreState(stack, _module.PointerType);
        }
        else if (_callsOut)
        {
            _il.LoadLocal(FrameLocal);
            EmitPointerConstant(_frameSize);
            _il.Emit(ILOpCode.Add);
            EmitStoreState(stack, _module.PointerType);
        }
    }

    private int EntryStackLocal => _entryStackLocal >= 0 ? _entryStackLocal : _entryStackLocal = NewLocal(_module.PointerType);

    // ---- Values ----

    /// <summary>Pushes a value. The bits of a narrow integer above its width are whatever they are.</summary>
    private void EmitValue(Value value)
    {
        switch (value)
        {
            case Argument argument:
                _il.LoadArgument(argument.Index);
                if (_module.Compared.Contains(argument))
                {
                    _il.NoteCompared();
                }

                break;

            case AllocaInst alloca when _frameOffsets.TryGetValue(alloca, out long offset):
                EmitFrame();
                if (offset != 0)
                {
                    EmitPointerConstant(offset);
                    _il.Emit(ILOpCode.Add);
                }

                break;

            case Instruction instruction when _inlined[instruction.Id]:
                EmitInstruction(instruction);
                break;

            case Instruction instruction:
                _il.LoadLocal(LocalToRead(instruction));
                break;

            case Constant constant:
                EmitConstant(constant, signExtend: false);
                break;

            default:
                throw new CompileException($"a value of kind {value.GetType().Name} cannot be an operand here");
        }
    }

    /// <summary>Pushes a value with the bits above its width as an operation needs them.</summary>
    private void EmitValue(Value value, Extension extension)
    {
        int bits = value.Type.IntegerBits;
        var type = CilTypes.Of(value.Type);
        if (extension == Extension.Any || bits == 0 || bits == CilTypes.BitsOf(type))
        {
            EmitValue(value);
            return;
        }

        if (value is Constant constant)
        {
            EmitConstant(constant, signExtend: extension == Extension.Sign);
            return;
        }

        if (extension == Extension.Sign && value is Instruction { Op: Opcode.ExtractElement } element && _inlined[element.Id] && IsWholeLane(element))
        {
            // (Arm64 has one instruction for it)
            EmitExtractElement(element, signed: true);
            return;
        }

        EmitValue(value);
        var known = KnownExtension(value, 0);
        if (bits == 1 && extension == Extension.Sign && known == Extension.Zero && type == CilType.I4)
        {
            _il.Emit(ILOpCode.Neg);
        }
        else if (known != extension)
        {
            EmitExtend(bits, type, extension);
        }
    }

    /// <summary>
    /// Pushes a value as its type in the IR is held where a value leaves the function's own code (an argument, what
    /// is returned): a vector as the type's own vector type, whatever the instruction's is.
    /// </summary>
    private void EmitTyped(Value value, Extension extension)
    {
        if (value.Type is VectorType)
        {
            EmitVector(value, CilTypes.Of(value.Type));
        }
        else
        {
            EmitValue(value, extension);
        }
    }

    /// <summary>Makes the bits above a width of the value on the stack zero or copies of the sign.</summary>
    private void EmitExtend(int bits, CilType type, Extension extension)
    {
        if (extension == Extension.Any || bits == CilTypes.BitsOf(type))
        {
            return;
        }

        switch (type)
        {
            case CilType.I4 when bits == 8:
                _il.Emit(extension == Extension.Zero ? ILOpCode.Conv_u1 : ILOpCode.Conv_i1);
                break;
            case CilType.I4 when bits == 16:
                _il.Emit(extension == Extension.Zero ? ILOpCode.Conv_u2 : ILOpCode.Conv_i2);
                break;
            case CilType.I4 when extension == Extension.Zero:
                _il.LoadConstant((int)((1u << bits) - 1));
                _il.Emit(ILOpCode.And);
                break;
            case CilType.I8 when extension == Extension.Zero:
                _il.LoadConstant((long)((1UL << bits) - 1));
                _il.Emit(ILOpCode.And);
                break;
            case CilType.I4 or CilType.I8:
            {
                int shift = CilTypes.BitsOf(type) - bits;
                _il.LoadConstant(shift);
                _il.Emit(ILOpCode.Shl);
                _il.LoadConstant(shift);
                _il.Emit(ILOpCode.Shr);
                break;
            }

            case CilType.I128:
                _il.LoadConstant(bits);
                Ops(extension == Extension.Zero ? "ZeroExtend128" : "SignExtend128", CilType.I128, CilType.I128, CilType.I4);
                break;
        }
    }

    /// <summary>
    /// What is known of the bits above a value's width without looking at the program's run: a load and a
    /// comparison give zeros, an extension gives what it is named after.
    /// </summary>
    private Extension KnownExtension(Value value, int depth)
    {
        switch (value)
        {
            case Argument argument:
                return argument.Attributes.ZeroExtend ? Extension.Zero : argument.Attributes.SignExtend ? Extension.Sign : Extension.Any;

            // A byte in memory may have more bits than a number that is no whole number of bytes. What such a load gives is
            // undefined then, but a condition that is not asked for may be that (EmitSelect)
            case LoadInst { Type: IntType { Bits: var loaded } } when loaded % 8 != 0:
                return Extension.Any;

            // Constants are loaded zero-extended where an operation does not ask for the sign
            case ConstantInt or ConstantZero or ConstantUndef or LoadInst or ICmpInst or FCmpInst:
                return Extension.Zero;

            case Instruction { Op: Opcode.ZExt or Opcode.LShr or Opcode.UDiv or Opcode.URem }:
                return Extension.Zero;

            case Instruction { Op: Opcode.SExt or Opcode.AShr }:
                return Extension.Sign;

            case Instruction { Op: Opcode.ExtractElement } element when IsWholeLane(element):
                return Extension.Zero;

            // Whether a compare and exchange exchanged, and whether an operation overflowed, is 0 or 1 as a
            // comparison's result is
            case ExtractValueInst { Indices: [1], Operands: [AtomicCmpXchgInst] }:
                return Extension.Zero;

            case ExtractValueInst { Indices: [1], Operands: [CallInst { IntrinsicName: { } name }] }
                when name.Contains(".with.overflow", StringComparison.Ordinal):
                return Extension.Zero;

            case PhiInst phi:
                return _zeroExtendedPhis.Contains(phi) ? Extension.Zero : Extension.Any;

            // The upper bits of a number, taken by a shift: nothing is above them. (A shift by all of its bits or more may be
            // one by none: the processor takes the count's lower bits)
            case Instruction { Op: Opcode.Trunc, Operands: [Instruction { Op: Opcode.LShr, Operands: [_, ConstantInt by] } shift] } cut
                when by.Value < (UInt128)shift.Type.IntegerBits && by.ZExtValue + (ulong)cut.Type.IntegerBits >= (ulong)shift.Type.IntegerBits:
                return Extension.Zero;

            case Instruction { Op: Opcode.Freeze } freeze when depth < 4:
                return KnownExtension(freeze.Operands[0], depth + 1);

            case Instruction { Op: Opcode.Select } select when depth < 3:
                return KnownExtension(select.Operands[1], depth + 1) == Extension.Zero &&
                    KnownExtension(select.Operands[2], depth + 1) == Extension.Zero
                    ? Extension.Zero
                    : Extension.Any;

            case Instruction { Op: Opcode.And or Opcode.Or or Opcode.Xor } logic when depth < 4:
            {
                var left = KnownExtension(logic.Operands[0], depth + 1);
                var right = KnownExtension(logic.Operands[1], depth + 1);
                if (left == Extension.Zero && right == Extension.Zero)
                {
                    return Extension.Zero;
                }

                // A mask of zero-extended bits clears the bits above the width whatever the other operand has there
                if (logic.Op == Opcode.And && (left == Extension.Zero || right == Extension.Zero))
                {
                    return Extension.Zero;
                }

                return Extension.Any;
            }

            default:
                return Extension.Any;
        }
    }

    /// <summary>
    /// Finds the phis of narrow numbers of which every value, whichever way it comes, has zeros above its width: a loop that
    /// carries a byte it has loaded does not extend it again at each turn. All are taken to be such until one is found to take
    /// a value that is not, which is then none itself, and so on.
    /// </summary>
    private void FindZeroExtendedPhis()
    {
        foreach (var block in _function.Blocks)
        {
            foreach (var phi in block.Instructions.TakeWhile(static instruction => instruction is PhiInst))
            {
                if (phi.Type is IntType type && type.Bits < CilTypes.BitsOf(CilTypes.Of(type)))
                {
                    _zeroExtendedPhis.Add(phi);
                }
            }
        }

        while (_zeroExtendedPhis.RemoveWhere(phi => phi.Operands.Any(value => KnownExtension(value, 0) != Extension.Zero)) > 0)
        {
        }
    }

    private void EmitConstant(Constant constant, bool signExtend)
    {
        var type = CilTypes.Of(constant.Type);
        if (CilTypes.IsVector(type))
        {
            EmitVectorConstant(constant, type);
            return;
        }

        if (constant is ConstantFloat real && type is CilType.R4 or CilType.R8)
        {
            if (type == CilType.R4)
            {
                _il.LoadConstant((float)real.Value);
            }
            else
            {
                _il.LoadConstant(real.Value);
            }

            return;
        }

        if (type is CilType.R4 or CilType.R8 && constant is ConstantExpr)
        {
            // The bits of something else: C code that keeps a pointer in a number (a value of a script language) has the
            // address of a variable so
            var asInteger = type == CilType.R4 ? CilType.I4 : CilType.I8;
            var bitsOf = _program.Evaluate(constant);
            if (bitsOf.IsAddress || bitsOf.IsLessAddress)
            {
                EmitWithAddress(bitsOf, asInteger);
            }
            else
            {
                EmitInteger(bitsOf.Number, asInteger);
            }

            Ops(type == CilType.R4 ? "Int32BitsToSingle" : "Int64BitsToDouble", type, asInteger);
            return;
        }

        if (type is CilType.R4 or CilType.R8)
        {
            // zeroinitializer, undef
            if (type == CilType.R4)
            {
                _il.LoadConstant(0f);
            }
            else
            {
                _il.LoadConstant(0d);
            }

            return;
        }

        var linked = _program.Evaluate(constant);
        int bits = constant.Type.IntegerBits;
        if (linked.IsAddress || linked.IsLessAddress)
        {
            EmitWithAddress(linked, type);
            if (bits > 0)
            {
                // (what the address was cut to is known only when the program runs, and so are the bits above it)
                EmitExtend(bits, type, signExtend ? Extension.Sign : Extension.Zero);
            }

            return;
        }

        var value = linked.Number;
        if (signExtend && bits is > 0 and < 128 && (value >> (bits - 1) & 1) != 0)
        {
            value |= UInt128.MaxValue << bits;
        }

        EmitInteger(value, type);
    }

    /// <summary>Pushes an address and a number, or a number less an address.</summary>
    private void EmitWithAddress(LinkedValue value, CilType type)
    {
        bool isLess = value.IsLessAddress;
        long offset = EmitBase(isLess ? value with { Number = UInt128.Zero } : value);
        _il.Emit(type == CilType.I4 ? ILOpCode.Conv_u4 : ILOpCode.Conv_u8);
        if (isLess)
        {
            _il.Emit(ILOpCode.Neg);
            offset = (long)(ulong)value.Number - offset;
        }

        if (isLess || offset != 0)
        {
            EmitInteger((ulong)offset, type);
            _il.Emit(ILOpCode.Add);
        }
    }

    private void EmitInteger(UInt128 value, CilType type)
    {
        switch (type)
        {
            case CilType.I4:
                _il.LoadConstant(unchecked((int)(uint)value));
                break;
            case CilType.I8:
                _il.LoadConstant(unchecked((long)(ulong)value));
                break;
            case CilType.I128:
                _il.LoadConstant(unchecked((long)(ulong)(value >> 64)));
                _il.LoadConstant(unchecked((long)(ulong)value));
                Ops("Create128", CilType.I128, CilType.I8, CilType.I8);
                break;
            default:
                throw new CompileException($"an integer constant of type {type}");
        }
    }

    /// <summary>Calls a method of the runtime's helpers that takes and returns values of the program's types.</summary>
    private void Ops(string name, CilType returns, params CilType[] parameters)
    {
        var signature = new SigType[parameters.Length];
        for (int i = 0; i < signature.Length; i++)
        {
            signature[i] = _module.Sig(parameters[i]);
        }

        _il.EmitToken(ILOpCode.Call, _module.Ops(name, _module.Sig(returns), signature), parameters.Length, returns == CilType.Void ? 0 : 1);
    }

    /// <summary>Throws the exception of code that is reached and should not be.</summary>
    private void EmitUnreachable()
    {
        _il.EmitToken(ILOpCode.Call, _module.UnreachableToken, 0, 1);
        _il.Emit(ILOpCode.Throw);
    }

    /// <summary>Throws the exception that a helper of the runtime makes of the arguments on the stack.</summary>
    private void EmitThrow(string helper, params SigType[] parameters)
    {
        _il.EmitToken(ILOpCode.Call, _module.Ops(helper, SigType.Class(_module.ExceptionType), parameters), parameters.Length, 1);
        _il.Emit(ILOpCode.Throw);
    }

    // ---- Addresses ----

    private readonly HashSet<Instruction> _zeroExtendedPhis = new(ReferenceEqualityComparer.Instance);

    // By the number of an instruction. Of a load or a store: what its address is computed from in place of its
    // pointer operand (null: the operand), and the constant that is added to the masked address. Of a getelementptr:
    // the constant part of its offset that its value is computed without, since every access through it adds it.
    private readonly Value?[] _addressBase;
    private readonly long[] _displacement;
    private readonly long[] _omittedConstant;

    // By the number of a getelementptr: how many bytes are loaded from it or stored to it, by the last access there is
    private readonly long[] _accessed;

    private static int PointerIndex(Instruction access) => access is StoreInst ? 1 : 0;

    /// <summary>
    /// An operand of an instruction as its code reads it: of an access whose address is taken apart, the pointer
    /// that the address is computed from in place of the one the IR has.
    /// </summary>
    private Value OperandOf(Instruction instruction, int index) =>
        _addressBase[instruction.Id] is { } address && index == PointerIndex(instruction) ? address : instruction.Operands[index];

    /// <summary>
    /// Takes the addresses of loads and stores apart into a pointer and a constant offset from it, where the offset
    /// can be added to the masked address instead of to the pointer (<see cref="CompilerOptions.UnusedLowMemory"/>):
    /// <c>mem + (p &amp; mask) + offset</c>. The masked address of <c>p</c> is then one expression for every field
    /// of what <c>p</c> points at, which the JIT computes once, and the offset is a part of the instruction that
    /// accesses the field.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A <c>getelementptr</c> of constant indices is passed over: the access is computed from what it is of,
    /// and the instruction itself is no longer used by the access (nor emitted, when nothing else uses it).</item>
    /// <item>One of an index and a constant (<c>&amp;a[i].field</c>) that only accesses use is computed without
    /// its constant, which each access adds.</item>
    /// <item>A variable of the frame is at a constant offset from the frame's address, which is masked once when
    /// the function is entered.</item>
    /// </list>
    /// An offset that is negative or not below what the program leaves unused is added to the pointer, as before. A
    /// pointer that is an address of the host is not masked: to add to it before or after is the same, and every offset
    /// that an instruction can have is the access's.
    /// </remarks>
    private void PlanAddresses()
    {
        bool anyOffset = _module.UsesHostAddresses;
        long limit = anyOffset ? int.MaxValue : _module.UnusedLowMemory;
        long least = anyOffset ? int.MinValue : 0;
        if (limit <= 0)
        {
            return;
        }

        // Of each getelementptr: how many times it is used, and how many of those as the address of an access
        int count = _uses.Length;
        var uses = new int[count];
        var asAddress = new int[count];
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                var operands = instruction.Operands;
                for (int i = 0; i < operands.Length; i++)
                {
                    if (operands[i] is GetElementPtrInst gep)
                    {
                        uses[gep.Id]++;
                        if (instruction is LoadInst or StoreInst && i == PointerIndex(instruction))
                        {
                            asAddress[gep.Id]++;
                            _accessed[gep.Id] = (instruction is StoreInst ? operands[0].Type : instruction.Type).Size;
                        }
                    }
                }

                if (instruction is CallInst { Callee: GetElementPtrInst callee })
                {
                    uses[callee.Id]++;
                }
            }
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is not (LoadInst or StoreInst))
                {
                    continue;
                }

                Value operand = instruction.Operands[PointerIndex(instruction)], pointer = operand;
                long displacement = 0;
                while (pointer is GetElementPtrInst gep && OffsetOf(gep) is (var constant, false))
                {
                    displacement += constant;
                    pointer = gep.Operands[0];
                }

                if (ReferenceEquals(pointer, operand))
                {
                    // An index and a constant: the constant is every access's own, when nothing else uses the sum
                    if (pointer is GetElementPtrInst mixed && uses[mixed.Id] == asAddress[mixed.Id] &&
                        OffsetOf(mixed).Constant is not 0 and var part && part >= least && part < limit)
                    {
                        _omittedConstant[mixed.Id] = part;
                        _displacement[instruction.Id] = part;
                    }

                    continue;
                }

                if (displacement >= least && displacement < limit)
                {
                    _addressBase[instruction.Id] = pointer;
                    _displacement[instruction.Id] = displacement;
                }
            }
        }
    }

    /// <summary>
    /// The constant part of a getelementptr's offset, and whether an index that is a value adds to it. Such indices are
    /// added to a list where one is given, each with the size that it is multiplied by.
    /// </summary>
    internal static (long Constant, bool HasVariable) OffsetOf(GetElementPtrInst gep, List<(Value Index, long Size)>? indices = null)
    {
        long constant = 0;
        bool hasVariable = false;
        IRType type = gep.SourceElementType;
        for (int i = 1; i < gep.Operands.Length; i++)
        {
            var index = gep.Operands[i];
            long size;
            if (i == 1)
            {
                size = type.Size;
            }
            else if (type is StructType structure)
            {
                int field = (int)((ConstantInt)index).ZExtValue;
                constant += structure.Offsets[field];
                type = structure.Elements[field];
                continue;
            }
            else
            {
                size = StepInto(ref type);
            }

            if (index is ConstantInt known)
            {
                constant += known.SExtValue * size;
            }
            else if (size != 0)
            {
                hasVariable = true;
                indices?.Add((index, size));
            }
        }

        return (constant, hasVariable);
    }

    /// <summary>Goes from an array or a vector to its elements, as a getelementptr does, and answers how far these are from each other.</summary>
    private static long StepInto(ref IRType type)
    {
        (type, long size) = type switch
        {
            ArrayType array => (array.Element, array.Element.Size),

            // (they follow each other with nothing in between, where those of an array have places by their alignment)
            VectorType vector => (vector.Element, vector.Element.StoreSize),
            _ => throw new CompileException($"getelementptr steps into {type}, which has no elements"),
        };
        return size;
    }

    /// <summary>Pushes the address in the host of the byte that an access reads or writes.</summary>
    private void EmitAccessAddress(Instruction access) =>
        EmitAddress(OperandOf(access, PointerIndex(access)), _displacement[access.Id], access);

    /// <summary>
    /// Pushes the address in the host of the byte a pointer of the program points at, or of the byte a constant
    /// number of bytes after it. The load or store that the address is of, if it is of one, may keep what it makes
    /// of the pointer for the accesses after it (<see cref="PlanKeptOffsets"/>).
    /// </summary>
    private void EmitAddress(Value pointer, long displacement = 0, Instruction? access = null)
    {
        if (_module.UsesHostAddresses)
        {
            if (displacement != 0 || access is not LoadInst load || !TryEmitElementAddress(pointer, load))
            {
                EmitHostAddress(pointer, displacement);
            }

            return;
        }

        if (pointer is AllocaInst alloca && _module.UnusedLowMemory > 0 && _frameOffsets.TryGetValue(alloca, out long offset))
        {
            // A variable of the frame, whose address was masked when the function was entered
            _il.LoadLocal(FrameAddressLocal);
            EmitAddToAddress(offset + displacement);
            return;
        }

        if (pointer is Constant constant)
        {
            // (a constant is evaluated in more bits than a pointer of 32 has)
            ulong value = (ulong)_program.Evaluate(constant).Number;
            long address = (long)(_module.MasksAddresses ? value : (uint)value) + displacement;
            if (address is >= 0 and <= int.MaxValue)
            {
                // An address the layout gave is inside the memory: nothing to mask
                _il.LoadLocal(MemoryLocal);
                EmitAddToAddress(address);
                return;
            }
        }

        if (_keptOffsets is not null && _keptOffsets.TryGetValue(pointer, out int kept))
        {
            EmitKeptOffset(pointer, kept, access);
        }
        else
        {
            EmitValue(pointer);
            EmitOffsetOfPointer();
        }

        _il.LoadLocal(MemoryLocal);
        _il.Emit(ILOpCode.Add);
        EmitAddToAddress(displacement);
    }

    /// <summary>The same for a pointer that is an address of the host: the pointer, and the constant.</summary>
    private void EmitHostAddress(Value pointer, long displacement)
    {
        if (pointer is AllocaInst alloca && _frameOffsets.TryGetValue(alloca, out long offset))
        {
            EmitFrameAddress();
            EmitAddToAddress(offset + displacement);
            return;
        }

        if (pointer is Constant constant && _program.Evaluate(constant) is { IsAddress: true } address)
        {
            EmitAddToAddress(EmitBase(address) + displacement);
            return;
        }

        EmitValue(pointer);
        _il.Emit(ILOpCode.Conv_u);
        EmitAddToAddress(displacement);
    }

    /// <summary>Adds a constant to the address of the host on the stack.</summary>
    private void EmitAddToAddress(long constant)
    {
        if (constant == 0)
        {
            return;
        }

        if (constant is >= int.MinValue and <= int.MaxValue)
        {
            _il.LoadConstant((int)constant);
        }
        else
        {
            _il.LoadConstant(constant);
            _il.Emit(ILOpCode.Conv_i);
        }

        _il.Emit(ILOpCode.Add);
    }

    /// <summary>
    /// Turns the pointer on the stack into an address in the host. A pointer of 64 bits is masked to the span the
    /// memory reserves, or cut to its low 32 bits where the memory is never more than 4 GiB, which is the same
    /// address without a mask to load. One of 32 bits needs neither: taken as unsigned it is below 4 GiB, which a
    /// guarded memory reserves whatever its size. One that is an address of the host is so already.
    /// </summary>
    private void EmitAddressOfOffset(ILBuilder? il = null)
    {
        il ??= _il;
        EmitOffsetOfPointer(il);
        if (!_module.UsesHostAddresses)
        {
            il.LoadLocal(MemoryLocal);
            il.Emit(ILOpCode.Add);
        }
    }

    /// <summary>
    /// Turns the pointer on the stack into its offset in the memory, as wide as an address of the host: what is
    /// added to the memory's address.
    /// </summary>
    private void EmitOffsetOfPointer(ILBuilder? il = null)
    {
        il ??= _il;
        if (_module.MasksAddresses)
        {
            il.LoadLocal(MaskLocal);
            il.Emit(ILOpCode.And);
        }
        else if (_module.CutsAddresses)
        {
            il.Emit(ILOpCode.Conv_u4);
        }

        il.Emit(ILOpCode.Conv_u);
    }

    // ---- Instructions ----

    private void EmitInstruction(Instruction instruction)
    {
        if (IsChosenByJump(instruction) && IsUsed(instruction) && TryEmitChoice(instruction))
        {
            return;
        }

        switch (instruction.Op)
        {
            case Opcode.Phi:
                // Assigned on the edges that come into the block
                break;

            case Opcode.Alloca:
                if (!_frameOffsets.ContainsKey((AllocaInst)instruction))
                {
                    EmitDynamicAlloca((AllocaInst)instruction);
                }

                break;

            case Opcode.Br:
                EmitBranch((BranchInst)instruction);
                break;
            case Opcode.Switch:
                EmitSwitch((SwitchInst)instruction);
                break;
            case Opcode.IndirectBr:
                EmitIndirectBranch((IndirectBrInst)instruction);
                break;
            case Opcode.Ret:
                EmitReturn(instruction);
                break;
            case Opcode.Unreachable:
                EmitUnreachable();
                break;

            case Opcode.Store:
                EmitStore((StoreInst)instruction);
                break;
            case Opcode.Call:
                EmitCall((CallInst)instruction);
                break;
            case Opcode.Fence:
                EmitFence(((FenceInst)instruction).Ordering);
                break;
            case Opcode.AtomicRMW:
                EmitAtomicReadModifyWrite((AtomicRMWInst)instruction);
                break;
            case Opcode.AtomicCmpXchg:
                EmitCompareExchange((AtomicCmpXchgInst)instruction);
                break;

            case Opcode.Freeze when instruction.Type is StructType:
            {
                // A pair is copied element by element
                var slots = SlotsOf(instruction);
                for (int i = 0; i < slots.Length; i++)
                {
                    EmitLeaf(instruction.Operands[0], i);
                    _il.StoreLocal(slots[i]);
                }

                break;
            }

            case Opcode.Unsupported:
                throw new CompileException($"the instruction '{((UnsupportedInst)instruction).Description}' is not supported");

            default:
                // Whatever is left computes one value from its operands
                EmitComputation(instruction);
                StoreResult(instruction);
                break;
        }
    }

    /// <summary>Pushes one element of a value that is a pair (the result of an overflow intrinsic or a cmpxchg).</summary>
    private void EmitLeaf(Value value, int index)
    {
        if (value is Instruction instruction)
        {
            _il.LoadLocal(SlotsOf(instruction)[index]);
            return;
        }

        // undef, poison, zeroinitializer
        var leaf = CilTypes.Leaves(value.Type)[index];
        if (value is ConstantAggregate aggregate)
        {
            EmitValue(aggregate.Elements[index]);
            return;
        }

        EmitDefault(CilTypes.Of(leaf));
    }

    private void EmitDynamicAlloca(AllocaInst alloca)
    {
        if (_module.UsesHostAddresses)
        {
            EmitAllocaInRegion(alloca);
            return;
        }

        // The stack pointer goes down by the size, aligned; the variable is where it then points
        var stack = _module.StackPointer.Field;
        EmitLoadState(stack);
        EmitValue(alloca.Operands[0], Extension.Zero);
        EmitConvert(CilTypes.Of(alloca.Operands[0].Type), _module.PointerType, signed: false);
        EmitPointerConstant(alloca.AllocatedType.Size);
        _il.Emit(ILOpCode.Mul);
        _il.Emit(ILOpCode.Sub);
        EmitPointerConstant(-(long)Math.Max(16, alloca.Align));
        _il.Emit(ILOpCode.And);
        _il.Emit(ILOpCode.Dup);
        EmitStoreState(stack, _module.PointerType);
        StoreResult(alloca);
    }

    // ---- Control flow ----

    private void EmitReturn(Instruction instruction)
    {
        if (IsAfterTailCall(instruction))
        {
            return;
        }

        if (_part != 0)
        {
            EmitReturnFromPart(instruction);
            return;
        }

        if (HasJumps || KeepsMachineStack)
        {
            EmitReturnFromTry(instruction, HasJumps ? _jumpsReturn : _machineStackReturn);
            return;
        }

        if (instruction.Operands.Length == 1)
        {
            var attributes = _function.ReturnAttributes;
            EmitTyped(
                instruction.Operands[0],
                attributes.ZeroExtend ? Extension.Zero : attributes.SignExtend ? Extension.Sign : Extension.Any);
        }

        EmitFrameRelease();
        _il.Emit(ILOpCode.Ret);
    }

    private void EmitBranch(BranchInst branch)
    {
        var block = branch.Parent;
        if (!branch.IsConditional)
        {
            EmitEdge(block, branch.TrueTarget);
            return;
        }

        if (branch.IsOfLanding)
        {
            EmitLanding(branch, (CallInst)branch.Operands[0]);
            return;
        }

        if (!BranchesOnCondition(branch))
        {
            EmitEdge(block, branch.TrueTarget);
            return;
        }

        if (Follows(block, branch.TrueTarget) && !HasPhis(branch.FalseTarget!))
        {
            // The true target is the block that follows: one jump, to the other target where the condition does not
            // hold, in place of a jump over a jump. The true target's phis are assigned on the way that falls into it
            EmitJumpIf(branch.Operands[0], false, LabelOf(block, branch.FalseTarget!));
            EmitEdge(block, branch.TrueTarget);
            return;
        }

        if (!HasPhis(branch.TrueTarget))
        {
            EmitJumpIf(branch.Operands[0], true, LabelOf(block, branch.TrueTarget));
            EmitEdge(block, branch.FalseTarget!);
            return;
        }

        // The values of the true target's phis are assigned on the way there, apart from the way to the other target
        var whenTrue = _il.DefineLabel();
        EmitJumpIf(branch.Operands[0], true, whenTrue);
        EmitEdge(block, branch.FalseTarget!, alwaysJump: true);
        _il.MarkLabel(whenTrue);
        EmitEdge(block, branch.TrueTarget, alwaysJump: true);
    }

    /// <summary>True for a branch that goes one of two ways: its condition is computed.</summary>
    private static bool BranchesOnCondition(BranchInst branch) => branch.IsConditional && branch.TrueTarget != branch.FalseTarget;

    /// <summary>
    /// Jumps to a label where a condition is as given, and goes on where it is not. A condition that is two
    /// conditions (<see cref="HalvesOf"/>) is a jump for each: the second is not computed where the first has
    /// decided, and no truth value is made of the two only to be tested. The JIT makes no jumps of such a value
    /// itself: it sets a register by each comparison, combines the two and tests the result.
    /// </summary>
    private void EmitJumpIf(Value condition, bool when, ILLabel target)
    {
        if (HalvesOf(condition) is var (first, second, isBoth))
        {
            if (isBoth == when)
            {
                // Both have to be so (both hold, or neither does): where the first is not, the second is passed over
                var over = _il.DefineLabel();
                EmitJumpIf(first, !when, over);
                EmitJumpIf(second, when, target);
                _il.MarkLabel(over);
            }
            else
            {
                // Either is enough
                EmitJumpIf(first, when, target);
                EmitJumpIf(second, when, target);
            }

            return;
        }

        if (NegatedCondition(condition) is { } negated)
        {
            EmitJumpIf(negated, !when, target);
            return;
        }

        if (condition is ICmpInst compare && _inlined[compare.Id] && TryEmitCompareJump(compare, when, target))
        {
            return;
        }

        EmitValue(condition, Extension.Zero);
        _il.Branch(when ? ILOpCode.Brtrue : ILOpCode.Brfalse, target);
    }

    /// <summary>
    /// Jumps by a comparison that is computed in place, with the instruction that compares and jumps (and the one
    /// that jumps on a value, for a comparison with zero): no truth value is made of it to be tested, and none is
    /// turned around for a jump the other way. The JIT makes the same code of both forms; this one is shorter,
    /// by a twentieth of a kernel's CIL. False for a comparison that a helper computes (of 128 bits).
    /// </summary>
    private bool TryEmitCompareJump(ICmpInst compare, bool when, ILLabel target)
    {
        if (CilTypes.Of(compare.Operands[0].Type) is not (CilType.I4 or CilType.I8))
        {
            return false;
        }

        var predicate = when ? compare.Predicate : Opposite(compare.Predicate);
        bool isSigned = predicate is IntPredicate.Sgt or IntPredicate.Sge or IntPredicate.Slt or IntPredicate.Sle;
        var extension = isSigned ? Extension.Sign : Extension.Zero;
        Value left = compare.Operands[0], right = compare.Operands[1];
        if (predicate is IntPredicate.Eq or IntPredicate.Ne && right is ConstantInt { IsZero: true } or ConstantNull)
        {
            // Zero is what the jump on a value tests
            EmitValue(left, extension);
            _il.Branch(predicate == IntPredicate.Eq ? ILOpCode.Brfalse : ILOpCode.Brtrue, target);
            return true;
        }

        // Whether a number narrower than what holds it is less than zero is one bit of it, whatever is above: a processor tests
        // that as it is, and need not extend it first
        int bits = left.Type.IntegerBits;
        bool isAgainstZero = predicate is IntPredicate.Slt or IntPredicate.Sge && right is ConstantInt { IsZero: true };
        bool isAgainstMinusOne = predicate is IntPredicate.Sgt or IntPredicate.Sle && right is ConstantInt { SExtValue: -1 };
        if ((isAgainstZero || isAgainstMinusOne) && bits < CilTypes.BitsOf(CilTypes.Of(left.Type)))
        {
            EmitValue(left);
            EmitInteger(UInt128.One << (bits - 1), CilTypes.Of(left.Type));
            _il.Emit(ILOpCode.And);
            _il.Branch(predicate is IntPredicate.Slt or IntPredicate.Sle ? ILOpCode.Brtrue : ILOpCode.Brfalse, target);
            return true;
        }

        EmitValue(left, extension);
        EmitValue(right, extension);
        _il.Branch(
            predicate switch
            {
                IntPredicate.Eq => ILOpCode.Beq,
                IntPredicate.Ne => ILOpCode.Bne_un,
                IntPredicate.Ugt => ILOpCode.Bgt_un,
                IntPredicate.Uge => ILOpCode.Bge_un,
                IntPredicate.Ult => ILOpCode.Blt_un,
                IntPredicate.Ule => ILOpCode.Ble_un,
                IntPredicate.Sgt => ILOpCode.Bgt,
                IntPredicate.Sge => ILOpCode.Bge,
                IntPredicate.Slt => ILOpCode.Blt,
                _ => ILOpCode.Ble,
            },
            target);
        return true;
    }

    /// <summary>The comparison that holds where the given one does not.</summary>
    internal static IntPredicate Opposite(IntPredicate predicate) => predicate switch
    {
        IntPredicate.Eq => IntPredicate.Ne,
        IntPredicate.Ne => IntPredicate.Eq,
        IntPredicate.Ugt => IntPredicate.Ule,
        IntPredicate.Uge => IntPredicate.Ult,
        IntPredicate.Ult => IntPredicate.Uge,
        IntPredicate.Ule => IntPredicate.Ugt,
        IntPredicate.Sgt => IntPredicate.Sle,
        IntPredicate.Sge => IntPredicate.Slt,
        IntPredicate.Slt => IntPredicate.Sge,
        _ => IntPredicate.Sgt,
    };

    /// <summary>
    /// The two conditions that a condition is made of, and whether it holds where both do (or where either does):
    /// an <c>and</c> or an <c>or</c> of two truth values, or the <c>select</c> that is one of them. Null for a
    /// condition that is a value of its own (it is used again, or is not computed where the branch is), and where
    /// the second half has to be computed whatever the first is.
    /// </summary>
    private (Value First, Value Second, bool IsBoth)? HalvesOf(Value condition)
    {
        if (condition is not Instruction { Type: IntType { Bits: 1 } } instruction || !_inlined[instruction.Id])
        {
            return null;
        }

        var operands = instruction.Operands;
        (Value First, Value Second, bool IsBoth)? halves = instruction.Op switch
        {
            Opcode.And => (operands[0], operands[1], true),
            Opcode.Or => (operands[0], operands[1], false),

            // a ? b : false is both, and a ? true : b is either
            Opcode.Select when operands[2] is ConstantInt { IsZero: true } => (operands[0], operands[1], true),
            Opcode.Select when operands[1] is ConstantInt { IsZero: false } => (operands[0], operands[2], false),
            _ => null,
        };
        return halves is var (_, second, _) && CanBeLeftOut(second) ? halves : null;
    }

    /// <summary>What a condition is the opposite of, where it is one computed in place: <c>xor</c> with true.</summary>
    private Value? NegatedCondition(Value condition) =>
        condition is Instruction { Op: Opcode.Xor, Type: IntType { Bits: 1 } } not && _inlined[not.Id] &&
        not.Operands[1] is ConstantInt { IsZero: false }
            ? not.Operands[0]
            : null;

    /// <summary>
    /// True for a value that need not be computed where nothing reads it: what is computed in place for it changes
    /// nothing, and reads nothing that has to be read (a volatile load is an event of its own).
    /// </summary>
    private bool CanBeLeftOut(Value value)
    {
        if (value is not Instruction instruction || !_inlined[instruction.Id])
        {
            return true;
        }

        if ((EffectsOf(instruction) & Effects.Writes) != 0)
        {
            return false;
        }

        for (int i = 0; i < instruction.Operands.Length; i++)
        {
            if (!CanBeLeftOut(OperandOf(instruction, i)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasPhis(BasicBlock block) => block.Instructions[0] is PhiInst;

    /// <summary>
    /// Goes from a block to a successor: assigns the successor's phis their values for this edge, then jumps, unless
    /// the successor is the block that follows.
    /// </summary>
    private void EmitEdge(BasicBlock from, BasicBlock to, bool alwaysJump = false)
    {
        var copies = CopiesOf(from, to);
        if (IsLeft(to))
        {
            // What the function's method has too is assigned there, where the part has returned: unless what the part assigns takes
            // the local of such a value, since all that an edge assigns are the values of before
            var here = copies.FindAll(static copy => !copy.IsThere);
            var left = copies.FindAll(static copy => copy.IsThere);
            if (left.Exists(copy => copy.Source is Instruction source && here.Exists(own => own.Target == _slots[source][copy.SourceLeaf])))
            {
                (here, left) = (copies, []);
            }

            EmitCopies(here);
            _il.Branch(ILOpCode.Br, ExitTo(from, to, left));
            return;
        }

        EmitCopies(copies);
        if (alwaysJump || !Follows(from, to))
        {
            _il.Branch(ILOpCode.Br, LabelOf(from, to));
        }
    }

    /// <summary>The label a branch to a successor goes to: the successor itself, or code that assigns its phis first.</summary>
    private ILLabel EdgeLabel(BasicBlock from, BasicBlock to, List<(ILLabel Label, BasicBlock To)> stubs)
    {
        if (!HasPhis(to))
        {
            return LabelOf(from, to);
        }

        if (IsLeft(to) && CopiesOf(from, to) is var copies && copies.TrueForAll(static copy => copy.IsThere))
        {
            return ExitTo(from, to, copies);
        }

        foreach (var (label, target) in stubs)
        {
            if (target == to)
            {
                return label;
            }
        }

        var stub = _il.DefineLabel();
        stubs.Add((stub, to));
        return stub;
    }

    private void EmitEdgeStubs(BasicBlock from, List<(ILLabel Label, BasicBlock To)> stubs)
    {
        foreach (var (label, to) in stubs)
        {
            _il.MarkLabel(label);
            EmitEdge(from, to, alwaysJump: true);
        }
    }

    /// <summary>
    /// An assignment of an edge: a value to the local of a phi. In a part, whether the function's method can do it as well: it has the
    /// value, which is a constant or one that was there before the part was called.
    /// </summary>
    private readonly record struct Copy(Value Source, int SourceLeaf, int Target, PhiInst Phi, bool IsThere);

    /// <summary>What the edge from a block to a successor assigns to the successor's phis.</summary>
    private List<Copy> CopiesOf(BasicBlock from, BasicBlock to)
    {
        var copies = new List<Copy>();
        foreach (var instruction in to.Instructions)
        {
            if (instruction is not PhiInst phi)
            {
                break;
            }

            if (!IsUsed(phi))
            {
                continue;
            }

            int incoming = Array.IndexOf(phi.IncomingBlocks, from);
            if (incoming < 0)
            {
                throw new CompileException($"a phi of block {to.Index} has no value for its predecessor {from.Index}");
            }

            var source = phi.Operands[incoming];
            var slots = SlotsOf(phi);
            for (int leaf = 0; leaf < slots.Length; leaf++)
            {
                // A phi that keeps its own value needs no copy, and neither does a value that shares the phi's local
                if (source == phi || (source is Instruction held && _slots.TryGetValue(held, out int[]? heldSlots) && heldSlots[leaf] == slots[leaf]))
                {
                    continue;
                }

                copies.Add(new Copy(source, leaf, slots[leaf], phi, IsInFunctionsMethod(source)));
            }
        }

        return copies;
    }

    /// <summary>Does the copies of an edge, all at once: a phi may be the value of another phi of the same block.</summary>
    private void EmitCopies(List<Copy> copies)
    {
        // When a copy writes a local that a later copy reads (a phi that is the value of another, or two values that
        // share a local), every source is read before any target is written
        bool interferes = false;
        for (int later = 1; later < copies.Count && !interferes; later++)
        {
            if (copies[later].Source is not Instruction source || !_slots.TryGetValue(source, out int[]? slots))
            {
                continue;
            }

            int read = slots[copies[later].SourceLeaf];
            for (int earlier = 0; earlier < later; earlier++)
            {
                if (copies[earlier].Target == read)
                {
                    interferes = true;
                    break;
                }
            }
        }

        if (!interferes)
        {
            foreach (var (source, leaf, target, phi, _) in copies)
            {
                EmitCopySource(source, leaf, phi);
                _il.StoreLocal(target);
            }

            return;
        }

        foreach (var (source, leaf, _, phi, _) in copies)
        {
            EmitCopySource(source, leaf, phi);
        }

        for (int i = copies.Count - 1; i >= 0; i--)
        {
            _il.StoreLocal(copies[i].Target);
        }
    }

    private void EmitCopySource(Value source, int leaf, PhiInst phi)
    {
        if (source.Type is StructType)
        {
            EmitLeaf(source, leaf);
        }
        else if (source.Type is VectorType)
        {
            EmitVector(source, TypeOf(phi));
        }
        else
        {
            EmitValue(source);
        }
    }

    private void EmitSwitch(SwitchInst instruction)
    {
        var block = instruction.Parent;
        var stubs = new List<(ILLabel, BasicBlock)>();
        var value = instruction.Operands[0];
        var type = CilTypes.Of(value.Type);

        // The value is compared zero-extended, as the cases' constants are
        int scrutinee = NewScratch(type);
        EmitValue(value, Extension.Zero);
        _il.StoreLocal(scrutinee);
        var labels = instruction.Cases.Select(c => (c.Value.Value, Label: EdgeLabel(block, c.Target, stubs))).ToArray();
        var defaultLabel = EdgeLabel(block, instruction.DefaultTarget, stubs);
        if (type == CilType.I128)
        {
            // Of the higher words that the cases have there are few, most often one
            int lower = NewScratch(CilType.I8), higher = NewScratch(CilType.I8);
            _il.LoadLocal(scrutinee);
            Ops("Truncate128To64", CilType.I8, CilType.I128);
            _il.StoreLocal(lower);
            _il.LoadLocal(scrutinee);
            _il.LoadConstant(64);
            Ops("ShiftRight128", CilType.I128, CilType.I128, CilType.I4);
            Ops("Truncate128To64", CilType.I8, CilType.I128);
            _il.StoreLocal(higher);
            foreach (var ofOne in labels.GroupBy(static c => (ulong)(c.Value >> 64)))
            {
                var others = _il.DefineLabel();
                _il.LoadLocal(higher);
                EmitInteger(ofOne.Key, CilType.I8);
                _il.Branch(ILOpCode.Bne_un, others);
                EmitRuns(lower, CilType.I8, ofOne, ulong.MaxValue, isAlwaysACase: false);
                _il.MarkLabel(others);
            }

            _il.Branch(ILOpCode.Br, defaultLabel);
        }
        else
        {
            EmitRuns(scrutinee, type, labels, value.Type is IntType { Bits: < 64 and var bits } ? (1UL << bits) - 1 : ulong.MaxValue, instruction.IsAlwaysACase);
        }

        EmitEdgeStubs(block, stubs);

        void EmitRuns(int word, CilType ofWord, IEnumerable<(UInt128 Value, ILLabel Label)> cases, ulong greatest, bool isAlwaysACase)
        {
            // Cases that follow each other and go to one place are one run of values
            var runs = new List<SwitchRun>();
            foreach (var (number, label) in cases.OrderBy(static c => c.Value))
            {
                ulong at = (ulong)number;
                if (runs is [.., var last] && last.High + 1 == at && last.Label.Equals(label))
                {
                    runs[^1] = last with { High = at };
                }
                else
                {
                    runs.Add(new SwitchRun(at, at, label));
                }
            }

            EmitSwitchRuns(word, ofWord, runs, 0, runs.Count, 0, greatest, defaultLabel, isAlwaysACase);
            _il.Branch(ILOpCode.Br, defaultLabel);
        }
    }

    /// <summary>Values that follow each other, and where a <c>switch</c> goes with any of them.</summary>
    private readonly record struct SwitchRun(ulong Low, ulong High, ILLabel Label);

    /// <summary>
    /// How many runs of values a jump table is made for. It is a comparison, a load and a jump to an address, nine instructions on Arm64
    /// and seven on x64, and its jump has one prediction for all ways. Up to there comparisons that halve what is left are fewer:
    /// LLVM makes a table on AArch64 from as many on.
    /// </summary>
    private const int LeastOfTable = 10;

    /// <summary>
    /// Emits the dispatch for some of a switch's runs: a jump table where they are many and dense, comparisons where they are few, and
    /// otherwise a comparison that halves them. A value that is in none falls through. (<paramref name="least"/> and
    /// <paramref name="greatest"/> are what the comparisons before leave of the value.)
    /// </summary>
    private void EmitSwitchRuns(int scrutinee, CilType type, List<SwitchRun> runs, int from, int to, ulong least, ulong greatest, ILLabel defaultLabel, bool isAlwaysACase)
    {
        int count = to - from;
        if (count == 0)
        {
            return;
        }

        ulong low = runs[from].Low, high = runs[to - 1].High;
        ulong span = high - low;
        ulong values = 0;
        for (int i = from; i < to; i++)
        {
            values += runs[i].High - runs[i].Low + 1;
        }

        if (count >= LeastOfTable && span < values * 4 + 8)
        {
            var targets = new ILLabel[span + 1];
            Array.Fill(targets, defaultLabel);
            for (int i = from; i < to; i++)
            {
                Array.Fill(targets, runs[i].Label, (int)(runs[i].Low - low), (int)(runs[i].High - runs[i].Low + 1));
            }

            _il.LoadLocal(scrutinee);
            EmitInteger(low, type);
            _il.Emit(ILOpCode.Sub);
            if (type == CilType.I8)
            {
                // The table is indexed by 32 bits: a value far outside it must not wrap into it
                int index = NewScratch(CilType.I8);
                var outside = _il.DefineLabel();
                _il.StoreLocal(index);
                _il.LoadLocal(index);
                _il.LoadConstant((long)span);
                _il.Branch(ILOpCode.Bgt_un, outside);
                _il.LoadLocal(index);
                _il.Emit(ILOpCode.Conv_i4);
                _il.Switch(targets);
                _il.MarkLabel(outside);
            }
            else
            {
                _il.Switch(targets);
            }

            return;
        }

        if (count <= 3)
        {
            for (int i = from; i < to; i++)
            {
                var (first, last, label) = runs[i];
                if ((first == least && last == greatest) || (isAlwaysACase && i == to - 1))
                {
                    _il.Branch(ILOpCode.Br, label);
                    return;
                }

                _il.LoadLocal(scrutinee);
                if (first == last)
                {
                    EmitInteger(first, type);
                    _il.Branch(ILOpCode.Beq, label);
                }
                else if (last == greatest)
                {
                    EmitInteger(first, type);
                    _il.Branch(ILOpCode.Bge_un, label);
                }
                else
                {
                    if (first != least)
                    {
                        EmitInteger(first, type);
                        _il.Emit(ILOpCode.Sub);
                    }

                    EmitInteger(first != least ? last - first : last, type);
                    _il.Branch(ILOpCode.Ble_un, label);
                }

                // (what is left begins behind this one, if nothing is before it)
                least = first == least ? last + 1 : least;
            }

            return;
        }

        int middle = from + (count / 2);
        var upper = _il.DefineLabel();
        var done = _il.DefineLabel();
        _il.LoadLocal(scrutinee);
        EmitInteger(runs[middle].Low, type);
        _il.Branch(ILOpCode.Bge_un, upper);
        EmitSwitchRuns(scrutinee, type, runs, from, middle, least, runs[middle].Low - 1, defaultLabel, isAlwaysACase);
        _il.Branch(ILOpCode.Br, done);
        _il.MarkLabel(upper);
        EmitSwitchRuns(scrutinee, type, runs, middle, to, runs[middle].Low, greatest, defaultLabel, isAlwaysACase);
        _il.MarkLabel(done);
    }

    private void EmitIndirectBranch(IndirectBrInst instruction)
    {
        // The address of a block is its number in the function (BasicBlock.Number): a jump table finds it, as long as there are
        // no gaps. A block that has none cannot be jumped to
        var block = instruction.Parent;
        var stubs = new List<(ILLabel, BasicBlock)>();
        var destinations = instruction.Destinations.Where(static destination => destination.Number > 0).ToArray();
        var elsewhere = _il.DefineLabel();
        EmitValue(instruction.Operands[0]);
        if (destinations.Length > 0)
        {
            var targets = new ILLabel[destinations.Max(static destination => destination.Number) + 1];
            Array.Fill(targets, elsewhere);
            foreach (var destination in destinations)
            {
                targets[destination.Number] = EdgeLabel(block, destination, stubs);
            }

            EmitConvert(_module.PointerType, CilType.I4, signed: false);
            _il.Switch(targets);
        }
        else
        {
            _il.Emit(ILOpCode.Pop);
        }

        _il.MarkLabel(elsewhere);
        EmitUnreachable();
        EmitEdgeStubs(block, stubs);
    }
}
