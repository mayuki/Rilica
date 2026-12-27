using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// The memory in which functions in machine code hand each other the registers. One that C calls has it among its
/// variables, and gives it to those that it calls, which pass it on.
/// </summary>
/// <remarks>
/// It holds what was put there for one call and is not where the registers are: a function reads what it takes when it
/// begins, and writes what it gives when it ends (<see cref="CallSummary"/>). The stack pointer is not in it, since functions
/// that know nothing of registers have to find it too.
/// </remarks>
internal static class RegisterBlock
{
    /// <summary>The size in bytes: the general registers, the flags, and from the middle of the first third on those of 128 bits.</summary>
    public const int Size = 256 + (32 * 16);

    public const int Align = 16;

    private const int Flags = 31 * sizeof(ulong);

    public static ArrayType Type { get; } = IRTypes.Bytes(Size);

    /// <summary>Gives a function a block among its variables.</summary>
    /// <param name="entry">The function's first block, which begins with it then.</param>
    public static Value Allocate(BasicBlock entry)
    {
        var variable = new AllocaInst
        {
            Op = Opcode.Alloca,
            Type = IRTypes.Pointer,
            AllocatedType = Type,
            Align = Align,
            Operands = [InstructionBuilder.Constant(IRTypes.I32, 1)],
            Parent = entry,
        };
        entry.Instructions.Insert(0, variable);
        return variable;
    }

    private static int OffsetOf(int register) =>
        register < Registers.Negative ? register * sizeof(ulong) : Flags + (register - Registers.Negative);

    /// <summary>A flag is a byte, 0 or 1.</summary>
    private static IntType TypeOf(int register) => register < Registers.Negative ? IRTypes.I64 : IRTypes.I8;

    public static Value Load(InstructionBuilder build, Value block, int register)
    {
        var type = TypeOf(register);
        var value = build.LoadAligned(type, build.Step(block, OffsetOf(register)), type.Align);
        return type == IRTypes.I64 ? value : build.Truncate(value, IRTypes.I1);
    }

    public static Instruction Store(InstructionBuilder build, Value block, int register, Value value)
    {
        var type = TypeOf(register);
        return build.StoreAligned(build.ZeroExtend(value, type), build.Step(block, OffsetOf(register)), type.Align);
    }
}
