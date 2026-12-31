using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>Tells which volatile accesses of a function may be to addresses that are not aligned, though the program says that they are.</summary>
/// <remarks>
/// <para>C leaves such an access undefined, and machine code has an ordinary load or store for it, which takes any address: LZO copies 4
/// and 8 bytes from anywhere to anywhere so. The JIT has an instruction for Arm64 that also orders accesses between threads, and that
/// one faults where the address is no multiple of the size. Such an access is said not to be aligned then, for which the JIT has an ordinary
/// load or store and a barrier.</para>
/// <para>Where the address is known to be a multiple, the one instruction stays, which takes less than a barrier: for a variable, or because there is
/// also an access through the same pointer, in the same block or on every way to it, that is not volatile and says how it is aligned. Lua's
/// interpreter reads volatile fields of structures in each call.</para>
/// </remarks>
internal sealed class VolatileAccesses(LinkedProgram program, Function function)
{
    /// <summary>From how many steps an address is seen to be computed at most. (Where nothing leads to, one can be computed from itself.)</summary>
    private const int MostSteps = 16;

    /// <summary>What pointers are multiples of by the accesses that are not volatile, and the block of each.</summary>
    private ILookup<Value, (int Block, long Multiple)>? _alignments;
    private Dominators? _dominators;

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
            Constant variable => program.TryEvaluate(variable, out var place) && !place.IsThreadLocal ? Multiple((long)place.Number) : 1,
            TableAddress table => Multiple(table.Offset),
            AllocaInst local => local.Align,
            _ => AlignmentOf(pointer, size, access.Parent!.Index),
        };
    }

    /// <summary>What a pointer is a multiple of in a block: a size, or 1 where that is not known.</summary>
    private long AlignmentOf(Value pointer, long size, int block)
    {
        _dominators ??= new Dominators(function);
        _alignments ??= (
            from other in _dominators.Order
            from access in function.Blocks[other].Instructions
            where access is LoadInst or StoreInst && !IsVolatile(access)
            let place = PlaceOf(access)
            select (place.Pointer, other, Math.Min(place.Step, AlignOf(access))))
            .ToLookup(static each => each.Pointer, static each => (each.other, each.Item3), (IEqualityComparer<Value>)ReferenceEqualityComparer.Instance);
        return _alignments[pointer].Any(each => each.Multiple >= size && _dominators.IsDominatedBy(block, each.Block)) ? size : 1;
    }

    /// <summary>The pointer that an address is computed from, and what all that is added to it is a multiple of.</summary>
    private static (Value Pointer, long Step) PlaceOf(Instruction access)
    {
        var pointer = access.Operands[access is StoreInst ? 1 : 0];
        var indices = new List<(Value Index, long Size)>();
        long offsets = 0;
        for (int i = 0; i < MostSteps && pointer is GetElementPtrInst { Type: PointerType } address; i++)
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
