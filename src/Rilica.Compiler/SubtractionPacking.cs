using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Rewrites subtractions that stop at zero (<c>llvm.usub.sat</c>) of neighbors in memory into one of a vector, before a
/// function is compiled: <c>*p = max(*p - by, 0)</c> for 2, 4 or 8 unsigned shorts beside each other, by one amount. A
/// loop over a table is so where clang unrolled it, or interleaved two of its turns, and made no vectors itself because
/// the target it was told of has none. The scalar subtraction takes several instructions where a processor has one that
/// does eight of them.
/// </summary>
/// <remarks>
/// <para>What is beside each other is found by computing with the addresses (<see cref="PlaceOf"/>), since each
/// compiler, target and version writes them in another way: as one pointer and constants, or each from the number of the
/// turn.</para>
/// <para>The bytes that are read and written are the same as before, and so an access faults where one of them did. That
/// is not so where a pointer is masked (<see cref="LinkedProgram.PointerBits"/> of 64 in a memory of the program's own):
/// of two neighbors one may be at the end of the memory and the other at its start. Such a program is left as it is.
/// Neither may an address wrap around at 32 bits, which <c>inbounds</c> rules out. Another thread sees the accesses in
/// another order or in one, as it may with any that are not atomic.</para>
/// </remarks>
internal sealed class SubtractionPacking
{
    private const string Subtraction = "llvm.usub.sat.i32";
    private const int ElementSize = 2, MostElements = 8;

    private readonly Function _function;
    private readonly PointerType _pointer;
    private readonly IntType _int16 = new() { Bits = 16, Size = 2, StoreSize = 2, Align = 2 };
    private readonly IntType _int32 = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };

    /// <summary>One element: what is loaded, widened, subtracted from, narrowed and stored to where it was.</summary>
    private sealed record Element(LoadInst Load, Instruction Wide, CallInst Difference, Instruction Narrow, StoreInst Store, Place Place)
    {
        public Value Amount => Difference.Operands[1];
    }

    /// <summary>
    /// An address as a sum: values, each so many times, and a constant. It is right modulo the width of a pointer, so two
    /// of the same terms are as far apart as their constants.
    /// </summary>
    private sealed class Place
    {
        public Dictionary<Value, long> Terms { get; } = new(ReferenceEqualityComparer.Instance);
        public long Constant { get; set; }

        /// <summary>Whether the address and the others of the same terms are known to be of one object.</summary>
        public bool IsInBounds { get; set; } = true;

        public bool HasTermsOf(Place other) =>
            Terms.Count == other.Terms.Count && Terms.All(term => other.Terms.TryGetValue(term.Key, out long factor) && factor == term.Value);
    }

    private SubtractionPacking(Function function)
    {
        _function = function;
        _pointer = function.Parent.PointerType;
    }

    public static void Run(ModuleCompiler module, Function function)
    {
        if (module.PointerType == CilType.I4 || module.UsesHostAddresses)
        {
            var packing = new SubtractionPacking(function);
            Dictionary<Value, int>? uses = null;
            foreach (var block in function.Blocks)
            {
                // (few functions have any: the uses are counted for those)
                if (block.Instructions.Count(static i => i is CallInst { IntrinsicName: Subtraction }) > 1)
                {
                    packing.Pack(block, uses ??= packing.CountUses());
                }
            }
        }
    }

    private Dictionary<Value, int> CountUses()
    {
        var uses = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        foreach (var operand in _function.Blocks.SelectMany(static block => block.Instructions).SelectMany(static instruction => instruction.Operands))
        {
            uses[operand] = uses.GetValueOrDefault(operand) + 1;
        }

        return uses;
    }

    private void Pack(BasicBlock block, Dictionary<Value, int> uses)
    {
        var groups = new List<List<Element>>();
        foreach (var instruction in block.Instructions)
        {
            if (ElementOf(instruction, uses) is not { } element)
            {
                continue;
            }

            if (groups.Find(group => group[0].Amount == element.Amount && group[0].Place.HasTermsOf(element.Place)) is { } neighbors)
            {
                neighbors.Add(element);
            }
            else
            {
                groups.Add([element]);
            }
        }

        // (all are chosen before any is replaced: what replaces some is no element of the others' group any more)
        var chosen = new List<List<Element>>();
        foreach (var group in groups)
        {
            group.Sort(static (a, b) => a.Place.Constant.CompareTo(b.Place.Constant));

            // No two of them have a byte in common, or the order of their accesses would matter
            if (group.Zip(group.Skip(1)).Any(static pair => pair.Second.Place.Constant - pair.First.Place.Constant < ElementSize))
            {
                continue;
            }

            for (int first = 0; first < group.Count;)
            {
                int neighbors = 1;
                while (first + neighbors < group.Count && neighbors < MostElements &&
                    group[first + neighbors].Place.Constant == group[first].Place.Constant + neighbors * ElementSize)
                {
                    neighbors++;
                }

                int count = neighbors switch { >= 8 => 8, >= 4 => 4, >= 2 => 2, _ => 1 };
                if (count > 1 && !IsDisturbed(block, group, group.GetRange(first, count)))
                {
                    chosen.Add(group.GetRange(first, count));
                }

                first += count;
            }
        }

        foreach (var elements in chosen)
        {
            Replace(block, elements);
        }
    }

    /// <summary>The element that a store is the last instruction of, if nothing else uses what it is computed by.</summary>
    private Element? ElementOf(Instruction instruction, Dictionary<Value, int> uses)
    {
        return instruction is StoreInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } store &&
            store.Operands[0] is Instruction { Op: Opcode.Trunc, Type: IntType { Bits: 16 } } narrow && IsOnlyHere(narrow) &&
            narrow.Operands[0] is CallInst { IntrinsicName: Subtraction } difference && IsOnlyHere(difference) &&
            difference.Operands[0] is Instruction { Op: Opcode.ZExt } wide && IsOnlyHere(wide) &&
            wide.Operands[0] is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Type: IntType { Bits: 16 } } load && IsOnlyHere(load) &&
            load.Operands[0] == store.Operands[1] && PlaceOf(store.Operands[1]) is { } place
                ? new Element(load, wide, difference, narrow, store, place)
                : null;

        bool IsOnlyHere(Instruction value) => value.Parent == instruction.Parent && uses[value] == 1;
    }

    /// <summary>
    /// Whether something else touches memory between the first access of the elements and the last. The other elements of
    /// their group do not count: they are at other places of the same object.
    /// </summary>
    private static bool IsDisturbed(BasicBlock block, List<Element> group, List<Element> elements)
    {
        int first = elements.Min(element => block.Instructions.IndexOf(element.Load)), last = LastOf(block, elements);
        return block.Instructions[first..last].Any(instruction => instruction switch
        {
            LoadInst or StoreInst => !group.Exists(element => element.Load == instruction || element.Store == instruction),
            CallInst call => call.IntrinsicName is not { } name || !FunctionCompiler.IsPureIntrinsic(name),
            _ => instruction is AtomicRMWInst or AtomicCmpXchgInst or FenceInst or AllocaInst,
        });
    }

    private static int LastOf(BasicBlock block, List<Element> elements) => elements.Max(element => block.Instructions.IndexOf(element.Store));

    /// <summary>Puts the vector's load, subtraction and store where the last element is stored.</summary>
    private void Replace(BasicBlock block, List<Element> elements)
    {
        var vector = new VectorType
        {
            Element = _int16,
            Count = elements.Count,
            Size = elements.Count * ElementSize,
            StoreSize = elements.Count * ElementSize,
            Align = elements.Count * ElementSize,
        };
        var code = block.Instructions;
        var (amount, address) = (elements[0].Amount, elements[0].Store.Operands[1]);
        int align = Math.Min(elements[0].Load.Align, elements[0].Store.Align);
        var last = code[LastOf(block, elements)];
        var by = Repeat(vector, amount, block, last);

        var type = new FunctionType { Return = vector, Params = [vector, vector] };
        var values = new LoadInst { Type = vector, Op = Opcode.Load, Align = align, Operands = [address] };
        var difference = new CallInst
        {
            Type = vector,
            Op = Opcode.Call,
            FunctionType = type,
            Callee = new Function { Type = _pointer, Name = $"llvm.usub.sat.v{vector.Count}i16", FunctionType = type, Linkage = Linkage.External },
            Operands = [values, by],
        };
        var store = new StoreInst { Type = elements[0].Store.Type, Op = Opcode.Store, Align = align, Operands = [difference, address] };
        Insert(block, last, [values, difference, store]);

        var replaced = elements.SelectMany(static e => (Instruction[])[e.Load, e.Wide, e.Difference, e.Narrow, e.Store]).ToHashSet<Instruction>(ReferenceEqualityComparer.Instance);
        code.RemoveAll(replaced.Contains);
    }

    /// <summary>
    /// A vector of the amount, which is at most what an element can be: what is more takes it to zero as well. Of a loop
    /// of one block it is made before the loop.
    /// </summary>
    private Value Repeat(VectorType vector, Value amount, BasicBlock block, Instruction before)
    {
        if (block.Instructions[0] is PhiInst phi && phi.IncomingBlocks.Contains(block) &&
            phi.IncomingBlocks.Where(from => from != block).Distinct().ToArray() is [var entry] && (amount as Instruction)?.Parent != block)
        {
            (block, before) = (entry, entry.Terminator);
        }

        var most = new ConstantInt { Type = _int32, Value = ushort.MaxValue };
        var isMore = new ICmpInst { Type = new IntType { Bits = 1, Size = 1, StoreSize = 1, Align = 1 }, Op = Opcode.ICmp, Predicate = IntPredicate.Ugt, Operands = [amount, most] };
        var least = new Instruction { Type = _int32, Op = Opcode.Select, Operands = [isMore, most, amount] };
        var narrow = new Instruction { Type = _int16, Op = Opcode.Trunc, Operands = [least] };
        var none = new ConstantUndef { Type = vector, IsPoison = true };
        var one = new Instruction { Type = vector, Op = Opcode.InsertElement, Operands = [none, narrow, new ConstantInt { Type = _int32, Value = 0 }] };
        var all = new ShuffleVectorInst { Type = vector, Op = Opcode.ShuffleVector, Mask = new int[vector.Count], Operands = [one, none] };
        Insert(block, before, [isMore, least, narrow, one, all]);
        return all;
    }

    private static void Insert(BasicBlock block, Instruction before, Instruction[] code)
    {
        foreach (var instruction in code)
        {
            instruction.Parent = block;
            instruction.Location = before.Location;
        }

        block.Instructions.InsertRange(block.Instructions.IndexOf(before), code);
    }

    // ---- Addresses ----

    /// <summary>Computes with an address, or gives null for one of 32 bits that may wrap around.</summary>
    private Place? PlaceOf(Value address)
    {
        var place = new Place();
        Add(place, address, 1, depth: 8);
        return _pointer.Bits == 64 || place.IsInBounds ? place : null;
    }

    /// <summary>
    /// Adds so many times a value to a sum. What a value is computed by is looked into as far as it is worth: a value
    /// that is taken as it is makes the sum no less right, but two that are equal may then not be seen to be.
    /// </summary>
    private void Add(Place place, Value value, long factor, int depth)
    {
        if (value is ConstantInt { Bits: <= 64 } constant)
        {
            place.Constant += factor * constant.SExtValue;
            return;
        }

        if (depth > 0 && value is GetElementPtrInst { Type: PointerType } gep)
        {
            place.IsInBounds &= gep.IsInBounds;
            Add(place, gep.Operands[0], factor, depth - 1);
            var indices = new List<(Value Index, long Size)>();
            place.Constant += factor * FunctionCompiler.OffsetOf(gep, indices).Constant;
            foreach (var (index, size) in indices)
            {
                Add(place, index, factor * size, depth - 1);
            }

            return;
        }

        // (a narrower number is one that an index is made of by its sign, and has a width of its own to wrap around at)
        if (depth > 0 && value is Instruction { Type: IntType { Bits: var bits } } sum && bits == _pointer.Bits)
        {
            switch (sum)
            {
                case { Op: Opcode.Add, Operands: [var left, var right] }:
                    Add(place, left, factor, depth - 1);
                    Add(place, right, factor, depth - 1);
                    return;
                case { Op: Opcode.Sub, Operands: [var left, var right] }:
                    Add(place, left, factor, depth - 1);
                    Add(place, right, -factor, depth - 1);
                    return;
                case { Op: Opcode.Mul, Operands: [var left, ConstantInt times] }:
                    Add(place, left, factor * times.SExtValue, depth - 1);
                    return;
                case { Op: Opcode.Shl, Operands: [var left, ConstantInt { ZExtValue: < 64 } places] }:
                    Add(place, left, factor << (int)places.ZExtValue, depth - 1);
                    return;
                case { Op: Opcode.Xor, Operands: [var left, ConstantInt { SExtValue: -1 }] }:
                    // (~x is -x - 1)
                    Add(place, left, -factor, depth - 1);
                    place.Constant -= factor;
                    return;
            }
        }

        factor += place.Terms.GetValueOrDefault(value);
        if (factor == 0)
        {
            place.Terms.Remove(value);
        }
        else
        {
            place.Terms[value] = factor;
        }
    }
}
