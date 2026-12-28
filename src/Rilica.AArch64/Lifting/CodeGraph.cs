namespace Rilica.AArch64.Lifting;

/// <summary>Instructions of a function that run one after another, and where the code goes from the last of them.</summary>
internal sealed class CodeBlock(CodePlace start)
{
    public CodePlace Start => start;

    public List<A64Instruction> Instructions { get; } = [];

    /// <summary>
    /// The block that follows where the last instruction does not go elsewhere; null where the code does not go on: after
    /// a return, or where there is no instruction.
    /// </summary>
    public CodeBlock? Next { get; set; }

    /// <summary>The block that the last instruction branches to; null for one that does not branch, or to another function.</summary>
    public CodeBlock? Target { get; set; }

    /// <summary>
    /// The blocks that the last instruction may go to whose place is in a register: those of a table, or the one that the
    /// function itself has put there. None where it is not known, or no place of the function.
    /// </summary>
    public IReadOnlyList<CodeBlock> Targets { get; set; } = [];

    /// <summary>
    /// The functions one of which the last instruction calls by a register, as far as they are known; none for one that calls
    /// no function so, or one of any.
    /// </summary>
    public IReadOnlyList<CodePlace> Callees { get; set; } = [];

    /// <summary>All blocks that may run after this one.</summary>
    public IEnumerable<CodeBlock> Followers => ((CodeBlock?[])[Next, Target]).OfType<CodeBlock>().Concat(Targets).Distinct();

    public CodePlace PlaceOf(int instruction) => start with { Offset = start.Offset + (instruction * A64Instruction.Size) };
}

/// <summary>
/// A function in machine code: all that direct branches reach from its entry in the object, whatever other names are
/// passed. What two entries share is part of both, but for long functions (<see cref="SeparateFunctions"/>).
/// </summary>
internal sealed class CodeGraph
{
    /// <summary>How the code goes on after an instruction.</summary>
    /// <param name="GoesOn">With the next instruction, or that may be.</param>
    /// <param name="IsBranch">Whether it may go elsewhere, also to another function. (A call comes back.)</param>
    /// <param name="Target">The place in this function where a branch goes; null for one to another.</param>
    private readonly record struct Flow(bool GoesOn, bool IsBranch = false, CodePlace? Target = null)
    {
        public bool IsPlain => GoesOn && !IsBranch;
    }

    private CodeGraph(List<CodeBlock> blocks) => Blocks = blocks;

    /// <summary>
    /// The blocks, that of the entry first, in an order in which one that leads to it is before each of the others (a
    /// reverse postorder).
    /// </summary>
    public IReadOnlyList<CodeBlock> Blocks { get; }

    /// <summary>Follows the code from an entry.</summary>
    /// <param name="jumps">
    /// Where the jumps go whose places are in registers, as far as that is known: it takes a translation to find it
    /// (<see cref="FunctionLifter"/>), which may show more code, and more such jumps.
    /// </param>
    /// <param name="calls">The same of the calls whose functions are in registers. Such a call ends a block.</param>
    /// <param name="parts">The long functions that are part of this one where it branches to them.</param>
    /// <param name="comesBack">Whether the function may come back that an instruction at a place calls by its name.</param>
    public static CodeGraph Of(
        MachineCodeObject source, CodePlace entry, IReadOnlyDictionary<CodePlace, List<CodePlace>> jumps, IReadOnlyDictionary<CodePlace, List<CodePlace>> calls,
        IReadOnlySet<CodePlace> parts, Func<CodePlace, A64Instruction, bool> comesBack)
    {
        // Where instructions begin that something branches to, and where the runs of them end
        var starts = new HashSet<CodePlace> { entry };
        var ends = new Dictionary<CodePlace, Flow>();
        var seen = new HashSet<CodePlace>();
        var pending = new Stack<CodePlace>([entry]);
        while (pending.TryPop(out var at))
        {
            for (; seen.Add(at); at = After(at))
            {
                if (source.InstructionAt(at) is not { } instruction)
                {
                    break;
                }

                var flow = FlowOf(source, at, instruction, comesBack);
                if (flow.Target is { } to && to != entry && source.SeparateFunctions.BeginAt(to) && !parts.Contains(to))
                {
                    flow = flow with { Target = null };
                }

                if (flow.IsPlain && !calls.ContainsKey(at))
                {
                    continue;
                }

                ends.Add(at, flow);
                foreach (var target in TargetsOf(at, flow))
                {
                    if (starts.Add(target))
                    {
                        pending.Push(target);
                    }
                }

                if (flow.GoesOn && starts.Add(After(at)))
                {
                    pending.Push(After(at));
                }

                break;
            }
        }

        var blocks = starts.ToDictionary(static start => start, static start => new CodeBlock(start));
        foreach (var block in blocks.Values)
        {
            for (var at = block.Start; source.InstructionAt(at) is { } instruction;)
            {
                block.Instructions.Add(instruction);
                if (ends.TryGetValue(at, out var flow))
                {
                    block.Next = flow.GoesOn ? blocks[After(at)] : null;
                    block.Target = flow.Target is { } target ? blocks[target] : null;
                    block.Targets = jumps.TryGetValue(at, out var places) ? [.. places.Select(place => blocks[place])] : [];
                    block.Callees = calls.TryGetValue(at, out var callees) ? [.. callees] : [];
                    break;
                }

                at = After(at);
                if (blocks.TryGetValue(at, out var next))
                {
                    block.Next = next;
                    break;
                }
            }
        }

        return new CodeGraph(InOrder(blocks[entry]));

        IEnumerable<CodePlace> TargetsOf(CodePlace at, Flow flow) =>
            flow.Target is { } target ? [target] : jumps.TryGetValue(at, out var places) ? places : [];
    }

    private static CodePlace After(CodePlace place) => place with { Offset = place.Offset + A64Instruction.Size };

    private static Flow FlowOf(MachineCodeObject source, CodePlace at, A64Instruction instruction, Func<CodePlace, A64Instruction, bool> comesBack)
    {
        // Nothing runs after what is no instruction, or none that the processor has
        if (!A64Processor.Has(instruction))
        {
            return new Flow(GoesOn: false);
        }

        const uint always = 14;
        return instruction.Group switch
        {
            A64Group.branch_imm when instruction.op == 0 => new Flow(GoesOn: false, IsBranch: true, source.PlaceOf(at, instruction)),
            A64Group.branch_imm => new Flow(GoesOn: comesBack(at, instruction)),
            A64Group.condbranch when instruction.cond >= always => new Flow(GoesOn: false, IsBranch: true, source.PlaceOf(at, instruction)),
            A64Group.condbranch or A64Group.compbranch or A64Group.testbranch => new Flow(GoesOn: true, IsBranch: true, source.PlaceOf(at, instruction)),
            A64Group.branch_reg => new Flow(GoesOn: instruction.Encoding == A64Encoding.BLR_64_branch_reg),

            // (a system call goes on. What the others ask of a debugger or of what runs above the program, nobody does)
            A64Group.exception => new Flow(GoesOn: instruction.Encoding is A64Encoding.SVC_EX_exception or A64Encoding.HVC_EX_exception or A64Encoding.SMC_EX_exception),
            _ => new Flow(GoesOn: true),
        };
    }

    private static List<CodeBlock> InOrder(CodeBlock entry)
    {
        var order = new List<CodeBlock>();
        var seen = new HashSet<CodeBlock>();
        var path = new Stack<(CodeBlock Block, bool IsLeft)>([(entry, false)]);
        while (path.TryPop(out var top))
        {
            if (top.IsLeft)
            {
                order.Add(top.Block);
                continue;
            }

            if (!seen.Add(top.Block))
            {
                continue;
            }

            path.Push((top.Block, true));

            // (what is pushed last is gone into first, and so comes after the other in the end: the block that follows in the
            // code is to come first)
            foreach (var follower in top.Block.Followers)
            {
                path.Push((follower, false));
            }
        }

        order.Reverse();
        return order;
    }
}
