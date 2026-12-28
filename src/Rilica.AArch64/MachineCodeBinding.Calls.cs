using System.Diagnostics.CodeAnalysis;
using Rilica.AArch64.Lifting;
using Rilica.IR;

namespace Rilica.AArch64;

// The functions that machine code calls: those of machine code, which take the registers, and those of C, which take what
// their types say. Of a pointer it is not known which of the two it is, nor the type, so each function whose address is taken
// is noted with a number for how it is called (Function.CallShape), and one function of the program calls by these.
//
// The number of a type in CIL would not do: what is in x8 there (a place for a structure) and what is in x0 have the same.
//
// The other way round, C calls a pointer as its type says, and a function of machine code that no C declares has none. Each
// type of such a call has a function that puts the arguments into registers (CallInst.ForMachineCode).
internal sealed partial class MachineCodeBinding
{
    /// <summary>The functions that machine code calls and that are translated, with what their callers are to know.</summary>
    private readonly Dictionary<Version, CallSummary> _summaries = new(ReferenceEqualityComparer.Instance);

    /// <summary>Those that are being translated: each was asked for by the one before it.</summary>
    private readonly HashSet<Version> _open = new(ReferenceEqualityComparer.Instance);

    /// <summary>The places in the data of what jumps and calls go by, and whether a call does.</summary>
    private readonly Dictionary<(ElfSection Section, long Offset), bool> _tables = [];

    /// <summary>The places in the code that jumps go by the distances from.</summary>
    private readonly HashSet<(MachineCodeObject Source, CodePlace Place)> _bases = [];

    /// <summary>The functions that are made here, which call one of C each.</summary>
    private readonly HashSet<Function> _bridges = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<Function, Function> _bridgeTo = new(ReferenceEqualityComparer.Instance);
    private Function? _pointerCall;

    /// <summary>The functions that check what the processor has, and the one that they call where it has not.</summary>
    private readonly Dictionary<CipherInstructions, Function> _checks = [];
    private Function? _illegal;

    /// <summary>The functions for exclusive stores of which it shows only then whether they store, by the bits.</summary>
    private readonly Dictionary<int, Function> _reservedStores = [];

    /// <summary>
    /// The functions of a C library that never come back, for a program that does not define them. (One that does may have
    /// others by these names.)
    /// </summary>
    private static readonly HashSet<string> s_neverComeBack =
        ["abort", "exit", "_exit", "_Exit", "quick_exit", "longjmp", "_longjmp", "siglongjmp", "pthread_exit", "thrd_exit", "__assert_fail"];

    /// <summary>
    /// Those that only compilers call, which have nothing come after such a call. What a library defines by these names may look
    /// as if it could go on.
    /// </summary>
    private static readonly HashSet<string> s_lastOfCompilers = ["__stack_chk_fail", "__stack_chk_fail_local", "__cxa_throw", "__cxa_rethrow", "_Unwind_Resume"];

    /// <summary>The functions of C that machine code calls, and whether they come back.</summary>
    private readonly Dictionary<Function, bool> _comesBack = new(ReferenceEqualityComparer.Instance);

    private static readonly FunctionType s_ofPosition = new() { Return = IRTypes.Void, Params = [IRTypes.I64] };

    // ---- What a function is translated with ----

    private sealed class Context(MachineCodeBinding binding, MachineCodeObject source) : ILiftingContext
    {
        public bool MissingTraps => binding._missing == MissingMachineCode.Trap;

        public bool HasFrames => binding.UsesHostAddresses;

        public Function Builtin(string name, FunctionType type) => binding.BuiltinOf(source.Module, name, type);

        public Constant AddressOf(MachineCodeObject source, Reference reference) => binding.AddressOf(source, reference);

        public Callee CalleeOf(MachineCodeObject source, Reference? reference) => binding.CalleeOf(source, reference);

        public bool ComesBack(MachineCodeObject source, Reference? called) => binding.ComesBack(source, called);

        public Function BridgeTo(Callee.OfC callee) => binding.BridgeTo(callee);

        public Function PointerCall =>
            binding._pointerCall ??= TakingRegisters("machine code's call of a pointer", new FunctionType { Return = IRTypes.Void, Params = [IRTypes.Pointer, IRTypes.I64] });

        public Function CheckOf(CipherInstructions instructions) => binding.CheckOf(instructions, Fault);

        public Function? Fault => IsThere(source.Fault) ? source.Fault : null;

        public Function SystemCall =>
            IsThere(source.CallHost) ? source.CallHost : source.SystemCall ?? throw new InvalidOperationException($"{source.Module.Name} was read as one without a system call");

        public Function StoreWhereReserved(int bits) => binding.StoreWhereReserved(bits);

        /// <summary>Whether a function that is asked for by a weak name is in the program.</summary>
        private static bool IsThere([NotNullWhen(true)] Function? declaration) => declaration?.Resolved is { } resolved && IsFunction(resolved);

        public void NoteTable(ElfSection section, long offset, bool isOfCall) =>
            binding._tables[(section, offset)] = isOfCall || binding._tables.GetValueOrDefault((section, offset));

        public void NoteBase(CodePlace place) => binding._bases.Add((source, place));

        public void NotePassed(
            Function function, IEnumerable<(int Register, Instruction Value)> taken, IEnumerable<(int Register, Instruction Store)> given, IEnumerable<CallWithRegisters> calls) =>
            binding._passed.Add(function, taken, given, calls);

        public void NoteLacking(string function, string features)
        {
            if (!binding._lacking.TryGetValue(features, out var functions))
            {
                binding._lacking.Add(features, functions = new SortedSet<string>(StringComparer.Ordinal));
            }

            functions.Add(function);
        }
    }

    // ---- Functions of machine code ----

    private static Function TakingRegisters(string name, FunctionType type) => new()
    {
        Type = IRTypes.Pointer,
        Name = name,
        FunctionType = type,
        TakesRegisters = true,
        Linkage = Linkage.Internal,
        Arguments = [.. type.Params.Select(static (parameter, i) => new Argument { Type = parameter, Index = i })],
    };

    /// <summary>The version of a function that machine code calls.</summary>
    private Version MachineVersion(MachineCodeObject source, CodePlace place) =>
        _versions.GetValueOrDefault((source, place))?.Find(static version => version.Type is null) ??
        Add(source, place, type: null, TakingRegisters(source.Describe(place), new FunctionType { Return = IRTypes.Void, Params = [IRTypes.Pointer] }));

    /// <summary>
    /// What the callers of a function are to know, for which it is translated. Of one that calls itself, by whatever others,
    /// nothing is known in between: everything may be the case then, which is right as well.
    /// </summary>
    private CallSummary SummaryOf(Version version)
    {
        if (_summaries.TryGetValue(version, out var summary))
        {
            return summary;
        }

        if (!_open.Add(version))
        {
            return CallSummary.Anything;
        }

        summary = FunctionLifter.Lift(new Context(this, version.Source), version.Source, version.Place, version.Function);
        _open.Remove(version);
        _summaries.Add(version, summary);
        return summary;
    }

    /// <summary>
    /// Gives a function its content whose address something has. A place that is only what a jump goes by the distances from
    /// is no function: the register with its address is handed on with all others where the code calls something, and what
    /// is there makes no sense without what the code before it has computed. A program that calls it after all ends.
    /// </summary>
    private void Translate(Version version)
    {
        if (_summaries.ContainsKey(version) || !_bases.Contains((version.Source, version.Place)) || version.Source.IsFunction(version.Place))
        {
            SummaryOf(version);
        }
        else if (version.Function.Blocks.Count == 0)
        {
            BuilderOf(version.Function).Trap();
        }
    }

    // ---- What a branch leads to ----

    private Callee CalleeOf(MachineCodeObject source, Reference? reference)
    {
        switch (reference)
        {
            case { IsCode: true, Code: var place }:
                return OfMachineCode(source, place);

            case { Value: GlobalValue value, Offset: var offset }:
            {
                var resolved = value.Resolved is { } found ? EndOfAliases(found) : null;
                if (resolved is Function function && _entries.TryGetValue(function, out var own))
                {
                    return OfMachineCode(own.Source, own.Place with { Offset = own.Place.Offset + (int)offset });
                }

                if (offset != 0 || resolved is not (null or Function))
                {
                    return new Callee.OfNothing("a call from machine code of what is no function", $"of {value.Name}");
                }

                // (what nothing defines is the host's, or a weak name, whose call is a trap as it is in C)
                var called = (Function?)resolved ?? DeclarationOf(value.Name!);
                return called is not null ? new Callee.OfC(called, called.FunctionType, AttributesOf(called))
                    : value is Function { Linkage: Linkage.ExternalWeak } missing ? new Callee.OfC(missing, new FunctionType { Return = IRTypes.Void, Params = [] }, [])
                    : new Callee.OfNothing("a call from machine code of a function that nothing defines, and of which no C of the program says what it takes", $"of {value.Name}");
            }

            default:
                return new Callee.OfNothing("a call from machine code of what is no part of the program", Name: null);
        }

        Callee OfMachineCode(MachineCodeObject source, CodePlace place)
        {
            if (source.InstructionAt(place) is null)
            {
                return new Callee.OfNothing("a call from machine code of what is no function", $"at {source.Describe(place)}");
            }

            var version = MachineVersion(source, place);
            return new Callee.OfMachineCode(version.Function, SummaryOf(version));
        }
    }

    private bool ComesBack(MachineCodeObject source, Reference? called)
    {
        if (called is null)
        {
            return true;
        }

        string? name = called is { Offset: 0, Value: GlobalValue named } ? named.Name : null;
        if (name is not null && s_lastOfCompilers.Contains(name))
        {
            return false;
        }

        var function = called.Value.Value is GlobalValue { Resolved: { } resolved } ? EndOfAliases(resolved) as Function : null;
        (MachineCodeObject Source, CodePlace Place)? own =
            called is { IsCode: true, Code: var place } ? (source, place)
            : function is not null && _entries.TryGetValue(function, out var entry) ? (entry.Source, entry.Place with { Offset = entry.Place.Offset + (int)called.Value.Offset })
            : null;
        if (own is not null)
        {
            return _versions.GetValueOrDefault(own.Value)?.Find(static version => version.Type is null) is not { } version ||
                !_summaries.TryGetValue(version, out var summary) || summary.Returns;
        }

        if (function is null or { IsDeclaration: true, IsNoReturn: false })
        {
            return name is null || !s_neverComeBack.Contains(name);
        }

        if (!_comesBack.TryGetValue(function, out bool comesBack))
        {
            _comesBack.Add(function, comesBack = !function.IsNoReturn && function.Blocks.Exists(static block => block.Instructions is [.., { Op: Opcode.Ret }]));
        }

        return comesBack;
    }

    private static ParameterAttributes[] AttributesOf(Function function) => [.. function.Arguments.Select(static argument => argument.Attributes)];

    /// <summary>The first declaration in C of a function that says what it takes, or null.</summary>
    private Function? DeclarationOf(string name) =>
        ModulesOfC.SelectMany(static module => module.Functions).FirstOrDefault(function => function.Name == name && !function.IsLocal && HasPrototype(function));

    // ---- Calls of C by functions that have no memory ----

    private Function BridgeTo(Callee.OfC callee)
    {
        if (!_bridgeTo.TryGetValue(callee.Function, out var bridge))
        {
            _bridgeTo.Add(callee.Function, bridge = MakeBridge($"machine code's call of {callee.Function.Name}", callee.Function, callee.Type, callee.Attributes));
        }

        return bridge;
    }

    /// <summary>
    /// Makes a function that calls one of C with what a block of registers and the stack have, and writes the result into the
    /// block.
    /// </summary>
    /// <param name="callee">The function; null for one that is called through a pointer, which is the third parameter.</param>
    private Function MakeBridge(string name, Function? callee, FunctionType type, ParameterAttributes[] attributes)
    {
        var bridge = Shell(name, Linkage.Internal, new FunctionType { Return = IRTypes.Void, Params = [IRTypes.Pointer, IRTypes.I64, .. callee is null ? [IRTypes.Pointer] : Array.Empty<IRType>()] }, []);
        var build = BuilderOf(bridge);
        Value block = bridge.Arguments[0], stack = bridge.Arguments[1];
        var variable = type.IsVarArg ? CallingConvention.ListOf(build, build.Block, type, attributes, block, stack) : null;
        foreach (var (register, value) in CallingConvention.Call(
            build, callee ?? (Value)bridge.Arguments[2], type, attributes, register => RegisterBlock.Load(build, block, register), () => stack, variable))
        {
            RegisterBlock.Store(build, block, register, value);
        }

        build.Return(null);
        _bridges.Add(bridge);
        return bridge;
    }

    /// <summary>
    /// Makes the function that has a program come to the signal of an illegal instruction where its processor has none of some
    /// for ciphers, and else does nothing.
    /// </summary>
    private Function CheckOf(CipherInstructions instructions, Function? fault)
    {
        if (_checks.TryGetValue(instructions, out var check))
        {
            return check;
        }

        var (name, has) = instructions == CipherInstructions.Aes ? ("AES", MachineCodeFunctions.HasAes) : ("SHA", MachineCodeFunctions.HasSha2);
        _checks.Add(instructions, check = Shell($"machine code's check for {name}", Linkage.Internal, s_ofPosition, []));
        _bridges.Add(check);
        var build = BuilderOf(check);
        var (found, lacks) = AddBranch(build, check, build.Call(has, IRTypes.I1));
        build.Block = found;
        build.Return(null);

        // (in a function of its own, so that the JIT finds this one small enough to have it in the place of its calls)
        build.Block = lacks;
        build.Call(_illegal ??= MakeIllegal(fault), s_ofPosition, [], [check.Arguments[0]]);
        build.Return(null);
        return check;
    }

    /// <summary>Makes the function that tells the program of an illegal instruction, with the position of the stack or 0.</summary>
    private Function MakeIllegal(Function? fault)
    {
        var function = Shell("machine code's illegal instruction", Linkage.Internal, s_ofPosition, []);
        _bridges.Add(function);
        var build = BuilderOf(function);
        if (fault is null)
        {
            FunctionLifter.EndIllegally(build, null);
            return function;
        }

        var position = function.Arguments[0];
        var (moved, known) = AddBranch(build, function, build.Compare(IntPredicate.Ne, position, InstructionBuilder.Constant(IRTypes.I64, 0)));
        build.Block = moved;
        build.Call(MachineCodeFunctions.SetStack, IRTypes.Void, position);
        build.Branch(known);
        build.Block = known;
        FunctionLifter.EndIllegally(build, fault);
        return function;
    }

    private Function StoreWhereReserved(int bits)
    {
        if (!_reservedStores.TryGetValue(bits, out var function))
        {
            var value = IRTypes.OfBits(bits);
            var type = new FunctionType { Return = IRTypes.I32, Params = [IRTypes.I64, IRTypes.I64, value, value] };
            _reservedStores.Add(bits, function = Shell($"machine code's exclusive store of {bits} bits", Linkage.Internal, type, []));
            _bridges.Add(function);
            var build = BuilderOf(function);
            BasicBlock same = function.AddBlock(new BasicBlock { Type = IRTypes.Label }), other = function.AddBlock(new BasicBlock { Type = IRTypes.Label });
            FunctionLifter.WriteStoreWhereReserved(build, function, same, other);
        }

        return function;
    }

    /// <summary>Ends a block with a branch to two new ones.</summary>
    private static (BasicBlock WhenTrue, BasicBlock WhenFalse) AddBranch(InstructionBuilder build, Function function, Value condition)
    {
        BasicBlock whenTrue = function.AddBlock(new BasicBlock { Type = IRTypes.Label }), whenFalse = function.AddBlock(new BasicBlock { Type = IRTypes.Label });
        build.Branch(condition, whenTrue, whenFalse);
        return (whenTrue, whenFalse);
    }

    private InstructionBuilder BuilderOf(Function function) =>
        new((name, type) => BuiltinOf(_objects[0].Module, name, type)) { Block = function.AddBlock(new BasicBlock { Type = IRTypes.Label }) };

    // ---- Calls through pointers ----

    /// <summary>
    /// Gives each way of calling a function of C whose address is taken a number, and makes the function that calls by them:
    /// what has none is called as machine code is, which is a trap if it is anything else.
    /// </summary>
    private void MakePointerCall(Function function)
    {
        var shapes = new Dictionary<string, (int Number, Function Bridge)>(StringComparer.Ordinal);
        foreach (var taken in FunctionsWithAddresses())
        {
            var attributes = AttributesOf(taken);
            if (taken.TakesRegisters || taken is { IsDeclaration: true, FunctionType.IsVarArg: true } || CallingConvention.ProblemOf(taken.FunctionType, attributes) is not null)
            {
                // (nor can machine code call it by its name)
                continue;
            }

            string key = KeyOf(taken.FunctionType, attributes);
            if (!shapes.TryGetValue(key, out var shape))
            {
                shapes.Add(key, shape = (shapes.Count + 1, MakeBridge($"machine code's call of {taken.FunctionType}", null, taken.FunctionType, attributes)));
            }

            taken.CallShape = shape.Number;
        }

        var build = BuilderOf(function);
        var entry = build.Block;
        Value block = function.Arguments[0], pointer = function.Arguments[1];
        var other = build.Block = function.AddBlock(new BasicBlock { Type = IRTypes.Label });
        build.Call(MachineCodeFunctions.Call, IRTypes.Void, block, pointer);
        build.Return(null);
        var targets = new List<(long, BasicBlock)>();
        foreach (var (number, bridge) in shapes.Values)
        {
            build.Block = function.AddBlock(new BasicBlock { Type = IRTypes.Label });
            targets.Add((number, build.Block));
            build.Call(bridge, bridge.FunctionType, [], [block, build.Call(MachineCodeFunctions.Stack, IRTypes.I64), build.PointerTo(pointer, 0)]);
            build.Return(null);
        }

        build.Block = entry;
        build.Switch(build.Call(MachineCodeFunctions.Shape, IRTypes.I32, pointer), targets, other);
    }

    /// <summary>
    /// Has C call machine code through pointers whose type it does not say. C knows the type of its call, and a processor asks
    /// for no more: the arguments are where that type has them, and what is called takes what it looks for. So there is a
    /// function for each type of a call, which does as those do that C calls by their names.
    /// </summary>
    /// <returns>The functions, none in a program that has no pointer to machine code without a type.</returns>
    private List<Function> MakeCallsOfC()
    {
        if (!FunctionsWithAddresses().Any(static function => function.TakesRegisters))
        {
            return [];
        }

        var made = new Dictionary<string, Function?>(StringComparer.Ordinal);
        foreach (var call in ModulesOfC
            .SelectMany(static module => module.Functions)
            .SelectMany(static function => function.Blocks)
            .SelectMany(static block => block.Instructions)
            .OfType<CallInst>()
            .Where(static call => call.Callee is not (GlobalValue or InlineAsm)))
        {
            string key = KeyOf(call.FunctionType, call.ArgumentAttributes);
            if (!made.TryGetValue(key, out var function))
            {
                made.Add(key, function = MakeCallOfC(call.FunctionType, call.ArgumentAttributes));
            }

            call.ForMachineCode = function;
        }

        return [.. made.Values.OfType<Function>()];
    }

    /// <summary>
    /// Makes a function that calls what a pointer is, machine code, with the arguments of a type; the pointer, as a number, is
    /// one more. Null for a type with which C cannot call machine code by its name either: such a call is a trap.
    /// </summary>
    private Function? MakeCallOfC(FunctionType type, ParameterAttributes[] attributes)
    {
        if (type.IsVarArg || CallingConvention.Result(type.Return) is not { } result)
        {
            return null;
        }

        var function = Shell($"C's call of machine code as {type}", Linkage.Internal, new FunctionType { Return = type.Return, Params = [.. type.Params, IRTypes.I64] }, attributes);
        var build = BuilderOf(function);
        var arguments = CallingConvention.Take(build, type, function.Arguments[..^1]);
        if (arguments.Problem is not null)
        {
            return null;
        }

        var block = RegisterBlock.Allocate(build.Block);
        foreach (var (register, value) in arguments.InRegisters)
        {
            RegisterBlock.Store(build, block, register, value);
        }

        // (what is called may use the stack, which is given back when this function is left)
        var stack = build.Subtract(
            build.Call(MachineCodeFunctions.EnterStack, IRTypes.I64),
            InstructionBuilder.Constant(IRTypes.I64, CallingConvention.AlignUp(arguments.StackSize, CallingConvention.StackAlign)));
        foreach (var (scalar, value) in arguments.OnStack)
        {
            build.Store(value, build.PointerTo(stack, scalar.StackOffset));
        }

        build.Call(MachineCodeFunctions.SetStack, IRTypes.Void, stack);
        build.Call(MachineCodeFunctions.Call, IRTypes.Void, block, function.Arguments[^1]);
        build.Return(type.Return.IsVoid ? null : CallingConvention.Give(build, type.Return, result, register => RegisterBlock.Load(build, block, register)));
        return function;
    }

    /// <summary>The functions that a pointer of the program may be of, and all declarations of those that it does not define.</summary>
    private IEnumerable<Function> FunctionsWithAddresses()
    {
        var found = new HashSet<Function>(ReferenceEqualityComparer.Instance);
        var visited = new HashSet<Constant>(ReferenceEqualityComparer.Instance);
        var undefined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in request.Modules)
        {
            foreach (var variable in module.Globals)
            {
                if (variable.Initializer is { } initializer)
                {
                    Visit(initializer);
                }
            }

            foreach (var constant in module.Functions
                .SelectMany(static function => function.Blocks)
                .SelectMany(static block => block.Instructions)
                .SelectMany(static instruction => instruction.Operands)
                .OfType<Constant>())
            {
                Visit(constant);
            }
        }

        found.UnionWith(request.Modules.SelectMany(static module => module.Functions).Where(function => function.IsDeclaration && !function.IsLocal && undefined.Contains(function.Name!)));
        return request.Modules.SelectMany(static module => module.Functions).Where(found.Contains);

        void Visit(Constant constant)
        {
            if (!visited.Add(constant))
            {
                return;
            }

            switch (constant)
            {
                case ConstantExpr expression:
                    Array.ForEach(expression.Operands, Visit);
                    break;
                case ConstantAggregate aggregate:
                    Array.ForEach(aggregate.Elements, Visit);
                    break;
                case Function { IsBuiltin: true }:
                    break;
                case GlobalValue { Resolved: null } value when value is Function || !value.IsDeclaration:
                    // (a function that was made here has not been resolved)
                    if (value is Function { IsDeclaration: false } made)
                    {
                        found.Add(made);
                    }
                    else if (value is Function)
                    {
                        undefined.Add(value.Name!);
                    }

                    break;
                case Function declaration when _declared.TryGetValue(declaration, out var ofItsType):
                    // (each file of C may declare a function with a type of its own)
                    found.Add(ofItsType.Function);
                    break;
                case GlobalValue { Resolved: { } resolved } when EndOfAliases(resolved) is Function function:
                    found.Add(_entries.ContainsKey(function) && _named.TryGetValue(function, out var version) ? version.Function : function);
                    break;
            }
        }
    }
}
