using System.Buffers.Binary;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Takes as many of the lowest bits of a number as another number says by one operation, before a function is compiled: x64 has an
/// instruction for that (<c>bzhi</c>), which the JIT uses for one form of it only, and only since .NET 11.
/// </summary>
/// <remarks>
/// <para>
/// What reads or writes codes of different lengths does this for each code. C has no operator for it, so programs compute a mask,
/// <c>bits &amp; ((1 &lt;&lt; n) - 1)</c>, which LLVM has as <c>~(-1 &lt;&lt; n)</c>, or look the mask up: Zstandard has a table of 32 masks. LLVM's back
/// ends make the instruction of the first. Of the second they do not, but Zstandard has functions of its own for processors with the instruction.
/// </para>
/// <para>
/// The form that the JIT knows is <c>x &amp; ((1 &lt;&lt; n) - 1)</c> (<c>Lowering::TryLowerAndOpToZeroHighBits</c>), which LLVM leaves in few programs.
/// </para>
/// <para>
/// The operation takes the program's own mask too, for processors without the instruction. The JIT leaves out the one or the other, so that no mask is
/// computed anew in a loop that has it from before (zlib's <c>inflate_fast</c>). Only a mask that is looked up right there is given by its table: of a load
/// that nothing needs, a test of the address is left.
/// </para>
/// </remarks>
internal sealed class LowestBits : FunctionRewriting
{
    /// <summary>Takes a number, how many bits, and the mask of these.</summary>
    internal const string Name = "rilica.bits.lowest";

    /// <summary>Takes a number, how many bits, the address of the program's table of masks, and how many bytes each has.</summary>
    internal const string OfTable = "rilica.bits.lowest.table";

    /// <summary>Which operand of that the table is.</summary>
    internal const int Table = 2;

    /// <summary>A mask of no bits up to one of 32: what the lower 4 bytes of an entry can hold.</summary>
    private const int MostMasks = 33;

    private readonly bool _withTables;

    // How often each number is used, once a copy of one is thought of
    private Dictionary<Value, int>? _uses;

    private LowestBits(Function function, bool withTables) : base(function) => _withTables = withTables;

    /// <param name="function">The function.</param>
    /// <param name="withTables">Whether the code can read a table by its address.</param>
    public static void Run(Function function, bool withTables)
    {
        if (function.Blocks.Exists(static block => block.Instructions.Exists(IsCut)))
        {
            var bits = new LowestBits(function, withTables);
            bits.ReplaceEach(bits.Replace);
        }
    }

    /// <summary>Whether an instruction takes as many of the lowest bits as a table of the program has a mask for.</summary>
    internal static bool IsOfTable(Instruction instruction) =>
        instruction is CallInst { Callee: Function { Name: { } name }, Operands: [_, _, GlobalVariable, _] } && name.StartsWith($"llvm.{OfTable}.", StringComparison.Ordinal);

    /// <summary>The same operation on a number of 64 bits, for one that takes the mask from a table. The operands are as yet those of the one of 32.</summary>
    internal static CallInst Widened(CallInst call)
    {
        var wide = FunctionLowering.IntegerOf(64);
        var signature = new FunctionType { Return = wide, Params = [wide, .. call.FunctionType.Params[1..]] };
        return new CallInst
        {
            Type = wide,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = call.Callee.Type, Name = $"llvm.{OfTable}.i64", FunctionType = signature, Linkage = Linkage.External },
            Operands = call.Operands,
        };
    }

    private static bool IsCut(Instruction instruction) => instruction is { Op: Opcode.And, Type: IntType { Bits: 32 or 64 }, Operands: [not ConstantInt, not ConstantInt] };

    private CallInst? Replace(Instruction cut, List<Instruction> code)
    {
        if (!IsCut(cut))
        {
            return null;
        }

        var (number, mask, found) = MaskOf(cut.Operands[1], cut.Parent) is { } second
            ? (cut.Operands[0], cut.Operands[1], second)
            : (cut.Operands[1], cut.Operands[0], MaskOf(cut.Operands[0], cut.Parent));
        if (found is not var (count, table))
        {
            return null;
        }

        var type = cut.Type;
        int bits = 64;
        if (table is null)
        {
            bits = type.IntegerBits;
            count = CopyOf(count, cut, code);
        }

        // (the count is less than 64, whatever type it has: an index has that of an address, which the code needs for the table)
        if (count.Type.IntegerBits != bits)
        {
            code.Add(new Instruction { Type = FunctionLowering.IntegerOf(bits), Op = count.Type.IntegerBits > bits ? Opcode.Trunc : Opcode.ZExt, Operands = [Now(count)] });
            count = code[^1];
        }

        return table is var (masks, size)
            ? CallNamed(code, $"llvm.{OfTable}.i{type.IntegerBits}", type, number, count, masks, new ConstantInt { Type = FunctionLowering.IntegerOf(32), Value = (uint)size })
            : CallNamed(code, $"llvm.{Name}.i{type.IntegerBits}", type, number, count, mask);
    }

    /// <summary>
    /// The same number of bits, computed once more if the program cuts it to a width for the mask alone. The JIT leaves that out in front of a shift, which takes the
    /// lowest bits of its count only, but .NET 10's does so only if nothing else uses it. A copy that is not needed costs nothing.
    /// </summary>
    private Value CopyOf(Value count, Instruction cut, List<Instruction> code)
    {
        if (count is not Instruction { Op: Opcode.ZExt or Opcode.Trunc or Opcode.And, Operands: [var number, ..] } cutting || (cutting.Op == Opcode.And && cutting.Operands[1] is not ConstantInt) || UsesOf(cutting) != 1)
        {
            return Now(count);
        }

        var copy = new Instruction { Type = cutting.Type, Op = cutting.Op, Operands = [CopyOf(number, cut, code), .. cutting.Operands[1..]], Parent = cutting.Parent, Location = cutting.Location };
        if (cutting.Parent == cut.Parent)
        {
            code.Add(copy);
        }
        else
        {
            // (where the number is made, so that a loop that the mask is from before has it from there too)
            var made = cutting.Parent.Instructions;
            made.Insert(made.IndexOf(cutting) + 1, copy);
        }

        return copy;
    }

    /// <summary>How often the program uses a number.</summary>
    private int UsesOf(Instruction number)
    {
        if (_uses is null)
        {
            _uses = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
            foreach (var operand in Instructions.SelectMany(static instruction => instruction.Operands).OfType<Instruction>())
            {
                _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
            }
        }

        return _uses.GetValueOrDefault(number);
    }

    /// <summary>
    /// How many of the lowest bits a mask has, and the table that the program looks it up in, with the size of an entry, if it does so in <paramref name="block"/>.
    /// Null if it is no such mask.
    /// </summary>
    private (Value Count, (GlobalVariable Masks, int Size)? Table)? MaskOf(Value mask, BasicBlock block) => mask switch
    {
        // ~(-1 << n)
        Instruction { Op: Opcode.Xor, Operands: [Instruction { Op: Opcode.Shl, Operands: [ConstantInt ones, var count] }, ConstantInt all] } when HasAllBits(ones) && HasAllBits(all) => (count, null),

        // (1 << n) - 1
        Instruction { Op: Opcode.Add, Operands: [Instruction { Op: Opcode.Shl, Operands: [ConstantInt { ZExtValue: 1 }, var count] }, ConstantInt less] } when HasAllBits(less) => (count, null),

        LoadInst load when _withTables && TableOf(load) is var (count, table) => (count, load.Parent == block ? table : null),

        // (a mask of 32 bits has no more of them as one of 64)
        Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: 32 } } narrow] } => MaskOf(narrow, block),
        _ => null,
    };

    private static bool HasAllBits(ConstantInt number) => number.Bits is 32 or 64 && number.SExtValue == -1;

    /// <summary>The index of what is loaded, and the table, if each entry there has as many of the lowest bits as its index says.</summary>
    private static (Value Count, (GlobalVariable Masks, int Size) Table)? TableOf(LoadInst load)
    {
        if (load is not { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Type: IntType { Bits: (32 or 64) and var bits }, Operands: [GetElementPtrInst { Type: PointerType, Operands: [GlobalVariable named, ..] } entry] } ||
            (named.Resolved ?? named) is not GlobalVariable { IsConstant: true, IsThreadLocal: false, Initializer: ConstantBytes { Data: var masks } } variable ||
            (variable.IsWeakDefinition && named.Resolved is null))
        {
            return null;
        }

        var indices = new List<(Value Index, long Size)>();
        return FunctionCompiler.OffsetOf(entry, indices).Constant == 0 && indices is [({ Type: IntType { Bits: <= 64 } } count, var size)] && size == bits / 8 && IsOfMasks(masks, bits / 8)
            ? (count, (named, bits / 8))
            : null;
    }

    private static bool IsOfMasks(ReadOnlySpan<byte> table, int size)
    {
        if (table.Length % size != 0 || table.Length / size > MostMasks)
        {
            return false;
        }

        for (int i = 0; i * size < table.Length; i++)
        {
            var entry = table.Slice(i * size, size);
            if ((size == sizeof(uint) ? BinaryPrimitives.ReadUInt32LittleEndian(entry) : BinaryPrimitives.ReadUInt64LittleEndian(entry)) != (1UL << i) - 1)
            {
                return false;
            }
        }

        return true;
    }
}
