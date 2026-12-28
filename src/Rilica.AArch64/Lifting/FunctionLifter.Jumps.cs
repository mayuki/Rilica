using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Jumps to a place that is in a register: returns, and jumps and calls by a table.</summary>
/// <remarks>
/// <para>
/// Where a jump goes is read from the value of the register: a place of the code itself, or one that is computed from an
/// element of a table that nothing writes. What is computed is done here for every element that the table has, with the
/// addresses in it as they are in the object. The jump is then a branch by the number of the element.
/// </para>
/// <para>
/// The branches that are found so make more of the function (<see cref="Lift"/>), and join more ways at the places where they
/// go. More of them than there are: a table for two jumps, one after the other, is one that each goes by all of. So the
/// register may have one of several values in the end. Each that is a place then has a number, and what is joined for the
/// jump are the numbers.
/// </para>
/// <para>
/// A call by a table is a branch by a number as well, to a call of each function. One that is not understood is a call of
/// whatever the register has (<see cref="CallThrough"/>), of which nothing is known. That such a call leaves the address of
/// the table alone which the next goes by is not known either, before both are found. So they are looked for as if calls left
/// everything alone, and what is found so has to be true of the next translation, which knows the functions.
/// </para>
/// <para>
/// A compiler keeps the address of a table over calls: in a register that the functions which it calls leave alone, or in
/// the function's frame. Of a function that is called through a pointer nothing is known, of one that puts the register away
/// and back not always that it is the same again, and of a frame that others have addresses in not what they store there.
/// Where a jump goes by it, the function is translated for the address that it was, and the program ends if it is another
/// (<see cref="_expected"/>).
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>What a table may have at most: more is no table.</summary>
    private const int MostElements = 1 << 14;

    /// <summary>How many places are looked at for what the number of an element is compared with.</summary>
    private const int MostAsked = 500;

    private const string ReturnOrJump = "a return of machine code to a place that is one of the function's own, or its caller's";
    private const string ReturnToUnknown = "a return of machine code by a register of which it is not known that it has the way back";

    /// <summary>The jumps, with what the register has.</summary>
    private readonly List<(CodePlace Place, Value Value)> _jumps = [];

    /// <summary>The jumps to what is taken for the address of a function, with the register.</summary>
    private readonly List<(CodePlace Place, Value Value, uint Register)> _jumpsToOthers = [];

    /// <summary>What the constants stand for that this function has the address of.</summary>
    private readonly Dictionary<Constant, Reference> _references = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The jumps to places of the function, and the calls of functions, which are written once it is known what the register
    /// has: with a block for each place.
    /// </summary>
    private readonly List<(BasicBlock Block, CodePlace Place, Value Value, (CodePlace Place, BasicBlock Block)[] Targets, bool IsCall)> _jumpsWithin = [];

    /// <summary>The calls of what is in a register, with what it has.</summary>
    private readonly List<(CodePlace Place, Value Value)> _callsOfAny = [];

    /// <summary>The calls by a table that turned out not to go by it.</summary>
    private readonly List<CodePlace> _mistakenCalls = [];

    /// <summary>
    /// Whether calls are taken to leave registers alone, to find out what they call, or where a jump goes: all registers, or
    /// those that functions keep for their callers.
    /// </summary>
    private Guess _guess;

    private enum Guess
    {
        None,
        CallsLeaveRegisters,
        CallsLeaveKeptRegisters,
    }

    /// <summary>A register, and the instruction that gives it a value.</summary>
    private readonly record struct RegisterAt(CodePlace Place, int Register);

    /// <summary>
    /// The registers that are taken to have after a call what they had before (null), or after a load from the frame the one
    /// address that is stored there, since a jump by a table goes by it. It is looked at when the program runs.
    /// </summary>
    private readonly IReadOnlyDictionary<RegisterAt, Reference?> _expected;

    /// <summary>What was taken for granted so for the jump that is looked at.</summary>
    private readonly Dictionary<RegisterAt, Reference?> _guessed = [];

    /// <summary>The loads of a whole general register.</summary>
    private readonly List<(RegisterAt At, LoadInst Load)> _loads = [];

    /// <summary>Those of them from places of the frame where nothing but one address is stored before, with this, once it was asked for.</summary>
    private Dictionary<Value, (RegisterAt At, Value Address)>? _loadsOfAddresses;
    private readonly Dictionary<Value, Value> _guesses = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The addresses, one of several, that the elements are at from which a register has its value, by this value: they say
    /// which place it is.
    /// </summary>
    private readonly Dictionary<Value, Value> _chosenBy = new(ReferenceEqualityComparer.Instance);

    /// <summary>The places that one value is the address of: by a number, or one place. There is none for a value that is only a number.</summary>
    /// <param name="Value">The value, or the address of the element that it has its places from (<see cref="_chosenBy"/>).</param>
    /// <param name="Table">The section with the table.</param>
    /// <param name="Elements">Where the elements are in it that are the table's for certain.</param>
    private sealed record Destinations(Value Value, Value? Number, List<(long Number, CodePlace Place)> Places, ElfSection? Table, List<long> Elements);

    /// <summary>
    /// A number that may be an address: one in something, less one in something else. The two are a section or a name, and
    /// the number is that of the bytes from their starts.
    /// </summary>
    private readonly record struct Address(object? In, object? Less, ulong Number);

    /// <summary>What an address that is known stands for, as a number or a pointer, or null.</summary>
    private Reference? ReferenceOf(Value value)
    {
        var pointer = value is ConstantExpr { Op: Opcode.PtrToInt, Operands: [var same] } ? same : value;
        if (pointer is not IR.Constant { Type: PointerType })
        {
            return null;
        }

        long offset = 0;
        if (pointer is ConstantExpr { Op: Opcode.GetElementPtr, Operands: [var start, ConstantInt by] })
        {
            (pointer, offset) = (start, by.SExtValue);
        }

        return !_references.TryGetValue((IR.Constant)pointer, out var reference) ? null
            : reference.IsCode ? reference with { Code = reference.Code with { Offset = reference.Code.Offset + (int)offset } }
            : reference with { Offset = offset };
    }

    /// <summary>
    /// <c>br</c> and <c>ret</c>. A return goes to the caller, by <c>x30</c> whatever that has, but for a place of its code
    /// that the function itself has put there: what is loaded into it from memory is what was saved before. Assembly that
    /// keeps the way back in another register returns by that one, which has to have it (<see cref="FindProblems"/>).
    /// </summary>
    private void Jump(A64Instruction instruction, CodeBlock block)
    {
        bool isReturn = instruction.Encoding == A64Encoding.RET_64R_branch_reg;
        var value = Read64(instruction.Rn);
        _jumps.Add((_place, value));
        if (block.Targets.Count > 0)
        {
            _jumpsWithin.Add((_build.Block, _place, value, [.. block.Targets.Select(target => (target.Start, _blockOf[target]))], IsCall: false));
        }
        else if (isReturn || IsWayBack(value))
        {
            _waysBack.Add((_place, value, IsOwn: isReturn && instruction.Rn == LinkRegister));
            Return();
        }
        else if (ReferenceOf(value) is { } known)
        {
            if (known.IsCode)
            {
                // (it is a part of this function, which the next translation has)
                _build.Trap();
            }
            else
            {
                LeaveFor(_context.CalleeOf(_source, known));
            }
        }
        else
        {
            // (it has to be another function's: whether it can be shows once all of this one is there)
            _jumpsToOthers.Add((_place, value, instruction.Rn));
            _waysBack.Add((_place, Read64(LinkRegister), IsOwn: true));
            if (MayBeSaved(value))
            {
                ReturnIfWayBack(value);
            }

            CallPointer(value);
            Return();
        }
    }

    /// <summary>
    /// Whether a value may be one that the function has saved before: loaded from memory, and not what a register has at its
    /// start, which its caller may have put there for something else.
    /// </summary>
    private bool MayBeSaved(Value value) => Known(value) is var known and (LoadInst or PhiInst or Instruction { Op: Opcode.Select }) && Array.IndexOf(_atEntry, known) < 0;

    /// <summary>
    /// Goes back to the caller if a value says so: the way back is saved on the stack as the address of a function is, and
    /// only once it is loaded it shows which of them it is.
    /// </summary>
    private void ReturnIfWayBack(Value value)
    {
        var before = _build.Block;
        BasicBlock returning = _function.AddBlock(new BasicBlock { Type = IRTypes.Label }), calling = _function.AddBlock(new BasicBlock { Type = IRTypes.Label });
        _registers.Add(returning, before);
        _registers.Add(calling, before);
        _build.Branch(_build.Compare(IntPredicate.Eq, value, s_wayBack), returning, calling);
        _build.Block = returning;
        Return();
        _build.Block = calling;
    }

    /// <summary>Writes the jumps to places of the function and the calls by tables, once all else is there.</summary>
    private void JumpWithin()
    {
        foreach (var (at, place, value, targets, isCall) in _jumpsWithin)
        {
            (_build.Block, _place) = (at, place);
            var ways = FindDestinations(value, isCall);
            var found = ways?.SelectMany(static way => way.Places).Select(static way => way.Place).ToHashSet();
            bool isReturn = ways?.Exists(static way => IsWayBack(way.Value)) is true;
            if (isReturn || found is null || !found.SetEquals(targets.Select(static target => target.Place)))
            {
                // (the branches are there, so the code has to have them)
                if (isCall)
                {
                    _mistakenCalls.Add(place);
                }
                else
                {
                    Missing(isReturn ? ReturnOrJump : "a jump of machine code by a table that is chosen in a way which is not understood");
                }

                _build.Switch(InstructionBuilder.Constant(IRTypes.I64, -1), targets.Select(static (target, i) => ((long)i, target.Block)), TrapBlock());
                continue;
            }

            foreach (var way in ways!)
            {
                way.Elements.ForEach(element => _context.NoteTable(way.Table!, element, isCall));
                if (way.Table is not null)
                {
                    NoteBases(way.Value, []);
                }
            }

            var blocks = targets.ToDictionary(static target => target.Place, static target => target.Block);
            if (ways is [var only] && ReferenceEquals(only.Value, Known(value)))
            {
                if (only.Number is null)
                {
                    _build.Branch(blocks[only.Places[0].Place]);
                }
                else
                {
                    _build.Switch(only.Number, only.Places.Select(way => (way.Number, blocks[way.Place])), TrapBlock());
                }

                continue;
            }

            var number = NumberOfWay(Known(value), ways, out var firsts);
            _build.Switch(number, ways.SelectMany(way => way.Places.Select(place => (firsts[way.Value] + place.Number, blocks[place.Place]))), TrapBlock());
        }
    }

    /// <summary>Notes the places in the code that an address of others is computed from.</summary>
    private void NoteBases(Value value, HashSet<Value> seen)
    {
        value = Known(value);
        if (ReferenceOf(value) is { IsCode: true } reference)
        {
            _context.NoteBase(reference.Code);
        }
        else if (value is Instruction { Operands: var operands } and not CallInst && seen.Add(value))
        {
            Array.ForEach(operands, operand => NoteBases(operand, seen));
        }
    }

    /// <summary>
    /// The number of the place that a value is, where it is one of several: joined and chosen as the value is. What is no
    /// place has the number -1.
    /// </summary>
    /// <param name="firsts">The number of the first place of each value that is some.</param>
    private Value NumberOfWay(Value value, List<Destinations> ways, out Dictionary<Value, long> firsts)
    {
        var none = InstructionBuilder.Constant(IRTypes.I64, -1);
        var starts = firsts = new Dictionary<Value, long>(ReferenceEqualityComparer.Instance);
        var numbers = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        var current = _build.Block;
        long next = 0;
        foreach (var way in ways)
        {
            if (way.Places.Count == 0)
            {
                numbers.Add(way.Value, none);
                continue;
            }

            long count = way.Places[^1].Number + 1;
            starts.Add(way.Value, next);
            numbers.Add(way.Value, way.Number is null ? InstructionBuilder.Constant(IRTypes.I64, next) : After((Instruction)way.Value, () =>
            {
                var element = _build.ZeroExtend(way.Number, IRTypes.I64);
                return _build.Select(
                    _build.Compare(IntPredicate.Ult, element, InstructionBuilder.Constant(IRTypes.I64, count)),
                    _build.Add(element, InstructionBuilder.Constant(IRTypes.I64, next)),
                    none);
            }));
            next += count;
        }

        var result = Number(value);
        _build.Block = current;
        return result;

        Value Number(Value of)
        {
            of = Known(of);
            of = _chosenBy.TryGetValue(of, out var address) ? address : of;
            if (numbers.TryGetValue(of, out var number))
            {
                return number;
            }

            if (of is PhiInst joined)
            {
                var phi = new PhiInst { Op = Opcode.Phi, Type = IRTypes.I64, IncomingBlocks = joined.IncomingBlocks, Parent = joined.Parent };
                numbers.Add(of, phi);
                phi.Operands = [.. joined.Operands.Select(Number)];
                joined.Parent.Instructions.Insert(0, phi);
                return phi;
            }

            var choice = (Instruction)of;
            var (one, other) = (Number(choice.Operands[1]), Number(choice.Operands[2]));
            if (!numbers.TryGetValue(of, out number))
            {
                // (else it is one of those that a loop has joined, and was met on the way through that)
                numbers.Add(of, number = After(choice, () => _build.Select(choice.Operands[0], one, other)));
            }

            return number;
        }

        // Writes behind an instruction that is there
        Value After(Instruction instruction, Func<Value> write)
        {
            var block = instruction.Parent!;
            int at = block.Instructions.IndexOf(instruction) + 1, count = block.Instructions.Count;
            _build.Block = block;
            var written = write();
            var added = block.Instructions[count..];
            block.Instructions.RemoveRange(count, added.Count);
            block.Instructions.InsertRange(at, added);
            return written;
        }
    }

    /// <summary>A block for what cannot be, such as an element after the end of a table.</summary>
    private BasicBlock TrapBlock()
    {
        var current = _build.Block;
        var trap = _build.Block = _function.AddBlock(new BasicBlock { Type = IRTypes.Label });
        _build.Trap();
        _build.Block = current;
        return trap;
    }

    private static string OriginOf(uint register, Value value) => $"x{register} " + value switch
    {
        Instruction { Op: Opcode.PtrToInt, Operands: [Argument] } => "has what the caller left there",
        Instruction { Op: Opcode.PtrToInt, Operands: [CallInst] } => "is what a function left there",
        LoadInst => "is loaded from memory",
        PhiInst => "has one of several values",
        CallInst => "is what a function left there",
        ConstantUndef or Argument => "has what the caller left there",
        _ => "is computed",
    };

    /// <summary>
    /// Finds where the jumps go, once all of the function is translated, and adds it to what is known. Returns whether there
    /// is more than before.
    /// </summary>
    /// <param name="expected">Gets what has to be true for it (<see cref="_expected"/>).</param>
    private bool FindJumps(Dictionary<CodePlace, List<CodePlace>> known, Dictionary<RegisterAt, Reference?> expected)
    {
        bool isMore = false;
        foreach (var (at, value) in _jumps)
        {
            if ((FindDestinations(value) ?? FindDestinationsByGuess(value, expected, ref isMore)) is not { } ways)
            {
                continue;
            }

            if (!known.TryGetValue(at, out var places))
            {
                known.Add(at, places = []);
            }

            foreach (var (_, place) in ways.SelectMany(static way => way.Places))
            {
                if (!places.Contains(place))
                {
                    places.Add(place);
                    isMore = true;
                }
            }
        }

        return isMore;
    }

    /// <summary>
    /// Finds where a jump goes if calls leave the registers alone that functions are to keep for their callers, and nothing
    /// that is not seen here stores in the frame where an address is.
    /// </summary>
    private List<Destinations>? FindDestinationsByGuess(Value value, Dictionary<RegisterAt, Reference?> expected, ref bool isMore)
    {
        _guess = Guess.CallsLeaveKeptRegisters;
        _loadsOfAddresses ??= FindLoadsOfAddresses();
        _guesses.Clear();
        _guessed.Clear();
        var ways = FindDestinations(value);
        _guesses.Clear();
        _guess = Guess.None;
        if (ways is not null)
        {
            foreach (var (at, address) in _guessed)
            {
                isMore |= expected.TryAdd(at, address);
            }
        }

        return ways;
    }

    private Dictionary<Value, (RegisterAt, Value)> FindLoadsOfAddresses()
    {
        var result = new Dictionary<Value, (RegisterAt, Value)>(ReferenceEqualityComparer.Instance);
        var withAddresses = StoresInFrame.Values.SelectMany(static stores => stores).Where(store => ReferenceOf(store.Value) is not null).Select(static store => store.Offset).ToHashSet();
        foreach (var (at, load) in _loads)
        {
            if (OffsetInFrame(load.Operands[0]) is { } offset && withAddresses.Contains(offset) && StoredBefore(load) is { } stored && ReferenceOf(stored) is not null)
            {
                result.Add(load, (at, stored));
            }
        }

        return result;
    }

    /// <summary>What each block stores in the frame, by the places of the stores in it.</summary>
    private Dictionary<BasicBlock, List<(int At, long Offset, long End, Value Value)>> StoresInFrame => _storesInFrame ??= FindStoresInFrame();

    private Dictionary<BasicBlock, List<(int At, long Offset, long End, Value Value)>>? _storesInFrame;

    private Dictionary<BasicBlock, List<(int At, long Offset, long End, Value Value)>> FindStoresInFrame()
    {
        var result = new Dictionary<BasicBlock, List<(int At, long Offset, long End, Value Value)>>(ReferenceEqualityComparer.Instance);
        foreach (var block in _function.Blocks)
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                if (block.Instructions[i] is StoreInst { Operands: [var value, var place] } && OffsetInFrame(place) is { } offset)
                {
                    if (!result.TryGetValue(block, out var stores))
                    {
                        result.Add(block, stores = []);
                    }

                    stores.Add((i, offset, offset + value.Type.Size, Known(value)));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The one value that was stored last on all ways to a load from the frame, in the place that it is from; null if there
    /// are several, or the load is from elsewhere. (A compiler has several variables in one place, one after the other.)
    /// </summary>
    private Value? StoredBefore(LoadInst load)
    {
        if (!_storedBefore.TryGetValue(load, out var stored))
        {
            _storedBefore.Add(load, stored = FindStoredBefore(load));
        }

        return stored;
    }

    private readonly Dictionary<LoadInst, Value?> _storedBefore = new(ReferenceEqualityComparer.Instance);

    private Value? FindStoredBefore(LoadInst load)
    {
        if (OffsetInFrame(load.Operands[0]) is not { } offset)
        {
            return null;
        }

        long end = offset + load.Type.Size;
        Value? result = null;
        var seen = new HashSet<BasicBlock>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(BasicBlock Block, int End)>([(load.Parent, load.Parent.Instructions.IndexOf(load))]);
        while (pending.TryPop(out var next))
        {
            if (StoresInFrame.GetValueOrDefault(next.Block)?.FindLast(store => store.At < next.End && store.Offset < end && offset < store.End) is { Value: { } stored } last)
            {
                if (last.Offset != offset || last.End != end || !Registers.AreSame(result ??= stored, stored))
                {
                    return null;
                }

                continue;
            }

            foreach (var before in _registers.Before(next.Block))
            {
                if (seen.Add(before))
                {
                    pending.Push((before, before.Instructions.Count));
                }
            }
        }

        return result;
    }

    /// <summary>How far an address is from where the stack was when the function began, if that is a number and calls leave the stack where it is.</summary>
    private long? OffsetInFrame(Value address)
    {
        long offset = 0;
        while (true)
        {
            address = Known(address);
            if (ReferenceEquals(address, _stackAtEntry))
            {
                return offset;
            }

            switch (address)
            {
                case Instruction { Op: Opcode.Add, Operands: [var start, ConstantInt by] }:
                    (address, offset) = (start, offset + by.SExtValue);
                    break;
                case GetElementPtrInst { SourceElementType: IntType { Bits: 8 }, Operands: [var start, ConstantInt by] }:
                    (address, offset) = (start, offset + by.SExtValue);
                    break;
                case Instruction { Op: Opcode.IntToPtr or Opcode.PtrToInt, Operands: [var same] }:
                    address = same;
                    break;
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Finds what the calls by registers call, once all of the function is translated, and adds it to what is known. Returns
    /// whether there is more than before.
    /// </summary>
    /// <param name="ofAny">The calls that were taken for ones by a table and are none.</param>
    private bool FindCallees(Dictionary<CodePlace, List<CodePlace>> known, HashSet<CodePlace> ofAny)
    {
        bool isMore = false;
        _guess = Guess.CallsLeaveRegisters;
        foreach (var (at, value) in _callsOfAny)
        {
            if (!ofAny.Contains(at) && FindDestinations(value, ofCall: true) is { } ways)
            {
                known.Add(at, [.. ways.SelectMany(static way => way.Places).Select(static way => way.Place).Distinct()]);
                isMore = true;
            }
        }

        _guess = Guess.None;
        return isMore;
    }

    /// <summary>What shows only when all of the function is there.</summary>
    private Dictionary<CodePlace, (string Text, string? Note)> FindProblems()
    {
        var problems = new Dictionary<CodePlace, (string, string?)>();
        var known = new Dictionary<Value, bool>(ReferenceEqualityComparer.Instance);
        foreach (var (place, value) in _stackWrites)
        {
            if (!IsOfStack(value, known))
            {
                problems.TryAdd(place, ("a switch of machine code to another stack", null));
            }
        }

        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        foreach (var (place, value, isOwn) in _waysBack)
        {
            seen.Clear();
            if (MayBeCode(value))
            {
                problems.TryAdd(place, (ReturnOrJump, null));
                continue;
            }

            seen.Clear();
            if (!isOwn && !HasWayBack(value))
            {
                problems.TryAdd(place, (ReturnToUnknown, null));
            }
        }

        foreach (var (place, value, register) in _jumpsToOthers)
        {
            seen.Clear();
            if (register == LinkRegister || !MayBeFunction(value))
            {
                problems.TryAdd(place, ("a jump of machine code through a register that no table explains", OriginOf(register, value)));
            }
        }

        return problems;

        // Something that was not computed here: from the caller, a function, a variable, or constants with functions in them.
        // (Else what nothing writes is a table that is not understood.) Nothing, or what nobody knows, is one of several values
        // where the way with it does not come here, but the code does not say so
        bool MayBeFunction(Value value)
        {
            value = Known(value);
            return !seen.Add(value) || value switch
            {
                PhiInst phi => Array.TrueForAll(phi.Operands, operand => Known(operand) is ConstantUndef || InstructionBuilder.IsZero(Known(operand)) || MayBeFunction(operand)),
                Instruction { Op: Opcode.Select, Operands: [_, var one, var other] } => MayBeFunction(one) && MayBeFunction(other),
                LoadInst { Operands: [var place] } => ConstantsOf(place) is not var (section, offset) || _source.HasFunctions(section, offset),
                CallInst or Argument => true,
                Instruction { Op: Opcode.PtrToInt, Operands: [CallInst or Argument] } => true,
                _ => ReferenceOf(value) is { IsCode: false },
            };
        }

        // Where the constants are that a place is one of
        (ElfSection Section, long Offset)? ConstantsOf(Value value)
        {
            value = Known(value);
            if (!seen.Add(value))
            {
                return null;
            }

            if (ReferenceOf(value) is { } reference)
            {
                return _source.AddressOf(reference) is (ElfSection section, var offset) ? (section, (long)offset) : null;
            }

            return value is Instruction { Operands: var operands } and not LoadInst
                ? operands.Select(ConstantsOf).FirstOrDefault(static constants => constants is not null)
                : null;
        }

        bool MayBeCode(Value value)
        {
            value = Known(value);
            return seen.Add(value) && value switch
            {
                PhiInst phi => Array.Exists(phi.Operands, MayBeCode),
                Instruction { Op: Opcode.Select, Operands: [_, var one, var other] } => MayBeCode(one) || MayBeCode(other),
                _ => ReferenceOf(value) is { IsCode: true },
            };
        }

        // (a call that may change every register mostly does not)
        bool HasWayBack(Value value)
        {
            value = Known(value);
            return !seen.Add(value) || value switch
            {
                _ when _beforeCall.TryGetValue(value, out var before) => HasWayBack(before.Value),
                PhiInst phi => Array.TrueForAll(phi.Operands, HasWayBack),
                Instruction { Op: Opcode.Select, Operands: [_, var one, var other] } => HasWayBack(one) && HasWayBack(other),
                _ => IsWayBack(value),
            };
        }
    }

    /// <summary>
    /// What a value is if calls leave all registers alone: that from before the calls after which it was read, also where a
    /// loop has them.
    /// </summary>
    private Value BeforeCalls(Value value)
    {
        if (_guesses.TryGetValue(value, out var known))
        {
            return known;
        }

        var (asked, only) = (value, default(Value));
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Value>([value]);
        while (pending.TryPop(out var next))
        {
            next = Registers.Replaced(next, _replaced);
            if (!seen.Add(next))
            {
                continue;
            }

            if (IsLeftAlone(next) is { } before)
            {
                pending.Push(before);
            }
            else if (next is PhiInst phi)
            {
                Array.ForEach(phi.Operands, pending.Push);
            }
            else if (only is null)
            {
                only = next;
            }
            else if (!Registers.AreSame(only, next))
            {
                // (several values: whoever asks looks at each)
                only = null;
                break;
            }
        }

        for (; only is null && IsLeftAlone(value) is { } before; value = Registers.Replaced(before, _replaced))
        {
        }

        return _guesses[asked] = only ?? value;

        // What the register had before the call that a value is read after, if the guess is that the call leaves it alone, and
        // what the frame has where a value is loaded from
        Value? IsLeftAlone(Value read)
        {
            bool isAfterCall = _beforeCall.TryGetValue(read, out var call);
            if (_guess == Guess.CallsLeaveRegisters)
            {
                return isAfterCall ? call.Value : null;
            }

            if (isAfterCall)
            {
                if (call.Passed is not { } passed || !CallingConvention.IsKept(passed.Register))
                {
                    return null;
                }

                _guessed[passed] = null;
                return call.Value;
            }

            if (_loadsOfAddresses?.TryGetValue(read, out var load) is true)
            {
                _guessed[load.At] = ReferenceOf(load.Address);
                return load.Address;
            }

            return _stackBefore.GetValueOrDefault(read);
        }
    }

    // ---- Tables ----

    /// <summary>
    /// Where a jump goes that a value is the address of, for each of those that the value may be; null where that is not
    /// known of one, or none is a place.
    /// </summary>
    /// <param name="ofCall">
    /// Whether it is a call, which may go to other functions than those of the object: then all have to be places.
    /// </param>
    private List<Destinations>? FindDestinations(Value value, bool ofCall = false)
    {
        var result = new List<Destinations>();
        var seen = new Dictionary<Value, Value?>(ReferenceEqualityComparer.Instance);
        return Find(value, null) && result.Exists(static way => way.Places.Count > 0) ? result : null;

        // (an address of elements says which place it is for one value only)
        bool Find(Value value, (Value Value, Value Address)? element)
        {
            value = Known(value);
            if (!seen.TryAdd(value, element?.Value))
            {
                return ReferenceEquals(seen[value], element?.Value);
            }

            switch (value)
            {
                case PhiInst phi:
                    return Array.TrueForAll(phi.Operands, operand => Find(operand, element));
                case Instruction { Op: Opcode.Select, Operands: [_, var one, var other] }:
                    return Find(one, element) && Find(other, element);
            }

            if (FindDestinationsOfOne(value, element, ofCall) is { } way)
            {
                result.Add(way);
                return true;
            }

            // The table is one of several, or the element is
            if (element is null && FindElement(value, []) is { } load && FindNumber(load.Operands[0]) is ({ } address, { In: null }, _) &&
                address is PhiInst or Instruction { Op: Opcode.Select })
            {
                _chosenBy[value] = address;
                return Find(address, (value, address));
            }

            return false;
        }
    }

    /// <param name="value">What is computed from an element of a table, or a place.</param>
    /// <param name="element">What is computed from an element that is at an address, one of whose values the first one is.</param>
    private Destinations? FindDestinationsOfOne(Value value, (Value Value, Value Address)? element, bool ofCall)
    {
        var (computed, address) = element is var (last, chosen) ? (last, chosen) : (value, null);
        if (AddressOf(value) is { } known && address is null)
        {
            return PlaceOf(known) is { } only ? new Destinations(value, null, [(0, only)], null, []) : IsNoAddress(known) ? None() : null;
        }

        if (address is null && value is ConstantUndef or Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: <= 32 } }] })
        {
            return None();
        }

        if (FindElement(computed, []) is not { } load)
        {
            return null;
        }

        // Where the elements are, by a number, if there is not only one
        var (number, start, step) = FindNumber(address is null ? load.Operands[0] : value) ?? default;
        if (number is null && (address is null || AddressOf(value) is null))
        {
            return null;
        }

        if (AddressOfElement(0) is not { In: ElfSection section, Less: null } first)
        {
            return null;
        }

        var places = new List<(long Number, CodePlace Place)>();
        var elements = new List<long>();
        int size = (int)load.Type.Size, each = Math.Max(1, size / Math.Max(1, step));
        var (end, isKnown) = number is null ? ((long)first.Number + size, true) : _source.EndOfTable(section, (long)first.Number);
        long largest = isKnown ? long.MaxValue : LargestOf(number!, load.Parent);

        // (a table may have a 0 for what there is not, also at its start)
        long begin = 0;
        while (number is not null && IsHole(begin) && begin + each <= largest && PlaceOfElement(begin + each) + size <= end)
        {
            begin += each;
        }

        if (Computed((ulong)begin) is { } one && IsNoAddress(one))
        {
            // (what the table has, before the rest of the address is added)
            return None();
        }

        // Where a table ends that has no name shows in nothing but what comes after it, unless the number of the element is
        // compared with something before. What comes there may be a place of the code as well, which something else has the
        // address of: after a 0, or from where something else refers to on, an element is taken for one of the table, since it
        // may be one, but the program finds in it what it has
        bool isCertain = true;
        for (long i = 0; i <= largest && PlaceOfElement(i) + size <= end; i += each)
        {
            long at = PlaceOfElement(i);
            var found = Computed((ulong)i);
            isCertain &= isKnown || ofCall || i == 0 || !_source.IsReferredTo(section, at);
            if (PlaceOf(found) is { } place)
            {
                if (places.Count == MostElements)
                {
                    return null;
                }

                places.Add((i, place));
                if (isCertain)
                {
                    elements.Add(at);
                }
            }
            else if (ofCall && found is { In: not (null or ElfSection) })
            {
                // (a function of another object, or of C)
                return null;
            }
            else if (!isKnown && IsHole(i))
            {
                isCertain = ofCall;
            }
            else if (!isKnown)
            {
                // What is no place of the code comes after the table, or the table has something else as well: a call of an
                // address finds what that is of when the program runs
                if (ofCall && ReferenceEquals(Known(computed), load))
                {
                    return null;
                }

                break;
            }

            if (number is null)
            {
                break;
            }
        }

        return places.Count > 0 ? new Destinations(value, number, places, section, elements) : null;

        long PlaceOfElement(long i) => (long)first.Number + (i * step);

        bool IsHole(long i) => _source.ElementAt(section, PlaceOfElement(i), size) is { In: null, Less: null, Number: 0 };

        Address? AddressOfElement(ulong i) =>
            address is null ? AddressOf(load.Operands[0], number, new Address(null, null, i))
            : AddressOf(value, number, new Address(null, null, i)) is { } at ? AddressOf(load.Operands[0], address, at)
            : null;

        Address? Computed(ulong i) =>
            address is null ? AddressOf(value, number, new Address(null, null, i))
            : AddressOf(value, number, new Address(null, null, i)) is { } at ? AddressOf(computed, address, at)
            : null;

        Destinations None() => new(value, null, [], null, []);

        static bool IsNoAddress(Address address) => address.In is null || address.Less is not null;
    }

    /// <summary>
    /// The largest that a number is in a block, as far as the ways there say it: a compiler compares what a <c>switch</c> goes
    /// by with the last of its cases, and goes elsewhere with what is larger. It may do so in several places, from which it goes
    /// on to one jump.
    /// </summary>
    private long LargestOf(Value number, BasicBlock block)
    {
        int asked = 0;
        var path = new HashSet<(BasicBlock, Value)>();
        return Largest(number, block, long.MaxValue);

        long Largest(Value number, BasicBlock block, long largest)
        {
            number = Original(number);
            if (++asked > MostAsked)
            {
                return largest;
            }

            // (a way that comes back to here with the same number has nothing to say but what the others do)
            if (!path.Add((block, number)))
            {
                return -1;
            }

            if (number is Instruction { Op: Opcode.And, Operands: [_, ConstantInt { Bits: <= 64 } mask] })
            {
                largest = Math.Min(largest, LargestWith(mask.Value));
            }

            var ways = _registers.Before(block);
            if (ways is [var before])
            {
                largest = Largest(number, before, Math.Min(largest, LargestOnWay(number, before, block)));
            }
            else if (largest == long.MaxValue && ways.Length > 0)
            {
                largest = ways.Max(way =>
                {
                    var onWay = Original(number is PhiInst phi && phi.Parent == block ? phi.Operands[Array.IndexOf(phi.IncomingBlocks, way)] : number);
                    long there = LargestOnWay(onWay, way, block);
                    return there < long.MaxValue ? there : Largest(onWay, way, there);
                });
            }

            path.Remove((block, number));
            return largest;
        }

        // What the branch at the end of a block says of a number where it leads to another
        long LargestOnWay(Value number, BasicBlock from, BasicBlock to)
        {
            if (from.Instructions is not [.., BranchInst { IsConditional: true, Operands: [var condition] } branch] || branch.TrueTarget == branch.FalseTarget ||
                Known(condition) is not ICmpInst { Operands: [var compared, var other] } comparison || Known(other) is not ConstantInt { Bits: <= 64 } limit ||
                !AreEqual(Original(compared), number))
            {
                return long.MaxValue;
            }

            return (comparison.Predicate, branch.TrueTarget == to) switch
            {
                (IntPredicate.Ule or IntPredicate.Sle or IntPredicate.Eq, true) or (IntPredicate.Ugt or IntPredicate.Sgt or IntPredicate.Ne, false) => LargestWith(limit.Value),
                (IntPredicate.Ult or IntPredicate.Slt, true) or (IntPredicate.Uge or IntPredicate.Sge, false) => LargestWith(limit.Value) - 1,
                _ => long.MaxValue,
            };
        }

        // (one that has the sign says nothing)
        static long LargestWith(UInt128 value) => value <= long.MaxValue ? (long)value : long.MaxValue;

        // The value of which another has some of the lower bits, or which was put into the frame and is loaded again, as code
        // does that is not optimized. (A jump by what is cut off, or by something else that is there, would be a trap)
        Value Original(Value value)
        {
            while (true)
            {
                switch (value = Known(value))
                {
                    case Instruction { Op: Opcode.ZExt or Opcode.SExt or Opcode.Trunc, Operands: [var same] }:
                        value = same;
                        break;
                    case LoadInst load when StoredBefore(load) is { } stored:
                        value = stored;
                        break;
                    default:
                        return value;
                }
            }
        }

        bool AreEqual(Value one, Value other) =>
            Registers.AreSame(one, other) ||
            (one is Instruction { Op: Opcode.Add or Opcode.Sub or Opcode.And, Operands: [var left, ConstantInt by] } first &&
                other is Instruction { Operands: [var right, ConstantInt byAsMuch] } second && first.Op == second.Op && by.Value == byAsMuch.Value &&
                AreEqual(Original(left), Original(right)));
    }

    private CodePlace? PlaceOf(Address? address) =>
        address is { In: ElfSection section, Less: null, Number: var offset } && offset <= int.MaxValue && _source.IsCode(section) &&
        new CodePlace(section, (int)offset) is var place && _source.InstructionAt(place) is not null
            ? place
            : null;

    /// <summary>The load of a value from a place that is not always the same, which the value is computed from.</summary>
    private LoadInst? FindElement(Value value, HashSet<Value> seen)
    {
        value = Known(value);
        if (value is not Instruction instruction || !seen.Add(value))
        {
            return null;
        }

        if (instruction is LoadInst load)
        {
            return load;
        }

        if (instruction is PhiInst or CallInst)
        {
            return null;
        }

        foreach (var operand in instruction.Operands)
        {
            if (FindElement(operand, seen) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// What an address of an element of a table is by: the number that is not known, where the element for 0 is, and the bytes
    /// from one to the next.
    /// </summary>
    private (Value? Number, Address Start, int Step)? FindNumber(Value address)
    {
        Value? number = null;
        var pending = new Stack<Value>([address]);
        while (pending.TryPop(out var next))
        {
            var part = Known(next);
            if (AddressOf(part) is not null)
            {
                continue;
            }

            switch (part)
            {
                case Instruction { Op: Opcode.Add, Operands: [var left, var right] }:
                    pending.Push(left);
                    pending.Push(right);
                    break;
                case GetElementPtrInst { SourceElementType: IntType { Bits: 8 }, Operands: [var pointer, var offset] }:
                    pending.Push(pointer);
                    pending.Push(offset);
                    break;
                case Instruction { Op: Opcode.IntToPtr or Opcode.PtrToInt, Operands: [var same] }:
                    pending.Push(same);
                    break;
                default:
                    if (number is not null)
                    {
                        return null;
                    }

                    number = part;
                    break;
            }
        }

        if (number is null)
        {
            return null;
        }

        int step = 1;
        if (number is Instruction { Op: Opcode.Shl, Operands: [var shifted, ConstantInt { Value: var by }] } && by < 8)
        {
            (number, step) = (Known(shifted), 1 << (int)by);
        }

        return AddressOf(address, number) is { } start ? (number, start, step) : null;
    }

    /// <summary>Computes a value, with a number or an address in place of one of those that it is computed from; null where there is more that is not known.</summary>
    private Address? AddressOf(Value value, Value? unknown = null, Address known = default)
    {
        value = Known(value);
        if (ReferenceEquals(value, unknown))
        {
            return known with { Number = Cut(known.Number, value.Type) };
        }

        switch (value)
        {
            case ConstantInt { Bits: <= 64 } constant:
                return new Address(null, null, constant.ZExtValue);

            case ConstantExpr or GlobalValue:
                return ReferenceOf(value) is { } reference && _source.AddressOf(reference) is var (within, distance) ? new Address(within, null, distance) : null;

            case Instruction { Op: Opcode.IntToPtr or Opcode.PtrToInt, Operands: [var same] }:
                return AddressOf(same, unknown, known);

            case GetElementPtrInst { SourceElementType: IntType { Bits: 8 }, Operands: [var pointer, var offset] }:
                return Sum(AddressOf(pointer, unknown, known), AddressOf(offset, unknown, known), IRTypes.I64);

            // (the start of a page may be from before a call, and so be known only here)
            case Instruction { Op: Opcode.Add, Operands: [var left, var right] }:
                return AddressOfParts(left, right) is { } whole ? AddressOf(whole)
                    : Sum(AddressOf(left, unknown, known), AddressOf(right, unknown, known), value.Type);

            case Instruction { Op: Opcode.Sub, Operands: [var left, var right] }:
                return AddressOf(right, unknown, known) is var (positive, negative, subtracted)
                    ? Sum(AddressOf(left, unknown, known), new Address(negative, positive, unchecked(0 - subtracted)), value.Type)
                    : null;

            // (a distance between two sections fits into what a table has of it, or the linker would tell)
            case Instruction { Op: Opcode.SExt or Opcode.ZExt or Opcode.Trunc, Operands: [var narrow] } conversion:
                return AddressOf(narrow, unknown, known) is not { } converted ? null
                    : converted is { In: null, Less: null }
                        ? converted with { Number = Cut(conversion.Op == Opcode.SExt ? Extended(converted.Number, narrow.Type) : converted.Number, value.Type) }
                        : converted;

            case Instruction { Op: Opcode.Shl, Operands: [var shifted, ConstantInt { Value: var by }] } when by < 64:
                return AddressOf(shifted, unknown, known) is { In: null, Less: null, Number: var one } ? new Address(null, null, Cut(one << (int)by, value.Type)) : null;

            case LoadInst { Operands: [var place], Type: IntType { Bits: <= 64 } type }:
                return AddressOf(place, unknown, known) is { In: ElfSection section, Less: null, Number: var at }
                    && _source.ElementAt(section, (long)at, (int)type.Size) is var (element, start, bytes)
                    ? new Address(element, start, bytes)
                    : null;

            default:
                return null;
        }

        Value? AddressOfParts(Value page, Value low) =>
            _parts.TryGetValue(Known(page), out var part) && part.Quarters == 0 &&
            low is Instruction { Op: Opcode.And, Operands: [var number, ConstantInt mask] } && mask.Value == PageMask && ReferenceOf(number) is { } reference &&
            AreOfOne(part.Of, reference) && AreInOnePage(part.Of, reference)
                ? number
                : null;

        static ulong Cut(ulong number, IRType type) => type is IntType { Bits: < 64 and var bits } ? number & ((1UL << bits) - 1) : number;

        static ulong Extended(ulong number, IRType type) => type is IntType { Bits: < 64 and var bits } ? (ulong)((long)(number << (64 - bits)) >> (64 - bits)) : number;

        static Address? Sum(Address? one, Address? other, IRType type)
        {
            if (one is not var (left, lessLeft, first) || other is not var (right, lessRight, second))
            {
                return null;
            }

            // (what is in one of them and not in the other falls away)
            if (left is not null && ReferenceEquals(left, lessRight))
            {
                (left, lessRight) = (null, null);
            }

            if (right is not null && ReferenceEquals(right, lessLeft))
            {
                (right, lessLeft) = (null, null);
            }

            return (left is not null && right is not null) || (lessLeft is not null && lessRight is not null)
                ? null
                : new Address(left ?? right, lessLeft ?? lessRight, left is null && right is null && lessLeft is null && lessRight is null ? Cut(unchecked(first + second), type) : unchecked(first + second));
        }
    }
}
