using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Holds a number of 8 or 16 bits that a loop hands on, and uses with 64 bits and its sign, with 64 bits, before a function is compiled.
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
/// What needs the lower bits only takes them from the wide number, for which the JIT needs no instruction. A comparison of two such numbers, for equality or
/// with the sign, is one of the wide ones. Numbers without a sign need none of this: a load leaves zeros above them, and those stay
/// (FunctionCompiler.FindZeroExtendedPhis).
/// </para>
/// </remarks>
internal sealed class NumbersHeldWide
{
    /// <summary>How many times as often as numbers have to be widened anew those have to be used wide that are so already.</summary>
    private const double LeastGain = 1.5;

    private static readonly IntType s_wide = FunctionLowering.IntegerOf(64);

    private readonly Function _function;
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
                HoldWide(phis);
            }
        }

        if (_wide.Count == 0)
        {
            return;
        }

        foreach (var (number, wide) in _wide.ToArray())
        {
            ReplaceUses(number, wide);
        }

        foreach (var block in _function.Blocks)
        {
            Rewrite(block);
        }
    }

    /// <summary>Whether the widenings that are not needed any more run more often than those that are needed instead. A load needs none.</summary>
    private bool IsWorthIt(List<PhiInst> phis)
    {
        var taken = new HashSet<Value>(phis.SelectMany(static phi => phi.Operands).Except(phis), ReferenceEqualityComparer.Instance);

        // (nothing can be put after a call that may leave by an exception, or before a landing pad)
        if (taken.Any(static value => !CanBeWidened(value)) ||
            phis.Exists(static phi => phi.Parent.Instructions.Exists(static instruction => instruction is LandingPadInst)))
        {
            return false;
        }

        double needed = taken.Where(static value => value is Argument or Instruction and not LoadInst).Sum(FrequencyOf);
        return phis.Concat(taken).SelectMany(UsersOf).Distinct().Where(IsWidening).Sum(FrequencyOf) > needed * LeastGain;
    }

    private static bool CanBeWidened(Value value) =>
        value is Argument or ConstantInt or ConstantUndef || (value is Instruction instruction && instruction != instruction.Parent.Terminator);

    private double FrequencyOf(Value value) => _frequencies[value is Instruction instruction ? instruction.Parent.Index : 0];

    private void HoldWide(List<PhiInst> phis)
    {
        foreach (var phi in phis)
        {
            var wide = new PhiInst { Type = s_wide, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks };
            _wide[phi] = wide;
            PutAfter(phi, wide);
        }

        foreach (var phi in phis)
        {
            _wide[phi].Operands = Array.ConvertAll(phi.Operands, WideOf);
            _dropped.Add(phi);
        }
    }

    /// <summary>A number with 64 bits, which is made where the number is if there is none.</summary>
    private Value WideOf(Value number)
    {
        if (number is ConstantInt constant)
        {
            int above = s_wide.Bits - constant.Type.IntegerBits;
            return new ConstantInt { Type = s_wide, Value = (ulong)((long)(constant.ZExtValue << above) >> above) };
        }

        if (number is ConstantUndef)
        {
            return new ConstantInt { Type = s_wide, Value = 0 };
        }

        if (!_wide.TryGetValue(number, out var wide))
        {
            wide = _wide[number] = new Instruction { Type = s_wide, Op = Opcode.SExt, Operands = [number] };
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

            if (IsWidening(user))
            {
                foreach (var next in UsersOf(user))
                {
                    next.Operands = Array.ConvertAll(next.Operands, operand => operand == user ? wide : operand);
                }

                _dropped.Add(user);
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
