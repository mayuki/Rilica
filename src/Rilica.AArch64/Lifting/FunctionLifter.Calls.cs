using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Calls, and the branches that leave the function for another.</summary>
/// <remarks>
/// <para>
/// Machine code calls machine code with the registers in a block of memory (<see cref="RegisterBlock"/>): the caller writes
/// what the callee uses, and reads what it changes. All other registers stay values of the caller's. The one with the way
/// back has a number that is a mark: a return goes to the caller, whichever register the way back was moved to.
/// </para>
/// <para>
/// A register that the block does not have when a function returns as it was when it began is one that the function changes,
/// also where the two are the same in the code. So whoever knows nothing of a function can read all of them.
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>What stands for the address where a caller goes on: no address, and nothing that a program would compute.</summary>
    private static readonly ConstantInt s_wayBack = InstructionBuilder.Constant(IRTypes.I64, 0x7265_7475_726E_0001);

    /// <summary>
    /// Functions that return a second time, or to another place than that of their call: a function of machine code has
    /// nothing that they could go back to.
    /// </summary>
    private static readonly HashSet<string> s_returnTwice = ["setjmp", "_setjmp", "sigsetjmp", "__sigsetjmp", "vfork", "getcontext"];

    /// <summary>The block that this function gives to those that it calls: its caller's, or one among its own variables.</summary>
    private Value? _block;

    // Of a function that takes the registers: what they had where it begins, the blocks that return, and what these write
    private readonly Value?[] _atEntry = new Value?[Registers.Count];
    private readonly List<BasicBlock> _returns = [];
    private readonly List<(int Register, Value Value, Instruction Store)> _given = [];
    private readonly List<Value> _stacksGiven = [];

    /// <summary>What was written into the block for a function that is called.</summary>
    private readonly List<(int Register, Value Value)> _passed = [];

    /// <summary>The calls of other functions in machine code that are known, and what is passed with them.</summary>
    private readonly List<CallWithRegisters> _calls = [];

    /// <summary>The calls of functions in machine code that do not come back.</summary>
    private readonly HashSet<CodePlace> _lastCalls = [];

    private readonly HashSet<Instruction> _dropped = new(ReferenceEqualityComparer.Instance);
    private UInt128 _changedByOthers, _changes;

    /// <summary>Returns and branches to other functions, with the way back that they go by, and whether that is in its own register.</summary>
    private readonly List<(CodePlace Place, Value WayBack, bool IsOwn)> _waysBack = [];

    /// <summary>
    /// The branches to functions that <see cref="SeparateFunctions"/> has, with what decides whether such a one is a call and a
    /// return: whether the function is known by itself, and the registers that it would not find as they are.
    /// </summary>
    private readonly List<(CodePlace Target, bool IsKnown, Value WayBack, Value? Stack, Value ReservedAddress)> _leftFor = [];

    /// <summary>The stack pointer where the function begins, of one that has one.</summary>
    private Value? _stackAtEntry;

    private static bool IsWayBack(Value value) => value is ConstantInt { Bits: 64 } number && number.Value == s_wayBack.Value;

    // ---- The registers of a function that takes them ----

    private void TakeRegisters()
    {
        _block = _function.Arguments[0];
        for (int register = 0; register < Registers.Count; register++)
        {
            if (register is LinkRegister or Registers.StackPointer or Registers.StackPosition or Registers.ReservedAddress or Registers.ReservedValue)
            {
                continue;
            }

            _registers.Begin(_entry, register, _atEntry[register] = RegisterBlock.Load(_build, _block, register));
        }

        var position = _stackAtEntry = _atEntry[Registers.StackPointer] = ReadPosition(MachineCodeFunctions.Stack);
        _registers.Begin(_entry, LinkRegister, s_wayBack);
        _registers.Begin(_entry, Registers.StackPointer, position);
        _registers.Begin(_entry, Registers.StackPosition, position);
        BeginWithoutReservation();
    }

    /// <summary>Writes the registers at the returns, once it is known which of them anything writes at all.</summary>
    private void GiveRegisters()
    {
        var others = (UInt128.One << LinkRegister) | (UInt128.One << Registers.StackPointer) | (UInt128.One << Registers.StackPosition) |
            (UInt128.One << Registers.ReservedAddress) | (UInt128.One << Registers.ReservedValue);
        var written = _registers.Written & ~others;
        foreach (var block in _returns)
        {
            var end = block.Instructions[^1];
            block.Instructions.RemoveAt(block.Instructions.Count - 1);
            _build.Block = block;
            foreach (int register in CallSummary.In(written))
            {
                var value = _registers.Read(block, register);
                _given.Add((register, value, RegisterBlock.Store(_build, _block!, register, value)));
            }

            SetStack();
            _stacksGiven.Add(_registers.Read(block, Registers.StackPointer));
            block.Instructions.Add(end);
        }
    }

    /// <summary>Takes out what a return need not write: registers that the caller finds as they were.</summary>
    private void DropWhatIsKept()
    {
        _changes = _changedByOthers;
        foreach (var (register, value) in _passed.Concat(_given.Select(static given => (given.Register, given.Value))))
        {
            if (!ReferenceEquals(Known(value), _atEntry[register]))
            {
                _changes |= UInt128.One << register;
            }
        }

        foreach (var (register, value, store) in _given)
        {
            // (nor is there anything to write of one that holds whatever a function of C left there)
            if ((_changes & (UInt128.One << register)) == UInt128.Zero || Known(value) is ConstantUndef)
            {
                _dropped.Add(store);
            }
        }
    }

    /// <summary>What the function reads of the registers that it is given, once it is known what it uses.</summary>
    private IEnumerable<(int Register, Instruction Value)> Taken()
    {
        var kept = new HashSet<Instruction>(_function.Blocks[0].Instructions, ReferenceEqualityComparer.Instance);
        for (int register = 0; register < Registers.Count; register++)
        {
            if (register != Registers.StackPointer && _atEntry[register] is Instruction value && kept.Contains(value))
            {
                yield return (register, value);
            }
        }
    }

    /// <summary>What those that call the function are to know, once all of it is translated.</summary>
    private CallSummary Summary() => new(
        Taken().Aggregate(UInt128.Zero, static (uses, taken) => uses | (UInt128.One << taken.Register)),
        _changes,
        _stackUse != StackUse.None && !_isOffStack,
        _stacksGiven.TrueForAll(stack => ReferenceEquals(Known(stack), _atEntry[Registers.StackPointer])),
        _returns.Count > 0,
        _isComplete);

    /// <summary>The block for those that this function calls.</summary>
    private Value Block() => _block ??= RegisterBlock.Allocate(_entry);

    // ---- Calls ----

    private void Call(Callee callee)
    {
        switch (callee)
        {
            case Callee.OfMachineCode(var function, var summary):
                _calls.Add(CallWithRegisters(function, summary, block => _build.Call(function, function.FunctionType, [], [block])));
                if (!summary.Returns)
                {
                    _lastCalls.Add(_place);
                }

                break;

            case Callee.OfC ofC:
                CallC(ofC);
                break;

            case Callee.OfNothing(string problem, var name):
                Missing(problem, name);
                ForgetWhatCLoses();
                break;
        }
    }

    /// <summary>A call of what an address in a register is (<c>blr</c>).</summary>
    private void CallThrough(Value address, CodeBlock block)
    {
        if (_callsOf.TryGetValue(block, out var calls) && _place == block.PlaceOf(block.Instructions.Count - 1))
        {
            CallOneOf(address, calls, block);
            return;
        }

        if (ReferenceOf(address) is { } known)
        {
            Call(_context.CalleeOf(_source, known));
            return;
        }

        _callsOfAny.Add((_place, address));
        CallPointer(address);
    }

    /// <summary>A call of whatever an address is, by the program's table of functions.</summary>
    private void CallPointer(Value address)
    {
        var function = _context.PointerCall;
        CallWithRegisters(function, CallSummary.Anything, block => _build.Call(function, function.FunctionType, [], [block, address]));
    }

    /// <summary>
    /// A call of one of several functions that are known, as by a table: each has a block of its own, and which of them it is
    /// to be is written with the jumps by tables (<see cref="JumpWithin"/>).
    /// </summary>
    private void CallOneOf(Value address, (CodePlace Place, BasicBlock Block)[] calls, CodeBlock block)
    {
        _jumpsWithin.Add((_build.Block, _place, address, calls, IsCall: true));
        foreach (var (place, call) in calls)
        {
            _build.Block = call;
            Call(_context.CalleeOf(_source, new Reference(null, 0, place)));
            Leave(block);
        }
    }

    private CallWithRegisters CallWithRegisters(Function callee, CallSummary summary, Action<Value> call)
    {
        var block = Block();
        var made = new CallWithRegisters(callee, [], []);
        foreach (int register in CallSummary.In(summary.Uses))
        {
            if (Pass(block, register) is { } store)
            {
                made.Passed.Add((register, store));
            }
        }

        if (summary.UsesStack)
        {
            _ = ReadStack();
            _handsStackOn = true;
        }

        SetStack();
        call(block);
        _registers.Write(_build.Block, LinkRegister, s_wayBack);
        foreach (int register in CallSummary.In(summary.Changes))
        {
            var before = _registers.Read(_build.Block, register);
            var value = RegisterBlock.Load(_build, block, register);
            made.Read.Add((register, value));
            var at = new RegisterAt(_place, register);
            if (_expected.ContainsKey(at))
            {
                _build.Call(MachineCodeFunctions.Expect, IRTypes.Void, value, before);
                continue;
            }

            _changedByOthers |= UInt128.One << register;
            _beforeCall.Add(value, new BeforeCall(before, made.Passed.Exists(passed => passed.Register == register) ? at : null));
            _registers.Write(_build.Block, register, value);
        }

        if (!summary.KeepsStack)
        {
            ReadStackAgain();
        }

        return made;
    }

    /// <summary>Writes a register for a function that is called, where it has something.</summary>
    private Instruction? Pass(Value block, int register)
    {
        var value = _registers.Read(_build.Block, register);
        if (value is ConstantUndef)
        {
            return null;
        }

        _passed.Add((register, value));
        return RegisterBlock.Store(_build, block, register, value);
    }

    private void CallC(Callee.OfC callee)
    {
        string? problem = s_returnTwice.Contains(callee.Function.Name!)
            ? "a call from machine code of a function that returns twice"
            : callee is { Type.IsVarArg: true, Function.IsDeclaration: true }
            ? "a call from machine code of a function of the host that takes any number of arguments"
            : CallingConvention.ProblemOf(callee.Type, callee.Attributes);
        if (problem is not null)
        {
            Missing(problem, $"of {callee.Function.Name}");
            ForgetWhatCLoses();
            return;
        }

        SetStack();
        List<(int Register, Value Value)> results;
        if (callee.Type.IsVarArg || (_function.TakesRegisters && callee.Type.Return.IsAggregate))
        {
            // C returns such a value in memory, of which this function has none. Variable arguments are where the function
            // that has them would have saved the registers, and maybe on the stack
            var block = Block();
            var bridge = _context.BridgeTo(callee);
            long stackSize = callee.Type.IsVarArg ? long.MaxValue : CallingConvention.Arguments(callee.Type, callee.Attributes).StackSize;
            foreach (int register in CallingConvention.RegistersOf(callee.Type, callee.Attributes))
            {
                Pass(block, register);
            }

            _build.Call(bridge, bridge.FunctionType, [], [block, stackSize > 0 ? ReadStack() : InstructionBuilder.Constant(IRTypes.I64, 0)]);
            results = [.. CallingConvention.Result(callee.Type.Return)!
                .SelectMany(CallingConvention.RegistersOf)
                .Select(register => (register, RegisterBlock.Load(_build, block, register)))];
            foreach (var (register, _) in results)
            {
                _changedByOthers |= UInt128.One << register;
            }
        }
        else
        {
            results = CallingConvention.Call(_build, callee.Function, callee.Type, callee.Attributes, Read64, ReadStack);
        }

        ForgetWhatCLoses();
        foreach (var (register, value) in results)
        {
            _registers.Write(_build.Block, register, value);
        }
    }

    /// <summary>After a call of a function of C: what it need not keep has whatever it left there.</summary>
    private void ForgetWhatCLoses()
    {
        foreach (int register in CallingConvention.LostRegisters)
        {
            _registers.Write(_build.Block, register, InstructionBuilder.Undefined(Registers.TypeOf(register)));
        }

        _registers.Write(_build.Block, LinkRegister, s_wayBack);
    }

    // ---- Branches to other functions ----

    /// <summary>A branch to another function, which returns to this one's caller: a call, and a return.</summary>
    private void LeaveFor(Callee callee)
    {
        _waysBack.Add((_place, Read64(LinkRegister), IsOwn: true));
        Call(callee);
        Return();
    }

    /// <summary>The same, by an instruction that may have a condition.</summary>
    private void LeaveFor(A64Instruction instruction, CodeBlock block)
    {
        var callee = _context.CalleeOf(_source, _source.ReferenceOf(_place, instruction));
        if (block.Next is not null)
        {
            var leaving = _function.AddBlock(new BasicBlock { Type = IRTypes.Label });
            _registers.Add(leaving, _build.Block);
            _build.Branch(ConditionOf(instruction), leaving, _blockOf[block.Next]);
            _build.Block = leaving;
        }

        if (_source.PlaceOf(_place, instruction) is { } target)
        {
            _leftFor.Add((
                target,
                callee is Callee.OfMachineCode { Summary.IsComplete: true },
                Read64(LinkRegister),
                HasStack ? _registers.Read(_build.Block, Registers.StackPointer) : null,
                _registers.Read(_build.Block, Registers.ReservedAddress)));
        }

        LeaveFor(callee);
    }

    /// <summary>
    /// Adds the functions to the parts of this one that it branches to in a way which is no call and return. Returns whether
    /// there are more than before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is one where the function that is branched to finds the stack as this one did, with the way back in its register and
    /// no exclusive load that waits for its store. Else it is the rest of this function rather than one of its own.
    /// </para>
    /// <para>
    /// One that is being translated at the moment has led here: with calls the two could be within each other without an end,
    /// where the machine code has a loop. One that is not complete may be so as a part of what it goes on for: it takes the
    /// stack pointer or the way back out of another register, say.
    /// </para>
    /// </remarks>
    private bool FindParts(HashSet<CodePlace> parts)
    {
        bool isMore = false;
        var known = new Dictionary<Value, bool>(ReferenceEqualityComparer.Instance);
        foreach (var (target, isKnown, wayBack, stack, reserved) in _leftFor)
        {
            if (!isKnown || !IsTrueOfAll(wayBack, IsSavedWayBack) || (stack is not null && !ReferenceEquals(Known(stack), _stackAtEntry)) || !IsTrueOfAll(reserved, IsNoReservation))
            {
                isMore |= parts.Add(target);
            }
        }

        return isMore;

        bool IsSavedWayBack(Value value) => IsWayBack(value) || (value is LoadInst { Operands: [var place] } && IsOfStack(place, known));
    }

    /// <summary>Whether something is so of all that a value may be, where ways or a choice join several.</summary>
    private bool IsTrueOfAll(Value value, Predicate<Value> isTrue)
    {
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        return IsTrueOf(value);

        bool IsTrueOf(Value one) => !seen.Add(one = Known(one)) || one switch
        {
            PhiInst phi => Array.TrueForAll(phi.Operands, IsTrueOf),
            Instruction { Op: Opcode.Select, Operands: [_, var some, var other] } => IsTrueOf(some) && IsTrueOf(other),
            _ => isTrue(one),
        };
    }
}
