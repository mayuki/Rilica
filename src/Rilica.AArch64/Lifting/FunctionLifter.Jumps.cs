using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>Jumps to a place that is in a register: returns, and jumps by a table.</summary>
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
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>What a table may have at most: more is no table.</summary>
    private const int MostElements = 1 << 14;

    private const string ReturnOrJump = "a return of machine code to a place that is one of the function's own, or its caller's";
    private const string ReturnToUnknown = "a return of machine code by a register of which it is not known that it has the way back";

    /// <summary>The jumps, with what the register has.</summary>
    private readonly List<(CodePlace Place, Value Value)> _jumps = [];

    /// <summary>What the constants stand for that this function has the address of.</summary>
    private readonly Dictionary<Constant, Reference> _references = new(ReferenceEqualityComparer.Instance);

    /// <summary>The jumps to places of the function, which are written once it is known what the register has.</summary>
    private readonly List<(BasicBlock Block, CodePlace Place, Value Value, CodeBlock Code)> _jumpsWithin = [];

    /// <summary>The places that one value is the address of: by a number, or one place. There is none for a value that is only a number.</summary>
    /// <param name="Table">The section with the table, and in it the places of the elements that were used.</param>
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
            _jumpsWithin.Add((_build.Block, _place, value, block));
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
            Missing("a jump of machine code through a register that no table explains", OriginOf(instruction.Rn, value));
            _build.Trap();
        }
    }

    /// <summary>Writes the jumps to places of the function, once all else is there.</summary>
    private void JumpWithin()
    {
        foreach (var (at, place, value, code) in _jumpsWithin)
        {
            (_build.Block, _place) = (at, place);
            var ways = FindDestinations(value);
            var found = ways?.SelectMany(static way => way.Places).Select(static way => way.Place).ToHashSet();
            bool isReturn = ways?.Exists(static way => IsWayBack(way.Value)) is true;
            if (isReturn || found is null || !found.SetEquals(code.Targets.Select(static target => target.Start)))
            {
                // (the branches are there, so the code has to have them)
                Missing(isReturn ? ReturnOrJump : "a jump of machine code by a table that is chosen in a way which is not understood");
                _build.Switch(InstructionBuilder.Constant(IRTypes.I64, -1), code.Targets.Select((target, i) => ((long)i, _blockOf[target])), TrapBlock());
                continue;
            }

            foreach (var way in ways!)
            {
                way.Elements.ForEach(element => _context.NoteTable(way.Table!, element));
            }

            var blocks = code.Targets.ToDictionary(static target => target.Start, target => _blockOf[target]);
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
    private bool FindJumps(Dictionary<CodePlace, List<CodePlace>> known)
    {
        bool isMore = false;
        foreach (var (at, value) in _jumps)
        {
            if (FindDestinations(value) is not { } ways)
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

    /// <summary>What shows only when all of the function is there.</summary>
    private Dictionary<CodePlace, string> FindProblems()
    {
        var problems = new Dictionary<CodePlace, string>();
        var known = new Dictionary<Value, bool>(ReferenceEqualityComparer.Instance);
        foreach (var (place, value) in _stackWrites)
        {
            if (!IsOfStack(value, known))
            {
                problems.TryAdd(place, "a switch of machine code to another stack");
            }
        }

        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        foreach (var (place, value, isOwn) in _waysBack)
        {
            seen.Clear();
            if (MayBeCode(value))
            {
                problems.TryAdd(place, ReturnOrJump);
                continue;
            }

            seen.Clear();
            if (!isOwn && !HasWayBack(value))
            {
                problems.TryAdd(place, ReturnToUnknown);
            }
        }

        return problems;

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
                _ when _beforeCall.TryGetValue(value, out var before) => HasWayBack(before),
                PhiInst phi => Array.TrueForAll(phi.Operands, HasWayBack),
                Instruction { Op: Opcode.Select, Operands: [_, var one, var other] } => HasWayBack(one) && HasWayBack(other),
                _ => IsWayBack(value),
            };
        }
    }

    // ---- Tables ----

    /// <summary>
    /// Where a jump goes that a value is the address of, for each of those that the value may be; null where that is not
    /// known of one, or none is a place.
    /// </summary>
    private List<Destinations>? FindDestinations(Value value)
    {
        var result = new List<Destinations>();
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        return Find(value) && result.Exists(static way => way.Places.Count > 0) ? result : null;

        bool Find(Value value)
        {
            value = Known(value);
            if (!seen.Add(value))
            {
                return true;
            }

            switch (value)
            {
                case PhiInst phi:
                    return Array.TrueForAll(phi.Operands, Find);
                case Instruction { Op: Opcode.Select, Operands: [_, var one, var other] }:
                    return Find(one) && Find(other);
            }

            if (FindDestinationsOfOne(value) is not { } way)
            {
                return false;
            }

            result.Add(way);
            return true;
        }
    }

    private Destinations? FindDestinationsOfOne(Value value)
    {
        if (AddressOf(value, null, 0) is { } known)
        {
            return PlaceOf(known) is { } only ? new Destinations(value, null, [(0, only)], null, []) : IsNoAddress(known) ? None() : null;
        }

        if (value is ConstantUndef or Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: <= 32 } }] })
        {
            return None();
        }

        if (FindElement(value, []) is not { } load || FindNumber(load) is not var (number, start, step) || start.In is not ElfSection section || start.Less is not null)
        {
            return null;
        }

        if (AddressOf(value, number, 0) is { } first && IsNoAddress(first))
        {
            // (what the table has, before the rest of the address is added)
            return None();
        }

        var places = new List<(long Number, CodePlace Place)>();
        var elements = new List<long>();
        int size = (int)load.Type.Size, each = Math.Max(1, size / step);
        var (end, isKnown) = _source.EndOfTable(section, (long)start.Number);
        for (long i = 0; places.Count < MostElements && (long)start.Number + (i * step) + size <= end; i += each)
        {
            if (PlaceOf(AddressOf(value, number, (ulong)i)) is { } place)
            {
                places.Add((i, place));
                elements.Add((long)start.Number + (i * step));
            }
            else if (!isKnown)
            {
                // (what is no place of the code comes after the table)
                break;
            }
        }

        return places.Count > 0 ? new Destinations(value, number, places, section, elements) : null;

        Destinations None() => new(value, null, [], null, []);

        static bool IsNoAddress(Address address) => address.In is null || address.Less is not null;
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
    /// What a load finds an element of a table by: the number that is not known, where the element for 0 is, and the bytes from
    /// one to the next.
    /// </summary>
    private (Value Number, Address Start, int Step)? FindNumber(LoadInst load)
    {
        Value? number = null;
        var pending = new Stack<Value>([load.Operands[0]]);
        while (pending.TryPop(out var next))
        {
            var part = Known(next);
            if (AddressOf(part, null, 0) is not null)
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

        return AddressOf(load.Operands[0], number, 0) is { } start ? (number, start, step) : null;
    }

    /// <summary>Computes a value, with a number in place of one of those that it is computed from; null where there is more that is not known.</summary>
    private Address? AddressOf(Value value, Value? unknown, ulong number)
    {
        value = Known(value);
        if (ReferenceEquals(value, unknown))
        {
            return new Address(null, null, Cut(number, value.Type));
        }

        switch (value)
        {
            case ConstantInt { Bits: <= 64 } constant:
                return new Address(null, null, constant.ZExtValue);

            case ConstantExpr or GlobalValue:
                return ReferenceOf(value) is { } reference && _source.AddressOf(reference) is var (within, distance) ? new Address(within, null, distance) : null;

            case Instruction { Op: Opcode.IntToPtr or Opcode.PtrToInt, Operands: [var same] }:
                return AddressOf(same, unknown, number);

            case GetElementPtrInst { SourceElementType: IntType { Bits: 8 }, Operands: [var pointer, var offset] }:
                return Sum(AddressOf(pointer, unknown, number), AddressOf(offset, unknown, number), IRTypes.I64);

            case Instruction { Op: Opcode.Add, Operands: [var left, var right] }:
                return Sum(AddressOf(left, unknown, number), AddressOf(right, unknown, number), value.Type);

            case Instruction { Op: Opcode.Sub, Operands: [var left, var right] }:
                return AddressOf(right, unknown, number) is var (positive, negative, subtracted)
                    ? Sum(AddressOf(left, unknown, number), new Address(negative, positive, unchecked(0 - subtracted)), value.Type)
                    : null;

            // (a distance between two sections fits into what a table has of it, or the linker would tell)
            case Instruction { Op: Opcode.SExt or Opcode.ZExt or Opcode.Trunc, Operands: [var narrow] } conversion:
                return AddressOf(narrow, unknown, number) is not { } converted ? null
                    : converted is { In: null, Less: null }
                        ? converted with { Number = Cut(conversion.Op == Opcode.SExt ? Extended(converted.Number, narrow.Type) : converted.Number, value.Type) }
                        : converted;

            case Instruction { Op: Opcode.Shl, Operands: [var shifted, ConstantInt { Value: var by }] } when by < 64:
                return AddressOf(shifted, unknown, number) is { In: null, Less: null, Number: var one } ? new Address(null, null, Cut(one << (int)by, value.Type)) : null;

            case LoadInst { Operands: [var place], Type: IntType { Bits: <= 64 } type }:
                return AddressOf(place, unknown, number) is { In: ElfSection section, Less: null, Number: var at }
                    && _source.ElementAt(section, (long)at, (int)type.Size) is var (element, start, bytes)
                    ? new Address(element, start, bytes)
                    : null;

            default:
                return null;
        }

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
