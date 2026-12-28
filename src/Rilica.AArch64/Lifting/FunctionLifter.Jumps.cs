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
/// (<see cref="_expected"/>). Where code that is found later stores something else there, it is translated anew without that.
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

    /// <summary>The jumps that go to fewer places than those that the function was translated with, and to which.</summary>
    private readonly List<(CodePlace Place, List<CodePlace> To)> _fewer = [];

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

    /// <summary>The loads that were taken so to give one address, but may give something else as well, as code shows that was found later.</summary>
    private readonly IReadOnlySet<RegisterAt> _doubted;

    /// <summary>The loads that <see cref="_expected"/> has an address for.</summary>
    private readonly List<(RegisterAt At, LoadInst Load)> _loadsAsExpected = [];

    /// <summary>Those of them that turned out to be mistaken (<see cref="FindDoubted"/>).</summary>
    private List<RegisterAt> _doubts = [];

    /// <summary>Whether jumps or calls go to more places than those that the function was translated with.</summary>
    private bool _isMore;

    /// <summary>The elements of tables that jumps and calls go by, which the program does not need for anything else.</summary>
    private readonly List<(ElfSection Section, long Offset, bool IsOfCall)> _elements = [];

    /// <summary>The places in the code that addresses of others are computed from.</summary>
    private readonly HashSet<CodePlace> _bases = [];

    /// <summary>What was taken for granted so for the jump that is looked at.</summary>
    private Dictionary<RegisterAt, Reference?>? _guessed;

    /// <summary>The loads of a whole general register.</summary>
    private readonly List<(RegisterAt At, LoadInst Load)> _loads = [];

    /// <summary>Those of them from places of the frame where nothing but one address is stored before, with this, once it was asked for.</summary>
    private Dictionary<Value, (RegisterAt At, Value Address)>? _loadsOfAddresses;
    private Dictionary<Value, Value> _guesses = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Value, Value> _guessesNotNoted = new(ReferenceEqualityComparer.Instance);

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
        // (a jump that is not understood, by what it has loaded, may go by the same table as one that is)
        bool isAllUnderstood = !_jumpsToOthers.Exists(jump => MayBeSaved(jump.Value));

        // (all are looked at before anything is written: what comes first in a block is known by where it is)
        var found = _jumpsWithin.ConvertAll(jump => FindDestinations(jump.Value, jump.IsCall));
        foreach (var ((at, place, value, targets, isCall), ways) in _jumpsWithin.Zip(found))
        {
            (_build.Block, _place) = (at, place);
            var places = ways?.SelectMany(static way => way.Places).Select(static way => way.Place).ToHashSet();
            bool isReturn = ways?.Exists(static way => IsWayBack(way.Value)) is true;
            if (isReturn || places is null || !places.SetEquals(targets.Select(static target => target.Place)))
            {
                // (the branches are there, so the code has to have them)
                if (isCall)
                {
                    _mistakenCalls.Add(place);
                }
                else
                {
                    if (!isReturn && places?.IsSubsetOf(targets.Select(static target => target.Place)) is true)
                    {
                        _fewer.Add((place, [.. places]));
                    }

                    Missing(isReturn ? ReturnOrJump : "a jump of machine code by a table that is chosen in a way which is not understood");
                }

                _build.Switch(InstructionBuilder.Constant(IRTypes.I64, -1), targets.Select(static (target, i) => ((long)i, target.Block)), TrapBlock());
                continue;
            }

            foreach (var way in ways!)
            {
                if (isCall || isAllUnderstood)
                {
                    way.Elements.ForEach(element => _elements.Add((way.Table!, element, isCall)));
                }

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
            _bases.Add(reference.Code);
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
    /// <param name="settled">The jumps of which nothing more is to be found (<see cref="_fewer"/>).</param>
    private bool FindJumps(Dictionary<CodePlace, List<CodePlace>> known, Dictionary<RegisterAt, Reference?> expected, HashSet<CodePlace> settled)
    {
        bool isMore = false;
        foreach (var (at, value) in _jumps)
        {
            if (settled.Contains(at) || (FindDestinations(value) ?? FindDestinationsByGuess(value, expected, ref isMore)) is not { } ways)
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
        var guessed = _guessed = [];
        var ways = FindDestinations(value);
        _guesses.Clear();
        (_guess, _guessed) = (Guess.None, null);
        if (ways is not null)
        {
            foreach (var (at, address) in guessed)
            {
                isMore |= expected.TryAdd(at, address);
            }
        }

        return ways;
    }

    private Dictionary<Value, (RegisterAt, Value)> FindLoadsOfAddresses()
    {
        var result = new Dictionary<Value, (RegisterAt, Value)>(ReferenceEqualityComparer.Instance);
        var withAddresses = StoresInFrame.Values.SelectMany(static stores => stores).Where(store => store.Value is not null && ReferenceOf(Known(store.Value)) is not null).Select(static store => store.Offset).ToHashSet();
        foreach (var (at, load) in _loads)
        {
            if (!_doubted.Contains(at) && OffsetInFrame(load.Operands[0]) is { } offset && withAddresses.Contains(offset) &&
                StoredBefore(load, isCertain: false) is { } stored && Known(stored) is var address && ReferenceOf(address) is not null)
            {
                result.Add(load, (at, address));
            }
        }

        return result;
    }

    /// <summary>
    /// Finds the loads that were taken to give one address, and have something else stored before them now that more of the
    /// function is there.
    /// </summary>
    private List<RegisterAt> FindDoubted() => AsIfCallsLeaveKept<List<RegisterAt>>(() =>
    [
        .. _loadsAsExpected
            .Where(expected => StoredBefore(expected.Load, isCertain: false) is not { } stored || ReferenceOf(Known(stored)) != _expected[expected.At])
            .Select(static expected => expected.At),
    ]);

    /// <summary>Something that is stored in the frame.</summary>
    /// <param name="At">Where the instruction is in its block.</param>
    /// <param name="Offset">Where the stored bytes begin, from where the stack was when the function began.</param>
    /// <param name="End">Where they end.</param>
    /// <param name="Value">
    /// What is stored; null if it is not known what is, and where: by a call, a store to an address that is not a place in the
    /// frame, or another thread that the instruction waits for.
    /// </param>
    private readonly record struct FrameStore(int At, long Offset, long End, Value? Value);

    /// <summary>What each block stores in the frame, or may, by the places of the instructions in it.</summary>
    private Dictionary<BasicBlock, List<FrameStore>> StoresInFrame => _storesInFrame ??= FindStoresInFrame();

    private Dictionary<BasicBlock, List<FrameStore>>? _storesInFrame;

    private Dictionary<BasicBlock, List<FrameStore>> FindStoresInFrame()
    {
        var result = new Dictionary<BasicBlock, List<FrameStore>>(ReferenceEqualityComparer.Instance);
        foreach (var block in _function.Blocks)
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                FrameStore? store = block.Instructions[i] switch
                {
                    StoreInst { Operands: [var value, var place] } when OffsetInFrame(place) is { } offset =>
                        new FrameStore(i, offset, offset + value.Type.Size, Registers.Replaced(value, _replaced)),
                    StoreInst or CallInst or AtomicRMWInst or AtomicCmpXchgInst or FenceInst or LoadInst { Ordering: not AtomicOrdering.NotAtomic } =>
                        new FrameStore(i, long.MinValue, long.MaxValue, null),
                    _ => null,
                };
                if (store is not null)
                {
                    if (!result.TryGetValue(block, out var stores))
                    {
                        result.Add(block, stores = []);
                    }

                    stores.Add(store.Value);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The one value that was stored last on all ways to a load from the frame, in the place that it is from; null if there
    /// are several, or the load is from elsewhere. (A compiler has several variables in one place, one after the other.)
    /// </summary>
    /// <param name="isCertain">
    /// Whether that has to be what is loaded: then nothing in between may write to where it is not known, and nothing may lead
    /// there without a store. Otherwise it is only likely, and has to be looked at when the program runs.
    /// </param>
    private Value? StoredBefore(LoadInst load, bool isCertain)
    {
        var known = isCertain ? _storedBefore : _likelyStoredBefore;
        if (!known.TryGetValue(load, out var stored))
        {
            known.Add(load, stored = FindStoredBefore(load, isCertain));
        }

        return stored;
    }

    private readonly Dictionary<LoadInst, Value?> _storedBefore = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<LoadInst, Value?> _likelyStoredBefore = new(ReferenceEqualityComparer.Instance);

    private Value? FindStoredBefore(LoadInst load, bool isCertain)
    {
        // (another thread may write what is loaded in one step, of which nothing is seen here)
        if ((isCertain && load.Ordering != AtomicOrdering.NotAtomic) || OffsetInFrame(load.Operands[0]) is not { } offset)
        {
            return null;
        }

        long end = offset + load.Type.Size;
        Value? result = null;
        var seen = new HashSet<BasicBlock>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(BasicBlock Block, int End)>([(load.Parent, load.Parent.Instructions.IndexOf(load))]);
        while (pending.TryPop(out var next))
        {
            var stores = StoresInFrame.GetValueOrDefault(next.Block) ?? [];
            int at = stores.FindLastIndex(store => store.At < next.End && store.Offset < end && offset < store.End && (isCertain || store.Value is not null));
            if (at >= 0)
            {
                if (stores[at] is not { Value: { } stored } last || last.Offset != offset || last.End != end || !Registers.AreSame(result ??= stored, stored))
                {
                    return null;
                }

                continue;
            }

            var ways = _registers.Before(next.Block);
            if (isCertain && ways.Length == 0)
            {
                // (where the function begins)
                return null;
            }

            foreach (var before in ways)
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
    private long? OffsetInFrame(Value address) => AsIfCallsLeaveKept<long?>(() =>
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
    });

    /// <summary>
    /// Finds something as if calls left the stack and the registers alone that functions are to keep, where it need not be
    /// noted: what is made of it is looked at when the program runs.
    /// </summary>
    private T AsIfCallsLeaveKept<T>(Func<T> find)
    {
        var before = (_guess, _guesses, _guessed);
        (_guess, _guesses, _guessed) = (Guess.CallsLeaveKeptRegisters, _guessesNotNoted, null);
        var found = find();
        (_guess, _guesses, _guessed) = before;
        return found;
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

                _guessed?[passed] = null;
                return call.Value;
            }

            if (_loadsOfAddresses?.TryGetValue(read, out var load) is true)
            {
                _guessed?[load.At] = ReferenceOf(load.Address);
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
        if (!isKnown && number is { Type: IntType } && InstructionBuilder.PossibleBits(number) is var bits && bits <= uint.MaxValue)
        {
            end = Math.Min(end, PlaceOfElement((long)bits) + size);
        }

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

                // A compiler lets the elements for numbers that never come lead anywhere, such as to the end of the function,
                // where a section may end
                if (largest == long.MaxValue && !IsEndOfCode(found))
                {
                    break;
                }

                isCertain = false;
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

        bool IsEndOfCode(Address? address) => address is { In: ElfSection code, Less: null, Number: var at } && at == code.Size && _source.IsCode(code);
    }

    /// <summary>
    /// The largest that a number is in a block, as far as the ways there say it: a compiler compares what a <c>switch</c> goes
    /// by with the last of its cases, and goes elsewhere with what is larger. It may do so in several places, from which it goes
    /// on to one jump.
    /// </summary>
    private long LargestOf(Value number, BasicBlock block)
    {
        int asked = 0;
        var path = new HashSet<(BasicBlock, Value, LowerBits)>();
        return Largest(number, LowerBits.AllOf(number), block, long.MaxValue);

        // (the number of an element that is there is the lower bits of the value)
        long Largest(Value value, LowerBits? bits, BasicBlock block, long largest)
        {
            (value, bits) = Original(value, bits);
            if (++asked > MostAsked || bits is not { } left)
            {
                return largest;
            }

            // (a way that comes back to here with the same number has nothing to say but what the others do)
            if (!path.Add((block, value, left)))
            {
                return -1;
            }

            if (value is Instruction { Op: Opcode.And, Operands: [_, ConstantInt { Bits: <= 64 } mask] })
            {
                largest = Math.Min(largest, LargestWith(mask.Value));
            }

            var ways = _registers.Before(block);
            if (ways is [var before])
            {
                largest = Largest(value, left, before, Math.Min(largest, LargestOnWay(value, left, before, block)));
            }
            else if (largest == long.MaxValue && ways.Length > 0)
            {
                largest = ways.Max(way =>
                {
                    var (onWay, leftOnWay) = value is PhiInst phi && phi.Parent == block ? Original(phi.Operands[Array.IndexOf(phi.IncomingBlocks, way)], left) : (value, left);
                    long there = leftOnWay is null ? long.MaxValue : LargestOnWay(onWay, leftOnWay.Value, way, block);
                    return there < long.MaxValue ? there : Largest(onWay, leftOnWay, way, there);
                });
            }

            path.Remove((block, value, left));
            return largest;
        }

        // What the branch at the end of a block says of the lower bits of a value where it leads to another
        long LargestOnWay(Value value, LowerBits bits, BasicBlock from, BasicBlock to)
        {
            if (from.Instructions is not [.., BranchInst { IsConditional: true, Operands: [var condition] } branch] || branch.TrueTarget == branch.FalseTarget ||
                Known(condition) is not ICmpInst { Operands: [var compared, var other] } comparison || Known(other) is not ConstantInt { Bits: <= 64 } limit ||
                Original(compared, LowerBits.AllOf(compared)) is not (var origin, { } left))
            {
                return long.MaxValue;
            }

            long largest = (comparison.Predicate, branch.TrueTarget == to) switch
            {
                (IntPredicate.Ule or IntPredicate.Sle or IntPredicate.Eq, true) or (IntPredicate.Ugt or IntPredicate.Sgt or IntPredicate.Ne, false) => LargestWith(limit.Value),
                (IntPredicate.Ult or IntPredicate.Slt, true) or (IntPredicate.Uge or IntPredicate.Sge, false) => LargestWith(limit.Value) - 1,
                _ => long.MaxValue,
            };
            bool isSigned = comparison.Predicate is IntPredicate.Sle or IntPredicate.Slt or IntPredicate.Sge or IntPredicate.Sgt;
            return largest == long.MaxValue || Says(value, bits) ? largest

                // (where it leaves no number at all, the jump is one that never comes, and has a table all the same. Less a very
                // large number, the negative ones that pass a comparison with a sign are numbers of elements again)
                : value is Instruction { Op: Opcode.Add, Operands: [var number, ConstantInt { SExtValue: < 0 and var first }] } && largest + first >= 0 &&
                    (!isSigned || first >= int.MinValue / 2) &&
                    bits.Count >= LowerBits.OfElements && Original(number, bits) is (var before, { } bitsBefore) && Says(before, bitsBefore) ? largest + first
                : long.MaxValue;

            // Whether the comparison is one of all the bits that the number is of, so that a larger one cannot have passed it. A
            // comparison with a sign lets negative numbers pass as well: these have to be none of an element
            bool Says(Value value, LowerBits bits)
            {
                int same = SameBits(origin, value);
                return Math.Min(left.Count, same) >= Math.Min(bits.Count, LowerBits.OfElements) &&
                    (!isSigned || !left.IsNegativeByHighest ||
                        (left.Count <= Math.Min(bits.Count, same) && (left.Count >= LowerBits.OfElements || bits.IsNegativeByHighest)));
            }
        }

        // (one that has the sign says nothing)
        static long LargestWith(UInt128 value) => value <= long.MaxValue ? (long)value : long.MaxValue;

        // The value of which another has some of the lower bits, and which of these are left
        (Value Value, LowerBits? Left) Original(Value value, LowerBits? left)
        {
            while (true)
            {
                switch (value = Stored(value))
                {
                    case Instruction { Op: Opcode.And, Operands: [var same, ConstantInt { Value: var mask }] } when mask == uint.MaxValue:
                        left = left?.Before(Opcode.ZExt, IRTypes.I32);
                        value = same;
                        break;
                    case Instruction { Op: Opcode.ZExt or Opcode.SExt or Opcode.Trunc, Operands: [var same] } conversion:
                        left = left?.Before(conversion.Op, same.Type);
                        value = same;
                        break;
                    default:
                        return (value, left);
                }
            }
        }

        // What was put into the frame and is loaded again, as code does that is not optimized. (This comes to an end: on the
        // first way from where the function begins, what is stored was there before the load)
        Value Stored(Value value)
        {
            while ((value = Known(value)) is LoadInst load && StoredBefore(load, isCertain: true) is { } stored)
            {
                value = stored;
            }

            return value;
        }

        // How many of the lower bits of two values are known to be the same
        int SameBits(Value one, Value other)
        {
            if (AreEqual(one, other))
            {
                return int.MaxValue;
            }

            if (Stored(one) is not Instruction { Op: Opcode.Add or Opcode.Sub or Opcode.And, Operands: [var left, ConstantInt by] } first ||
                Stored(other) is not Instruction { Operands: [var right, ConstantInt byAsMuch] } second || first.Op != second.Op || by.Value != byAsMuch.Value ||
                Original(left, LowerBits.AllOf(left)) is not (var ofLeft, { } leftBits) || Original(right, LowerBits.AllOf(right)) is not (var ofRight, { } rightBits))
            {
                return 0;
            }

            // (a byte that is extended in the same way is the same number, whatever the size of the register)
            int same = Math.Min(SameBits(ofLeft, ofRight), Math.Min(leftBits.Count, rightBits.Count));
            return leftBits == rightBits && leftBits.Count < LowerBits.OfElements && same == leftBits.Count ? Math.Min(first.Type.IntegerBits, second.Type.IntegerBits) : same;
        }

        // (code that is not optimized computes the same number twice)
        bool AreEqual(Value one, Value other)
        {
            (one, other) = (Stored(one), Stored(other));
            return Registers.AreSame(one, other) || (one is Instruction first && other is Instruction second && first.Op == second.Op && first.Type == second.Type && first switch
            {
                { Op: Opcode.Add or Opcode.Sub or Opcode.And, Operands: [var left, ConstantInt by] } =>
                    second.Operands is [var right, ConstantInt byAsMuch] && by.Value == byAsMuch.Value && AreEqual(left, right),
                { Op: Opcode.ZExt or Opcode.SExt or Opcode.Trunc } => first.Operands[0].Type == second.Operands[0].Type && AreEqual(first.Operands[0], second.Operands[0]),
                _ => false,
            });
        }
    }

    /// <summary>
    /// What is left of a number after it was cut and extended: so many of its lower bits.
    /// </summary>
    /// <param name="Count">How many bits those are.</param>
    /// <param name="IsNegativeByHighest">
    /// Whether what they were extended to is negative, or too large for the number of an element, where the highest of them is set.
    /// </param>
    private readonly record struct LowerBits(int Count, bool IsNegativeByHighest)
    {
        /// <summary>No table has so many elements that their numbers need more bits, or the highest of these.</summary>
        public const int OfElements = 32;

        public static LowerBits? AllOf(Value value) => value.Type is IntType { Bits: var bits } ? new LowerBits((int)bits, IsNegativeByHighest: true) : null;

        /// <summary>What is left of the value that this is left of once it was cut or extended; null if that is not so simple.</summary>
        public LowerBits? Before(Opcode conversion, IRType type) =>
            type is not IntType { Bits: var bits } ? null
            : conversion == Opcode.Trunc || Count <= bits ? this
            : conversion == Opcode.ZExt ? new LowerBits((int)bits, IsNegativeByHighest: bits >= OfElements)
            : IsNegativeByHighest ? new LowerBits((int)bits, IsNegativeByHighest: true)
            : null;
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
        var numbers = new HashSet<Value>(ReferenceEqualityComparer.Instance);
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
                // (a sum of numbers, such as one less the first of the cases, is what is compared with the last of them)
                case Instruction { Op: Opcode.Add } when number is null && IsNumber(part):
                    number = part;
                    break;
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

        // Whether a value is a number that is not computed from an address, as far as it shows
        bool IsNumber(Value value)
        {
            value = Known(value);
            if (numbers.Contains(value))
            {
                return true;
            }

            bool isNumber = value switch
            {
                ConstantInt => true,
                Instruction { Op: Opcode.Add, Operands: [var left, var right] } => IsNumber(left) && IsNumber(right),
                GetElementPtrInst or Instruction { Op: Opcode.Shl or Opcode.IntToPtr or Opcode.PtrToInt } => false,
                _ => value is Instruction or Argument && !MayBeAddress(value, new HashSet<Value>(ReferenceEqualityComparer.Instance)),
            };
            return isNumber && numbers.Add(value);
        }

        bool MayBeAddress(Value value, HashSet<Value> seen)
        {
            value = Known(value);
            return seen.Add(value) && value switch
            {
                PhiInst phi => Array.Exists(phi.Operands, operand => MayBeAddress(operand, seen)),
                Instruction { Op: Opcode.Select, Operands: [_, var one, var other] } => MayBeAddress(one, seen) || MayBeAddress(other, seen),
                _ => AddressOf(value) is { In: not null },
            };
        }
    }

    /// <summary>Computes a value, with a number or an address in place of one of those that it is computed from; null where there is more that is not known.</summary>
    /// <remarks>
    /// Nothing more is looked at then: what is computed from two values, each of them from the same two and so on, would take
    /// twice as long with each step.
    /// </remarks>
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
                return SumOf(pointer, offset, IRTypes.I64);

            // (the start of a page may be from before a call, and so be known only here)
            case Instruction { Op: Opcode.Add, Operands: [var left, var right] }:
                return AddressOfParts(left, right) is { } whole ? AddressOf(whole)
                    : SumOf(left, right, value.Type);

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

        Address? SumOf(Value left, Value right, IRType type) => AddressOf(left, unknown, known) is { } one ? Sum(one, AddressOf(right, unknown, known), type) : null;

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
