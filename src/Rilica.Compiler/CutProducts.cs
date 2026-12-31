using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Products of fixed-point numbers in a loop, <c>(int)(((long)a * b) >> 16)</c> where <c>b</c> is the same all through the loop: on
/// Arm64 the upper half of one product.
/// </summary>
/// <remarks>
/// <para>C code for speech and sound computes so where it does without floating point (<c>silk_SMULWB</c> in Opus). Arm64 has an
/// instruction that multiplies two numbers of 32 bits and gives 64 (<c>smull</c>), and the JIT uses it where both are widened
/// in the product itself. It takes the widening of what does not change out of the loop, and nothing in CIL keeps it from that.
/// What is left is a widening, a product of 64 bits, and a shift, each of which waits for the one before, and in a filter
/// the next product waits for them.</para>
/// <para>If both factors together are higher by the 64 bits less those that are cut off, what is asked for is the upper half of
/// their product (<c>smulh</c>). <c>b</c> is shifted once, where it is computed, and <c>a</c> by the instruction that widens
/// it.</para>
/// </remarks>
internal sealed class CutProducts
{
    /// <summary>A number of 32 bits by what <see cref="Factor"/> gives, without so many of the lower bits.</summary>
    internal const string Product = "rilica.product.cut";

    /// <summary>What such a product takes for a factor of 32 bits that has been widened.</summary>
    internal const string Factor = "rilica.product.cut.factor";

    /// <summary>How many bits may be cut off: the factors are shifted by 64 bits less these, and have room for 32 each.</summary>
    private const int MostBits = 32;

    private readonly Function _function;
    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(Value Factor, ulong Bits), Instruction> _factors = [];
    private readonly Dictionary<Value, Value> _products = new(ReferenceEqualityComparer.Instance);
    private readonly PointerType _pointer = new() { Bits = 64 };

    private CutProducts(Function function) => _function = function;

    public static void Run(FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (function.Blocks.Exists(static block => block.Instructions.Exists(static i => FactorsOf(i) is not null)))
        {
            new CutProducts(function).Run(flow.Dominators);
        }
    }

    private void Run(Dominators dominators)
    {
        foreach (var operand in _function.Blocks.SelectMany(static block => block.Instructions).SelectMany(static instruction => instruction.Operands))
        {
            _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
        }

        var innermost = new IReadOnlySet<int>?[_function.Blocks.Count];
        foreach (var blocks in dominators.Loops().Select(static loop => loop.Blocks).OrderByDescending(static blocks => blocks.Count))
        {
            foreach (int block in blocks)
            {
                innermost[block] = blocks;
            }
        }

        foreach (var block in _function.Blocks)
        {
            if (innermost[block.Index] is not { } loop)
            {
                continue;
            }

            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];
                if (FactorsOf(instruction) is not var (left, right, bits) || !IsOnlyFor(instruction))
                {
                    continue;
                }

                var (narrow, factor) = Changes(left) && !Changes(right) ? (left, right) : (right, left);
                if (Changes(narrow) && !Changes(factor) && IsWidenedApart(narrow))
                {
                    var product = Call(Product, instruction.Type, [narrow.Operands[0], FactorOnce(factor, bits), bits], instruction);
                    block.Instructions[i] = product;
                    _products[instruction] = product;
                }
            }

            bool Changes(Instruction factor) => loop.Contains(factor.Parent.Index);
        }

        if (_products.Count > 0)
        {
            foreach (var user in _function.Blocks.SelectMany(static block => block.Instructions))
            {
                if (Array.Exists(user.Operands, _products.ContainsKey))
                {
                    user.Operands = Array.ConvertAll(user.Operands, operand => _products.GetValueOrDefault(operand, operand));
                }
            }
        }
    }

    /// <summary>What an instruction multiplies so, both numbers of 32 bits that are widened with their sign, and what it cuts off.</summary>
    private static (Instruction Left, Instruction Right, ConstantInt Bits)? FactorsOf(Instruction instruction) =>
        instruction is
        {
            Op: Opcode.Trunc,
            Type: IntType { Bits: 32 },
            Operands:
            [
                Instruction
                {
                    Op: Opcode.LShr or Opcode.AShr,
                    Operands: [Instruction { Op: Opcode.Mul, Type: IntType { Bits: 64 }, Operands: [Instruction left, Instruction right] }, ConstantInt { ZExtValue: > 0 and <= MostBits } bits],
                },
            ],
        } && IsWidened(left) && IsWidened(right) ? (left, right, bits) : null;

    private static bool IsWidened(Instruction factor) => factor switch
    {
        { Op: Opcode.SExt, Operands: [{ Type: IntType { Bits: <= 32 } }] } => true,
        { Op: Opcode.AShr, Type: IntType { Bits: 64 }, Operands: [_, ConstantInt { ZExtValue: >= 32 and < 64 }] } => true,
        _ => false,
    };

    /// <summary>Whether the whole product and what is left of it have no other use.</summary>
    private bool IsOnlyFor(Instruction instruction) =>
        _uses[instruction.Operands[0]] == 1 && _uses[((Instruction)instruction.Operands[0]).Operands[0]] == 1;

    /// <summary>Whether a number of 32 bits is widened by an instruction of its own. (A load that has no other use does it.)</summary>
    private bool IsWidenedApart(Instruction factor) =>
        factor is { Op: Opcode.SExt, Operands: [{ Type: IntType { Bits: 32 } } narrow] } && !(narrow is LoadInst && _uses[narrow] == 1);

    /// <summary>What the products take for a factor, computed once, right after it.</summary>
    private Instruction FactorOnce(Instruction factor, ConstantInt bits)
    {
        if (!_factors.TryGetValue((factor, bits.ZExtValue), out var made))
        {
            _factors[(factor, bits.ZExtValue)] = made = Call(Factor, factor.Type, [factor, bits], factor);
            factor.Parent.Instructions.Insert(factor.Parent.Instructions.IndexOf(factor) + 1, made);
        }

        return made;
    }

    private CallInst Call(string name, IRType type, Value[] operands, Instruction at)
    {
        var signature = new FunctionType { Return = type, Params = [.. operands.Select(static operand => operand.Type)] };
        return new CallInst
        {
            Type = type,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = _pointer, Name = "llvm." + name, FunctionType = signature, Linkage = Linkage.External },
            Operands = operands,
            Parent = at.Parent,
            Location = at.Location,
        };
    }
}
