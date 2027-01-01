using System.Reflection.Metadata;
using System.Runtime.InteropServices;

namespace Rilica.Compiler.Emit;

/// <content>Leaves out the code that nothing leads to.</content>
internal sealed partial class ILBuilder
{
    /// <summary>
    /// The instructions without those that neither the method's start nor that of a region leads to: the jump behind a switch that has a case for every
    /// value, and the place that the program says is never reached. (The builder keeps them, as places in its code are counted in instructions.)
    /// </summary>
    /// <remarks>
    /// The JIT drops them by itself, but they cost a method its profile under Native AOT. Its compiler writes such a method anew, with a short loop in the
    /// place of each of them and with long jumps (<c>SubstitutedILProvider</c>), so that no count of the profile is at its old place any more, and the JIT
    /// uses none of them (<c>EfficientEdgeCountReconstructor::Propagate</c>, "IL did not match").
    /// </remarks>
    private ReadOnlySpan<Instruction> Reached()
    {
        ReadOnlySpan<Instruction> instructions = CollectionsMarshal.AsSpan(_instructions);
        var placeOf = new int[_labels];
        for (int i = 0; i < instructions.Length; i++)
        {
            if (instructions[i].Kind == Kind.Label)
            {
                placeOf[instructions[i].Operand] = i;
            }
        }

        var left = new Stack<int>();
        left.Push(0);
        foreach (var region in _regions)
        {
            left.Push(placeOf[region.Try.Id]);
            left.Push(placeOf[region.Handler.Id]);
            if (region.Filter is { } filter)
            {
                left.Push(placeOf[filter.Id]);
            }
        }

        var isReached = new bool[instructions.Length];
        while (left.TryPop(out int place))
        {
            for (; place < instructions.Length && !isReached[place]; place++)
            {
                isReached[place] = true;
                ref readonly var instruction = ref instructions[place];
                if (instruction.Kind == Kind.Branch)
                {
                    left.Push(placeOf[instruction.Operand]);
                }
                else if (instruction.Kind == Kind.Switch)
                {
                    foreach (var target in instruction.Targets!)
                    {
                        left.Push(placeOf[target.Id]);
                    }
                }

                if (EndsCode(in instruction))
                {
                    break;
                }
            }
        }

        if (!isReached.Contains(false))
        {
            return instructions;
        }

        // (labels and marks are of the place and no code: a region may end at a label that nothing leads to, and what a mark says is of all that follows it)
        var reached = new List<Instruction>(instructions.Length);
        for (int i = 0; i < instructions.Length; i++)
        {
            if (isReached[i] || instructions[i].Kind is Kind.Label or Kind.Mark)
            {
                reached.Add(instructions[i]);
            }
        }

        return CollectionsMarshal.AsSpan(reached);
    }

    /// <summary>Whether what is behind an instruction is not run after it.</summary>
    private static bool EndsCode(in Instruction instruction) => instruction.Kind is Kind.None or Kind.Branch
        && instruction.Op is ILOpCode.Br or ILOpCode.Leave or ILOpCode.Ret or ILOpCode.Throw or ILOpCode.Rethrow or ILOpCode.Endfinally or ILOpCode.Endfilter;
}
