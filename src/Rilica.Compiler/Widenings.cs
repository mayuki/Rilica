using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Widens the lower part of a number, with its sign, where LLVM writes that in another way: as two shifts, and where a program
/// asks whether a number of 64 bits is one of 32 (<c>(int)x == x</c>, whether a sum or a product has overflowed), as a sum and a comparison.
/// </summary>
/// <remarks>
/// <para>LLVM's <c>InstCombine</c> makes <c>(x &lt;&lt; 32) >> 32</c> of <c>(long)(int)x</c>, and <c>x + 0x80000000 &lt; 0x100000000</c>, without a sign, of
/// the comparison. Its back ends make widenings of both again. The JIT computes what it reads. A widening is one instruction, and
/// none on Arm64 in an operand that may be one of 32 bits: of a sum, of a comparison, of an address. The two shifts are two, the last of which may be in the operand, and
/// each constant of the comparison is an instruction of its own.</para>
/// <para>Shifts that go back by less than they came leave a widened number times a power of two, which is one instruction on Arm64.</para>
/// </remarks>
internal sealed class Widenings(Function function) : FunctionRewriting(function)
{
    private const ulong Half = 1UL << 31, Range = 1UL << 32;

    public static void Run(Function function)
    {
        if (function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => Asked(instruction) is not null || Shifted(instruction) is not null)))
        {
            new Widenings(function).Run();
        }
    }

    private void Run() => ReplaceEach((instruction, code) =>
    {
        if (Asked(instruction) is var (asked, fits))
        {
            var number = Now(asked);
            return Append(code, new ICmpInst
            {
                Type = instruction.Type,
                Op = Opcode.ICmp,
                Predicate = fits ? IntPredicate.Eq : IntPredicate.Ne,
                Operands = [number, Widened(code, number, 32)],
            });
        }

        if (Shifted(instruction) is var (shifted, bits, left))
        {
            var widened = Widened(code, Now(shifted), bits);
            return left == 0
                ? widened
                : Append(code, new Instruction { Type = instruction.Type, Op = Opcode.Shl, Operands = [widened, new ConstantInt { Type = instruction.Type, Value = (ulong)left }] });
        }

        return null;
    });

    private static Instruction Widened(List<Instruction> code, Value number, int bits)
    {
        var type = new IntType { Bits = bits, Size = bits / 8, StoreSize = bits / 8, Align = bits / 8 };
        var lower = Append(code, new Instruction { Type = type, Op = Opcode.Trunc, Operands = [number] });
        return Append(code, new Instruction { Type = number.Type, Op = Opcode.SExt, Operands = [lower] });
    }

    /// <summary>The number whose lower bits two shifts widen, how many bits those are, and by how many the widened number is shifted to the left.</summary>
    private static (Value Number, int Bits, int Left)? Shifted(Instruction instruction) =>
        instruction is
        {
            Op: Opcode.AShr,
            Type: IntType { Bits: (32 or 64) and var width },
            Operands: [Instruction { Op: Opcode.Shl, Operands: [Instruction or Argument, ConstantInt { ZExtValue: var up }] } shift, ConstantInt { ZExtValue: var down }],
        } &&
        down <= up && up < (ulong)width && width - (int)up is (8 or 16 or 32) and var bits
            ? (shift.Operands[0], bits, (int)(up - down))
            : null;

    /// <summary>The number that a comparison asks for whether it is one of 32 bits, and whether it is true for one that is.</summary>
    private static (Value Number, bool Fits)? Asked(Instruction instruction) =>
        instruction is ICmpInst
        {
            Predicate: var predicate and (IntPredicate.Ult or IntPredicate.Ugt),
            Operands: [Instruction { Op: Opcode.Add, Type: IntType { Bits: 64 }, Operands: [Instruction or Argument, ConstantInt { ZExtValue: var moved }] } sum, ConstantInt { ZExtValue: var limit }],
        }
            ? (predicate, moved, limit) switch
            {
                (IntPredicate.Ult, Half, Range) or (IntPredicate.Ugt, unchecked(0 - Half), unchecked(0 - Range - 1)) => (sum.Operands[0], true),
                (IntPredicate.Ugt, Half, Range - 1) or (IntPredicate.Ult, unchecked(0 - Half), unchecked(0 - Range)) => (sum.Operands[0], false),
                _ => null,
            }
            : null;
}
