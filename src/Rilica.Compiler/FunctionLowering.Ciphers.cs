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

        if (LogicOf(name.AsSpan(CipherPrefix.Length), operands, new Computation(this, call, code)) is { } logic)
        {
            return logic;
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
            return HalfOf(number, new Computation(this, call, code), 8) is { } half ? half : number is Instruction { Op: Opcode.ExtractElement, Operands: [{ Type: VectorType of } vector, ConstantInt place] } && of.Count == type.Count &&
                (place.IsZero || (type.Count == 2 && place.Value == 1))
                ? (Map(vector), !place.IsZero)
                : (Append(code, call, new Instruction { Type = type, Op = Opcode.InsertElement, Operands = [new ConstantUndef { Type = type, IsPoison = true }, number, zero] }), false);
        }
    }

    /// <summary>
    /// A number of 64 bits as the half of a vector, where it is one or the sum without carries of two: assembly computes in the lower half
    /// of a register what it multiplies. None for any other number.
    /// </summary>
    /// <param name="steps">How many instructions to look through. They are of the block, so that a loop computes nothing that it did not.</param>
    private (Value Vector, bool IsUpper)? HalfOf(Value number, Computation by, int steps)
    {
        if (steps == 0 || number is not Instruction instruction || SizeOf(number) != 8)
        {
            return null;
        }

        var operands = instruction.Operands;
        bool isNear = instruction.Parent == by.At.Parent;
        switch (instruction)
        {
            case { Op: Opcode.ExtractElement } when operands is [{ Type: VectorType { Count: 2 } } vector, ConstantInt { Value: var place }] && place < 2:
                return isNear && place == 0 && WidenedIn(vector) is { } lower && HalfOf(lower, by, steps - 1) is { } half ? half : (Halves(vector), place != 0);

            case ShuffleVectorInst { Mask: var mask } when SizeOf(operands[0]) == 16 && (mask[0] == 0 || mask[0] == mask.Length) && IsInOrder(mask):
                return (Halves(operands[0]), mask[0] != 0);

            case { Op: Opcode.BitCast } or { Op: Opcode.ExtractElement } when isNear && SizeOf(operands[0]) == 8:
                return HalfOf(operands[0], by, steps - 1);

            case { Op: Opcode.InsertElement, Type: VectorType { Count: 1 } } when isNear:
                return HalfOf(operands[1], by, steps - 1);

            case { Op: Opcode.Xor } when isNear && HalfOf(operands[0], by, steps - 1) is var (left, isLeftUpper) && HalfOf(operands[1], by, steps - 1) is var (right, isRightUpper):
                return (by.Do(Opcode.Xor, isLeftUpper == isRightUpper ? left : by.Exchanged(left), right), isRightUpper);

            default:
                return null;
        }

        Value Halves(Value vector) => by.Cast(Opcode.BitCast, Map(vector), Aggregates.VectorOf(IntegerOf(64), 2));

        static bool IsInOrder(ReadOnlySpan<int> places)
        {
            for (int i = 1; i < places.Length; i++)
            {
                if (places[i] != places[0] + i)
                {
                    return false;
                }
            }

            return true;
        }

        // What a vector of 128 bits has as its lower half, where it was made of that
        Value? WidenedIn(Value vector)
        {
            // (casts that nothing comes to may be made of each other)
            for (int i = 0; i < steps && vector is Instruction { Op: Opcode.BitCast }; i++)
            {
                vector = ((Instruction)vector).Operands[0];
            }

            var lowest = vector switch
            {
                ShuffleVectorInst { Operands: [var half, _], Mask: [0, ..] mask } when IsInOrder(mask.AsSpan(0, mask.Length / 2)) => half,
                Instruction { Op: Opcode.InsertElement, Operands: [_, var element, ConstantInt { IsZero: true }] } => element,
                _ => null,
            };
            return lowest is not null && SizeOf(lowest) == 8 ? lowest : null;
        }

        // How many bytes are a value's own. (A vector of three elements takes as much room as one of four, but it has no fourth)
        static int SizeOf(Value value) => value.Type is VectorType ? ShuffleCombining.SizeOf(value.Type) : BitsOf(value.Type) / 8;
    }

    /// <summary>
    /// The instructions for SHA-3, which are two or three plain operations each: other algorithms have them as well, as the folding of a CRC has
    /// <c>eor3</c>.
    /// </summary>
    private static Value? LogicOf(ReadOnlySpan<char> name, Value[] operands, Computation by)
    {
        var type = operands[0].Type;
        return name switch
        {
            _ when name.StartsWith("eor3") => by.Do(Opcode.Xor, by.Do(Opcode.Xor, operands[0], operands[1]), operands[2]),
            _ when name.StartsWith("bcax") => by.Do(Opcode.Xor, operands[0], by.Do(Opcode.And, operands[1], by.Do(Opcode.Xor, operands[2], by.Number(type, UInt128.MaxValue)))),
            "rax1" => by.Do(Opcode.Xor, operands[0], Turned(operands[1], 1)),
            "xar" when operands[2] is ConstantInt { ZExtValue: var count } => Turned(by.Do(Opcode.Xor, operands[0], operands[1]), (64 - (int)count) % 64),
            _ => null,
        };

        // (to the left, each number of 64 bits)
        Value Turned(Value value, int count) => count == 0 ? value : by.Do(
            Opcode.Or, by.Do(Opcode.Shl, value, by.Number(type, (UInt128)count)), by.Do(Opcode.LShr, value, by.Number(type, (UInt128)(64 - count))));
    }
}
