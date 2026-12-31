using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// What the passes have in common that put other instructions in the place of some of a function's before it is compiled:
/// which value stands for which, and what is not needed any more when all are replaced.
/// </summary>
internal abstract class FunctionRewriting(Function function)
{
    private readonly Dictionary<Value, Value> _replaced = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _dropped = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _kept = new(ReferenceEqualityComparer.Instance);

    protected Function Function => function;

    protected IEnumerable<Instruction> Instructions => function.Blocks.SelectMany(static block => block.Instructions);

    /// <summary>The value that stands for one: another, or itself.</summary>
    protected Value Now(Value value) => _replaced.TryGetValue(value, out var now) ? now : value;

    /// <summary>
    /// Takes an instruction out in the end that has an effect or reads memory: what is made in front of it does that, and
    /// nothing takes its value then.
    /// </summary>
    protected void Drop(Instruction instruction) => _dropped.Add(instruction);

    /// <summary>Leaves an instruction as it is, with what is made in front of it for others.</summary>
    protected void Keep(Instruction instruction) => _kept.Add(instruction);

    /// <summary>
    /// Looks at each instruction in turn, puts what is made for one in front of it, and has everything take the new values
    /// in the end. Until then the function's instructions have the operands that they had. What an instruction takes was
    /// looked at before it, whatever order the blocks are written in, but for what a phi takes from further on.
    /// </summary>
    protected void ReplaceEach(Func<Instruction, List<Instruction>, Value?> replacement)
    {
        var code = new List<Instruction>();
        foreach (var block in InOrder())
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];
                code.Clear();
                if (replacement(instruction, code) is { } value)
                {
                    _replaced[instruction] = value;
                }
                else if (!_dropped.Contains(instruction) && !_kept.Contains(instruction))
                {
                    continue;
                }

                foreach (var made in code)
                {
                    (made.Parent, made.Location) = (block, instruction.Location);
                }

                block.Instructions.InsertRange(i, code);
                i += code.Count;
            }
        }

        if (_replaced.Count == 0 && _dropped.Count == 0)
        {
            return;
        }

        Predicate<Instruction> dropped = _dropped.Contains;
        Predicate<Value> replaced = _replaced.ContainsKey;
        Converter<Value, Value> convert = Now;
        foreach (var block in function.Blocks)
        {
            block.Instructions.RemoveAll(dropped);
        }

        foreach (var instruction in Instructions)
        {
            if (Array.Exists(instruction.Operands, replaced))
            {
                instruction.Operands = Array.ConvertAll(instruction.Operands, convert);
            }

            if (instruction is CallInst call)
            {
                call.Callee = Now(call.Callee);
            }
        }

        foreach (var block in function.Blocks)
        {
            block.Instructions.RemoveAll(replaced);
        }

        DropUnused();
    }

    /// <summary>The blocks, each after all that every way to it leads through, and in the end those that nothing leads to.</summary>
    private IEnumerable<BasicBlock> InOrder()
    {
        if (function.Blocks.Count <= 2)
        {
            return function.Blocks;
        }

        var order = new Dominators(function).Order;
        return order.Count == function.Blocks.Count
            ? order.Select(block => function.Blocks[block])
            : order.Select(block => function.Blocks[block]).Union(function.Blocks);
    }

    /// <summary>Takes out what only computes a vector that nothing takes any more, or a number of one, with what that alone was computed from.</summary>
    private void DropUnused()
    {
        var used = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        for (bool isDone = false; !isDone;)
        {
            used.Clear();
            foreach (var instruction in Instructions)
            {
                foreach (var operand in instruction.Operands)
                {
                    if (operand is Instruction)
                    {
                        used.Add(operand);
                    }
                }

                if (instruction is CallInst { Callee: Instruction callee })
                {
                    used.Add(callee);
                }
            }

            isDone = true;
            foreach (var block in function.Blocks)
            {
                isDone &= block.Instructions.RemoveAll(i => IsOfVectors(i) && !used.Contains(i) && IsForItsValue(i)) == 0;
            }
        }

        // (a number too that is only what a vector has)
        static bool IsOfVectors(Instruction instruction) =>
            instruction.Type is VectorType || instruction is { Op: Opcode.BitCast or Opcode.ExtractElement, Operands: [{ Type: VectorType }, ..] };

        static bool IsForItsValue(Instruction instruction) => instruction switch
        {
            CallInst { IntrinsicName: { } name } => FunctionCompiler.IntrinsicEffects(name) == FunctionCompiler.Effects.None,
            _ => instruction.Op is (>= Opcode.Add and <= Opcode.FNeg) or (>= Opcode.Trunc and <= Opcode.FCmp) or Opcode.Select or Opcode.InsertElement
                or Opcode.ExtractElement or Opcode.ShuffleVector or Opcode.Freeze,
        };
    }

    protected static T Append<T>(List<Instruction> code, T instruction) where T : Instruction
    {
        code.Add(instruction);
        return instruction;
    }

    protected static ConstantAggregate Number(VectorType type, ulong number) => new()
    {
        Type = type,
        Elements = [.. Enumerable.Repeat(new ConstantInt { Type = type.Element, Value = number }, type.Count)],
    };

    /// <summary>A call of an intrinsic on vectors, LLVM's or one that only the function compiler knows (<see cref="VectorIdioms"/>).</summary>
    protected CallInst Call(List<Instruction> code, string name, VectorType type, params Value[] operands) => Call(code, name, type, type, operands);

    /// <summary>The same with a result of another type than that of the vectors that it is for.</summary>
    protected CallInst Call(List<Instruction> code, string name, VectorType type, IRType result, Value[] operands) =>
        CallNamed(code, $"llvm.{name}.v{type.Count}{(type.Element is FloatType ? 'f' : 'i')}{FunctionCompiler.ElementBits(type.Element)}", result, operands);

    /// <summary>A call of an intrinsic by its whole name.</summary>
    protected CallInst CallNamed(List<Instruction> code, string name, IRType result, params Value[] operands)
    {
        operands = Array.ConvertAll(operands, Now);
        var signature = new FunctionType { Return = result, Params = Array.ConvertAll(operands, static operand => operand.Type) };
        return Append(code, new CallInst
        {
            Type = result,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function
            {
                Type = function.Parent.PointerType,
                Name = name,
                FunctionType = signature,
                Linkage = Linkage.External,
            },
            Operands = operands,
        });
    }

    /// <summary>An integer of 16, 32 or 64 bits with its bytes the other way round.</summary>
    protected CallInst SwapBytes(List<Instruction> code, Value number) => CallNamed(code, $"llvm.bswap.i{number.Type.IntegerBits}", number.Type, number);
}
