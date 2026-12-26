using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Has a checksum that a program keeps in 64 bits go from one instruction to the next as the 32 bits that it is, before a
/// function is compiled: <c>unsigned long sum; … crc32x(sum, word)</c>, which is how zlib has it.
/// </summary>
/// <remarks>
/// <para>Such an instruction gives a number of 32 bits, and takes the low half of a register. In C for AArch64 it costs
/// nothing to keep that in 64, since the instruction clears the upper half itself. The JIT does not count on that and
/// clears it by an instruction of its own (<c>mov w7, w7</c>), which the next checksum waits for: a loop of
/// <c>crc32x</c> took a third longer.</para>
/// <para>So a phi gets 32 bits where nothing that comes into it has more, and a checksum is among that, or among what
/// comes into another such phi that it is joined to. A checksum takes it as it is, and anything else what it was, widened
/// there. Every other phi stays, and so does a function that has none of these instructions.</para>
/// </remarks>
internal sealed class ChecksumSums
{
    /// <summary>How many operations are followed to know that a value has no more than 32 bits.</summary>
    private const int Depth = 6;

    private readonly Function _function;
    private readonly IntType _int32 = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
    private readonly IntType _int64 = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };

    /// <summary>What has 32 bits now, by what had 64 in its place: the phis, and the checksums.</summary>
    private readonly Dictionary<Value, Value> _narrow = [];

    /// <summary>The same by what was the low half of one, which nothing needs any more.</summary>
    private readonly Dictionary<Value, Value> _halves = [];

    /// <summary>What a value was widened or cut to in a block already.</summary>
    private readonly Dictionary<(BasicBlock Block, Value Value), Instruction> _converted = [];

    private ChecksumSums(Function function) => _function = function;

    public static void Run(Function function)
    {
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => SumOf(i) is not null)))
        {
            var sums = new ChecksumSums(function);
            if (sums.FindPhis() is { Count: > 0 } phis)
            {
                sums.Rewrite(phis);
            }
        }
    }

    /// <summary>Which operand is the sum of an instruction that is a checksum, and null of any other.</summary>
    private static int? SumOf(Instruction instruction) => instruction switch
    {
        CallInst { Callee: InlineAsm asm } when InlineAssembly.TryParse(asm) is { Kind: InlineAssemblyKind.Checksum } parsed => parsed.Sources.Sum,
        CallInst { IntrinsicName: { } name } when FunctionCompiler.IsChecksum(name) => 0,
        _ => null,
    };

    // ---- Which phis ----

    private HashSet<PhiInst> FindPhis()
    {
        // All that can be, taken to be so until something comes into one that is not
        var narrow = _function.Blocks.SelectMany(static block => block.Instructions).OfType<PhiInst>()
            .Where(static phi => phi.Type is IntType { Bits: 64 }).ToHashSet();
        while (narrow.RemoveWhere(phi => !phi.Operands.All(value => IsNarrow(value, narrow, Depth))) > 0)
        {
        }

        // And of those the ones that a checksum comes into, with all that they are joined to
        var found = narrow.Where(static phi => phi.Operands.Any(IsChecksum)).ToHashSet();
        for (int before = 0; before != found.Count;)
        {
            before = found.Count;
            foreach (var phi in narrow)
            {
                if (found.Contains(phi))
                {
                    found.UnionWith(phi.Operands.OfType<PhiInst>());
                }
                else if (phi.Operands.OfType<PhiInst>().Any(found.Contains))
                {
                    found.Add(phi);
                }
            }
        }

        return found;
    }

    private static bool IsChecksum(Value value) =>
        value is Instruction instruction && (SumOf(instruction) ?? (instruction is { Op: Opcode.ZExt, Operands: [Instruction of] } ? SumOf(of) : null)) is not null;

    private static bool IsNarrow(Value value, HashSet<PhiInst> phis, int depth) => value switch
    {
        ConstantInt constant => constant.Value <= uint.MaxValue,
        PhiInst phi => phis.Contains(phi),
        Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: <= 32 } }] } => true,
        Instruction { Op: Opcode.And, Operands: [var left, var right] } when depth > 0 =>
            IsNarrow(left, phis, depth - 1) || IsNarrow(right, phis, depth - 1),
        Instruction { Op: Opcode.Or or Opcode.Xor, Operands: [var left, var right] } when depth > 0 =>
            IsNarrow(left, phis, depth - 1) && IsNarrow(right, phis, depth - 1),
        Instruction instruction => SumOf(instruction) is not null,
        _ => false,
    };

    // ---- And what is put in their place ----

    private void Rewrite(HashSet<PhiInst> phis)
    {
        // First what has 32 bits in the place of what had 64, of the same operands
        foreach (var block in _function.Blocks)
        {
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var old = block.Instructions[i];
                Instruction? narrow = old switch
                {
                    PhiInst phi when phis.Contains(phi) =>
                        new PhiInst { Type = _int32, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks, Operands = phi.Operands },
                    CallInst { Type: IntType { Bits: 64 } } call when SumOf(call) is not null => new CallInst
                    {
                        Type = _int32, Op = Opcode.Call, Callee = call.Callee, FunctionType = call.FunctionType, Operands = call.Operands,
                        ArgumentAttributes = call.ArgumentAttributes, IsTailCall = call.IsTailCall,
                    },
                    _ => null,
                };
                if (narrow is not null)
                {
                    (narrow.Name, narrow.Parent, narrow.Location) = (old.Name, block, old.Location);
                    _narrow[old] = block.Instructions[i] = narrow;
                }
            }
        }

        foreach (var block in _function.Blocks)
        {
            block.Instructions.RemoveAll(i =>
                i is { Op: Opcode.Trunc, Type: IntType { Bits: 32 } } && _narrow.TryGetValue(i.Operands[0], out var narrow) && _halves.TryAdd(i, narrow));
        }

        // Then the operands. What a phi takes is converted at the end of the block it comes from, and so after the others
        foreach (var block in _function.Blocks)
        {
            RewriteOperands(block);
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var phi in block.Instructions.TakeWhile(static i => i is PhiInst).Cast<PhiInst>().ToArray())
            {
                bool isNarrow = phi.Type is IntType { Bits: 32 } && _narrow.ContainsValue(phi);
                phi.Operands = [.. phi.Operands.Zip(phi.IncomingBlocks, (value, from) =>
                    isNarrow ? Narrow(value, from) : _halves.GetValueOrDefault(value) ?? (_narrow.TryGetValue(value, out var narrow) ? Widened(narrow, from) : value))];
            }
        }
    }

    private void RewriteOperands(BasicBlock block)
    {
        for (int i = 0; i < block.Instructions.Count; i++)
        {
            var instruction = block.Instructions[i];
            if (instruction is PhiInst || !instruction.Operands.Any(value => _narrow.ContainsKey(value) || _halves.ContainsKey(value)))
            {
                continue;
            }

            int? sum = SumOf(instruction);
            Value[] operands = [.. instruction.Operands];
            for (int k = 0; k < operands.Length; k++)
            {
                if (_halves.TryGetValue(operands[k], out var narrow))
                {
                    operands[k] = narrow;
                }
                else if (_narrow.TryGetValue(operands[k], out narrow))
                {
                    operands[k] = k == sum || instruction.Op == Opcode.Trunc ? narrow : Widened(narrow, block, ref i);
                }
            }

            instruction.Operands = operands;
        }
    }

    /// <summary>One of them as the 64 bits that it was, for the instruction at a place of a block and those after it.</summary>
    private Instruction Widened(Value narrow, BasicBlock block, ref int place)
    {
        if (!_converted.TryGetValue((block, narrow), out var wide))
        {
            wide = Converted(Opcode.ZExt, _int64, narrow, block, place++);
            _converted.Add((block, narrow), wide);
        }

        return wide;
    }

    private Instruction Widened(Value narrow, BasicBlock from)
    {
        int end = from.Instructions.Count - 1;
        return Widened(narrow, from, ref end);
    }

    /// <summary>What comes into a phi of 32 bits from a block, by what came into the one of 64.</summary>
    private Value Narrow(Value value, BasicBlock from)
    {
        if (_narrow.TryGetValue(value, out var narrow))
        {
            return narrow;
        }

        if (value is ConstantInt constant)
        {
            return new ConstantInt { Type = _int32, Value = constant.Value };
        }

        if (value is Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: 32 } } half] })
        {
            return half;
        }

        if (!_converted.TryGetValue((from, value), out var cut))
        {
            cut = Converted(Opcode.Trunc, _int32, value, from, from.Instructions.Count - 1);
            _converted.Add((from, value), cut);
        }

        return cut;
    }

    private static Instruction Converted(Opcode op, IntType type, Value value, BasicBlock block, int place)
    {
        var converted = new Instruction { Type = type, Op = op, Operands = [value], Parent = block, Location = block.Instructions[place].Location };
        block.Instructions.Insert(place, converted);
        return converted;
    }
}
