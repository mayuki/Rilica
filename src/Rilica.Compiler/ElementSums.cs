using System.Numerics;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds the loops that add up elements, before a function is lowered, and adds them up in the way that a processor has
/// instructions for: bytes, the differences between bytes, and products.
/// </summary>
/// <remarks>
/// <para>In the IR such a loop has a sum for each element of the vector that it reads: 16 bytes are widened to 16 numbers of 32
/// bits, which are four vectors, and added to four others. All of them are added up in the end, so that it is no matter which
/// of the sums an element is added to. With one vector of four sums, or of two of 64 bits, for each 16 bytes there is an
/// instruction that adds them (<c>psadbw</c>, <c>udot</c>, or <c>uadalp</c> of pairs), and one that multiplies numbers of 16
/// bits and adds two products (<c>pmaddwd</c>), or <c>smlal</c>. LLVM's back ends do so as well (<c>X86PartialReduction</c>).</para>
/// <para>What is looked at is what comes into an <c>llvm.vector.reduce.add</c>: additions and phis, which nothing else takes,
/// of numbers that a loop starts with and of addends. All of the addends have to be of the kinds above. This is done while the
/// vectors are whole.</para>
/// <para>For a processor with <c>udot</c> clang (22 or later) says in the loop itself that it is no matter, by
/// <c>llvm.vector.partial.reduce.add</c>. That is compiled in the same way, and whatever else it adds one part after the other.</para>
/// </remarks>
internal sealed partial class ElementSums : FunctionRewriting
{
    /// <summary>
    /// What sums there are of 128 bits, by the names that <see cref="FusedOperations.MethodOf"/> knows: of bytes, of how far bytes are
    /// from others, of the products of bytes, and of those of 16 bits with a sign. The sums have 32 bits.
    /// </summary>
    internal const string Bytes = VectorIdioms.Prefix + "sum.bytes", SignedBytes = VectorIdioms.Prefix + "sum.bytes.signed",
        Differences = VectorIdioms.Prefix + "sum.differences", ByteProducts = VectorIdioms.Prefix + "sum.products.bytes",
        SignedByteProducts = VectorIdioms.Prefix + "sum.products.bytes.signed", Products = VectorIdioms.Prefix + "sum.products";

    /// <summary>The ends of the names: of sums of 64 bits, and of those that are added to others, which are the first operand.</summary>
    internal const string To64 = ".64", Added = ".add";

    /// <summary>NEON's sums of two elements that follow each other: numbers of 16 bits with a sign, and sums of 32 that have none.</summary>
    private const string Shorts = FusedOperations.Neon + "saddlp", Halves = FusedOperations.Neon + "uaddlp";

    private const string Reduction = "vector.reduce.add";
    private const int VectorBits = 128;

    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>For an addition or a phi the vectors of fewer sums that are in its place, and what makes them where it was.</summary>
    private readonly Dictionary<Value, Value[]> _sums = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, List<Instruction>> _made = new(ReferenceEqualityComparer.Instance);

    /// <summary>What is known to be in the place of a sum of all elements.</summary>
    private readonly Dictionary<Value, Value> _results = new(ReferenceEqualityComparer.Instance);

    private ElementSums(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction { Type: VectorType, Op: Opcode.Add or Opcode.Phi })
                {
                    (_users.TryGetValue(operand, out var users) ? users : _users[operand] = []).Add(instruction);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static instruction => IsSumOfAll(instruction) || IsSumOfFour(instruction) || IsPartialSum(instruction))))
        {
            new ElementSums(function).Run();
        }
    }

    /// <summary>Whether an instruction adds up all elements of a vector, of which there are more than fit in 128 bits.</summary>
    private static bool IsSumOfAll(Instruction instruction) =>
        instruction is CallInst { Operands: [{ Type: VectorType { Element: IntType { Bits: (32 or 64) and var bits }, Count: var count } }], IntrinsicName: { } name } &&
        count >= 8 && BitOperations.IsPow2(count) && count * bits > VectorBits && FunctionCompiler.BaseName(name) == Reduction;

    /// <summary>
    /// Whether an instruction adds the elements of a vector to those of a shorter one, to whichever of them: what clang has a
    /// loop do itself where it knows that the processor has <c>udot</c>.
    /// </summary>
    private static bool IsPartialSum(Instruction instruction) =>
        instruction is CallInst { IntrinsicName: { } name } && FunctionCompiler.BaseName(name) == "vector.partial.reduce.add";

    private void Run()
    {
        foreach (var sum in Instructions.Where(IsPartialSum).Cast<CallInst>().ToArray())
        {
            var code = _made[sum] = [];
            _results[sum] = SumOf(sum.Operands[0], sum.Operands[1], code);
        }

        AddUpRows();
        foreach (var sum in Instructions.Where(IsSumOfAll).Cast<CallInst>().Where(sum => !_results.ContainsKey(sum)).ToArray())
        {
            Replace(sum);
        }

        if (_results.Count > 0)
        {
            ReplaceEach((instruction, code) =>
            {
                if (!_made.TryGetValue(instruction, out var made))
                {
                    return null;
                }

                code.AddRange(made);
                if (_results.TryGetValue(instruction, out var result))
                {
                    return result;
                }

                if (_sums.TryGetValue(instruction, out var sums))
                {
                    // (nothing takes it any more: any of the sums will do)
                    return sums[0];
                }

                Keep(instruction);
                return null;
            });
        }
    }

    // ---- What a sum is made of ----

    /// <summary>
    /// What is added to a sum: vectors as wide as those of the sum, whose elements are added up by an operation of 128 bits. It takes
    /// 16 of them at a time where they are bytes, and otherwise 8.
    /// </summary>
    private sealed record Addend(string Name, Value[] Of, bool IsSigned)
    {
        /// <summary>The operation takes how far the bytes of the two vectors are from each other as both factors.</summary>
        public bool IsOfSquares { get; init; }

        public int Step => VectorBits / FunctionCompiler.ElementBits(((VectorType)Of[0].Type).Element);
    }

    /// <summary>The additions and phis that a sum is made of, or null where not all that comes into them is known, or something else takes one.</summary>
    private List<Instruction>? NodesOf(CallInst sum, List<Addend> addends)
    {
        var nodes = new List<Instruction>();
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var open = new Stack<Value>([sum.Operands[0]]);
        while (open.TryPop(out var value))
        {
            if (!seen.Add(value))
            {
                continue;
            }

            if (value is Instruction { Op: Opcode.Add or Opcode.Phi } node && !_sums.ContainsKey(node))
            {
                nodes.Add(node);
                foreach (var operand in node.Operands)
                {
                    if (node is PhiInst && !IsNode(operand) && StartOf(operand) is null)
                    {
                        return null;
                    }

                    open.Push(operand);
                }
            }
            else if (AddendOf(value, null) is { } addend)
            {
                addends.Add(addend);
            }
            else if (StartOf(value) is null)
            {
                return null;
            }
        }

        return addends.Count > 0 && nodes.TrueForAll(node => _users[node].TrueForAll(user => user == sum || seen.Contains(user))) ? nodes : null;

        static bool IsNode(Value value) => value is Instruction { Op: Opcode.Add or Opcode.Phi };
    }

    /// <summary>What a sum starts with: numbers that are known, and one that is not in one of the elements. Null for anything else.</summary>
    private static (ulong[] Numbers, Value? Number, int At)? StartOf(Value value)
    {
        if ((value is ConstantUndef ? new ulong[((VectorType)value.Type).Count] : VectorIdioms.NumbersOf(value)) is { } numbers)
        {
            return (numbers, null, 0);
        }

        return value is Instruction { Op: Opcode.InsertElement, Operands: [Constant around, var number, ConstantInt { Value: var at }] } && StartOf(around) is (var others, null, _)
            ? (others, number, (int)at)
            : null;
    }

    /// <summary>
    /// What a vector of 32 or 64 bits adds to a sum, if there is an operation for it. Its operands are made where code is
    /// given to put that in; without, they only tell what it would be.
    /// </summary>
    private Addend? AddendOf(Value value, List<Instruction>? code)
    {
        if (value is not Instruction { Type: VectorType { Element: IntType { Bits: var bits } } } instruction)
        {
            return null;
        }

        switch (instruction)
        {
            case { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: VectorType { Element: IntType { Bits: 8 } } } bytes] }:
                return bits == 32 || instruction.Op == Opcode.ZExt
                    ? new(instruction.Op == Opcode.ZExt ? Bytes : SignedBytes, [bytes], instruction.Op == Opcode.SExt)
                    : null;

            // (x64 has no instruction for those without a sign, and widens them as fast)
            case { Op: Opcode.SExt, Operands: [{ Type: VectorType { Element: IntType { Bits: 16 } } } shorts] } when bits == 32:
                return new(Shorts, [shorts], IsSigned: true);

            // Sums of 64 bits of numbers that have 32: those are added up in 32 bits first where none is below zero, so that
            // two or four of them are not too many
            case { Op: Opcode.ZExt or Opcode.SExt, Operands: [Instruction { Type: VectorType { Element: IntType { Bits: 32 } } } from] } when AddendOf(from, code) is { IsSigned: false } addend:
                return addend;

            case CallInst { IntrinsicName: { } name, Operands: [var difference, _] } when bits == 32 && FunctionCompiler.BaseName(name) == "abs" && DifferenceOf(difference) is { } far:
                return new(Differences, far, IsSigned: false);

            // (or computed in 16 bits, which hold any of them)
            case
            {
                Op: Opcode.ZExt,
                Operands: [CallInst { Type: VectorType { Element: IntType { Bits: 16 } }, IntrinsicName: { } name, Operands: [var difference, _] }],
            } when FunctionCompiler.BaseName(name) == "abs" && DifferenceOf(difference) is { } far:
                return new(Differences, far, IsSigned: false);

            case { Op: Opcode.Mul, Operands: [var left, var right] } when bits == 32:
                if (left == right && DifferenceOf(left) is { } same)
                {
                    return new(ByteProducts, same, IsSigned: false) { IsOfSquares = true };
                }

                foreach (var op in (ReadOnlySpan<Opcode>)[Opcode.ZExt, Opcode.SExt])
                {
                    if (BytesOf(left, op) is { } one && BytesOf(right, op) is { } other)
                    {
                        return new(op == Opcode.ZExt ? ByteProducts : SignedByteProducts, [one, other], op == Opcode.SExt);
                    }
                }

                return ShortsOf(left, code) is { } first && (left == right ? first : ShortsOf(right, code)) is { } second
                    ? new(Products, [first, second], IsSigned: left != right)
                    : null;

            default:
                return null;
        }
    }

    /// <summary>The bytes that a vector was widened from, by an instruction.</summary>
    private static Value? BytesOf(Value value, Opcode op) =>
        value is Instruction { Operands: [{ Type: VectorType { Element: IntType { Bits: 8 } } } bytes] } widened && widened.Op == op ? bytes : null;

    /// <summary>The two vectors of bytes without a sign whose difference a vector is.</summary>
    private static Value[]? DifferenceOf(Value value) =>
        value is Instruction { Op: Opcode.Sub, Operands: [var left, var right] } && BytesOf(left, Opcode.ZExt) is { } one && BytesOf(right, Opcode.ZExt) is { } other ? [one, other] : null;

    /// <summary>A vector of 32 bits as one of 16, with a sign, where all that its elements can be is a number of those.</summary>
    private static Value? ShortsOf(Value value, List<Instruction>? code)
    {
        var type = Aggregates.VectorOf(FunctionLowering.IntegerOf(16), ((VectorType)value.Type).Count);
        if (VectorIdioms.NumbersOf(value) is { } numbers)
        {
            return Array.TrueForAll(numbers, static number => (int)number == (short)number) ? NumbersIn(type, numbers) : null;
        }

        switch (value)
        {
            case Instruction { Op: Opcode.SExt, Operands: [{ Type: VectorType { Element: IntType { Bits: 16 } } } shorts] }:
                return shorts;

            case Instruction { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: VectorType { Element: IntType { Bits: 8 } } } bytes] } widened:
                return Made(new Instruction { Type = type, Op = widened.Op, Operands = [bytes] });

            case Instruction { Op: Opcode.Add or Opcode.Sub, Operands: [var left, var right] } both when IsOfBytes(left) && IsOfBytes(right):
                return Made(new Instruction { Type = type, Op = both.Op, Operands = [ShortsOf(left, code)!, ShortsOf(right, code)!] });

            default:
                return null;
        }

        static bool IsOfBytes(Value value) => BytesOf(value, Opcode.ZExt) is not null || BytesOf(value, Opcode.SExt) is not null;

        Instruction Made(Instruction instruction) => code is null ? instruction : Append(code, instruction);
    }

    // ---- What is put in its place ----

    private void Replace(CallInst sum)
    {
        var addends = new List<Addend>();
        if (NodesOf(sum, addends) is not { } nodes)
        {
            return;
        }

        // A vector of sums for each so many elements as the widest operation takes
        var type = (VectorType)sum.Operands[0].Type;
        int count = Math.Max(1, type.Count / addends.Max(static addend => addend.Step));
        var narrow = Aggregates.VectorOf(type.Element, VectorBits / FunctionCompiler.ElementBits(type.Element));

        // The phis are there before what comes into them
        foreach (var phi in nodes.OfType<PhiInst>())
        {
            var phis = Enumerable.Range(0, count).Select(_ => new PhiInst { Type = narrow, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks, Operands = [] }).ToArray();
            _sums[phi] = phis;
            _made[phi] = [.. phis];
        }

        foreach (var phi in nodes.OfType<PhiInst>())
        {
            var starts = Array.ConvertAll(phi.Operands, operand => SumsOf(operand, count, narrow));
            for (int i = 0; i < count; i++)
            {
                ((Instruction)_sums[phi][i]).Operands = Array.ConvertAll(starts, each => each[i]);
            }
        }

        // And all of them together. (In a chain of many each addition after those that it takes, so that none waits for all of the others)
        foreach (var addition in AdditionsOf(nodes))
        {
            SumsOf(addition, count, narrow);
        }

        List<Instruction> code = [];
        var sums = IsMade(sum.Operands[0]) ? SumsOf(sum.Operands[0], count, narrow) : AddedTo(new Value?[count], sum.Operands[0], code);
        var all = sums.Aggregate((left, right) => Append(code, new Instruction { Type = narrow, Op = Opcode.Add, Operands = [left, right] }));
        var signature = new FunctionType { Return = sum.Type, Params = [narrow] };
        _results[sum] = Append(code, new CallInst
        {
            Type = sum.Type,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function
            {
                Type = Function.Parent.PointerType,
                Name = $"llvm.{Reduction}.v{narrow.Count}i{FunctionCompiler.ElementBits(narrow.Element)}",
                FunctionType = signature,
                Linkage = Linkage.External,
            },
            Operands = [all],
        });
        _made[sum] = code;

        // (an addend is made where it is added)
        bool IsMade(Value value) => value is Instruction { Op: Opcode.Add or Opcode.Phi } || StartOf(value) is not null;

        Value[] SumsOf(Value value, int count, VectorType narrow)
        {
            if (_sums.TryGetValue(value, out var known))
            {
                return known;
            }

            if (StartOf(value) is { } start)
            {
                return Started(value, start, count, narrow);
            }

            // The sums first, and then what is added to them
            var addition = (Instruction)value;
            var code = new List<Instruction>();
            Value?[] sums = new Value?[count];
            foreach (var operand in addition.Operands.Where(IsMade))
            {
                var others = SumsOf(operand, count, narrow);
                for (int i = 0; i < count; i++)
                {
                    sums[i] = sums[i] is { } first ? Append(code, new Instruction { Type = narrow, Op = Opcode.Add, Operands = [first, others[i]] }) : others[i];
                }
            }

            foreach (var operand in addition.Operands.Where(operand => !IsMade(operand)))
            {
                sums = AddedTo(sums, operand, code);
            }

            _made[addition] = code;
            return _sums[addition] = sums!;
        }
    }

    /// <summary>The additions of a sum, each after those that it takes itself.</summary>
    private static List<Instruction> AdditionsOf(List<Instruction> nodes)
    {
        var order = new List<Instruction>();
        var left = new HashSet<Value>(nodes.Where(static node => node.Op == Opcode.Add), ReferenceEqualityComparer.Instance);
        var open = new Stack<Instruction>(nodes);
        while (open.TryPeek(out var node))
        {
            int before = open.Count;
            if (left.Contains(node))
            {
                foreach (var operand in node.Operands)
                {
                    if (left.Contains(operand) && operand != node)
                    {
                        open.Push((Instruction)operand);
                    }
                }
            }

            if (open.Count == before)
            {
                open.Pop();
                if (left.Remove(node))
                {
                    order.Add(node);
                }
            }
        }

        return order;
    }

    /// <summary>What a loop starts with in fewer sums: those that are put together in one are in its first element.</summary>
    private Value[] Started(Value value, (ulong[] Numbers, Value? Number, int At) start, int count, VectorType narrow)
    {
        int each = start.Numbers.Length / count;
        var sums = new Value[count];
        for (int i = 0; i < count; i++)
        {
            var numbers = new ulong[narrow.Count];
            for (int lane = i * each; lane < (i + 1) * each; lane++)
            {
                // (the element that is not known has a place where no other is)
                bool isNumber = start.Number is not null && lane == start.At;
                numbers[^1] += isNumber ? 0 : start.Numbers[lane];
            }

            sums[i] = NumbersIn(narrow, numbers);
            if (start.Number is { } number && start.At / each == i)
            {
                var insert = (Instruction)value;
                (_made.TryGetValue(insert, out var code) ? code : _made[insert] = []).Add(new Instruction
                {
                    Type = narrow,
                    Op = Opcode.InsertElement,
                    Operands = [sums[i], number, new ConstantInt { Type = FunctionLowering.IntegerOf(64), Value = 0 }],
                });
                sums[i] = _made[insert][^1];
            }
        }

        return sums;
    }

    /// <summary>Adds the elements of a vector to the sums that there are.</summary>
    private Value SumOf(Value sums, Value value, List<Instruction> code)
    {
        var type = (VectorType)sums.Type;
        if (type.Element is IntType { Bits: (32 or 64) and var bits } && type.Count * bits == VectorBits && ((VectorType)value.Type).Count >= 8 && AddendOf(value, null) is not null)
        {
            return AddedTo([sums], value, code)[0];
        }

        for (int from = 0; from < ((VectorType)value.Type).Count; from += type.Count)
        {
            sums = Append(code, new Instruction { Type = type, Op = Opcode.Add, Operands = [sums, PartOf(value, from, type.Count, code)] });
        }

        return sums;
    }

    /// <summary>Adds an addend to sums, or gives it alone where there are none yet.</summary>
    private Value[] AddedTo(Value?[] sums, Value value, List<Instruction> code)
    {
        var type = (VectorType)value.Type;
        bool isOf64 = FunctionCompiler.ElementBits(type.Element) == 64;
        var addend = AddendOf(value, code)!;
        int each = type.Count / sums.Length;
        var narrow = Aggregates.VectorOf(type.Element, isOf64 ? 2 : 4);
        var result = new Value[sums.Length];
        for (int i = 0; i < sums.Length; i++)
        {
            var sum = sums[i];
            for (int from = i * each; from < (i + 1) * each; from += addend.Step)
            {
                var parts = Array.ConvertAll(addend.Of, vector => PartOf(vector, from, addend.Step, code));
                if (addend.IsOfSquares)
                {
                    var far = Call(code, FusedOperations.Neon + "uabd", (VectorType)parts[0].Type, parts);
                    parts = [far, far];
                }

                string name = addend.Name;
                if (isOf64)
                {
                    (name, parts) = name is Bytes or Differences
                        ? (name + To64, parts)
                        : (Halves, [Call(code, name, Aggregates.VectorOf(FunctionLowering.IntegerOf(32), 4), parts)]);
                }

                sum = sum is null
                    ? Call(code, name, narrow, parts)
                    : Call(code, name switch { Shorts => FusedOperations.Neon + "sadalp", Halves => FusedOperations.Neon + "uadalp", _ => name + Added }, narrow, [sum, .. parts]);
            }

            result[i] = sum!;
        }

        return result;
    }

    /// <summary>So many elements of a vector from a place on, with zeros for those that it does not have.</summary>
    private static Value PartOf(Value vector, int from, int count, List<Instruction> code)
    {
        var type = (VectorType)vector.Type;
        if (type.Count == count)
        {
            return vector;
        }

        var part = Aggregates.VectorOf(type.Element, count);
        if (VectorIdioms.NumbersOf(vector) is { } numbers)
        {
            return NumbersIn(part, [.. numbers.Skip(from).Take(count), .. new ulong[Math.Max(0, count - type.Count)]]);
        }

        return Append(code, new ShuffleVectorInst
        {
            Type = part,
            Op = Opcode.ShuffleVector,
            Mask = [.. Enumerable.Range(from, count)],
            Operands = [vector, Number(type, 0)],
        });
    }

    private static ConstantAggregate NumbersIn(VectorType type, ulong[] numbers) => new()
    {
        Type = type,
        Elements = Array.ConvertAll(numbers, number => (Constant)new ConstantInt { Type = type.Element, Value = FunctionCompiler.ElementBits(type.Element) is < 64 and var bits ? number & ((1UL << bits) - 1) : number }),
    };
}
