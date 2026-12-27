using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <remarks>Numbers of floating point, and vectors of them.</remarks>
internal sealed partial class InstructionBuilder
{
    /// <summary>
    /// A number of floating point by its bits, or null for one that is none: a constant would not keep all bits of that.
    /// </summary>
    public static ConstantFloat? PointOf(FloatType type, UInt128 bits)
    {
        double value = type.Bits switch
        {
            16 => (double)BitConverter.UInt16BitsToHalf((ushort)bits),
            32 => BitConverter.UInt32BitsToSingle((uint)bits),
            _ => BitConverter.UInt64BitsToDouble((ulong)bits),
        };
        return double.IsNaN(value) ? null : new ConstantFloat { Type = type, Value = value };
    }

    private static UInt128 BitsOf(ConstantFloat constant) => ((FloatType)constant.Type).Bits switch
    {
        16 => BitConverter.HalfToUInt16Bits((Half)constant.Value),
        32 => BitConverter.SingleToUInt32Bits((float)constant.Value),
        _ => BitConverter.DoubleToUInt64Bits(constant.Value),
    };

    /// <summary>What an instruction of the IR for floating point makes of two values.</summary>
    public Value OfPoints(Opcode op, Value left, Value right) => Append(op, left.Type, left, right);

    public Value Negate(Value value) => value is Instruction { Op: Opcode.FNeg, Operands: [var turned] } ? turned : Append(Opcode.FNeg, value.Type, value);

    /// <summary>A product and a sum that are rounded once.</summary>
    public Value MultiplyAndAdd(Value left, Value right, Value sum) => Call($"llvm.fma.{IRTypes.NameOf(sum.Type)}", sum.Type, left, right, sum);

    /// <summary>The truth of a comparison, or that of each element of two vectors.</summary>
    public Value Compare(FloatPredicate predicate, Value left, Value right) => Append(new FCmpInst
    {
        Op = Opcode.FCmp,
        Type = left.Type is VectorType { Count: var count } ? IRTypes.Vector(IRTypes.I1, count) : IRTypes.I1,
        Operands = [left, right],
        Predicate = predicate,
    });
}
