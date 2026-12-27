namespace Rilica.AArch64.Lifting;

/// <summary>
/// The functions of an object that others branch to and that stay functions of their own: such a branch is a call and a
/// return then, and the code is there once.
/// </summary>
/// <remarks>
/// <para>
/// What a function branches to is part of it otherwise (<see cref="CodeGraph"/>). That is as good for a few instructions, but
/// assembly has functions of a few that set a register and go on in one of a thousand, eight of them for the same one, and
/// others that choose one of several long ones by what the processor has. The JIT does little for a method that has all of it.
/// </para>
/// <para>
/// Two that branch to each other could do so in a loop, and as calls would take of the stack in each turn. So a function from
/// which a way leads back to it through another one is none of these, nor one of which it is not known where it leads. The
/// same goes for one that ends the frame of what branches to it: it sets the stack pointer from a register that it has from
/// there.
/// </para>
/// </remarks>
internal sealed class SeparateFunctions
{
    /// <summary>The fewest instructions of such a function: a call takes about as long as twenty.</summary>
    private const int Fewest = 200;

    /// <summary>A function as its symbols say where it is.</summary>
    private sealed class Extent(CodePlace start)
    {
        public CodePlace Start => start;

        /// <summary>The offset after it.</summary>
        public int End { get; set; } = start.Offset;

        /// <summary>Whether what it leads to is not only functions like this one.</summary>
        public bool IsUnknown { get; set; }

        /// <summary>The registers that the stack pointer is written to, and those that it is set from, a bit for each.</summary>
        public (uint From, uint To) Stack { get; set; }

        /// <summary>The others that its code leads to, by a branch to any part of them or because it ends in front of them.</summary>
        public HashSet<Extent>? Followers { get; set; }
    }

    private readonly MachineCodeObject _source;
    private readonly Dictionary<ElfSection, Extent[]> _extents;
    private readonly Dictionary<CodePlace, bool> _isSeparate = [];

    public SeparateFunctions(MachineCodeObject source)
    {
        _source = source;
        var extents = new Dictionary<CodePlace, Extent>();
        foreach (var symbol in source.Code.Object.Symbols)
        {
            if (symbol is { Type: ElfSymbolType.Function, Size: > 0, Section: { } section } && source.IsCode(section))
            {
                var start = new CodePlace(section, (int)symbol.Value);
                if (!extents.TryGetValue(start, out var extent))
                {
                    extents.Add(start, extent = new Extent(start));
                }

                extent.End = Math.Max(extent.End, start.Offset + (int)symbol.Size);
            }
        }

        _extents = extents.Values.GroupBy(static extent => extent.Start.Section).ToDictionary(static of => of.Key, static of => of.OrderBy(static extent => extent.Start.Offset).ToArray());
        foreach (var inSection in _extents.Values)
        {
            // (one within another is a second entry, and the code is that of both)
            int end = 0;
            for (int i = 0; i < inSection.Length; end = Math.Max(end, inSection[i++].End))
            {
                if (i > 0 && inSection[i].Start.Offset < end)
                {
                    (inSection[i - 1].IsUnknown, inSection[i].IsUnknown) = (true, true);
                }
            }
        }
    }

    /// <summary>Whether a function of its own begins at a place.</summary>
    public bool BeginAt(CodePlace place)
    {
        if (!_isSeparate.TryGetValue(place, out bool isSeparate))
        {
            _isSeparate.Add(place, isSeparate = At(place) is { } extent && extent.Start == place && (extent.End - place.Offset) / A64Instruction.Size >= Fewest && StandsAlone(extent));
        }

        return isSeparate;
    }

    /// <summary>Whether no way leads from a function through others back to it, and it has what it needs of the stack.</summary>
    private bool StandsAlone(Extent function)
    {
        var seen = new HashSet<Extent>();
        var pending = new Stack<Extent>([function]);
        uint known = 0, needed = 0;
        while (pending.TryPop(out var extent))
        {
            var followers = FollowersOf(extent);
            if (extent.IsUnknown || followers.Contains(function))
            {
                return false;
            }

            known |= extent.Stack.From;
            needed |= extent.Stack.To;
            foreach (var follower in followers)
            {
                if (seen.Add(follower))
                {
                    pending.Push(follower);
                }
            }
        }

        return (needed & ~known) == 0;
    }

    private HashSet<Extent> FollowersOf(Extent extent)
    {
        if (extent.Followers is { } known)
        {
            return known;
        }

        // (a jump by a table goes to a part of the same function, or of one that it branches to as well)
        var followers = extent.Followers = [];
        var isEnd = false;
        for (var at = extent.Start; at.Offset < extent.End; at = at with { Offset = at.Offset + A64Instruction.Size })
        {
            if (_source.InstructionAt(at) is not { } instruction)
            {
                continue;
            }

            isEnd = instruction.Group == A64Group.branch_reg && instruction.Encoding != A64Encoding.BLR_64_branch_reg;
            if (instruction.Group is A64Group.condbranch or A64Group.compbranch or A64Group.testbranch || (instruction.Group == A64Group.branch_imm && instruction.op == 0))
            {
                isEnd = instruction.Group == A64Group.branch_imm;
                if (_source.PlaceOf(at, instruction) is { } target)
                {
                    Follow(target);
                }
            }
            else if (instruction.Group is A64Group.addsub_imm or A64Group.addsub_ext && instruction.S == 0 && instruction.Rn == Registers.StackPointer != (instruction.Rd == Registers.StackPointer))
            {
                var (from, to) = extent.Stack;
                extent.Stack = instruction.Rn == Registers.StackPointer ? (from | (1u << (int)instruction.Rd), to) : (from, to | (1u << (int)instruction.Rn));
            }
        }

        if (!isEnd)
        {
            Follow(extent.Start with { Offset = extent.End });
        }

        return followers;

        void Follow(CodePlace place)
        {
            if (At(place) is not { } other)
            {
                extent.IsUnknown = true;
            }
            else if (other != extent)
            {
                followers.Add(other);
            }
        }
    }

    /// <summary>The function that a place is part of, or null.</summary>
    private Extent? At(CodePlace place)
    {
        if (!_extents.TryGetValue(place.Section, out var inSection))
        {
            return null;
        }

        int next = Array.FindIndex(inSection, extent => extent.Start.Offset > place.Offset);
        var last = next == 0 ? null : inSection[next < 0 ? ^1 : next - 1];
        return last is not null && place.Offset < last.End ? last : null;
    }
}
