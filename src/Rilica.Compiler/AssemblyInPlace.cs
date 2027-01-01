using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>Puts the instructions of short pieces of inline assembly in the place of their calls, before anything is compiled.</summary>
/// <remarks>
/// A piece of inline assembly is a function of its own that is translated from machine code (<see cref="Function.IsInlineAssembly"/>). What
/// it gives of several values goes through memory, whether the JIT inlines its method or not, since that is how functions of C give more
/// than one here. A native compiler has it in registers. Numbers of many words are multiplied by a piece for each word (Mbed TLS's
/// <c>MULADDC</c>), which hands the carry and two pointers on to the next: each word waited for the memory three times.
/// <para>
/// A piece that jumps forwards is put in place with its blocks. FFmpeg reads each bit of an H.264 stream's CABAC that has a context by
/// such a piece, which takes the state of the reader from the structure and gives seven values: as a function it was a fifth of the time
/// of the decoder.
/// </para>
/// </remarks>
internal static class AssemblyInPlace
{
    /// <summary>The most instructions of a piece that is put in place, and the most of a function that such are put into.</summary>
    private const int MostOfPiece = 200, MostOfFunction = 3000;

    /// <returns>How many calls there were of what is in its place now.</returns>
    public static int Run(LinkedProgram program, IReadOnlyList<DefinedFunction> functions)
    {
        // (a piece without jumps has its instructions here, and one with jumps none: its blocks are copied)
        var pieces = functions.Select(static target => target.Function).Where(static function => function.IsInlineAssembly)
            .Select(static piece => (Piece: piece, Body: BodyOf(piece) ?? (IsGraphForPlace(piece) ? [] : null))).Where(static piece => piece.Body is not null)
            .ToDictionary(static piece => piece.Piece, static piece => piece.Body!);
        if (pieces.Count == 0)
        {
            return 0;
        }

        int count = 0;
        var called = new HashSet<Function>();
        foreach (var function in functions.Select(static target => target.Function).Where(function => !pieces.ContainsKey(function)))
        {
            int size = function.Blocks.Sum(static block => block.Instructions.Count);
            var now = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);

            // (blocks are added behind the one that is looked at, and are looked at in their turn)
            for (int at = 0; at < function.Blocks.Count; at++)
            {
                var block = function.Blocks[at];
                for (int i = 0; i < block.Instructions.Count; i++)
                {
                    if (block.Instructions[i] is not CallInst { Callee: Function callee } call || program.ResolveFunction(callee) is not DefinedFunction { Function: var piece } || !pieces.TryGetValue(piece, out var body))
                    {
                        continue;
                    }

                    int length = body.Count > 0 ? body.Count : piece.Blocks.Sum(static block => block.Instructions.Count);
                    if (size + length > MostOfFunction || !IsOfType(call, piece))
                    {
                        called.Add(piece);
                        continue;
                    }

                    size += length;
                    count++;
                    if (body.Count == 0)
                    {
                        // The rest of the block is a block of its own, behind the piece's
                        PutGraph(function, block, i, call, piece, now);
                        break;
                    }

                    block.Instructions.RemoveAt(i);
                    var copies = CopyOf(piece, body, call, now);
                    block.Instructions.InsertRange(i, copies);
                    i += copies.Count - 1;
                }
            }

            if (now.Count > 0)
            {
                Replace(function, now);
            }
        }

        // What nothing calls any more is not compiled
        foreach (var module in program.Modules)
        {
            module.Functions.RemoveAll(function => pieces.ContainsKey(function) && !called.Contains(function));
        }

        return count;
    }

    /// <summary>Whether a call gives a piece what it takes, and takes what it gives. (The types of two modules are two objects each.)</summary>
    private static bool IsOfType(CallInst call, Function piece) =>
        call.Type.ToString() == piece.FunctionType.Return.ToString()
        && call.Operands.Select(static operand => operand.Type.ToString()).SequenceEqual(piece.Arguments.Select(static argument => argument.Type.ToString()));

    /// <summary>The instructions of a piece up to its return, or null for one that stays a function.</summary>
    /// <remarks>
    /// That is one that is long, that jumps, that calls another function, or that has memory of its own. One that only loads stays one as
    /// well where its loads are not volatile (it has more than a few): in a loop that waits for another thread by it, the JIT could do them
    /// once, before the loop.
    /// </remarks>
    private static List<Instruction>? BodyOf(Function piece)
    {
        var body = new List<Instruction>();
        var passed = new HashSet<BasicBlock>();
        for (var block = piece.Blocks[0]; passed.Add(block);)
        {
            var terminator = block.Terminator;
            body.AddRange(block.Instructions.Where(instruction => instruction != terminator));
            if (body.Count > MostOfPiece || body.Exists(static instruction => instruction is PhiInst or AllocaInst or UnsupportedInst or CallInst { IntrinsicName: null }))
            {
                return null;
            }

            // (a function that was translated from machine code begins with a block that only leads to its first instruction)
            switch (terminator)
            {
                case BranchInst { FalseTarget: null, TrueTarget: var next }:
                    block = next;
                    break;
                case { Op: Opcode.Ret }:
                    if (body.Exists(static instruction => instruction is LoadInst { IsVolatile: false }) && !body.Exists(static instruction => instruction is StoreInst))
                    {
                        return null;
                    }

                    body.Add(terminator);
                    return body;
                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>Whether a piece that jumps is put in place with its blocks: one that jumps only forwards and has one end.</summary>
    /// <remarks>
    /// What keeps a piece without jumps a function keeps this one as well (<see cref="BodyOf"/>). One that jumps back stays a function: as a
    /// rule that is a loop, whose time is in the loop and not in the call. So does one with several ends, as <c>asm goto</c> has one for
    /// each label of C: nothing would take apart what they give.
    /// </remarks>
    private static bool IsGraphForPlace(Function piece)
    {
        int count = 0, ends = 0;
        bool stores = false, loads = false;
        var passed = new HashSet<BasicBlock>();
        foreach (var block in piece.Blocks)
        {
            passed.Add(block);
            count += block.Instructions.Count;
            if (count > MostOfPiece || block.Instructions.Exists(static instruction => instruction is AllocaInst or UnsupportedInst or CallInst { IntrinsicName: null }))
            {
                return false;
            }

            stores |= block.Instructions.Exists(static instruction => instruction is StoreInst);
            loads |= block.Instructions.Exists(static instruction => instruction is LoadInst { IsVolatile: false });
            switch (block.Terminator)
            {
                // (no jump leads to a block that was passed, so there is no loop)
                case BranchInst branch when !passed.Contains(branch.TrueTarget) && (branch.FalseTarget is null || !passed.Contains(branch.FalseTarget)):
                    break;
                case { Op: Opcode.Ret }:
                    ends++;
                    break;
                default:
                    return false;
            }
        }

        return ends == 1 && piece.Blocks.Count > 1 && (stores || !loads);
    }

    /// <summary>Puts the blocks of a piece that jumps in the place of a call. What was behind the call in its block is a block of its own then.</summary>
    private static void PutGraph(Function function, BasicBlock block, int at, CallInst call, Function piece, Dictionary<Value, Value> now)
    {
        var rest = function.InsertBlock(block.Index + 1, new BasicBlock { Type = block.Type });
        rest.Instructions.AddRange(block.Instructions.Skip(at + 1));
        block.Instructions.RemoveRange(at, block.Instructions.Count - at);
        foreach (var instruction in rest.Instructions)
        {
            instruction.Parent = rest;
        }

        // Where the block led, the rest of it leads now
        foreach (var phi in function.Blocks.SelectMany(static other => other.Instructions).OfType<PhiInst>())
        {
            if (Array.IndexOf(phi.IncomingBlocks, block) >= 0)
            {
                phi.IncomingBlocks = Array.ConvertAll(phi.IncomingBlocks, from => from == block ? rest : from);
            }
        }

        var copyOf = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        foreach (var (argument, operand) in piece.Arguments.Zip(call.Operands))
        {
            copyOf[argument] = operand;
        }

        foreach (var from in piece.Blocks)
        {
            copyOf[from] = function.InsertBlock(rest.Index, new BasicBlock { Type = from.Type });
        }

        // (a phi may take what a later block computes, so all instructions are there before any has its operands)
        var copies = new List<(Instruction From, Instruction Copy)>();
        foreach (var from in piece.Blocks)
        {
            var to = (BasicBlock)copyOf[from];
            foreach (var instruction in from.Instructions)
            {
                var copy = instruction switch
                {
                    { Op: Opcode.Ret } => new BranchInst { Type = new VoidType(), Op = Opcode.Br, TrueTarget = rest },
                    BranchInst branch => new BranchInst
                    {
                        Type = branch.Type,
                        Op = branch.Op,
                        TrueTarget = (BasicBlock)copyOf[branch.TrueTarget],
                        FalseTarget = branch.FalseTarget is { } other ? (BasicBlock)copyOf[other] : null,
                        TrueWeight = branch.TrueWeight,
                        FalseWeight = branch.FalseWeight,
                        Operands = [.. branch.Operands],
                    },
                    _ => instruction.Copy(),
                };
                (copy.Parent, copy.Location) = (to, call.Location);
                to.Instructions.Add(copy);
                copies.Add((instruction, copy));
                copyOf[instruction] = copy;
            }
        }

        foreach (var (from, copy) in copies)
        {
            if (from.Op == Opcode.Ret)
            {
                if (from.Operands is [var result])
                {
                    now[call] = copyOf.GetValueOrDefault(result, result);
                }

                continue;
            }

            copy.Operands = Array.ConvertAll(copy.Operands, operand => copyOf.GetValueOrDefault(operand, operand));
            if (copy is PhiInst phi)
            {
                phi.IncomingBlocks = Array.ConvertAll(phi.IncomingBlocks, way => (BasicBlock)copyOf[way]);
            }
        }

        block.Instructions.Add(new BranchInst { Type = new VoidType(), Op = Opcode.Br, TrueTarget = (BasicBlock)copyOf[piece.Blocks[0]], Parent = block, Location = call.Location });
    }

    /// <summary>The instructions of a piece with a call's arguments. What stands for the call's result is noted.</summary>
    private static List<Instruction> CopyOf(Function piece, List<Instruction> body, CallInst call, Dictionary<Value, Value> now)
    {
        var copyOf = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        foreach (var (argument, operand) in piece.Arguments.Zip(call.Operands))
        {
            copyOf[argument] = operand;
        }

        var copies = new List<Instruction>();
        foreach (var instruction in body)
        {
            var operands = Array.ConvertAll(instruction.Operands, operand => copyOf.GetValueOrDefault(operand, operand));
            if (instruction.Op == Opcode.Ret)
            {
                if (operands is [var result])
                {
                    now[call] = result;
                }

                break;
            }

            var copy = instruction.Copy();
            (copy.Operands, copy.Parent, copy.Location) = (operands, call.Parent, call.Location);
            copies.Add(copy);
            copyOf[instruction] = copy;
        }

        return copies;
    }

    /// <summary>Has a function take what stands for the results of calls, and of several values in one the value itself.</summary>
    private static void Replace(Function function, Dictionary<Value, Value> now)
    {
        foreach (var block in function.Blocks)
        {
            foreach (var part in block.Instructions.OfType<ExtractValueInst>())
            {
                if (now.ContainsKey(part.Operands[0]) && ElementOf(now[part.Operands[0]], part.Indices) is { } element)
                {
                    now[part] = element;
                }
            }
        }

        foreach (var block in function.Blocks)
        {
            block.Instructions.RemoveAll(now.ContainsKey);
            foreach (var instruction in block.Instructions)
            {
                instruction.Operands = Array.ConvertAll(instruction.Operands, Now);
                if (instruction is CallInst call)
                {
                    call.Callee = Now(call.Callee);
                }
            }
        }

        // (a piece may take what another gave)
        Value Now(Value value)
        {
            while (now.TryGetValue(value, out var other))
            {
                value = other;
            }

            return value;
        }
    }

    /// <summary>A value that was put into a structure, or null where it is not seen which.</summary>
    private static Value? ElementOf(Value whole, int[] indices)
    {
        while (whole is InsertValueInst insert)
        {
            if (insert.Indices.AsSpan().SequenceEqual(indices))
            {
                return insert.Operands[1];
            }

            if (insert.Indices.AsSpan().StartsWith(indices) || indices.AsSpan().StartsWith(insert.Indices))
            {
                return null;
            }

            whole = insert.Operands[0];
        }

        return null;
    }
}
