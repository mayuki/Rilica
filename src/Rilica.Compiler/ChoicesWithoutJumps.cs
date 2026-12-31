using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes one of two values without a jump, before a function is compiled: what the one has more than the other is kept or cleared by
/// the bits of the condition, in a loop, and one of two floating-point numbers is taken by a comparison and a choice of vectors.
/// </summary>
/// <remarks>
/// <para>Processors have an instruction for a choice (<c>csel</c>, <c>cmov</c>), and machine code has it where data decides:
/// a jump that is predicted wrongly takes as long as fifty instructions. The JIT makes it of a jump over an assignment, but not
/// where a way leads back to that (<c>optIfConversion</c> leaves out the blocks that reach themselves). So every choice of a loop
/// was a jump.</para>
/// <para>Arithmetic takes two or three instructions more than a jump that is predicted well, which most are: the least of two
/// numbers, for one, is nearly always the same of them. It is for the kinds that are few instructions and that programs decide
/// by data: the amount of a number, a number or that number negated, a value or 0, one of two constants, both the least and the
/// greatest of two numbers (which are put in order then), and of two pointers of which the loop does not change one (the two halves
/// of a compressor's window, by whether a match is in the first). What the pointers are apart is computed before the loop, or in it
/// if the other one changes there. LZ4's best compression, which predicts choices between two that both change, ran longer with those.</para>
/// <para>Of floating-point numbers the JIT makes a jump outside of loops too ("SELECT of type float"), where LLVM's back ends have
/// <c>fcsel</c>. Those lie in the registers of vectors, for which it has a comparison and a choice, and that is no more instructions than native code has.
/// Where an integer decides that one is negated (the sign bit of a coefficient), that bit is moved to such a register.</para>
/// </remarks>
internal sealed class ChoicesWithoutJumps : FunctionRewriting
{
    private static readonly IntType s_long = FunctionLowering.IntegerOf(64), s_int = FunctionLowering.IntegerOf(32);

    private readonly Dominators _dominators;

    // By the block, the loops that it is in, from the outermost, each with the last block before it on every way
    private readonly Dictionary<BasicBlock, List<(IReadOnlySet<int> Blocks, BasicBlock Before)>> _loops = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(Opcode, Value, Value?, BasicBlock), Value> _before = [];

    // The choices between two pointers of which only the address of a place in what they lead to is taken, and by that address what they
    // were made of: the other pointer, and what is added to it where the condition holds
    private readonly Dictionary<Instruction, Instruction> _places = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, (Value Other, Value More)> _parts = new(ReferenceEqualityComparer.Instance);

    // What is made of one pair of numbers in one block, which all its choices take: how far they are apart where the first is less, or which bits
    // of two others differ where a condition holds
    private readonly Dictionary<(Value, Value, bool, BasicBlock), Value> _lesser = [];
    private readonly Dictionary<(Value, Value, Value, BasicBlock), Value> _differing = [];
    private readonly HashSet<(Value, Value, bool, BasicBlock)> _sorted;

    // By the condition: the blocks that have a mask of it
    private readonly Dictionary<Value, List<BasicBlock>> _masked = new(ReferenceEqualityComparer.Instance);

    private ChoicesWithoutJumps(Function function, Dominators dominators) : base(function)
    {
        _dominators = dominators;
        var all = _dominators.Loops();
        foreach (var loop in all)
        {
            // (not one of another loop that this one follows)
            int before = _dominators[loop.Header];
            while (before != _dominators[before] && all.Any(other => other.Blocks.Contains(before) && !other.Blocks.Contains(loop.Header)))
            {
                before = _dominators[before];
            }

            if (before != loop.Header)
            {
                foreach (int b in loop.Blocks)
                {
                    (_loops.TryGetValue(function.Blocks[b], out var loops) ? loops : _loops[function.Blocks[b]] = []).Add((loop.Blocks, function.Blocks[before]));
                }
            }
        }

        foreach (var loops in _loops.Values)
        {
            loops.Sort(static (a, b) => b.Blocks.Count.CompareTo(a.Blocks.Count));
        }

        var several = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        foreach (var user in Instructions)
        {
            foreach (var operand in user is CallInst call ? user.Operands.Append(call.Callee) : user.Operands)
            {
                if (operand is Instruction { Op: Opcode.Select, Type: PointerType } choice && !several.Contains(choice) && !(IsPlace(user, choice) && _places.TryAdd(choice, user)))
                {
                    several.Add(choice);
                    _places.Remove(choice);
                }
            }
        }

        _sorted = SortedPairs();

        static bool IsPlace(Instruction user, Instruction choice) => user is GetElementPtrInst { Type: PointerType, SourceElementType: IntType { Bits: 8 }, Operands: [var pointer, not Constant] } && pointer == choice;
    }

    /// <summary>
    /// The pairs of numbers, by the block, of which a loop takes both the lesser and the greater. Which of them is which is decided by data then. (Of only the
    /// lesser that is mostly not so: the best up to here stays the best.)
    /// </summary>
    private HashSet<(Value, Value, bool, BasicBlock)> SortedPairs()
    {
        HashSet<(Value, Value, bool, BasicBlock)> least = [], both = [];
        foreach (var call in Instructions.OfType<CallInst>().Where(call => LeastOrGreatest(call) is { IsLeast: true } && _loops.ContainsKey(call.Parent)))
        {
            least.Add((call.Operands[0], call.Operands[1], LeastOrGreatest(call)!.Value.IsSigned, call.Parent));
        }

        if (least.Count > 0)
        {
            foreach (var call in Instructions.OfType<CallInst>())
            {
                if (LeastOrGreatest(call) is (false, var isSigned) && Array.Find([(call.Operands[0], call.Operands[1], isSigned, call.Parent), (call.Operands[1], call.Operands[0], isSigned, call.Parent)], least.Contains) is { Item1: not null } pair)
                {
                    both.Add(pair);
                }
            }
        }

        return both;
    }

    private static (bool IsLeast, bool IsSigned)? LeastOrGreatest(CallInst call) => call is { IntrinsicName: { } name, Type: IntType { Bits: 32 } }
        ? FunctionCompiler.BaseName(name) switch
        {
            "smin" => (true, true),
            "umin" => (true, false),
            "smax" => (false, true),
            "umax" => (false, false),
            _ => null,
        }
        : null;

    /// <summary>The pair of <see cref="SortedPairs"/> that a choice or a condition is of, if it is of one.</summary>
    private (Value First, Value Second, bool IsSigned, BasicBlock Block)? PairOf(BasicBlock block, Value first, Value second, bool isSigned) =>
        _sorted.Contains((first, second, isSigned, block)) ? (first, second, isSigned, block) :
        _sorted.Contains((second, first, isSigned, block)) ? (second, first, isSigned, block) : null;

    private bool IsOfAPair(Instruction choice) => choice is { Op: Opcode.Select, Type: IntType { Bits: 32 or 64 }, Operands: [ICmpInst { Predicate: not (IntPredicate.Eq or IntPredicate.Ne) and var predicate } comparison, _, _] } &&
        PairOf(choice.Parent, comparison.Operands[0], comparison.Operands[1], predicate is IntPredicate.Slt or IntPredicate.Sle or IntPredicate.Sgt or IntPredicate.Sge) is not null;

    public static void Run(ModuleCompiler module, FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (module.UsesHostAddresses && function.Blocks.Any(static block => block.Instructions.Any(static instruction => IsOfAKind(instruction) || IsOfFloats(instruction))))
        {
            var choices = new ChoicesWithoutJumps(function, flow.Dominators);
            choices.ReplaceEach(choices.Replace);
        }
    }

    /// <summary>Whether an instruction chooses in a way that arithmetic can be good for, as far as it says itself.</summary>
    private static bool IsOfAKind(Instruction instruction) => instruction switch
    {
        CallInst { IntrinsicName: { } name, Type: IntType { Bits: 32 or 64 } } call => FunctionCompiler.BaseName(name) == "abs" || LeastOrGreatest(call) is not null,
        { Op: Opcode.Select, Operands: [not ConstantInt, var then, var otherwise] } => instruction.Type switch
        {
            PointerType => IsOfNumbers(instruction.Operands[0]) && then is not IR.Function && otherwise is not IR.Function,
            IntType { Bits: 32 or 64 } => IsZero(then) || IsZero(otherwise) || (then is ConstantInt && otherwise is ConstantInt) || instruction.Operands[0] is ICmpInst || NegationOf(then, otherwise) is not null,
            IntType { Bits: 8 or 16 } => then is ConstantInt && otherwise is ConstantInt,
            FloatType { Bits: 32 or 64 } => IsNegation(then, otherwise),
            _ => false,
        },
        _ => false,
    };

    /// <summary>What two numbers add up to, if the one is the other below 0 and maybe a constant more: <c>-x</c>, <c>~x</c> or <c>256 - x</c> beside <c>x</c>.</summary>
    private static long? NegationOf(Value one, Value other)
    {
        var (a, b) = (Parts(one), Parts(other));
        return a.Of == b.Of && a.IsBelow != b.IsBelow ? unchecked(a.More + b.More) : null;

        static (Value Of, bool IsBelow, long More) Parts(Value value) => value switch
        {
            Instruction { Op: Opcode.Sub, Operands: [ConstantInt from, var number] } => (number, true, from.SExtValue),
            Instruction { Op: Opcode.Xor, Operands: [var number, ConstantInt { SExtValue: -1 }] } => (number, true, -1),
            Instruction { Op: Opcode.Add, Operands: [var number, ConstantInt more] } => (number, false, more.SExtValue),
            _ => (value, false, 0),
        };
    }

    private static bool IsNegation(Value one, Value other) =>
        (one is Instruction { Op: Opcode.FNeg, Operands: [var negated] } && negated == other) || (other is Instruction { Op: Opcode.FNeg, Operands: [var back] } && back == one);

    /// <summary>Whether an instruction chooses between two floating-point numbers by how two compare that have the same type, or a narrower one.</summary>
    private static bool IsOfFloats(Instruction instruction) => instruction is { Op: Opcode.Select, Type: FloatType { Bits: (32 or 64) and var bits }, Operands: [FCmpInst comparison, ..] } &&
        comparison.Operands[0].Type is FloatType { Bits: (32 or 64) and var compared } && compared <= bits;

    /// <summary>
    /// A choice between two numbers as one between the first elements of two vectors: they lie in the same registers, and there the JIT takes
    /// the bits of the one or the other by what a comparison has set, in a loop as well.
    /// </summary>
    private static Instruction ChooseFloat(Instruction choice, List<Instruction> code)
    {
        var comparison = (FCmpInst)choice.Operands[0];
        var type = Aggregates.VectorOf(choice.Type, 128 / ((FloatType)choice.Type).Bits);
        var mask = Aggregates.VectorOf(FunctionLowering.IntegerOf(1), type.Count);
        var chosen = Make(code, Opcode.Select, type,
            Append(code, new FCmpInst { Type = mask, Op = Opcode.FCmp, Operands = [First(Widened(comparison.Operands[0])), First(Widened(comparison.Operands[1]))], Predicate = comparison.Predicate }),
            First(choice.Operands[1]), First(choice.Operands[2]));
        return Make(code, Opcode.ExtractElement, choice.Type, chosen, Of(0, s_long));

        // (What two numbers are to each other they are in a type with more digits as well)
        Value Widened(Value number) => number.Type.Equals(choice.Type) ? number
            : number is ConstantFloat constant ? new ConstantFloat { Type = choice.Type, Value = constant.Value }
            : Make(code, Opcode.FPExt, choice.Type, number);

        Value First(Value number) => number is ConstantFloat constant
            ? constant.IsZeroBits ? new ConstantZero { Type = type } : new ConstantAggregate { Type = type, Elements = [.. Enumerable.Repeat(constant, type.Count)] }
            : Make(code, Opcode.InsertElement, type, new ConstantUndef { Type = type, IsPoison = true }, number, Of(0, s_long));
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (IsOfFloats(instruction))
        {
            return ChooseFloat(instruction, code);
        }

        // The place in the other is computed beside the choice, and not after it: one addition fewer waits for another
        if (_parts.TryGetValue(instruction, out var parts))
        {
            return AddressOf(AddressOf(parts.Other, instruction.Operands[1]), parts.More);

            Instruction AddressOf(Value pointer, Value offset) =>
                Append(code, new GetElementPtrInst { Type = instruction.Type, Op = Opcode.GetElementPtr, Operands = [pointer, offset], SourceElementType = FunctionLowering.IntegerOf(8) });
        }

        if (!IsOfAKind(instruction) || !_loops.ContainsKey(instruction.Parent))
        {
            return null;
        }

        if (instruction is CallInst choice && LeastOrGreatest(choice) is var (isLeast, isSigned))
        {
            return PairOf(choice.Parent, choice.Operands[0], choice.Operands[1], isSigned) is { } pair ? ChooseOfPair(pair, isLeast, code) : null;
        }

        if (instruction is CallInst { Operands: [var number, ..], Type: IntType amount })
        {
            // (all bits are set for a number below 0, which that turns over and makes one more)
            var sign = Make(code, Opcode.AShr, amount, number, Of(amount.Bits - 1, amount));
            return Make(code, Opcode.Sub, amount, Make(code, Opcode.Xor, amount, number, sign), sign);
        }

        var (then, otherwise) = (instruction.Operands[1], instruction.Operands[2]);
        if (instruction.Type is FloatType)
        {
            return NegateFloat(instruction, code);
        }

        if (instruction.Type is IntType numbers && !IsZero(then) && !IsZero(otherwise) && !(then is ConstantInt && otherwise is ConstantInt))
        {
            return NegationOf(then, otherwise) is { } sum ? Negate(sum) : IsOfAPair(instruction) ? ChooseBits() : null;

            // Where all bits of the mask are set, -x of a number x: all its bits turned over, and 1 more
            Value Negate(long sum)
            {
                var number = otherwise;
                var condition = instruction.Operands[0];
                if (IsOfASign(condition))
                {
                    var comparison = (ICmpInst)condition;
                    if (comparison.Predicate == IntPredicate.Sgt)
                    {
                        number = then;
                    }

                    // The bits of a number of 8 bits, or 256 less them where the first is set, is the amount of the signed number
                    var signed = comparison.Operands[0];
                    int bits = ((IntType)signed.Type).Bits;
                    if (bits < 32 && sum == 1L << bits && number is Instruction { Op: Opcode.ZExt, Operands: [var narrow] } && narrow == signed)
                    {
                        (number, sum) = (Make(code, Opcode.SExt, numbers, signed), 0);
                        (signed, bits) = (number, numbers.Bits);
                    }

                    // (Arm64 has both shifts in the instructions that take them)
                    if (sum == 0 && bits == numbers.Bits)
                    {
                        return Make(code, Opcode.Add, numbers, Make(code, Opcode.Xor, numbers, number, Make(code, Opcode.AShr, numbers, signed, Of(bits - 1, numbers))),
                            Make(code, Opcode.LShr, numbers, signed, Of(bits - 1, numbers)));
                    }
                }

                var mask = MaskOf(code, instruction.Parent, condition, numbers);
                var sign = Widened((mask.Mask, false), numbers);
                number = mask.IsInverted ? then : otherwise;
                return sum == 0
                    ? Make(code, Opcode.Sub, numbers, Make(code, Opcode.Xor, numbers, number, sign), sign)
                    : Make(code, Opcode.Add, numbers, Make(code, Opcode.Xor, numbers, number, sign), Make(code, Opcode.And, numbers, sign, Of(sum + 1, numbers)));
            }

            // The one, with the bits turned over that the other has differently where that is to be taken
            Value ChooseBits()
            {
                var condition = instruction.Operands[0];
                if (!_differing.TryGetValue((condition, then, otherwise, instruction.Parent), out var bits) && !_differing.TryGetValue((condition, otherwise, then, instruction.Parent), out bits))
                {
                    var holds = Widened(MaskOf(code, instruction.Parent, condition, numbers), numbers);
                    bits = Make(code, Opcode.And, numbers, Make(code, Opcode.Xor, numbers, then, otherwise), holds);
                    _differing[(condition, then, otherwise, instruction.Parent)] = bits;
                }

                return Make(code, Opcode.Xor, numbers, otherwise, bits);
            }
        }

        if (instruction.Type is PointerType && !IsFixed(instruction.Parent, then) && !IsFixed(instruction.Parent, otherwise))
        {
            return null;
        }

        var type = instruction.Type is IntType integer ? integer : s_long;
        if (instruction.Type is IntType { Bits: < 32 })
        {
            // (two constants, which are computed with in 32 bits)
            (then, otherwise, type) = (Of(((ConstantInt)then).SExtValue, s_int), Of(((ConstantInt)otherwise).SExtValue, s_int), s_int);
        }

        var (mask, isInverted) = MaskOf(code, instruction.Parent, instruction.Operands[0], type);
        if (isInverted && then is ConstantInt { IsZero: false } && otherwise is ConstantInt { IsZero: false })
        {
            (then, otherwise, isInverted) = (otherwise, then, false);
        }

        Value one = AsInteger(code, instruction.Parent, then), other = AsInteger(code, instruction.Parent, otherwise);
        if (IsZero(one))
        {
            (one, other, isInverted) = (other, one, !isInverted);
            (then, otherwise) = (otherwise, then);
        }

        mask = Widened((mask, isInverted), type);

        // The other, and where the condition holds what the one is more
        Value more = Make(code, Opcode.And, type, IsZero(other) ? one : Apart(), mask);
        if (!IsZero(other) && _places.TryGetValue(instruction, out var place))
        {
            // (nothing else takes what stands for the choice)
            _parts[place] = (otherwise, more);
            return more;
        }

        var result = IsZero(other) ? more : Make(code, Opcode.Add, type, other, more);
        return instruction.Type is PointerType ? Make(code, Opcode.IntToPtr, instruction.Type, result)
            : instruction.Type is IntType { Bits: < 32 } ? Make(code, Opcode.Trunc, instruction.Type, result) : result;

        Value Apart() => one is ConstantInt first && other is ConstantInt second
            ? Of(unchecked(first.SExtValue - second.SExtValue), type)
            : Early(code, instruction.Parent, Opcode.Sub, type, one, other);

        Value Widened((Value Mask, bool IsInverted) of, IntType type)
        {
            var wide = ((IntType)of.Mask.Type).Bits.CompareTo(type.Bits) switch
            {
                0 => of.Mask,
                > 0 => Make(code, Opcode.Trunc, type, of.Mask),
                _ => Make(code, Opcode.SExt, type, of.Mask),
            };
            return of.IsInverted ? Make(code, Opcode.Xor, type, wide, Of(-1, type)) : wide;
        }
    }

    /// <summary>The lesser or the greater of two numbers of which both are taken: the second with what the first is less, or the first without that.</summary>
    private Instruction ChooseOfPair((Value First, Value Second, bool IsSigned, BasicBlock Block) pair, bool isLeast, List<Instruction> code)
    {
        if (!_lesser.TryGetValue(pair, out var less))
        {
            var widening = pair.IsSigned ? Opcode.SExt : Opcode.ZExt;
            var apart = Make(code, Opcode.Sub, s_long, Make(code, widening, s_long, pair.First), Make(code, widening, s_long, pair.Second));
            less = _lesser[pair] = Make(code, Opcode.Trunc, s_int, Make(code, Opcode.And, s_long, apart, Make(code, Opcode.AShr, s_long, apart, Of(63, s_long))));
        }

        return isLeast ? Make(code, Opcode.Add, s_int, pair.Second, less) : Make(code, Opcode.Sub, s_int, pair.First, less);
    }

    /// <summary>A floating-point number, with its sign turned over where the other of two is to be taken, which is that number negated.</summary>
    private static Instruction NegateFloat(Instruction choice, List<Instruction> code)
    {
        var (condition, then, otherwise) = (choice.Operands[0], choice.Operands[1], choice.Operands[2]);
        bool isNegatedWhere = then is Instruction { Op: Opcode.FNeg, Operands: [var number] } && number == otherwise;
        if (!isNegatedWhere)
        {
            condition = condition is ICmpInst comparison
                ? Append(code, new ICmpInst { Type = comparison.Type, Op = Opcode.ICmp, Operands = comparison.Operands, Predicate = FunctionCompiler.Opposite(comparison.Predicate) })
                : Make(code, Opcode.Xor, condition.Type, condition, new ConstantInt { Type = condition.Type, Value = 1 });
        }

        var bits = FunctionLowering.IntegerOf(((FloatType)choice.Type).Bits);
        var sign = Make(code, Opcode.BitCast, choice.Type, Make(code, Opcode.Shl, bits, Make(code, Opcode.ZExt, bits, condition), Of(bits.Bits - 1, bits)));
        VectorType numbers = Aggregates.VectorOf(choice.Type, 128 / bits.Bits), integers = Aggregates.VectorOf(bits, 128 / bits.Bits);
        var turned = Make(code, Opcode.Xor, integers, First(isNegatedWhere ? otherwise : then), First(sign));
        return Make(code, Opcode.ExtractElement, choice.Type, Make(code, Opcode.BitCast, numbers, turned), Of(0, s_long));

        Instruction First(Value value) =>
            Make(code, Opcode.BitCast, integers, Make(code, Opcode.InsertElement, numbers, new ConstantUndef { Type = numbers, IsPoison = true }, value, Of(0, s_long)));
    }

    private static bool IsZero(Value value) => value is ConstantInt { IsZero: true } or ConstantNull;

    /// <summary>Whether a condition is that a number is below 0, or that it is not.</summary>
    private static bool IsOfASign(Value condition) => condition is ICmpInst { Operands: [{ Type: IntType { Bits: 8 or 16 or 32 or 64 } }, ConstantInt right], Predicate: var predicate } &&
        ((predicate == IntPredicate.Slt && right.IsZero) || (predicate == IntPredicate.Sgt && right.SExtValue == -1));

    /// <summary>Whether a condition is the sign of a number, or of what two numbers are apart in 64 bits.</summary>
    private static bool IsOfNumbers(Value condition) =>
        IsOfASign(condition) || condition is ICmpInst { Operands: [{ Type: IntType { Bits: <= 32 } }, _], Predicate: not (IntPredicate.Eq or IntPredicate.Ne) };

    /// <summary>A number whose bits are all set where a condition holds and all clear where it does not, or the other way round.</summary>
    private (Value Mask, bool IsInverted) MaskOf(List<Instruction> code, BasicBlock block, Value condition, IntType type)
    {
        if (!IsOfNumbers(condition))
        {
            return (Make(code, Opcode.SExt, type, condition), false);
        }

        var comparison = (ICmpInst)condition;
        var (left, right, predicate) = (comparison.Operands[0], comparison.Operands[1], comparison.Predicate);
        if (IsOfASign(condition))
        {
            var number = (IntType)left.Type;
            if (number.Bits < 32)
            {
                (left, number) = (Make(code, Opcode.SExt, s_int, left), s_int);
            }

            return (Make(code, Opcode.AShr, number, left, Of(number.Bits - 1, number)), predicate == IntPredicate.Sgt);
        }

        // (a > b is b < a, a >= b is not a < b, and a <= b not b < a)
        var widening = predicate is IntPredicate.Slt or IntPredicate.Sle or IntPredicate.Sgt or IntPredicate.Sge ? Opcode.SExt : Opcode.ZExt;
        if (predicate is IntPredicate.Ugt or IntPredicate.Sgt or IntPredicate.Ule or IntPredicate.Sle)
        {
            (left, right) = (right, left);
        }

        // (All bits from the 33rd on are the sign. Each block takes another of them for the same condition: of two shifts by one count the JIT
        // makes one, and keeps it from block to block, where Arm64 has the shift in the instruction that takes it.)
        var less = Make(code, Opcode.Sub, s_long, Wide(left), Wide(right));
        var blocks = _masked.TryGetValue(condition, out var known) ? known : _masked[condition] = [];
        if (!blocks.Contains(block))
        {
            blocks.Add(block);
        }

        return (Make(code, Opcode.AShr, s_long, less, Of(Math.Max(33, 63 - blocks.IndexOf(block)), s_long)), predicate is IntPredicate.Ule or IntPredicate.Sle or IntPredicate.Uge or IntPredicate.Sge);

        Value Wide(Value value) => value is ConstantInt number
            ? Of(widening == Opcode.ZExt ? (long)number.ZExtValue : number.SExtValue, s_long)
            : Early(code, block, widening, s_long, value);
    }

    private Value AsInteger(List<Instruction> code, BasicBlock block, Value value) => value switch
    {
        ConstantNull => Of(0, s_long),
        { Type: PointerType } => Early(code, block, Opcode.PtrToInt, s_long, value),
        _ => value,
    };

    /// <summary>Computes something of one or two values before the outermost loop that changes neither, or where it is needed if each loop does.</summary>
    private Value Early(List<Instruction> code, BasicBlock block, Opcode operation, IRType type, Value first, Value? second = null)
    {
        Value[] operands = second is null ? [first] : [first, second];
        if (_loops[block].Find(loop => Array.TrueForAll(operands, value => IsApart(value, loop))) is not { Before: { } before })
        {
            return Make(code, operation, type, operands);
        }

        if (!_before.TryGetValue((operation, first, second, before), out var made))
        {
            var end = before.Instructions[^1];
            made = new Instruction { Type = type, Op = operation, Operands = operands, Parent = before, Location = end.Location };
            before.Instructions.Insert(before.Instructions.Count - 1, (Instruction)made);
            _before[(operation, first, second, before)] = made;
        }

        return made;
    }

    /// <summary>Whether some loop that a block is in does not change a value.</summary>
    private bool IsFixed(BasicBlock block, Value value) => _loops[block].Exists(loop => IsApart(value, loop));

    /// <summary>Whether a value is there before a loop. (One that was just made for a choice is not.)</summary>
    private bool IsApart(Value value, (IReadOnlySet<int> Blocks, BasicBlock Before) loop) => value is not Instruction { Parent: var parent } ||
        (parent is not null && !loop.Blocks.Contains(parent.Index) && _dominators.IsDominatedBy(loop.Before.Index, parent.Index));

    private static ConstantInt Of(long number, IntType type) => new() { Type = type, Value = type.Bits == 64 ? unchecked((ulong)number) : unchecked((ulong)number) & ((1UL << type.Bits) - 1) };

    private static Instruction Make(List<Instruction> code, Opcode operation, IRType type, params Value[] operands) =>
        Append(code, new Instruction { Type = type, Op = operation, Operands = operands });
}
