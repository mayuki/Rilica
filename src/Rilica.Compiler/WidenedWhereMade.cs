using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Widens a number of 32 bits without a sign to 64 where it is made, if it is used so further on, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// A place in a table is often a number of 32 bits that is loaded, compared, and then added to an address. The instruction that makes it leaves zeros in the
/// upper half of its register, but the JIT knows that only as long as no jump is in between, and no other use needs the number later: x64 has a <c>mov ecx, ecx</c>
/// or a copy at the use otherwise. Here the number has 64 bits from the start. Where something needs 32, it takes the lower half, which costs nothing.
/// </para>
/// <para>
/// Only for loads, and for what is left by a mask. The JIT does not know of a sum or a shift that it has zeros there, and would write a <c>mov w, w</c> behind it
/// for Arm64, whose addresses can take an index of 32 bits as it is.
/// </para>
/// <para>
/// And only where the number is mostly used so. An interpreter loads an operand, and needs it with 64 bits on the ways for rare types: with those widened before
/// the type is known, QuickJS's loops took 1.17 of their time.
/// </para>
/// </remarks>
internal static class WidenedWhereMade
{
    /// <summary>How often a number has to be widened, by estimate, for each time that it is made.</summary>
    private const double LeastShare = 0.5;

    public static void Run(FunctionControlFlow flow)
    {
        var function = flow.Function;
        // What widens each number
        Dictionary<Value, List<Instruction>>? widenings = null;
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (instruction is { Op: Opcode.ZExt, Type: IntType { Bits: 64 }, Operands: [Instruction { Type: IntType { Bits: 32 } } number] } && HasZerosAbove(number))
            {
                widenings ??= new(ReferenceEqualityComparer.Instance);
                (widenings.TryGetValue(number, out var others) ? others : widenings[number] = []).Add(instruction);
            }
        }

        if (widenings is null)
        {
            return;
        }

        var users = new Dictionary<Value, List<Instruction>>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            foreach (var operand in instruction.Operands.Where(widenings.ContainsKey))
            {
                (users.TryGetValue(operand, out var others) ? others : users[operand] = []).Add(instruction);
            }
        }

        var frequencies = BlockFrequencies.Of(function, flow.Dominators);
        var replaced = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        foreach (var (value, wides) in widenings)
        {
            // (a phi has to take what it takes without a copy. And what is widened at once has nothing to gain)
            var number = (Instruction)value;
            var uses = users[number];
            if (uses.Exists(static user => user is PhiInst) || (uses is [var only] && only.Parent == number.Parent) ||
                wides.Sum(wide => frequencies[wide.Parent.Index]) < LeastShare * frequencies[number.Parent.Index])
            {
                continue;
            }

            var instructions = number.Parent.Instructions;
            int at = instructions.IndexOf(number);
            var wide = Insert(Opcode.ZExt, wides[0].Type, number);
            wides.ForEach(widening => replaced[widening] = wide);
            if (uses.Except(wides).ToArray() is { Length: > 0 } others)
            {
                var lower = Insert(Opcode.Trunc, number.Type, wide);
                foreach (var user in others)
                {
                    user.Operands = Array.ConvertAll(user.Operands, operand => operand == number ? lower : operand);
                }
            }

            Instruction Insert(Opcode op, IRType type, Value from)
            {
                var made = new Instruction { Type = type, Op = op, Operands = [from], Location = number.Location, Parent = number.Parent };
                instructions.Insert(++at, made);
                return made;
            }
        }

        if (replaced.Count == 0)
        {
            return;
        }

        foreach (var block in function.Blocks)
        {
            block.Instructions.RemoveAll(replaced.ContainsKey);
            foreach (var instruction in block.Instructions)
            {
                if (Array.Exists(instruction.Operands, replaced.ContainsKey))
                {
                    instruction.Operands = Array.ConvertAll(instruction.Operands, operand => replaced.GetValueOrDefault(operand, operand));
                }
            }
        }
    }

    /// <summary>Whether the upper half of the register that a number is made in is known by the JIT to have zeros.</summary>
    private static bool HasZerosAbove(Instruction number) => number is LoadInst or { Op: Opcode.And, Operands: [_, ConstantInt { ZExtValue: <= int.MaxValue }] };
}
