using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes a pointer that a phi makes from another one of the same block that is always as far from it, before a function is
/// compiled.
/// </summary>
/// <remarks>
/// <para>
/// An interpreter that goes from one instruction to the next (<c>code = *pc++</c>) has two pointers at the start of each: where
/// it reads this one, and where the next is. Every instruction ends with the assignment of both, <c>pc = next; next = next + 4</c>,
/// for which the JIT needs a third register on the way. But the first is the second less 4 wherever the program comes from. So
/// the load is from there, which is a part of the instruction that loads, and nothing carries the first pointer.
/// </para>
/// <para>
/// Two phis are a constant apart if their values are on each way that leads to the block. A way that leaves both what they are,
/// or adds the same to both, says nothing against it. The one that more instructions use stays; and the other has to be the
/// address of a load or a store. One that is only handed on would be computed where it was assigned, and be one more
/// value to keep from there on (Zstandard's fastest level ran 10% more instructions so).
/// </para>
/// </remarks>
internal static class PhisApart
{
    /// <summary>The most additions of constants that are looked through for what a pointer is computed from.</summary>
    private const int MostSteps = 4;

    public static void Run(Function function)
    {
        foreach (var block in function.Blocks)
        {
            if (block.Instructions is not [PhiInst, PhiInst, ..])
            {
                continue;
            }

            // Two that are a constant apart come from one pointer on the first way that is not from the phis themselves
            var alike = new Dictionary<(BasicBlock, Value), List<PhiInst>>();
            foreach (var phi in block.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>().Where(static phi => phi.Type is PointerType).ToArray())
            {
                int first = Array.FindIndex(phi.Operands, value => BaseOf(value).Base is not PhiInst from || from.Parent != block);
                if (first < 0)
                {
                    continue;
                }

                var key = (phi.IncomingBlocks[first], BaseOf(phi.Operands[first]).Base);
                if (!alike.TryGetValue(key, out var others))
                {
                    alike[key] = others = [];
                }

                // Of each two the one with fewer uses goes, if it can: what stays of both is compared with the rest
                var kept = phi;
                for (int i = others.Count - 1; i >= 0; i--)
                {
                    if (Distance(kept, others[i]) is null)
                    {
                        continue;
                    }

                    var (more, fewer) = ValueUses.CountOf(function, kept) > ValueUses.CountOf(function, others[i]) ? (kept, others[i]) : (others[i], kept);
                    if (IsAddressOfAccess(function, fewer))
                    {
                        Replace(function, fewer, more);
                        others.RemoveAt(i);
                        kept = more;
                    }
                }

                others.Add(kept);
            }
        }
    }

    /// <summary>What a pointer is computed from by adding constants, and their sum.</summary>
    private static (Value Base, long Offset) BaseOf(Value value)
    {
        long offset = 0;
        for (int step = 0; step < MostSteps && value is GetElementPtrInst { Type: PointerType } address && FunctionCompiler.OffsetOf(address) is (var by, false); step++)
        {
            (value, offset) = (address.Operands[0], unchecked(offset + by));
        }

        return (value, offset);
    }

    /// <summary>How far a phi is from another of its block, whatever way leads there, or null if that differs.</summary>
    private static long? Distance(PhiInst phi, PhiInst other)
    {
        long? distance = null;
        for (int i = 0; i < phi.Operands.Length; i++)
        {
            var (mine, more) = BaseOf(phi.Operands[i]);
            var (its, less) = BaseOf(other.Operands[Array.IndexOf(other.IncomingBlocks, phi.IncomingBlocks[i])]);
            if (mine == its)
            {
                long here = unchecked(more - less);
                if (distance is { } known && known != here)
                {
                    return null;
                }

                distance = here;
            }
            else if (mine != phi || its != other || more != less)
            {
                return null;
            }
        }

        return distance;
    }

    private static bool IsAddressOfAccess(Function function, PhiInst phi) =>
        function.Blocks.Exists(block => block.Instructions.Exists(user => user is LoadInst load && load.Operands[0] == phi || user is StoreInst store && store.Operands[1] == phi));

    /// <summary>Puts another phi, and the constant that lies between the two, in the place of a phi.</summary>
    private static void Replace(Function function, PhiInst phi, PhiInst other)
    {
        long distance = Distance(phi, other)!.Value;
        var block = phi.Parent;
        block.Instructions.Remove(phi);
        Value now = other;
        if (distance != 0)
        {
            int at = block.Instructions.FindIndex(static instruction => instruction is not PhiInst);
            var by = new ConstantInt { Type = FunctionLowering.IntegerOf(64), Value = (ulong)distance };
            now = new GetElementPtrInst
            {
                Type = phi.Type, Op = Opcode.GetElementPtr, SourceElementType = FunctionLowering.IntegerOf(8), Operands = [other, by],
                Parent = block, Location = block.Instructions[at].Location,
            };
            block.Instructions.Insert(at, (Instruction)now);
        }

        ValueUses.Replace(function, phi, now);
    }
}
