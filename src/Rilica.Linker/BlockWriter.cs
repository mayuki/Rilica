using Rilica.IR;

namespace Rilica.Linker;

/// <summary>Writes the instructions that the linker makes itself, one after the other, into a block.</summary>
/// <param name="pointer">The program's pointers.</param>
/// <param name="block">The block that the instructions are of.</param>
/// <param name="into">Where they are put, which is the block's own list unless they are to go between others.</param>
/// <param name="location">Where in the source they are from.</param>
internal sealed class BlockWriter(PointerType pointer, BasicBlock block, List<Instruction>? into = null, DebugLocation? location = null)
{
    public static readonly VoidType Nothing = new();
    public static readonly IntType Bit = new() { Bits = 1, Size = 1, StoreSize = 1, Align = 1 };
    public static readonly IntType Byte = new() { Bits = 8, Size = 1, StoreSize = 1, Align = 1 };
    public static readonly IntType Int = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
    public static readonly IntType Long = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };

    private readonly List<Instruction> _into = into ?? block.Instructions;

    public static ConstantInt Number(IntType type, long value) =>
        new() { Type = type, Value = type.Bits == 64 ? unchecked((ulong)value) : unchecked((ulong)value) & ((1UL << type.Bits) - 1) };

    private T Add<T>(T instruction)
        where T : Instruction
    {
        instruction.Parent = block;
        instruction.Location = location;
        _into.Add(instruction);
        return instruction;
    }

    public AllocaInst Allocate(IRType type) =>
        Add(new AllocaInst { Type = pointer, Op = Opcode.Alloca, AllocatedType = type, Align = type.Align, Operands = [Number(Int, 1)] });

    /// <summary>The address so many bytes after another one.</summary>
    public Value Offset(Value address, Value bytes) => bytes is ConstantInt { IsZero: true }
        ? address
        : Add(new GetElementPtrInst { Type = pointer, Op = Opcode.GetElementPtr, SourceElementType = Byte, IsInBounds = true, Operands = [address, bytes] });

    public LoadInst Load(IRType type, Value address, long offset = 0) =>
        Add(new LoadInst { Type = type, Op = Opcode.Load, Align = type.Align, Operands = [Offset(address, Number(Long, offset))] });

    public void Store(Value value, Value address, long offset = 0) =>
        Add(new StoreInst { Type = Nothing, Op = Opcode.Store, Align = value.Type.Align, Operands = [value, Offset(address, Number(Long, offset))] });

    /// <summary>A pair with one of its elements replaced.</summary>
    public Value Insert(Value pair, Value element, int index) =>
        Add(new InsertValueInst { Type = pair.Type, Op = Opcode.InsertValue, Indices = [index], Operands = [pair, element] });

    public Value Extract(Value pair, int index) =>
        Add(new ExtractValueInst { Type = ((StructType)pair.Type).Elements[index], Op = Opcode.ExtractValue, Indices = [index], Operands = [pair] });

    public Value Compute(Opcode op, IRType type, params Value[] operands) => Add(new Instruction { Type = type, Op = op, Operands = operands });

    public Value AreEqual(Value left, Value right) =>
        Add(new ICmpInst { Type = Bit, Op = Opcode.ICmp, Predicate = IntPredicate.Eq, Operands = [left, right] });

    /// <summary>A call of a function, by its own type.</summary>
    public CallInst Call(Function callee, Value[] arguments, ParameterAttributes[] attributes) => Add(new CallInst
    {
        Type = callee.FunctionType.Return,
        Op = Opcode.Call,
        Callee = callee,
        FunctionType = callee.FunctionType,
        Operands = arguments,
        ArgumentAttributes = attributes,
    });

    /// <summary>A call of a function, or through a pointer of the type that the arguments have.</summary>
    public CallInst Call(Value callee, IRType returns, params Value[] arguments) => Add(new CallInst
    {
        Type = returns,
        Op = Opcode.Call,
        Callee = callee,
        FunctionType = new FunctionType { Return = returns, Params = [.. arguments.Select(static argument => argument.Type)] },
        Operands = arguments,
    });

    /// <summary>A call of a function that the compiler knows by its name (<c>llvm.…</c>).</summary>
    public CallInst Call(string intrinsic, IRType returns, params Value[] arguments) => Call(
        new Function
        {
            Type = pointer,
            Name = intrinsic,
            FunctionType = new FunctionType { Return = returns, Params = [.. arguments.Select(static argument => argument.Type)] },
            Linkage = Linkage.External,
        },
        returns,
        arguments);

    /// <summary>The end of a block that is not left.</summary>
    public void Unreachable() => Add(new Instruction { Type = Nothing, Op = Opcode.Unreachable });

    public void Return(Value? value = null) => Add(new Instruction { Type = Nothing, Op = Opcode.Ret, Operands = value is null ? [] : [value] });

    public void Branch(BasicBlock target) => Add(new BranchInst { Type = Nothing, Op = Opcode.Br, TrueTarget = target });

    public void Branch(Value condition, BasicBlock whenTrue, BasicBlock whenFalse) =>
        Add(new BranchInst { Type = Nothing, Op = Opcode.Br, TrueTarget = whenTrue, FalseTarget = whenFalse, Operands = [condition] });
}
