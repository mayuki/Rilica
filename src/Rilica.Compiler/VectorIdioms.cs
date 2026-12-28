using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds in the vectors of a function what a processor has an instruction for and the IR has none, before a function is
/// compiled: a product of 16 bits as one of 32, the higher half of one, and elements cut in half that stop at the
/// furthest number there is. LLVM's back ends find these as well, each for its target; the JIT compiles what it is given.
/// </summary>
/// <remarks>
/// What is found becomes a call of an intrinsic that only the function compiler knows (<see cref="IsIdiom"/>), by the name
/// that AArch64 has for it. The elements are integers and the vectors of any number of bits that there is a type for.
/// </remarks>
internal sealed class VectorIdioms : FunctionRewriting
{
    internal const string Prefix = "rilica.vector.";

    /// <summary>The higher halves of the products of 16 bits, with a sign and without one.</summary>
    internal const string SignedHigh = Prefix + "smulh", UnsignedHigh = Prefix + "umulh";

    /// <summary>The products of elements of 16 or 32 bits, twice as wide.</summary>
    internal const string SignedProduct = Prefix + "smull", UnsignedProduct = Prefix + "umull";

    /// <summary>
    /// Those of the upper halves of 128 bits. Of numbers with a sign the lower halves have a method of their own where both
    /// are wanted, which computes for both what they share.
    /// </summary>
    internal const string SignedUpperProduct = Prefix + "smull2", UnsignedUpperProduct = Prefix + "umull2", SignedLowerProduct = Prefix + "smull.both";

    /// <summary>The sums of two such products of 16 bits with a sign (of the first two operands and of the last two), and those of the upper halves.</summary>
    internal const string SumOfProducts = Prefix + "smlal", UpperSumOfProducts = Prefix + "smlal2";

    /// <summary>Half the sums of numbers without a sign, and those of sums that are one more.</summary>
    internal const string Average = Prefix + "uhadd", RoundedAverage = Prefix + "urhadd";

    /// <summary>
    /// Elements of half the bits, the nearest number there is: with a sign, of such with a sign to one without, and without
    /// one. With two operands the elements of the second come after those of the first.
    /// </summary>
    internal const string SignedNarrow = Prefix + "sqxtn", UnsignedOfSigned = Prefix + "sqxtun", UnsignedNarrow = Prefix + "uqxtn";

    /// <summary>
    /// The higher halves of twice the products of 16 bits, and the same rounded. <see cref="RoundedHighOfOthers"/> is of
    /// numbers that are not both the least there is.
    /// </summary>
    internal const string DoubledHigh = Prefix + "sqdmulh", RoundedHigh = Prefix + "sqrdmulh", RoundedHighOfOthers = Prefix + "pmulhrsw";

    /// <summary>
    /// The elements of the upper half of 128 bits, twice as wide. <see cref="ShuffleCombining"/> finds these, when it is
    /// known which shuffles are left.
    /// </summary>
    internal const string SignedUpper = Prefix + "sxtl2", UnsignedUpper = Prefix + "uxtl2";

    /// <summary>
    /// Points of three or four elements in memory, from and to a vector for each element of a point (<c>Ops.VectorLoadPoints</c>):
    /// what is loaded is a structure of the vectors, and an address and the bytes of an element are the operands; what is stored
    /// are the vectors, which come before those two. And one such point, from the place of the vectors that is the last operand.
    /// All vectors are of bytes. (These read and write memory, so they are no idioms of a value.)
    /// </summary>
    internal const string LoadPoints = "rilica.points.load", StorePoints = "rilica.points.store", StorePoint = "rilica.points.store.one";

    /// <summary>
    /// The steps that take points of three or four elements apart and put them together (<see cref="ElementGroups"/>): the
    /// elements of a vector in other places where a processor has no <c>uzp1</c>; then elements of two vectors, by pairs
    /// and by halves of what they are then; and those of three.
    /// </summary>
    internal const string Arranged = Prefix + "arranged", PairsLow = Prefix + "pairs.low", PairsHigh = Prefix + "pairs.high",
        HalvesLow = Prefix + "halves.low", HalvesHigh = Prefix + "halves.high", OneOfThree = Prefix + "one.of.three", JoinOfThree = Prefix + "join.of.three";

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);

    /// <summary>The vectors whose upper halves are multiplied with a sign.</summary>
    private readonly HashSet<(Value, Value)> _upperProducts = [];

    private VectorIdioms(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
            }

            if (instruction is { Op: Opcode.Mul, Type: VectorType { Count: 4, Element: IntType { Bits: 32 } }, Operands: [Instruction left, Instruction right] } &&
                HalfOf(left.Operands[0]) is (var one, true) && HalfOf(right.Operands[0]) is (var other, true))
            {
                _upperProducts.Add((one, other));
            }
        }
    }

    public static bool IsIdiom(string intrinsic) => intrinsic.StartsWith(Prefix, StringComparison.Ordinal);

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(IsStart)))
        {
            var idioms = new VectorIdioms(function);
            idioms.ReplaceEach(idioms.Replace);
        }

        static bool IsStart(Instruction instruction) =>
            instruction.Type is VectorType &&
            (instruction.Op is Opcode.Mul or Opcode.Trunc || (instruction is CallInst { IntrinsicName: { } name } && IsIdiom(FunctionCompiler.BaseName(name))));
    }

    private Value? Replace(Instruction instruction, List<Instruction> code) => instruction switch
    {
        { Type: not VectorType { Element: IntType { Bits: 8 or 16 or 32 or 64 } } } => null,
        { Op: Opcode.Mul } => Product(code, instruction),
        { Op: Opcode.Add or Opcode.Sub, Type: VectorType { Count: 4, Element: IntType { Bits: 32 } } } => SumOf(code, instruction),
        { Op: Opcode.Trunc } => HighHalf(code, instruction) ?? AverageOf(code, instruction) ?? Narrowed(code, instruction),
        { Op: Opcode.AShr, Operands: [CallInst { Operands: [var left, var right] } call, var by] } when IsCallOf(call, DoubledHigh) =>
            FunctionCompiler.SplatConstant(by) is 1 && (IsAboveLeast(left) || IsAboveLeast(right)) ? Call(code, SignedHigh, (VectorType)call.Type, left, right) : null,
        CallInst { Operands: [var left, var right] } call when IsCallOf(call, DoubledHigh) => ByConstant(code, left, right) ?? ByConstant(code, right, left),
        CallInst { Operands: [var left, var right] } call when IsCallOf(call, RoundedHigh) =>
            IsAboveLeast(left) || IsAboveLeast(right) ? Call(code, RoundedHighOfOthers, (VectorType)call.Type, left, right) : null,
        ShuffleVectorInst shuffle => BothNarrowed(code, shuffle),
        _ => null,
    };

    // ---- Products ----

    /// <summary>A product of numbers that have no more than half of the bits, of those halves.</summary>
    private Value? Product(List<Instruction> code, Instruction product)
    {
        var type = (VectorType)product.Type;
        int bits = FunctionCompiler.ElementBits(type.Element) / 2;
        if (bits is not (16 or 32) || Array.TrueForAll(product.Operands, static operand => operand is Constant))
        {
            return null;
        }

        // Without a sign it is less to do for 16 bits than the product of 32 only where the vector has 128
        foreach (bool isSigned in (ReadOnlySpan<bool>)[true, false])
        {
            if (Array.TrueForAll(product.Operands, operand => IsWithin(operand, bits, isSigned)) && (isSigned || bits == 32 || type.Size <= 16))
            {
                var halves = Halves(code, product, bits, isSigned);
                if (ShuffleCombining.SizeOf(type) == 16 && UpperHalves(halves) is { } vectors)
                {
                    return Call(code, isSigned ? SignedUpperProduct : UnsignedUpperProduct, type, vectors);
                }

                return isSigned && HalfOf(halves[0]) is (var left, false) && HalfOf(halves[1]) is (var right, false) && _upperProducts.Contains((left, right))
                    ? Call(code, SignedLowerProduct, type, left, right)
                    : Call(code, isSigned ? SignedProduct : UnsignedProduct, type, halves);
            }
        }

        return null;
    }

    /// <summary>
    /// Two products of 16 bits that are added, or one taken from the other where that is one with constants whose signs can be
    /// changed. A third number between them (what is added for rounding) is added afterwards.
    /// </summary>
    private Value? SumOf(List<Instruction> code, Instruction sum)
    {
        Value left = sum.Operands[0], right = sum.Operands[1];
        if (ProductOf(left) is null && sum.Op == Opcode.Add)
        {
            (left, right) = (right, left);
        }

        if (ProductOf(right) is not { } second)
        {
            if (sum.Op == Opcode.Sub || ProductOf(left) is not { } found)
            {
                return null;
            }

            (second, left) = (found, right);
        }

        if (sum.Op == Opcode.Sub)
        {
            if (NumbersOf(second[1]) is not { } numbers || Array.Exists(numbers, static number => (ushort)number == 0x8000))
            {
                return null;
            }

            var type = (VectorType)second[1].Type;
            second =
            [
                second[0],
                new ConstantAggregate
                {
                    Type = type,
                    Elements = Array.ConvertAll(numbers, number => (Constant)new ConstantInt { Type = type.Element, Value = (ushort)-(short)number }),
                },
            ];
        }

        if (ProductOf(left) is { } first)
        {
            return Sum(first);
        }

        if (left is Instruction { Op: Opcode.Add } inner && _uses.GetValueOrDefault(inner) == 1)
        {
            foreach (int i in (ReadOnlySpan<int>)[0, 1])
            {
                if (ProductOf(inner.Operands[i]) is { } within)
                {
                    return Append(code, new Instruction { Type = sum.Type, Op = Opcode.Add, Operands = [Sum(within), Now(inner.Operands[1 - i])] });
                }
            }
        }

        return null;

        CallInst Sum(Value[] first)
        {
            Value[] all = [.. first, .. second];
            return UpperHalves(all) is { } vectors
                ? Call(code, UpperSumOfProducts, (VectorType)sum.Type, vectors)
                : Call(code, SumOfProducts, (VectorType)sum.Type, all);
        }

        // The halves that are multiplied, a constant the second, if nothing else takes the product
        Value[]? ProductOf(Value value)
        {
            if (value is not Instruction { Op: Opcode.Mul } product || _uses.GetValueOrDefault(product) != 1 ||
                !Array.TrueForAll(product.Operands, static operand => IsWithin(operand, 16, true)) || Array.TrueForAll(product.Operands, static operand => operand is Constant))
            {
                return null;
            }

            var halves = Halves(code, product, 16, true);
            return halves[0] is Constant ? [halves[1], halves[0]] : halves;
        }
    }

    /// <summary>
    /// The vectors of 128 bits whose upper halves some values are, constants aside: those become the upper half of one (and its
    /// lower half as well).
    /// </summary>
    private Value[]? UpperHalves(Value[] halves)
    {
        if (!Array.TrueForAll(halves, half => half is Constant || HalfOf(half) is (_, true)) || Array.TrueForAll(halves, static half => half is Constant))
        {
            return null;
        }

        return Array.ConvertAll(halves, half =>
        {
            if (HalfOf(half) is (var vector, _))
            {
                return vector;
            }

            var type = Aggregates.VectorOf(((VectorType)half.Type).Element, 2 * ((VectorType)half.Type).Count);
            var numbers = NumbersOf(half)!;
            return new ConstantAggregate
            {
                Type = type,
                Elements = [.. numbers.Concat(numbers).Select(number => new ConstantInt { Type = type.Element, Value = number })],
            };
        });
    }

    /// <summary>The vector of 128 bits that a value is a half of, and whether that is the upper one.</summary>
    private static (Value Vector, bool IsUpper)? HalfOf(Value value)
    {
        if (value is not ShuffleVectorInst { Operands: [var vector, _], Mask: var mask } || ShuffleCombining.SizeOf(vector.Type) != 16 || 2 * mask.Length != ((VectorType)vector.Type).Count)
        {
            return null;
        }

        int start = mask[0] == mask.Length ? mask.Length : 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != start + i)
            {
                return null;
            }
        }

        return (vector, start != 0);
    }

    /// <summary>Half a sum of numbers that were widened for it, cut to what they were: with one added, or without.</summary>
    private CallInst? AverageOf(List<Instruction> code, Instruction cut)
    {
        int bits = FunctionCompiler.ElementBits(((VectorType)cut.Type).Element);
        if (bits is not (8 or 16) || cut.Operands[0] is not Instruction { Op: Opcode.LShr, Operands: [Instruction { Op: Opcode.Add } sum, var by] } ||
            FunctionCompiler.SplatConstant(by) is not 1)
        {
            return null;
        }

        var parts = new List<Value>();
        Add(sum, 0);
        bool isRounded = parts.RemoveAll(static part => FunctionCompiler.SplatConstant(part) is 1) == 1;
        return parts is [Instruction { Op: Opcode.ZExt, Operands: [var left] }, Instruction { Op: Opcode.ZExt, Operands: [var right] }] &&
            HasType(left) && HasType(right)
            ? Call(code, isRounded ? RoundedAverage : Average, (VectorType)cut.Type, left, right)
            : null;

        bool HasType(Value value) => value.Type is VectorType { Element: IntType { Bits: var own } } && own == bits;

        void Add(Value value, int depth)
        {
            if (value is Instruction { Op: Opcode.Add, Operands: [var one, var other] } && depth < 2)
            {
                Add(one, depth + 1);
                Add(other, depth + 1);
            }
            else
            {
                parts.Add(value);
            }
        }
    }

    /// <summary>The higher half of a product of 16 bits, or some of its bits.</summary>
    private Value? HighHalf(List<Instruction> code, Instruction cut)
    {
        if (cut.Type is not VectorType { Element: IntType { Bits: 16 } } type ||
            cut.Operands[0] is not Instruction { Op: Opcode.LShr or Opcode.AShr, Operands: [Instruction { Op: Opcode.Mul } product, var by] } shift ||
            FunctionCompiler.ElementBits(((VectorType)product.Type).Element) != 32 || FunctionCompiler.SplatConstant(by) is not (>= 16 and < 32 and var places) ||
            Array.TrueForAll(product.Operands, static operand => operand is Constant))
        {
            return null;
        }

        foreach (bool isSigned in (ReadOnlySpan<bool>)[true, false])
        {
            if (!Array.TrueForAll(product.Operands, operand => IsWithin(operand, 16, isSigned)))
            {
                continue;
            }

            // (what is shifted in from above is the sign of 32 bits, which is that of the higher half)
            var high = Call(code, isSigned ? SignedHigh : UnsignedHigh, type, Halves(code, product, 16, isSigned));
            return places == 16
                ? high
                : Append(code, new Instruction { Type = type, Op = shift.Op, Operands = [high, Number(type, places - 16)] });
        }

        return null;
    }

    /// <summary>
    /// The higher half of twice a product with one constant: that of the product with twice the constant, where that is a
    /// number of 16 bits. Else twice the constant is 65536 more or less than one that is, which is the other number once.
    /// </summary>
    private Value? ByConstant(List<Instruction> code, Value value, Value constant)
    {
        if (value is Constant || !IsAboveLeast(constant) || FunctionCompiler.SplatConstant(constant) is not { } number)
        {
            return null;
        }

        var type = (VectorType)value.Type;
        int twice = 2 * (short)number;
        var high = Call(code, SignedHigh, type, value, Number(type, (ushort)twice));
        return twice == (short)twice
            ? high
            : Append(code, new Instruction { Type = type, Op = twice > 0 ? Opcode.Add : Opcode.Sub, Operands = [high, Now(value)] });
    }

    /// <summary>Whether a vector is a constant without the least number of 16 bits.</summary>
    private static bool IsAboveLeast(Value value) => NumbersOf(value) is { } numbers && Array.TrueForAll(numbers, static number => (ushort)number != 0x8000);

    // ---- Elements of half the bits ----

    private Value? Narrowed(List<Instruction> code, Instruction cut)
    {
        if (Limited(cut) is not (var name, var value))
        {
            return null;
        }

        // Those of 32 bits to 16, and those to 8: the first of them can only make a number nearer that is too far for both
        var type = (VectorType)cut.Type;
        if (FunctionCompiler.ElementBits(((VectorType)value.Type).Element) == 4 * FunctionCompiler.ElementBits(type.Element))
        {
            value = Call(code, name == UnsignedNarrow ? name : SignedNarrow, Aggregates.VectorOf(FunctionLowering.IntegerOf(16), type.Count), value);
        }

        return Call(code, name, type, value);
    }

    /// <summary>Two vectors of 128 bits cut in half and put after each other.</summary>
    private Value? BothNarrowed(List<Instruction> code, ShuffleVectorInst shuffle)
    {
        if (ShuffleCombining.SizeOf(shuffle.Type) != 16 || shuffle.Operands is not [Instruction { Op: Opcode.Trunc } first, Instruction { Op: Opcode.Trunc } second] ||
            shuffle.Mask.Where(static (place, i) => place >= 0 && place != i).Any() ||
            shuffle.Mask.Length != 2 * ((VectorType)first.Type).Count ||
            Limited(first) is not (var name, var one) || Limited(second) is not (var other, var two) || name != other || ShuffleCombining.SizeOf(one.Type) != 16 || ShuffleCombining.SizeOf(two.Type) != 16)
        {
            return null;
        }

        return Call(code, name, (VectorType)shuffle.Type, one, two);
    }

    /// <summary>What an instruction that cuts elements does where they are limited first to what the narrower ones can be.</summary>
    private static (string Name, Value Value)? Limited(Instruction cut)
    {
        int bits = FunctionCompiler.ElementBits(((VectorType)cut.Type).Element), from = FunctionCompiler.ElementBits(((VectorType)cut.Operands[0].Type).Element);
        if (bits < 8 || from is not (16 or 32))
        {
            return null;
        }

        ulong mask = (1UL << from) - 1, most = (1UL << bits) - 1, mostSigned = most >> 1, leastSigned = ~mostSigned & mask;
        return cut.Operands[0] switch
        {
            CallInst outer when Limit(outer, "smin") is (var inner, var high) && Limit(inner, "smax") is (var value, var low) => Of(low, high, value),
            CallInst outer when Limit(outer, "smax") is (var inner, var low) && Limit(inner, "smin") is (var value, var high) => Of(low, high, value),
            CallInst outer when Limit(outer, "umin") is (var inner, var high) && high == most =>
                Limit(inner, "smax") is (var value, 0) ? (UnsignedOfSigned, value) : (UnsignedNarrow, inner),
            _ => null,
        };

        (string, Value)? Of(ulong low, ulong high, Value value) =>
            low == 0 && high == most ? (UnsignedOfSigned, value) : low == leastSigned && high == mostSigned ? (SignedNarrow, value) : null;

        static (Value Value, ulong By)? Limit(Value value, string name) =>
            value is CallInst { IntrinsicName: { } intrinsic, Operands: [var of, var by] } && FunctionCompiler.BaseName(intrinsic) == name &&
            FunctionCompiler.SplatConstant(by) is { } limit
                ? (of, limit)
                : null;
    }

    // ---- What the elements can be ----

    /// <summary>Whether the elements are numbers of so many bits, with a sign or without one, that were widened or are constants.</summary>
    private static bool IsWithin(Value value, int bits, bool isSigned)
    {
        if (NumbersOf(value) is { } numbers)
        {
            int size = FunctionCompiler.ElementBits(((VectorType)value.Type).Element);
            return Array.TrueForAll(numbers, number =>
                isSigned ? (long)(number << (64 - size)) >> (64 - size) is var signed && signed == (signed << (64 - bits)) >> (64 - bits) : number >> bits == 0);
        }

        // (what is widened in steps comes from the first of them, and the elements of the next may be some of its)
        int from = int.MaxValue;
        var kind = value is Instruction { Op: (Opcode.SExt or Opcode.ZExt) and var op } ? op : default;
        while (value is Instruction { Operands: [{ Type: VectorType { Element: IntType { Bits: > 1 and var narrower } } } operand, ..] } step &&
            (step.Op == kind || step is ShuffleVectorInst { Operands: [_, ConstantUndef] }))
        {
            from = Math.Min(from, narrower);
            value = operand;
        }

        return kind == Opcode.SExt ? isSigned && from <= bits : kind == Opcode.ZExt && (from < bits || (from == bits && !isSigned));
    }

    /// <summary>The operands of a product as numbers of so many bits, which they are within.</summary>
    private Value[] Halves(List<Instruction> code, Instruction product, int bits, bool isSigned) => Array.ConvertAll(product.Operands, operand =>
    {
        var type = Aggregates.VectorOf(FunctionLowering.IntegerOf(bits), ((VectorType)product.Type).Count);
        if (NumbersOf(operand) is { } numbers)
        {
            return new ConstantAggregate
            {
                Type = type,
                Elements = Array.ConvertAll(numbers, number => (Constant)new ConstantInt { Type = type.Element, Value = number & ((1UL << bits) - 1) }),
            };
        }

        var widened = (Instruction)operand;
        var narrow = widened.Operands[0];
        return FunctionCompiler.ElementBits(((VectorType)narrow.Type).Element) == bits
            ? Now(narrow)
            : Append(code, new Instruction { Type = type, Op = widened.Op, Operands = [Now(narrow)] });
    });

    /// <summary>The elements of a constant vector of integers of up to 64 bits, or null for any other value.</summary>
    internal static ulong[]? NumbersOf(Value value)
    {
        if (value.Type is not VectorType { Element: IntType { Bits: var bits }, Count: var count } || bits is not (8 or 16 or 32 or 64))
        {
            return null;
        }

        switch (value)
        {
            case ConstantZero:
                return new ulong[count];

            // (what is not defined may be zero)
            case ConstantAggregate { Elements: var elements } when Array.TrueForAll(elements, static element => element is ConstantInt or ConstantUndef or ConstantZero):
                return Array.ConvertAll(elements, static element => (element as ConstantInt)?.ZExtValue ?? 0);

            case ConstantBytes { Data: var data }:
            {
                int size = bits / 8;
                var numbers = new ulong[count];
                for (int i = 0; i < data.Length; i++)
                {
                    numbers[i / size] |= (ulong)data[i] << (8 * (i % size));
                }

                return numbers;
            }

            default:
                return null;
        }
    }

    private static bool IsCallOf(CallInst call, string name) => call.IntrinsicName is { } intrinsic && FunctionCompiler.BaseName(intrinsic) == name;
}
