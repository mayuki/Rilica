using System.Numerics;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes numbers of 32 bits without a sign in 64 bits where a loop widens them, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// How many bits a buffer holds, and where in it the next are, are often an <c>unsigned</c> in C that is widened again and again: to add it to an address, or to put
/// it together with a number of 64 bits. The instruction that computes it leaves zeros in the upper half of its register, which LLVM's back ends know. The JIT knows it
/// only right behind a load, and writes <c>mov w, w</c> for each other number whose widening is no part of an instruction on Arm64.
/// </para>
/// <para>
/// So all numbers that are computed from each other are computed in 64 bits here, if none of them can get larger than one of 32 bits: their upper halves are zeros then
/// without anything done for it. What they are computed from has to be widened instead, which costs nothing for a load, and for a number that had 64 bits
/// before. And what needs 32 bits takes the lower half, which costs nothing either, but for a phi: that is a copy.
/// </para>
/// <para>
/// Only where a function does this in a loop, and saves more than it costs: other code would get other registers for nothing. A number that is only the count of
/// a shift is not widened in IL, and Arm64 widens one as it adds it, or as it finds an element with it. (Zstandard's loop that writes sequences has 0.86 of the instructions so on Arm64.)
/// </para>
/// <para>
/// A byte that is loaded and needed with 32 bits and with 64 is held only once too, and widened as it is loaded, not where a later block needs it.
/// </para>
/// </remarks>
internal sealed class WideComputations
{
    /// <summary>How many times as often as numbers have to be widened anew those have to be widened now that are wide then.</summary>
    private const double LeastGain = 1.5;

    /// <summary>How often loops have to widen numbers, or to load one, each time that the function is entered.</summary>
    private const double Often = 1;

    /// <summary>How far back it is looked at what a number is computed from, to find out how large it can be.</summary>
    private const int MostSteps = 64;

    private static readonly IntType s_wide = FunctionLowering.IntegerOf(64);

    private readonly Function _function;
    private readonly double[] _frequencies;
    private readonly HashSet<int> _blocksInLoops;
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>What each number that was looked at is at most.</summary>
    private readonly Dictionary<Value, ulong> _most = new(ReferenceEqualityComparer.Instance);

    /// <summary>The same number with 64 bits, of each that has 32 and is computed wide, or is taken by one that is.</summary>
    private readonly Dictionary<Value, Value> _wide = new(ReferenceEqualityComparer.Instance);

    /// <summary>The same of bytes and other small numbers, all widenings of which are this one.</summary>
    private readonly Dictionary<Value, Instruction> _small = new(ReferenceEqualityComparer.Instance);

    /// <summary>What is made for an instruction, and comes after it.</summary>
    private readonly Dictionary<Instruction, List<Instruction>> _after = new(ReferenceEqualityComparer.Instance);

    private readonly HashSet<Instruction> _dropped = new(ReferenceEqualityComparer.Instance);

    private WideComputations(FunctionControlFlow flow)
    {
        _function = flow.Function;
        _frequencies = BlockFrequencies.Of(_function, flow.Dominators);
        _blocksInLoops = [.. flow.Dominators.Loops().SelectMany(static loop => loop.Blocks)];
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction)
                {
                    var users = _users.TryGetValue(operand, out var others) ? others : _users[operand] = [];
                    if (users.Count == 0 || users[^1] != instruction)
                    {
                        users.Add(instruction);
                    }
                }
            }
        }
    }

    private IEnumerable<Instruction> Instructions => _function.Blocks.SelectMany(static block => block.Instructions);

    public static void Run(FunctionControlFlow flow)
    {
        if (flow.Function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => instruction is { Op: Opcode.ZExt, Type: IntType { Bits: 64 } })))
        {
            new WideComputations(flow).Run();
        }
    }

    private void Run()
    {
        foreach (var load in Instructions.OfType<LoadInst>())
        {
            WidenOnce(load);
        }

        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        foreach (var widening in Instructions.Where(IsWidening))
        {
            var number = (Instruction)widening.Operands[0];
            if (IsComputed(number) && seen.Add(number))
            {
                var (numbers, others) = AllOf(number, seen);
                if (IsWorthIt(numbers, others))
                {
                    Widen(numbers, others);
                }
            }
        }

        if (_after.Count > 0)
        {
            Rewrite();
        }
    }

    /// <summary>A number of 32 bits that is widened to 64.</summary>
    private bool IsWidening(Instruction instruction) =>
        instruction is { Op: Opcode.ZExt, Type: IntType { Bits: 64 }, Operands: [Instruction { Type: IntType { Bits: 32 } }] } && !IsForPointer(instruction);

    /// <summary>
    /// Whether a widening makes a pointer of a number. It is left as it is: a call of a function takes it as a sign that the address of the host has lost its upper half, and
    /// puts that back (<c>EmitTableEntry</c>).
    /// </summary>
    private bool IsForPointer(Instruction widening) => UsersOf(widening).Exists(static user => user.Op == Opcode.IntToPtr);

    private List<Instruction> UsersOf(Value value) => _users.TryGetValue(value, out var users) ? users : [];

    private double FrequencyOf(Instruction instruction) => _frequencies[instruction.Parent.Index];

    private bool IsInLoop(Instruction instruction) => _blocksInLoops.Contains(instruction.Parent.Index);

    /// <summary>
    /// Has a byte, or a number of 16 bits, widened as it is loaded, if it is needed with 64 bits and would be widened twice otherwise, or after it was in a register with less.
    /// </summary>
    private void WidenOnce(LoadInst load)
    {
        if (load is not { Type: IntType { Bits: 8 or 16 }, IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } || !IsInLoop(load) || FrequencyOf(load) < Often)
        {
            return;
        }

        var users = UsersOf(load);
        if (!users.TrueForAll(static user => user is { Op: Opcode.ZExt, Type: IntType { Bits: 32 or 64 } }) || users.Find(static user => user.Type.IntegerBits == 64) is not { } widened ||
            (users.Count == 1 && widened.Parent == load.Parent && !IsTakenByPhi(widened)) || users.Exists(user => user.Type.IntegerBits == 32 && IsTakenByPhi(user)))
        {
            return;
        }

        foreach (var narrow in users.Where(static user => user.Type.IntegerBits == 32))
        {
            _wide[narrow] = WideOfSmall(load);
            _dropped.Add(narrow);
        }

        _ = WideOfSmall(load);

        bool IsTakenByPhi(Instruction number) => UsersOf(number).Exists(static user => user is PhiInst);
    }

    /// <summary>All numbers that are computed from each other, and what they are computed from otherwise.</summary>
    private (List<Instruction> Numbers, HashSet<Value> Others) AllOf(Instruction first, HashSet<Value> seen)
    {
        var numbers = new List<Instruction> { first };
        var others = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < numbers.Count; i++)
        {
            foreach (var operand in OperandsOf(numbers[i]))
            {
                if (operand is not Instruction instruction || !IsComputed(instruction))
                {
                    others.Add(operand);
                }
                else if (seen.Add(instruction))
                {
                    numbers.Add(instruction);
                }
            }

            numbers.AddRange(UsersOf(numbers[i]).Where(user => IsComputed(user) && seen.Add(user)));
        }

        others.RemoveWhere(static value => value is ConstantInt or ConstantUndef);
        return (numbers, others);
    }

    /// <summary>The numbers that an instruction computes one from: all operands but the condition of a choice, and how many bits are taken from a number.</summary>
    private static IEnumerable<Value> OperandsOf(Instruction number) => number switch
    {
        { Op: Opcode.Select } => number.Operands.Skip(1),
        CallInst => number.Operands.Take(1),
        _ => number.Operands,
    };

    /// <summary>Whether a number of 32 bits can be computed in 64 as well, with zeros above.</summary>
    private bool IsComputed(Instruction number) => number.Type is IntType { Bits: 32 } && number switch
    {
        PhiInst or { Op: Opcode.And or Opcode.Or or Opcode.Xor or Opcode.Select } => true,
        CallInst => LowestBits.IsOfTable(number),
        { Op: Opcode.LShr, Operands: [_, ConstantInt { ZExtValue: < 32 }] } => true,
        { Op: Opcode.Shl, Operands: [var shifted, ConstantInt { ZExtValue: < 32 and var count }] } => MostOf(shifted) <= uint.MaxValue >> (int)count,
        { Op: Opcode.Add, Operands: [var left, var right] } => MostOf(left) + MostOf(right) <= uint.MaxValue,
        { Op: Opcode.Mul, Operands: [var left, var right] } => MostOf(left) * MostOf(right) <= uint.MaxValue,
        _ => false,
    };

    /// <summary>What a number without a sign is at most, as far as the function tells.</summary>
    private ulong MostOf(Value value, int steps = 0)
    {
        if (value.Type is not IntType { Bits: <= 64 and var bits })
        {
            return ulong.MaxValue;
        }

        ulong all = ulong.MaxValue >> (64 - bits);
        if (value is ConstantInt constant)
        {
            return constant.ZExtValue;
        }

        if (value is not Instruction { Operands: var operands } instruction || steps > MostSteps)
        {
            return all;
        }

        if (_most.TryGetValue(value, out ulong known))
        {
            return known;
        }

        // (a number that is computed from itself can be anything, as far as this goes)
        _most[value] = all;
        UInt128 most = instruction.Op switch
        {
            Opcode.Phi => operands.Aggregate(UInt128.Zero, (largest, operand) => UInt128.Max(largest, Most(operand))),
            Opcode.Select => UInt128.Max(Most(operands[1]), Most(operands[2])),
            Opcode.ZExt or Opcode.Trunc => Most(operands[0]),
            Opcode.And => operands[1] is ConstantInt mask ? mask.ZExtValue : UInt128.Min(Most(operands[0]), Most(operands[1])),
            Opcode.Or or Opcode.Xor => UInt128.MaxValue >> (int)UInt128.LeadingZeroCount(Most(operands[0]) | Most(operands[1]) | 1),
            Opcode.Add => Most(operands[0]) + Most(operands[1]),
            Opcode.Mul => Most(operands[0]) * Most(operands[1]),
            Opcode.LShr when operands[1] is ConstantInt { ZExtValue: < 64 and var count } => Most(operands[0]) >> (int)count,
            Opcode.Shl when operands[1] is ConstantInt { ZExtValue: < 64 and var count } => Most(operands[0]) << (int)count,
            _ => all,
        };
        return _most[value] = most > all ? all : (ulong)most;

        UInt128 Most(Value operand) => MostOf(operand, steps + 1);
    }

    private bool IsWorthIt(List<Instruction> numbers, HashSet<Value> others)
    {
        if (!others.All(static value => value is Instruction))
        {
            return false;
        }

        double saved = numbers.SelectMany(UsersOf).Where(user => IsWidening(user) && IsInLoop(user) && CostsInstruction(user)).Sum(FrequencyOf);
        if (saved < Often)
        {
            return false;
        }

        // (what is a small number or the lower half of a wide one is not held itself then)
        double needed = others.Cast<Instruction>().Where(number => !IsWideAnyway(number)).Sum(FrequencyOf);
        var computed = new HashSet<Value>(numbers, ReferenceEqualityComparer.Instance);
        foreach (var number in numbers.Concat(others.Where(static value => value is not Instruction { Op: Opcode.ZExt or Opcode.Trunc })))
        {
            needed += UsersOf(number).OfType<PhiInst>().Where(phi => !computed.Contains(phi)).Sum(phi => phi.IncomingBlocks.Where((_, i) => phi.Operands[i] == number).Sum(block => _frequencies[block.Index]));
        }

        return saved > needed * LeastGain;
    }

    /// <summary>
    /// Whether a widening is more than a part of what takes the number: the count of a shift, a number that Arm64 widens as it adds or subtracts it, or the index of an element
    /// that is loaded or stored, which the access widens and scales.
    /// </summary>
    private bool CostsInstruction(Instruction widening)
    {
        var users = UsersOf(widening);
        return users is not [GetElementPtrInst { SourceElementType: var element, Operands: [_, var index] } place] || index != widening || !IsOnlyAccessed(place, element.StoreSize)
            ? users.Exists(user => user switch
            {
                { Op: Opcode.Shl or Opcode.LShr or Opcode.AShr or Opcode.Sub } => user.Operands[0] == widening,
                { Op: Opcode.Add } or GetElementPtrInst { SourceElementType: IntType { Bits: 8 }, Operands.Length: 2 } => false,
                _ => true,
            })
            : false;
    }

    /// <summary>Whether the address of an element is only that of one access to all of it.</summary>
    private bool IsOnlyAccessed(Instruction place, long size) => UsersOf(place) switch
    {
        [LoadInst load] => load.Type.StoreSize == size,
        [StoreInst store] => store.Operands[0] != place && store.Operands[0].Type.StoreSize == size,
        _ => false,
    };

    /// <summary>Whether the same number with 64 bits costs no instruction.</summary>
    private bool IsWideAnyway(Instruction number) => number switch
    {
        LoadInst or { Op: Opcode.ZExt, Operands: [LoadInst] } => true,
        _ => IsLowerHalfOfSame(number) || _wide.ContainsKey(number),
    };

    /// <summary>Whether a number is the lower half of one that has nothing but zeros above it.</summary>
    private bool IsLowerHalfOfSame(Instruction number) => number is { Op: Opcode.Trunc, Operands: [{ Type: IntType { Bits: 64 } } whole] } && MostOf(whole) <= uint.MaxValue;

    private void Widen(List<Instruction> numbers, HashSet<Value> others)
    {
        foreach (var number in others.Cast<Instruction>().Where(number => !_wide.ContainsKey(number)))
        {
            if (IsLowerHalfOfSame(number))
            {
                _wide[number] = number.Operands[0];
                _dropped.Add(number);
            }
            else if (number is { Op: Opcode.ZExt, Operands: [Instruction small] })
            {
                _wide[number] = WideOfSmall(small);
                _dropped.Add(number);
            }
            else
            {
                var wide = new Instruction { Type = s_wide, Op = Opcode.ZExt, Operands = [number] };
                _wide[number] = wide;
                PutAfter(number, wide);
            }
        }

        foreach (var number in numbers)
        {
            var wide = number switch
            {
                PhiInst phi => new PhiInst { Type = s_wide, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks },
                CallInst call => LowestBits.Widened(call),
                _ => new Instruction { Type = s_wide, Op = number.Op },
            };
            _wide[number] = wide;
            PutAfter(number, wide);
            _dropped.Add(number);
        }

        // (the operands are the wide ones, or are taken to be so when the code is rewritten)
        foreach (var number in numbers)
        {
            var taken = new HashSet<Value>(OperandsOf(number), ReferenceEqualityComparer.Instance);
            bool isMasked = number is { Op: Opcode.And, Operands: var masked } && Array.Exists(masked, static operand => operand is not ConstantInt);
            ((Instruction)_wide[number]).Operands = Array.ConvertAll(number.Operands, operand => !taken.Contains(operand) ? operand : operand switch
            {
                // (x64 has instructions with constants of 32 bits that are widened with their sign, and a mask may have any upper half: there are zeros in the number that is masked)
                ConstantInt constant => new ConstantInt { Type = s_wide, Value = isMasked ? (ulong)(long)(int)constant.ZExtValue : constant.ZExtValue },
                ConstantUndef => new ConstantInt { Type = s_wide, Value = 0 },
                _ => _wide[operand],
            });
        }
    }

    private Instruction WideOfSmall(Instruction small)
    {
        if (!_small.TryGetValue(small, out var wide))
        {
            wide = _small[small] = new Instruction { Type = s_wide, Op = Opcode.ZExt, Operands = [small] };
            PutAfter(small, wide);
        }

        return wide;
    }

    private void PutAfter(Instruction instruction, Instruction made)
    {
        made.Location = instruction.Location;
        (_after.TryGetValue(instruction, out var others) ? others : _after[instruction] = []).Add(made);
    }

    private void Rewrite()
    {
        // The phis of a block are before everything else
        foreach (var block in _function.Blocks)
        {
            var phis = new List<Instruction>();
            var code = new List<Instruction>(block.Instructions.Count);
            foreach (var instruction in block.Instructions)
            {
                if (!_dropped.Contains(instruction) && NowOf(instruction) == instruction)
                {
                    Add(instruction);
                }

                foreach (var made in _after.GetValueOrDefault(instruction) ?? [])
                {
                    Add(made);
                }
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(phis);
            block.Instructions.AddRange(code);
            block.Instructions.ForEach(instruction => instruction.Parent = block);

            void Add(Instruction instruction)
            {
                if (instruction is not PhiInst)
                {
                    Take(instruction, _ => code, isBeforeBranch: false);
                }

                (instruction is PhiInst ? phis : code).Add(instruction);
            }
        }

        // What a phi takes is made at the end of the block that it comes from
        foreach (var phi in Instructions.OfType<PhiInst>().ToArray())
        {
            Take(phi, i => phi.IncomingBlocks[i].Instructions, isBeforeBranch: true);
        }
    }

    /// <summary>
    /// Has an instruction take what is there now of each operand: the wide number, or the lower half of it, which is made at the end of some code, or before the branch there.
    /// </summary>
    private void Take(Instruction instruction, Func<int, List<Instruction>> codeOf, bool isBeforeBranch)
    {
        instruction.Operands = [.. instruction.Operands.Select((operand, i) =>
        {
            operand = NowOf(operand);
            if (!_wide.TryGetValue(operand, out var wide) || wide == instruction)
            {
                return operand;
            }

            // (each takes it anew: as one value for all it would be held beside the number)
            var code = codeOf(i);
            var lower = new Instruction { Type = operand.Type, Op = Opcode.Trunc, Operands = [NowOf(wide)], Location = instruction.Location };
            if (isBeforeBranch)
            {
                lower.Parent = code[^1].Parent;
            }

            code.Insert(isBeforeBranch ? code.Count - 1 : code.Count, lower);
            return lower;
        })];
    }

    /// <summary>What a widening is now: the number that is computed wide itself, or the only widening of a small one.</summary>
    private Value NowOf(Value value)
    {
        while (value is Instruction { Op: Opcode.ZExt, Type: IntType { Bits: 64 }, Operands: [Instruction number] } widening)
        {
            if ((number.Type.IntegerBits == 32 ? _wide.GetValueOrDefault(number) : _small.GetValueOrDefault(number)) is not { } wide || wide == widening || IsForPointer(widening))
            {
                break;
            }

            value = wide;
        }

        return value;
    }
}
