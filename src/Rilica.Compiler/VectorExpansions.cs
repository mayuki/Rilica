using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Intrinsics on vectors that are put together from other operations on vectors, before a function is compiled. It is done before
/// the function is lowered: the elements of the two operations may differ in how many a vector has of them.
/// </summary>
internal sealed class VectorExpansions : FunctionRewriting
{
    private VectorExpansions(Function function) : base(function)
    {
    }

    public static void Run(Function function)
    {
        var expansions = new VectorExpansions(function);
        expansions.ReplaceEach((instruction, code) => instruction is CallInst { Type: VectorType type, IntrinsicName: { } name }
            ? expansions.Expand(code, FunctionCompiler.BaseName(name), type, instruction.Operands)
            : null);
    }

    private Value? Expand(List<Instruction> code, string intrinsic, VectorType type, Value[] operands)
    {
        return intrinsic switch
        {
            "lrint" or "llrint" => Rounded("roundeven"),
            "lround" or "llround" => Rounded("round"),
            "scmp" => Ordered(IntPredicate.Slt, IntPredicate.Sgt),
            "ucmp" => Ordered(IntPredicate.Ult, IntPredicate.Ugt),
            "is.fpclass" when operands[0].Type is VectorType { Element: FloatType } => IsOfKinds(code, type, Now(operands[0]), (int)((ConstantInt)operands[1]).Value),
            _ => null,
        };

        // C says nothing of a number that no such integer is near: AArch64's instructions give the furthest one
        CallInst Rounded(string rounding) => Call(code, "fptosi.sat", type, Call(code, rounding, (VectorType)operands[0].Type, operands[0]));

        // A truth that holds is -1 as a number with a sign
        Instruction Ordered(IntPredicate less, IntPredicate greater) =>
            Append(code, new Instruction { Type = type, Op = Opcode.Sub, Operands = [Number(less), Number(greater)] });

        Instruction Number(IntPredicate predicate)
        {
            var truths = Append(code, new ICmpInst
            {
                Type = Aggregates.VectorOf(FunctionLowering.IntegerOf(1), type.Count),
                Op = Opcode.ICmp,
                Predicate = predicate,
                Operands = Array.ConvertAll(operands, Now),
            });
            return Append(code, new Instruction { Type = type, Op = Opcode.SExt, Operands = [truths] });
        }
    }

    /// <summary>
    /// Whether each number is of one of the kinds that a mask names (<c>Ops.IsClassF32</c> has the bits). The kinds are stretches
    /// of the numbers' bits as integers, in the order zero, subnormal, normal, infinite, signaling and quiet "not a number": first of
    /// the numbers without a sign and then of those with one. What follows each other of what the mask names is one comparison,
    /// also from the last stretch on to the first.
    /// </summary>
    private static Value IsOfKinds(List<Instruction> code, VectorType truth, Value numbers, int mask)
    {
        var element = (FloatType)((VectorType)numbers.Type).Element;
        UInt128 sign = UInt128.One << (element.Bits - 1), all = sign | (sign - 1);
        UInt128 least = UInt128.One << element.Bits switch { 16 => 10, 32 => 23, 64 => 52, _ => 112 }, infinity = sign - least;
        UInt128[] starts = [0, 1, least, infinity, infinity + 1, infinity + (least >> 1)];
        int[] positive = [64, 128, 256, 512, 1, 2], negative = [32, 16, 8, 4, 1, 2];

        // Kinds that are asked for with both signs are looked for without one. (No bits are from the sign's on then: what is
        // said of them does not matter, and they are as the last stretch.)
        bool[] named = Array.ConvertAll(positive, kind => (mask & kind) != 0), others = Array.ConvertAll(negative, kind => (mask & kind) != 0);
        bool isOfBoth = named.AsSpan().SequenceEqual(others);
        if (!isOfBoth)
        {
            named = [.. named, .. others];
            starts = [.. starts, .. starts.Select(start => start + sign)];
        }

        int first = Array.FindIndex(named, static isNamed => !isNamed);
        if (first < 0 || Array.TrueForAll(named, static isNamed => !isNamed))
        {
            return first < 0 ? Number(truth, 1) : new ConstantZero { Type = truth };
        }

        var type = Aggregates.VectorOf(FunctionLowering.IntegerOf(element.Bits), truth.Count);
        Value bits = Append(code, new Instruction { Type = type, Op = Opcode.BitCast, Operands = [numbers] });
        if (isOfBoth)
        {
            bits = Computed(Opcode.And, bits, sign - 1);
        }

        Value? isOne = null;
        for (int i = 1; i < named.Length; i++)
        {
            int from = (first + i) % named.Length;
            if (!named[from])
            {
                continue;
            }

            while (named[(first + i) % named.Length])
            {
                i++;
            }

            var start = starts[from];
            var length = (starts[(first + i) % named.Length] - start) & all;
            var isThere = Append(code, new ICmpInst
            {
                Type = truth,
                Op = Opcode.ICmp,
                Predicate = length == 1 ? IntPredicate.Eq : IntPredicate.Ult,
                Operands = length == 1 ? [bits, All(start)] : [start == 0 ? bits : Computed(Opcode.Sub, bits, start), All(length)],
            });
            isOne = isOne is null ? isThere : Append(code, new Instruction { Type = truth, Op = Opcode.Or, Operands = [isOne, isThere] });
        }

        return isOne!;

        Instruction Computed(Opcode op, Value value, UInt128 number) =>
            Append(code, new Instruction { Type = type, Op = op, Operands = [value, All(number)] });

        ConstantAggregate All(UInt128 number) => new()
        {
            Type = type,
            Elements = [.. Enumerable.Repeat(new ConstantInt { Type = type.Element, Value = number }, type.Count)],
        };
    }
}
