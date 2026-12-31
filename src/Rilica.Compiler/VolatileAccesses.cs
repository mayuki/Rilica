using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>Tells which volatile accesses of a function may be to addresses that are not aligned, though the program says that they are.</summary>
/// <remarks>
/// <para>C leaves such an access undefined, and machine code has an ordinary load or store for it, which takes any address: LZO copies 4
/// and 8 bytes from anywhere to anywhere so. The JIT has an instruction for Arm64 that also orders accesses between threads, and that
/// one faults where the address is no multiple of the size. So the runtime looks at the address (<c>Ops.LoadVolatile32</c>).</para>
/// <para>It need not where the address is known to be one: from a variable's, or because the function also has an access through the same pointer that is not
/// volatile and says how it is aligned. Lua's interpreter reads volatile fields of structures in each call, and looking at their addresses took a tenth
/// more instructions.</para>
/// </remarks>
internal sealed class VolatileAccesses(LinkedProgram program, Function function)
{
    /// <summary>What pointers are multiples of, by the accesses that are not volatile.</summary>
    private Dictionary<Value, long>? _alignments;

    /// <summary>Whether an access is volatile, says that it is aligned, and may not be.</summary>
    public bool MayMissAlignment(Instruction access)
    {
        long size = SizeOf(access);
        if (!IsVolatile(access) || size is not (2 or 4 or 8) || AlignOf(access) < size)
        {
            return false;
        }

        var (pointer, step) = PlaceOf(access);
        return step < size || size > pointer switch
        {
            Constant variable => program.TryEvaluate(variable, out var place) ? Multiple((long)place.Number) : 1,
            AllocaInst local => local.Align,
            _ => (_alignments ??= FindAlignments()).GetValueOrDefault(pointer, 1),
        };
    }

    private Dictionary<Value, long> FindAlignments()
    {
        var alignments = new Dictionary<Value, long>(ReferenceEqualityComparer.Instance);
        foreach (var access in function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (access is LoadInst or StoreInst && !IsVolatile(access))
            {
                var (pointer, step) = PlaceOf(access);
                alignments[pointer] = Math.Max(alignments.GetValueOrDefault(pointer, 1), Math.Min(step, AlignOf(access)));
            }
        }

        return alignments;
    }

    /// <summary>The pointer that an address is computed from, and what all that is added to it is a multiple of.</summary>
    private static (Value Pointer, long Step) PlaceOf(Instruction access)
    {
        var pointer = access.Operands[access is StoreInst ? 1 : 0];
        var indices = new List<(Value Index, long Size)>();
        long offsets = 0;
        while (pointer is GetElementPtrInst { Type: PointerType } address)
        {
            offsets |= FunctionCompiler.OffsetOf(address, indices).Constant;
            pointer = address.Operands[0];
        }

        return (pointer, Multiple(indices.Aggregate(offsets, static (bits, index) => bits | index.Size)));
    }

    /// <summary>The largest power of two that a number is a multiple of: its lowest bit.</summary>
    private static long Multiple(long number) => number == 0 ? long.MaxValue : number & -number;

    private static bool IsVolatile(Instruction access) =>
        access is LoadInst { IsVolatile: true, Ordering: AtomicOrdering.NotAtomic } or StoreInst { IsVolatile: true, Ordering: AtomicOrdering.NotAtomic };

    private static long SizeOf(Instruction access) => (access is StoreInst ? access.Operands[0].Type : access.Type).StoreSize;

    private static int AlignOf(Instruction access) => access is LoadInst load ? load.Align : ((StoreInst)access).Align;
}
