using Rilica.IR;

namespace Rilica.Compiler;

/// <remarks>
/// The intrinsics of LLVM's for AArch64's instructions for ciphers. The runtime has a method for each, which also does what
/// the processor has no instruction for. What they have as a number by itself stays an element of a vector here: it comes
/// from one and goes into one, and the registers for numbers would be a way round.
/// </remarks>
internal sealed partial class FunctionLowering
{
    private const string CipherPrefix = "llvm.aarch64.crypto.", PolynomialProduct = "llvm.aarch64.neon.pmull64";

    private static bool IsCipher(string intrinsic) => intrinsic.StartsWith(CipherPrefix, StringComparison.Ordinal) || intrinsic == PolynomialProduct;

    private Value LowerCipher(CallInst call, string name, List<Instruction> code)
    {
        var operands = MapAll(call.Operands);
        var zero = new ConstantInt { Type = IntegerOf(64), Value = 0 };
        if (name == PolynomialProduct)
        {
            // (a product is the same the other way round)
            var (left, isLeftUpper) = HalfWith(operands[0]);
            var (right, isRightUpper) = HalfWith(operands[1]);
            string halves = (isLeftUpper, isRightUpper) switch
            {
                (false, false) => "",
                (true, true) => FusedOperations.OfUpper,
                _ => FusedOperations.OfBoth,
            };
            var product = Append(code, call, IntrinsicOf(FusedOperations.Product + halves, left.Type, isLeftUpper && !isRightUpper ? [right, left] : [left, right]));
            return new Computation(this, call, code).Cast(Opcode.BitCast, product, call.Type);
        }

        string operation = FusedOperations.Cipher + name[CipherPrefix.Length..];
        if (FusedOperations.MethodOf(operation) is null)
        {
            throw new CompileException($"the intrinsic '{name}' is not supported");
        }

        Value[] vectors = Array.ConvertAll(operands, operand => operand.Type is VectorType ? operand : HalfWith(operand).Vector);
        var result = Append(code, call, IntrinsicOf(operation, vectors[0].Type, vectors));
        return call.Type is VectorType ? result : Element(code, call, result, zero);

        // The vector whose lowest element this is, or for a half also the other one
        (Value Vector, bool IsUpper) HalfWith(Value number)
        {
            var type = Aggregates.VectorOf(number.Type, 128 / BitsOf(number.Type));
            return number is Instruction { Op: Opcode.ExtractElement, Operands: [{ Type: VectorType of } vector, ConstantInt place] } && of.Count == type.Count &&
                (place.IsZero || (type.Count == 2 && place.Value == 1))
                ? (Map(vector), !place.IsZero)
                : (Append(code, call, new Instruction { Type = type, Op = Opcode.InsertElement, Operands = [new ConstantUndef { Type = type, IsPoison = true }, number, zero] }), false);
        }
    }
}
