using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Makes one store of two that write vectors of 64 bits next to each other, before a function is compiled.</summary>
/// <remarks>
/// <para>What is written so is often read whole after it: the coefficients of a block of an image are stored by a function
/// of <c>arm_neon.h</c> in rows of 64 bits, and the next one loads two of them. A processor hands a load what a store before
/// it wrote while that is on its way to the cache, but many do only from one store: of two an x64 processor waits until both
/// are there. An Apple M4 waits for next to nothing (measured: 3.4 ns for a round with two stores, 3.6 with <c>stp</c>), and
/// has one instruction less to run. LLVM's back end makes one instruction of the two (<c>stp</c>), and so does the JIT, but
/// only of stores that follow each other, and here the second one's value is computed between them.</para>
/// <para>What is made is a store of 128 bits of a shuffle, which the shuffles before it may be joined with
/// (<see cref="ShuffleCombining"/>). For Arm64 it is written as the pair that it is (<c>Ops.VectorStoreHalves</c>).</para>
/// </remarks>
internal sealed class JoinedStores : FunctionRewriting
{
    private const int Half = 8;

    /// <summary>The first of two stores by the second.</summary>
    private readonly Dictionary<Instruction, StoreInst> _before = new(ReferenceEqualityComparer.Instance);

    private JoinedStores(Function function) : base(function)
    {
    }

    public static void Run(Function function)
    {
        var joined = new JoinedStores(function);
        foreach (var block in function.Blocks)
        {
            joined.Find(block);
        }

        if (joined._before.Count > 0)
        {
            joined.ReplaceEach(joined.Replace);
        }
    }

    private void Find(BasicBlock block)
    {
        StoreInst? last = null;
        foreach (var instruction in block.Instructions)
        {
            if (instruction is StoreInst store && IsHalf(store))
            {
                if (last is not null && Distance(last, store) is -Half or Half && !(last.Operands[0] is Constant && store.Operands[0] is Constant))
                {
                    _before[store] = last;
                    last = null;
                }
                else
                {
                    last = store;
                }
            }
            else if (instruction is not GetElementPtrInst && !IsComputed(instruction))
            {
                last = null;
            }
        }
    }

    /// <summary>
    /// Whether an instruction neither reads memory nor writes any, nor ends the function, as a division by zero does: what is
    /// stored before that is stored.
    /// </summary>
    private static bool IsComputed(Instruction instruction) => instruction switch
    {
        { Op: >= Opcode.UDiv and <= Opcode.SRem } => false,
        CallInst { IntrinsicName: { } name } => FunctionCompiler.IntrinsicEffects(name) == FunctionCompiler.Effects.None,
        PhiInst => true,
        _ => instruction.Op is (>= Opcode.Add and <= Opcode.FNeg) or (>= Opcode.Trunc and <= Opcode.FCmp) or Opcode.Select or Opcode.Freeze
            or Opcode.InsertElement or Opcode.ExtractElement or Opcode.ShuffleVector or Opcode.ExtractValue or Opcode.InsertValue,
    };

    private static bool IsHalf(StoreInst store) =>
        store is { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Operands: [{ Type: VectorType vector }, _] } && ShuffleCombining.SizeOf(vector) == Half;

    /// <summary>Where a store writes: so many bytes from a pointer.</summary>
    private static (Value From, long Offset) PlaceOf(StoreInst store)
    {
        var (pointer, offset) = (store.Operands[1], 0L);
        while (pointer is GetElementPtrInst { Type: PointerType } gep && FunctionCompiler.OffsetOf(gep) is (var constant, false))
        {
            (pointer, offset) = (gep.Operands[0], offset + constant);
        }

        return (pointer, offset);
    }

    /// <summary>How many bytes after the first store the second one writes, if both are from one pointer. Addresses go around.</summary>
    private static long? Distance(StoreInst first, StoreInst second) =>
        PlaceOf(first) is var (from, at) && PlaceOf(second) is var (same, next) && from == same ? unchecked(next - at) : null;

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (!_before.TryGetValue(instruction, out var last))
        {
            return null;
        }

        var store = (StoreInst)instruction;
        var (lower, upper) = Distance(last, store) == Half ? (last, store) : (store, last);
        var half = (VectorType)lower.Operands[0].Type;
        var whole = Aggregates.VectorOf(half.Element, 2 * half.Count);
        var second = Now(upper.Operands[0]);
        if (second.Type is VectorType other && CilTypes.LaneOf(other.Element) != CilTypes.LaneOf(half.Element))
        {
            second = Append(code, new Instruction { Type = half, Op = Opcode.BitCast, Operands = [second] });
        }

        Append(code, new StoreInst
        {
            Type = store.Type,
            Op = Opcode.Store,
            Align = Math.Min(lower.Align, upper.Align),
            Operands =
            [
                Append(code, new ShuffleVectorInst
                {
                    Type = whole,
                    Op = Opcode.ShuffleVector,
                    Mask = [.. Enumerable.Range(0, whole.Count)],
                    Operands = [Now(lower.Operands[0]), second],
                }),
                lower.Operands[1],
            ],
        });
        Drop(last);
        Drop(store);
        return null;
    }
}
