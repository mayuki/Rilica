using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// The variables that the default layout puts at the start of the data of a program with addresses of the host. Such a
/// program has the place of its data in a register and adds a variable's offset to it, and what a processor takes as
/// part of an instruction is limited: on Arm64 an access of a byte has 4 KiB of offset, one of 8 bytes 32 KiB, and the
/// address of a variable is one instruction within 4 KiB and two to three behind it. So those come first that loops of
/// the program use, and the smaller of two that are used alike.
/// </summary>
internal static class NearVariables
{
    /// <summary>The section that the default layout has for them, before all others.</summary>
    public const string Section = ".near";

    /// <summary>What is larger takes the room of too many others.</summary>
    private const long Largest = 4096;

    /// <summary>How much more an access counts, and any use in one loop more, as a power of two.</summary>
    private const int AccessShift = 3, LoopShift = 3;

    /// <summary>Loops in more loops than this count as much as in so many.</summary>
    private const int Deepest = 4;

    /// <summary>
    /// Moves those of the variables to a section of their own, in the order they are to have there, which is that of the
    /// chunks. One that the program names a section for stays there, and so does one that no code uses by its name.
    /// </summary>
    /// <param name="chunks">The variables: one a chunk, but for those with a section of their own.</param>
    /// <param name="takesZeroed">Whether variables that are zero at first may be among them.</param>
    public static List<InputChunk> PutFirst(List<InputChunk> chunks, IReadOnlyList<Module> modules, bool takesZeroed)
    {
        var uses = CountUses(modules);
        var near = new List<(InputChunk Chunk, double Uses)>();
        var others = new List<InputChunk>();
        foreach (var chunk in chunks)
        {
            // (with what its alignment takes from the others)
            long size = Math.Max(Math.Max(chunk.Size, chunk.Align), 1);
            if (size <= Largest && chunk.Members is [({ Section: null, IsThreadLocal: false } variable, _)] &&
                (takesZeroed || !chunk.Section.StartsWith(".bss.", StringComparison.Ordinal)) &&
                uses.TryGetValue(variable, out long count))
            {
                chunk.Section = Section + chunk.Section;
                near.Add((chunk, (double)count / size));
            }
            else
            {
                others.Add(chunk);
            }
        }

        // (a stable sort: what is used alike keeps the order of the link)
        return [.. near.OrderByDescending(static one => one.Uses).Select(static one => one.Chunk), .. others];
    }

    private static Dictionary<GlobalVariable, long> CountUses(IReadOnlyList<Module> modules)
    {
        var uses = new Dictionary<GlobalVariable, long>();
        foreach (var function in modules.SelectMany(static module => module.Functions))
        {
            int[] depths = LoopDepths(function);
            foreach (var block in function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    int shift = LoopShift * Math.Min(depths[block.Index], Deepest);
                    if (instruction is LoadInst or StoreInst or GetElementPtrInst)
                    {
                        shift += AccessShift;
                    }

                    foreach (var operand in instruction.Operands)
                    {
                        Count(operand, 1L << shift);
                    }
                }
            }
        }

        return uses;

        void Count(Value value, long weight)
        {
            switch (value)
            {
                case GlobalValue { Resolved: GlobalVariable variable }:
                    uses[variable] = uses.GetValueOrDefault(variable) + weight;
                    break;

                case GlobalValue { Resolved: GlobalAlias alias }:
                    Count(alias.Aliasee, weight);
                    break;

                case ConstantExpr expression:
                    Array.ForEach(expression.Operands, operand => Count(operand, weight));
                    break;
            }
        }
    }

    /// <summary>
    /// How many loops each block is in, by the order of the blocks alone, which is enough to tell what runs often: a jump
    /// back to a block makes all from there to the last such jump a loop, however many jump there.
    /// </summary>
    private static int[] LoopDepths(Function function)
    {
        var lastJumps = new int[function.Blocks.Count];
        Array.Fill(lastJumps, -1);
        foreach (var block in function.Blocks)
        {
            switch (block.Terminator)
            {
                case BranchInst branch:
                    JumpTo(branch.TrueTarget);
                    JumpTo(branch.FalseTarget);
                    break;

                case SwitchInst choice:
                    JumpTo(choice.DefaultTarget);
                    Array.ForEach(choice.Cases, one => JumpTo(one.Target));
                    break;

                case IndirectBrInst jump:
                    Array.ForEach(jump.Destinations, JumpTo);
                    break;
            }

            void JumpTo(BasicBlock? target)
            {
                if (target is not null && target.Index <= block.Index)
                {
                    lastJumps[target.Index] = block.Index;
                }
            }
        }

        var depths = new int[lastJumps.Length];
        var ending = new int[lastJumps.Length];
        for (int i = 0, depth = 0; i < depths.Length; i++)
        {
            if (lastJumps[i] >= 0)
            {
                depth++;
                ending[lastJumps[i]]++;
            }

            depths[i] = depth;
            depth -= ending[i];
        }

        return depths;
    }
}
