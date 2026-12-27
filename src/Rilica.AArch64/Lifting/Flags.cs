using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// What an instruction set the four flags from. A condition that follows is then one comparison of what was compared, as a
/// compiler of C writes it, in place of a computation with the flags.
/// </summary>
internal abstract class FlagSource
{
    /// <summary>The numbers of the conditions, of which the one after each is its opposite.</summary>
    public const uint Equal = 0, CarrySet = 2, Minus = 4, OverflowSet = 6, Higher = 8, GreaterOrEqual = 10, Greater = 12, Always = 14;

    /// <summary>The flags of this source, by their numbers from <see cref="Registers.Negative"/> on.</summary>
    public Value[] Flags { get; set; } = [];

    /// <summary>The truth of a condition, or null where it is no simpler than a computation with the flags.</summary>
    public abstract Value? Evaluate(InstructionBuilder builder, uint condition);

    /// <summary>The flags that a condition asks for.</summary>
    public static ReadOnlySpan<int> FlagsOf(uint condition) => (condition & ~1u) switch
    {
        Equal => [Registers.Zero],
        CarrySet => [Registers.Carry],
        Minus => [Registers.Negative],
        OverflowSet => [Registers.Overflow],
        Higher => [Registers.Carry, Registers.Zero],
        GreaterOrEqual => [Registers.Negative, Registers.Overflow],
        Greater => [Registers.Zero, Registers.Negative, Registers.Overflow],
        _ => [],
    };

    /// <summary>The truth of a condition, computed from the flags that it asks for, in the order of <see cref="FlagsOf"/>.</summary>
    public static Value Compute(InstructionBuilder builder, uint condition, ReadOnlySpan<Value> flags)
    {
        var truth = (condition & ~1u) switch
        {
            Equal or CarrySet or Minus or OverflowSet => flags[0],
            Higher => builder.And(flags[0], builder.Not(flags[1])),
            GreaterOrEqual => builder.Not(builder.Xor(flags[0], flags[1])),
            Greater => builder.And(builder.Not(flags[0]), builder.Not(builder.Xor(flags[1], flags[2]))),

            // (15 is no opposite: it is always true as well)
            _ => InstructionBuilder.Truth(true),
        };
        return (condition & 1) == 0 || condition > Always ? truth : builder.Not(truth);
    }

    /// <summary>Whether a condition holds for flags that are known: N, Z, C and V from bit 3 down.</summary>
    public static bool Holds(uint condition, uint flags)
    {
        bool n = (flags & 8) != 0, z = (flags & 4) != 0, c = (flags & 2) != 0, v = (flags & 1) != 0;
        bool truth = (condition & ~1u) switch
        {
            Equal => z,
            CarrySet => c,
            Minus => n,
            OverflowSet => v,
            Higher => c && !z,
            GreaterOrEqual => n == v,
            Greater => n == v && !z,
            _ => true,
        };
        return truth != ((condition & 1) != 0 && condition < Always);
    }
}

/// <summary>The flags of the difference of two numbers (<c>cmp</c>).</summary>
internal sealed class ComparisonFlags(Value left, Value right) : FlagSource
{
    public override Value? Evaluate(InstructionBuilder builder, uint condition)
    {
        IntPredicate? predicate = condition switch
        {
            Equal => IntPredicate.Eq,
            Equal + 1 => IntPredicate.Ne,
            CarrySet => IntPredicate.Uge,
            CarrySet + 1 => IntPredicate.Ult,
            Higher => IntPredicate.Ugt,
            Higher + 1 => IntPredicate.Ule,
            GreaterOrEqual => IntPredicate.Sge,
            GreaterOrEqual + 1 => IntPredicate.Slt,
            Greater => IntPredicate.Sgt,
            Greater + 1 => IntPredicate.Sle,
            _ => null,
        };
        return predicate is { } known ? builder.Compare(known, left, right) : null;
    }
}

/// <summary>The flags of a number itself, with neither carry nor overflow (<c>tst</c>).</summary>
internal sealed class TestFlags(Value value) : FlagSource
{
    public override Value? Evaluate(InstructionBuilder builder, uint condition)
    {
        IntPredicate? predicate = condition switch
        {
            Equal => IntPredicate.Eq,
            Equal + 1 => IntPredicate.Ne,
            Minus or GreaterOrEqual + 1 => IntPredicate.Slt,
            Minus + 1 or GreaterOrEqual => IntPredicate.Sge,
            Greater => IntPredicate.Sgt,
            Greater + 1 => IntPredicate.Sle,
            _ => null,
        };
        return predicate is { } known ? builder.Compare(known, value, InstructionBuilder.Constant(value.Type, 0)) : null;
    }
}

/// <summary>
/// The flags of a comparison of two numbers of floating point (<c>fcmp</c>): of two that are equal Z and C, of a smaller one N,
/// of a greater one C, and C and V where one is no number.
/// </summary>
internal sealed class NumberFlags(Value left, Value right) : FlagSource
{
    public override Value? Evaluate(InstructionBuilder builder, uint condition)
    {
        FloatPredicate? predicate = condition switch
        {
            Equal => FloatPredicate.Oeq,
            Equal + 1 => FloatPredicate.Une,
            CarrySet => FloatPredicate.Uge,
            CarrySet + 1 or Minus => FloatPredicate.Olt,
            Minus + 1 => FloatPredicate.Uge,
            OverflowSet => FloatPredicate.Uno,
            OverflowSet + 1 => FloatPredicate.Ord,
            Higher => FloatPredicate.Ugt,
            Higher + 1 => FloatPredicate.Ole,
            GreaterOrEqual => FloatPredicate.Oge,
            GreaterOrEqual + 1 => FloatPredicate.Ult,
            Greater => FloatPredicate.Ogt,
            Greater + 1 => FloatPredicate.Ule,
            _ => null,
        };
        return predicate is { } known ? builder.Compare(known, left, right) : null;
    }
}

/// <summary>The flags of another source where a condition holds, and known ones where it does not (<c>ccmp</c>).</summary>
internal sealed class ChosenFlags(Value condition, FlagSource source, uint otherwise) : FlagSource
{
    public override Value? Evaluate(InstructionBuilder builder, uint asked) =>
        source.Evaluate(builder, asked) is { } truth
            ? builder.Select(condition, truth, InstructionBuilder.Truth(Holds(asked, otherwise)))
            : null;
}

/// <summary>Flags of which nothing simpler is known.</summary>
internal sealed class ComputedFlags : FlagSource
{
    public override Value? Evaluate(InstructionBuilder builder, uint condition) => null;
}
