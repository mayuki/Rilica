using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>The registers of a loop that calls something now and then, as a decoder does that asks for more of its input.</summary>
/// <remarks>
/// <para>
/// A value that is needed after a call wants one of the registers that calls keep. Where there are more such values than registers, the
/// JIT has some in others, and stores them where they were read or written last before the call by the order of the code
/// (<c>LinearScan::spillInterval</c>). For a call on a way that a loop seldom takes that is in the loop itself: its counter then goes
/// through memory in each round, and the next round waits for it.
/// </para>
/// <para>
/// So these are set aside around the calls, as the values of an interpreter are (FunctionCompiler.Interpreters.cs): the store is in the
/// block that calls, and the value is in any register everywhere else.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>
    /// How much of the reads and writes of a value in its loops the stores and loads around calls may come to, and how often a call may be
    /// made for each round of its own loop, or for each time that a block runs that reads or writes the value. It is less than a half, which says nothing: a condition of which
    /// nothing is known is estimated so, and the call behind it may be made each time.
    /// </summary>
    private const double SeldomCall = 0.3;

    /// <summary>
    /// After how many calls of one loop a value may be needed: that each of so many is seldom made does not say that they are together. A
    /// <c>printf</c> has a call for each kind of argument, and makes a few for every one.
    /// </summary>
    private const int MostSeldomCalls = 32;

    /// <summary>
    /// How many values are looked at for this in all, at each call those that are there: a function with more has thousands of values over
    /// thousands of calls, and most of them in memory whatever is done.
    /// </summary>
    private const int MostAtCalls = 1 << 18;

    /// <summary>
    /// How often a block runs at least for each round of its loop, for its reads and writes to count. An estimate of blocks that run less
    /// says too little.
    /// </summary>
    private const double OftenInLoop = 0.25;

    /// <summary>
    /// Finds the values that loops read and write often and that are needed after calls that are made seldom, by what stands for all
    /// that is held in one local with them.
    /// </summary>
    /// <param name="tracked">The values that have locals.</param>
    /// <param name="number">By the instruction: its place among them.</param>
    /// <param name="united">By the value: the one that stands for all that are held in its local.</param>
    /// <param name="written">By the value: when it is written.</param>
    /// <param name="lastRead">By the value and the block: when the block reads it last.</param>
    private HashSet<int> FindValuesAcrossSeldomCalls(
        List<Instruction> tracked, int[] number, int[] united, int[] written, Dictionary<long, int> lastRead, Liveness live)
    {
        if (HasJumps || !_function.Blocks.Exists(static block => block.Instructions.Exists(static i => i is CallInst)))
        {
            return [];
        }

        var dominators = new Dominators(_function);
        var frequencies = BlockFrequencies.Of(_function, dominators);
        if (FrequenciesInLoops(dominators, frequencies, out int[] loops) is not { } often)
        {
            return [];
        }

        // What it costs to set each aside, and how often the most frequent of the calls is made that it is needed after, in all and for
        // each round of the loop that the call is in, and how many there are in one loop
        double[] aside = new double[tracked.Count], called = new double[tracked.Count], calledInRound = new double[tracked.Count];
        int[] crossed = new int[tracked.Count];
        var crossedInLoop = new Dictionary<(int Value, int Loop), int>();
        int most = 0, looked = 0;
        int[] held = [.. Enumerable.Range(0, tracked.Count).Where(v => IsHeldInRegister(tracked[v]))];
        var computed = held.ToLookup(v => tracked[v].Parent.Index);
        var into = live.IntoEach(held);
        foreach (var block in _function.Blocks)
        {
            foreach (var made in block.Instructions.OfType<CallInst>().Where(call => LeavesFewRegisters(call) && !IsTailCall(call)))
            {
                var there = into[block.Index] ?? [];
                looked += there.Count + computed[block.Index].Count();
                if (looked > MostAtCalls)
                {
                    return [];
                }

                var across = there.Concat(computed[block.Index]).Where(v => IsAcross(made, v)).Select(v => united[v]).ToHashSet();
                most = Math.Max(most, across.Count);
                double inRound = loops[block.Index] is >= 0 and var header ? frequencies[block.Index] / frequencies[header] : 1;
                foreach (int v in across)
                {
                    aside[v] += 2 * frequencies[block.Index];
                    called[v] = Math.Max(called[v], frequencies[block.Index]);
                    calledInRound[v] = Math.Max(calledInRound[v], inRound);

                    var inLoop = (v, loops[block.Index]);
                    crossed[v] = Math.Max(crossed[v], crossedInLoop[inLoop] = crossedInLoop.GetValueOrDefault(inLoop) + 1);
                }
            }
        }

        if (most <= RegistersThatCallsKeep)
        {
            return [];
        }

        // How often the loops read and write it, and how often the most frequent of the blocks runs that does
        double[] uses = new double[tracked.Count], used = new double[tracked.Count];
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is PhiInst phi)
                {
                    // (the copies on the edges into its block)
                    for (int i = 0; i < phi.Operands.Length; i++)
                    {
                        if (NumberOf(phi) is >= 0 and var p && NumberOf(phi.Operands[i]) is >= 0 and var source && united[p] != united[source])
                        {
                            int from = phi.IncomingBlocks[i].Index;
                            double copies = often[from] / Math.Max(1, dominators.Successors[from].Length);
                            Use(p, copies);
                            Use(source, copies);
                        }
                    }

                    continue;
                }

                if (NumberOf(instruction) is >= 0 and var own)
                {
                    Use(own, often[block.Index]);
                }

                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (NumberOf(OperandOf(instruction, i)) is >= 0 and var read)
                    {
                        Use(read, often[block.Index]);
                    }
                }
            }
        }

        return [.. Enumerable.Range(0, tracked.Count)
            .Where(v => crossed[v] is > 0 and <= MostSeldomCalls && uses[v] > 0 && aside[v] <= SeldomCall * uses[v] &&
                (calledInRound[v] <= SeldomCall || called[v] <= SeldomCall * used[v]))
            .OrderByDescending(v => uses[v] - aside[v]).ThenBy(static v => v).Take(MostSetAside)];

        void Use(int v, double times)
        {
            uses[united[v]] += times;
            used[united[v]] = Math.Max(used[united[v]], times);
        }

        int NumberOf(Value value) => value is Instruction { Id: >= 0 } instruction ? number[instruction.Id] : -1;

        // Whether a value is there before a call and needed after it
        bool IsAcross(CallInst call, int v)
        {
            int b = call.Parent.Index, at = 2 * _evaluatedAt[call.Id];
            bool isThere = live.IsInto(b, v) || (tracked[v].Parent.Index == b && written[v] < at && _evaluatedAt[tracked[v].Id] != _evaluatedAt[call.Id]);
            return isThere && (live.IsOutOf(b, v) || (lastRead.TryGetValue(((long)v * _function.Blocks.Count) + b, out int last) && last > at));
        }
    }

    /// <summary>
    /// By the block: how often it runs, where that is in a loop and often there; or null where the function has no loop. An interpreter's
    /// loop is none here: which of its instructions run is not to be told, and most of the long ones call something.
    /// </summary>
    /// <param name="loops">By the block: the innermost loop that it is in, by the block that all ways into that come through, or -1.</param>
    private double[]? FrequenciesInLoops(Dominators dominators, double[] frequencies, out int[] loops)
    {
        double[]? often = null;
        loops = new int[frequencies.Length];
        Array.Fill(loops, -1);
        var sizes = new int[frequencies.Length];
        foreach (var (header, _, inside) in dominators.Loops())
        {
            often ??= new double[frequencies.Length];
            bool isInterpreter = inside.Any(block => _function.Blocks[block].Terminator is SwitchInst or IndirectBrInst && dominators.Successors[block].Length >= LeastWaysOfInterpreter);
            foreach (int block in inside)
            {
                // (the innermost loop that it is in)
                if (sizes[block] == 0 || inside.Count < sizes[block])
                {
                    (sizes[block], loops[block]) = (inside.Count, header);
                    often[block] = !isInterpreter && frequencies[block] >= OftenInLoop * frequencies[header] ? frequencies[block] : 0;
                }
            }
        }

        return often;
    }

    /// <summary>Whether the value's local is one for a general register.</summary>
    private bool IsHeldInRegister(Instruction value) => value.Type is not StructType && TypeOf(value) is CilType.I4 or CilType.I8 or CilType.Ptr;
}
