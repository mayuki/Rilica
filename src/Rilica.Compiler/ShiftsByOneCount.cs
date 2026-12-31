using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Prepares the count that all elements of a vector are shifted to the right by, before a function is compiled. Arm64 has no such shift but by a constant: it shifts to
/// the left by a count below 0 (<c>ushl</c>, <c>sshl</c>). The count is negated once, where it is computed.
/// </summary>
/// <remarks>
/// The JIT does not take the negation out of a loop, since it does that only with what is more than one instruction.
/// </remarks>
internal sealed class ShiftsByOneCount : FunctionRewriting
{
    internal const string Logical = VectorIdioms.Prefix + "lshr.one", Arithmetic = VectorIdioms.Prefix + "ashr.one";

    // By the count, what is negated of it
    private readonly Dictionary<Value, Instruction> _negated = new(ReferenceEqualityComparer.Instance);

    private ShiftsByOneCount(Function function) : base(function)
    {
        foreach (var shift in Instructions.Where(IsToTheRightByOne).ToList())
        {
            var count = (Instruction)shift.Operands[1];
            if (!_negated.ContainsKey(count))
            {
                var code = count.Parent.Instructions;
                var negated = new Instruction
                {
                    Type = count.Type,
                    Op = Opcode.Sub,
                    Operands = [new ConstantZero { Type = count.Type }, count],
                    Parent = count.Parent,
                    Location = count.Location,
                };
                code.Insert(code.IndexOf(count) + 1, negated);
                _negated[count] = negated;
            }
        }
    }

    public static void Run(Function function)
    {
        if (function.Blocks.Exists(static block => block.Instructions.Exists(IsToTheRightByOne)))
        {
            var shifts = new ShiftsByOneCount(function);
            shifts.ReplaceEach(shifts.Replace);
        }
    }

    private CallInst? Replace(Instruction shift, List<Instruction> code) => IsToTheRightByOne(shift)
        ? Call(code, shift.Op == Opcode.LShr ? Logical : Arithmetic, (VectorType)shift.Type, shift.Operands[0], shift.Operands[1], _negated[shift.Operands[1]])
        : null;

    private static bool IsToTheRightByOne(Instruction instruction) =>
        instruction is { Op: Opcode.LShr or Opcode.AShr, Type: VectorType { Element: IntType { Bits: (8 or 16 or 32 or 64) and var bits } } type, Operands: [_, Instruction count] } &&
        bits * type.Count <= 128 && FunctionCompiler.IsSplat(count);
}
