using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Which numbers of 64 bits have no more digits than a float: the product of two such has all its digits in 64 bits.</summary>
internal static class FloatsAsDoubles
{
    /// <summary>How many values are looked at for one answer.</summary>
    private const int MostLookedAt = 64;

    /// <summary>
    /// Whether a double, or each of a vector of them, is what a float can be as well: one was made longer, or a short integer became one, and it
    /// is only moved since then, also around loops.
    /// </summary>
    public static bool IsFloat(Value value)
    {
        // (a value that is asked for again is one if all others are: a loop only passes it on)
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        int lookedAt = 0;
        return Is(value);

        bool Is(Value value)
        {
            if (++lookedAt > MostLookedAt)
            {
                return false;
            }

            if (value is Constant constant)
            {
                return IsConstantFloat(constant);
            }

            if (value is not Instruction instruction)
            {
                return false;
            }

            if (!seen.Add(value))
            {
                return true;
            }

            return instruction switch
            {
                PhiInst phi => Array.TrueForAll(phi.Operands, Is),
                CallInst { IntrinsicName: { } name } call when name.StartsWith("llvm.fabs.", StringComparison.Ordinal) => Is(call.Operands[0]),
                { Op: Opcode.Select } => Is(instruction.Operands[1]) && Is(instruction.Operands[2]),
                { Op: Opcode.InsertElement or Opcode.ShuffleVector } => Is(instruction.Operands[0]) && Is(instruction.Operands[1]),
                { Op: Opcode.ExtractElement or Opcode.FNeg } => Is(instruction.Operands[0]),
                { Op: Opcode.FPExt } => ElementOf(instruction.Operands[0].Type) is FloatType { Bits: <= 32 },
                { Op: Opcode.SIToFP or Opcode.UIToFP } => ElementOf(instruction.Operands[0].Type) is IntType { Bits: <= 24 },
                _ => false,
            };
        }
    }

    private static IRType ElementOf(IRType type) => type is VectorType vector ? vector.Element : type;

    private static bool IsConstantFloat(Constant constant) => constant switch
    {
        ConstantZero or ConstantUndef => true,
        ConstantFloat { Value: var value } => IsFloat(value),
        ConstantAggregate { Elements: var elements } => Array.TrueForAll(elements, IsConstantFloat),
        ConstantBytes { Type: VectorType { Element: FloatType { Bits: 64 } }, Data: var data } =>
            Enumerable.Range(0, data.Length / sizeof(double)).All(i => IsFloat(BitConverter.ToDouble(data, i * sizeof(double)))),
        _ => false,
    };

    private static bool IsFloat(double value) => value.Equals((float)value);
}
