using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes both ways of a condition that takes a digit out of a number, and chooses between them without a jump, before a function is
/// compiled: <c>if (code &lt; bound) { range = bound; p += (2048 - p) >> 5; } else { range -= bound; code -= bound; p -= p >> 5; }</c>.
/// </summary>
/// <remarks>
/// <para>A decoder of arithmetic codes (LZMA's) goes one of two ways for each bit, and the better the compression was, the less can the way be
/// foreseen. A jump that is predicted wrongly takes as long as fifty instructions. LLVM's back ends compute both ways and choose by
/// <c>csel</c> or <c>cmov</c> (<c>EarlyIfConversion</c>) where they take that for shorter. The JIT has neither instruction in a loop
/// (<see cref="ChoicesWithoutJumps"/>), and arithmetic in its place costs more than a jump that is predicted well.</para>
/// <para>So it is done only where the code says itself that it is such a decoder: on one of the ways the number is taken from that it was compared
/// with, which is how a digit is found, and how likely the digit is goes up on one way and down on the other. The first alone is
/// not enough: <c>if (at &gt;= size) { at -= size; … }</c> goes one way nearly always, and a loop that has it would take longer.</para>
/// </remarks>
internal sealed class DigitsWithoutJumps
{
    /// <summary>How many instructions both ways may have together, and how many values may come out of them.</summary>
    private const int MostInstructions = 14, MostValues = 5;

    /// <summary>From how much more often one way is taken than the other, where the program says so, a jump is the shorter one.</summary>
    private const uint MostOften = 8;

    private static readonly IntType s_long = FunctionLowering.IntegerOf(64);

    private readonly Function _function;
    private readonly Dictionary<Value, Value> _replaced = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<BasicBlock> _gone = new(ReferenceEqualityComparer.Instance);

    // How many ways lead to a block
    private readonly Dictionary<BasicBlock, int> _ways = new(ReferenceEqualityComparer.Instance);

    private DigitsWithoutJumps(Function function) => _function = function;

    public static void Run(ModuleCompiler module, FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (!module.UsesHostAddresses || !function.Blocks.Exists(static block => ChoiceAt(block) is not null))
        {
            return;
        }

        BasicBlock[] inLoops = [.. flow.Dominators.Loops().SelectMany(static loop => loop.Blocks).Distinct().Order().Select(block => function.Blocks[block])];
        if (inLoops.Length > 0)
        {
            new DigitsWithoutJumps(function).Run(inLoops);
        }
    }

    private void Run(BasicBlock[] inLoops)
    {
        foreach (var block in _function.Blocks)
        {
            foreach (var successor in Dominators.SuccessorsOf(block.Terminator))
            {
                _ways[successor] = _ways.GetValueOrDefault(successor) + 1;
            }
        }

        // (a block that has taken in where the ways meet may end in the next such condition)
        foreach (var block in inLoops)
        {
            while (!_gone.Contains(block) && ChoiceAt(block) is { } choice && TryReplace(block, choice))
            {
            }
        }

        if (_replaced.Count == 0)
        {
            return;
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                instruction.Operands = Array.ConvertAll(instruction.Operands, Now);
                if (instruction is CallInst call)
                {
                    call.Callee = Now(call.Callee);
                }
            }
        }
    }

    private Value Now(Value value)
    {
        while (_replaced.TryGetValue(value, out var now))
        {
            value = now;
        }

        return value;
    }

    /// <summary>A number and what it is compared with, the ways where it is less and where it is not, the block where they meet, and what comes out there.</summary>
    private readonly record struct Choice(Value Number, Value Bound, bool IsSigned, BasicBlock Less, BasicBlock Other, BasicBlock End, PhiInst[] Values);

    private static Choice? ChoiceAt(BasicBlock block)
    {
        if (block.Terminator is not BranchInst { TrueTarget: var then, FalseTarget: { } otherwise, Operands: [ICmpInst { Operands: [var left, var right], Predicate: var predicate }] } branch ||
            left.Type is not IntType { Bits: 8 or 16 or 32 } || predicate is IntPredicate.Eq or IntPredicate.Ne || then == otherwise ||
            then.Terminator is not BranchInst { FalseTarget: null, TrueTarget: var end } || otherwise.Terminator is not BranchInst { FalseTarget: null, TrueTarget: var same } ||
            (Math.Max(branch.TrueWeight, branch.FalseWeight) is > 0 and var often && often / MostOften >= Math.Min(branch.TrueWeight, branch.FalseWeight)) ||
            same != end || end == block || end.Instructions is not [PhiInst, PhiInst, ..] || then.Instructions.Count + otherwise.Instructions.Count > MostInstructions + 2)
        {
            return null;
        }

        // (a > b is b < a, a >= b is not a < b, and a <= b not b < a)
        if (predicate is IntPredicate.Ugt or IntPredicate.Sgt or IntPredicate.Ule or IntPredicate.Sle)
        {
            (left, right) = (right, left);
        }

        if (predicate is IntPredicate.Uge or IntPredicate.Sge or IntPredicate.Ule or IntPredicate.Sle)
        {
            (then, otherwise) = (otherwise, then);
        }

        PhiInst[] values = [.. end.Instructions.TakeWhile(static each => each is PhiInst).Cast<PhiInst>()];
        return values.Length <= MostValues && Array.TrueForAll(values, static value => value is { Type: IntType { Bits: 8 or 16 or 32 or 64 }, IncomingBlocks.Length: 2 }) &&
            Array.Exists(values, value => From(value, then) == left && From(value, otherwise) is Instruction { Op: Opcode.Sub, Operands: [var number, var taken] } && number == left && taken == right) &&
            Array.Exists(values, value => LikelihoodOf(From(value, then), From(value, otherwise)) is not null) &&
            then.Instructions.TrueForAll(IsCheap) && otherwise.Instructions.TrueForAll(IsCheap)
            ? new(left, right, predicate is IntPredicate.Slt or IntPredicate.Sle or IntPredicate.Sgt or IntPredicate.Sge, then, otherwise, end, values)
            : null;

        static bool IsCheap(Instruction instruction) => instruction.IsTerminator || (instruction.Type is IntType { Bits: <= 64 } &&
            instruction.Op is Opcode.Add or Opcode.Sub or Opcode.And or Opcode.Or or Opcode.Xor or Opcode.Shl or Opcode.LShr or Opcode.AShr or Opcode.Trunc or Opcode.ZExt or Opcode.SExt);
    }

    /// <summary>
    /// How likely a digit is, which goes a part of the way to one end or to the other: <c>p + ((end - p) >> n)</c> and <c>p - (p >> n)</c>, of 16 bits.
    /// </summary>
    private static (Instruction Widened, int Shift, long End)? LikelihoodOf(Value one, Value two) =>
        two is Instruction { Op: Opcode.Sub, Type: IntType { Bits: 16 }, Operands: [var number, Instruction { Op: Opcode.LShr, Operands: [var down, ConstantInt { ZExtValue: <= 11 } by] }] } && down == number &&
        one is Instruction { Op: Opcode.Add, Operands: [var same, Instruction { Op: Opcode.Trunc, Operands: [Instruction { Op: Opcode.LShr or Opcode.AShr, Type: IntType { Bits: 32 }, Operands: [Instruction { Op: Opcode.Sub, Operands: [ConstantInt end, Instruction { Op: Opcode.ZExt, Operands: [var narrow] } widened] }, ConstantInt too] }] }] } &&
        same == number && narrow == number && by.ZExtValue == too.ZExtValue
            ? (widened, (int)by.ZExtValue, end.SExtValue) : null;

    /// <summary>What a phi of two is on one of the ways to it.</summary>
    private static Value From(PhiInst value, BasicBlock way) => value.Operands[value.IncomingBlocks[0] == way ? 0 : 1];

    /// <summary>Has a block compute both ways and go on with where they meet.</summary>
    private bool TryReplace(BasicBlock block, Choice choice)
    {
        var (number, bound, isSigned, less, other, end, values) = choice;
        if (_ways[less] != 1 || _ways[other] != 1 || _ways[end] != 2)
        {
            return false;
        }

        // Both ways are computed. What the one that is not taken comes to may be anything, as nothing is left of it.
        var code = block.Instructions;
        var location = code[^1].Location;
        code.RemoveAt(code.Count - 1);
        foreach (var way in (ReadOnlySpan<BasicBlock>)[less, other])
        {
            foreach (var instruction in way.Instructions)
            {
                if (!instruction.IsTerminator)
                {
                    instruction.Parent = block;
                    code.Add(instruction);
                }
            }
        }

        // All bits are set where the number is less
        var widening = isSigned ? Opcode.SExt : Opcode.ZExt;
        var mask = Make(Opcode.AShr, s_long, Make(Opcode.Sub, s_long, Make(widening, s_long, number), Make(widening, s_long, bound)), Of(63, s_long));
        var masks = new Dictionary<int, Value> { [64] = mask };
        foreach (var value in values)
        {
            var (one, two) = (From(value, less), From(value, other));
            _replaced[value] = one == two ? one : Chosen((IntType)value.Type, one, two);
        }

        foreach (var instruction in end.Instructions.Skip(values.Length))
        {
            instruction.Parent = block;
            code.Add(instruction);
        }

        foreach (var successor in Dominators.SuccessorsOf(block.Terminator))
        {
            foreach (var instruction in successor.Instructions)
            {
                if (instruction is not PhiInst phi)
                {
                    break;
                }

                phi.IncomingBlocks = Array.ConvertAll(phi.IncomingBlocks, from => from == end ? block : from);
            }
        }

        foreach (var gone in (ReadOnlySpan<BasicBlock>)[less, other, end])
        {
            _gone.Add(gone);
            _function.RemoveBlock(gone);
        }

        return true;

        // The first of two values where the number is less, and else the second: where they are known to be a number apart, that is added or not.
        // (a & ~b is one instruction, as a - (b << 1) is on Arm64.)
        Value Chosen(IntType type, Value one, Value two)
        {
            var bits = Bits(type.Bits);
            switch (one, two)
            {
                case (ConstantInt first, ConstantInt second):
                    return Make(Opcode.Add, type, two, Make(Opcode.And, type, Of(unchecked(first.SExtValue - second.SExtValue), type), bits));
                case (Instruction { Op: Opcode.Shl, Operands: [_, ConstantInt { ZExtValue: > 0 and < 64 }] }, Instruction { Op: Opcode.Or or Opcode.Add, Operands: [var from, ConstantInt { ZExtValue: 1 } digit] }) when from == one:
                    return Make(Opcode.Add, type, Make(Opcode.Add, type, one, bits), digit);
                case (_, Instruction { Op: Opcode.Add or Opcode.Sub, Operands: [var from, var by] } sum) when from == one:
                    return Make(sum.Op, type, one, Make(Opcode.And, type, by, Not(type, bits)));
                case (Instruction { Op: Opcode.Add or Opcode.Sub, Operands: [var from, var by] } sum, _) when from == two:
                    return Make(sum.Op, type, two, Make(Opcode.And, type, by, bits));
                case (_, Instruction { Op: Opcode.Sub, Operands: [var from, var by] }) when by == one:
                    return Make(Opcode.Add, type, one, Make(Opcode.And, type, Make(Opcode.Sub, type, from, Make(Opcode.Shl, type, one, Of(1, type))), Not(type, bits)));
                default:
                    return LikelihoodOf(one, two) is var (widened, shift, end)
                        ? Likelihood(type, widened, shift, end)
                        : Make(Opcode.Add, type, two, Make(Opcode.And, type, Make(Opcode.Sub, type, one, two), bits));
            }
        }

        // p + ((end - p) >> n) is p - ((p - end + (1 << n) - 1) >> n): what is taken from p is rounded up where what was added was rounded down
        Instruction Likelihood(IntType type, Instruction widened, int shift, long end)
        {
            var wide = (IntType)widened.Type;
            var moved = Make(Opcode.Add, wide, widened, Make(Opcode.And, wide, Bits(32), Of((1L << shift) - 1 - end, wide)));
            return Make(Opcode.Trunc, type, Make(Opcode.Sub, wide, widened, Make(Opcode.AShr, wide, moved, Of(shift, wide))));
        }

        Value Bits(int bits) => masks.TryGetValue(bits, out var known) ? known : masks[bits] = Make(Opcode.Trunc, FunctionLowering.IntegerOf(bits), mask);

        Value Not(IntType type, Value value) => Make(Opcode.Xor, type, value, Of(-1, type));

        Instruction Make(Opcode operation, IRType type, params Value[] operands)
        {
            var made = new Instruction { Type = type, Op = operation, Operands = operands, Parent = block, Location = location };
            code.Add(made);
            return made;
        }
    }

    private static ConstantInt Of(long number, IntType type) => new() { Type = type, Value = type.Bits == 64 ? unchecked((ulong)number) : unchecked((ulong)number) & ((1UL << type.Bits) - 1) };
}
