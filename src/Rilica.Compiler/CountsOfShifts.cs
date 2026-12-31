using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Leaves the count of a shift as it is where a program only cuts off what the processor does not look at, before a function is compiled.</summary>
/// <remarks>
/// <para>
/// A decoder has several things in one number of its table, and the bits of a code in the lowest byte: <c>bits >>= (uint8_t)entry</c>. To cut
/// that byte off is one more instruction between the load of an entry and that of the next. A processor takes the lower 5 or 6 bits of a
/// count, and in LLVM a shift has no result by a count that is not less than the number's own bits. So the byte is as good as those lower bits,
/// and the instruction that is asked to cut off all others the JIT leaves out (<c>Lowering::TryRemoveShiftRotateMask</c>). LLVM's back ends
/// leave out the first as well.
/// </para>
/// <para>
/// This is only done with a number that nothing but shifts takes: with another use of it the program would hold both, the whole and the part.
/// </para>
/// </remarks>
internal sealed class CountsOfShifts
{
    private static readonly IntType s_int32 = FunctionLowering.IntegerOf(32);

    private readonly Function _function;
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _dropped = new(ReferenceEqualityComparer.Instance);

    private CountsOfShifts(Function function)
    {
        _function = function;
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction)
                {
                    (_users.TryGetValue(operand, out var users) ? users : _users[operand] = []).Add(instruction);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => IsShift(instruction) && WholeOf(instruction, out _) is not null)))
        {
            new CountsOfShifts(function).Run();
        }
    }

    private static bool IsShift(Instruction instruction) => instruction is { Op: Opcode.Shl or Opcode.LShr or Opcode.AShr, Type: IntType { Bits: 32 or 64 } };

    /// <summary>The number of which the count of a shift is the lower part, and what cuts that off, or null if there is none.</summary>
    private static Value? WholeOf(Instruction shift, out List<Instruction> cuts)
    {
        cuts = [];
        ulong needed = (ulong)shift.Type.IntegerBits - 1;
        Value? whole = null;
        int most = 0;
        for (var count = shift.Operands[1]; count is Instruction { Operands: [{ Type: IntType { Bits: >= 8 and <= 64 and var bits } } number, ..] } cut; count = number)
        {
            bool isCut = cut is { Op: Opcode.And, Operands: [_, ConstantInt { ZExtValue: var mask }] } && (mask & needed) == needed && mask != needed;
            if (!isCut && cut.Op is not (Opcode.ZExt or Opcode.Trunc))
            {
                break;
            }

            cuts.Add(cut);
            if (isCut || (cut.Op == Opcode.ZExt && bits < 32))
            {
                (whole, most) = (number, cuts.Count);
            }
        }

        cuts.RemoveRange(most, cuts.Count - most);
        return whole;
    }

    private void Run()
    {
        foreach (var block in _function.Blocks)
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var shift = block.Instructions[i];
                if (!IsShift(shift) || WholeOf(shift, out var cuts) is not { } whole || !AreOnlyFor(cuts))
                {
                    continue;
                }

                var count = whole;
                if (count.Type.IntegerBits > 32)
                {
                    count = Made(Opcode.Trunc, s_int32, count);
                }

                count = Made(Opcode.And, count.Type, count, new ConstantInt { Type = count.Type, Value = (ulong)shift.Type.IntegerBits - 1 });
                if (count.Type.IntegerBits < shift.Type.IntegerBits)
                {
                    count = Made(Opcode.ZExt, shift.Type, count);
                }

                shift.Operands = [shift.Operands[0], count];
                _dropped.UnionWith(cuts);

                Instruction Made(Opcode op, IRType type, params Value[] operands)
                {
                    var made = new Instruction { Type = type, Op = op, Operands = operands, Parent = block, Location = shift.Location };
                    block.Instructions.Insert(i++, made);
                    return made;
                }
            }
        }

        foreach (var block in _function.Blocks)
        {
            block.Instructions.RemoveAll(_dropped.Contains);
        }
    }

    /// <summary>Whether what cuts the count off does so for shifts alone, which all have the whole number then.</summary>
    private bool AreOnlyFor(List<Instruction> cuts)
    {
        for (int i = 0; i < cuts.Count; i++)
        {
            var cut = cuts[i];
            if (!_users[cut].TrueForAll(user => i == 0 ? IsShift(user) && user.Operands[0] != cut : user == cuts[i - 1]))
            {
                return false;
            }
        }

        return true;
    }
}
