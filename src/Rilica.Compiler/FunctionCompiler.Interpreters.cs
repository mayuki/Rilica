using System.Collections;
using System.Numerics;
using Rilica.Compiler.Emit;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <summary>The registers of an interpreter's loop: which values of it the JIT is to keep out of them.</summary>
/// <remarks>
/// <para>
/// The JIT gives a local one interval for the whole method. The program counter and the stack pointer of an interpreter
/// are needed after the calls that its long instructions make, so each wants one of the registers that calls keep, as
/// everything does that the loop only carries along. Where there are more such values than registers, the JIT puts all of
/// them into memory and back at each instruction of the program that is interpreted, also at the short ones that call
/// nothing. (LLVM splits the interval around the calls.)
/// </para>
/// <para>
/// Two things in the CIL give the JIT what LLVM has. What changes from one instruction to the next is <em>set aside</em>
/// around the calls: its value goes to a place in memory before a call and comes back from there after it, so the local
/// itself is needed after no call and may be in any register. What the loop only carries along is <em>at rest</em> in
/// memory: each use loads it from there, and it takes no register from the short instructions.
/// </para>
/// <para>
/// Where the code reads what is at rest several times before it calls something, the first time puts it into a common local
/// (FunctionCompiler.Rests.cs).
/// </para>
/// <para>
/// A place in memory is a local whose address the JIT takes for known elsewhere (<see cref="EmitPlacesInMemory"/>). It would see
/// through a copy to a common local, and drop both the copy and the way back.
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>How many ways a switch in a loop has at least that is taken for an interpreter's.</summary>
    private const int LeastWaysOfInterpreter = 16;

    /// <summary>
    /// How many values the loop may hold without any of this: as many as Arm64 has registers that calls keep (x19 to
    /// x28). x64 has five to seven, but there an operand may as well be in memory.
    /// </summary>
    private const int RegistersThatCallsKeep = 10;

    /// <summary>
    /// How many values may change from one instruction to the next. Each is a store and a load around every call: with
    /// the eight of SQLite's loop, whose instructions call something almost all, that was more than the JIT's own way.
    /// </summary>
    private const int MostValuesThatChange = 4;

    /// <summary>How many values of a function are set aside around calls at most: a bit for each says where they are.</summary>
    private const int MostSetAside = 64;

    private enum LocalEvent
    {
        Read,
        Call,
        ReadAfterCall,
        Write,
    }

    /// <summary>By the local that is set aside: its place in memory.</summary>
    private readonly Dictionary<int, int> _placeAside = [];

    /// <summary>The locals that are places in memory.</summary>
    private readonly List<int> _placesInMemory = [];

    /// <summary>The blocks that an interpreter's loop is made of, and those that come after it: all that its switch leads to.</summary>
    private readonly HashSet<int> _fromInterpreters = [];

    /// <summary>By the call: the locals that are set aside before it, and those that come back after it.</summary>
    private readonly Dictionary<CallInst, (int[] Before, int[] After)> _aroundCalls = [];

    /// <summary>
    /// Finds the values of interpreters' loops, by what stands for all that is held in one local with them: those that
    /// change from one instruction to the next, with those that are computed for each before the switch (what it is, for one),
    /// and those that the loop only carries along.
    /// </summary>
    private (HashSet<int> Changing, HashSet<int> AtRest) FindValuesOfInterpreters(List<Instruction> tracked, int[] united, Liveness live)
    {
        var changing = new HashSet<int>();
        var atRest = new HashSet<int>();
        if (HasJumps)
        {
            // (a jump that comes back finds the locals as they were left)
            return (changing, atRest);
        }

        var switches = new List<int>();
        foreach (var block in _function.Blocks)
        {
            if (block.Terminator is not (SwitchInst or IndirectBrInst) || Successors(block.Terminator).Distinct().Count() < LeastWaysOfInterpreter)
            {
                continue;
            }

            var carried = new HashSet<int>();
            HashSet<int> own = [], made = [];
            for (int v = 0; v < tracked.Count; v++)
            {
                if (live.IsOutOf(block.Index, v) && IsHeldInRegister(tracked[v]))
                {
                    carried.Add(united[v]);
                    if (tracked[v].Parent == block)
                    {
                        (tracked[v] is PhiInst ? own : made).Add(united[v]);
                    }
                }
            }

            if (carried.Count > RegistersThatCallsKeep && own.Count is > 0 and <= MostValuesThatChange && IsInLoop(block))
            {
                changing.UnionWith(own);
                changing.UnionWith(made);
                AddAllFrom(block);
                atRest.UnionWith(carried.Except(made));
                switches.Add(block.Index);
            }
        }

        // What has another value at each instruction of one loop is no value at rest in another
        atRest.ExceptWith(changing);
        if (atRest.Count > 0)
        {
            PartFromValuesOfOtherLoops(tracked, united, live, atRest, switches);
        }

        return (changing, atRest);
    }

    /// <summary>
    /// Gives what a loop without the switch computes a local of its own, where it was to be held in that of a value at rest: a pointer that
    /// goes on from there (<c>for (p = buffer; p &lt; top; p++)</c>, after the interpreter has come to its end) would be stored and loaded at each turn.
    /// </summary>
    private void PartFromValuesOfOtherLoops(List<Instruction> tracked, int[] united, Liveness live, HashSet<int> atRest, List<int> switches)
    {
        // By the block, the first of the loops around it that have none of the switches
        var loopOf = new Dictionary<int, int>();
        foreach (var (header, _, blocks) in new Dominators(_function).Loops())
        {
            if (!switches.Exists(blocks.Contains))
            {
                foreach (int block in blocks)
                {
                    loopOf.TryAdd(block, header);
                }
            }
        }

        // By what stood for all that were held together, and the loop: what stands for those that are apart now
        var stands = new Dictionary<(int United, int Loop), int>();
        int[] before = [.. united];
        for (int v = 0; v < tracked.Count; v++)
        {
            if (atRest.Contains(before[v]))
            {
                int loop = loopOf.TryGetValue(tracked[v].Parent.Index, out int header) && !switches.Exists(b => live.IsOutOf(b, v)) ? header : -1;
                if (!stands.TryGetValue((before[v], loop), out int first))
                {
                    stands[(before[v], loop)] = first = v;
                }

                united[v] = first;
            }
        }

        atRest.Clear();
        atRest.UnionWith(stands.Where(static pair => pair.Key.Loop < 0).Select(static pair => pair.Value));
    }

    /// <summary>Adds a block and all that it leads to to what is of the interpreters.</summary>
    private void AddAllFrom(BasicBlock block)
    {
        var ahead = new Stack<BasicBlock>([block]);
        while (ahead.TryPop(out var next))
        {
            if (_fromInterpreters.Add(next.Index))
            {
                foreach (var successor in Successors(next.Terminator))
                {
                    ahead.Push(successor);
                }
            }
        }
    }

    /// <summary>How often the code reads each value in the blocks of the interpreters, by what stands for it.</summary>
    private int[] CountReads(int values, int[] number, int[] united)
    {
        var reads = new int[values];
        foreach (var instruction in _function.Blocks.SelectMany(static block => block.Instructions))
        {
            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                if (OperandOf(instruction, i) is Instruction source && number[source.Id] is >= 0 and var v &&
                    _fromInterpreters.Contains(instruction is PhiInst phi ? phi.IncomingBlocks[i].Index : instruction.Parent.Index))
                {
                    reads[united[v]]++;
                }
            }
        }

        return reads;
    }

    private bool IsInLoop(BasicBlock block)
    {
        var seen = new HashSet<BasicBlock>();
        var ahead = new Stack<BasicBlock>(Successors(block.Terminator));
        while (ahead.TryPop(out var next))
        {
            if (next == block)
            {
                return true;
            }

            if (seen.Add(next))
            {
                foreach (var successor in Successors(next.Terminator))
                {
                    ahead.Push(successor);
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Finds where the values that change are set aside, and where they come back: a value that is in its place is not put
    /// there again until it changes, and it comes back where on some way a use is next, not where another call is.
    /// </summary>
    /// <param name="tracked">The values that have locals.</param>
    /// <param name="number">By the instruction: its place among them.</param>
    /// <param name="united">By the value: the one that stands for all that are held in its local.</param>
    /// <param name="written">By the value: when it is written.</param>
    /// <param name="lastRead">By the value and the block: when the block reads it last.</param>
    /// <param name="changing">The values, by what stands for them.</param>
    private void PlanAroundCalls(
        List<Instruction> tracked, int[] number, int[] united, int[] written, Dictionary<long, int> lastRead, Liveness live,
        int[] changing)
    {
        // A bit for each of them: there are never many, and what is beyond stays as it is
        int blocks = _function.Blocks.Count;
        var held = Enumerable.Range(0, tracked.Count).Where(v => MaskOf(tracked[v]) != 0).ToArray();
        var made = held.ToLookup(v => tracked[v].Parent.Index);
        var heldInto = live.IntoEach(held);
        ulong MaskOf(Value value) =>
            value is Instruction instruction && number[instruction.Id] is >= 0 and var v && Array.IndexOf(changing, united[v]) is >= 0 and < MostSetAside and var bit ? 1UL << bit : 0;

        // What each block does with them, in order. The phis are written on the edges. (A part is no loop, and its calls
        // are as they are)
        var events = new List<(int At, LocalEvent Kind, ulong Mask, CallInst? Call)>[blocks];
        foreach (var block in _function.Blocks)
        {
            int b = block.Index;
            List<(int At, LocalEvent Kind, ulong Mask, CallInst? Call)> own = [];
            int[]? here = null;
            foreach (var instruction in block.Instructions)
            {
                if (instruction is PhiInst)
                {
                    continue;
                }

                int at = 2 * _evaluatedAt[instruction.Id];
                ulong read = 0;
                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    read |= MaskOf(OperandOf(instruction, i));
                }

                bool isPlace = false;
                if (instruction is CallInst call)
                {
                    read |= MaskOf(call.Callee);
                    isPlace = (EffectsOf(call) & Effects.Writes) != 0;
                    if (LeavesFewRegisters(call) && !IsTailCall(call) && (!IsSplit || _plan!.PartOf[b] == 0) && MaskAcross(here ??= [.. heldInto[b] ?? [], .. made[b]], call, b, at) is not 0 and var across)
                    {
                        if (isPlace)
                        {
                            own.Add((at, LocalEvent.Call, across, call));
                        }
                        else
                        {
                            // One that only reads memory may be computed where it is used, before or after another, or not at all where
                            // a condition does without it. So what it sets aside comes back at once, and nothing else counts on it
                            _aroundCalls[call] = (LocalsOf(across), LocalsOf(across));
                            read |= across;
                        }
                    }
                }

                if (read != 0)
                {
                    own.Add((at, LocalEvent.Read, read, null));
                    if (!isPlace)
                    {
                        // (which may compute a call among its operands first)
                        own.Add((at, LocalEvent.ReadAfterCall, read, null));
                    }
                }

                if (MaskOf(instruction) is not 0 and var mask)
                {
                    own.Add((written[number[instruction.Id]], LocalEvent.Write, mask, null));
                }
            }

            // (calls that are operands of one instruction stay in their order, which is that of the block)
            events[b] = [.. own.OrderBy(static each => each.At).ThenBy(static each => each.Kind)];
        }

        // The values that are there before a call and needed after it
        ulong MaskAcross(int[] here, CallInst call, int b, int at)
        {
            ulong across = 0;
            foreach (int v in here)
            {
                bool isThere = live.IsInto(b, v) || (tracked[v].Parent.Index == b && written[v] < at && _evaluatedAt[tracked[v].Id] != _evaluatedAt[call.Id]);
                if (isThere && (live.IsOutOf(b, v) || (lastRead.TryGetValue(((long)v * blocks) + b, out int last) && last > at)))
                {
                    across |= MaskOf(tracked[v]);
                }
            }

            return across;
        }

        // The edges: which of them they write, and which they read
        var dominators = new Dominators(_function);
        var edges = new List<(int From, int To, ulong Written, ulong Read)>();
        foreach (int b in dominators.Order)
        {
            foreach (int successor in dominators.Successors[b])
            {
                ulong writes = 0, reads = 0;
                foreach (var instruction in _function.Blocks[successor].Instructions)
                {
                    if (instruction is not PhiInst phi)
                    {
                        break;
                    }

                    var source = phi.Operands[Array.IndexOf(phi.IncomingBlocks, _function.Blocks[b])];
                    if (number[phi.Id] is >= 0 and var p && !(source is Instruction value && number[value.Id] is >= 0 and var s && united[s] == united[p]))
                    {
                        writes |= MaskOf(phi);
                        reads |= MaskOf(source);
                    }
                }

                if (IsSplit && _plan!.PartOf[b] != _plan.PartOf[successor])
                {
                    // The function's methods hand each other the locals, and know nothing of the places of the first
                    writes = ulong.MaxValue;
                    foreach (int v in held)
                    {
                        if (live.IsInto(successor, v) || (tracked[v] is PhiInst && tracked[v].Parent.Index == successor))
                        {
                            reads |= MaskOf(tracked[v]);
                        }
                    }
                }

                edges.Add((b, successor, writes, reads));
            }
        }

        // Which are in their places where a block begins, whichever way led there. (A block takes what was found of those before it in
        // the same round, so that the rounds are as many as loops are in each other, and not as many as blocks)
        var into = edges.ToLookup(static edge => edge.To);
        var outOf = edges.ToLookup(static edge => edge.From);
        var asideInto = new ulong[blocks];
        var asideOutOf = new ulong[blocks];
        Array.Fill(asideOutOf, ulong.MaxValue);
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (int b in dominators.Order)
            {
                ulong aside = b == 0 ? 0 : ulong.MaxValue;
                foreach (var (from, _, writes, _) in into[b])
                {
                    aside &= asideOutOf[from] & ~writes;
                }

                asideInto[b] = aside;
                foreach (var (_, kind, mask, _) in events[b])
                {
                    aside = AsideAfter(aside, kind, mask);
                }

                changed |= asideOutOf[b] != aside;
                asideOutOf[b] = aside;
            }
        }

        static ulong AsideAfter(ulong aside, LocalEvent kind, ulong mask) => kind switch
        {
            LocalEvent.Write => aside & ~mask,
            LocalEvent.Call => aside | mask,
            _ => aside,
        };

        // Which locals are read next on some way from where a block begins, before they are written, or in their places at a
        // call again (a call that has yet to set one aside reads it)
        var readFrom = new ulong[blocks];
        var readAfter = new ulong[blocks];
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = dominators.Order.Count - 1; i >= 0; i--)
            {
                int b = dominators.Order[i];
                readAfter[b] = 0;
                foreach (var (_, to, writes, reads) in outOf[b])
                {
                    readAfter[b] |= (readFrom[to] & ~writes) | reads;
                }

                ulong needed = NeededFrom(b, isLast: false);
                changed |= readFrom[b] != needed;
                readFrom[b] = needed;
            }
        }

        foreach (int b in dominators.Order)
        {
            NeededFrom(b, isLast: true);
        }

        ulong NeededFrom(int block, bool isLast)
        {
            var own = events[block];
            var asideAt = new ulong[own.Count];
            ulong aside = asideInto[block];
            for (int i = 0; i < own.Count; i++)
            {
                asideAt[i] = aside;
                aside = AsideAfter(aside, own[i].Kind, own[i].Mask);
            }

            ulong needed = readAfter[block];
            for (int i = own.Count - 1; i >= 0; i--)
            {
                var (_, kind, mask, call) = own[i];
                switch (kind)
                {
                    case LocalEvent.Call:
                        ulong isSet = mask & ~asideAt[i];
                        if (isLast)
                        {
                            _aroundCalls[call!] = (LocalsOf(isSet), LocalsOf(mask & needed));
                        }

                        needed = (needed & ~mask) | isSet;
                        break;
                    case LocalEvent.Write:
                        needed &= ~mask;
                        break;
                    default:
                        needed |= mask;
                        break;
                }
            }

            return needed;
        }

        int[] LocalsOf(ulong mask) => [.. changing.Where((_, bit) => bit < MostSetAside && (mask >> bit & 1) != 0).Select(v => _slots[tracked[v]][0])];
    }

    /// <summary>
    /// By the exit of a part: the locals that are needed there and that the part's call does not hand back, so that they are
    /// set aside around it.
    /// </summary>
    private List<int>[] AsideAroundPart(Part part) =>
        [.. part.Ways.Select(way =>
        {
            var read = way.Left.Where(static copy => copy.Source is Instruction).Select(copy => _slots[(Instruction)copy.Source][copy.SourceLeaf]).ToHashSet();
            var assigned = way.Left.Select(static copy => copy.Target).ToHashSet();
            var held = HeldAt(way.To, _placeAside.Keys.Except(way.Handed).Except(assigned));
            return new List<int>(held.Union(_placeAside.Keys.Except(way.Handed).Where(read.Contains)));
        })];

    private void EmitSetAside(IEnumerable<int> locals)
    {
        foreach (int local in locals)
        {
            _il.LoadLocal(local);
            _il.StoreLocal(_placeAside[local]);
        }
    }

    private void EmitBringBack(IEnumerable<int> locals)
    {
        foreach (int local in locals)
        {
            _il.LoadLocal(_placeAside[local]);
            _il.StoreLocal(local);
        }
    }

    /// <summary>
    /// Has the JIT keep some locals in memory: a number is computed from their addresses. It is needed nowhere, so nothing
    /// is left of it in the code, but a local whose address was more than loaded or stored by is one that others may know of
    /// (<c>LocalAddressVisitor</c>, lclmorph.cpp).
    /// </summary>
    private void EmitPlacesInMemory(ILBuilder prologue)
    {
        if (_isFrameAtRest)
        {
            _placesInMemory.Add(_frameAtRest);
        }

        if (_placesInMemory.Count == 0)
        {
            return;
        }

        prologue.LoadConstant(1);
        prologue.Emit(ILOpCode.Conv_i);
        foreach (int local in _placesInMemory)
        {
            prologue.LoadLocalAddress(local);
            prologue.Emit(ILOpCode.Conv_u);
            prologue.Emit(ILOpCode.Xor);
        }

        prologue.StoreLocal(NewLocal(CilType.Ptr));
    }
}
