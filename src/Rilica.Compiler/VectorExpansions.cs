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
}
