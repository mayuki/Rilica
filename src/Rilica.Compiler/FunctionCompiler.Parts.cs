using System.Collections;
using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <summary>
/// A function compiled as several methods (<see cref="MethodPlan"/>): the function's own, and one for each part.
/// </summary>
/// <remarks>
/// <para>
/// Every method has the function's locals, and a value has the same local in all of them. A part's method takes the
/// arguments of the function that it reads and, after them, the locals it needs as they are where it is called: those that
/// hold something there and that its code may read before it writes them. It returns a number: 0 where the function returned, and
/// otherwise in which way (<see cref="Way"/>) the code goes on outside it. Before it returns it writes the locals it has
/// written on that way, and that hold something at the block where the code goes on, to a place in the function's frame, and the
/// function's method reads them from there after the call; so does the value the function returns. A local of a method is so a
/// local for the JIT, in a register wherever the JIT has one: nothing is in memory but on the way from one method to another.
/// </para>
/// <para>
/// What a local holds at a block is known of the locals that values share by their lifetimes (the values that are
/// live into the block, and its phis), and of the offsets that are kept. Of every other local it is not, and such a
/// local is handed over wherever it was written or may be read, but for those of one instruction's code.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    private sealed class Part
    {
        public required ILBuilder Il { get; init; }

        /// <summary>The block the part is entered at; null for the function's own method.</summary>
        public BasicBlock? Entry { get; init; }

        /// <summary>The numbers of its blocks, in the order in which their code follows.</summary>
        public List<int> Blocks { get; } = [];

        /// <summary>Where the code of its blocks ends and that begins which returns.</summary>
        public int BlocksEnd { get; set; }

        /// <summary>In the function's method: where the part is called.</summary>
        public ILLabel Call { get; init; }

        /// <summary>The edges by which its code goes on outside the part.</summary>
        public List<Exit> Exits { get; } = [];

        /// <summary>The ways in which it returns to the function's method, that which runs most often first.</summary>
        public List<Way> Ways { get; } = [];

        public bool Returns { get; set; }
        public DebugLocation? MarkedLine { get; set; }
        public MethodDef? Method { get; set; }

        /// <summary>How many parameters its method has.</summary>
        public int Parameters { get; set; }
    }

    /// <summary>
    /// An edge out of a part, the label of the code that returns for it, and what is still to be assigned to the phis of the
    /// block that it leads to: values that the function's method has.
    /// </summary>
    private sealed record Exit(BasicBlock From, BasicBlock To, ILLabel Label, List<Copy> Left);

    /// <summary>
    /// How a part returns for some of its exits: the block that they lead to, the locals that it hands back, which are those
    /// that it wrote on the way there, and what the function's method assigns after that.
    /// </summary>
    private sealed record Way(BasicBlock To, List<int> Handed, List<Copy> Left, List<Exit> Exits);

    /// <summary>In how many ways a part returns for one block at most.</summary>
    private const int MostWaysToBlock = 3;

    private readonly MethodPlan? _plan;
    private Part[] _parts = [];
    private int _part;

    // Where in the frame the parts hand back what they wrote: by the local, and by a number below zero for what is no local
    private const int ReturnedPlace = -1, FramePlace = -2;
    private readonly Dictionary<int, long> _handed = [];
    private long _handedBase, _handedSize;

    // What the sharing of locals knew: the values with locals, the number of each, and what is live into a block
    private List<Instruction>? _liveValues;
    private int[] _liveNumber = [];
    private Liveness? _live;
    private readonly HashSet<int> _sharedLocals = [];

    /// <summary>
    /// After <see cref="Compile"/>: the plan to compile the function again by, where its methods are past what the
    /// JIT optimizes and another plan may do better; null where what was compiled stands.
    /// </summary>
    public MethodPlan? NextPlan { get; private set; }

    /// <summary>After <see cref="Compile"/>: how many methods the function was compiled to.</summary>
    public int Methods => Math.Max(_parts.Length, 1);

    private bool IsSplit => _plan is { IsSplit: true };

    private void BeginParts()
    {
        if (!IsSplit)
        {
            for (int i = 0; i < _labels.Length; i++)
            {
                _labels[i] = _il.DefineLabel();
            }

            return;
        }

        _parts = new Part[_plan!.Entries.Length];
        _parts[0] = new Part { Il = _il };
        for (int part = 1; part < _parts.Length; part++)
        {
            _parts[part] = new Part { Il = new ILBuilder(), Entry = _function.Blocks[_plan.Entries[part]], Call = _il.DefineLabel() };
        }

        for (int i = 0; i < _labels.Length; i++)
        {
            var part = _parts[_plan.PartOf[i]];
            part.Blocks.Add(i);
            _labels[i] = part.Il.DefineLabel();
        }

        // A part begins at its entry, which need not be the first of its blocks
        for (int part = 1; part < _parts.Length; part++)
        {
            _parts[part].Il.Branch(ILOpCode.Br, _labels[_parts[part].Entry!.Index]);
        }
    }

    /// <summary>Goes on in the method of a part: what is emitted from now on is its code.</summary>
    private void EnterPart(int part)
    {
        if (part == _part)
        {
            return;
        }

        _parts[_part].MarkedLine = _markedLine;
        _part = part;
        _il = _parts[part].Il;
        _markedLine = _parts[part].MarkedLine;

        // (what the code of the function's method has in locals beside its places in memory, another method has not)
        _restsHeld = 0;
    }

    /// <summary>
    /// The label that the code being emitted goes to for a successor that has no phis: the block's own where it is of the same
    /// method, the call of the block's part from the function's method, and from a part the code that returns for it.
    /// </summary>
    private ILLabel LabelOf(BasicBlock from, BasicBlock to)
    {
        if (IsLeft(to))
        {
            return ExitTo(from, to, []);
        }

        int target = IsSplit ? _plan!.PartOf[to.Index] : 0;
        return target == _part ? _labels[to.Index]
            : _parts[target].Entry == to ? _parts[target].Call
            : throw new CompileException($"block {to.Index} is entered from outside its part and is not the part's entry");
    }

    /// <summary>Whether the code being emitted is that of a part, and a block is not of it.</summary>
    private bool IsLeft(BasicBlock to) => _part != 0 && _plan!.PartOf[to.Index] != _part;

    /// <summary>Whether a value is one that the function's method has where it called the part whose code is emitted.</summary>
    private bool IsInFunctionsMethod(Value value) => _part != 0 && value switch
    {
        Instruction instruction => _slots.ContainsKey(instruction) && _plan!.PartOf[instruction.Parent.Index] != _part,
        ConstantInt or ConstantFloat or ConstantNull or ConstantZero or ConstantUndef => true,
        _ => false,
    };

    private ILLabel ExitTo(BasicBlock from, BasicBlock to, List<Copy> left)
    {
        var exits = _parts[_part].Exits;
        if (exits.Find(exit => exit.From == from && exit.To == to) is { } known)
        {
            return known.Label;
        }

        var label = _il.DefineLabel();
        exits.Add(new Exit(from, to, label, left));
        return label;
    }

    /// <summary>True where the code of a block is followed by that of another: the next block, in the same method.</summary>
    private bool Follows(BasicBlock from, BasicBlock to) =>
        to.Index == from.Index + 1 && (!IsSplit || _plan!.PartOf[to.Index] == _plan.PartOf[from.Index]);

    /// <summary>A return in a part: the value is handed to the function's method, which returns it.</summary>
    private void EmitReturnFromPart(Instruction instruction)
    {
        if (instruction.Operands.Length == 1)
        {
            var attributes = _function.ReturnAttributes;
            var type = CilTypes.Of(instruction.Operands[0].Type);
            EmitHandedAddress(ReturnedPlace, type);

            // (what compared the elements gives them as wide as those were, and the function's type does not)
            EmitTyped(
                instruction.Operands[0],
                attributes.ZeroExtend ? Extension.Zero : attributes.SignExtend ? Extension.Sign : Extension.Any);
            EmitHand(type);
        }

        _parts[_part].Returns = true;
        _il.LoadConstant(0);
        _il.Emit(ILOpCode.Ret);
    }

    /// <summary>
    /// Pushes the address of the place in the frame where a local, or the value returned, is handed over. The places
    /// follow each other without gaps, whatever their sizes are: the frame has as many bytes for them as the locals have.
    /// </summary>
    private void EmitHandedAddress(int local, CilType type)
    {
        if (!_handed.TryGetValue(local, out long offset))
        {
            int size = CilTypes.SizeOf(type);
            offset = _handedSize;
            if (offset + size > _plan!.Measured.Reserve)
            {
                throw new CompileException("the frame has no room for what the parts of the function hand over");
            }

            _handedSize = offset + size;
            _handed[local] = offset;
        }

        _il.LoadLocal(FrameAddressLocal);
        EmitAddToAddress(_handedBase + offset);
    }

    /// <summary>Stores the value on the stack at the address under it.</summary>
    private void EmitHand(CilType type)
    {
        switch (type)
        {
            case CilType.I4:
                _il.Emit(ILOpCode.Stind_i4);
                break;
            case CilType.I8:
                _il.Emit(ILOpCode.Stind_i8);
                break;
            case CilType.R4:
                _il.Emit(ILOpCode.Stind_r4);
                break;
            case CilType.R8:
                _il.Emit(ILOpCode.Stind_r8);
                break;
            case CilType.Ptr:
                _il.Emit(ILOpCode.Stind_i);
                break;
            case var vector when CilTypes.IsVector(vector):
                _il.Unaligned(1);
                _il.EmitToken(ILOpCode.Stobj, _module.VectorToken(vector), 2, 0);
                break;
            default:
                _il.EmitToken(ILOpCode.Call, _module.Ops("Store128", SigType.Void, SigType.NativeInt, _module.Sig(CilType.I128)), 2, 0);
                break;
        }
    }

    /// <summary>Loads what was handed over at the address on the stack.</summary>
    private void EmitTake(CilType type)
    {
        switch (type)
        {
            case CilType.I4:
                _il.Emit(ILOpCode.Ldind_i4);
                break;
            case CilType.I8:
                _il.Emit(ILOpCode.Ldind_i8);
                break;
            case CilType.R4:
                _il.Emit(ILOpCode.Ldind_r4);
                break;
            case CilType.R8:
                _il.Emit(ILOpCode.Ldind_r8);
                break;
            case CilType.Ptr:
                _il.Emit(ILOpCode.Ldind_i);
                break;
            case var vector when CilTypes.IsVector(vector):
                _il.Unaligned(1);
                _il.EmitToken(ILOpCode.Ldobj, _module.VectorToken(vector), 1, 1);
                break;
            default:
                _il.EmitToken(ILOpCode.Call, _module.Ops("Load128", _module.Sig(CilType.I128), SigType.NativeInt), 1, 1);
                break;
        }
    }

    /// <summary>
    /// The locals among some that hold something where a block begins, or of which that is not known.
    /// </summary>
    private List<int> HeldAt(BasicBlock block, IEnumerable<int> locals)
    {
        var live = new HashSet<int>();
        if (_liveValues is not null)
        {
            foreach (int v in _live!.Into(block.Index))
            {
                live.UnionWith(_slots[_liveValues[v]]);
            }

            foreach (var instruction in block.Instructions)
            {
                if (instruction is not PhiInst)
                {
                    break;
                }

                if (_liveNumber[instruction.Id] >= 0)
                {
                    live.UnionWith(_slots[instruction]);
                }
            }
        }

        var held = new List<int>();
        foreach (int local in locals)
        {
            // (A local that one instruction's code writes and reads holds nothing from one block to another)
            if (_scratchLocals.Contains(local))
            {
                continue;
            }

            if (OffsetHeldAt(block, local) ?? (!_sharedLocals.Contains(local) || live.Contains(local)))
            {
                held.Add(local);
            }
        }

        return held;
    }

    /// <summary>
    /// Finds in how many ways a part returns: its exits, those together that lead to the same block, hand back the same and leave
    /// the same to be assigned.
    /// </summary>
    private void FindWays(int number)
    {
        var part = _parts[number];
        var written = WrittenBefore(part);
        var frequencies = _plan!.Frequencies;
        var ways = new List<Way>();
        foreach (var exit in part.Exits)
        {
            var handed = HeldAt(exit.To, written[exit.From.Index]);
            if (ways.Find(way => way.To == exit.To && way.Handed.SequenceEqual(handed) && IsSame(way.Left, exit.Left)) is { } same)
            {
                same.Exits.Add(exit);
            }
            else
            {
                ways.Add(new Way(exit.To, handed, exit.Left, [exit]));
            }
        }

        // The most common ones for each block stay apart, and the others are one
        double Frequency(Way way) => way.Exits.Sum(exit => frequencies[exit.From.Index]);
        foreach (var group in ways.OrderByDescending(Frequency).GroupBy(static way => way.To))
        {
            Way[] all = [.. group];
            bool isTooMany = all.Length > MostWaysToBlock;
            part.Ways.AddRange(isTooMany ? all[..(MostWaysToBlock - 1)] : all);
            if (isTooMany)
            {
                Exit[] rest = [.. all[(MostWaysToBlock - 1)..].SelectMany(static way => way.Exits)];
                var handed = HeldAt(group.Key, new SortedSet<int>(rest.SelectMany(exit => written[exit.From.Index].Concat(exit.Left.Select(static copy => copy.Target)))));
                part.Ways.Add(new Way(group.Key, handed, [], [.. rest]));
            }
        }

        Way[] inOrder = [.. part.Ways.OrderByDescending(Frequency)];
        part.Ways.Clear();
        part.Ways.AddRange(inOrder);

        static bool IsSame(List<Copy> some, List<Copy> others) =>
            some.Count == others.Count && some.Zip(others).All(static pair =>
                pair.First.Target == pair.Second.Target && pair.First.SourceLeaf == pair.Second.SourceLeaf &&
                (pair.First.Source == pair.Second.Source ||
                    (pair.First.Source is ConstantInt a && pair.Second.Source is ConstantInt b && a.Type == b.Type && a.Value == b.Value)));
    }

    /// <summary>
    /// By the block of a part: the locals that the part has written on some way from its entry to the block's end. (What is
    /// written through a local's address counts.)
    /// </summary>
    private Dictionary<int, SortedSet<int>> WrittenBefore(Part part)
    {
        var written = new Dictionary<int, SortedSet<int>>();
        foreach (int b in part.Blocks)
        {
            var (from, to) = CodeOf(part, b);
            written[b] = part.Il.WrittenIn(from, to);
        }

        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (int b in part.Blocks)
            {
                foreach (var successor in Successors(_function.Blocks[b].Terminator))
                {
                    if (written.TryGetValue(successor.Index, out var after))
                    {
                        int before = after.Count;
                        after.UnionWith(written[b]);
                        changed |= after.Count != before;
                    }
                }
            }
        }

        return written;
    }

    /// <summary>
    /// The locals that a part needs as they are where it is called: those that hold something there and that its code may read,
    /// or hand back, before it has written them.
    /// </summary>
    /// <param name="returns">By the exit, where the code is that is of this exit alone, and where that is that follows it.</param>
    private List<int> NeededBy(Part part, Dictionary<Exit, ((int From, int To) Own, (int From, int To) Common)> returns)
    {
        var reads = new Dictionary<int, HashSet<int>>();
        var writes = new Dictionary<int, HashSet<int>>();
        foreach (int b in part.Blocks)
        {
            var (from, to) = CodeOf(part, b);
            (reads[b], writes[b]) = part.Il.ReadAndWrittenIn(from, to);
        }

        foreach (var (exit, (own, common)) in returns)
        {
            var (read, written) = part.Il.ReadAndWrittenIn(own.From, own.To);
            read.UnionWith(part.Il.ReadAndWrittenIn(common.From, common.To).Read.Except(written));
            reads[exit.From.Index].UnionWith(read.Except(writes[exit.From.Index]));
        }

        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (int b in Enumerable.Reverse(part.Blocks))
            {
                var needed = reads[b];
                int before = needed.Count;
                foreach (var successor in Successors(_function.Blocks[b].Terminator))
                {
                    if (successor.Index != b && reads.TryGetValue(successor.Index, out var after))
                    {
                        needed.UnionWith(after.Except(writes[b]));
                    }
                }

                changed |= needed.Count != before;
            }
        }

        return HeldAt(part.Entry!, reads[part.Entry!.Index].Order());
    }

    /// <summary>Where the code of a part's block is, and what follows it until the next one begins.</summary>
    private (int From, int To) CodeOf(Part part, int block)
    {
        int next = part.Blocks.BinarySearch(block) + 1;
        return (_blockStarts[block], next < part.Blocks.Count ? _blockStarts[part.Blocks[next]] : part.BlocksEnd);
    }

    /// <summary>
    /// Ends the parts, once every block is emitted: the code of each part that returns for a block outside it, the
    /// part's method, and in the function's method the call of each part and what follows the call.
    /// </summary>
    private void EndParts(MethodDef method)
    {
        var signature = _module.LowerStrictly(_type);
        var parameters = new List<SigType>();
        foreach (var parameter in signature.Parameters)
        {
            parameters.Add(_module.Sig(parameter));
        }

        if (_module.HasStateArgument)
        {
            parameters.Add(_module.StateSig);
        }

        var arguments = new int[_parts.Length][];
        var taken = new List<int>[_parts.Length];
        for (int number = 1; number < _parts.Length; number++)
        {
            var part = _parts[number];
            EnterPart(number);
            part.BlocksEnd = _il.Count;
            FindWays(number);
            var returned = new Dictionary<Exit, ((int, int) Own, (int, int) Common)>();
            for (int way = 0; way < part.Ways.Count; way++)
            {
                var (_, handed, left, exits) = part.Ways[way];
                int from = _il.Count;
                var own = new List<(int, int)>();
                if (left.Count == 0 && exits.Exists(static exit => exit.Left.Count > 0))
                {
                    // One way for exits that are not alike: what each of them assigns is assigned here
                    var together = _il.DefineLabel();
                    foreach (var exit in exits)
                    {
                        from = _il.Count;
                        _il.MarkLabel(exit.Label);
                        EmitCopies(exit.Left);
                        _il.Branch(ILOpCode.Br, together);
                        own.Add((from, _il.Count));
                    }

                    from = _il.Count;
                    _il.MarkLabel(together);
                }
                else
                {
                    exits.ForEach(exit => _il.MarkLabel(exit.Label));
                }

                foreach (int local in handed)
                {
                    EmitHandedAddress(local, _locals[local]);
                    _il.LoadLocal(local);
                    EmitHand(_locals[local]);
                }

                _il.LoadConstant(way + 1);
                _il.Emit(ILOpCode.Ret);
                for (int exit = 0; exit < exits.Count; exit++)
                {
                    returned[exits[exit]] = (own.Count > 0 ? own[exit] : (from, from), (from, _il.Count));
                }
            }

            // It takes the function's arguments that it reads, and what it needs of the locals
            arguments[number] = [.. part.Il.Arguments()];
            part.Il.RenumberArguments(arguments[number]);
            taken[number] = NeededBy(part, returned);
            var types = new List<SigType>(arguments[number].Select(argument => parameters[argument]));
            var entry = new ILBuilder();

            // (the frame's address is in two locals, of which one is enough)
            bool isFrameTwice = _module.UsesHostAddresses && taken[number].Contains(_frameLocal) && taken[number].Remove(_frameAddressLocal);
            foreach (int local in taken[number])
            {
                entry.LoadArgument(types.Count);
                entry.StoreLocal(local);
                types.Add(_module.Sig(_locals[local]));
            }

            if (isFrameTwice)
            {
                entry.LoadLocal(_frameLocal);
                entry.Emit(ILOpCode.Conv_u);
                entry.StoreLocal(_frameAddressLocal);
            }

            part.Il.Prepend(entry);
            part.Method = _module.Writer.AddLateMethod(new MethodDef
            {
                Name = $"{method.Name}${number}",
                Attributes = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed,
                Signature = Signature.Method(SigType.Int32, types),
            });
            part.Parameters = types.Count;
        }

        EnterPart(0);
        if (_marks is not null)
        {
            // (what a part calls has the line in the part's method, and here is only that of the function)
            Mark(IsLine(_function.Location) ? _function.Location : null);
        }

        var end = _il.DefineLabel();
        bool returns = false;
        foreach (int number in InlineParts())
        {
            var part = _parts[number];
            _il.MarkLabel(part.Call);
            var aside = AsideAroundPart(part);
            EmitSetAside(aside.SelectMany(static locals => locals).Distinct());
            foreach (int argument in arguments[number])
            {
                _il.LoadArgument(argument);
            }

            foreach (int local in taken[number])
            {
                if (local == _frameLocal)
                {
                    EmitFrameLocal();
                }
                else
                {
                    _il.LoadLocal(local);
                }
            }

            _il.EmitToken(ILOpCode.Call, part.Method!.Token, arguments[number].Length + taken[number].Count, 1);
            var after = new ILLabel[part.Ways.Count + 1];
            after[0] = end;
            returns |= part.Returns;
            for (int way = 0; way < part.Ways.Count; way++)
            {
                after[way + 1] = _il.DefineLabel();
            }

            if (part.Ways.Count == 1 && !part.Returns)
            {
                _il.Emit(ILOpCode.Pop);
            }
            else if (part.Ways.Count == 0)
            {
                _il.Emit(ILOpCode.Pop);
                _il.Branch(ILOpCode.Br, end);
                returns = true;
            }
            else
            {
                // (the way that is likely the most common is asked for first: a jump to one of many places is guessed wrong more often)
                int answer = RentScratch(CilType.I4);
                _il.StoreLocal(answer);
                _il.LoadLocal(answer);
                _il.LoadConstant(1);
                _il.Branch(ILOpCode.Beq, after[1]);
                _il.LoadLocal(answer);
                _il.Switch(after);
                EmitUnreachable();
                ReturnScratch(CilType.I4, answer);
            }

            for (int way = 0; way < part.Ways.Count; way++)
            {
                _il.MarkLabel(after[way + 1]);
                var (to, handed, left, _) = part.Ways[way];
                EmitBringBack(aside[way]);

                // (what is assigned is read before what is handed back is written: all of it is the values of before)
                bool isRead = left.Exists(copy => copy.Source is Instruction source && handed.Contains(_slots[source][copy.SourceLeaf]));
                if (isRead)
                {
                    left.ForEach(copy => EmitCopySource(copy.Source, copy.SourceLeaf, copy.Phi));
                }

                foreach (int local in handed)
                {
                    EmitHandedAddress(local, _locals[local]);
                    EmitTake(_locals[local]);
                    _il.StoreLocal(local);
                }

                if (isRead)
                {
                    for (int copy = left.Count - 1; copy >= 0; copy--)
                    {
                        _il.StoreLocal(left[copy].Target);
                    }
                }
                else
                {
                    EmitCopies(left);
                }

                _il.Branch(ILOpCode.Br, LabelOf(part.Ways[way].Exits[0].From, to));
            }
        }

        // (a part that does not return says so by never answering 0; then nothing comes here)
        _il.MarkLabel(end);
        if (returns)
        {
            if (signature.Return != CilType.Void)
            {
                EmitHandedAddress(ReturnedPlace, signature.Return);
                EmitTake(signature.Return);
            }

            if (KeepsMachineStack)
            {
                EmitLeave(signature.Return, _machineStackReturn);
            }
            else
            {
                EmitFrameRelease();
                _il.Emit(ILOpCode.Ret);
            }
        }
        else
        {
            EmitUnreachable();
        }

        // What was kept for the hand-overs is for all locals. No code has the size of the frame in it yet. A function that calls
        // itself has a frame at each level, and the JIT needs one more instruction on Arm64 for each variable of its own that
        // lies more than 256 bytes away
        _frameSize = AlignUp(_handedBase + _handedSize, 16);
    }

    /// <summary>
    /// Tells the JIT which parts to inline into the function's method again: those that run most often, as many as the function may have in one
    /// method (<see cref="MethodLimits.InlinedParts"/>), or none (<see cref="MethodPlan.InlinesParts"/>). Returns the parts in the order in which they are to be called. The JIT inlines the calls in
    /// the order of the code until the method has as many locals as it tracks, so those that run most often come first.
    /// </summary>
    private int[] InlineParts()
    {
        var limits = _module.Options.MethodLimits;
        var numbers = Enumerable.Range(1, _parts.Length - 1);
        int[] order = [.. _plan!.InlinesParts ? numbers.OrderByDescending(number => _plan.Frequencies[_parts[number].Entry!.Index]) : numbers];
        int locals = _locals.Count + _function.Arguments.Length;
        var together = _il.Measure(_module.HelperTemporaries);
        foreach (int number in order)
        {
            var with = together + _parts[number].Il.Measure(_module.HelperTemporaries);
            int own = _parts[number].Il.Locals().Count, withLocals = locals + own;

            // (The JIT inlines no method with more locals or parameters, whatever it is told)
            bool canBeInlined = _plan.InlinesParts && own <= InliningPlan.MostOfAnInlinee && _parts[number].Parameters <= InliningPlan.MostOfAnInlinee;

            // (The JIT looks at its other limits before it inlines, so they may be passed. This one ends the inlining itself)
            bool isInlined = canBeInlined && MethodPlan.ShareOf(limits, with, with.Instructions * _plan.Measured.BytesPerInstruction, withLocals) <= limits.InlinedParts &&
                with.Temporaries <= limits.TemporariesBeside(withLocals);
            _parts[number].Method!.ImplAttributes |= isInlined ? MethodImplAttributes.AggressiveInlining : MethodImplAttributes.NoInlining;
            if (isInlined)
            {
                (together, locals) = (with, withLocals);
            }
        }

        return order;
    }

    /// <summary>
    /// Looks at the methods that were made, and says how to compile the function again where one of them is past
    /// what the JIT optimizes (<see cref="NextPlan"/>).
    /// </summary>
    /// <param name="moved">By how much the positions of the blocks are others since the prologue was put in front of them.</param>
    private void PlanNext(MethodDef method, int blocksEnd, int moved)
    {
        var limits = _module.Options.MethodLimits;
        // (an assembly for Rulidot's host says of itself that its functions are whole)
        // (and a function that a jump goes back to is the one method that catches it)
        if (!limits.Split || _plan == MethodPlan.Whole || _module.Options.Host == HostKind.Rulidot || HasJumps || HasNoFrame)
        {
            return;
        }

        if (_plan is null)
        {
            var whole = _il.Measure(_module.HelperTemporaries);
            int locals = method.LocalCount + _function.Arguments.Length;
            if (MethodPlan.ShareOf(limits, whole, method.Body!.Code.Length, locals) <= 1 || SetsStackPointer())
            {
                return;
            }

            int count = _function.Blocks.Count;
            var costs = new ILMeasure[count];
            for (int b = 0; b < count; b++)
            {
                costs[b] = _il.Measure(_blockStarts[b] + moved, (b + 1 < count ? _blockStarts[b + 1] : blocksEnd) + moved, _module.HelperTemporaries);
            }

            // (in units of 8 bytes: what a local takes beyond the first of them)
            long wide = _locals.Sum(static type => (long)(CilTypes.SizeOf(type) / 8) - 1);
            var measured = new MeasuredFunction(costs, (double)method.Body.Code.Length / Math.Max(whole.Instructions, 1), locals)
            {
                IsOptimizedWhole = MethodPlan.ShareOf(limits, whole with { Temporaries = 0 }, method.Body.Code.Length, locals) <= 1,
                Reserve = 16 + (8 * (_locals.Count + wide + 32)),
                OwnsAllocas = _module.UsesHostAddresses,
                IsRecursive = _module.IsRecursive(_function),
            };
            NextPlan = MethodPlan.Make(_function, measured, limits, MethodPlan.FirstShare) ?? WithoutHelpers(measured);
            return;
        }

        double most = 0;
        foreach (var part in _parts)
        {
            var made = part.Method ?? method;
            var measure = part.Il.Measure(_module.HelperTemporaries);
            most = Math.Max(most, MethodPlan.ShareOf(
                limits, _plan.Measured.CountsHelpers ? measure : measure with { Temporaries = 0 }, made.Body!.Code.Length,
                made.LocalCount + _function.Arguments.Length, MethodPlan.RoomOfPart));
        }

        if (most <= 1)
        {
            return;
        }

        // Smaller methods, by as much as they were too large, and at last the one method that it was
        _module.Writer.DropLateMethods(_parts.Length - 1);
        double share = Math.Min(_plan.Share / most, _plan.Share - 0.05);
        NextPlan = (share > 0.25 ? MethodPlan.Make(_function, _plan.Measured, limits, share) : null) ?? WithoutHelpers(_plan.Measured) ?? MethodPlan.Whole;

        // (a function without a frame may leave the stack pointer where it has set it, and one in parts has a frame, which it gives back)
        bool SetsStackPointer() => !_module.UsesHostAddresses && !_function.TakesItsFrame &&
            _function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => instruction is CallInst { Callee: var callee } && callee switch
            {
                Function { Name: ModuleCompiler.GlobalSetPrefix + ModuleCompiler.StackPointerName } => true,
                InlineAsm asm => InlineAssembly.TryParse(asm) is { Kind: InlineAssemblyKind.GlobalSet, Global: ModuleCompiler.StackPointerName },
                _ => false,
            }));

        // Where no parts have few enough helpers, a function that is past the other limits is still taken apart for those: helpers that are
        // calls cost less than a method that is not optimized
        MethodPlan? WithoutHelpers(MeasuredFunction measured) => measured.CountsHelpers && !measured.IsOptimizedWhole
            ? MethodPlan.Make(_function, measured.WithoutHelpers(), limits, MethodPlan.FirstShare)
            : null;
    }
}
