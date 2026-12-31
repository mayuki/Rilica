using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Holds a number of 8 or 16 bits that a loop hands on, and uses with 64 bits and its sign, with 64 or 32 bits, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// Tables of small numbers that lead to other places of the table are so: the chains of a compressor's match finder, the trees of
/// a Huffman code. Each round loads a number, widens it to a place, and loads the next from there. As the IR has it, the phi
/// is narrow and the widening is where the number is used: two instructions of the JIT's (<c>sxth; sxtw</c>), one after the other between a load
/// and the next, which waits for them. A load can widen as it loads (<c>ldrsh x</c>), so all phis that hand the number on to each other
/// are wide here, and what they take is widened where it is made. LLVM's back ends widen it at the use too, but by one instruction.
/// (libdeflate's strongest compression takes 0.91 of the time so on an Apple M4, and LAME's decoder 0.98.)
/// </para>
/// <para>
/// The JIT has a load widen to 64 bits only if its address is a pointer with or without a constant (<c>Lowering::ContainCheckCast</c>), and makes
/// <c>ldrsh w; sxtw</c> of one from an element of an array. If there is one of those, the numbers have 32 bits: an addition and an address
/// widen such a number themselves (<c>add x, x, w, sxtw</c>), and the lower bits of it are the place of the next with nothing in between.
/// </para>
/// <para>
/// What needs the lower bits only takes them from the wide number, for which the JIT needs no instruction. A comparison of two such numbers, for equality or
/// with the sign, is one of the wide ones. Numbers without a sign need none of this: a load leaves zeros above them, and those stay
/// (FunctionCompiler.FindZeroExtendedPhis).
/// </para>
/// </remarks>
internal sealed class NumbersHeldWide
{
    /// <summary>How many times as often as numbers have to be widened anew those have to be used wide that are so already.</summary>
    private const double LeastGain = 1.5;

    private readonly Function _function;

    /// <summary>What the numbers of the function are held as.</summary>
    private IntType _held = FunctionLowering.IntegerOf(64);

    private readonly double[] _frequencies;
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>The wide form of each number that has one.</summary>
    private readonly Dictionary<Value, Instruction> _wide = new(ReferenceEqualityComparer.Instance);

    /// <summary>What is made for an instruction, and comes after it.</summary>
    private readonly Dictionary<Instruction, List<Instruction>> _after = new(ReferenceEqualityComparer.Instance);
    private readonly List<Instruction> _ofArguments = [];

    private readonly HashSet<Instruction> _dropped = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _compared = new(ReferenceEqualityComparer.Instance);

    private NumbersHeldWide(FunctionControlFlow flow)
    {
        _function = flow.Function;
        _frequencies = BlockFrequencies.Of(_function, flow.Dominators);
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction or Argument)
                {
                    (_users.TryGetValue(operand, out var users) ? users : _users[operand] = []).Add(instruction);
                }
            }
        }
    }

    private IEnumerable<Instruction> Instructions => _function.Blocks.SelectMany(static block => block.Instructions);

    /// <summary>What took a value when the pass began. Without LLVM's optimizer there are phis that nothing takes.</summary>
    private List<Instruction> UsersOf(Value value) => _users.TryGetValue(value, out var users) ? users : [];

    public static void Run(FunctionControlFlow flow)
    {
        // (few functions have any)
        if (flow.Function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => NarrowPhiOf(instruction) is not null)))
        {
            new NumbersHeldWide(flow).Run();
        }
    }

    /// <summary>The phi of a narrow number that an instruction widens, or null for any other instruction.</summary>
    private static PhiInst? NarrowPhiOf(Instruction instruction) =>
        IsWidening(instruction) && instruction.Operands[0] is PhiInst { Type: IntType { Bits: 8 or 16 } } phi ? phi : null;

    private static bool IsWidening(Instruction instruction) => instruction is { Op: Opcode.SExt, Type: IntType { Bits: 64 } };

    private void Run()
    {
        var groups = new List<List<PhiInst>>();
        var seen = new HashSet<PhiInst>(ReferenceEqualityComparer.Instance);
        foreach (var first in Instructions.Select(NarrowPhiOf).OfType<PhiInst>().ToArray())
        {
            if (!seen.Add(first))
            {
                continue;
            }

            // All phis that hand the number on to each other
            var phis = new List<PhiInst> { first };
            for (int i = 0; i < phis.Count; i++)
            {
                phis.AddRange(phis[i].Operands.OfType<PhiInst>().Concat(UsersOf(phis[i]).OfType<PhiInst>()).Where(seen.Add));
            }

            if (IsWorthIt(phis))
            {
                groups.Add(phis);
            }
        }

        if (groups.Count == 0)
        {
            return;
        }

        if (groups.Exists(phis => phis.Exists(phi => Array.Exists(phi.Operands, IsElement))))
        {
            _held = FunctionLowering.IntegerOf(32);
        }

        groups.ForEach(HoldWide);
        foreach (var (number, wide) in _wide.ToArray())
        {
            ReplaceUses(number, wide);
        }

        foreach (var block in _function.Blocks)
        {
            Rewrite(block);
        }
    }

    /// <summary>Whether a number is loaded from an element of an array, by an address that the load computes itself.</summary>
    private bool IsElement(Value number) =>
        number is LoadInst { Operands: [GetElementPtrInst { Operands: [_, .., not ConstantInt] } address] } && UsersOf(address).TrueForAll(static user => user is LoadInst or StoreInst);

    /// <summary>Whether the widenings that are not needed any more run more often than those that are needed instead. A load needs none.</summary>
    private bool IsWorthIt(List<PhiInst> phis)
    {
        var taken = new HashSet<Value>(phis.SelectMany(static phi => phi.Operands).Except(phis), ReferenceEqualityComparer.Instance);
        if (taken.Any(static value => !CanBeWidened(value)))
        {
            return false;
        }

        double needed = taken.Where(static value => value is Argument or Instruction and not LoadInst).Sum(FrequencyOf);
        return phis.Concat(taken).SelectMany(UsersOf).Distinct().Where(IsWidening).Sum(FrequencyOf) > needed * LeastGain;
    }

    // (an invoke is a call in its block here, with a branch behind it)
    private static bool CanBeWidened(Value value) => value is Argument or ConstantInt or ConstantUndef or Instruction;

    private double FrequencyOf(Value value) => _frequencies[value is Instruction instruction ? instruction.Parent.Index : 0];

    private void HoldWide(List<PhiInst> phis)
    {
        foreach (var phi in phis)
        {
            var wide = new PhiInst { Type = _held, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks };
            _wide[phi] = wide;
            PutAfter(phi, wide);
        }

        foreach (var phi in phis)
        {
            _wide[phi].Operands = Array.ConvertAll(phi.Operands, WideOf);
            _dropped.Add(phi);
        }
    }

    /// <summary>A number with the bits that it is held with, which is made where the number is if there is none.</summary>
    private Value WideOf(Value number)
    {
        if (number is ConstantInt constant)
        {
            return new ConstantInt { Type = _held, Value = (ulong)constant.SExtValue & (ulong.MaxValue >> (64 - _held.Bits)) };
        }

        if (number is ConstantUndef)
        {
            return new ConstantInt { Type = _held, Value = 0 };
        }

        if (!_wide.TryGetValue(number, out var wide))
        {
            wide = _wide[number] = new Instruction { Type = _held, Op = Opcode.SExt, Operands = [number] };
            if (number is Instruction instruction)
            {
                PutAfter(instruction, wide);
            }
            else
            {
                _ofArguments.Add(wide);
            }
        }

        return wide;
    }

    private void PutAfter(Instruction instruction, Instruction made)
    {
        made.Location = instruction.Location;
        (_after.TryGetValue(instruction, out var others) ? others : _after[instruction] = []).Add(made);
    }

    /// <summary>Has everything that takes a number take the wide one, or its lower bits.</summary>
    private void ReplaceUses(Value number, Instruction wide)
    {
        Instruction? lower = null;
        foreach (var user in UsersOf(number).Distinct())
        {
            if (_dropped.Contains(user) || _compared.Contains(user))
            {
                continue;
            }

            if (user.Op == Opcode.SExt && user.Type.IntegerBits == _held.Bits)
            {
                Replace(user, wide);
            }
            else if (IsWidening(user))
            {
                user.Operands = [wide];
                UsersOf(user).ForEach(next => MaskBeforeWidening(next, user, wide));
            }
            else if (user is ICmpInst comparison && IsComparedWide(comparison))
            {
                comparison.Operands = Array.ConvertAll(comparison.Operands, WideOf);
                _compared.Add(comparison);
            }
            else if (number is PhiInst or LoadInst)
            {
                // (the phi is gone, and a load is one that widens only if nothing else takes its number)
                if (lower is null)
                {
                    lower = new Instruction { Type = number.Type, Op = Opcode.Trunc, Operands = [wide] };
                    PutAfter((Instruction)number, lower);
                }

                user.Operands = Array.ConvertAll(user.Operands, operand => operand == number ? lower : operand);
            }
        }
    }

    /// <summary>
    /// The lower bits of a number that is widened are those of the number itself, and zeros: they wait for no widening then.
    /// </summary>
    private void MaskBeforeWidening(Instruction masked, Instruction widened, Instruction number)
    {
        if (masked is { Op: Opcode.And, Operands: [var one, ConstantInt { ZExtValue: <= int.MaxValue and var mask }] } && one == widened)
        {
            var lower = new Instruction { Type = _held, Op = Opcode.And, Operands = [number, new ConstantInt { Type = _held, Value = mask }] };
            var whole = new Instruction { Type = masked.Type, Op = Opcode.ZExt, Operands = [lower] };
            PutAfter(masked, lower);
            PutAfter(masked, whole);
            Replace(masked, whole);
        }
    }

    private void Replace(Instruction instruction, Instruction other)
    {
        foreach (var user in UsersOf(instruction))
        {
            user.Operands = Array.ConvertAll(user.Operands, operand => operand == instruction ? other : operand);
        }

        _dropped.Add(instruction);
    }

    /// <summary>Whether a comparison can take wide numbers, and none has to be widened for it as often as it compares.</summary>
    private bool IsComparedWide(ICmpInst comparison) =>
        comparison.Predicate is IntPredicate.Eq or IntPredicate.Ne or IntPredicate.Slt or IntPredicate.Sle or IntPredicate.Sgt or IntPredicate.Sge &&
        Array.TrueForAll(comparison.Operands, number =>
            number is ConstantInt || _wide.ContainsKey(number) || (CanBeWidened(number) && FrequencyOf(number) < FrequencyOf(comparison)));

    /// <summary>Puts what was made into a block, and takes out what is not needed any more. The phis of a block are before everything else.</summary>
    private void Rewrite(BasicBlock block)
    {
        var phis = new List<Instruction>();
        var others = new List<Instruction>();
        foreach (var instruction in block.Instructions)
        {
            if (block.Index == 0 && _ofArguments.Count > 0 && instruction is not AllocaInst)
            {
                others.AddRange(_ofArguments);
                _ofArguments.Clear();
            }

            if (!_dropped.Contains(instruction))
            {
                (instruction is PhiInst ? phis : others).Add(instruction);
            }

            foreach (var made in _after.GetValueOrDefault(instruction) ?? [])
            {
                (made is PhiInst ? phis : others).Add(made);
            }
        }

        block.Instructions.Clear();
        block.Instructions.AddRange(phis);
        block.Instructions.AddRange(others);
        block.Instructions.ForEach(instruction => instruction.Parent = block);
    }
}
