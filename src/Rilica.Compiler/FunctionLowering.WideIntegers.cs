using Rilica.IR;

namespace Rilica.Compiler;

/// <remarks>
/// <para>Integers of more bits than the runtime has a type for (<see cref="Aggregates.IsWideInteger"/>). No C has them
/// for WebAssembly or AArch64; LLVM's passes make them of vectors. Once functions of several files are inlined into
/// each other, instcombine has the last eight of <c>&lt;32 x i32></c> as one of four <c>i256</c>, and two of them as
/// an <c>i1024</c> that is shifted and cut to 64 bits.</para>
/// <para>Here they are words of 64 bits, the lowest first, and the last has the rest. What is done with one is done
/// with its words: a bitcast takes them from the bits of a vector or puts them there, a shift moves words and then
/// bits, a carry goes from each to the next. Most words of such a shift are cut off again: what computes them is
/// dropped at the end. Of what no pass makes of a vector, only sums and differences are there: products, divisions,
/// numbers of floating point and the intrinsics are reported.</para>
/// </remarks>
internal sealed partial class FunctionLowering
{
    /// <summary>A value of a type that is split, made here as its leaves: no instruction of the function computes it as one.</summary>
    private sealed class Parts : Value
    {
        public required Value[] Leaves { get; init; }
    }

    // Set where something is computed in words, of which not all may be used
    private bool _hasWideIntegers;

    /// <summary>True for an integer that is words here, and for a vector of such.</summary>
    private bool IsWide(IRType type) =>
        Aggregates.IsWideInteger(type) || (type is VectorType vector && Aggregates.IsWideInteger(vector.Element) && _aggregates.IsSplit(vector));

    /// <summary>Whether an instruction computes an integer that is words here or something of one.</summary>
    private static bool IsOfWideIntegers(Instruction instruction) =>
        instruction is CallInst { IntrinsicName: not null }
            or { Op: (>= Opcode.Add and <= Opcode.FNeg) or (>= Opcode.Trunc and <= Opcode.AddrSpaceCast) or Opcode.ICmp or Opcode.Select or Opcode.Freeze }
        && (Aggregates.IsWideInteger(instruction.Type) || Array.Exists(instruction.Operands, static operand => Aggregates.IsWideInteger(operand.Type)));

    // ---- A value and its words ----

    /// <summary>The leaves of a vector of wide integers as its elements.</summary>
    private Value[] InParts(Value[] leaves, IRType element) =>
        [.. leaves.Chunk(_aggregates.CountOf(element)).Select(each => new Parts { Type = element, Leaves = each })];

    /// <summary>The leaves of values of which each may be split.</summary>
    private Value[] AsLeaves(Value[] values) => Array.Exists(values, value => _aggregates.IsSplit(value.Type))
        ? [.. values.SelectMany(value => _aggregates.IsSplit(value.Type) ? LeavesOf(value) : [value])]
        : values;

    /// <summary>
    /// Adds an instruction that computes one value, of operands that are there already: what stands for it where it is of
    /// a wide integer.
    /// </summary>
    private Value AppendOne(List<Instruction> code, Instruction at, Instruction instruction)
    {
        if (!IsOfWideIntegers(instruction))
        {
            return Append(code, at, instruction);
        }

        var leaves = ComputeWide(At(at, instruction), instruction.Operands, code);
        return _aggregates.IsSplit(instruction.Type) ? new Parts { Type = instruction.Type, Leaves = leaves } : leaves[0];
    }

    private static ConstantInt Word(ulong value) => new() { Type = s_word, Value = value };

    private static readonly IntType s_word = IntegerOf(64);

    /// <summary>The words of an integer of any width, all of 64 bits: the last is extended to them.</summary>
    private Value[] WordsOf(List<Instruction> code, Instruction at, Value value, bool isSigned)
    {
        Value[] words;
        if (Aggregates.IsWideInteger(value.Type))
        {
            words = [.. LeavesOf(value)];
        }
        else if (value.Type.IntegerBits > 64)
        {
            var high = Append(code, at, new Instruction
            {
                Type = value.Type,
                Op = isSigned ? Opcode.AShr : Opcode.LShr,
                Operands = [value, new ConstantInt { Type = value.Type, Value = 64 }],
            });
            words = [Resize(code, at, value, s_word, isSigned: false), Resize(code, at, high, s_word, isSigned: false)];
        }
        else
        {
            words = [value];
        }

        words[^1] = Resize(code, at, words[^1], s_word, isSigned);
        return words;
    }

    /// <summary>The leaves of a wide integer of its words: the last has no more bits than the integer leaves for it.</summary>
    private static Value[] LeavesOfWords(List<Instruction> code, Instruction at, Value[] words, IRType type)
    {
        words[^1] = Resize(code, at, words[^1], IntegerOf(type.IntegerBits - (64 * (words.Length - 1))), isSigned: false);
        return words;
    }

    /// <summary>An integer of 128 bits at most as another such.</summary>
    private static Value Resize(List<Instruction> code, Instruction at, Value value, IntType type, bool isSigned)
    {
        int bits = value.Type.IntegerBits;
        return value switch
        {
            _ when bits == type.Bits => value,
            ConstantInt constant when type.Bits < bits => new ConstantInt { Type = type, Value = constant.Value & (UInt128.MaxValue >> (128 - type.Bits)) },
            ConstantInt constant when !isSigned => new ConstantInt { Type = type, Value = constant.Value },
            _ => Append(code, at, new Instruction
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
    private static Value Do(List<Instruction> code, Instruction at, Opcode operation, Value first, Value second)
    {
        if (first is ConstantInt { ZExtValue: var a } && second is ConstantInt { ZExtValue: var b })
        {
            return Word(operation switch
            {
                Opcode.Add => a + b,
                Opcode.Sub => a - b,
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
            Opcode.And or Opcode.Shl or Opcode.LShr or Opcode.AShr when isFirstZero => first,
            Opcode.And when isSecondZero => second,
            _ when isSecondZero => first,
            _ => Append(code, at, new Instruction { Type = s_word, Op = operation, Operands = [first, second] }),
        };
    }

    private Value Compare(List<Instruction> code, Instruction at, IntPredicate predicate, Value first, Value second) =>
        Append(code, at, new ICmpInst { Type = _int1, Op = Opcode.ICmp, Predicate = predicate, Operands = [first, second] });

    // ---- What is computed of them ----

    /// <summary>
    /// The leaves of what an instruction computes that takes or gives an integer in words. Its operands are not looked up:
    /// they are what stands for them, but for those that are split.
    /// </summary>
    private Value[] ComputeWide(Instruction instruction, Value[] operands, List<Instruction> code)
    {
        _hasWideIntegers = true;
        var type = instruction.Type;
        switch (instruction)
        {
            case { Op: Opcode.And or Opcode.Or or Opcode.Xor }:
                return [.. LeavesOf(operands[0]).Zip(LeavesOf(operands[1]), Each)];

            case { Op: Opcode.Select }:
                return [.. LeavesOf(operands[1]).Zip(LeavesOf(operands[2]), (whenTrue, whenFalse) =>
                    Append(code, instruction, new Instruction { Type = whenTrue.Type, Op = Opcode.Select, Operands = [operands[0], whenTrue, whenFalse] }))];

            case { Op: Opcode.Freeze }:
                return [.. LeavesOf(operands[0]).Select(leaf =>
                    Append(code, instruction, new Instruction { Type = leaf.Type, Op = Opcode.Freeze, Operands = [leaf] }))];

            case { Op: Opcode.Add or Opcode.Sub }:
                return LeavesOfWords(code, instruction, ComputeSum(instruction, operands, code), type);

            case { Op: Opcode.Shl or Opcode.LShr or Opcode.AShr }:
                return ComputeShift(instruction, operands, code);

            case ICmpInst compare:
                return [ComputeComparison(compare, operands, code)];

            case { Op: Opcode.Trunc } when Aggregates.IsWideInteger(type):
                return LeavesOfWords(code, instruction, LeavesOf(operands[0])[.._aggregates.CountOf(type)], type);

            case { Op: Opcode.Trunc }:
            {
                var words = LeavesOf(operands[0]);
                return [type.IntegerBits <= 64
                    ? Resize(code, instruction, words[0], (IntType)type, isSigned: false)
                    : OfTwo(code, instruction, words[0], words[1], (IntType)type)];
            }

            case { Op: Opcode.ZExt or Opcode.SExt }:
            {
                bool isSigned = instruction.Op == Opcode.SExt;
                var words = WordsOf(code, instruction, operands[0], isSigned);
                var above = isSigned ? Do(code, instruction, Opcode.AShr, words[^1], Word(63)) : Word(0);
                return LeavesOfWords(code, instruction, [.. words, .. Enumerable.Repeat(above, _aggregates.CountOf(type) - words.Length)], type);
            }

            default:
                var wide = Aggregates.IsWideInteger(type) ? type : operands.First(static operand => Aggregates.IsWideInteger(operand.Type)).Type;
                _module.Report(_function, $"{NameOf(instruction)} of {wide} is not supported", instruction.Line);
                return _aggregates.LeavesOf(new ConstantUndef { Type = type });
        }

        Value Each(Value first, Value second) => first.Type.IntegerBits == 64
            ? Do(code, instruction, instruction.Op, first, second)
            : Append(code, instruction, new Instruction { Type = first.Type, Op = instruction.Op, Operands = [first, second] });
    }

    /// <summary>An integer of more than 64 bits and at most 128 of two words.</summary>
    private static Value OfTwo(List<Instruction> code, Instruction at, Value low, Value high, IntType type)
    {
        low = Resize(code, at, low, type, isSigned: false);
        high = Resize(code, at, high, type, isSigned: false);
        var moved = Append(code, at, new Instruction { Type = type, Op = Opcode.Shl, Operands = [high, new ConstantInt { Type = type, Value = 64 }] });
        return Append(code, at, new Instruction { Type = type, Op = Opcode.Or, Operands = [low, moved] });
    }

    /// <summary>The words of a sum or a difference, with what each carries to the next.</summary>
    private Value[] ComputeSum(Instruction instruction, Value[] operands, List<Instruction> code)
    {
        Value[] first = WordsOf(code, instruction, operands[0], isSigned: false), second = WordsOf(code, instruction, operands[1], isSigned: false);
        var made = new Value[first.Length];
        Value carry = Word(0);
        for (int i = 0; i < made.Length; i++)
        {
            var (sum, one) = Carried(first[i], second[i]);
            (made[i], var other) = Carried(sum, carry);
            carry = Do(code, instruction, Opcode.Or, one, other);
        }

        return made;

        // (a sum is less than what it is of where it has passed the end; a difference has where it is of less)
        (Value Made, Value Carry) Carried(Value a, Value b)
        {
            var result = Do(code, instruction, instruction.Op, a, b);
            if (b is ConstantInt { ZExtValue: 0 })
            {
                return (result, Word(0));
            }

            var passes = Compare(code, instruction, IntPredicate.Ult, instruction.Op == Opcode.Add ? result : a, b);
            return (result, Resize(code, instruction, passes, s_word, isSigned: false));
        }
    }

    /// <summary>
    /// The leaves of a shift: whole words first, by as many as the number of bits says at once where that is known, and
    /// otherwise by 1, 2, 4 and so on where it has that bit; and then the bits that are left, from each word and the next.
    /// </summary>
    private Value[] ComputeShift(Instruction instruction, Value[] operands, List<Instruction> code)
    {
        bool isLeft = instruction.Op == Opcode.Shl, isSigned = instruction.Op == Opcode.AShr;
        var words = WordsOf(code, instruction, operands[0], isSigned);
        var count = WordsOf(code, instruction, operands[1], isSigned: false)[0];
        var beyond = isSigned ? Do(code, instruction, Opcode.AShr, words[^1], Word(63)) : Word(0);
        Value At(int i) => i < 0 ? Word(0) : i < words.Length ? words[i] : beyond;

        if (count is ConstantInt { ZExtValue: var known })
        {
            if (known >= (ulong)instruction.Type.IntegerBits)
            {
                return _aggregates.LeavesOf(new ConstantUndef { Type = instruction.Type, IsPoison = true });
            }

            words = Moved((int)(known / 64));
            count = Word(known % 64);
        }
        else
        {
            for (int by = 1; by < words.Length; by *= 2)
            {
                var isBy = Compare(code, instruction, IntPredicate.Ne, Do(code, instruction, Opcode.And, count, Word(64 * (ulong)by)), Word(0));
                words = [.. Moved(by).Zip(words, (moved, word) => moved == word
                    ? word
                    : Append(code, instruction, new Instruction { Type = s_word, Op = Opcode.Select, Operands = [isBy, moved, word] }))];
            }

            count = Do(code, instruction, Opcode.And, count, Word(63));
        }

        if (count is ConstantInt { ZExtValue: 0 })
        {
            return LeavesOfWords(code, instruction, words, instruction.Type);
        }

        // (what comes from the next word is moved by the others of its 64 bits: by one and then by the rest of them where
        // the number is not known, since by 64 at once is by nothing)
        var (here, there) = isLeft ? (Opcode.Shl, Opcode.LShr) : (Opcode.LShr, Opcode.Shl);
        var one = Word(count is ConstantInt ? 0ul : 1);
        var others = count is ConstantInt bits ? Word(64 - bits.ZExtValue) : Do(code, instruction, Opcode.Xor, count, Word(63));
        var made = new Value[words.Length];
        for (int i = 0; i < made.Length; i++)
        {
            var next = Do(code, instruction, there, Do(code, instruction, there, At(isLeft ? i - 1 : i + 1), one), others);
            made[i] = Do(code, instruction, Opcode.Or, Do(code, instruction, here, words[i], count), next);
        }

        return LeavesOfWords(code, instruction, made, instruction.Type);

        Value[] Moved(int by) => [.. Enumerable.Range(0, words.Length).Select(i => At(isLeft ? i - by : i + by))];
    }

    /// <summary>
    /// A comparison: of all words for being the same, and for which is less from the lowest word up, where each that
    /// is not the same decides anew.
    /// </summary>
    private Value ComputeComparison(ICmpInst compare, Value[] operands, List<Instruction> code)
    {
        bool isSigned = compare.Predicate is IntPredicate.Slt or IntPredicate.Sle or IntPredicate.Sgt or IntPredicate.Sge;
        Value[] first = WordsOf(code, compare, operands[0], isSigned), second = WordsOf(code, compare, operands[1], isSigned);
        if (compare.Predicate is IntPredicate.Eq or IntPredicate.Ne)
        {
            Value differs = Word(0);
            for (int i = 0; i < first.Length; i++)
            {
                differs = Do(code, compare, Opcode.Or, differs, Do(code, compare, Opcode.Xor, first[i], second[i]));
            }

            return Compare(code, compare, compare.Predicate, differs, Word(0));
        }

        var (lowest, others, last) = compare.Predicate switch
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
        var result = Compare(code, compare, lowest, first[0], second[0]);
        for (int i = 1; i < first.Length; i++)
        {
            result = Append(code, compare, new Instruction
            {
                Type = _int1,
                Op = Opcode.Select,
                Operands =
                [
                    Compare(code, compare, IntPredicate.Eq, first[i], second[i]),
                    result,
                    Compare(code, compare, i == first.Length - 1 ? last : others, first[i], second[i]),
                ],
            });
        }

        return result;
    }

    // ---- The same bits as another type ----

    /// <summary>True for an integer in words, and for a vector of integers of which no vector of the runtime has as many bits as one.</summary>
    private bool IsCastInPieces(IRType type) =>
        IsWide(type) || type is VectorType { Element: IntType { Bits: not 128 } element } && CilTypes.LaneOf(element) is null;

    /// <summary>
    /// A bitcast from or to a type that is cast in pieces (<see cref="IsCastInPieces"/>): the bits of the one as integers of
    /// 64 or fewer, those as integers of the widths that the other is made of, and it of them.
    /// </summary>
    private Value[] ComputeBitCastInPieces(Instruction cast, List<Instruction> code)
    {
        _hasWideIntegers = true;
        var source = cast.Operands[0];
        var (from, to) = (WidthsOf(source.Type), WidthsOf(cast.Type));
        if (from.Length == 0 || to.Length == 0 || FunctionCompiler.IsMask(cast.Type))
        {
            _module.Report(_function, $"a bitcast from {source.Type} to {cast.Type} is not supported", cast.Line);
            return _aggregates.LeavesOf(new ConstantUndef { Type = cast.Type });
        }

        var pieces = Repack(code, cast, PiecesOf(cast, source, code), to);
        if (IsWide(cast.Type))
        {
            return pieces;
        }

        var element = cast.Type is VectorType { Element: var each } ? each : cast.Type;
        int bits = FunctionCompiler.ElementBits(element);
        if (bits > 64)
        {
            var integer = IntegerOf(bits);
            return [.. pieces.Chunk(2).Select(two => Cast(code, cast, OfTwo(code, cast, two[0], two[1], integer), element))];
        }

        if (cast.Type is not VectorType vector)
        {
            return [Cast(code, cast, pieces[0], element)];
        }

        if (to[0] != bits)
        {
            // Words of several elements each: vectors of words, and those as vectors of the elements
            var stretches = Regroup(code, cast, pieces, 1, _aggregates.WidestVector / 64, Aggregates.VectorOf(s_word, pieces.Length));
            return [.. stretches.Select(stretch => Cast(code, cast, stretch, Aggregates.VectorOf(vector.Element, CountOf(stretch) * (64 / bits))))];
        }

        return LeavesOfStretches(code, cast, [.. pieces.Select(piece => Cast(code, cast, piece, vector.Element))], 1, vector);
    }

    private static Value Cast(List<Instruction> code, Instruction at, Value value, IRType type) =>
        value.Type.GetType() == type.GetType() && value.Type is not VectorType
            ? value
            : Append(code, at, new Instruction { Type = type, Op = Opcode.BitCast, Operands = [value] });

    /// <summary>
    /// The widths of the integers that the bits of a type are taken as in a bitcast: a word and the rest for each element
    /// of more than a word, words where it is of whole ones, and otherwise its elements. A number is as a vector of one.
    /// None for a type that is not taken so.
    /// </summary>
    private int[] WidthsOf(IRType type)
    {
        if (IsWide(type))
        {
            return [.. _aggregates.LeavesOf(type).Select(static leaf => leaf.Type.IntegerBits)];
        }

        var (element, count) = type is VectorType vector ? (vector.Element, vector.Count) : (type, 1);
        if (CilTypes.LaneOf(element) is null && _aggregates.MostElements(element) != 1)
        {
            return [];
        }

        int bits = FunctionCompiler.ElementBits(element);
        return bits > 64 ? [.. Enumerable.Range(0, count).SelectMany(_ => (int[])[64, bits - 64])]
            : IsInWords(element, count) ? [.. Enumerable.Repeat(64, bits * count / 64)]
            : [.. Enumerable.Repeat(bits, count)];
    }

    /// <summary>Whether vectors of the runtime have such elements, and so many of them are whole words.</summary>
    private static bool IsInWords(IRType element, int count) =>
        CilTypes.LaneOf(element) is not null && (long)FunctionCompiler.ElementBits(element) * count % 64 == 0;

    /// <summary>The bits of what is cast as integers of 64 bits at most, the lowest first.</summary>
    private Value[] PiecesOf(Instruction cast, Value source, List<Instruction> code)
    {
        if (IsWide(source.Type))
        {
            return LeavesOf(source);
        }

        var (element, count) = source.Type is VectorType vector ? (vector.Element, vector.Count) : (source.Type, 1);
        int bits = FunctionCompiler.ElementBits(element);
        if (FunctionCompiler.IsMask(source.Type))
        {
            // (in the stretches that the truth values are there in, but for a single one that is its bit)
            return [.. StretchesOf(code, cast, source, LengthOf(source)).Select(stretch => stretch.Type is VectorType { Count: var truths }
                ? Append(code, cast, new Instruction { Type = IntegerOf(truths), Op = Opcode.BitCast, Operands = [stretch] })
                : stretch)];
        }

        if (bits > 64)
        {
            var (integer, rest) = (IntegerOf(bits), IntegerOf(bits - 64));
            return [.. ValuesOf(source).SelectMany(each =>
            {
                var words = WordsOf(code, cast, Cast(code, cast, each, integer), isSigned: false);
                return (Value[])[words[0], Resize(code, cast, words[1], rest, isSigned: false)];
            })];
        }

        if (source.Type is not VectorType || !IsInWords(element, count))
        {
            Value[] each = source.Type is VectorType ? StretchesOf(code, cast, source, 1) : [Map(source)];
            return [.. each.Select(one => Cast(code, cast, one, IntegerOf(bits)))];
        }

        var words = Aggregates.VectorOf(s_word, bits * count / 64);
        var stretches = StretchesOf(code, cast, source, _aggregates.WidestVector / bits);
        return Regroup(
            code, cast, [.. stretches.Select(stretch => Append(code, cast, new Instruction
            {
                Type = Aggregates.VectorOf(s_word, CountOf(stretch) * bits / 64),
                Op = Opcode.BitCast,
                Operands = [stretch],
            }))],
            _aggregates.WidestVector / 64, 1, words);
    }

    /// <summary>The bits of integers, the lowest first, as integers of other widths. None has more than 64.</summary>
    private static Value[] Repack(List<Instruction> code, Instruction at, Value[] pieces, int[] widths)
    {
        var made = new Value[widths.Length];
        int next = 0, used = 0;
        for (int i = 0; i < made.Length; i++)
        {
            Value all = Word(0);
            for (int have = 0; have < widths[i];)
            {
                // (where a piece has more than is wanted, it is the last of this one, whose bits above are cut off)
                var piece = pieces[next];
                int bits = piece.Type.IntegerBits, taken = Math.Min(bits - used, widths[i] - have);
                var part = Do(code, at, Opcode.LShr, Resize(code, at, piece, s_word, isSigned: false), Word((ulong)used));
                all = Do(code, at, Opcode.Or, all, Do(code, at, Opcode.Shl, part, Word((ulong)have)));
                have += taken;
                used += taken;
                if (used == bits)
                {
                    (next, used) = (next + 1, 0);
                }
            }

            made[i] = Resize(code, at, all, IntegerOf(widths[i]), isSigned: false);
        }

        return made;
    }

    // ---- What is not used ----

    /// <summary>
    /// Drops what computes something that nothing uses of the instructions that were made here. LLVM leaves none, and the
    /// function compiler looks only whether something uses a value, not whether that is used.
    /// </summary>
    private void DropUnused()
    {
        var used = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        var open = new Stack<Instruction>();
        foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (!_code.TryGetValue(instruction, out var code))
            {
                Use(instruction);
                continue;
            }

            foreach (var made in code.Where(static made => !IsForItsValue(made)))
            {
                Use(made);
            }
        }

        while (open.TryPop(out var user))
        {
            Array.ForEach(user.Operands, Use);
            Use((user as CallInst)?.Callee);
        }

        foreach (var code in _code.Values)
        {
            code.RemoveAll(made => IsForItsValue(made) && !used.Contains(made));
        }

        void Use(Value? value)
        {
            if (value is Instruction instruction && used.Add(instruction))
            {
                open.Push(instruction);
            }
        }
    }

    /// <summary>True for an instruction that does nothing but compute its value.</summary>
    private static bool IsForItsValue(Instruction instruction) => instruction switch
    {
        LoadInst load => !load.IsVolatile && load.Ordering == AtomicOrdering.NotAtomic,
        _ => instruction.Op is (>= Opcode.Add and <= Opcode.FNeg) or (>= Opcode.Trunc and <= Opcode.FCmp) or Opcode.GetElementPtr or Opcode.Phi
            or Opcode.Select or (>= Opcode.ExtractValue and <= Opcode.Freeze),
    };
}
