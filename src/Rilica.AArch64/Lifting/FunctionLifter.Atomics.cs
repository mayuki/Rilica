using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// Loads and stores that others see in order, exclusive ones, and the instructions that change something in memory in one
/// step.
/// </summary>
/// <remarks>
/// <para>
/// An exclusive load is a load that notes the address and the value, and the exclusive store that follows it stores if the
/// value is still there, in one step (<see cref="AtomicCmpXchgInst"/>). A processor also refuses where another value was
/// there in between and the first one is back. What is noted is like two registers more, so whatever lies between the two
/// may be of any form.
/// </para>
/// <para>
/// The orderings are not told apart: what .NET has for these operations orders all that is before and after them, and a load
/// or a store with an order (<c>ldar</c>, <c>stlr</c>) is one among those that all threads see in one order.
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>
    /// What is noted for the address where there was no exclusive load, and where a store has had what one noted: no addresses
    /// that a load could be from.
    /// </summary>
    private static readonly ConstantInt s_noReservation = InstructionBuilder.Constant(IRTypes.I64, -1), s_usedReservation = InstructionBuilder.Constant(IRTypes.I64, -2);

    private const string PairOf16Bytes = "machine code that changes 16 bytes of memory in one step, for which .NET has nothing";

    private void BeginWithoutReservation()
    {
        _registers.Begin(_entry, Registers.ReservedAddress, s_noReservation);
        _registers.Begin(_entry, Registers.ReservedValue, InstructionBuilder.Constant(IRTypes.I64, 0));
    }

    private static bool IsNoReservation(Value address) => Registers.AreSame(address, s_noReservation) || Registers.AreSame(address, s_usedReservation);

    private void ClearReservation() => _registers.Write(_build.Block, Registers.ReservedAddress, s_usedReservation);

    /// <summary>A load or a store that is ordered with others (<c>ldar</c>, <c>stlr</c>).</summary>
    private void TransferInOrder(A64Instruction instruction)
    {
        var type = IRTypes.OfBits(8 << (int)instruction.size);
        var pointer = _build.PointerTo(ReadOrStack(instruction.Rn), 0);
        if (instruction.L != 0)
        {
            Write(instruction.Rt, _build.LoadInOrder(type, pointer, AtomicOrdering.SequentiallyConsistent));
        }
        else
        {
            _build.StoreInOrder(_build.Truncate(Read64(instruction.Rt), type), pointer, AtomicOrdering.SequentiallyConsistent);
        }
    }

    private void TransferExclusively(A64Instruction instruction)
    {
        var type = IRTypes.OfBits(8 << (int)instruction.size);
        var address = ReadOrStack(instruction.Rn);
        if (instruction.L != 0)
        {
            Write(instruction.Rt, LoadAndReserve(type, address, instruction.o0 != 0));
        }
        else
        {
            StoreIfReserved(instruction, address, _build.Truncate(Read64(instruction.Rt), type));
        }
    }

    /// <summary>The same for two registers, of which the first has what is at the lower address.</summary>
    private void TransferPairExclusively(A64Instruction instruction)
    {
        const int width = 32;
        if (instruction.sz != 0)
        {
            Missing(PairOf16Bytes, instruction.Mnemonic);
            return;
        }

        var address = ReadOrStack(instruction.Rn);
        if (instruction.L != 0)
        {
            var both = LoadAndReserve(IRTypes.I64, address, instruction.o0 != 0);
            Write(instruction.Rt, _build.Truncate(both, IRTypes.I32));
            Write(instruction.Rt2, _build.Truncate(_build.Shift(Opcode.LShr, both, width), IRTypes.I32));
        }
        else
        {
            StoreIfReserved(instruction, address, Join(Read64(instruction.Rt), Read64(instruction.Rt2)));
        }
    }

    /// <summary>The lower halves of two registers as they are side by side in memory.</summary>
    private Value Join(Value lower, Value upper)
    {
        const int width = 32;
        return _build.Or(_build.ZeroExtend(_build.Truncate(lower, IRTypes.I32), IRTypes.I64), _build.Shift(Opcode.Shl, upper, width));
    }

    private Value LoadAndReserve(IntType type, Value address, bool isInOrder)
    {
        var loaded = _build.LoadInOrder(type, _build.PointerTo(address, 0), isInOrder ? AtomicOrdering.SequentiallyConsistent : AtomicOrdering.Monotonic);
        _registers.Write(_build.Block, Registers.ReservedAddress, address);
        _registers.Write(_build.Block, Registers.ReservedValue, _build.ZeroExtend(loaded, IRTypes.I64));
        return loaded;
    }

    /// <summary>Stores if the value is there that the load before found, and writes whether it was not stored.</summary>
    private void StoreIfReserved(A64Instruction instruction, Value address, Value value)
    {
        Value reserved = _registers.Read(_build.Block, Registers.ReservedAddress), before = _registers.Read(_build.Block, Registers.ReservedValue);
        if (Registers.AreSame(reserved, s_noReservation))
        {
            // (it would never store, and what waits for it would do so for ever)
            Missing("an exclusive store of machine code with no exclusive load before it in the same function", instruction.Mnemonic);
            return;
        }

        var type = (IntType)value.Type;
        if (Registers.AreSame(reserved, s_usedReservation))
        {
            Write(instruction.Rs, InstructionBuilder.Constant(IRTypes.I32, 1));
        }
        else if (Registers.AreSame(reserved, address))
        {
            var (_, isStored) = _build.CompareExchange(_build.PointerTo(address, 0), _build.Truncate(before, type), value);
            Write(instruction.Rs, _build.ZeroExtend(_build.Not(isStored), IRTypes.I32));
        }
        else
        {
            var function = _context.StoreWhereReserved(type.Bits);
            Write(instruction.Rs, _build.Call(function, function.FunctionType, [], [address, reserved, _build.Truncate(before, type), value]));
        }

        ClearReservation();
    }

    /// <summary>
    /// Makes the function for a store of which it shows only then whether it is to the address of the load.
    /// </summary>
    public static void WriteStoreWhereReserved(InstructionBuilder build, Function function, BasicBlock same, BasicBlock other)
    {
        if (function.Arguments is not [var address, var reserved, var before, var value])
        {
            throw new ArgumentException("not the function that is asked for", nameof(function));
        }

        build.Branch(build.Compare(IntPredicate.Eq, address, reserved), same, other);
        build.Block = same;
        var (_, isStored) = build.CompareExchange(build.PointerTo(address, 0), before, value);
        build.Return(build.ZeroExtend(build.Not(isStored), IRTypes.I32));
        build.Block = other;
        build.Return(InstructionBuilder.Constant(IRTypes.I32, 1));
    }

    private void CompareAndSwap(A64Instruction instruction)
    {
        var type = IRTypes.OfBits(8 << (int)instruction.size);
        var pointer = _build.PointerTo(ReadOrStack(instruction.Rn), 0);
        var (found, _) = _build.CompareExchange(pointer, _build.Truncate(Read64(instruction.Rs), type), _build.Truncate(Read64(instruction.Rt), type));
        Write(instruction.Rs, found);
    }

    /// <summary>The same for two pairs of registers, each one with an even number and the next.</summary>
    private void CompareAndSwapPair(A64Instruction instruction)
    {
        const int width = 32;
        if (instruction.sz != 0)
        {
            Missing(PairOf16Bytes, instruction.Mnemonic);
            return;
        }

        var pointer = _build.PointerTo(ReadOrStack(instruction.Rn), 0);
        var (found, _) = _build.CompareExchange(
            pointer, Join(Read64(instruction.Rs), Read64(instruction.Rs + 1)), Join(Read64(instruction.Rt), Read64(instruction.Rt + 1)));
        Write(instruction.Rs, _build.Truncate(found, IRTypes.I32));
        Write(instruction.Rs + 1, _build.Truncate(_build.Shift(Opcode.LShr, found, width), IRTypes.I32));
    }

    /// <summary>An operation on a number in memory, which gives what was there before (<c>ldadd</c>, <c>swp</c>).</summary>
    private void ChangeInMemory(A64Instruction instruction)
    {
        var type = IRTypes.OfBits(8 << (int)instruction.size);
        var pointer = _build.PointerTo(ReadOrStack(instruction.Rn), 0);
        var value = _build.Truncate(Read64(instruction.Rs), type);
        AtomicRMWOp? operation = (instruction.o3, instruction.opc) switch
        {
            (0, 0) => AtomicRMWOp.Add,
            (0, 1) => AtomicRMWOp.And,
            (0, 2) => AtomicRMWOp.Xor,
            (0, 3) => AtomicRMWOp.Or,
            (0, 4) => AtomicRMWOp.Max,
            (0, 5) => AtomicRMWOp.Min,
            (0, 6) => AtomicRMWOp.UMax,
            (0, 7) => AtomicRMWOp.UMin,
            (1, 0) => AtomicRMWOp.Xchg,
            _ => null,
        };
        if (operation is not { } known)
        {
            Missing(instruction);
            return;
        }

        // (ldclr has the bits that are to be cleared)
        Write(instruction.Rt, _build.ReadModifyWrite(known, pointer, known == AtomicRMWOp.And ? _build.Not(value) : value));
    }
}
