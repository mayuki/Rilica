using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Looks a function up before the loop that calls it, and not at each turn, where the loop calls it through a pointer that stays
/// the same, before a function is compiled: <c>qsort</c> compares through the pointer it was given.
/// </summary>
/// <remarks>
/// <para>A pointer to a function is a number in the program's table. A call loads where the table is, asks whether it has such
/// an entry and whether that is of the type called, and loads the function's address: about ten instructions, and values that
/// take registers from the arguments. In the loop remains the call of an address, and one question whether there is one.</para>
/// <para>That a pointer is of no function of the type is still told by the call, with the same words: the lookup only gives a
/// number that says so (<c>Ops.CalleeOf</c>). A loop may have no turn, or none that calls. What the lookup does see earlier is
/// the table itself: a callback that is freed while such a loop runs is still called by it. A pointer to a function of a native
/// library that is unloaded meanwhile is no better.</para>
/// <para>For programs with addresses of the host. The functions of a kernel's modules come and go while it runs.</para>
/// </remarks>
internal static class CalleesBeforeLoops
{
    /// <summary>The operation that looks a pointer up, for the type that a number stands for.</summary>
    internal const string Callee = "rilica.callee";

    private static readonly IntType s_int32 = FunctionLowering.IntegerOf(32), s_int64 = FunctionLowering.IntegerOf(64);

    /// <summary>A loop: the block that every way into it leads through, and all of its blocks.</summary>
    private sealed record Loop(int Header, HashSet<int> Blocks);

    public static void Run(ModuleCompiler module, Function function)
    {
        if (!module.UsesHostAddresses)
        {
            return;
        }

        // (a pointer that is one of two functions is compared with them, KnownPointers)
        var calls = function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>()
            .Where(call => call is { IsMustTail: false, Callee: Argument or Instruction } && module.CalleesOf(call) is null).ToList();
        if (calls.Count == 0)
        {
            return;
        }

        var dominators = new Dominators(function);
        var loops = LoopsOf(dominators);
        var lookups = new Dictionary<(Value Pointer, int Type, int Block), CallInst>();
        foreach (var call in calls)
        {
            // The outermost of the loops around the call that the pointer comes into from outside
            var pointer = call.Callee;
            var loop = loops.Where(loop => loop.Blocks.Contains(call.Parent.Index) && !(pointer is Instruction made && loop.Blocks.Contains(made.Parent.Index)))
                .MaxBy(static loop => loop.Blocks.Count);
            if (loop is null)
            {
                continue;
            }

            // Every way to the header leads through the pointer's block, and so does every way to the last block before the header
            int type = module.TypeId(module.LowerStrictly(call.FunctionType)), before = dominators[loop.Header];
            if (!lookups.TryGetValue((pointer, type, before), out var lookup))
            {
                lookups[(pointer, type, before)] = lookup = Lookup(pointer, type);
                var block = function.Blocks[before];
                (lookup.Parent, lookup.Location) = (block, call.Location);
                block.Instructions.Insert(block.Instructions.Count - 1, lookup);
            }

            call.Callee = lookup;
        }
    }

    private static CallInst Lookup(Value pointer, int type)
    {
        Value[] operands = [pointer, new ConstantInt { Type = s_int32, Value = (uint)type }];
        var signature = new FunctionType { Return = s_int64, Params = Array.ConvertAll(operands, static operand => operand.Type) };
        return new CallInst
        {
            Type = s_int64,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = pointer.Type, Name = "llvm." + Callee, FunctionType = signature, Linkage = Linkage.External },
            Operands = operands,
        };
    }

    /// <summary>The loops of a function: for each block that a block after it leads back to, all that lead there.</summary>
    private static List<Loop> LoopsOf(Dominators dominators)
    {
        var loops = new Dictionary<int, Loop>();
        foreach (int last in dominators.Order)
        {
            foreach (int header in dominators.Successors[last].Where(successor => dominators.IsDominatedBy(last, successor)))
            {
                if (!loops.TryGetValue(header, out var loop))
                {
                    loops[header] = loop = new Loop(header, [header]);
                }

                var next = new Stack<int>([last]);
                while (next.TryPop(out int block))
                {
                    if (loop.Blocks.Add(block))
                    {
                        foreach (int predecessor in dominators.Predecessors[block])
                        {
                            next.Push(predecessor);
                        }
                    }
                }
            }
        }

        return [.. loops.Values];
    }
}
