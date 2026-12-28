using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Has a function compute the constants that are made of an address in another way than by adding to it, before it is compiled: C code hides
/// a pointer so (<c>(uintptr_t)f ^ key</c>) or makes a hash of it, and only where the program runs is it known what that is.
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
                    if (user.Operands[operand] is ConstantExpr constant && Compute(constant) is { } value)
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

                if (user is CallInst { Callee: ConstantExpr function } call && Compute(function) is { } callee)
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
        Instruction? Compute(ConstantExpr constant)
        {
            if (program.TryEvaluate(constant, out _))
            {
                return null;
            }

            Value[] operands = [.. constant.Operands.Select(operand => (operand is ConstantExpr inner ? Compute(inner) : null) ?? (Value)operand)];
            Instruction? made = constant.Op switch
            {
                Opcode.ICmp => new ICmpInst { Op = constant.Op, Type = constant.Type, Predicate = constant.Predicate, Operands = operands },
                Opcode.GetElementPtr => new GetElementPtrInst { Op = constant.Op, Type = constant.Type, SourceElementType = constant.SourceElementType!, Operands = operands },
                (>= Opcode.Add and <= Opcode.Xor) or (>= Opcode.Trunc and <= Opcode.AddrSpaceCast) => new Instruction { Op = constant.Op, Type = constant.Type, Operands = operands },
                _ => null,
            };
            if (made is not null)
            {
                code.Add(made);
            }

            return made;
        }
    }
}
