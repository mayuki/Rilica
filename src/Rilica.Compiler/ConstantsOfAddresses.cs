using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Has a function compute the constants that are made of an address in another way than by adding to it, before it is compiled: C code hides
/// a pointer so (<c>(uintptr_t)f ^ key</c>) or makes a hash of it, and only where the program runs is it known what that is. Such a constant
/// may be an element of a structure, an array or a vector: the others stay a constant, into which it is put.
/// </summary>
/// <remarks>With addresses of the host only. What is one address and a number stays a constant, as LLVM has it.</remarks>
internal static class ConstantsOfAddresses
{
    public static void Run(LinkedProgram program, Function of)
    {
        var code = new List<Instruction>();
        foreach (var block in of.Blocks)
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var user = block.Instructions[i];
                for (int operand = 0; operand < user.Operands.Length; operand++)
                {
                    if (user is PhiInst { IncomingBlocks: var sources } && Array.IndexOf(sources, sources[operand]) is var first && first < operand)
                    {
                        // (two ways from one block, as two cases of a `switch` have them, bring one value)
                        user.Operands[operand] = user.Operands[first];
                    }
                    else if (user.Operands[operand] is Constant constant && Compute(constant) is { } value)
                    {
                        user.Operands = [.. user.Operands];
                        user.Operands[operand] = value;
                        if (user is PhiInst phi)
                        {
                            // (it is there at the end of the block that it comes from)
                            var from = phi.IncomingBlocks[operand];
                            Insert(from, from.Instructions.Count - 1, user);
                        }
                    }
                }

                if (user is CallInst { Callee: ConstantExpr function } call && ComputeExpression(function) is { } callee)
                {
                    call.Callee = callee;
                }

                i += Insert(block, i, user);
            }
        }

        // Puts what was made for an instruction into a block, and returns how much that was
        int Insert(BasicBlock block, int at, Instruction user)
        {
            foreach (var made in code)
            {
                (made.Parent, made.Location) = (block, user.Location);
            }

            block.Instructions.InsertRange(at, code);
            int count = code.Count;
            code.Clear();
            return count;
        }

        // The instruction that computes a constant, behind those for what it takes, or null for one that stays
        Instruction? Compute(Constant constant) => constant switch
        {
            ConstantExpr expression => ComputeExpression(expression),
            ConstantAggregate aggregate => ComputeElements(aggregate),
            _ => null,
        };

        Instruction? ComputeExpression(ConstantExpr constant)
        {
            if (program.TryEvaluate(constant, out _))
            {
                return null;
            }

            Value[] operands = [.. constant.Operands.Select(operand => Compute(operand) ?? (Value)operand)];
            return Made(constant.Op switch
            {
                Opcode.ICmp => new ICmpInst { Op = constant.Op, Type = constant.Type, Predicate = constant.Predicate, Operands = operands },
                Opcode.GetElementPtr => new GetElementPtrInst { Op = constant.Op, Type = constant.Type, SourceElementType = constant.SourceElementType!, Operands = operands },
                (>= Opcode.Add and <= Opcode.Xor) or (>= Opcode.Trunc and <= Opcode.AddrSpaceCast) => new Instruction { Op = constant.Op, Type = constant.Type, Operands = operands },
                _ => null,
            });
        }

        Instruction? ComputeElements(ConstantAggregate constant)
        {
            bool isVector = constant.Type is VectorType;
            Value?[] computed = [.. constant.Elements.Select(element => Compute(element) ?? (isVector && !IsInAVector(element) ? (Value)element : null))];
            if (!Array.Exists(computed, static value => value is not null))
            {
                return null;
            }

            Value all = new ConstantAggregate
            {
                Type = constant.Type,
                Elements = [.. constant.Elements.Zip(computed, static (element, value) => value is null ? element : new ConstantUndef { Type = element.Type })],
            };
            for (int i = 0; i < computed.Length; i++)
            {
                if (computed[i] is { } value)
                {
                    all = Made(isVector
                        ? new Instruction { Op = Opcode.InsertElement, Type = constant.Type, Operands = [all, value, new ConstantInt { Type = new IntType { Bits = 32 }, Value = (UInt128)i }] }
                        : new InsertValueInst { Op = Opcode.InsertValue, Type = constant.Type, Operands = [all, value], Indices = [i] })!;
                }
            }

            return (Instruction)all;
        }

        // Whether a vector can have the element as a constant: to one, the place of the data is only added, and to all of its bits
        bool IsInAVector(Constant element) =>
            element is not ConstantExpr || !program.TryEvaluate(element, out var value) || (!value.IsLessAddress && (!value.IsAddress || element.Type.StoreSize == sizeof(ulong)));

        Instruction? Made(Instruction? instruction)
        {
            if (instruction is not null)
            {
                code.Add(instruction);
            }

            return instruction;
        }
    }
}
