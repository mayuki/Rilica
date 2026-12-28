using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// How often each block of a function runs for each time that the function is called, as far as that can be told without running it:
/// from its loops, its branches and the weights that the program gives them (<c>__builtin_expect</c>).
/// </summary>
/// <remarks>
/// A branch goes each way half of the time, but for one that leaves a loop, which it does an eighth as often as it stays, one to a place from where
/// the program only ends, and one that a count which goes down takes at 0. A <c>switch</c> goes to each of its cases as often as to another. LLVM's own estimate
/// (<c>BranchProbabilityInfo.cpp</c>) is made of the same rules, with some more.
/// </remarks>
internal static class BlockFrequencies
{
    /// <summary>How often a way out of a loop is taken, for once that a way that stays in it is.</summary>
    private const double Leaving = 1.0 / 8;

    /// <summary>
    /// How often a count that goes down by one (<c>if (--left == 0)</c>) is 0, for once that it is not: what is counted so is the bits that
    /// are left of a byte or a word, or the bytes of a buffer. It is more than the once in eight of a byte: what goes by this
    /// (FunctionCompiler.SeldomCalls.cs) is to gain something for that too.
    /// </summary>
    private const double CountedDown = 1.0 / 5;

    /// <summary>The least that such a count is set to again in its loop: of one that is seen to be set to less nothing is known.</summary>
    private const int LeastCount = 7;

    /// <summary>How many phis are looked at for that.</summary>
    private const int MostPhis = 32;

    /// <summary>How many times the ways around the loops are followed: no loop runs longer than that.</summary>
    private const int Rounds = 16;

    public static double[] Of(Function function, Dominators dominators) => Of(function, dominators, out _);

    /// <param name="shares">By the block: how often it goes to each of its successors, for once that it runs.</param>
    public static double[] Of(Function function, Dominators dominators, out double[][] shares)
    {
        var blocks = function.Blocks;
        int count = blocks.Count;

        // The innermost loop of each block (a loop is found before those in it)
        var loops = new List<IReadOnlySet<int>>();
        var loopOf = new int[count];
        Array.Fill(loopOf, -1);
        foreach (var (_, _, inside) in dominators.Loops())
        {
            foreach (int block in inside)
            {
                loopOf[block] = loopOf[block] < 0 || inside.Count < loops[loopOf[block]].Count ? loops.Count : loopOf[block];
            }

            loops.Add(inside);
        }

        // The blocks from where the program only ends
        var ends = new bool[count];
        for (int i = dominators.Order.Count - 1; i >= 0; i--)
        {
            int block = dominators.Order[i];
            ends[block] = blocks[block].Terminator.Op == Opcode.Unreachable ||
                (dominators.Successors[block] is { Length: > 0 } successors && Array.TrueForAll(successors, successor => ends[successor]));
        }

        var ways = shares = new double[count][];
        foreach (int block in dominators.Order)
        {
            ways[block] = WaysOf(block);
        }

        // (what goes back to a block before this one is counted there in the round after)
        double[] frequencies = [], back = new double[count];
        for (int round = 0; round < Rounds; round++)
        {
            frequencies = back;
            frequencies[0]++;
            back = new double[count];
            foreach (int block in dominators.Order)
            {
                var successors = dominators.Successors[block];
                for (int i = 0; i < successors.Length; i++)
                {
                    (dominators.IsBefore(block, successors[i]) ? frequencies : back)[successors[i]] += frequencies[block] * ways[block][i];
                }
            }
        }

        return frequencies;

        double[] WaysOf(int block)
        {
            var successors = dominators.Successors[block];
            var each = new double[successors.Length];
            switch (blocks[block].Terminator)
            {
                case BranchInst { FalseTarget: { } other, TrueWeight: var weight, FalseWeight: var otherWeight } branch when weight + (ulong)otherWeight > 0:
                    each[Array.IndexOf(successors, branch.TrueTarget.Index)] += weight;
                    each[Array.IndexOf(successors, other.Index)] += otherWeight;
                    break;

                case SwitchInst { DefaultTarget: var other, Cases: var targets }:
                    var cases = targets.CountBy(static each => each.Target.Index).ToDictionary();
                    for (int i = 0; i < each.Length; i++)
                    {
                        each[i] = cases.GetValueOrDefault(successors[i]) + (successors[i] == other.Index ? 1 : 0);
                    }

                    Reduce();
                    break;

                default:
                    Array.Fill(each, 1);
                    if (AtZeroOfCount(blocks[block].Terminator) is var (atZero, count) && !Array.Exists(successors, IsLeaving) && !IsSetToLittle(count))
                    {
                        each[Array.IndexOf(successors, atZero.Index)] = CountedDown;
                    }

                    Reduce();
                    break;
            }

            double all = each.Sum();
            return all > 0 ? Array.ConvertAll(each, way => way / all) : each;

            bool IsLeaving(int successor) => loopOf[block] >= 0 && !loops[loopOf[block]].Contains(successor);

            // Whether a count is one of a few in the loop, as far as that is seen
            bool IsSetToLittle(Value count)
            {
                var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
                var open = new Stack<Value>([count]);
                while (open.TryPop(out var value))
                {
                    if (seen.Count == MostPhis)
                    {
                        return true;
                    }

                    switch (value)
                    {
                        case ConstantInt number when number.Value < LeastCount:
                            return true;
                        case PhiInst phi when seen.Add(phi):
                            foreach (var (from, set) in phi.IncomingBlocks.Zip(phi.Operands))
                            {
                                if (loopOf[block] < 0 || loops[loopOf[block]].Contains(from.Index))
                                {
                                    open.Push(set);
                                }
                            }

                            break;
                    }
                }

                return false;
            }

            void Reduce()
            {
                if (successors.Length > 1)
                {
                    for (int i = 0; i < each.Length; i++)
                    {
                        each[i] *= ends[successors[i]] ? 0 : IsLeaving(successors[i]) ? Leaving : 1;
                    }
                }
            }
        }
    }

    /// <summary>Where a branch goes if a number is 0 after 1 was taken from it, and that number, or null for any other branch.</summary>
    private static (BasicBlock AtZero, Value Count)? AtZeroOfCount(Instruction terminator) =>
        terminator is BranchInst { FalseTarget: { } otherwise } branch && branch.TrueTarget != otherwise &&
        branch.Operands is [ICmpInst { Predicate: IntPredicate.Eq or IntPredicate.Ne, Operands: [Instruction { Op: Opcode.Add } left, ConstantInt { IsZero: true }] } compare] &&
        left.Operands is [var count, ConstantInt { Bits: <= 64, SExtValue: -1 }]
            ? (compare.Predicate == IntPredicate.Eq ? branch.TrueTarget : otherwise, count)
            : null;
}
