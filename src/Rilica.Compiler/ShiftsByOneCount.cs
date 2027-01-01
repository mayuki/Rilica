using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Prepares the count that all elements of a vector are shifted to the right by, before a function is compiled. Arm64 has no such shift but by a constant: it shifts to
/// the left by a count below 0 (<c>ushl</c>, <c>sshl</c>). The count is negated once, where it is computed.
/// </summary>
/// <remarks>
/// The JIT does not always take something as cheap as the negation out of a loop: not out of a block that only some rounds go through, for one
/// (<c>optIsProfitableToHoistTree</c>).
/// </remarks>
internal sealed class ShiftsByOneCount : FunctionRewriting
{
    internal const string Logical = VectorIdioms.Prefix + "lshr.one", Arithmetic = VectorIdioms.Prefix + "ashr.one";

    // By the count, what is negated of it
    private readonly Dictionary<Value, Instruction> _negated = new(ReferenceEqualityComparer.Instance);

    private ShiftsByOneCount(Function function) : base(function)
    {
        var counts = new HashSet<Value>(Instructions.Where(IsToTheRightByOne).Select(static shift => shift.Operands[1]), ReferenceEqualityComparer.Instance);
        foreach (var block in function.Blocks.Where(block => block.Instructions.Exists(counts.Contains)))
        {
            var code = new List<Instruction>(block.Instructions.Count + 1);
            foreach (var instruction in block.Instructions)
            {
                code.Add(instruction);
                if (counts.Contains(instruction))
                {
                    code.Add(_negated[instruction] = new Instruction
                    {
                        Type = instruction.Type,
                        Op = Opcode.Sub,
                        Operands = [new ConstantZero { Type = instruction.Type }, instruction],
                        Parent = block,
                        Location = instruction.Location,
                    });
                }
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(code);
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
        instruction is { Op: Opcode.LShr or Opcode.AShr, Type: VectorType { Element: IntType { Bits: 8 or 16 or 32 or 64 } }, Operands: [_, Instruction count] } && FunctionCompiler.IsSplat(count);
}
