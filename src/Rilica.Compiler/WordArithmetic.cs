using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// What is computed of integers that are held as words of 64 bits, the lowest first: instructions that take and give words, put
/// where an instruction on the whole integers stands. The passes that take integers apart have it in common
/// (<see cref="FunctionLowering"/> for more than 128 bits, <see cref="IntegersOfTwoWords"/> for 128).
/// </summary>
internal static class WordArithmetic
{
    public static readonly IntType Type = FunctionLowering.IntegerOf(64);

    private static readonly IntType s_truth = FunctionLowering.IntegerOf(1);

    private static readonly IntType s_twoWords = FunctionLowering.IntegerOf(128);

    public static ConstantInt Word(ulong value) => new() { Type = Type, Value = value };

    private static ConstantInt Truth(bool value) => new() { Type = s_truth, Value = value ? 1u : 0u };

    /// <summary>An integer of 128 bits at most as another such.</summary>
    public static Value Resize(List<Instruction> code, Instruction at, Value value, IntType type, bool isSigned)
    {
        int bits = value.Type.IntegerBits;
        return value switch
        {
            _ when bits == type.Bits => value,
            ConstantInt constant when type.Bits < bits => new ConstantInt { Type = type, Value = constant.Value & (UInt128.MaxValue >> (128 - type.Bits)) },
            ConstantInt constant when !isSigned => new ConstantInt { Type = type, Value = constant.Value },
            _ => FunctionLowering.Append(code, at, new Instruction
            {
                Type = type,
                Op = type.Bits < bits ? Opcode.Trunc : isSigned ? Opcode.SExt : Opcode.ZExt,
                Operands = [value],
            }),
        };
    }

    /// <summary>
    /// An operation on words. A word that is known to be zero is none, as most are of a number that was made wider; and
    /// what is known of both is computed.
    /// </summary>
    public static Value Do(List<Instruction> code, Instruction at, Opcode operation, Value first, Value second)
    {
        if (first is ConstantInt { ZExtValue: var a } && second is ConstantInt { ZExtValue: var b })
        {
            return Word(operation switch
            {
                Opcode.Add => a + b,
                Opcode.Sub => a - b,
                Opcode.Mul => a * b,
                Opcode.And => a & b,
                Opcode.Or => a | b,
                Opcode.Xor => a ^ b,
                Opcode.Shl => a << (int)b,
                Opcode.LShr => a >> (int)b,
                Opcode.AShr => (ulong)((long)a >> (int)b),
                _ => throw new InvalidOperationException($"{operation} is not computed of constants"),
            });
        }

        bool isFirstZero = first is ConstantInt { ZExtValue: 0 }, isSecondZero = second is ConstantInt { ZExtValue: 0 };
        return operation switch
        {
            Opcode.Add or Opcode.Or or Opcode.Xor when isFirstZero => second,
            Opcode.And or Opcode.Shl or Opcode.LShr or Opcode.AShr or Opcode.Mul when isFirstZero => first,
            Opcode.And or Opcode.Mul when isSecondZero => second,
            _ when isSecondZero => first,
            Opcode.And when first is ConstantInt { ZExtValue: ulong.MaxValue } => second,
            Opcode.And when second is ConstantInt { ZExtValue: ulong.MaxValue } => first,
            Opcode.Mul when first is ConstantInt { ZExtValue: 1 } => second,
            Opcode.Mul when second is ConstantInt { ZExtValue: 1 } => first,
            _ => FunctionLowering.Append(code, at, new Instruction { Type = Type, Op = operation, Operands = [first, second] }),
        };
    }

    public static Value Compare(List<Instruction> code, Instruction at, IntPredicate predicate, Value first, Value second) =>
        FunctionLowering.Append(code, at, new ICmpInst { Type = s_truth, Op = Opcode.ICmp, Predicate = predicate, Operands = [first, second] });

    public static Value Choose(List<Instruction> code, Instruction at, Value condition, Value whenTrue, Value whenFalse) => whenTrue == whenFalse
        ? whenTrue
        : FunctionLowering.Append(code, at, new Instruction { Type = whenTrue.Type, Op = Opcode.Select, Operands = [condition, whenTrue, whenFalse] });

    /// <summary>The word above a number that has a sign: that of its highest word in all bits.</summary>
    public static Value SignOf(List<Instruction> code, Instruction at, Value highest) => Do(code, at, Opcode.AShr, highest, Word(63));

    /// <summary>The words of a sum or a difference, with what each carries to the next.</summary>
    public static Value[] Sum(List<Instruction> code, Instruction at, Opcode operation, Value[] first, Value[] second)
    {
        var made = new Value[first.Length];
        Value carry = Word(0);
        for (int i = 0; i < made.Length; i++)
        {
            // (nothing takes what the last carries)
            bool isLast = i == made.Length - 1;
            var (sum, one) = Carried(first[i], second[i], isLast);
            (made[i], var other) = Carried(sum, carry, isLast);
            carry = Do(code, at, Opcode.Or, one, other);
        }

        return made;

        // (a sum is less than what it is of where it has passed the end; a difference has where it is of less)
        (Value Made, Value Carry) Carried(Value a, Value b, bool isLast)
        {
            var result = Do(code, at, operation, a, b);
            if (isLast || b is ConstantInt { ZExtValue: 0 } || (operation == Opcode.Add && a is ConstantInt { ZExtValue: 0 }))
            {
                return (result, Word(0));
            }

            var passes = Compare(code, at, IntPredicate.Ult, operation == Opcode.Add ? result : a, b);
            return (result, Resize(code, at, passes, Type, isSigned: false));
        }
    }

    /// <summary>
    /// The words of a product, as it is computed by hand: each word of the one by all of the other, added to what is there.
    /// Nothing is computed for a word of the one that is known to be zero, so the one is the operand that has more of them: a
    /// constant (which LLVM has on the right), or a number that was made wider.
    /// </summary>
    public static Value[] Product(List<Instruction> code, Instruction at, Value[] first, Value[] second)
    {
        if (second.Count(IsZero) > first.Count(IsZero))
        {
            (first, second) = (second, first);
        }

        var made = new Value[first.Length];
        Array.Fill(made, Word(0));
        for (int i = 0; i < made.Length; i++)
        {
            if (IsZero(first[i]))
            {
                continue;
            }

            Value carry = Word(0);
            for (int j = 0; i + j < made.Length; j++)
            {
                // (nothing takes what is above the last)
                (made[i + j], carry) = i + j == made.Length - 1
                    ? (Do(code, at, Opcode.Add, Do(code, at, Opcode.Add, Do(code, at, Opcode.Mul, first[i], second[j]), made[i + j]), carry), carry)
                    : Step(first[i], second[j], made[i + j], carry);
            }
        }

        return made;

        // (a product of two words and two words more are never more than two words hold)
        (Value Low, Value High) Step(Value a, Value b, Value there, Value carry)
        {
            Value? sum = IsZero(b)
                ? null
                : FunctionLowering.Append(code, at, new Instruction { Type = s_twoWords, Op = Opcode.Mul, Operands = [Wide(a), Wide(b)] });
            foreach (var more in (Value[])[there, carry])
            {
                if (!IsZero(more))
                {
                    sum = sum is null
                        ? Wide(more)
                        : FunctionLowering.Append(code, at, new Instruction { Type = s_twoWords, Op = Opcode.Add, Operands = [sum, Wide(more)] });
                }
            }

            if (sum is null)
            {
                return (Word(0), Word(0));
            }

            var above = FunctionLowering.Append(code, at, new Instruction
            {
                Type = s_twoWords,
                Op = Opcode.LShr,
                Operands = [sum, new ConstantInt { Type = s_twoWords, Value = 64 }],
            });
            return (Resize(code, at, sum, Type, isSigned: false), Resize(code, at, above, Type, isSigned: false));
        }

        Value Wide(Value word) => Resize(code, at, word, s_twoWords, isSigned: false);

        static bool IsZero(Value word) => word is ConstantInt { ZExtValue: 0 };
    }

    /// <summary>
    /// The words of a shift: whole words first, by as many as the number of bits says at once where that is known, and
    /// otherwise by 1, 2, 4 and so on where it has that bit; and then the bits that are left, from each word and the next.
    /// A number of bits that is known has to be less than the words have.
    /// </summary>
    public static Value[] Shift(List<Instruction> code, Instruction at, Opcode operation, Value[] words, Value count)
    {
        bool isLeft = operation == Opcode.Shl;
        var beyond = operation == Opcode.AShr ? SignOf(code, at, words[^1]) : Word(0);
        Value WordAt(int i) => i < 0 ? Word(0) : i < words.Length ? words[i] : beyond;

        if (count is ConstantInt { ZExtValue: var known })
        {
            words = Moved((int)(known / 64));
            count = Word(known % 64);
        }
        else
        {
            for (int by = 1; by < words.Length; by *= 2)
            {
                var isBy = Compare(code, at, IntPredicate.Ne, Do(code, at, Opcode.And, count, Word(64 * (ulong)by)), Word(0));
                words = [.. Moved(by).Zip(words, (moved, word) => Choose(code, at, isBy, moved, word))];
            }

            count = Do(code, at, Opcode.And, count, Word(63));
        }

        if (count is ConstantInt { ZExtValue: 0 })
        {
            return words;
        }

        // (what comes from the next word is moved by the others of its 64 bits: by one and then by the rest of them where
        // the number is not known, since by 64 at once is by nothing)
        var (here, there) = isLeft ? (Opcode.Shl, Opcode.LShr) : (Opcode.LShr, Opcode.Shl);
        var one = Word(count is ConstantInt ? 0ul : 1);
        var others = count is ConstantInt bits ? Word(64 - bits.ZExtValue) : Do(code, at, Opcode.Xor, count, Word(63));
        var made = new Value[words.Length];
        for (int i = 0; i < made.Length; i++)
        {
            // (the highest word of a number with a sign brings its sign itself)
            if (!isLeft && i == made.Length - 1)
            {
                made[i] = Do(code, at, operation, words[i], count);
                continue;
            }

            var next = Do(code, at, there, Do(code, at, there, WordAt(isLeft ? i - 1 : i + 1), one), others);
            made[i] = Do(code, at, Opcode.Or, Do(code, at, here, words[i], count), next);
        }

        return made;

        Value[] Moved(int by) => [.. Enumerable.Range(0, words.Length).Select(i => WordAt(isLeft ? i - by : i + by))];
    }

    /// <summary>
    /// A comparison: of all words for being the same, and for which is less from the lowest word up, where each that
    /// is not the same decides anew.
    /// </summary>
    public static Value Comparison(List<Instruction> code, Instruction at, IntPredicate predicate, Value[] first, Value[] second)
    {
        if (predicate is IntPredicate.Eq or IntPredicate.Ne)
        {
            Value differs = Word(0);
            for (int i = 0; i < first.Length; i++)
            {
                differs = Do(code, at, Opcode.Or, differs, Do(code, at, Opcode.Xor, first[i], second[i]));
            }

            return Compare(code, at, predicate, differs, Word(0));
        }

        var (lowest, others, last) = predicate switch
        {
            IntPredicate.Ult => (IntPredicate.Ult, IntPredicate.Ult, IntPredicate.Ult),
            IntPredicate.Ule => (IntPredicate.Ule, IntPredicate.Ult, IntPredicate.Ult),
            IntPredicate.Ugt => (IntPredicate.Ugt, IntPredicate.Ugt, IntPredicate.Ugt),
            IntPredicate.Uge => (IntPredicate.Uge, IntPredicate.Ugt, IntPredicate.Ugt),
            IntPredicate.Slt => (IntPredicate.Ult, IntPredicate.Ult, IntPredicate.Slt),
            IntPredicate.Sle => (IntPredicate.Ule, IntPredicate.Ult, IntPredicate.Slt),
            IntPredicate.Sgt => (IntPredicate.Ugt, IntPredicate.Ugt, IntPredicate.Sgt),
            _ => (IntPredicate.Uge, IntPredicate.Ugt, IntPredicate.Sgt),
        };

        // What the words so far say, or null where it is known without them: they are the same, or one is 0
        Value? result = null;
        bool isKnown = lowest is IntPredicate.Ule or IntPredicate.Uge;
        for (int i = 0; i < first.Length; i++)
        {
            Value a = first[i], b = second[i];
            bool isLast = i == first.Length - 1;
            if (a == b || (a is ConstantInt { ZExtValue: var x } && b is ConstantInt { ZExtValue: var y } && x == y))
            {
                continue;
            }

            if (result is null && !isLast &&
                ((b is ConstantInt { ZExtValue: 0 } && (others == IntPredicate.Ult) != isKnown) ||
                 (a is ConstantInt { ZExtValue: 0 } && (others == IntPredicate.Ugt) != isKnown)))
            {
                // (no number is less than 0, and every one is as much at least)
                continue;
            }

            var strict = isLast ? last : others;
            result = result is null
                ? Compare(code, at, isKnown ? OrEqual(strict) : strict, a, b)
                : Choose(code, at, Compare(code, at, IntPredicate.Eq, a, b), result, Compare(code, at, strict, a, b));
        }

        return result ?? Truth(isKnown);
    }

    private static IntPredicate OrEqual(IntPredicate predicate) => predicate switch
    {
        IntPredicate.Ult => IntPredicate.Ule,
        IntPredicate.Ugt => IntPredicate.Uge,
        IntPredicate.Slt => IntPredicate.Sle,
        _ => IntPredicate.Sge,
    };
}
