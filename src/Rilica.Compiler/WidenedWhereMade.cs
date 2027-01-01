using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Widens a number of 32 bits without a sign to 64 where it is made, if that is done right there and the number has other uses too, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// A place in a table is often so: it is loaded, compared with the lowest that there is, and added to an address. The instruction that makes it leaves zeros in the
/// upper half of its register, but the JIT takes no notice of that if the number is needed afterwards: both the number and the wide one have a register on
/// x64, and a <c>mov</c> is between them. Here only the wide one is there, and what needs 32 bits takes its lower half, which costs nothing.
/// </para>
/// <para>
/// Only for loads, and for what is left by a mask. The JIT does not know of a sum or a shift that it has zeros there, and would write a <c>mov w, w</c> behind it
/// for Arm64, whose addresses can take an index of 32 bits as it is.
/// </para>
/// <para>
/// And only where x64 has registers for all that the block is entered with. With more, this saves none, but changes which values are in the frame, also on Arm64:
/// Zstandard's decoder (21 values) had 17 more loads from there, and took 1.03 times as long on an Apple M4.
/// </para>
/// </remarks>
internal static class WidenedWhereMade
{
    /// <summary>With how many numbers and pointers the block may be entered. (The JIT has 14 registers of x64 for them, and some are not needed for long.)</summary>
    private const int MostHeld = 16;

    public static void Run(Function function)
    {
        // The numbers that are widened in their own block, and then all uses of these
        var users = new Dictionary<Value, List<Instruction>>(ReferenceEqualityComparer.Instance);
        foreach (var block in function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (IsWidening(instruction) && instruction.Operands[0] is Instruction number && number.Parent == block && HasZerosAbove(number))
                {
                    users.TryAdd(number, []);
                }
            }
        }

        if (users.Count == 0)
        {
            return;
        }

        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            foreach (var operand in instruction.Operands)
            {
                if (users.TryGetValue(operand, out var others) && (others.Count == 0 || others[^1] != instruction))
                {
                    others.Add(instruction);
                }
            }
        }

        // (a phi has to take what it takes without a copy. And where a number is only widened, the JIT does that as it is made)
        int[] held = ValuesAtUses.HeldInto(function);
        var wide = new Dictionary<Value, Instruction>(ReferenceEqualityComparer.Instance);
        foreach (var (value, all) in users)
        {
            var number = (Instruction)value;
            if (held[number.Parent.Index] <= MostHeld && !all.TrueForAll(IsWidening) && !all.Exists(static user => user is PhiInst))
            {
                wide.Add(number, new Instruction { Type = all.Find(IsWidening)!.Type, Op = Opcode.ZExt, Operands = [number], Location = number.Location, Parent = number.Parent });
            }
        }

        if (wide.Count > 0)
        {
            foreach (var block in function.Blocks)
            {
                Replace(block, wide);
            }
        }
    }

    private static void Replace(BasicBlock block, Dictionary<Value, Instruction> wide)
    {
        var code = new List<Instruction>(block.Instructions.Count);
        foreach (var instruction in block.Instructions)
        {
            if (IsWidening(instruction) && wide.ContainsKey(instruction.Operands[0]))
            {
                continue;
            }

            if (Array.Exists(instruction.Operands, operand => wide.ContainsKey(operand) || WideOf(operand) is not null))
            {
                // (each takes the lower half anew: as one value for all it would be held beside the number)
                instruction.Operands = Array.ConvertAll(instruction.Operands, operand => WideOf(operand) ?? (wide.TryGetValue(operand, out var number) ? Lower(number, operand.Type) : operand));
            }

            code.Add(instruction);
            if (wide.TryGetValue(instruction, out var made))
            {
                code.Add(made);
            }
        }

        block.Instructions.Clear();
        block.Instructions.AddRange(code);

        Value? WideOf(Value operand) => operand is Instruction widening && IsWidening(widening) ? wide.GetValueOrDefault(widening.Operands[0]) : null;

        Instruction Lower(Instruction number, IRType type)
        {
            var made = new Instruction { Type = type, Op = Opcode.Trunc, Operands = [number], Location = number.Location, Parent = block };
            code.Add(made);
            return made;
        }
    }

    private static bool IsWidening(Instruction instruction) =>
        instruction is { Op: Opcode.ZExt, Type: IntType { Bits: 64 }, Operands: [Instruction { Type: IntType { Bits: 32 } }] };

    /// <summary>Whether the upper half of the register that a number is made in is known by the JIT to have zeros.</summary>
    private static bool HasZerosAbove(Instruction number) => number is LoadInst or { Op: Opcode.And, Operands: [_, ConstantInt { ZExtValue: <= int.MaxValue }] };
}
