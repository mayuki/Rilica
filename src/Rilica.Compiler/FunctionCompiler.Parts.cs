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
/// function's arguments and, after them, the locals it needs as they are where it is called: those its code touches
/// that hold something there. It returns a number: 0 where the function returned, and otherwise which of the
/// blocks outside it the code goes on at. Before it returns it writes the locals it has written, and that hold
/// something at that block, to a place in the function's frame, and the function's method reads them from there
/// after the call; so does the value the function returns. A local of a method is so a local for the JIT, in a
/// register wherever the JIT has one: nothing is in memory but on the way from one method to another.
/// </para>
/// <para>
/// What a local holds at a block is known of the locals that values share by their lifetimes (the values that are
/// live into the block, and its phis), and of the offsets that are kept. Of every other local it is not, and such a
/// local is handed over wherever it is touched.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    private sealed class Part
    {
        public required ILBuilder Il { get; init; }

        /// <summary>The block the part is entered at; null for the function's own method.</summary>
        public BasicBlock? Entry { get; init; }

        /// <summary>In the function's method: where the part is called.</summary>
        public ILLabel Call { get; init; }

        /// <summary>The blocks outside the part that its code goes on at, and the label of the code that returns for each.</summary>
        public List<(BasicBlock To, ILLabel Label)> Exits { get; } = [];

        public bool Returns { get; set; }
        public DebugLocation? MarkedLine { get; set; }
        public MethodDef? Method { get; set; }
    }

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
    private BitArray[] _liveInto = [];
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
            var il = new ILBuilder();
            il.NoteLocals();
            _parts[part] = new Part { Il = il, Entry = _function.Blocks[_plan.Entries[part]], Call = _il.DefineLabel() };
        }

        for (int i = 0; i < _labels.Length; i++)
        {
            _labels[i] = _parts[_plan.PartOf[i]].Il.DefineLabel();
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
    }

    /// <summary>
    /// The label that the code being emitted goes to for a block: the block's own where it is of the same method,
    /// the call of the block's part from the function's method, and from a part the code that returns for it.
    /// </summary>
    private ILLabel LabelOf(BasicBlock to)
    {
        if (!IsSplit)
        {
            return _labels[to.Index];
        }

        int target = _plan!.PartOf[to.Index];
        if (target == _part)
        {
            return _labels[to.Index];
        }

        if (_part == 0)
        {
            return _parts[target].Entry == to
                ? _parts[target].Call
                : throw new CompileException($"block {to.Index} is entered from outside its part and is not the part's entry");
        }

        var exits = _parts[_part].Exits;
        foreach (var (block, label) in exits)
        {
            if (block == to)
            {
                return label;
            }
        }

        var exit = _il.DefineLabel();
        exits.Add((to, exit));
        return exit;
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
            if (offset + size > _plan!.Reserve)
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
            var into = _liveInto[block.Index];
            for (int v = 0; v < _liveValues.Count; v++)
            {
                if (into[v])
                {
                    live.UnionWith(_slots[_liveValues[v]]);
                }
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

        int arguments = parameters.Count;
        var handedAt = new List<int>[_parts.Length][];
        var taken = new List<int>[_parts.Length];
        for (int number = 1; number < _parts.Length; number++)
        {
            var part = _parts[number];
            EnterPart(number);

            // What the part wrote, before the code below reads any of it
            int[] stored = [.. part.Il.StoredLocals!];
            handedAt[number] = new List<int>[part.Exits.Count];
            for (int exit = 0; exit < part.Exits.Count; exit++)
            {
                var (to, label) = part.Exits[exit];
                _il.MarkLabel(label);
                var handed = handedAt[number][exit] = HeldAt(to, stored);
                foreach (int local in handed)
                {
                    EmitHandedAddress(local, _locals[local]);
                    _il.LoadLocal(local);
                    EmitHand(_locals[local]);
                }

                _il.LoadConstant(exit + 1);
                _il.Emit(ILOpCode.Ret);
            }

            // What it touches and what holds something where it begins: a local it only writes on some of its ways
            // is handed back on all of them
            taken[number] = HeldAt(part.Entry!, [.. part.Il.TouchedLocals!]);
            var types = new List<SigType>(parameters);
            var entry = new ILBuilder();
            foreach (int local in taken[number])
            {
                entry.LoadArgument(types.Count);
                entry.StoreLocal(local);
                types.Add(_module.Sig(_locals[local]));
            }

            part.Il.Prepend(entry);
            part.Method = _module.Writer.AddLateMethod(new MethodDef
            {
                Name = $"{method.Name}${number}",
                Attributes = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed | MethodImplAttributes.NoInlining,
                Signature = Signature.Method(SigType.Int32, types),
            });
        }

        EnterPart(0);
        var returned = _il.DefineLabel();
        bool returns = false;
        for (int number = 1; number < _parts.Length; number++)
        {
            var part = _parts[number];
            _il.MarkLabel(part.Call);
            var aside = AsideAroundPart(part, handedAt[number]);
            EmitSetAside(aside.SelectMany(static locals => locals).Distinct());
            for (int argument = 0; argument < arguments; argument++)
            {
                _il.LoadArgument(argument);
            }

            foreach (int local in taken[number])
            {
                _il.LoadLocal(local);
            }

            _il.EmitToken(ILOpCode.Call, part.Method!.Token, arguments + taken[number].Count, 1);
            var after = new ILLabel[part.Exits.Count + 1];
            after[0] = returned;
            returns |= part.Returns;
            for (int exit = 0; exit < part.Exits.Count; exit++)
            {
                after[exit + 1] = _il.DefineLabel();
            }

            if (part.Exits.Count == 1 && !part.Returns)
            {
                _il.Emit(ILOpCode.Pop);
            }
            else if (part.Exits.Count == 0)
            {
                _il.Emit(ILOpCode.Pop);
                _il.Branch(ILOpCode.Br, returned);
                returns = true;
            }
            else
            {
                _il.Switch(after);
                EmitUnreachable();
            }

            for (int exit = 0; exit < part.Exits.Count; exit++)
            {
                _il.MarkLabel(after[exit + 1]);
                foreach (int local in handedAt[number][exit])
                {
                    EmitHandedAddress(local, _locals[local]);
                    EmitTake(_locals[local]);
                    _il.StoreLocal(local);
                }

                EmitBringBack(aside[exit]);
                _il.Branch(ILOpCode.Br, LabelOf(part.Exits[exit].To));
            }
        }

        // (a part that does not return says so by never answering 0; then nothing comes here)
        _il.MarkLabel(returned);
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

        // What was kept for the hand-overs is for all locals. Nothing has the size of a frame on the thread's stack in it yet,
        // and the JIT needs one more instruction on Arm64 for each variable of its own that lies more than 256 bytes away
        if (_module.UsesHostAddresses)
        {
            _frameSize = AlignUp(_handedBase + _handedSize, 16);
        }
    }

    /// <summary>
    /// Looks at the methods that were made, and says how to compile the function again where one of them is past
    /// what the JIT optimizes (<see cref="NextPlan"/>).
    /// </summary>
    /// <param name="moved">By how much the positions of the blocks are others since the prologue was put in front of them.</param>
    private void PlanNext(MethodDef method, int[]? blockStarts, int blocksEnd, int moved)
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
            var whole = _il.Measure();
            if (!MethodPlan.IsPast(limits, whole, method.Body!.Code.Length))
            {
                return;
            }

            int count = _function.Blocks.Count;
            var costs = new ILMeasure[count];
            for (int b = 0; b < count; b++)
            {
                costs[b] = _il.Measure(blockStarts![b] + moved, (b + 1 < count ? blockStarts[b + 1] : blocksEnd) + moved);
            }

            // (in units of 8 bytes: what a local takes beyond the first of them)
            long wide = _locals.Sum(static type => (long)(CilTypes.SizeOf(type) / 8) - 1);
            NextPlan = MethodPlan.Make(
                _function, costs, (double)method.Body.Code.Length / Math.Max(whole.Instructions, 1), limits, share: 0.75,
                reserve: 16 + (8 * (_locals.Count + wide + 32)), ownsAllocas: _module.UsesHostAddresses);
            return;
        }

        bool past = false;
        foreach (var part in _parts)
        {
            var body = part.Method?.Body ?? method.Body!;
            past |= MethodPlan.IsPast(limits, part.Il.Measure(), body.Code.Length);
        }

        if (!past)
        {
            return;
        }

        // Smaller methods, and at last the one method that it was
        _module.Writer.DropLateMethods(_parts.Length - 1);
        NextPlan = (_plan.Share > 0.4
            ? MethodPlan.Make(_function, _plan.Costs, _plan.BytesPerInstruction, limits, _plan.Share - 0.15, _plan.Reserve, _plan.OwnsAllocas)
            : null) ?? MethodPlan.Whole;
    }
}
