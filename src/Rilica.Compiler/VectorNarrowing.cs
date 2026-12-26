using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Takes out what the vectors of a loop were given only because of how it was written, before a function is lowered: elements
/// that are widened for a subtraction that stops at zero, and vectors that are turned round for a loop that goes down an array.
/// </summary>
/// <remarks>
/// <para>C computes with numbers of 32 bits, and a loop over a table of shorts, <c>*p = *p >= by ? *p - by : 0</c>, is one of
/// vectors twice as wide with a cut at the end. Where the loop goes down, clang turns each vector round when it is loaded and
/// again before it is stored. LLVM's back ends find that neither is needed; the JIT compiles what it is given.</para>
/// <para>This is done while the vectors are whole: what is wider than the widest there is becomes several in the
/// lowering, of which each has only a part of what is turned round.</para>
/// </remarks>
internal sealed class VectorNarrowing : FunctionRewriting
{
    private const string Subtraction = "usub.sat";

    /// <summary>How many instructions that follow each other are looked through.</summary>
    private const int Depth = 8;

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);

    private VectorNarrowing(Function function) : base(function)
    {
        foreach (var operand in Instructions.SelectMany(static instruction => instruction.Operands))
        {
            _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => IsReversal(i) || IsCutDifference(i))))
        {
            var narrowing = new VectorNarrowing(function);
            narrowing.ReplaceEach(narrowing.Replace);
        }
    }

    private Value? Replace(Instruction instruction, List<Instruction> code) =>
        IsCutDifference(instruction) ? Difference(instruction, code)
        : IsReversal(instruction) && IsReversed(instruction.Operands[0], 0) ? Reversed(instruction.Operands[0], code)
        : null;

    // ---- Elements that were widened ----

    /// <summary>
    /// Whether an instruction cuts the elements of a subtraction that stops at zero to 8 or 16 bits, where they are subtracted
    /// from numbers of so many bits that were widened.
    /// </summary>
    private static bool IsCutDifference(Instruction instruction) =>
        instruction is
        {
            Op: Opcode.Trunc,
            Type: VectorType { Element: IntType { Bits: (8 or 16) and var bits } },
            Operands: [CallInst { IntrinsicName: { } name, Operands: [Instruction { Op: Opcode.ZExt, Operands: [{ Type: VectorType { Element: IntType { Bits: var from } } }] }, _] }],
        } && from == bits && FunctionCompiler.BaseName(name) == Subtraction;

    /// <summary>
    /// The subtraction of the narrow numbers. What is subtracted may be more than they can be, and is then the most that they
    /// can: either gives zero.
    /// </summary>
    private CallInst Difference(Instruction cut, List<Instruction> code)
    {
        var type = (VectorType)cut.Type;
        var wide = (CallInst)cut.Operands[0];
        var amount = Now(wide.Operands[1]);
        var most = Number((VectorType)wide.Type, (1UL << FunctionCompiler.ElementBits(type.Element)) - 1);
        var limited = Call(code, "umin", (VectorType)wide.Type, amount, most);
        var narrow = Append(code, new Instruction { Type = type, Op = Opcode.Trunc, Operands = [limited] });
        return Call(code, Subtraction, type, ((Instruction)wide.Operands[0]).Operands[0], narrow);
    }

    // ---- Vectors that were turned round ----

    /// <summary>Whether an instruction puts the elements of a vector in the other order: the last one first.</summary>
    private static bool IsReversal(Value value) =>
        value is ShuffleVectorInst { Operands: [{ Type: VectorType { Count: > 1 and var count } }, _], Mask: var mask } && mask.Length == count &&
        !mask.Where((place, i) => place != count - 1 - i).Any();

    /// <summary>
    /// Whether a vector turned round is there already, or is as much to compute as the vector: from others of which that is
    /// so, and for nothing else.
    /// </summary>
    private bool IsReversed(Value value, int depth)
    {
        value = Now(value);
        return IsReversal(value) || IsSplat(value, depth) ||
            (depth < Depth && _uses.GetValueOrDefault(value) <= 1 && IsByElement(value) && Array.TrueForAll(((Instruction)value).Operands, operand => IsReversed(operand, depth + 1)));
    }

    /// <summary>A vector turned round, of which that is so (<see cref="IsReversed"/>).</summary>
    private Value Reversed(Value value, List<Instruction> code)
    {
        value = Now(value);
        if (IsReversal(value))
        {
            return Now(((Instruction)value).Operands[0]);
        }

        if (IsSplat(value, 0))
        {
            return value;
        }

        var operands = Array.ConvertAll(((Instruction)value).Operands, operand => Reversed(operand, code));
        return Append(code, value is CallInst call
            ? new CallInst { Type = call.Type, Op = call.Op, FunctionType = call.FunctionType, Callee = call.Callee, Operands = operands }
            : new Instruction { Type = value.Type, Op = ((Instruction)value).Op, Operands = operands });
    }

    /// <summary>Whether all elements of a vector are one number.</summary>
    private bool IsSplat(Value value, int depth)
    {
        value = Now(value);
        return FunctionCompiler.SplatConstant(value) is not null ||
            (value is ShuffleVectorInst { Mask: [>= 0 and var first, ..] mask } && Array.TrueForAll(mask, place => place == first)) ||
            (depth < Depth && IsByElement(value) && Array.TrueForAll(((Instruction)value).Operands, operand => IsSplat(operand, depth + 1)));
    }

    /// <summary>Whether each element of a vector is computed from those in the same place of others.</summary>
    private static bool IsByElement(Value value) => value.Type is VectorType && value switch
    {
        CallInst { IntrinsicName: { } name } =>
            FunctionCompiler.BaseName(name) is Subtraction or "uadd.sat" or "ssub.sat" or "sadd.sat" or "umin" or "umax" or "smin" or "smax",
        Instruction { Op: (>= Opcode.Add and <= Opcode.FNeg) or Opcode.Trunc or Opcode.ZExt or Opcode.SExt } => true,
        _ => false,
    };
}
