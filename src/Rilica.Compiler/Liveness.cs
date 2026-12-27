using System.Numerics;
using System.Runtime.InteropServices;

namespace Rilica.Compiler;

/// <summary>
/// Where a function's values are needed: which blocks are entered with a value, and from which it goes on. The values have numbers, as the
/// blocks do.
/// </summary>
/// <remarks>
/// Each value is followed from the blocks that read it back to the one that defines it, so that the work is as much as what is found, and
/// what is kept is stretches of blocks that follow each other. A function of 30,000 blocks has as many values, of which most are gone
/// after a block or two and some are there in all: a bit for each value in each block would be a billion of them, asked for again and
/// again until nothing changes. A value has bits all the same where its stretches would take more: one that is there from the beginning
/// to the end of a function has a gap at each early return.
/// </remarks>
internal sealed class Liveness
{
    private readonly int[][] _successors;

    // For each value the stretches of blocks that are entered with it, in their order. They are one behind the other here.
    // Those of many stretches have none, and a bit for each block instead
    private readonly List<(int First, int Last)> _stretches = [];
    private readonly int[] _of;
    private readonly Dictionary<int, ulong[]> _bits = [];

    /// <param name="successors">By the block: the others that it goes to.</param>
    /// <param name="definedIn">By the value: its block.</param>
    /// <param name="readIn">By the value: the blocks that read what another defines.</param>
    public Liveness(int[][] successors, int[] definedIn, List<int>?[] readIn)
    {
        _successors = successors;
        _of = new int[definedIn.Length + 1];
        Ends = new (int First, int Last)[definedIn.Length];
        Range = new (int First, int Last)[definedIn.Length];
        Array.Fill(Range, (0, -1));
        var predecessors = new List<int>[successors.Length];
        for (int b = 0; b < successors.Length; b++)
        {
            predecessors[b] = [];
        }

        for (int b = 0; b < successors.Length; b++)
        {
            foreach (int successor in successors[b])
            {
                predecessors[successor].Add(b);
            }
        }

        // (by the block: the last value that was found there)
        int[] seen = new int[successors.Length];
        Array.Fill(seen, -1);
        var found = new List<int>();
        for (int v = 0; v < definedIn.Length; v++)
        {
            _of[v] = _stretches.Count;
            (int first, int last) = (int.MaxValue, -1);
            found.Clear();
            foreach (int b in readIn[v] ?? [])
            {
                Add(b);
            }

            // (what is found is what is looked at next)
            for (int i = 0; i < found.Count; i++)
            {
                foreach (int predecessor in predecessors[found[i]])
                {
                    first = Math.Min(first, predecessor);
                    last = Math.Max(last, predecessor);
                    if (predecessor != definedIn[v])
                    {
                        Add(predecessor);
                    }
                }
            }

            Ends[v] = (first, last);
            AddStretches(v);

            void Add(int block)
            {
                if (seen[block] != v)
                {
                    seen[block] = v;
                    found.Add(block);
                }
            }
        }

        _of[^1] = _stretches.Count;

        void AddStretches(int v)
        {
            if (found.Count == 0)
            {
                return;
            }

            // In order: where they lie close together by going through all between them
            int lowest = found.Min(), highest = found.Max();
            if (highest - lowest < 16L * found.Count)
            {
                found.Clear();
                for (int b = lowest; b <= highest; b++)
                {
                    if (seen[b] == v)
                    {
                        found.Add(b);
                    }
                }
            }
            else
            {
                found.Sort();
            }

            Range[v] = (lowest, highest);
            int count = 1;
            for (int i = 1; i < found.Count; i++)
            {
                count += found[i] != found[i - 1] + 1 ? 1 : 0;
            }

            // (a stretch takes as much as 64 blocks)
            if (count > (successors.Length / 64) + 1)
            {
                var bits = _bits[v] = new ulong[(successors.Length + 63) / 64];
                foreach (int b in found)
                {
                    bits[b >> 6] |= 1UL << b;
                }

                return;
            }

            int first = lowest;
            for (int i = 1; i <= found.Count; i++)
            {
                if (i == found.Count || found[i] != found[i - 1] + 1)
                {
                    _stretches.Add((first, found[i - 1]));
                    first = i < found.Count ? found[i] : 0;
                }
            }
        }
    }

    /// <summary>By the value: the first and the last block from which it goes on to another; the last is -1 where there is none.</summary>
    public (int First, int Last)[] Ends { get; }

    /// <summary>By the value: the first and the last block that is entered with it; the last is -1 where there is none.</summary>
    public (int First, int Last)[] Range { get; }

    /// <summary>The blocks that are entered with a value, in their order. A phi's block is none of them: the edges write it.</summary>
    public IEnumerable<int> BlocksOf(int value)
    {
        if (_bits.TryGetValue(value, out ulong[]? bits))
        {
            for (int word = 0; word < bits.Length; word++)
            {
                for (ulong left = bits[word]; left != 0; left &= left - 1)
                {
                    yield return (word * 64) + BitOperations.TrailingZeroCount(left);
                }
            }

            yield break;
        }

        for (int i = _of[value]; i < _of[value + 1]; i++)
        {
            var (first, last) = _stretches[i];
            for (int b = first; b <= last; b++)
            {
                yield return b;
            }
        }
    }

    /// <summary>Whether a block is entered with a value.</summary>
    public bool IsInto(int block, int value)
    {
        if (block < Range[value].First || block > Range[value].Last)
        {
            return false;
        }

        var stretches = CollectionsMarshal.AsSpan(_stretches)[_of[value].._of[value + 1]];
        if (stretches.IsEmpty)
        {
            return ((_bits[value][block >> 6] >> block) & 1) != 0;
        }

        // The last of those that begin with the block or before it
        int low = 0, high = stretches.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            (low, high) = stretches[middle].First <= block ? (middle, high) : (low, middle - 1);
        }

        return block <= stretches[low].Last;
    }

    /// <summary>Whether a value is needed after a block's end. What an edge writes to a phi is read at the end, and not after it.</summary>
    public bool IsOutOf(int block, int value)
    {
        foreach (int successor in _successors[block])
        {
            if (IsInto(successor, value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The values that a block is entered with.</summary>
    public IEnumerable<int> Into(int block) => Enumerable.Range(0, Ends.Length).Where(v => IsInto(block, v));

    /// <summary>By the block: which of some values it is entered with, in the order that they are given in.</summary>
    public List<int>?[] IntoEach(IEnumerable<int> values)
    {
        var into = new List<int>?[_successors.Length];
        foreach (int v in values)
        {
            foreach (int b in BlocksOf(v))
            {
                (into[b] ??= []).Add(v);
            }
        }

        return into;
    }
}
