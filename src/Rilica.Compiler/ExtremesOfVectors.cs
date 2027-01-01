using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Takes the least or the greatest of several numbers from vectors, before a function is compiled, where the block puts these numbers into vectors anyway for
/// something else that it computes from them.
/// </summary>
/// <remarks>
/// <para>
/// A filter for the edges of blocks in a video takes twelve points around one, computes how much each is to count in four vectors, and keeps the result between the
/// least and the greatest of them (AV1's CDEF). LLVM computes these two from the numbers one by one, since machine code has a choice without a jump
/// (<c>csel</c>, <c>cmov</c>). The JIT has only jumps for that in a loop (<c>optIfConversion</c>), and data decides them.
/// </para>
/// <para>Vectors are not made for this: to put numbers into one is as much work as to compare them.</para>
/// </remarks>
internal sealed class ExtremesOfVectors : FunctionRewriting
{
    // How many of the numbers have to be in vectors. What is one number of a whole vector takes a few instructions as well.
    private const int LeastHeld = 4;

    // Those whose value is only for another one of the same kind in the block, and so not needed by itself
    private readonly HashSet<Instruction> _inner = new(ReferenceEqualityComparer.Instance);

    // The vectors of the block up to here that are put together from numbers, each with them
    private readonly List<(Instruction Vector, HashSet<Value> Numbers)> _held = [];

    private ExtremesOfVectors(Function function) : base(function)
    {
        var uses = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                uses[operand] = uses.GetValueOrDefault(operand) + 1;
            }
        }

        _inner.UnionWith(
            from outer in Instructions
            let kind = KindOf(outer)
            where kind is not null
            from operand in outer.Operands.OfType<Instruction>()
            where KindOf(operand) == kind && operand.Parent == outer.Parent && uses[operand] == 1
            select operand);
    }

    public static void Run(Function function)
    {
        if (function.Blocks.Exists(static block => block.Instructions.Exists(IsOfNumbers) && block.Instructions.Count(static each => KindOf(each) is not null) >= LeastHeld - 1))
        {
            var extremes = new ExtremesOfVectors(function);
            extremes.ReplaceEach(extremes.Replace);
        }
    }

    private static string? KindOf(Instruction instruction)
    {
        string? kind = instruction is CallInst { IntrinsicName: { } name, Type: IntType { Bits: 32 } } ? FunctionCompiler.BaseName(name) : null;
        return kind is "smin" or "smax" or "umin" or "umax" ? kind : null;
    }

    private static bool IsOfNumbers(Instruction instruction) =>
        instruction is { Op: Opcode.InsertElement or Opcode.ShuffleVector, Type: VectorType { Count: 2 or 4, Element: IntType { Bits: 32 } } };

    private CallInst? Replace(Instruction instruction, List<Instruction> code)
    {
        if (_held is [var (first, _), ..] && first.Parent != instruction.Parent)
        {
            _held.Clear();
        }

        if (IsOfNumbers(instruction) && NumbersOf(instruction) is { } together)
        {
            _held.Add((instruction, together));
            return null;
        }

        if (_held.Count == 0 || KindOf(instruction) is not { } kind || _inner.Contains(instruction))
        {
            return null;
        }

        // Each of the numbers once, and of the vectors that hold only such numbers those that have the most of what is left
        var numbers = Compared(instruction, kind, out var before);
        var left = new HashSet<Value>(numbers, ReferenceEqualityComparer.Instance);
        var vectors = _held.FindAll(each => each.Numbers.IsSubsetOf(left));
        var taken = new List<Instruction>();
        for (int most = 4; most > 0; most--)
        {
            foreach (var (vector, held) in vectors.Where(each => each.Numbers.Count(left.Contains) == most))
            {
                taken.Add(vector);
                left.ExceptWith(held);
            }
        }

        if (numbers.Count - left.Count < LeastHeld)
        {
            return null;
        }

        before.ForEach(Drop);
        IRType number = instruction.Type;
        VectorType four = Aggregates.VectorOf(number, 4), two = Aggregates.VectorOf(number, 2);
        var ofFour = OfAll(four);
        if (OfAll(two) is { } pair)
        {
            var twice = Append(code, new ShuffleVectorInst { Type = four, Op = Opcode.ShuffleVector, Operands = [pair, new ConstantUndef { Type = two, IsPoison = true }], Mask = [0, 1, 0, 1] });
            ofFour = ofFour is null ? twice : Call(code, kind, four, ofFour, twice);
        }

        // (the others in the order in which they were compared)
        var result = Call(code, "vector.reduce." + kind, four, number, [ofFour!]);
        foreach (var other in numbers.Where(left.Contains))
        {
            result = CallNamed(code, $"llvm.{kind}.i32", number, result, other);
        }

        return result;

        Instruction? OfAll(VectorType type) => taken.Where(vector => ((VectorType)vector.Type).Count == type.Count).Aggregate((Instruction?)null, (one, other) => one is null ? other : Call(code, kind, type, one, other));
    }

    /// <summary>The numbers of which an instruction gives the least or the greatest, through all those <paramref name="before"/> it that are only for it.</summary>
    private List<Value> Compared(Instruction last, string kind, out List<Instruction> before)
    {
        before = [];
        var numbers = new List<Value>();
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var open = new Stack<Value>(last.Operands);
        while (open.TryPop(out var value))
        {
            if (value is Instruction inner && _inner.Contains(inner) && KindOf(inner) == kind)
            {
                before.Add(inner);
                foreach (var operand in inner.Operands)
                {
                    open.Push(operand);
                }
            }
            else if (seen.Add(value))
            {
                numbers.Add(value);
            }
        }

        return numbers;
    }

    /// <summary>The numbers that all elements of a vector are, if it is put together from them here: one after another, or one in all places.</summary>
    private static HashSet<Value>? NumbersOf(Instruction instruction)
    {
        if (instruction is ShuffleVectorInst shuffle)
        {
            return shuffle is { Operands: [Instruction { Op: Opcode.InsertElement, Operands: [_, var single, ConstantInt { IsZero: true }] }, _] } && Array.TrueForAll(shuffle.Mask, static place => place == 0)
                ? new(ReferenceEqualityComparer.Instance) { single }
                : null;
        }

        var numbers = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        int places = 0, all = (1 << ((VectorType)instruction.Type).Count) - 1;
        for (Value vector = instruction; places != all; vector = ((Instruction)vector).Operands[0])
        {
            // (a place that is set twice is only seen where a vector is put together from itself, in a block that nothing leads to)
            if (vector is not Instruction { Op: Opcode.InsertElement, Operands: [_, var number, ConstantInt { ZExtValue: < 4 and var place }] } || (places & (1 << (int)place)) != 0)
            {
                return null;
            }

            numbers.Add(number);
            places |= 1 << (int)place;
        }

        return numbers;
    }
}
