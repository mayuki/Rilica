using System.Collections;
using System.Reflection.Metadata;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// The values that rest in memory while a loop runs that has no use for them: they are written there on the way into the
/// loop, and read on each way out of it on which they are needed again.
/// </summary>
/// <remarks>
/// <para>The JIT gives registers to the values that its counts say are used most, and to those that come first. A function that
/// runs long and is called seldom is compiled while it runs (on-stack replacement), at the first of its loops that has turned
/// often enough, and has counts of that loop only. Of the loops that follow, or that are inside, it knows nothing: the values
/// of the first keep their registers while they run, and their own are read from the stack and written back at every turn.
/// That is how bzip2 sorts a block. In memory a value has no register to keep.</para>
/// <para>It is worth it only where many rest over a loop that would have use for the registers and that turns often for each
/// time that it is entered, which a loop that has another in it is more likely to do.</para>
/// <para>Not where code is compiled ahead (<see cref="MethodLimits.Split"/> is off for that): it has no counts, so all loops
/// weigh the same and the registers go to the inner ones already.</para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    // What a way from one block to another moves between a local and its place in memory
    private readonly Dictionary<(int From, int To), List<(int Local, int Place, bool IsBack)>> _rests = [];
    private readonly HashSet<int> _hasRests = [];

    /// <summary>
    /// Finds what rests over which loops. Every value has the number of the one that it shares a local with
    /// (<paramref name="united"/>), and <paramref name="lastRead"/> has a key for each value and block that reads it.
    /// </summary>
    private void PlanRests(List<Instruction> tracked, int[] united, int[][] slotsOf, Dictionary<long, int> lastRead, BitArray[] liveIn)
    {
        var dominators = new Dominators(_function);
        var loops = LoopsOf(dominators, out var predecessors);
        var least = _module.Options.LeastValuesForRest;
        bool isForAll = least is (0, 0);
        if (loops.Count < 2 && !isForAll)
        {
            return;
        }

        // The blocks that read or write what each local holds. A phi is written at the end of the blocks before its own
        var touched = new HashSet<int>[tracked.Count];
        for (int v = 0; v < touched.Length; v++)
        {
            touched[v] = [];
        }

        foreach (long read in lastRead.Keys)
        {
            touched[united[(int)(read / _function.Blocks.Count)]].Add((int)(read % _function.Blocks.Count));
        }

        for (int v = 0; v < touched.Length; v++)
        {
            var held = touched[united[v]];
            held.Add(tracked[v].Parent.Index);
            if (tracked[v] is PhiInst phi)
            {
                held.UnionWith(phi.IncomingBlocks.Select(static block => block.Index));
            }
        }

        var places = new Dictionary<int, int>();
        var restsOver = new Dictionary<int, List<HashSet<int>>>();
        foreach (var (header, body) in loops.OrderByDescending(static loop => loop.Value.Count).ThenBy(static loop => loop.Key))
        {
            if (!isForAll && !loops.Keys.Any(other => other != header && body.Contains(other)))
            {
                continue;
            }

            int used = 0;
            var resting = new List<int>();
            for (int v = 0; v < tracked.Count; v++)
            {
                int held = united[v];
                bool isUsed = touched[held].Overlaps(body);
                if (isUsed)
                {
                    used += held == v ? 1 : 0;
                }
                else if (liveIn[header][v] && tracked[v].Type is IntType { Bits: <= 64 } or PointerType &&
                    (isForAll || loops.Values.Any(other => touched[held].Any(block => other.Contains(block) && !body.Contains(block)))) &&
                    !(restsOver.TryGetValue(held, out var over) && over.Exists(outer => outer.IsSupersetOf(body))))
                {
                    resting.Add(v);
                }
            }

            if (used < least.Used || resting.Count < least.Resting)
            {
                continue;
            }

            foreach (int v in resting)
            {
                if (!restsOver.TryGetValue(united[v], out var over))
                {
                    restsOver[united[v]] = over = [];
                }

                over.Add(body);
                int local = slotsOf[united[v]][0];
                if (!places.TryGetValue(local, out int place))
                {
                    places[local] = place = NewLocal(_locals[local]);
                }

                foreach (int before in predecessors[header].Where(block => !body.Contains(block)))
                {
                    Add(before, header, (local, place, IsBack: false));
                }

                foreach (int block in body)
                {
                    foreach (int after in dominators.Successors[block].Where(successor => !body.Contains(successor) && liveIn[successor][v]))
                    {
                        Add(block, after, (local, place, IsBack: true));
                    }
                }
            }
        }

        void Add(int from, int to, (int Local, int Place, bool IsBack) move)
        {
            if (!_rests.TryGetValue((from, to), out var moves))
            {
                _rests[(from, to)] = moves = [];
            }

            moves.Add(move);
            _hasRests.Add(to);
        }
    }

    /// <summary>The loops of the function: the block that each is entered by, and all of its blocks.</summary>
    private Dictionary<int, HashSet<int>> LoopsOf(Dominators dominators, out List<int>[] predecessors)
    {
        var from = new List<int>[_function.Blocks.Count];
        for (int b = 0; b < from.Length; b++)
        {
            from[b] = [];
        }

        foreach (int block in dominators.Order)
        {
            foreach (int successor in dominators.Successors[block])
            {
                from[successor].Add(block);
            }
        }

        var loops = new Dictionary<int, HashSet<int>>();
        foreach (int block in dominators.Order)
        {
            foreach (int header in dominators.Successors[block].Where(successor => dominators.IsDominatedBy(block, successor)))
            {
                if (!loops.TryGetValue(header, out var body))
                {
                    loops[header] = body = [header];
                }

                var next = new Stack<int>([block]);
                while (next.TryPop(out int at))
                {
                    if (body.Add(at))
                    {
                        foreach (int before in from[at])
                        {
                            next.Push(before);
                        }
                    }
                }
            }
        }

        predecessors = from;
        return loops;
    }

    /// <summary>Reads back what is needed again on the way from one block to another, and puts to rest what is not.</summary>
    private void EmitRests(BasicBlock from, BasicBlock to)
    {
        if (!_rests.TryGetValue((from.Index, to.Index), out var moves))
        {
            return;
        }

        // Out of one loop and into the next: what comes back is there before it goes again
        foreach (var (local, place, _) in moves.Where(static move => move.IsBack))
        {
            EmitLocalAddress(place);
            _il.Emit(_locals[place] == CilType.I4 ? ILOpCode.Ldind_i4 : ILOpCode.Ldind_i8);
            _il.StoreLocal(local);
        }

        foreach (var (local, place, _) in moves.Where(static move => !move.IsBack))
        {
            EmitLocalAddress(place);
            _il.LoadLocal(local);
            _il.Emit(_locals[place] == CilType.I4 ? ILOpCode.Stind_i4 : ILOpCode.Stind_i8);
        }
    }
}
