using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Puts the numbers of a sum, or of another operation of many numbers whose order does not matter, in the order in which a processor has
/// them, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>
/// A checksum looks its next value up in eight tables: four of the entries are found by the value before, four by the next bytes alone. All
/// eight are combined by <c>xor</c>, one after the other as the program has them, <c>((a ^ b) ^ c) ^ …</c>. A processor computes ahead what
/// does not wait for the loop's own value, and then waits for that. If the numbers that depend on it come first, all the others are combined after
/// them, once in each round; if they come last, only their own operations are left. LLVM does so in its back ends (the <c>MachineCombiner</c>),
/// where it knows a processor's times; the JIT keeps the order that it is given. (xz's CRC-32 takes 0.76 of the time so on an Apple M4, and 0.66 on x64.)
/// </para>
/// <para>
/// When a number is there is estimated for each loop by going through it a few times: what a round hands on to the next comes later in each, by as
/// much as it takes, and an address that only moves on hardly so. The operations stay one chain, for the JIT makes one of a tree in any case
/// (<c>fgMoveOpsLeft</c>).
/// </para>
/// </remarks>
internal sealed class LateNumbersLast
{
    /// <summary>How often a loop is gone through, so that what each round hands on to the next stands out from what a round takes by itself.</summary>
    private const int Rounds = 4;

    private readonly Function _function;
    private readonly (int Uses, int Region, int Time)[] _values;
    // Each region starts with a fresh schedule. A tag avoids clearing the
    // whole table for every loop while keeping function-wide use counts.
    private int _region;

    private LateNumbersLast(Function function)
    {
        _function = function;
        _values = new (int, int, int)[FunctionCompiler.NumberInstructions(function)];
    }

    private int ReadyAt(Value value)
    {
        if (value is not Instruction instruction)
        {
            return 0;
        }

        ref var entry = ref _values[instruction.Id];
        return entry.Region == _region ? entry.Time : 0;
    }

    private static bool HasPart(Instruction instruction)
    {
        if (IsOperation(instruction))
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction part && IsSame(instruction, part))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static void Run(FunctionControlFlow flow)
    {
        var function = flow.Function;
        if (function.Blocks.Exists(static block => block.Instructions.Exists(HasPart)))
        {
            new LateNumbersLast(function).Run(flow.Dominators);
        }
    }

    private void Run(Dominators dominators)
    {
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                foreach (var operand in instruction.Operands)
                {
                    if (operand is Instruction definition)
                    {
                        _values[definition.Id].Uses++;
                    }
                }
            }
        }

        foreach (var (header, blocks) in Regions(dominators))
        {
            _region++;
            for (int round = 0; round < (header < 0 ? 1 : Rounds); round++)
            {
                foreach (int block in blocks)
                {
                    foreach (var instruction in _function.Blocks[block].Instructions)
                    {
                        int time = TimeOf(instruction);
                        _values[instruction.Id].Region = _region;
                        _values[instruction.Id].Time = time;
                    }
                }
            }

            foreach (int block in blocks)
            {
                Order(_function.Blocks[block]);
            }
        }
    }

    /// <summary>The blocks of each loop that are in no loop within it, and those that are in none, each after those that lead to it.</summary>
    private IEnumerable<(int Header, List<int> Blocks)> Regions(Dominators dominators)
    {
        // (a loop within another has fewer blocks)
        var sizes = new int[_function.Blocks.Count];
        var headers = new int[_function.Blocks.Count];
        Array.Fill(headers, -1);
        foreach (var (header, _, blocks) in dominators.Loops())
        {
            foreach (int block in blocks)
            {
                if (sizes[block] == 0 || blocks.Count < sizes[block])
                {
                    (sizes[block], headers[block]) = (blocks.Count, header);
                }
            }
        }

        return dominators.Order.GroupBy(block => headers[block]).Select(static region => (region.Key, region.ToList()));
    }

    // ---- When a value is there ----

    /// <summary>
    /// How many cycles after the first round's start a value is there, if its operands are when they were last. What comes from elsewhere is there
    /// from the start.
    /// </summary>
    private int TimeOf(Instruction instruction)
    {
        int time = 0;
        foreach (var operand in instruction.Operands)
        {
            time = Math.Max(time, ReadyAt(operand));
        }

        return time + Latency(instruction);
    }

    private static int Latency(Instruction instruction) => instruction.Op switch
    {
        Opcode.Phi or Opcode.Trunc or Opcode.ZExt or Opcode.BitCast or Opcode.PtrToInt or Opcode.IntToPtr or Opcode.Freeze or Opcode.ExtractValue => 0,
        Opcode.GetElementPtr when Array.TrueForAll(instruction.Operands[1..], static index => index is Constant) => 0,
        Opcode.Load or Opcode.FAdd or Opcode.FSub or Opcode.FMul => 4,
        Opcode.Mul or Opcode.ExtractElement or Opcode.InsertElement => 3,
        Opcode.UDiv or Opcode.SDiv or Opcode.URem or Opcode.SRem or Opcode.FDiv or Opcode.FRem => 12,
        Opcode.Call => instruction is CallInst { IntrinsicName: { } } ? 2 : 20,
        _ => instruction.Type is VectorType ? 2 : 1,
    };

    // ---- The order ----

    private static bool IsOperation(Instruction instruction) =>
        instruction.Op is Opcode.Add or Opcode.Xor or Opcode.Or or Opcode.And && instruction.Type is IntType { Bits: >= 8 and <= 64 } or VectorType && !FunctionCompiler.IsMask(instruction.Type);

    private static bool IsSame(Instruction operation, Instruction part) => part.Op == operation.Op && part.Parent == operation.Parent && part.Type.Equals(operation.Type);

    private bool IsPart(Instruction operation, Value operand) => operand is Instruction part && IsSame(operation, part) && _values[part.Id].Uses == 1;

    private void Order(BasicBlock block)
    {
        // The operations of which another of the same kind takes the only use, by the last of each
        var parts = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        List<Instruction>? wholes = null;
        foreach (var instruction in block.Instructions.Where(IsOperation))
        {
            bool isWhole = false;
            foreach (var operand in instruction.Operands)
            {
                if (IsPart(instruction, operand))
                {
                    parts.Add((Instruction)operand);
                    isWhole = true;
                }
            }

            if (isWhole)
            {
                (wholes ??= []).Add(instruction);
            }
        }

        if (wholes is null)
        {
            return;
        }

        var places = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        int start = block.Instructions.TakeWhile(static instruction => instruction is PhiInst).Count();
        for (int i = start; i < block.Instructions.Count; i++)
        {
            places[block.Instructions[i]] = i;
        }

        var after = new Dictionary<int, List<Instruction>>();
        var moved = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        foreach (var whole in wholes.Where(whole => !parts.Contains(whole)))
        {
            OrderNumbers(whole, places, after, moved);
        }

        if (moved.Count == 0)
        {
            return;
        }

        var code = new List<Instruction>(block.Instructions.Count);
        for (int i = 0; i < block.Instructions.Count; i++)
        {
            // (what is of phis alone and of other blocks' values comes after the phis)
            if (i == start && after.TryGetValue(-1, out var here))
            {
                code.AddRange(here);
            }

            if (!moved.Contains(block.Instructions[i]))
            {
                code.Add(block.Instructions[i]);
            }

            if (after.TryGetValue(i, out here))
            {
                code.AddRange(here);
            }
        }

        block.Instructions.Clear();
        block.Instructions.AddRange(code);
    }

    private void OrderNumbers(Instruction whole, Dictionary<Value, int> places, Dictionary<int, List<Instruction>> after, HashSet<Instruction> moved)
    {
        var operations = new List<Instruction>();
        var numbers = new List<Value>();
        Constant? constant = null;
        var open = new Stack<Value>([whole]);
        while (open.TryPop(out var value))
        {
            if (value == whole || IsPart(whole, value))
            {
                var operation = (Instruction)value;
                operations.Add(operation);
                open.Push(operation.Operands[1]);
                open.Push(operation.Operands[0]);
            }
            else if (value is Constant known && constant is null)
            {
                constant = known;
            }
            else
            {
                numbers.Add(value);
            }
        }

        if (numbers.Count < 3)
        {
            return;
        }

        // The first is one that no instruction of Arm64 takes along with the operation, where there is such a one: a product, or a number shifted by a constant
        Value[] ordered = [.. numbers.OrderBy(ReadyAt)];
        int first = Array.FindIndex(ordered, number => !IsTakenAlong(whole, number));
        if (first > 0)
        {
            ordered = [ordered[first], .. ordered[..first], .. ordered[(first + 1)..]];
        }

        int latency = Latency(whole), time = ReadyAt(ordered[0]);
        foreach (var number in ordered.AsSpan(1))
        {
            time = Math.Max(time, ReadyAt(number)) + latency;
        }

        if (time + (constant is null ? 0 : latency) >= _values[whole.Id].Time)
        {
            return;
        }

        if (constant is not null)
        {
            ordered = [.. ordered, constant];
        }

        operations.Reverse();
        int place = PlaceOf(ordered[0]);
        Value made = ordered[0];
        for (int i = 0; i < operations.Count; i++)
        {
            var operation = i == operations.Count - 1 ? whole : operations[i];
            operation.Operands = [made, ordered[i + 1]];
            place = Math.Max(place, PlaceOf(ordered[i + 1]));
            (after.TryGetValue(place, out var here) ? here : after[place] = []).Add(operation);
            moved.Add(operation);
            made = operation;
        }

        _values[whole.Id].Time = time;

        int PlaceOf(Value value) => places.GetValueOrDefault(value, -1);
    }

    private bool IsTakenAlong(Instruction operation, Value number) =>
        operation.Op == Opcode.Add && number is Instruction part &&
        part is { Op: Opcode.Shl or Opcode.LShr or Opcode.AShr, Operands: [_, ConstantInt] } or { Op: Opcode.Mul } && _values[part.Id].Uses == 1;
}
