using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What a function in machine code is translated with that is not of the function itself.</summary>
internal interface ILiftingContext
{
    /// <summary>
    /// Whether what is not translated is an illegal instruction when the program comes to it, in place of an error of the
    /// compiler's.
    /// </summary>
    bool MissingTraps { get; }

    /// <summary>Whether any function may have memory of its own, which does not lie on the machine's stack.</summary>
    bool HasFrames { get; }

    /// <summary>The function by a name that LLVM or the compiler gives a meaning to.</summary>
    Function Builtin(string name, FunctionType type);

    /// <summary>
    /// The value that stands for what the code of an object takes the address of (without the distance from it): a place in
    /// the code is to be a function then.
    /// </summary>
    Constant AddressOf(MachineCodeObject source, Reference reference);

    /// <summary>What a branch leads to that leaves the function.</summary>
    Callee CalleeOf(MachineCodeObject source, Reference? reference);

    /// <summary>
    /// Whether a call may come back, as far as that is known before what it calls is translated. A compiler writes nothing
    /// after one that does not, and what is there is of something else.
    /// </summary>
    bool ComesBack(MachineCodeObject source, Reference? called);

    /// <summary>
    /// A function that calls one of C with the registers and the stack that it is given, a block and a number, for a caller
    /// that can have no memory of its own for it.
    /// </summary>
    Function BridgeTo(Callee.OfC callee);

    /// <summary>The function that calls whatever a pointer is: with a block of registers, and the pointer as a number.</summary>
    Function PointerCall { get; }

    /// <summary>
    /// The function that has the program find out whether its processor has instructions for ciphers: it takes the position
    /// of the machine's stack, or 0 where that is known, and comes back if there are.
    /// </summary>
    Function CheckOf(CipherInstructions instructions);

    /// <summary>The function that tells the program of a signal which the processor would raise, where it has one.</summary>
    Function? Fault { get; }

    /// <summary>The function that does a system call: with its number and six arguments.</summary>
    Function SystemCall { get; }

    /// <summary>
    /// The function that does an exclusive store of a number of bits where it does not show when the code is translated whether
    /// the load before it was from the same address: it takes the address, that of the load, the value of the load, and the one
    /// to be stored, and gives whether it was not stored.
    /// </summary>
    Function StoreWhereReserved(int bits);

    /// <summary>Notes that a jump or a call goes by an element of a table, which need not be there for it any more.</summary>
    void NoteTable(ElfSection section, long offset, bool isOfCall);

    /// <summary>
    /// Notes that a jump by a table goes by distances from a place in the code. Whoever has the address of it has it for this
    /// jump, whatever else the register with it is handed to.
    /// </summary>
    void NoteBase(CodePlace place);

    /// <summary>
    /// Notes what a function that was translated hands to others in the block of registers: what it takes when it begins, what
    /// it gives when it returns, and its calls.
    /// </summary>
    void NotePassed(Function function, IEnumerable<(int Register, Instruction Value)> taken, IEnumerable<(int Register, Instruction Store)> given, IEnumerable<CallWithRegisters> calls);

    /// <summary>Notes that a function has an instruction which the processor lacks that is presented to the program.</summary>
    void NoteLacking(string function, string features);
}

/// <summary>
/// Translates a function in machine code into one of the IR, in which registers are values and nothing in memory. One that
/// C calls has the type that C gives it: the arguments are what the registers have at first, and the result is what they
/// have at a return. One that machine code calls takes the registers (<see cref="Function.TakesRegisters"/>).
/// </summary>
internal sealed partial class FunctionLifter
{
    private const int LinkRegister = Registers.LinkRegister, ZeroRegister = 31, GeneralRegisters = 31;

    private const int IllegalInstruction = 4, IllegalEncoding = 1;

    private readonly ILiftingContext _context;
    private readonly MachineCodeObject _source;
    private readonly CodeGraph _graph;
    private readonly Function _function;
    private readonly List<PassedScalar>? _result;

    /// <summary>A variable for a result for which there are not enough registers, and where the scalars are in it.</summary>
    private (Value Place, List<(int[] Path, IRType Type, long Offset)> Scalars)? _resultInMemory;
    private readonly Registers _registers;
    private readonly InstructionBuilder _build;
    private readonly BasicBlock _entry;
    private readonly BasicBlock[] _blocks;
    private readonly Findings _findings;
    private readonly Dictionary<CodeBlock, BasicBlock> _blockOf;

    /// <summary>For each block that ends with a call by a table, the blocks with a call of one function each.</summary>
    private readonly Dictionary<CodeBlock, (CodePlace Place, BasicBlock Block)[]> _callsOf = [];

    /// <summary>What the flags were set from, by each of the values that they have.</summary>
    private readonly Dictionary<Value, FlagSource> _flagSources = new(ReferenceEqualityComparer.Instance);

    /// <summary>What the start of a page is of, or a number of 64 bits of which a part is there (<c>FunctionLifter.Addresses.cs</c>).</summary>
    private readonly Dictionary<Value, PartOfAddress> _parts = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether nothing in the function is what is not translated.</summary>
    private bool _isComplete = true;

    // Of the instruction that is translated: where it is, and its relocation until that has been taken into account
    private CodePlace _place;
    private ElfRelocation? _relocation;

    /// <summary>The values that turned out to be others (<see cref="Registers.Finish"/>).</summary>
    private readonly Dictionary<Value, Value> _replaced = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a first translation of a function shows that the second goes by.</summary>
    /// <param name="JoinsNothing">The places where all that lead there have the same in a register (<see cref="Registers"/>).</param>
    /// <param name="Stack">What the function does with the machine's stack; null for the first, which is to show it.</param>
    /// <param name="Problems">What is not translated and shows only when all of the function is looked at.</param>
    private sealed record Findings(IReadOnlySet<(int Block, int Register)> JoinsNothing, StackUse? Stack, IReadOnlyDictionary<CodePlace, (string Text, string? Note)> Problems)
    {
        public static readonly Findings None = new(new HashSet<(int, int)>(), Stack: null, new Dictionary<CodePlace, (string, string?)>());
    }

    private FunctionLifter(
        ILiftingContext context, MachineCodeObject source, CodeGraph graph, Function function, IReadOnlyDictionary<RegisterAt, Reference?> expected, IReadOnlySet<RegisterAt> doubted, Findings findings)
    {
        (_context, _source, _graph, _function, _expected, _doubted, _findings) = (context, source, graph, function, expected, doubted, findings);
        _result = CallingConvention.Result(function.FunctionType.Return);
        _build = new InstructionBuilder(context.Builtin);
        _checkedBefore = FindChecks(graph, FindFirst(graph));

        // The function's first block is one that nothing leads back to
        _entry = function.AddBlock(new BasicBlock { Type = IRTypes.Label });
        _blocks = [.. graph.Blocks.Select(_ => new BasicBlock { Type = IRTypes.Label })];
        _blockOf = graph.Blocks.Zip(_blocks).ToDictionary(static pair => pair.First, static pair => pair.Second);
        foreach (int i in Enumerable.Range(0, _blocks.Length).OrderBy(i => graph.Blocks[i].Start.Section.Index).ThenBy(i => graph.Blocks[i].Start.Offset))
        {
            function.AddBlock(_blocks[i]);
        }

        foreach (var block in graph.Blocks)
        {
            if (block.Callees.Count > 0)
            {
                _callsOf.Add(block, [.. block.Callees.Select(place => (place, function.AddBlock(new BasicBlock { Type = IRTypes.Label })))]);
            }
        }

        // (in the order in which they are written, so that the first of them is written before the block)
        var predecessors = new Dictionary<BasicBlock, List<BasicBlock>> { [_entry] = [] };
        foreach (var block in _blocks)
        {
            predecessors.Add(block, []);
        }

        predecessors[_blocks[0]].Add(_entry);
        for (int i = 0; i < _blocks.Length; i++)
        {
            BasicBlock[] ends = [_blocks[i]];
            if (_callsOf.TryGetValue(graph.Blocks[i], out var calls))
            {
                ends = [.. calls.Select(static call => call.Block)];
                Array.ForEach(ends, call => predecessors.Add(call, [_blocks[i]]));
            }

            foreach (var next in graph.Blocks[i].Followers)
            {
                predecessors[_blockOf[next]].AddRange(ends);
            }
        }

        _registers = new Registers(predecessors.ToDictionary(static p => p.Key, static p => p.Value.ToArray()), findings.JoinsNothing);
    }

    /// <summary>Translates the function at a place.</summary>
    /// <param name="function">The function, which gets the content.</param>
    /// <returns>What those that call it are to know, for one that takes the registers.</returns>
    public static CallSummary Lift(ILiftingContext context, MachineCodeObject source, CodePlace entry, Function function)
    {
        // Where a jump goes shows once the function is translated, and there may be more of it then
        Dictionary<CodePlace, List<CodePlace>> jumps = [], calls = [];
        HashSet<CodePlace> callsOfAny = [], parts = [], lastCalls = [], settled = [];
        Dictionary<RegisterAt, Reference?> expected = [];
        HashSet<RegisterAt> doubted = [];
        var graph = Follow();
        var findings = Findings.None;
        while (true)
        {
            function.Blocks.Clear();
            var lifter = new FunctionLifter(context, source, graph, function, expected, doubted, findings);
            var found = lifter.Run(() => lifter.FindJumps(jumps, expected, settled) | lifter.FindCallees(calls, callsOfAny));
            bool isMistaken = lifter._mistakenCalls.Count > 0 || !lastCalls.IsSupersetOf(lifter._lastCalls) || lifter._doubts.Count > 0;
            if (isMistaken)
            {
                // (what else was found may be so only with these calls, with the code after those that do not come back, or
                // with one address where there are several)
                callsOfAny.UnionWith(lifter._mistakenCalls);
                lastCalls.UnionWith(lifter._lastCalls);
                doubted.UnionWith(lifter._doubts);
                jumps.Clear();
                calls.Clear();
                expected.Clear();
                settled.Clear();
            }

            if (isMistaken || lifter._isMore)
            {
                (graph, findings) = (Follow(), Findings.None);
                continue;
            }

            // (Registers says why twice, and why it may be more often)
            var mistaken = lifter._registers.Mistaken;
            if (ReferenceEquals(findings, Findings.None))
            {
                findings = found;
            }
            else if (mistaken.Count > 0 || found.Stack > findings.Stack || !found.Problems.Keys.All(findings.Problems.ContainsKey))
            {
                // (it ends: each time less is taken for granted)
                findings = new Findings(
                    findings.JoinsNothing.Except(mistaken).ToHashSet(),
                    found.Stack > findings.Stack ? found.Stack : findings.Stack,
                    findings.Problems.UnionBy(found.Problems, static problem => problem.Key).ToDictionary());
            }
            else if (lifter._fewer.Count > 0)
            {
                // (how far a table goes showed only once more was known of the number of the element: it ends, since each time
                // there are fewer)
                foreach (var (place, places) in lifter._fewer)
                {
                    jumps[place] = places;
                    settled.Add(place);
                }

                (graph, findings) = (Follow(), Findings.None);
            }
            else if (lifter.FindParts(parts))
            {
                (graph, findings) = (Follow(), Findings.None);
            }
            else
            {
                WaitingLoops.KeepLoads(function, lifter._block, lifter._ownFrame);
                lifter._elements.ForEach(element => context.NoteTable(element.Section, element.Offset, element.IsOfCall));
                foreach (var place in lifter._bases)
                {
                    context.NoteBase(place);
                }

                context.NotePassed(function, lifter.Taken(), lifter._given.Select(static given => (given.Register, given.Store)), lifter._calls);
                return lifter.Summary();
            }
        }

        CodeGraph Follow() => CodeGraph.Of(
            source, entry, jumps, calls, parts, (at, call) => !lastCalls.Contains(at) && context.ComesBack(source, source.ReferenceOf(at, call)));
    }

    /// <param name="findMore">Looks for more of the function, once all of it is there and before anything of it is changed.</param>
    private Findings Run(Func<bool> findMore)
    {
        _build.Block = _entry;
        _place = _graph.Blocks[0].Start;
        if (_function.TakesRegisters)
        {
            TakeRegisters();
        }
        else
        {
            ReadArguments();
        }

        CheckFor(_checkedBefore[0]);
        _build.Branch(_blocks[0]);
        for (int i = 0; i < _blocks.Length; i++)
        {
            var block = _graph.Blocks[i];
            _build.Block = _blocks[i];
            _checked = _checkedBefore[i];
            for (int n = 0; n < block.Instructions.Count; n++)
            {
                _place = block.PlaceOf(n);
                _relocation = _source.RelocationAt(_place);
                if (_findings.Problems.TryGetValue(_place, out var problem))
                {
                    Missing(problem.Text, problem.Note);
                }

                Translate(block.Instructions[n], block);
                if (_relocation is { } left)
                {
                    Missing($"machine code with a relocation of a kind that is not supported ({NameOf(left.Type)})");
                }
            }

            if (block.Targets.Count == 0 && block.Callees.Count == 0 && _blocks[i].Instructions is not [.., { IsTerminator: true }])
            {
                Leave(block);
            }
        }

        GiveRegisters();
        var joinNothing = _registers.Finish(_replaced);
        _doubts = FindDoubted();
        _isMore = findMore();
        JumpWithin();
        TakeFrame();
        DropWhatIsKept();
        CleanUp();
        return new Findings(joinNothing, _stackUse, FindProblems());
    }

    /// <summary>What stands for a value, once all of the function is translated.</summary>
    private Value Known(Value value)
    {
        value = Registers.Replaced(value, _replaced);
        return _guess == Guess.None ? value : BeforeCalls(value);
    }

    /// <summary>The name of a relocation as a message has it.</summary>
    internal static string NameOf(ElfRelocationType type) => Enum.IsDefined(type) ? $"R_AARCH64_{type}" : $"number {(uint)type}";

    /// <summary>Ends a block that its last instruction does not end: the code goes on after it, or there is none.</summary>
    private void Leave(CodeBlock block)
    {
        if (block.Next is { } next)
        {
            _build.Branch(_blockOf[next]);
        }
        else
        {
            _build.Trap();
        }
    }

    // ---- What C gives and takes ----

    private void ReadArguments()
    {
        for (int register = 0; register < Registers.Count; register++)
        {
            _registers.Begin(_entry, register, InstructionBuilder.Undefined(Registers.TypeOf(register)));
        }

        _registers.Begin(_entry, LinkRegister, s_wayBack);
        BeginWithoutReservation();
        if (_result is null && CallingConvention.ResultInMemory(_function.FunctionType.Return) is { } scalars)
        {
            var type = _function.FunctionType.Return;
            _resultInMemory = (InstructionBuilder.Allocate(_entry, type, type.Align), scalars);
            _registers.Begin(_entry, CallingConvention.StructResultRegister, _build.NumberOf(_resultInMemory.Value.Place));
        }
        else if (_result is null)
        {
            Missing($"a result of type {_function.FunctionType.Return} from machine code");
        }

        var arguments = CallingConvention.Take(_build, _function.FunctionType, _function.Arguments);
        if (arguments.Problem is not null)
        {
            Missing(arguments.Problem);
        }

        foreach (var (register, value) in arguments.InRegisters)
        {
            _registers.Begin(_entry, register, value);
        }

        EnterStack(arguments.OnStack, arguments.StackSize);
    }

    private void Return()
    {
        if (_function.TakesRegisters)
        {
            _returns.Add(_build.Block);
            _build.Return(null);
            return;
        }

        if (_resultInMemory is var (place, scalars))
        {
            Value result = InstructionBuilder.Undefined(_function.FunctionType.Return);
            foreach (var (path, type, offset) in scalars)
            {
                result = _build.InsertLeaf(result, _build.Load(type, _build.Step(place, offset)), path);
            }

            _build.Return(result);
            return;
        }

        if (_result is null or [])
        {
            _build.Return(_function.FunctionType.Return.IsVoid ? null : InstructionBuilder.Undefined(_function.FunctionType.Return));
            return;
        }

        _build.Return(CallingConvention.Give(_build, _function.FunctionType.Return, _result, Read64));
    }

    // ---- What is not translated ----

    /// <summary>Puts something in the function that the compiler tells is not translated, with the place where it is.</summary>
    /// <param name="description">What it is, the same for all of a kind.</param>
    /// <param name="note">What there is to say of this one.</param>
    private void Missing(string description, string? note = null)
    {
        _isComplete = false;
        if (_context.MissingTraps)
        {
            _build.Call("llvm.trap", IRTypes.Void);
        }
        else
        {
            _build.Unsupported(description, _source.Describe(_place), note);
        }
    }

    /// <summary>
    /// An instruction that the processor does not have, or none at all. A program may have asked for the signal, to find out
    /// what the processor has: then it goes on where that is handled, and never here.
    /// </summary>
    private void Illegal()
    {
        if (_context.Fault is not null)
        {
            SetStack();
        }

        EndIllegally(_build, _context.Fault);
    }

    /// <summary>
    /// Ends a block by telling the program of an illegal instruction, and whoever runs it where nothing in it takes that: it has
    /// not asked for the signal, or has for others only.
    /// </summary>
    internal static void EndIllegally(InstructionBuilder build, Function? fault)
    {
        if (fault is not null)
        {
            build.Call(fault, fault.FunctionType, [], [InstructionBuilder.Constant(IRTypes.I32, IllegalInstruction), InstructionBuilder.Constant(IRTypes.I32, IllegalEncoding)]);
        }

        build.Call(MachineCodeFunctions.Illegal, IRTypes.Void);
        build.Append(new Instruction { Op = Opcode.Unreachable, Type = IRTypes.Void });
    }

    private void Missing(A64Instruction instruction) =>
        Missing($"machine code that is not translated yet: {instruction.Mnemonic} ({instruction.Encoding})");

    // ---- Registers ----

    /// <summary>What a general register has, or zero for the number 31 (<c>xzr</c>).</summary>
    private Value Read64(uint register) => register == ZeroRegister ? InstructionBuilder.Constant(IRTypes.I64, 0) : _registers.Read(_build.Block, (int)register);

    private Value Read64(int register) => Read64((uint)register);

    /// <summary>All of a register, or its lower half (<c>w0</c>).</summary>
    private Value Read(uint register, bool is64Bit) => is64Bit ? Read64(register) : _build.Truncate(Read64(register), IRTypes.I32);

    /// <summary>The register of an instruction for which 31 is the stack pointer.</summary>
    private Value ReadOrStack(uint register, bool is64Bit = true)
    {
        if (register != ZeroRegister)
        {
            return Read(register, is64Bit);
        }

        var stack = ReadStack();
        return is64Bit ? stack : _build.Truncate(stack, IRTypes.I32);
    }

    /// <summary>Writes a register. What is narrower is zero above; what is written to the number 31 is lost.</summary>
    private void Write(uint register, Value value)
    {
        if (register != ZeroRegister)
        {
            _registers.Write(_build.Block, (int)register, _build.ZeroExtend(value, IRTypes.I64));
        }
    }

    /// <summary>Writes the register of an instruction for which 31 is the stack pointer.</summary>
    private void WriteOrStack(uint register, Value value)
    {
        if (register == ZeroRegister)
        {
            WriteStack(_build.ZeroExtend(value, IRTypes.I64));
        }
        else
        {
            Write(register, value);
        }
    }

    // ---- Flags ----

    private void SetFlags(FlagSource source, Value negative, Value zero, Value carry, Value overflow)
    {
        source.Flags = [negative, zero, carry, overflow];
        for (int i = 0; i < source.Flags.Length; i++)
        {
            _registers.Write(_build.Block, Registers.Negative + i, source.Flags[i]);
            _flagSources[source.Flags[i]] = source;
        }
    }

    /// <summary>The truth of a condition, by its number.</summary>
    private Value Condition(uint condition)
    {
        var numbers = FlagSource.FlagsOf(condition);
        var flags = new Value[numbers.Length];
        for (int i = 0; i < flags.Length; i++)
        {
            flags[i] = _registers.Read(_build.Block, numbers[i]);
        }

        // (one that was set by another instruction since makes them the flags of neither)
        if (flags.Length > 0 && _flagSources.TryGetValue(flags[0], out var source))
        {
            bool isOfOne = true;
            for (int i = 0; i < flags.Length; i++)
            {
                isOfOne &= ReferenceEquals(source.Flags[numbers[i] - Registers.Negative], flags[i]);
            }

            if (isOfOne && source.Evaluate(_build, condition) is { } truth)
            {
                return truth;
            }
        }

        return FlagSource.Compute(_build, condition, flags);
    }

    // ---- Instructions ----

    private void Translate(A64Instruction instruction, CodeBlock block)
    {
        if (!A64Processor.Has(instruction))
        {
            if (instruction.Encoding is not (A64Encoding.None or A64Encoding.UDF_only_perm_undef))
            {
                _context.NoteLacking(_function.Name!, A64Processor.RequirementOf(instruction));
            }

            // (whatever address was to be put into it)
            _relocation = null;
            Illegal();
            return;
        }

        CheckFor(CiphersOf(instruction));
        switch (instruction.Group)
        {
            case A64Group.addsub_imm:
                AddImmediate(instruction);
                break;
            case A64Group.addsub_shift:
                AddShifted(instruction);
                break;
            case A64Group.addsub_ext:
                AddExtended(instruction);
                break;
            case A64Group.addsub_carry:
                AddWithCarry(instruction);
                break;
            case A64Group.log_imm:
                LogicImmediate(instruction);
                break;
            case A64Group.log_shift:
                LogicShifted(instruction);
                break;
            case A64Group.movewide:
                MoveWide(instruction);
                break;
            case A64Group.bitfield:
                MoveBits(instruction);
                break;
            case A64Group.extract:
            {
                // (of one register it is a rotation, which the compiler knows by both values being one)
                Value upper = Read(instruction.Rn, instruction.sf != 0), lower = instruction.Rm == instruction.Rn ? upper : Read(instruction.Rm, instruction.sf != 0);
                Write(instruction.Rd, _build.RotateRight(upper, lower, InstructionBuilder.Constant(TypeOf(instruction), instruction.imms)));
                break;
            }

            case A64Group.condsel:
                Select(instruction);
                break;
            case A64Group.condcmp_imm:
                CompareWhere(instruction, InstructionBuilder.Constant(TypeOf(instruction), instruction.imm5));
                break;
            case A64Group.condcmp_reg:
                CompareWhere(instruction, Read(instruction.Rm, instruction.sf != 0));
                break;
            case A64Group.dp_1src:
                ComputeOfOne(instruction);
                break;
            case A64Group.dp_2src:
                ComputeOfTwo(instruction);
                break;
            case A64Group.dp_3src:
                MultiplyAndAdd(instruction);
                break;
            case A64Group.pcreladdr:
                AddressFromHere(instruction);
                break;
            case A64Group.loadlit:
                LoadLiteral(instruction);
                break;
            case A64Group.ldst_pos or A64Group.ldst_unscaled or A64Group.ldst_unpriv or A64Group.ldst_immpre or A64Group.ldst_immpost or A64Group.ldst_regoff:
                Transfer(instruction);
                break;
            case A64Group.ldstpair_off or A64Group.ldstpair_pre or A64Group.ldstpair_post or A64Group.ldstnapair_offs:
                TransferPair(instruction);
                break;
            case A64Group.ldstord:
                TransferInOrder(instruction);
                break;
            case A64Group.ldstexclr:
                TransferExclusively(instruction);
                break;
            case A64Group.ldstexclp:
                TransferPairExclusively(instruction);
                break;
            case A64Group.comswap:
                CompareAndSwap(instruction);
                break;
            case A64Group.comswappr:
                CompareAndSwapPair(instruction);
                break;
            case A64Group.memop:
                ChangeInMemory(instruction);
                break;
            case A64Group.asisdlse or A64Group.asisdlsep:
                TransferStructures(instruction);
                break;
            case A64Group.asisdlso or A64Group.asisdlsop:
                TransferElements(instruction);
                break;
            case A64Group.asimdsame or A64Group.asisdsame when IsOfPoints(instruction):
            case A64Group.asimdsamefp16 or A64Group.asisdsamefp16:
                ComputePoints(instruction);
                break;
            case A64Group.asimdmisc or A64Group.asisdmisc when IsOfPoints(instruction):
            case A64Group.asimdmiscfp16 or A64Group.asisdmiscfp16:
                ComputePointsOfOne(instruction);
                break;
            case A64Group.asimdelem or A64Group.asisdelem when IsOfPoints(instruction):
                ComputePointsWithElement(instruction);
                break;
            case A64Group.asimdshf or A64Group.asisdshf when IsOfPoints(instruction):
                ConvertWithDigits(instruction);
                break;
            case A64Group.asimdall or A64Group.asisdpair when IsOfPoints(instruction):
                ReducePoints(instruction);
                break;
            case A64Group.asimdsame or A64Group.asisdsame:
                ComputeVector(instruction);
                break;
            case A64Group.asimdmisc or A64Group.asisdmisc:
                ComputeVectorOfOne(instruction);
                break;
            case A64Group.asimdsame2 or A64Group.asisdsame2:
                ComputeWithSum(instruction);
                break;
            case A64Group.asimddiff or A64Group.asisddiff:
                ComputeOtherWidth(instruction);
                break;
            case A64Group.asimdelem or A64Group.asisdelem:
                ComputeWithElement(instruction);
                break;
            case A64Group.asimdshf or A64Group.asisdshf:
                ShiftVector(instruction);
                break;
            case A64Group.asimdall or A64Group.asisdpair:
                ReduceVector(instruction);
                break;
            case A64Group.asimdtbl:
                LookUp(instruction);
                break;
            case A64Group.asimdext:
                Extract(instruction);
                break;
            case A64Group.asimdperm:
                Permute(instruction);
                break;
            case A64Group.asimdins or A64Group.asisdone:
                MoveElement(instruction);
                break;
            case A64Group.asimdimm:
                VectorImmediate(instruction);
                break;
            case A64Group.cryptoaes or A64Group.cryptosha2 or A64Group.cryptosha3:
                Encipher(instruction);
                break;
            case A64Group.floatdp1:
                ComputeNumberOfOne(instruction);
                break;
            case A64Group.floatdp2:
                ComputeNumberOfTwo(instruction);
                break;
            case A64Group.floatdp3:
                MultiplyAndAddNumbers(instruction);
                break;
            case A64Group.floatimm:
                WriteVector(instruction.Rd, InstructionBuilder.PointOf(TypeOfPoint(instruction), PointOf(instruction.imm8, TypeOfPoint(instruction).Bits))!);
                break;
            case A64Group.floatcmp:
                CompareNumbers(instruction);
                break;
            case A64Group.floatccmp:
                CompareNumbersWhere(instruction);
                break;
            case A64Group.floatsel:
                SelectNumber(instruction);
                break;
            case A64Group.float2int:
                MoveBetweenKinds(instruction);
                break;
            case A64Group.float2fix:
                ConvertBetweenKinds(instruction, digits: 64 - (int)instruction.scale);
                break;
            case A64Group.branch_imm or A64Group.branch_reg or A64Group.condbranch or A64Group.compbranch or A64Group.testbranch:
                Branch(instruction, block);
                break;
            case A64Group.exception:
                AskTheSystem(instruction);
                break;
            case A64Group.hints:
                Hint(instruction);
                break;
            case A64Group.barriers:
                Barrier(instruction);
                break;
            case A64Group.systemmove:
                MoveSystemRegister(instruction);
                break;
            case A64Group.systeminstrs:
                OperateSystem(instruction);
                break;
            default:
                Missing(instruction);
                break;
        }
    }

    private static IntType TypeOf(A64Instruction instruction) => instruction.sf != 0 ? IRTypes.I64 : IRTypes.I32;

    private void Branch(A64Instruction instruction, CodeBlock block)
    {
        if (instruction.Group == A64Group.branch_reg)
        {
            switch (instruction.Encoding)
            {
                case A64Encoding.BLR_64_branch_reg:
                    CallThrough(Read64(instruction.Rn), block);
                    break;
                case A64Encoding.BR_64_branch_reg or A64Encoding.RET_64R_branch_reg:
                    Jump(instruction, block);
                    break;
                default:
                    Missing(instruction);
                    break;
            }

            return;
        }

        if (_relocation is { Type: ElfRelocationType.CALL26 or ElfRelocationType.JUMP26 or ElfRelocationType.CONDBR19 or ElfRelocationType.TSTBR14 })
        {
            _relocation = null;
        }

        if (instruction.Encoding == A64Encoding.BL_only_branch_imm)
        {
            Call(_context.CalleeOf(_source, _source.ReferenceOf(_place, instruction)));
            return;
        }

        if (block.Target is null)
        {
            LeaveFor(instruction, block);
            return;
        }

        var target = _blockOf[block.Target];
        if (block.Next is null || block.Next == block.Target)
        {
            _build.Branch(target);
            return;
        }

        _build.Branch(ConditionOf(instruction), target, _blockOf[block.Next]);
    }

    /// <summary>When a branch that has a condition is taken.</summary>
    private Value ConditionOf(A64Instruction instruction)
    {
        switch (instruction.Group)
        {
            case A64Group.condbranch:
                return Condition(instruction.cond);

            case A64Group.compbranch:
            {
                var value = Read(instruction.Rt, instruction.sf != 0);
                return _build.Compare(instruction.op == 0 ? IntPredicate.Eq : IntPredicate.Ne, value, InstructionBuilder.Constant(value.Type, 0));
            }

            default:
            {
                int bit = (int)((instruction.b5 << 5) | instruction.b40);
                return BitIs(Read(instruction.Rt, is64Bit: bit >= 32), bit, instruction.op != 0);
            }
        }
    }

    /// <summary>Whether one bit of a number is what it is asked for.</summary>
    private Value BitIs(Value value, int bit, bool isSet)
    {
        // (the highest is the sign)
        var zero = InstructionBuilder.Constant(value.Type, 0);
        return bit == value.Type.IntegerBits - 1
            ? _build.Compare(isSet ? IntPredicate.Slt : IntPredicate.Sge, value, zero)
            : _build.Compare(isSet ? IntPredicate.Ne : IntPredicate.Eq, _build.And(value, InstructionBuilder.Constant(value.Type, UInt128.One << bit)), zero);
    }

    // ---- The end ----

    /// <summary>
    /// Puts the values that stand for others in their places, and takes out what nothing uses: most flags, the upper halves
    /// of registers.
    /// </summary>
    private void CleanUp()
    {
        foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
        {
            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                instruction.Operands[i] = Known(instruction.Operands[i]);
            }
        }

        UnusedInstructions.Drop(_function, _dropped);
    }
}
