using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Computes the differences of two rows of four bytes and those of the next four at once, where a program has them apart.</summary>
/// <remarks>
/// <para>What compares blocks of pixels (<c>satd</c> of x264 and x265) takes the first four of eight pixels to one half of a number and the others to
/// the other half, so LLVM loads each four by themselves and widens them to 32 bits. The difference of two bytes needs no more than 16 bits, so eight of
/// them are one vector: two loads, a widening and a widening subtraction. Each half of it is then widened with its sign.</para>
/// <para>Only differences whose bytes nothing else takes are joined, and only where memory is the same for all of the loads.</para>
/// </remarks>
internal sealed class AdjacentDifferences : FunctionRewriting
{
    private const int Half = 4;

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);

    /// <summary>The pairs, by each of the two, with whether the first one has the lower addresses.</summary>
    private readonly Dictionary<Instruction, (Rows First, bool IsFirstLower)> _pairs = new(ReferenceEqualityComparer.Instance);

    /// <summary>The eight differences, by the first of a pair.</summary>
    private readonly Dictionary<Instruction, Value> _joined = new(ReferenceEqualityComparer.Instance);

    private AdjacentDifferences(Function function) : base(function)
    {
    }

    /// <summary>A difference of two rows of four bytes: where each is loaded from.</summary>
    private sealed record Rows(Instruction Difference, LoadInst Left, LoadInst Right, (Value From, long Offset) LeftAt, (Value From, long Offset) RightAt);

    public static void Run(Function function)
    {
        // (few functions have any)
        if (!function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => LoadsOf(instruction) is not null)))
        {
            return;
        }

        var differences = new AdjacentDifferences(function);
        foreach (var operand in differences.Instructions.SelectMany(static instruction => instruction.Operands))
        {
            differences._uses[operand] = differences._uses.GetValueOrDefault(operand) + 1;
        }

        function.Blocks.ForEach(differences.Find);
        if (differences._pairs.Count > 0)
        {
            differences.ReplaceEach(differences.Replace);
        }
    }

    private static (LoadInst Left, LoadInst Right)? LoadsOf(Instruction instruction) => instruction is
    {
        Op: Opcode.Sub,
        Type: VectorType { Count: Half, Element: IntType { Bits: 16 or 32 } },
        Operands: [Instruction { Op: Opcode.ZExt, Operands: [LoadInst left] }, Instruction { Op: Opcode.ZExt, Operands: [LoadInst right] }],
    } && IsRow(left) && IsRow(right)
        ? (left, right)
        : null;

    private static bool IsRow(LoadInst load) =>
        load is { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Type: VectorType { Count: Half, Element: IntType { Bits: 8 } } };

    private void Find(BasicBlock block)
    {
        // How often memory was written before a load, or the function may have ended
        int written = 0;
        var before = new Dictionary<Instruction, int>(ReferenceEqualityComparer.Instance);
        var open = new List<Rows>();
        foreach (var instruction in block.Instructions)
        {
            if (instruction is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic })
            {
                before[instruction] = written;
            }
            else if (instruction is not (GetElementPtrInst or PhiInst) && !JoinedStores.IsComputed(instruction))
            {
                written++;
                open.Clear();
            }
            else if (LoadsOf(instruction) is var (left, right) && IsThereNow(left) && IsThereNow(right) && _uses[instruction.Operands[0]] == 1 && _uses[instruction.Operands[1]] == 1)
            {
                var rows = new Rows(instruction, left, right, JoinedStores.PlaceOf(left.Operands[0]), JoinedStores.PlaceOf(right.Operands[0]));
                if (open.FindIndex(other => other.Difference.Type == instruction.Type && Distance(other, rows) is -Half or Half) is >= 0 and int i)
                {
                    _pairs[instruction] = _pairs[open[i].Difference] = (open[i], Distance(open[i], rows) == Half);
                    open.RemoveAt(i);
                }
                else
                {
                    open.Add(rows);
                }
            }
        }

        bool IsThereNow(LoadInst load) => _uses[load] == 1 && before.TryGetValue(load, out int at) && at == written;
    }

    /// <summary>How many bytes both rows of the second difference are after those of the first, or null where that is not known to be the same.</summary>
    private static long? Distance(Rows first, Rows second) =>
        first.LeftAt.From == second.LeftAt.From && first.RightAt.From == second.RightAt.From &&
        unchecked(second.LeftAt.Offset - first.LeftAt.Offset) is var distance && distance == unchecked(second.RightAt.Offset - first.RightAt.Offset)
            ? distance
            : null;

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (!_pairs.TryGetValue(instruction, out var pair))
        {
            return null;
        }

        var shorts = Aggregates.VectorOf(FunctionLowering.IntegerOf(16), 2 * Half);
        bool isFirst = pair.First.Difference == instruction;
        if (isFirst)
        {
            _joined[instruction] = Append(code, new Instruction { Type = shorts, Op = Opcode.Sub, Operands = [Row(pair.First.Left), Row(pair.First.Right)] });
        }

        var type = (VectorType)instruction.Type;
        var eight = _joined[pair.First.Difference];
        var half = Append(code, new ShuffleVectorInst
        {
            Type = Aggregates.VectorOf(shorts.Element, Half),
            Op = Opcode.ShuffleVector,
            Mask = [.. Enumerable.Range(isFirst == pair.IsFirstLower ? 0 : Half, Half)],
            Operands = [eight, new ConstantUndef { Type = shorts }],
        });
        return type.Element is IntType { Bits: 16 } ? half : Append(code, new Instruction { Type = type, Op = Opcode.SExt, Operands = [half] });

        Instruction Row(LoadInst load)
        {
            var bytes = Aggregates.VectorOf(FunctionLowering.IntegerOf(8), 2 * Half);
            var address = Now(load.Operands[0]);
            if (!pair.IsFirstLower)
            {
                address = Append(code, new GetElementPtrInst
                {
                    Type = address.Type,
                    Op = Opcode.GetElementPtr,
                    SourceElementType = bytes.Element,
                    Operands = [address, new ConstantInt { Type = FunctionLowering.IntegerOf(64), Value = unchecked((ulong)-Half) }],
                });
            }

            var row = Append(code, new LoadInst { Type = bytes, Op = Opcode.Load, Align = pair.IsFirstLower ? load.Align : 1, Operands = [address] });
            return Append(code, new Instruction { Type = shorts, Op = Opcode.ZExt, Operands = [row] });
        }
    }
}
