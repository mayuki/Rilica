using System.Buffers.Binary;
using System.Reflection.Metadata;

namespace Rilica.Compiler.Emit;

/// <summary>A place in a method's code that branches go to.</summary>
internal readonly record struct ILLabel(int Id);

/// <summary>
/// What the JIT counts of a method's code before it decides whether to optimize the method: the instructions, those
/// of them that name a local or an argument, and the blocks. And how many locals it makes, by an estimate, for the
/// helpers that it inlines into it (<see cref="MethodLimits.Locals"/>).
/// </summary>
internal readonly record struct ILMeasure(int Instructions, int LocalReferences, int Blocks, int Temporaries = 0)
{
    public static ILMeasure operator +(ILMeasure a, ILMeasure b) =>
        new(a.Instructions + b.Instructions, a.LocalReferences + b.LocalReferences, a.Blocks + b.Blocks, a.Temporaries + b.Temporaries);

    public static ILMeasure operator -(ILMeasure a, ILMeasure b) =>
        new(a.Instructions - b.Instructions, a.LocalReferences - b.LocalReferences, a.Blocks - b.Blocks, a.Temporaries - b.Temporaries);
}

/// <summary>The code of a method, assembled.</summary>
/// <param name="Marks">The offsets in the code of the places that were marked (<see cref="ILBuilder.Mark"/>), in the order of the code.</param>
/// <param name="Regions">The code that has code of its own for how it is left (<see cref="ILBuilder.BeginTry"/>).</param>
internal sealed record ILBody(byte[] Code, int MaxStack, (int Offset, int Id)[] Marks, ExceptionRegion[] Regions);

/// <summary>
/// A <c>try</c> with what follows it: a <c>finally</c>, a <c>catch</c> of a type, or a filter and the handler of what the
/// filter takes. Where in the code each begins, and where the handler ends.
/// </summary>
/// <param name="Filter">Where the filter begins, or -1 where there is none.</param>
/// <param name="CatchType">The token of the type of the exceptions that the handler takes, or 0 where it is no <c>catch</c> of a type.</param>
internal readonly record struct ExceptionRegion(int Try, int Filter, int Handler, int End, int CatchType)
{
    /// <summary>Where the code of the <c>try</c> ends: what follows it begins there.</summary>
    public int TryEnd => Filter < 0 ? Handler : Filter;
}

/// <summary>
/// Collects the instructions of one method and assembles them: it picks the short form of a branch where the
/// target is near, and computes the depth of the evaluation stack that the method's header has to state.
/// </summary>
internal sealed partial class ILBuilder
{
    private enum Kind : byte
    {
        None,
        Int8,
        UInt16,
        Int32,
        Int64,
        Float32,
        Float64,
        Branch,
        Switch,
        Label,
        Mark,
    }

    private struct Instruction
    {
        public ILOpCode Op;
        public Kind Kind;
        public sbyte Pop;
        public sbyte Push;
        public long Operand;
        public ILLabel[]? Targets;

        // Whether what it pushes is an argument or a call's result that may be made of a comparison (ComparedValues)
        public bool IsCompared;
    }

    private readonly record struct Region(ILLabel Try, ILLabel? Filter = null, ILLabel Handler = default, ILLabel End = default, int CatchType = 0);

    private readonly List<Instruction> _instructions = [];

    // The regions that are begun and not ended, the innermost last, and those that are ended, in the order of their ends:
    // one inside of another is before it, as the runtime wants them
    private readonly Stack<Region> _open = new();
    private readonly List<Region> _regions = [];

    // The labels where code begins that an exception enters, which is then all the evaluation stack has
    private readonly HashSet<int> _entered = [];
    private int _labels;
    private int _marks;

    // The stretch each label was marked in (0 while it is not), the labels that branches of the stretch go to and
    // that are still to be marked, and whether a branch of it went to a label of another stretch
    private readonly List<int> _markedIn = [];
    private readonly HashSet<int> _ahead = [];
    private readonly HashSet<int> _targeted = [];
    private int _stretch = 1;
    private bool _left;

    /// <summary>The number of instructions emitted so far (labels included).</summary>
    public int Count => _instructions.Count;

    /// <summary>
    /// What the JIT counts of the instructions from one position (<see cref="Count"/>) to before another. A block
    /// begins at an instruction that a branch goes to or that follows a branch, a return or a throw.
    /// </summary>
    /// <param name="temporaries">By the token of a helper: how many locals the JIT makes where it inlines it.</param>
    public ILMeasure Measure(int from, int to, IReadOnlyDictionary<int, int> temporaries, bool beginsBlock = false)
    {
        int instructions = 0, references = 0, blocks = 0, made = 0;
        bool begins = beginsBlock;
        for (int i = from; i < to; i++)
        {
            var instruction = _instructions[i];
            if (instruction.Kind == Kind.Mark)
            {
                continue;
            }

            if (instruction.Kind == Kind.Label)
            {
                begins |= _targeted.Contains((int)instruction.Operand);
                continue;
            }

            instructions++;
            if (begins)
            {
                blocks++;
                begins = false;
            }

            switch (instruction.Op)
            {
                case >= ILOpCode.Ldarg_0 and <= ILOpCode.Stloc_3:
                case >= ILOpCode.Ldarg_s and <= ILOpCode.Stloc_s:
                case >= ILOpCode.Ldarg and <= ILOpCode.Stloc:
                    references++;
                    break;
                case ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow:
                    begins = true;
                    break;
                case ILOpCode.Call:
                    made += temporaries.GetValueOrDefault((int)instruction.Operand);
                    break;
                default:
                    begins = instruction.Kind is Kind.Branch or Kind.Switch;
                    break;
            }
        }

        return new(instructions, references, blocks, made);
    }

    /// <summary>The locals that the instructions from one position to before another write, or take the address of.</summary>
    public SortedSet<int> WrittenIn(int from, int to)
    {
        var written = new SortedSet<int>();
        for (int i = from; i < to; i++)
        {
            if (LocalOf(i) is ({ } local, var isStore, var isAddress) && (isStore || isAddress))
            {
                written.Add(local);
            }
        }

        return written;
    }

    /// <summary>
    /// The locals that the instructions from one position to before another may read as they were before them, and those that they
    /// write whatever way the code goes (which is known of what comes before the first branch).
    /// </summary>
    public (HashSet<int> Read, HashSet<int> Written) ReadAndWrittenIn(int from, int to)
    {
        var read = new HashSet<int>();
        var written = new HashSet<int>();
        bool isCertain = true;
        for (int i = from; i < to; i++)
        {
            isCertain &= _instructions[i].Kind is not (Kind.Branch or Kind.Switch);
            var (local, isStore, _) = LocalOf(i);
            if (local is not { } number || written.Contains(number))
            {
                continue;
            }

            if (!isStore)
            {
                read.Add(number);
            }
            else if (isCertain)
            {
                written.Add(number);
            }
        }

        return (read, written);
    }

    /// <summary>The local of an instruction, if it is of one, whether that is written, and whether it is its address that is loaded.</summary>
    private (int? Local, bool IsStore, bool IsAddress) LocalOf(int position)
    {
        var instruction = _instructions[position];
        return instruction.Kind is Kind.Mark or Kind.Label
            ? (null, false, false)
            : instruction.Op switch
            {
                >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3 => (instruction.Op - ILOpCode.Ldloc_0, false, false),
                >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3 => (instruction.Op - ILOpCode.Stloc_0, true, false),
                ILOpCode.Ldloc_s or ILOpCode.Ldloc => ((int)instruction.Operand, false, false),
                ILOpCode.Stloc_s or ILOpCode.Stloc => ((int)instruction.Operand, true, false),
                ILOpCode.Ldloca_s or ILOpCode.Ldloca => ((int)instruction.Operand, false, true),

                // (a "default" would be of the type of the others: local 0, and none)
                _ => ((int?)null, false, false),
            };
    }

    /// <summary>The arguments that the code reads or writes.</summary>
    public SortedSet<int> Arguments()
    {
        var arguments = new SortedSet<int>();
        for (int i = 0; i < _instructions.Count; i++)
        {
            if (ArgumentOf(i) is { } argument)
            {
                arguments.Add(argument);
            }
        }

        return arguments;
    }

    /// <summary>Gives each argument that the code reads or writes its place among some, in order, as its number.</summary>
    public void RenumberArguments(int[] arguments)
    {
        for (int i = 0; i < _instructions.Count; i++)
        {
            if (ArgumentOf(i) is { } argument)
            {
                int number = Array.BinarySearch(arguments, argument);
                _instructions[i] = _instructions[i].Pop > 0 ? StoreOfArgument(number) : LoadOfArgument(number);
            }
        }
    }

    private int? ArgumentOf(int position)
    {
        var instruction = _instructions[position];
        return instruction.Kind is Kind.Mark or Kind.Label
            ? null
            : instruction.Op switch
            {
                >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => instruction.Op - ILOpCode.Ldarg_0,
                ILOpCode.Ldarg_s or ILOpCode.Ldarg or ILOpCode.Starg_s or ILOpCode.Starg => (int)instruction.Operand,
                _ => null,
            };
    }

    /// <summary>The locals that the code names, in order.</summary>
    public SortedSet<int> Locals()
    {
        var locals = new SortedSet<int>();
        for (int i = 0; i < _instructions.Count; i++)
        {
            if (LocalOf(i).Local is { } local)
            {
                locals.Add(local);
            }
        }

        return locals;
    }

    /// <summary>Gives each local that the code names its place among some, in order, as its number.</summary>
    public void RenumberLocals(int[] locals)
    {
        var code = _instructions.ToArray();
        var named = Enumerable.Range(0, code.Length).Select(LocalOf).ToArray();
        _instructions.Clear();
        for (int i = 0; i < code.Length; i++)
        {
            switch (named[i])
            {
                case ({ } local, false, false):
                    LoadLocal(Array.BinarySearch(locals, local));
                    break;

                case ({ } local, true, _):
                    StoreLocal(Array.BinarySearch(locals, local));
                    break;

                case ({ } local, _, true):
                    LoadLocalAddress(Array.BinarySearch(locals, local));
                    break;

                default:
                    _instructions.Add(code[i]);
                    break;
            }
        }
    }

    /// <summary>What the JIT counts of all the code.</summary>
    public ILMeasure Measure(IReadOnlyDictionary<int, int> temporaries) => Measure(0, _instructions.Count, temporaries, beginsBlock: true);

    public ILLabel DefineLabel()
    {
        _markedIn.Add(0);
        return new(_labels++);
    }

    public void MarkLabel(ILLabel label)
    {
        _instructions.Add(new Instruction { Kind = Kind.Label, Operand = label.Id });
        _markedIn[label.Id] = _stretch;
        _ahead.Remove(label.Id);
    }

    /// <summary>
    /// Begins a stretch of the code that is entered at its start and nowhere else: a block of a function, after its
    /// label was marked. The labels that are marked in a stretch are those that only its own branches go to.
    /// </summary>
    public void BeginStretch()
    {
        _stretch++;
        _ahead.Clear();
        _left = false;
    }

    /// <summary>
    /// True while what is emitted is run every time the stretch is, whichever way the stretch is left: no branch
    /// since its start goes out of the stretch, or to a label that is still to be marked, over what is emitted now.
    /// What was emitted while this was true has been run wherever the code of the stretch is after it.
    /// </summary>
    public bool IsStraight => !_left && _ahead.Count == 0;

    private void BranchesTo(ILLabel target)
    {
        _targeted.Add(target.Id);
        int markedIn = _markedIn[target.Id];
        if (markedIn == 0)
        {
            _ahead.Add(target.Id);
        }
        else if (markedIn != _stretch)
        {
            _left = true;
        }
    }

    /// <summary>
    /// Begins code that is followed by code to run however it is left (<see cref="BeginFinally"/>), or by code that takes
    /// some of the exceptions thrown in it (<see cref="BeginCatch"/>, <see cref="BeginFilter"/>). The evaluation stack is
    /// empty here, and the code is left by a <c>leave</c>. One may be begun in the code of another, and is ended there.
    /// Returns the label of its first instruction, which is the only one of it that code outside of it goes to.
    /// </summary>
    public ILLabel BeginTry()
    {
        var label = MarkBoundary();
        _open.Push(new(label));
        return label;
    }

    /// <summary>Ends the code of the last <see cref="BeginTry"/>, and begins what is run after it, up to <see cref="EndFinally"/>.</summary>
    public void BeginFinally() => _open.Push(_open.Pop() with { Handler = MarkBoundary() });

    public void EndFinally()
    {
        Emit(ILOpCode.Endfinally);
        EndHandler();
    }

    /// <summary>
    /// Ends the code of the last <see cref="BeginTry"/>, and begins the code that is run for an exception of a type thrown in
    /// it, up to <see cref="EndHandler"/>: the exception is on the evaluation stack, and the code is left by a <c>leave</c>
    /// or a <c>rethrow</c>.
    /// </summary>
    /// <param name="type">The token of the type.</param>
    public void BeginCatch(int type) => _open.Push(_open.Pop() with { Handler = MarkEntered(), CatchType = type });

    /// <summary>
    /// Ends the code of the last <see cref="BeginTry"/>, and begins the code that says of an exception thrown in it
    /// whether it is taken, up to <see cref="EndFilter"/>: the exception is on the evaluation stack, and at the end a
    /// number that is 0 for one that is not taken. It runs before any code that the exception leaves is left.
    /// </summary>
    public void BeginFilter() => _open.Push(_open.Pop() with { Filter = MarkEntered() });

    /// <summary>
    /// Ends the filter, and begins the code that is run for an exception it took, up to <see cref="EndHandler"/>: the
    /// exception is on the evaluation stack, and the code is left by a <c>leave</c>.
    /// </summary>
    public void EndFilter()
    {
        Emit(ILOpCode.Endfilter);
        _open.Push(_open.Pop() with { Handler = MarkEntered() });
    }

    public void EndHandler() => _regions.Add(_open.Pop() with { End = MarkBoundary() });

    private ILLabel MarkEntered()
    {
        var label = MarkBoundary();
        _entered.Add(label.Id);
        return label;
    }

    /// <summary>Marks where a part of a region begins or ends. A block of the JIT's does there, though no branch goes to it.</summary>
    private ILLabel MarkBoundary()
    {
        var label = MarkHere();
        _targeted.Add(label.Id);
        return label;
    }

    private ILLabel MarkHere()
    {
        var label = DefineLabel();
        MarkLabel(label);
        return label;
    }

    /// <summary>
    /// Marks the place of the next instruction with a number of the caller's own: the assembled code says at which
    /// offset each mark is (<see cref="ILBody.Marks"/>). A mark is no instruction and changes nothing of the code.
    /// </summary>
    public void Mark(int id)
    {
        _instructions.Add(new Instruction { Kind = Kind.Mark, Operand = id });
        _marks++;
    }

    /// <summary>Emits an instruction that has no operand.</summary>
    public void Emit(ILOpCode op)
    {
        var (pop, push) = StackChange(op);
        Add(op, Kind.None, 0, pop, push);
    }

    private void Add(ILOpCode op, Kind kind, long operand, int pop, int push) =>
        _instructions.Add(new Instruction { Op = op, Kind = kind, Operand = operand, Pop = (sbyte)pop, Push = (sbyte)push });

    public void LoadConstant(int value)
    {
        if (value is >= -1 and <= 8)
        {
            Add((ILOpCode)((int)ILOpCode.Ldc_i4_0 + value), Kind.None, 0, 0, 1);
        }
        else if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
        {
            Add(ILOpCode.Ldc_i4_s, Kind.Int8, value, 0, 1);
        }
        else
        {
            Add(ILOpCode.Ldc_i4, Kind.Int32, value, 0, 1);
        }
    }

    /// <summary>Loads a 64-bit constant, as a 32-bit one widened where that is shorter.</summary>
    public void LoadConstant(long value)
    {
        if (value is >= int.MinValue and <= int.MaxValue)
        {
            LoadConstant((int)value);
            Emit(ILOpCode.Conv_i8);
        }
        else if (value is >= 0 and <= uint.MaxValue)
        {
            LoadConstant(unchecked((int)(uint)value));
            Emit(ILOpCode.Conv_u8);
        }
        else
        {
            Add(ILOpCode.Ldc_i8, Kind.Int64, value, 0, 1);
        }
    }

    public void LoadConstant(float value) => Add(ILOpCode.Ldc_r4, Kind.Float32, BitConverter.SingleToInt32Bits(value), 0, 1);

    public void LoadConstant(double value) => Add(ILOpCode.Ldc_r8, Kind.Float64, BitConverter.DoubleToInt64Bits(value), 0, 1);

    public void LoadLocal(int index)
    {
        if (index <= 3)
        {
            Add((ILOpCode)((int)ILOpCode.Ldloc_0 + index), Kind.None, 0, 0, 1);
        }
        else if (index <= byte.MaxValue)
        {
            Add(ILOpCode.Ldloc_s, Kind.Int8, index, 0, 1);
        }
        else
        {
            Add(ILOpCode.Ldloc, Kind.UInt16, index, 0, 1);
        }
    }

    public void StoreLocal(int index)
    {
        if (index <= 3)
        {
            Add((ILOpCode)((int)ILOpCode.Stloc_0 + index), Kind.None, 0, 1, 0);
        }
        else if (index <= byte.MaxValue)
        {
            Add(ILOpCode.Stloc_s, Kind.Int8, index, 1, 0);
        }
        else
        {
            Add(ILOpCode.Stloc, Kind.UInt16, index, 1, 0);
        }
    }

    public void LoadLocalAddress(int index)
    {
        if (index <= byte.MaxValue)
        {
            Add(ILOpCode.Ldloca_s, Kind.Int8, index, 0, 1);
        }
        else
        {
            Add(ILOpCode.Ldloca, Kind.UInt16, index, 0, 1);
        }
    }

    public void LoadArgument(int index) => _instructions.Add(LoadOfArgument(index));

    public void StoreArgument(int index) => _instructions.Add(StoreOfArgument(index));

    /// <summary>Loads where an argument is. Only the methods around the program have such: an argument whose address is taken is in memory.</summary>
    public void LoadArgumentAddress(int index)
    {
        if (index <= byte.MaxValue)
        {
            Add(ILOpCode.Ldarga_s, Kind.Int8, index, 0, 1);
        }
        else
        {
            Add(ILOpCode.Ldarga, Kind.UInt16, index, 0, 1);
        }
    }

    private static Instruction LoadOfArgument(int index) => index switch
    {
        <= 3 => new() { Op = (ILOpCode)((int)ILOpCode.Ldarg_0 + index), Kind = Kind.None, Push = 1 },
        <= byte.MaxValue => new() { Op = ILOpCode.Ldarg_s, Kind = Kind.Int8, Operand = index, Push = 1 },
        _ => new() { Op = ILOpCode.Ldarg, Kind = Kind.UInt16, Operand = index, Push = 1 },
    };

    private static Instruction StoreOfArgument(int index) => index <= byte.MaxValue
        ? new() { Op = ILOpCode.Starg_s, Kind = Kind.Int8, Operand = index, Pop = 1 }
        : new() { Op = ILOpCode.Starg, Kind = Kind.UInt16, Operand = index, Pop = 1 };

    /// <summary>Emits a branch. The opcode is given in its long form; the short one is used where it reaches.</summary>
    public void Branch(ILOpCode longForm, ILLabel target)
    {
        int pop = longForm switch
        {
            ILOpCode.Br or ILOpCode.Leave => 0,
            ILOpCode.Brtrue or ILOpCode.Brfalse => 1,
            _ => 2,
        };
        Add(longForm, Kind.Branch, target.Id, pop, 0);
        BranchesTo(target);
    }

    public void Switch(ILLabel[] targets)
    {
        _instructions.Add(new Instruction { Op = ILOpCode.Switch, Kind = Kind.Switch, Targets = targets, Pop = 1 });
        foreach (var target in targets)
        {
            BranchesTo(target);
        }
    }

    /// <summary>Emits an instruction whose operand is a metadata token, with the stack change given.</summary>
    public void EmitToken(ILOpCode op, int token, int pop, int push) => Add(op, Kind.Int32, token, pop, push);

    /// <summary>The prefix of a load or store whose address is aligned to fewer bytes than its type (1, 2 or 4).</summary>
    public void Unaligned(int alignment) => Add(ILOpCode.Unaligned, Kind.Int8, alignment, 0, 0);

    /// <summary>Puts the instructions of another builder, which has no labels, before all of this one's.</summary>
    public void Prepend(ILBuilder prologue)
    {
        if (prologue._labels != 0)
        {
            throw new InvalidOperationException("a prologue has no labels");
        }

        _instructions.InsertRange(0, prologue._instructions);
        _marks += prologue._marks;
    }

    public ILBody Assemble()
    {
        if (_open.Count > 0)
        {
            throw new InvalidOperationException("a region of the code is not ended");
        }

        var instructions = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_instructions);
        var labelOffsets = new int[_labels];
        var isLong = new bool[instructions.Length];
        var offsets = new int[instructions.Length + 1];

        // Every branch begins short and becomes long when its target is out of reach, until none changes
        while (true)
        {
            int offset = 0;
            for (int i = 0; i < instructions.Length; i++)
            {
                offsets[i] = offset;
                ref var instruction = ref instructions[i];
                if (instruction.Kind == Kind.Label)
                {
                    labelOffsets[instruction.Operand] = offset;
                }
                else
                {
                    offset += Size(in instruction, isLong[i]);
                }
            }

            offsets[instructions.Length] = offset;
            bool changed = false;
            for (int i = 0; i < instructions.Length; i++)
            {
                if (instructions[i].Kind == Kind.Branch && !isLong[i])
                {
                    int distance = labelOffsets[instructions[i].Operand] - offsets[i + 1];
                    if (distance is < sbyte.MinValue or > sbyte.MaxValue)
                    {
                        isLong[i] = true;
                        changed = true;
                    }
                }
            }

            if (!changed)
            {
                break;
            }
        }

        var code = new byte[offsets[instructions.Length]];
        var marks = _marks == 0 ? [] : new (int Offset, int Id)[_marks];
        int mark = 0;
        for (int i = 0; i < instructions.Length; i++)
        {
            ref var instruction = ref instructions[i];
            if (instruction.Kind == Kind.Label)
            {
                continue;
            }

            if (instruction.Kind == Kind.Mark)
            {
                marks[mark++] = (offsets[i], (int)instruction.Operand);
                continue;
            }

            var at = code.AsSpan(offsets[i]);
            ILOpCode op = instruction.Kind == Kind.Branch && !isLong[i] ? ShortForm(instruction.Op) : instruction.Op;
            int length = WriteOpCode(at, op);
            at = at[length..];
            switch (instruction.Kind)
            {
                case Kind.Int8:
                    at[0] = (byte)instruction.Operand;
                    break;
                case Kind.UInt16:
                    BinaryPrimitives.WriteUInt16LittleEndian(at, (ushort)instruction.Operand);
                    break;
                case Kind.Int32 or Kind.Float32:
                    BinaryPrimitives.WriteInt32LittleEndian(at, (int)instruction.Operand);
                    break;
                case Kind.Int64 or Kind.Float64:
                    BinaryPrimitives.WriteInt64LittleEndian(at, instruction.Operand);
                    break;
                case Kind.Branch:
                {
                    int distance = labelOffsets[instruction.Operand] - offsets[i + 1];
                    if (isLong[i])
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(at, distance);
                    }
                    else
                    {
                        at[0] = (byte)(sbyte)distance;
                    }

                    break;
                }

                case Kind.Switch:
                {
                    var targets = instruction.Targets!;
                    BinaryPrimitives.WriteInt32LittleEndian(at, targets.Length);
                    for (int t = 0; t < targets.Length; t++)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(at[(4 + (4 * t))..], labelOffsets[targets[t].Id] - offsets[i + 1]);
                    }

                    break;
                }
            }
        }

        return new ILBody(
            code,
            ComputeMaxStack(instructions),
            marks,
            [.. _regions.Select(r => new ExceptionRegion(
                labelOffsets[r.Try.Id], r.Filter is { } filter ? labelOffsets[filter.Id] : -1, labelOffsets[r.Handler.Id], labelOffsets[r.End.Id], r.CatchType))]);
    }

    private int ComputeMaxStack(ReadOnlySpan<Instruction> instructions)
    {
        // The depth at a label is that of the first branch to it, or of the code that falls into it
        var depthAt = new int[_labels];
        Array.Fill(depthAt, -1);
        int depth = 0, max = 0;
        bool reachable = true;
        foreach (ref readonly var instruction in instructions)
        {
            if (instruction.Kind == Kind.Label)
            {
                int known = depthAt[instruction.Operand];
                if (_entered.Contains((int)instruction.Operand))
                {
                    // (the exception, which the first instruction may already take)
                    depth = 1;
                    max = Math.Max(max, depth);
                }
                else if (known >= 0)
                {
                    depth = known;
                }
                else
                {
                    if (!reachable)
                    {
                        depth = 0;
                    }

                    depthAt[instruction.Operand] = depth;
                }

                reachable = true;
                continue;
            }

            if (instruction.Kind == Kind.Mark)
            {
                continue;
            }

            depth = Math.Max(0, depth - instruction.Pop) + instruction.Push;
            max = Math.Max(max, depth);
            switch (instruction.Kind)
            {
                case Kind.Branch:
                    if (depthAt[instruction.Operand] < 0)
                    {
                        depthAt[instruction.Operand] = depth;
                    }

                    if (instruction.Op is ILOpCode.Br or ILOpCode.Leave)
                    {
                        reachable = false;
                    }

                    break;

                case Kind.Switch:
                    foreach (var target in instruction.Targets!)
                    {
                        if (depthAt[target.Id] < 0)
                        {
                            depthAt[target.Id] = depth;
                        }
                    }

                    break;

                default:
                    if (instruction.Op is ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally or ILOpCode.Endfilter)
                    {
                        reachable = false;
                        depth = 0;
                    }

                    break;
            }
        }

        return max;
    }

    private static int Size(in Instruction instruction, bool isLong)
    {
        int op = (int)instruction.Op > 0xFF ? 2 : 1;
        return instruction.Kind switch
        {
            Kind.None => op,
            Kind.Int8 => op + 1,
            Kind.UInt16 => op + 2,
            Kind.Int32 or Kind.Float32 => op + 4,
            Kind.Int64 or Kind.Float64 => op + 8,
            Kind.Branch => isLong ? 5 : 2,
            Kind.Switch => 1 + 4 + (4 * instruction.Targets!.Length),
            _ => 0,
        };
    }

    private static int WriteOpCode(Span<byte> destination, ILOpCode op)
    {
        if ((int)op > 0xFF)
        {
            destination[0] = (byte)((int)op >> 8);
            destination[1] = (byte)op;
            return 2;
        }

        destination[0] = (byte)op;
        return 1;
    }

    /// <summary>The short form of a branch: the opcodes of the two forms are 13 apart, <c>leave</c> excepted.</summary>
    private static ILOpCode ShortForm(ILOpCode longForm) =>
        longForm == ILOpCode.Leave ? ILOpCode.Leave_s : (ILOpCode)((int)longForm - ((int)ILOpCode.Br - (int)ILOpCode.Br_s));

    private static (int Pop, int Push) StackChange(ILOpCode op) => op switch
    {
        ILOpCode.Nop or ILOpCode.Volatile or ILOpCode.Tail or ILOpCode.Break or ILOpCode.Rethrow => (0, 0),

        ILOpCode.Ldnull or ILOpCode.Ldc_i4_m1 or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1 or ILOpCode.Ldc_i4_2 or ILOpCode.Ldc_i4_3
            or ILOpCode.Ldc_i4_4 or ILOpCode.Ldc_i4_5 or ILOpCode.Ldc_i4_6 or ILOpCode.Ldc_i4_7 or ILOpCode.Ldc_i4_8 => (0, 1),

        ILOpCode.Dup => (1, 2),
        ILOpCode.Pop or ILOpCode.Throw or ILOpCode.Endfilter => (1, 0),

        // The compiler emits the value before this where there is one, and the stack is empty afterwards
        ILOpCode.Ret => (0, 0),
        ILOpCode.Endfinally => (0, 0),

        ILOpCode.Add or ILOpCode.Sub or ILOpCode.Mul or ILOpCode.Div or ILOpCode.Div_un or ILOpCode.Rem or ILOpCode.Rem_un
            or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un
            or ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un => (2, 1),

        ILOpCode.Neg or ILOpCode.Not
            or ILOpCode.Conv_i1 or ILOpCode.Conv_i2 or ILOpCode.Conv_i4 or ILOpCode.Conv_i8 or ILOpCode.Conv_r4 or ILOpCode.Conv_r8
            or ILOpCode.Conv_u1 or ILOpCode.Conv_u2 or ILOpCode.Conv_u4 or ILOpCode.Conv_u8 or ILOpCode.Conv_i or ILOpCode.Conv_u
            or ILOpCode.Conv_r_un or ILOpCode.Conv_ovf_i8 or ILOpCode.Conv_ovf_u8_un
            or ILOpCode.Ldind_i1 or ILOpCode.Ldind_u1 or ILOpCode.Ldind_i2 or ILOpCode.Ldind_u2 or ILOpCode.Ldind_i4 or ILOpCode.Ldind_u4
            or ILOpCode.Ldind_i8 or ILOpCode.Ldind_i or ILOpCode.Ldind_r4 or ILOpCode.Ldind_r8 or ILOpCode.Localloc => (1, 1),

        ILOpCode.Stind_i1 or ILOpCode.Stind_i2 or ILOpCode.Stind_i4 or ILOpCode.Stind_i8 or ILOpCode.Stind_i
            or ILOpCode.Stind_r4 or ILOpCode.Stind_r8 => (2, 0),

        ILOpCode.Cpblk or ILOpCode.Initblk or ILOpCode.Stelem_i or ILOpCode.Stelem_ref => (3, 0),
        ILOpCode.Ldelem_ref => (2, 1),

        _ => throw new NotSupportedException($"the stack change of '{op}' is not known"),
    };
}
