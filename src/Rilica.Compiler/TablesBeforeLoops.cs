using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// The address of a table in the program's data or of an array in the function's frame, or of a place in it, for the elements that a loop
/// looks up. It is one on Arm64 alone, and zero elsewhere (<see cref="TablesBeforeLoops"/>).
/// </summary>
internal sealed class TableAddress : Instruction
{
    /// <summary>Where the place is from the begin of the program's data, or of the array.</summary>
    public required long Offset { get; init; }
}

/// <summary>
/// Computes the address of a table before the loop that looks its elements up, as LLVM does for a processor whose instructions
/// have no room for it.
/// </summary>
/// <remarks>
/// <para>A table of the program is at a constant distance from where the program's data begins, which every method that needs it has
/// in a register. x64 loads <c>[data + 4 * index + distance]</c> in one instruction. Arm64 has no such address: it adds the distance
/// first, and loads <c>[sum, index, lsl #2]</c> then. The JIT does not take the sum out of a loop. It puts the distance last
/// (<c>data + 4 * index + distance</c>, <c>fgMorphSmpOp</c>), so that a loop that looks up in eight tables, as zlib's CRC-32,
/// computes sixteen sums each time round.</para>
/// <para>An array in the function's frame is at a constant distance from the stack pointer, and the same holds: Arm64 computes its address
/// for each element, where x64 has it in the address of the access. The search for a match in Zstandard writes the candidates that
/// it finds to such an array and reads each of them from it.</para>
/// <para>So the sum is a value here, computed at the end of the last block that every way into the loop leads through. The elements
/// are looked up from it on Arm64, and as before on other processors, where it would only take a register: the code that is
/// emitted asks which it is, and the JIT leaves out the other (<c>FunctionCompiler.EmitBaseOfElement</c>).</para>
/// <para>Each such address is in a register of its own all through the loop. Where none is free it is worse than the sums, for it
/// is loaded from the stack then, or something else is. The blocks between where it is computed and the loop are not looked at for
/// that: there are few, and the code runs through them once for all rounds of the loop.</para>
/// </remarks>
internal sealed class TablesBeforeLoops
{
    /// <summary>
    /// With how many numbers and pointers a block of the loop may be entered at most, the tables' addresses among them. The JIT has 26
    /// registers of Arm64 for them. With 29 xz's search for a match took 4% more instructions, with 23 zstd's gained nothing.
    /// </summary>
    private const int MostHeld = 26;

    /// <summary>
    /// How many of those registers the address of an array in the frame leaves free. To hold it saves one addition for each element, and a value that
    /// has to go to the frame for it costs more: libjpeg-turbo's loop over the blocks of an image, which holds 24 values, took 2 to 4% longer with
    /// one such address on an Apple M4.
    /// </summary>
    private const int SparedByArrays = 6;

    /// <summary>The same for a block with a call, in a loop that makes calls often: a call keeps ten registers.</summary>
    internal const int MostOverCalls = 10;

    /// <summary>How many blocks with calls a round of a loop goes through at least, for them to count.</summary>
    private const double Often = 0.3;

    private readonly LinkedProgram _program;
    private readonly Function _function;

    // By the block: the loops that it is in, from the outermost to the innermost
    private readonly List<Loop>[] _loops;

    private TablesBeforeLoops(LinkedProgram program, Function function)
    {
        _program = program;
        _function = function;
        _loops = [.. function.Blocks.Select(static _ => new List<Loop>())];
    }

    private sealed class Loop
    {
        public required int Header { get; init; }

        public required IReadOnlySet<int> Blocks { get; init; }

        /// <summary>The last block that every way into the loop leads through, and that is in no loop but those around this one.</summary>
        public BasicBlock? Before { get; set; }

        /// <summary>For how many addresses more there are registers in every block.</summary>
        public int Room { get; set; } = int.MaxValue;

        /// <summary>The blocks with calls, if the loop goes through them often.</summary>
        public HashSet<int> Calls { get; } = [];

        public Dictionary<(Value Table, long Distance), TableAddress> Tables { get; } = [];

        /// <summary>Notes with how many numbers and pointers a block of the loop is entered.</summary>
        public void Enter(int block, int held) => Room = Math.Min(Room, (Calls.Contains(block) ? MostOverCalls : MostHeld) - held);
    }

    public static void Run(ModuleCompiler module, FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (module.UsesHostAddresses && function.Blocks.Exists(static block => block.Instructions.Exists(IsOfTable)))
        {
            new TablesBeforeLoops(module.Program, function).Run(flow.Dominators);
        }
    }

    private static bool IsOfTable(Instruction instruction) => instruction is GetElementPtrInst { Type: PointerType, Operands: [GlobalVariable or ConstantExpr or AllocaInst, ..] } element
        ? FunctionCompiler.OffsetOf(element).HasVariable
        : LowestBits.IsOfTable(instruction);

    private void Run(Dominators dominators)
    {
        // The elements by their tables, those first that are looked up in the innermost loops
        FindLoops(dominators);
        var elements = new Dictionary<(Value Table, long Distance), (double Weight, List<Instruction> Elements)>();
        foreach (var block in _function.Blocks)
        {
            if (_loops[block.Index] is not { Count: > 0 and var depth })
            {
                continue;
            }

            foreach (var instruction in block.Instructions)
            {
                if (IsOfTable(instruction) && DistanceOf(instruction) is { } distance)
                {
                    var key = (TableOf(instruction), distance);
                    var (weight, others) = elements.GetValueOrDefault(key, (0, []));
                    others.Add(instruction);
                    elements[key] = (weight + Math.Pow(8, depth), others);
                }
            }
        }

        if (elements.Count == 0)
        {
            return;
        }

        // With how many numbers and pointers each block is entered
        int[] held = ValuesAtUses.HeldInto(_function);
        for (int block = 0; block < held.Length; block++)
        {
            _loops[block].ForEach(loop => loop.Enter(block, held[block]));
        }

        var replaced = new Dictionary<Value, GetElementPtrInst>(ReferenceEqualityComparer.Instance);
        foreach (var (key, (_, others)) in elements.OrderByDescending(static pair => pair.Value.Weight))
        {
            int spared = key.Table is AllocaInst ? SparedByArrays : 0;
            foreach (var element in others)
            {
                if (_loops[element.Parent.Index].Find(loop => loop.Tables.ContainsKey(key) || (loop.Room > spared && loop.Before is not null)) is not { } around)
                {
                    continue;
                }

                if (!around.Tables.TryGetValue(key, out var address))
                {
                    around.Tables[key] = address = AddressBefore(around.Before!, key.Table, key.Distance);
                    foreach (int block in around.Blocks)
                    {
                        held[block]++;
                        _loops[block].ForEach(loop => loop.Enter(block, held[block]));
                    }
                }

                if (element is GetElementPtrInst looked)
                {
                    replaced[element] = From(address, looked);
                }
                else
                {
                    element.Operands[LowestBits.Table] = address;
                }
            }
        }

        if (replaced.Count == 0)
        {
            return;
        }

        foreach (var instructions in _function.Blocks.Select(static block => block.Instructions))
        {
            for (int i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i] = replaced.TryGetValue(instructions[i], out var element) ? element : instructions[i];
                instruction.Operands = Array.ConvertAll(instruction.Operands, Now);
                if (instruction is CallInst call)
                {
                    call.Callee = Now(call.Callee);
                }
            }
        }

        Value Now(Value value) => replaced.TryGetValue(value, out var element) ? element : value;
    }

    /// <summary>Finds the loops around each block, and the block before each loop.</summary>
    private void FindLoops(Dominators dominators)
    {
        var loops = dominators.Loops();
        double[] frequencies = BlockFrequencies.Of(_function, dominators);
        foreach (var (header, _, blocks) in loops.OrderByDescending(static loop => loop.Blocks.Count))
        {
            var loop = new Loop { Header = header, Blocks = blocks };
            foreach (int block in blocks)
            {
                _loops[block].Add(loop);
            }

            loop.Calls.UnionWith(CallsOf(_function, header, blocks, frequencies));
        }

        foreach (var (header, before) in dominators.BlocksBeforeLoops())
        {
            _loops[header].Find(loop => loop.Header == header)!.Before = before is { } block ? _function.Blocks[block] : null;
        }
    }

    /// <summary>The blocks of a loop with calls, or none if the loop goes through them less than often.</summary>
    internal static IReadOnlyCollection<int> CallsOf(Function function, int header, IReadOnlySet<int> blocks, double[] frequencies)
    {
        int[] calls = [.. blocks.Where(block => function.Blocks[block].Instructions.Exists(static i => i is CallInst call && FunctionCompiler.IsRealCall(call)))];
        return calls.Sum(block => frequencies[block]) >= Often * frequencies[header] ? calls : [];
    }

    /// <summary>
    /// How far the place that an index counts from is from the table's begin, or null for an element that is left as it is: one of
    /// several indices, or one that a constant is added to and whose size is no part of an instruction.
    /// </summary>
    private long? DistanceOf(Instruction instruction)
    {
        if (instruction is not GetElementPtrInst element)
        {
            return IsPlace(TableOf(instruction)) ? 0 : null;
        }

        var indices = new List<(Value Index, long Size)>(1);
        long distance = FunctionCompiler.OffsetOf(element, indices).Constant;
        return indices is [(_, var size)] && (distance == 0 || IsScale(size)) && IsPlace(element.Operands[0]) ? distance : null;
    }

    private bool IsPlace(Value table) => table is AllocaInst array ? FunctionCompiler.IsStatic(array) : _program.Evaluate((Constant)table) is { IsAddress: true, IsThreadLocal: false };

    private static Value TableOf(Instruction instruction) => instruction.Operands[instruction is GetElementPtrInst ? 0 : LowestBits.Table];

    private static bool IsScale(long size) => size is 1 or 2 or 4 or 8;

    /// <summary>The address of a place in a table, computed at the end of a block.</summary>
    private TableAddress AddressBefore(BasicBlock before, Value table, long distance)
    {
        var instructions = before.Instructions;
        var address = new TableAddress
        {
            Type = table.Type,
            Op = Opcode.Freeze,
            Operands = [table],
            Offset = (table is Constant constant ? (long)(ulong)_program.Evaluate(constant).Number : 0) + distance,
            Parent = before,
            Location = instructions[^1].Location,
        };
        instructions.Insert(instructions.Count - 1, address);
        return address;
    }

    /// <summary>The same element, as one of the place that has its address in a value.</summary>
    private static GetElementPtrInst From(TableAddress address, GetElementPtrInst element)
    {
        var indices = new List<(Value Index, long Size)>(1);
        _ = FunctionCompiler.OffsetOf(element, indices);
        var (index, size) = indices[0];
        return new GetElementPtrInst
        {
            Type = element.Type,
            Op = element.Op,
            IsInBounds = element.IsInBounds,
            SourceElementType = IsScale(size) ? FunctionLowering.IntegerOf(8 * (int)size) : element.SourceElementType,
            Operands = IsScale(size) ? [address, index] : [address, .. element.Operands[1..]],
            Parent = element.Parent,
            Location = element.Location,
        };
    }
}
