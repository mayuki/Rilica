using System.Numerics;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes with vectors of 16 bits what C has computed with 32 though so many are not needed, before a function is
/// lowered: half as many vectors, and products that take a processor half the time.
/// </summary>
/// <remarks>
/// <para>C widens bytes and shorts to <c>int</c>, so the loop over the points of an image,
/// <c>(77 * r + 150 * g + 29 * b) >> 8</c> or <c>abs(left - right)</c>, is one of vectors of 32 bits with a cut to bytes at
/// the end. LLVM takes a cut through a computation only where bits without a sign show that nothing is lost, and not
/// through differences.</para>
/// <para>For each vector it is known here between which numbers its elements are, and how many of their lowest bits a computation
/// in 16 bits gets right. Sums, differences and products always get all 16; a shift to the right does if the number was
/// one of 16 bits, and loses as many as it shifts otherwise; limits, comparisons and quotients need numbers of 16 bits.
/// A computation is changed as a whole or not at all: if something else takes a vector of it, both would be computed.</para>
/// </remarks>
internal sealed class NarrowComputations : FunctionRewriting
{
    private const int Wide = 32, Narrow = 16;

    /// <summary>
    /// The least and the greatest number that elements can be, as numbers of 32 bits with a sign, and how many of the lowest
    /// bits are right in 16.
    /// </summary>
    private readonly record struct Elements(long Least, long Most, int Right = Narrow)
    {
        /// <summary>Whether the 16 bits are the number, without a sign.</summary>
        public bool IsUnsigned => Right == Narrow && Least >= 0 && Most <= ushort.MaxValue;

        /// <summary>Whether the 16 bits are the number, with a sign.</summary>
        public bool IsSigned => Right == Narrow && Least >= short.MinValue && Most <= short.MaxValue;

        /// <summary>The same with all numbers of 32 bits where these are not some.</summary>
        public Elements Wrapped => Least < int.MinValue || Most > int.MaxValue ? this with { Least = int.MinValue, Most = int.MaxValue } : this;
    }

    private readonly Dictionary<Value, Elements?> _known = new(ReferenceEqualityComparer.Instance);

    /// <summary>The instructions that are computed in 16 bits.</summary>
    private readonly HashSet<Value> _taken = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>What stands for a value in 16 bits, and the instructions that make it, where the value is made.</summary>
    private readonly Dictionary<Value, Value> _narrow = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Value, List<Instruction>> _made = new(ReferenceEqualityComparer.Instance);

    private NarrowComputations(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (IsWide(operand.Type) || operand is ICmpInst)
                {
                    (_users.TryGetValue(operand, out var users) ? users : _users[operand] = []).Add(instruction);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => IsCut(i))))
        {
            new NarrowComputations(function).Run();
        }
    }

    /// <summary>Whether a type is one of vectors of 32 bits, of which there are more than fit in 128.</summary>
    private static bool IsWide(IRType type) => type is VectorType { Element: IntType { Bits: Wide }, Count: > 128 / Wide };

    /// <summary>Whether an instruction keeps the lower 8 or 16 bits of the elements.</summary>
    private static bool IsCut(Instruction instruction) =>
        instruction is { Op: Opcode.Trunc, Type: VectorType { Element: IntType { Bits: 8 or 16 } }, Operands: [var value] } && IsWide(value.Type);

    private void Run()
    {
        _taken.UnionWith(Instructions.Where(IsComputed));
        while (_taken.RemoveWhere(value => !IsAllNarrow((Instruction)value)) > 0)
        {
        }

        if (_taken.Count == 0)
        {
            return;
        }

        // (all are there before the first has its operands: the blocks are in any order)
        var computed = Instructions.Where(_taken.Contains).ToArray();
        foreach (var instruction in computed)
        {
            var narrow = Shell(instruction);
            _narrow[instruction] = narrow;
            _made[instruction] = [narrow];
        }

        foreach (var instruction in computed)
        {
            var narrow = (Instruction)_narrow[instruction];
            narrow.Operands = Array.ConvertAll(narrow.Operands, NarrowOf);
        }

        ReplaceEach((instruction, code) =>
        {
            if (_made.TryGetValue(instruction, out var made))
            {
                code.AddRange(made);
                if (_taken.Contains(instruction))
                {
                    return _narrow[instruction];
                }

                Keep(instruction);
                return null;
            }

            if (!IsCut(instruction) || !_taken.Contains(instruction.Operands[0]))
            {
                return null;
            }

            var narrow = _narrow[instruction.Operands[0]];
            return instruction.Type is VectorType { Element: IntType { Bits: Narrow } }
                ? narrow
                : Append(code, new Instruction { Type = instruction.Type, Op = Opcode.Trunc, Operands = [narrow] });
        });
    }

    // ---- What is computed in 16 bits ----

    /// <summary>Whether an instruction may be computed in 16 bits, for what is known of its operands.</summary>
    private bool IsComputed(Instruction instruction) =>
        instruction is ICmpInst comparison
            ? IsWide(comparison.Operands[0].Type) && PredicateOf(comparison) is not null
            : IsWide(instruction.Type) && !IsSource(instruction) && KnownOf(instruction) is not null;

    /// <summary>Whether everything that a computation in 16 bits takes is in them, and everything that takes it takes no more.</summary>
    private bool IsAllNarrow(Instruction instruction) =>
        Array.TrueForAll(instruction.Operands, operand => !IsWide(operand.Type) || operand is Constant || IsSource(operand) || _taken.Contains(operand)) &&
        _users.TryGetValue(instruction, out var users) &&
        users.TrueForAll(user => _taken.Contains(user) ||
            (instruction is ICmpInst
                ? user.Op == Opcode.Select && user.Type is VectorType { Element: IntType { Bits: <= Narrow } }
                : IsCut(user) && FunctionCompiler.ElementBits(((VectorType)user.Type).Element) <= KnownOf(instruction)!.Value.Right));

    /// <summary>
    /// Whether a vector is one that is as well made in 16 bits, whoever else takes it in 32: elements that were widened from 16
    /// bits or fewer, or one number in all of them.
    /// </summary>
    private static bool IsSource(Value value) =>
        value is Instruction { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: VectorType { Element: IntType { Bits: <= Narrow } } }] } ||
        BroadcastOf(value) is not null;

    /// <summary>The number that is in all elements of a vector, if that is one that is computed.</summary>
    private static Value? BroadcastOf(Value value) =>
        value is ShuffleVectorInst { Operands: [Instruction { Op: Opcode.InsertElement, Operands: [ConstantUndef, var number, ConstantInt { Value: var place }] }, _], Mask: var mask } &&
        Array.TrueForAll(mask, each => each == (int)place)
            ? number
            : null;

    // ---- What is known of the elements ----

    /// <summary>What is known of the elements of a vector of 32 bits, or null if they cannot be computed in 16.</summary>
    private Elements? KnownOf(Value value)
    {
        if (!_known.TryGetValue(value, out var known))
        {
            // (one that is computed from itself is not looked through)
            _known[value] = null;
            _known[value] = known = Find(value)?.Wrapped;
        }

        return known;
    }

    private Elements? Find(Value value)
    {
        if (!IsWide(value.Type))
        {
            return null;
        }

        if (value is ConstantUndef)
        {
            return new(0, 0);
        }

        if (VectorIdioms.NumbersOf(value) is { } numbers)
        {
            return new(numbers.Min(static number => (long)(int)number), numbers.Max(static number => (long)(int)number));
        }

        if (value is not Instruction { Operands: var operands } instruction)
        {
            return null;
        }

        if (IsSource(value))
        {
            return BroadcastOf(value) is { } number ? RangeOf(number) : RangeOf(value);
        }

        switch (instruction)
        {
            case CallInst { IntrinsicName: { } name }:
                return KnownOf(operands[0]) is { } limited ? OfIntrinsic(FunctionCompiler.BaseName(name), limited, operands.Length > 1 ? KnownOf(operands[1]) : null) : null;

            case ShuffleVectorInst:
                return Either(KnownOf(operands[0]), KnownOf(operands[1]));

            case { Op: Opcode.Select } when operands[0].Type is VectorType:
                return Either(KnownOf(operands[1]), KnownOf(operands[2]));

            case { Op: >= Opcode.Add and <= Opcode.Xor } when KnownOf(operands[0]) is { } left && KnownOf(operands[1]) is { } right:
                return OfOperation(instruction.Op, left, right);

            default:
                return null;
        }

        static Elements? Either(Elements? one, Elements? other) =>
            one is { } a && other is { } b ? new(Math.Min(a.Least, b.Least), Math.Max(a.Most, b.Most), Math.Min(a.Right, b.Right)) : null;
    }

    /// <summary>The numbers that what is widened from 16 bits or fewer can be (by element, or a number itself), and all others.</summary>
    private static Elements RangeOf(Value value) =>
        value is Instruction { Op: (Opcode.ZExt or Opcode.SExt) and var op, Operands: [var from] } &&
        (from.Type is VectorType vector ? vector.Element : from.Type) is IntType { Bits: <= Narrow and var bits }
            ? op == Opcode.ZExt ? new(0, (1L << bits) - 1) : new(-(1L << (bits - 1)), (1L << (bits - 1)) - 1)
            : new(int.MinValue, int.MaxValue);

    private static Elements? OfOperation(Opcode op, Elements left, Elements right)
    {
        int bits = Math.Min(left.Right, right.Right);
        switch (op)
        {
            case Opcode.Add:
                return new(left.Least + right.Least, left.Most + right.Most, bits);

            case Opcode.Sub:
                return new(left.Least - right.Most, left.Most - right.Least, bits);

            case Opcode.Mul:
            {
                long[] ends = [left.Least * right.Least, left.Least * right.Most, left.Most * right.Least, left.Most * right.Most];
                return new(ends.Min(), ends.Max(), bits);
            }

            // (a mask leaves no bits that are not right, if it is of those that are)
            case Opcode.And:
            {
                long most = Math.Min(left.Least >= 0 ? left.Most : long.MaxValue, right.Least >= 0 ? right.Most : long.MaxValue);
                bool isMasked = (right is { IsUnsigned: true } && BitsOf(right) <= left.Right) || (left is { IsUnsigned: true } && BitsOf(left) <= right.Right);
                return (most < long.MaxValue ? new Elements(0, most) : Around(left, right)) with { Right = isMasked ? Narrow : bits };
            }

            case Opcode.Or or Opcode.Xor:
                return (left.Least >= 0 && right.Least >= 0 ? new Elements(0, (1L << Math.Max(BitsOf(left), BitsOf(right))) - 1) : Around(left, right)) with { Right = bits };

            case Opcode.Shl when right.Least == right.Most && right.Least is >= 0 and < Narrow && (int)right.Least is var by:
                return new(left.Least << by, left.Most << by, Math.Min(Narrow, left.Right + by));

            case Opcode.LShr or Opcode.AShr when right.Least == right.Most && right.Least is >= 0 and < Narrow && (int)right.Least is var by:
            {
                bool isRight = left.IsUnsigned || (left.IsSigned && op == Opcode.AShr);
                return !isRight && left.Right <= by ? null
                    : (op == Opcode.LShr && left.Least < 0 && by > 0 ? new Elements(0, uint.MaxValue >> by) : new Elements(left.Least >> by, left.Most >> by)) with
                    { Right = isRight ? Narrow : left.Right - by };
            }

            case Opcode.UDiv when left.IsUnsigned && right is { IsUnsigned: true, Least: > 0 }:
                return new(left.Least / right.Most, left.Most / right.Least);

            case Opcode.URem when left.IsUnsigned && right is { IsUnsigned: true, Least: > 0 }:
                return new(0, Math.Min(left.Most, right.Most - 1));

            default:
                return null;
        }

        static int BitsOf(Elements elements) => 64 - BitOperations.LeadingZeroCount((ulong)elements.Most);

        // (the numbers with a sign of as many bits as either has)
        static Elements Around(Elements one, Elements other)
        {
            long most = Math.Max(Math.Max(one.Most, ~one.Least), Math.Max(other.Most, ~other.Least));
            long end = 1L << (64 - BitOperations.LeadingZeroCount((ulong)most));
            return new(-end, end - 1);
        }
    }

    private static Elements? OfIntrinsic(string name, Elements value, Elements? other) => (name, other) switch
    {
        ("abs", _) when value.IsSigned => new(value.Least > 0 ? value.Least : value.Most < 0 ? -value.Most : 0, Math.Max(value.Most, -value.Least)),
        ("smin", { } limit) when IsSignedBoth(value, limit) || IsUnsignedBoth(value, limit) => new(Math.Min(value.Least, limit.Least), Math.Min(value.Most, limit.Most)),
        ("smax", { } limit) when IsSignedBoth(value, limit) || IsUnsignedBoth(value, limit) => new(Math.Max(value.Least, limit.Least), Math.Max(value.Most, limit.Most)),
        ("umin", { } limit) when IsUnsignedBoth(value, limit) => new(Math.Min(value.Least, limit.Least), Math.Min(value.Most, limit.Most)),
        ("umax", { } limit) when IsUnsignedBoth(value, limit) => new(Math.Max(value.Least, limit.Least), Math.Max(value.Most, limit.Most)),
        ("usub.sat", { } amount) when IsUnsignedBoth(value, amount) => new(Math.Max(value.Least - amount.Most, 0), Math.Max(value.Most - amount.Least, 0)),
        _ => null,
    };

    private static bool IsSignedBoth(Elements one, Elements other) => one.IsSigned && other.IsSigned;
    private static bool IsUnsignedBoth(Elements one, Elements other) => one.IsUnsigned && other.IsUnsigned;

    /// <summary>
    /// How numbers of 16 bits are compared for a comparison of 32, or null if they cannot be: with a sign where both have
    /// one or none needs it, as many processors compare only so.
    /// </summary>
    private IntPredicate? PredicateOf(ICmpInst comparison)
    {
        if (KnownOf(comparison.Operands[0]) is not { } left || KnownOf(comparison.Operands[1]) is not { } right)
        {
            return null;
        }

        bool isWithout = comparison.Predicate is IntPredicate.Ugt or IntPredicate.Uge or IntPredicate.Ult or IntPredicate.Ule;
        return IsSignedBoth(left, right) && (!isWithout || IsUnsignedBoth(left, right)) ? comparison.Predicate switch
        {
            IntPredicate.Ugt => IntPredicate.Sgt,
            IntPredicate.Uge => IntPredicate.Sge,
            IntPredicate.Ult => IntPredicate.Slt,
            IntPredicate.Ule => IntPredicate.Sle,
            var same => same,
        }
        : IsUnsignedBoth(left, right) ? comparison.Predicate switch
        {
            IntPredicate.Sgt => IntPredicate.Ugt,
            IntPredicate.Sge => IntPredicate.Uge,
            IntPredicate.Slt => IntPredicate.Ult,
            IntPredicate.Sle => IntPredicate.Ule,
            var same => same,
        }
        : null;
    }

    // ---- The computation in 16 bits ----

    private static VectorType NarrowType(IRType type) => Aggregates.VectorOf(FunctionLowering.IntegerOf(Narrow), ((VectorType)type).Count);

    /// <summary>The instruction in 16 bits, with the operands that it has in 32 for now.</summary>
    private Instruction Shell(Instruction instruction)
    {
        var operands = instruction.Operands;
        switch (instruction)
        {
            case ICmpInst comparison:
                return new ICmpInst { Type = comparison.Type, Op = Opcode.ICmp, Predicate = PredicateOf(comparison)!.Value, Operands = operands };

            case ShuffleVectorInst shuffle:
                return new ShuffleVectorInst { Type = NarrowType(shuffle.Type), Op = Opcode.ShuffleVector, Mask = shuffle.Mask, Operands = operands };

            case CallInst { IntrinsicName: { } intrinsic } call:
            {
                // (numbers that have no sign are limited as such)
                string name = FunctionCompiler.BaseName(intrinsic);
                name = name is "smin" or "smax" && !IsSignedBoth(KnownOf(operands[0])!.Value, KnownOf(operands[1])!.Value) ? "u" + name[1..] : name;
                var made = Call([], name, NarrowType(call.Type), Array.ConvertAll(operands, static operand => IsWide(operand.Type) ? new ConstantUndef { Type = NarrowType(operand.Type) } : operand));
                made.Operands = operands;
                return made;
            }

            default:
            {
                var op = instruction.Op == Opcode.AShr && !KnownOf(operands[0])!.Value.IsSigned ? Opcode.LShr : instruction.Op;
                return new Instruction { Type = NarrowType(instruction.Type), Op = op, Operands = operands };
            }
        }
    }

    /// <summary>What stands in 16 bits for an operand of a computation in them.</summary>
    private Value NarrowOf(Value value)
    {
        if (!IsWide(value.Type))
        {
            return value;
        }

        if (_narrow.TryGetValue(value, out var narrow))
        {
            return narrow;
        }

        var type = NarrowType(value.Type);
        if (value is Constant)
        {
            return VectorIdioms.NumbersOf(value) is { } numbers
                ? new ConstantAggregate { Type = type, Elements = Array.ConvertAll(numbers, number => (Constant)new ConstantInt { Type = type.Element, Value = (ushort)number }) }
                : new ConstantUndef { Type = type };
        }

        // (made where the vector of 32 bits is, which stays for others)
        var made = new List<Instruction>();
        if (BroadcastOf(value) is { } number)
        {
            var one = number is ConstantInt constant ? new ConstantInt { Type = type.Element, Value = (ushort)constant.Value }
                : number is Instruction { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: IntType { Bits: Narrow } } whole] } ? whole
                : (Value)Append(made, new Instruction { Type = type.Element, Op = Opcode.Trunc, Operands = [number] });
            var insert = (Instruction)((Instruction)value).Operands[0];
            var first = Append(made, new Instruction { Type = type, Op = Opcode.InsertElement, Operands = [new ConstantUndef { Type = type }, one, insert.Operands[2]] });
            narrow = Append(made, new ShuffleVectorInst { Type = type, Op = Opcode.ShuffleVector, Mask = ((ShuffleVectorInst)value).Mask, Operands = [first, new ConstantUndef { Type = type }] });
        }
        else
        {
            var widened = (Instruction)value;
            var from = widened.Operands[0];
            narrow = FunctionCompiler.ElementBits(((VectorType)from.Type).Element) == Narrow ? from
                : Append(made, new Instruction { Type = type, Op = widened.Op, Operands = [from] });
        }

        if (made.Count > 0)
        {
            _made[value] = made;
        }

        return _narrow[value] = narrow;
    }
}
