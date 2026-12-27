using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Makes a <c>switch</c> over the index of a jump to a block whose address is loaded from a constant table
/// (<c>goto *labels[opcode]</c>), before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// An interpreter does this for each instruction of the program it runs. The address of a block is a number here
/// (<see cref="BasicBlock.Number"/>), and the jump to it goes by a table that the JIT makes: the program's own table only says
/// at which place of the JIT's to look. Where the program's is known, the JIT's can be in its order, and neither the load nor
/// what computes where to load from is needed.
/// </para>
/// <para>
/// An index outside the table is undefined in C, and so is one whose element is not the address of a block that the jump
/// names. Both trap here, as every jump does to what is no address of a block, but that the <c>switch</c> looks at the lower
/// 32 bits of either alone.
/// </para>
/// </remarks>
internal sealed class BlockTables
{
    private readonly Function _function;
    private readonly IntType _number = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };

    private BlockTables(Function function) => _function = function;

    public static void Run(Function function)
    {
        BlockTables? tables = null;
        for (int i = 0, count = function.Blocks.Count; i < count; i++)
        {
            if (function.Blocks[i].Instructions is [.., IndirectBrInst { Operands: [LoadInst load] } jump] &&
                TableOf(load) is var (table, index, first))
            {
                (tables ??= new BlockTables(function)).Replace(jump, table, index, first);
            }
        }
    }

    /// <summary>The table that a load takes an element of, the index that says which, and what has to be added to that; or null.</summary>
    private static (Constant[] Table, Value Index, int First)? TableOf(LoadInst load)
    {
        if (load is not { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Operands: [GetElementPtrInst { Type: PointerType } address] } ||
            address.Operands[0] is not GlobalVariable named ||
            (named.Resolved ?? named) is not GlobalVariable { IsConstant: true, IsThreadLocal: false, Initializer: ConstantAggregate { Type: ArrayType { Element: PointerType pointer }, Elements: var elements } } variable ||
            (variable.IsWeakDefinition && named.Resolved is null))
        {
            return null;
        }

        var indices = new List<(Value Index, long Size)>();
        var (first, remainder) = Math.DivRem(FunctionCompiler.OffsetOf(address, indices).Constant, pointer.Size);
        return indices is [{ Index: { Type: IntType { Bits: <= 64 } } index } only] && only.Size == pointer.Size && remainder == 0 && first is > int.MinValue and < int.MaxValue
            ? (elements, index, (int)first)
            : null;
    }

    private void Replace(IndirectBrInst jump, Constant[] table, Value index, int first)
    {
        // An element of a block that the jump does not name cannot be meant, and the phis of that block have no value for it
        var named = new HashSet<BasicBlock>(jump.Destinations, ReferenceEqualityComparer.Instance);
        var cases = new List<(ConstantInt Value, BasicBlock Target)>();
        for (int i = 0; i < table.Length; i++)
        {
            if (table[i] is BlockAddress { Block: var block } && named.Contains(block))
            {
                cases.Add((Number(i), block));
            }
        }

        var from = jump.Parent;
        from.Instructions.Remove(jump);
        var place = PlaceOf(index, jump);
        if (first != 0)
        {
            place = Add(from, new Instruction { Type = _number, Op = Opcode.Add, Operands = [place, Number(first)] }, jump);
        }

        var nowhere = _function.AddBlock(new BasicBlock { Type = from.Type });
        Add(nowhere, new Instruction { Type = jump.Type, Op = Opcode.Unreachable }, jump);
        Add(from, new SwitchInst { Type = jump.Type, Op = Opcode.Switch, Operands = [place], DefaultTarget = nowhere, Cases = [.. cases] }, jump);
        DropUnused(jump.Operands[0]);
    }

    /// <summary>An index as a number of 32 bits, which holds every place of a table: what it was before it was made as wide as an address, or its low half.</summary>
    private Value PlaceOf(Value index, Instruction at)
    {
        var (value, extension) = index is Instruction { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: IntType { Bits: <= 32 } } narrow] } extended
            ? (narrow, extended.Op)
            : (index, Opcode.SExt);
        return ((IntType)value.Type).Bits switch
        {
            32 => value,
            > 32 => Add(at.Parent, new Instruction { Type = _number, Op = Opcode.Trunc, Operands = [value] }, at),
            _ => Add(at.Parent, new Instruction { Type = _number, Op = extension, Operands = [value] }, at),
        };
    }

    private ConstantInt Number(int value) => new() { Type = _number, Value = (uint)value };

    private static T Add<T>(BasicBlock block, T instruction, Instruction at) where T : Instruction
    {
        (instruction.Parent, instruction.Location) = (block, at.Location);
        block.Instructions.Add(instruction);
        return instruction;
    }

    /// <summary>Takes out what computed the address of a block, as far as nothing else needs it.</summary>
    private void DropUnused(Value value)
    {
        while (value is Instruction { Op: Opcode.Load or Opcode.GetElementPtr or Opcode.ZExt or Opcode.SExt } instruction &&
            ValueUses.CountOf(_function, instruction) == 0)
        {
            instruction.Parent.Instructions.Remove(instruction);
            value = instruction.Operands[^1];
        }
    }
}
