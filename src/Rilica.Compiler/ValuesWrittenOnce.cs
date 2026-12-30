using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Gives a value that several ways choose before a loop, and that the loop uses, a local that is written at one place.
/// </summary>
/// <remarks>
/// <para>A phi is a local that each way to its block writes. Where the JIT has no register for it all the time, a local with one
/// definition is stored in the frame once, where it is defined (<c>lvSpillAtSingleDef</c>, <c>LinearScan::spillInterval</c> in lsra.cpp).
/// One with several is stored each time it loses its register, for the JIT does not note that the frame still has the value. In a loop
/// that is once each turn.</para>
/// <para>So the block of the phi copies it, and everything uses the copy. That is a move, once, outside of all loops. A phi of a loop is
/// left as it is: its copy would be a move and a store each turn (with copies there too xz ran 4% more instructions).</para>
/// </remarks>
internal sealed class ValuesWrittenOnce
{
    private readonly Function _function;

    private readonly Dictionary<Value, Value> _copies = new(ReferenceEqualityComparer.Instance);

    private ValuesWrittenOnce(Function function) => _function = function;

    /// <summary>Makes the copies, and returns them, for methods whose values turn out to share locals: there they are of no use.</summary>
    public static ValuesWrittenOnce? Run(Function function) => Run(new FunctionControlFlow(function));

    public static ValuesWrittenOnce? Run(FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (!function.Blocks.Exists(static block => block.Instructions[0] is PhiInst && block.Index > 0))
        {
            return null;
        }

        var inLoops = new HashSet<int>();
        foreach (var (_, _, blocks) in flow.Dominators.Loops())
        {
            inLoops.UnionWith(blocks);
        }

        var copies = new ValuesWrittenOnce(function);
        foreach (int index in inLoops)
        {
            foreach (var instruction in function.Blocks[index].Instructions)
            {
                foreach (var operand in instruction is PhiInst ? [] : instruction.Operands)
                {
                    if (operand is PhiInst { Type: PointerType or IntType { Bits: 32 or 64 } } phi && !inLoops.Contains(phi.Parent.Index) && !copies._copies.ContainsKey(phi))
                    {
                        copies._copies[phi] = new Instruction { Type = phi.Type, Op = Opcode.Freeze, Operands = [phi], Parent = phi.Parent, Location = phi.Location };
                    }
                }
            }
        }

        if (copies._copies.Count == 0)
        {
            return null;
        }

        copies.Use(copies._copies);
        foreach (var block in function.Blocks)
        {
            int behind = block.Instructions.FindIndex(static instruction => instruction is not PhiInst);
            block.Instructions.InsertRange(behind, [.. block.Instructions.Take(behind).Where(copies._copies.ContainsKey).Select(phi => (Instruction)copies._copies[phi])]);
        }

        return copies;
    }

    /// <summary>Takes the copies out again.</summary>
    public void TakeBack()
    {
        foreach (var copy in _copies.Values.Cast<Instruction>())
        {
            copy.Parent.Instructions.Remove(copy);
        }

        Use(_copies.ToDictionary(static pair => pair.Value, static pair => pair.Key, (IEqualityComparer<Value>)ReferenceEqualityComparer.Instance));
    }

    private void Use(Dictionary<Value, Value> values)
    {
        foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (Array.Exists(instruction.Operands, values.ContainsKey))
            {
                instruction.Operands = Array.ConvertAll(instruction.Operands, operand => values.GetValueOrDefault(operand, operand));
            }

            if (instruction is CallInst call && values.TryGetValue(call.Callee, out var callee))
            {
                call.Callee = callee;
            }
        }
    }
}
