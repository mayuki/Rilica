using System.Diagnostics.CodeAnalysis;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Rewrites a function of the IR, before it is compiled, into one that says in simpler instructions what a back end
/// would make of it:
/// <list type="bullet">
/// <item>An aggregate that is a value becomes its leaves (<see cref="Aggregates"/>): a parameter, a load, a phi for
/// each, and nothing for an <c>insertvalue</c> or an <c>extractvalue</c>. An aggregate that a function returns is
/// stored where the caller says.</item>
/// <item>A vector of more bits than the runtime has a type for becomes several, and so does what is computed of
/// it. So does an integer of more bits than it has a type for.</item>
/// <item>The variable arguments of a call for AArch64 are stored as its procedure call standard (AAPCS64) lays them
/// out on the stack, and <c>va_start</c> makes its <c>va_list</c>.</item>
/// <item>An operation that says which rounding and which exceptions it is made with
/// (<c>llvm.experimental.constrained.*</c>) becomes the plain one.</item>
/// <item>A load of an address from a table that holds how far each is from the table (<c>llvm.load.relative.*</c>,
/// which clang makes of a table of strings for AArch64) becomes the load and the addition, and what
/// <c>arm_neon.h</c> has an intrinsic of LLVM's for becomes what every target has. The first of some truth values
/// that holds (<c>llvm.experimental.cttz.elts.*</c>) becomes the lowest bit of them as an integer.</item>
/// <item>What is computed of floating point of 16 bits (<c>half</c>) is computed of floats, and rounded.</item>
/// </list>
/// The function compiler sees none of these. A function that has none is not touched: the pair that an overflow
/// intrinsic or a <c>cmpxchg</c> results in is not of them where its elements are only taken out of it, since the
/// function compiler holds it in two locals.
/// </summary>
/// <remarks>
/// The function is rewritten in place, once (<see cref="Function.IsLowered"/>). Its type stays the one it was
/// declared with, by which its callers are lowered; <see cref="Aggregates.Lower"/> gives the one it is compiled with.
/// </remarks>
internal sealed partial class FunctionLowering
{
    private const string ConstrainedPrefix = "llvm.experimental.constrained.", LoadRelativePrefix = "llvm.load.relative.",
        FirstPrefix = "llvm.experimental.cttz.elts.";

    private readonly ModuleCompiler _module;
    private readonly LinkedProgram _program;
    private readonly Function _function;
    private readonly Aggregates _aggregates;
    private readonly PointerType _pointer;
    private readonly IntType _int1 = new() { Bits = 1, Size = 1, StoreSize = 1, Align = 1 };
    private readonly IntType _int8 = new() { Bits = 8, Size = 1, StoreSize = 1, Align = 1 };
    private readonly IntType _int32 = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
    private readonly IntType _int64 = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };
    private readonly VoidType _void = new();

    private readonly Dictionary<Argument, Value[]> _arguments = [];

    // Of an instruction that is replaced: the values that stand for it (a leaf each), and the instructions that
    // compute them, which go where it was
    private readonly Dictionary<Instruction, Value[]> _leaves = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, List<Instruction>> _code = new(ReferenceEqualityComparer.Instance);
    private readonly List<(PhiInst Phi, PhiInst[] Leaves)> _phis = [];

    // The room in the frame for what calls pass in memory, which all calls of the function share
    private AllocaInst? _room;
    private long _roomSize;
    private int _roomAlign;

    private FunctionLowering(ModuleCompiler module, Function function)
    {
        _module = module;
        _program = module.Program;
        _function = function;
        _aggregates = module.Aggregates;
        _pointer = function.Parent.PointerType;
    }

    /// <summary>Rewrites a function where it has something to rewrite.</summary>
    public static void Lower(ModuleCompiler module, Function function)
    {
        if (function.IsLowered)
        {
            return;
        }

        var lowering = new FunctionLowering(module, function);
        if (module.HasAtomics)
        {
            // (before a value that is wider than what a processor has becomes several accesses, which are not known for one)
            lowering.RefuseWideAtomicAccesses();
        }

        HalfPromotion.Run(lowering);
        if (lowering.IsNeeded())
        {
            lowering.Run();
        }

        function.IsLowered = true;
    }

    /// <summary>
    /// Reports the atomic loads and stores of more than 8 bytes. The code made of one would be several accesses, between
    /// which another thread may write: the value can then be half of one and half of another, and nothing says so.
    /// (<c>cmpxchg</c> and <c>atomicrmw</c> of such values are refused where they are compiled.)
    /// </summary>
    /// <remarks>
    /// Not those of a function that nothing uses. Rust's library has one that prints an atomic number of 128 bits, in an object
    /// that every program takes others from. Such a function ends the program in place of the access.
    /// </remarks>
    private void RefuseWideAtomicAccesses()
    {
        foreach (var block in _function.Blocks)
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];
                var (type, access) = instruction switch
                {
                    LoadInst { Ordering: not AtomicOrdering.NotAtomic } => (instruction.Type, "load"),
                    StoreInst { Ordering: not AtomicOrdering.NotAtomic } => (instruction.Operands[0].Type, "store"),
                    _ => default,
                };
                if (type is null || type.StoreSize <= FunctionCompiler.WidestAtomic)
                {
                    continue;
                }

                if (_module.IsReferredTo(_function))
                {
                    string forOneThread = (_module.UsesHostAddresses, _module.Options.Atomics) switch
                    {
                        (true, true) => "with --address-model isolated and without --atomics",
                        (true, false) => "with --address-model isolated",
                        _ => "without --atomics",
                    };
                    _module.Report(
                        _function,
                        $"an atomic {access} of {type} is not supported{FunctionCompiler.WhyNotAtomic(type)}, and a program that one thread runs is compiled {forOneThread}",
                        instruction.Line);
                }
                else
                {
                    var trap = At(instruction, Intrinsic("llvm.trap", _void, []));
                    trap.Parent = block;
                    block.Instructions.Insert(i++, trap);
                }
            }
        }
    }

    // ---- What is rewritten ----

    private bool IsNeeded()
    {
        if (!ReferenceEquals(_module.Lowered(_function.FunctionType), _function.FunctionType))
        {
            return true;
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (IsNeededBy(instruction))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsNeededBy(Instruction instruction) => instruction switch
    {
        LoadInst or PhiInst => _aggregates.IsSplit(instruction.Type),
        StoreInst => _aggregates.IsSplit(instruction.Operands[0].Type),
        InsertValueInst => true,
        ExtractValueInst extract => extract.Indices.Length != 1 || extract.Operands[0].Type is not StructType || _aggregates.IsSplit(extract.Type),
        CallInst { Callee: InlineAsm asm } => instruction.Type is StructType && InlineAssembly.TryParse(asm) is { Results.Length: > 1 },
        CallInst { IntrinsicName: { } name } =>
            name.StartsWith(ConstrainedPrefix, StringComparison.Ordinal) || name.StartsWith(LoadRelativePrefix, StringComparison.Ordinal) ||
            IsNeon(name) || IsCipher(name) || IsFirstOfTruths(instruction, name) || IsTakenApart(instruction) ||
            (_program.Target == ProgramTarget.AArch64Linux && (IsStartOfList(name) || IsCopyOfList(name))),
        CallInst call => IsLoweredCall(call),
        { Op: Opcode.Ret, Operands: [{ Type: var returned }] } => ResultsInRegisters.IsJoined(_function.FunctionType, returned),
        _ => IsTakenApart(instruction) || (instruction.Op == Opcode.Select && instruction.Type.IsAggregate),
    };

    private static bool IsStartOfList(string intrinsic) => intrinsic.StartsWith("llvm.va_start", StringComparison.Ordinal);

    private static bool IsFirstOfTruths(Instruction call, string intrinsic) =>
        intrinsic.StartsWith(FirstPrefix, StringComparison.Ordinal) &&
        call.Operands[0].Type is VectorType { Count: <= 64 } vector && FunctionCompiler.IsMask(vector);

    private static bool IsCopyOfList(string intrinsic) => intrinsic.StartsWith("llvm.va_copy", StringComparison.Ordinal);

    private bool IsLoweredCall(CallInst call)
    {
        if (call.Callee is Function { IsBuiltin: true })
        {
            return false;
        }

        var type = CalleeTypeOf(call);
        return _aggregates.IsSplit(call.Type) || Array.Exists(call.Operands, o => _aggregates.IsSplit(o.Type)) ||
            !ReferenceEquals(_module.Lowered(type), type);
    }

    /// <summary>The type a call's arguments are passed as, as the callee was declared: the call's own through a pointer.</summary>
    private FunctionType CalleeTypeOf(CallInst call) => call.Callee switch
    {
        Function function when _program.ResolveFunction(function) is { } target => target.Type,
        GlobalAlias alias when _program.ResolveFunction(alias) is { } target => target.Type,
        _ => call.FunctionType,
    };

    // ---- The rewriting ----

    private void Run()
    {
        LowerParameters();
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is CallInst { IsMustTail: false } call && call.Callee is not InlineAsm && IsLoweredCall(call))
                {
                    _roomSize = Math.Max(_roomSize, RoomOf(call).Size);
                    _roomAlign = Math.Max(_roomAlign, AlignOfRoom(call));
                }
            }
        }

        if (_roomSize > 0)
        {
            _room = new AllocaInst
            {
                Type = _pointer,
                Op = Opcode.Alloca,
                AllocatedType = _int8,
                Align = _roomAlign,
                Operands = [Int64(_roomSize)],
                Parent = _function.Blocks[0],
            };
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                Replace(instruction);
            }
        }

        // A phi's values may be defined after it: they are looked up once everything has its leaves
        foreach (var (phi, leaves) in _phis)
        {
            var incoming = new Value[phi.Operands.Length][];
            for (int i = 0; i < incoming.Length; i++)
            {
                incoming[i] = LeavesOf(phi.Operands[i]);
            }

            for (int leaf = 0; leaf < leaves.Length; leaf++)
            {
                leaves[leaf].Operands = [.. incoming.Select(values => values[leaf])];
            }
        }

        // (what stands for an operand may still be made here, where the operand is computed)
        foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (!_code.ContainsKey(instruction))
            {
                Keep(instruction);
            }
        }

        if (_hasWideIntegers)
        {
            DropUnused();
        }

        foreach (var block in _function.Blocks)
        {
            var instructions = new List<Instruction>(block.Instructions.Count);
            foreach (var instruction in block.Instructions)
            {
                if (_code.TryGetValue(instruction, out var code))
                {
                    instructions.AddRange(code);
                }
                else
                {
                    instructions.Add(instruction);
                }
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(instructions);
        }

        // (the function's first block has no phis, which would have to stay in front)
        if (_room is not null)
        {
            _function.Blocks[0].Instructions.Insert(0, _room);
        }
    }

    private void LowerParameters()
    {
        var type = _function.FunctionType;
        int index = _aggregates.ReturnsInMemory(type) ? 1 : 0;
        var arguments = new List<Argument>();
        if (index == 1)
        {
            arguments.Add(new Argument { Type = _pointer, Index = 0, Name = "result" });
        }

        foreach (var argument in _function.Arguments)
        {
            var leaves = _aggregates.LeavesOf(argument.Type);
            var values = new Value[leaves.Count];
            for (int i = 0; i < values.Length; i++)
            {
                var leaf = new Argument
                {
                    Type = leaves[i].Type,
                    Index = index++,
                    Name = argument.Name is { Length: > 0 } name && leaves.Count > 1 ? $"{name}.{i}" : argument.Name,
                    Attributes = _aggregates.IsSplit(argument.Type) ? default : argument.Attributes,
                };
                arguments.Add(leaf);
                values[i] = leaf;
                _module.Compared.Copy(argument, leaf);
            }

            _arguments[argument] = values;
        }

        if (Aggregates.HasListParameter(type, _program.Target))
        {
            arguments.Add(new Argument { Type = _pointer, Index = index, Name = "arguments" });
        }

        _function.Arguments = [.. arguments];
    }

    /// <summary>Makes the leaves and the code of an instruction that is not kept as it is.</summary>
    private void Replace(Instruction instruction)
    {
        switch (instruction)
        {
            case StoreInst store when _aggregates.IsSplit(store.Operands[0].Type):
            {
                var code = _code[instruction] = [];
                StoreLeaves(code, store, store.Operands[0].Type, LeavesOf(store.Operands[0]), Map(store.Operands[1]), 0, store.Align, store.IsVolatile);
                break;
            }

            case { Op: Opcode.Ret, Operands: [var value] } when _aggregates.IsSplit(value.Type):
            {
                var code = _code[instruction] = [];
                var leaves = LeavesOf(value);
                bool isInMemory = _aggregates.ReturnsInMemory(_function.FunctionType);

                // (what a call that must be a tail call returns is where this function's result is to be)
                if (isInMemory && value is not CallInst { IsMustTail: true })
                {
                    StoreLeaves(code, instruction, value.Type, leaves, _function.Arguments[0], 0, AlignOfResult(value.Type), isVolatile: false);
                }

                Append(code, instruction, new Instruction
                {
                    Type = _void,
                    Op = Opcode.Ret,
                    Operands = isInMemory ? [] : ResultsInRegisters.IsJoined(_function.FunctionType, value.Type) ? [JoinResult(code, instruction, leaves)] : leaves,
                });
                break;
            }

            // A list for variable arguments of AAPCS64: { ptr stack, ptr gr_top, ptr vr_top, i32 gr_offs, i32 vr_offs }.
            // The offsets say how many bytes of the registers that its function saved are left; with none, every
            // argument is taken from the stack. Machine code has them in registers, and passes such a list: that is copied
            case CallInst { IntrinsicName: { } name } start when IsStartOfList(name) && _program.Target == ProgramTarget.AArch64Linux:
            {
                var code = _code[instruction] = [];
                var list = Map(start.Operands[0]);
                Value first = _function.FunctionType.IsVarArg ? _function.Arguments[^1] : new ConstantNull { Type = _pointer };
                Store(code, start, first, list, 0, 8);
                Store(code, start, new ConstantNull { Type = _pointer }, list, 8, 8);
                Store(code, start, new ConstantNull { Type = _pointer }, list, 16, 8);
                Store(code, start, new ConstantInt { Type = _int32, Value = UInt128.Zero }, list, 24, 8);
                Store(code, start, new ConstantInt { Type = _int32, Value = UInt128.Zero }, list, 28, 4);
                if (_module.HasListsOfMachineCode)
                {
                    // (or else this one onto itself: a caller of the host's may have passed null, where nothing can be read)
                    CopyList(code, start, ListOr(code, start, first, list), list);
                }

                break;
            }

            case CallInst { IntrinsicName: { } name } copy when IsCopyOfList(name) && _program.Target == ProgramTarget.AArch64Linux:
            {
                CopyList(_code[instruction] = [], copy, Map(copy.Operands[1]), Map(copy.Operands[0]));
                break;
            }

            default:
                if (IsMaskInStretches(instruction))
                {
                    // (one value is made of it where something asks for that)
                    MaskOf(instruction);
                }
                else if (_aggregates.IsSplit(instruction.Type) || IsReplaced(instruction))
                {
                    LeavesOf(instruction);
                }

                break;
        }
    }

    // ---- Values ----

    private Value[] MapAll(Value[] values)
    {
        var mapped = new Value[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            mapped[i] = Map(values[i]);
        }

        return mapped;
    }

    /// <summary>What stands for a value that is not split.</summary>
    private Value Map(Value value) => value switch
    {
        _ when _aggregates.IsSplit(value.Type) => value,
        Argument argument => _arguments[argument][0],
        Instruction instruction when IsReplaced(instruction) => LeavesOf(instruction)[0],
        _ => value,
    };

    private bool IsReplaced(Instruction instruction) =>
        instruction is ExtractValueInst || (instruction is CallInst ? IsNeededBy(instruction) : IsTakenApart(instruction));

    /// <summary>The values that stand for a value, one for each leaf of its type.</summary>
    private Value[] LeavesOf(Value value)
    {
        switch (value)
        {
            case Parts parts:
                return parts.Leaves;
            case Argument argument:
                return _arguments[argument];
            case Constant constant:
                return _aggregates.LeavesOf(constant);
            case Instruction instruction:
                if (!_leaves.TryGetValue(instruction, out var leaves))
                {
                    // (Code that is not reached may have a value that is made of itself: it has no value then)
                    _leaves[instruction] = _aggregates.LeavesOf(new ConstantUndef { Type = instruction.Type });
                    if (IsMaskInStretches(instruction))
                    {
                        var stretches = MaskOf(instruction);
                        return _leaves[instruction] = LeavesOfStretches(
                            _code[instruction], instruction, stretches, ElementsAtOnce(instruction), (VectorType)instruction.Type);
                    }

                    var code = _code[instruction] = [];
                    _leaves[instruction] = leaves = Compute(instruction, code);
                }

                return leaves;
            default:
                throw new CompileException($"a value of type {value.Type} is not supported");
        }
    }

    private Value[] Compute(Instruction instruction, List<Instruction> code)
    {
        var types = _aggregates.LeavesOf(instruction.Type);
        switch (instruction)
        {
            case LoadInst load:
                return LoadLeaves(code, load, load.Type, Map(load.Operands[0]), 0, load.Align, load.IsVolatile);

            case PhiInst phi:
            {
                var phis = new PhiInst[types.Count];
                for (int i = 0; i < phis.Length; i++)
                {
                    phis[i] = Append(code, phi, new PhiInst { Type = types[i].Type, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks });
                }

                _phis.Add((phi, phis));
                return phis;
            }

            case InsertValueInst insert:
            {
                Value[] leaves = [.. LeavesOf(insert.Operands[0])];
                var (first, _, _) = _aggregates.Element(insert.Type, insert.Indices);
                (_aggregates.IsSplit(insert.Operands[1].Type) ? LeavesOf(insert.Operands[1]) : [Map(insert.Operands[1])]).CopyTo(leaves, first);
                return leaves;
            }

            case ExtractValueInst extract:
            {
                var (first, count, _) = _aggregates.Element(extract.Operands[0].Type, extract.Indices);
                return LeavesOf(extract.Operands[0])[first..(first + count)];
            }

            case CallInst { IntrinsicName: { } name } call when name.StartsWith(ConstrainedPrefix, StringComparison.Ordinal):
            {
                var plain = LowerConstrained(call, name[ConstrainedPrefix.Length..]);
                if (IsTakenApart(plain))
                {
                    return ComputeApart(plain, code);
                }

                plain.Operands = MapAll(plain.Operands);
                return [Append(code, call, plain)];
            }

            case CallInst { IntrinsicName: { } name } call when name.StartsWith(LoadRelativePrefix, StringComparison.Ordinal):
            {
                var table = Map(call.Operands[0]);
                var distance = Load(code, call, _int32, Offset(code, call, table, Map(call.Operands[1])), 0, 4, isVolatile: false);
                return [Offset(code, call, table, Append(code, call, new Instruction { Type = _int64, Op = Opcode.SExt, Operands = [distance] }))];
            }

            case CallInst { IntrinsicName: { } name } call when IsFirstOfTruths(call, name):
            {
                // (with a zero the count is that of the bits, which is the number of the truth values)
                var bits = IntegerOf(((VectorType)call.Operands[0].Type).Count);
                var cast = At(call, new Instruction { Type = bits, Op = Opcode.BitCast, Operands = [call.Operands[0]] });
                Value truths;
                if (IsTakenApart(cast))
                {
                    truths = ComputeApart(cast, code)[0];
                }
                else
                {
                    cast.Operands = MapAll(cast.Operands);
                    truths = Append(code, call, cast);
                }

                var count = Append(code, call, IntrinsicOf("cttz", bits, [truths, new ConstantInt { Type = _int1, Value = UInt128.Zero }]));
                return [WordArithmetic.Resize(code, call, count, (IntType)call.Type, isSigned: false)];
            }

            case CallInst { IntrinsicName: { } name } call when IsNeon(name):
                return LowerNeon(call, name, code);

            case CallInst { IntrinsicName: { } name } call when IsCipher(name):
                return [LowerCipher(call, name, code)];

            case CallInst { Callee: InlineAsm asm } call when IsNeededBy(call):
                return LowerTemplate(call, InlineAssembly.Parse(asm), code);

            case CallInst { Callee: not InlineAsm } call when IsLoweredCall(call):
                return LowerCall(call, code);

            default:
                break;
        }

        if (IsTakenApart(instruction))
        {
            return ComputeApart(instruction, code);
        }

        if (instruction.Op == Opcode.Select)
        {
            var condition = Map(instruction.Operands[0]);
            Value[] whenTrue = LeavesOf(instruction.Operands[1]), whenFalse = LeavesOf(instruction.Operands[2]);
            return MakeEach(i => new Instruction { Type = types[i].Type, Op = Opcode.Select, Operands = [condition, whenTrue[i], whenFalse[i]] });
        }

        if (instruction.Op == Opcode.Freeze)
        {
            var frozen = LeavesOf(instruction.Operands[0]);
            return MakeEach(i => new Instruction { Type = types[i].Type, Op = Opcode.Freeze, Operands = [frozen[i]] });
        }

        // What the function compiler makes a pair of (or reports, if it does not know the instruction): the elements
        // are taken out of it where it is
        Keep(instruction);
        code.Add(instruction);
        if (instruction.Type is not StructType structure || Array.Exists(structure.Elements, _aggregates.IsSplit))
        {
            _module.Report(_function, $"{NameOf(instruction)} of type {instruction.Type} is not supported", instruction.Line);
            return _aggregates.LeavesOf(new ConstantUndef { Type = instruction.Type });
        }

        return MakeEach(i => new ExtractValueInst { Type = types[i].Type, Op = Opcode.ExtractValue, Indices = [i], Operands = [instruction] });

        Value[] MakeEach(Func<int, Instruction> make)
        {
            var made = new Value[types.Count];
            for (int i = 0; i < made.Length; i++)
            {
                made[i] = Append(code, instruction, make(i));
            }

            return made;
        }
    }

    /// <summary>Has an instruction that stays as it is take what stands for its operands.</summary>
    private void Keep(Instruction instruction)
    {
        instruction.Operands = MapAll(instruction.Operands);
        if (instruction is CallInst { Callee: not InlineAsm } call)
        {
            // (a call through a pointer, which may be a parameter of the function or a part of one)
            call.Callee = Map(call.Callee);
        }

        foreach (var wide in instruction.Operands)
        {
            if (wide.Type is VectorType or IntType && _aggregates.IsSplit(wide.Type))
            {
                _module.Report(_function, $"{NameOf(instruction)} with an operand of type {wide.Type} is not supported", instruction.Line);
                break;
            }
        }
    }

    private static string NameOf(Instruction instruction) =>
        instruction is CallInst { IntrinsicName: { } name } ? $"the intrinsic '{name}'" : $"the instruction '{instruction.Op}'";

    /// <summary>
    /// An empty template of several results: each is the input that is tied to it. What the template stores is stored, and
    /// that memory changes there is said by a template of its own.
    /// </summary>
    private Value[] LowerTemplate(CallInst call, InlineAssembly template, List<Instruction> code)
    {
        foreach (var (address, source) in template.Stores)
        {
            Store(code, call, Map(call.Operands[source]), Map(call.Operands[address]), 0, 1);
        }

        if (template.IsBarrier)
        {
            var type = new FunctionType { Return = _void, Params = [] };
            Append(code, call, new CallInst
            {
                Type = _void,
                Op = Opcode.Call,
                FunctionType = type,
                Callee = new InlineAsm { Type = _pointer, AsmString = "", Constraints = "~{memory}", HasSideEffects = true, FunctionType = type },
            });
        }

        return [.. template.Results.SelectMany(result => PartsOf(call.Operands[result.Source]))];

        Value[] PartsOf(Value value) => _aggregates.IsSplit(value.Type) ? LeavesOf(value) : [Map(value)];
    }

    // ---- Calls ----

    /// <summary>
    /// The bytes of the registers that arguments are passed in. A function of AArch64 with variable arguments stores
    /// those it has no name for before it reads the first, and so may read them whether they were passed or not: musl's
    /// <c>fcntl</c> and <c>syscall</c> do.
    /// </summary>
    internal const int LeastList = 8 * 8;

    /// <summary>
    /// What a call of a type for AArch64 stores of its variable arguments, and the room for the result after them:
    /// the frame's room is as large as that of the call that takes most.
    /// </summary>
    private (long ResultOffset, long Size) RoomOf(CallInst call)
    {
        var type = CalleeTypeOf(call);
        long offset = 0;
        if (Aggregates.HasListParameter(type, _program.Target) && !call.HasList)
        {
            for (int i = type.Params.Length; i < call.Operands.Length; i++)
            {
                offset = StackSlot(call.Operands[i].Type, offset).End;
            }

            offset = Math.Max(offset, LeastList);
        }

        offset = AlignUp(offset, 16);
        long result = _aggregates.ReturnsInMemory(type) ? type.Return.Size : 0;

        // (a call of another type than the function's reads its own result there)
        return (offset, result == 0 ? offset : offset + Math.Max(result, _aggregates.IsSplit(call.Type) ? call.Type.Size : 0));
    }

    /// <summary>What the room of a call is aligned to: 16 where something in it is, and otherwise 8 as every slot.</summary>
    private int AlignOfRoom(CallInst call)
    {
        var type = CalleeTypeOf(call);
        bool isWide = (_aggregates.ReturnsInMemory(type) && type.Return.Align >= 16) || (_aggregates.IsSplit(call.Type) && call.Type.Align >= 16);
        for (int i = type.Params.Length; !isWide && !call.HasList && i < call.Operands.Length; i++)
        {
            isWide = call.Operands[i].Type.Align >= 16;
        }

        return isWide ? 16 : 8;
    }

    /// <summary>What the address of a result is a multiple of: of 16 at most, as the room of its caller is.</summary>
    private static int AlignOfResult(IRType type) => Math.Min(type.Align, 16);

    /// <summary>
    /// Where AAPCS64 puts a variable argument on the stack after those before it: in slots of 8 bytes, from an
    /// address of 16 where its type is aligned so.
    /// </summary>
    private static (long Start, long End) StackSlot(IRType type, long offset)
    {
        long start = AlignUp(offset, type.Align >= 16 ? 16 : 8);
        return (start, start + AlignUp(type.Size, 8));
    }

    private static long AlignUp(long value, long align) => (value + align - 1) / align * align;

    private Value[] LowerCall(CallInst call, List<Instruction> code)
    {
        var type = CalleeTypeOf(call);
        var lowered = _module.Lowered(type);
        bool hasList = Aggregates.HasListParameter(type, _program.Target);
        bool isInMemory = _aggregates.ReturnsInMemory(type);
        var (resultOffset, _) = RoomOf(call);
        var operands = new List<Value>();
        var attributes = new List<ParameterAttributes>();
        void Pass(Value value, ParameterAttributes how = default)
        {
            operands.Add(value);
            attributes.Add(how);
        }

        ParameterAttributes AttributesOf(int argument) => argument < call.ArgumentAttributes.Length ? call.ArgumentAttributes[argument] : default;

        // The variable arguments are in memory before anything else is on the way: storing one is an instruction
        if (hasList && !call.HasList)
        {
            long offset = 0;
            for (int i = type.Params.Length; i < call.Operands.Length; i++)
            {
                var value = call.Operands[i];
                (long start, offset) = StackSlot(value.Type, offset);
                StoreVariable(code, call, value, AttributesOf(i), start);
            }
        }

        if (isInMemory)
        {
            // (a call that must be a tail call has the type of this function, and its result is this one's)
            Pass(call.IsMustTail ? _function.Arguments[0] : Address(code, call, _room!, resultOffset));
        }

        // The arguments as the callee takes them. A call of another type (C allows it) may pass fewer or others:
        // an argument that is not there is zero, and one that is of another shape as many of its leaves as fit
        for (int i = 0; i < type.Params.Length; i++)
        {
            var parameter = type.Params[i];
            var value = i < call.Operands.Length ? call.Operands[i] : null;
            if (!_aggregates.IsSplit(parameter) && value is not null && !_aggregates.IsSplit(value.Type))
            {
                Pass(Map(value), AttributesOf(i));
                continue;
            }

            var leaves = value is null ? [] : _aggregates.IsSplit(value.Type) ? LeavesOf(value) : [Map(value)];
            var wanted = _aggregates.LeavesOf(parameter);
            for (int leaf = 0; leaf < wanted.Count; leaf++)
            {
                Pass(leaf < leaves.Length ? leaves[leaf] : Aggregates.Zero(wanted[leaf].Type));
            }
        }

        if (hasList)
        {
            // (a function with variable arguments that must make a tail call passes on its own)
            Pass(call.HasList ? Map(call.Operands[^1]) : call.IsMustTail ? _function.Arguments[^1] : _room!);
        }
        else
        {
            // (what the callee does not take is dropped by the call, and WebAssembly's own variable arguments are
            // stored there; a value that is split is among neither, and is reported if it is all the same)
            for (int i = type.Params.Length; i < call.Operands.Length; i++)
            {
                if (type.IsVarArg || !_aggregates.IsSplit(call.Operands[i].Type))
                {
                    Pass(Map(call.Operands[i]), AttributesOf(i));
                }
            }
        }

        bool returnsScalar = !lowered.Return.IsVoid;
        var made = Append(code, call, new CallInst
        {
            // The value is of the callee's own type where the call's is split, and the call's otherwise
            Type = isInMemory ? _void : _aggregates.IsSplit(call.Type) ? lowered.Return : call.Type,
            Op = Opcode.Call,
            Callee = Map(call.Callee),
            FunctionType = lowered,
            Operands = [.. operands],
            ArgumentAttributes = [.. attributes],
            IsTailCall = false,
            IsMustTail = call.IsMustTail,
            ForMachineCode = call.ForMachineCode,
        });

        if (call.Type.IsVoid)
        {
            return [];
        }

        if (isInMemory)
        {
            // (nothing is after a tail call: the return, which is all that uses its result, does not look at it)
            return call.IsMustTail
                ? _aggregates.LeavesOf(new ConstantZero { Type = call.Type })
                : LoadLeaves(code, call, call.Type, _room!, resultOffset, 16, isVolatile: false);
        }

        if (!_aggregates.IsSplit(call.Type))
        {
            return [made];
        }

        if (ResultsInRegisters.IsJoined(type, call.Type))
        {
            return TakeResultApart(code, call, made);
        }

        // Of a function of one leaf, that; of one that returns something else, what there is
        var results = _aggregates.LeavesOf(new ConstantZero { Type = call.Type });
        if (returnsScalar && results.Length > 0 && CilTypes.Of(results[0].Type) == CilTypes.Of(lowered.Return))
        {
            return [made, .. results[1..]];
        }

        return results;
    }

    /// <summary>The two parts of a function's result in the one integer that it returns (<see cref="ResultsInRegisters"/>).</summary>
    private Instruction JoinResult(List<Instruction> code, Instruction at, Value[] parts) => Append(code, at, Intrinsic("llvm." + IntegersOfTwoWords.Joined, IntegerOf(128), [.. parts.Select(part =>
        part.Type switch
        {
            PointerType => Append(code, at, new Instruction { Type = _int64, Op = Opcode.PtrToInt, Operands = [part] }),
            IntType { Bits: < 64 } => Append(code, at, new Instruction { Type = _int64, Op = Opcode.ZExt, Operands = [part] }),
            _ => part,
        })]));

    private Value[] TakeResultApart(List<Instruction> code, CallInst call, Value result)
    {
        var apart = Append(code, call, Intrinsic("llvm." + IntegersOfTwoWords.Apart, IntegersOfTwoWords.Pair, [result]));
        return [.. _aggregates.LeavesOf(call.Type).Select((part, i) =>
        {
            var word = Append(code, call, new ExtractValueInst { Type = _int64, Op = Opcode.ExtractValue, Indices = [i], Operands = [apart] });
            return part.Type switch
            {
                PointerType => Append(code, call, new Instruction { Type = part.Type, Op = Opcode.IntToPtr, Operands = [word] }),
                IntType { Bits: < 64 } => Append(code, call, new Instruction { Type = part.Type, Op = Opcode.Trunc, Operands = [word] }),
                _ => word,
            };
        })];
    }

    private void CopyList(List<Instruction> code, Instruction at, Value from, Value to)
    {
        for (int offset = 0; offset < 32; offset += 8)
        {
            Store(code, at, Load(code, at, _int64, from, offset, 8, isVolatile: false), to, offset, 8);
        }
    }

    /// <summary>
    /// The list that machine code has passed to a function for its variable arguments (<see cref="FunctionCompiler.ListMark"/>),
    /// or another if what was passed is none.
    /// </summary>
    private Instruction ListOr(List<Instruction> code, Instruction at, Value passed, Value other)
    {
        var number = Append(code, at, new Instruction { Type = _int64, Op = Opcode.PtrToInt, Operands = [passed] });
        var mark = Append(code, at, new Instruction { Type = _int64, Op = Opcode.And, Operands = [number, Int64(FunctionCompiler.ListMark)] });
        var isList = Append(code, at, new ICmpInst { Type = _int1, Op = Opcode.ICmp, Predicate = IntPredicate.Ne, Operands = [mark, Int64(0)] });
        return Append(code, at, new Instruction { Type = _pointer, Op = Opcode.Select, Operands = [isList, Offset(code, at, passed, Int64(-FunctionCompiler.ListMark)), other] });
    }

    /// <summary>
    /// Stores a variable argument in its place on the stack. A narrow integer is widened to the slot (its upper bits
    /// say nothing to the callee, and are made the same in every run); an aggregate lies there as it does in memory.
    /// </summary>
    private void StoreVariable(List<Instruction> code, CallInst call, Value value, ParameterAttributes attributes, long offset)
    {
        if (attributes.ByValType is not null)
        {
            _module.Report(_function, "a variable argument that is passed by value (byval) is not supported for AArch64", call.Line);
            return;
        }

        if (_aggregates.IsSplit(value.Type))
        {
            StoreLeaves(code, call, value.Type, LeavesOf(value), _room!, offset, 8, isVolatile: false);
            return;
        }

        var argument = Map(value);
        if (argument.Type is IntType { Bits: < 64 })
        {
            argument = Append(code, call, new Instruction
            {
                Type = _int64,
                Op = attributes.SignExtend ? Opcode.SExt : Opcode.ZExt,
                Operands = [argument],
            });
        }

        Store(code, call, argument, _room!, offset, 8);
    }

    // ---- Operations with a rounding mode and exceptions ----

    /// <summary>
    /// The operation that a constrained one is with the rounding that is always here, to the nearest: which
    /// exceptions it raises nobody can ask, so there is nothing to keep of them. Its operands are the call's own.
    /// </summary>
    private Instruction LowerConstrained(CallInst call, string name)
    {
        string operation = name[..name.IndexOf('.')];
        var opcode = operation switch
        {
            "fadd" => Opcode.FAdd,
            "fsub" => Opcode.FSub,
            "fmul" => Opcode.FMul,
            "fdiv" => Opcode.FDiv,
            "frem" => Opcode.FRem,
            "fptosi" => Opcode.FPToSI,
            "fptoui" => Opcode.FPToUI,
            "sitofp" => Opcode.SIToFP,
            "uitofp" => Opcode.UIToFP,
            "fptrunc" => Opcode.FPTrunc,
            "fpext" => Opcode.FPExt,
            _ => Opcode.Unsupported,
        };

        // (what says the rounding, the exceptions and the predicate is metadata)
        Value[] operands = [.. call.Operands.Where(static o => o is not MetadataValue)];
        if (opcode != Opcode.Unsupported)
        {
            return At(call, new Instruction { Type = call.Type, Op = opcode, Operands = operands });
        }

        if (operation is "fcmp" or "fcmps")
        {
            string? predicate = call.Operands.OfType<MetadataValue>().FirstOrDefault()?.Text;
            return At(call, new FCmpInst { Type = call.Type, Op = Opcode.FCmp, Predicate = PredicateOf(predicate), Operands = operands });
        }

        // The rest are intrinsics without the constraint as well: "sqrt.f64" is llvm.sqrt.f64
        return At(call, Intrinsic("llvm." + name, call.Type, operands));
    }

    private CallInst Intrinsic(string name, IRType type, Value[] operands)
    {
        var signature = new FunctionType { Return = type, Params = [.. operands.Select(static o => o.Type)] };
        return new CallInst
        {
            Type = type,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = _pointer, Name = name, FunctionType = signature, Linkage = Linkage.External },
            Operands = operands,
        };
    }

    private static FloatPredicate PredicateOf(string? name) => name switch
    {
        "oeq" => FloatPredicate.Oeq,
        "ogt" => FloatPredicate.Ogt,
        "oge" => FloatPredicate.Oge,
        "olt" => FloatPredicate.Olt,
        "ole" => FloatPredicate.Ole,
        "one" => FloatPredicate.One,
        "ord" => FloatPredicate.Ord,
        "uno" => FloatPredicate.Uno,
        "ueq" => FloatPredicate.Ueq,
        "ugt" => FloatPredicate.Ugt,
        "uge" => FloatPredicate.Uge,
        "ult" => FloatPredicate.Ult,
        "ule" => FloatPredicate.Ule,
        "une" => FloatPredicate.Une,
        _ => throw new CompileException($"a constrained comparison by '{name}' is not supported"),
    };

    // ---- Memory ----

    private Value[] LoadLeaves(List<Instruction> code, Instruction at, IRType type, Value address, long offset, int align, bool isVolatile)
    {
        CheckInMemory(at, type);
        var leaves = _aggregates.LeavesOf(type);
        var values = new Value[leaves.Count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = Load(code, at, leaves[i].Type, address, offset + leaves[i].Offset, AlignAt(align, leaves[i].Offset), isVolatile);
        }

        return values;
    }

    private void StoreLeaves(List<Instruction> code, Instruction at, IRType type, Value[] values, Value address, long offset, int align, bool isVolatile)
    {
        CheckInMemory(at, type);
        var leaves = _aggregates.LeavesOf(type);
        for (int i = 0; i < values.Length; i++)
        {
            Store(code, at, values[i], address, offset + leaves[i].Offset, AlignAt(align, leaves[i].Offset), isVolatile);
        }
    }

    private void CheckInMemory(Instruction at, IRType type)
    {
        if (Aggregates.IsPacked(type))
        {
            _module.Report(_function, $"a load or a store of {type} is not supported", at.Line);
        }
    }

    /// <summary>What an address is a multiple of that is some bytes after one that is a multiple of an alignment.</summary>
    private static int AlignAt(int align, long offset) => offset == 0 ? align : (int)Math.Min(align, offset & -offset);

    private LoadInst Load(List<Instruction> code, Instruction at, IRType type, Value address, long offset, int align, bool isVolatile)
    {
        var from = Address(code, at, address, offset);
        return Append(code, at, new LoadInst { Type = type, Op = Opcode.Load, Align = align, IsVolatile = isVolatile, Operands = [from] });
    }

    private void Store(List<Instruction> code, Instruction at, Value value, Value address, long offset, int align, bool isVolatile = false)
    {
        var to = Address(code, at, address, offset);
        Append(code, at, new StoreInst { Type = _void, Op = Opcode.Store, Align = align, IsVolatile = isVolatile, Operands = [value, to] });
    }

    private Value Address(List<Instruction> code, Instruction at, Value address, long offset) => offset == 0
        ? address
        : Offset(code, at, address, Int64(offset));

    private GetElementPtrInst Offset(List<Instruction> code, Instruction at, Value address, Value offset) => Append(code, at, new GetElementPtrInst
    {
        Type = _pointer,
        Op = Opcode.GetElementPtr,
        SourceElementType = _int8,
        IsInBounds = true,
        Operands = [address, offset],
    });

    private ConstantInt Int64(long value) => new() { Type = _int64, Value = (ulong)value };

    /// <summary>Adds an instruction to what stands in another's place, as of its block and its line.</summary>
    [return: NotNull]
    internal static T Append<T>(List<Instruction> code, Instruction at, [NotNull] T instruction) where T : Instruction
    {
        code.Add(At(at, instruction));
        return instruction;
    }

    /// <summary>Gives an instruction the block and the line of another.</summary>
    [return: NotNull]
    private static T At<T>(Instruction at, [NotNull] T instruction) where T : Instruction
    {
        instruction.Parent = at.Parent;
        instruction.Location = at.Location;
        return instruction;
    }
}
