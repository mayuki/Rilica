using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Reads and writes bytes that follow each other in memory as one number, before a function is lowered, where the program does it byte
/// by byte.
/// </summary>
/// <remarks>
/// <para>C has no way to say that a number in memory is big-endian, or is at any address, but
/// <c>p[0] &lt;&lt; 24 | p[1] &lt;&lt; 16 | p[2] &lt;&lt; 8 | p[3]</c>. LLVM leaves that in the IR as it is written, and its back ends make one load of
/// it, with the instruction that turns the bytes round (<c>MatchLoadCombine</c> and <c>mergeTruncStores</c> in <c>DAGCombiner.cpp</c>). The
/// JIT compiles what it is given. Four stores or eight are vectors in the IR, which LLVM makes of anything (a shift of each
/// element by its own number, and a cut): there they are the number's bytes in another order, as they were in C.</para>
/// <para>Only what nothing else can tell from the bytes is put together: loads and stores that are neither volatile nor atomic, in one
/// block, with nothing between them that writes, or that reads where they are stores.</para>
/// </remarks>
internal sealed class BytesAsNumbers : FunctionRewriting
{
    private const int Widest = 64;

    /// <summary>How much a number is put together of at most, and how many stores are looked at together.</summary>
    private const int Limit = 64;

    /// <summary>In what order the bytes of a number are in memory. One byte is in either.</summary>
    private enum ByteOrder
    {
        Either,
        Little,
        Big,
    }

    /// <summary>What an address is counted from: a pointer, and an index with the size that it is multiplied by where there is one.</summary>
    private readonly record struct Place(Value Pointer, Value? Index, long Size);

    /// <summary>
    /// Bytes in memory that are bits of a number: from which offset, how many, which bit of the number is their lowest, whether the
    /// bits above them are their sign, and the loads or stores that they are of, that of the lowest address first.
    /// </summary>
    private sealed record Piece(long Offset, int Size, int Shift, ByteOrder Order, bool IsSigned, Instruction[] Accesses)
    {
        /// <summary>The access that all of them become, where the last of them was.</summary>
        public Value? Loaded { get; set; }
    }

    /// <summary>A number that is put together of loads, and what else it is put together of.</summary>
    private sealed record Assembled(List<Piece> Pieces, List<(Value Value, int Shift)> Others);

    private readonly int[] _uses;

    /// <summary>For each load that may be read with others: how many instructions of its block that write are before it, and its number there.</summary>
    private readonly Dictionary<Instruction, (int Writes, int Position)> _loads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, Assembled> _numbers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, List<Piece>> _loadedAt = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, List<(Piece Piece, Value Number)>> _storedAt = new(ReferenceEqualityComparer.Instance);

    private BytesAsNumbers(Function function) : base(function)
    {
        _uses = new int[FunctionCompiler.NumberInstructions(function)];
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (!function.Blocks.Any(static block => block.Instructions.Exists(static i => i.Op == Opcode.Or || IsPartOfNumber(i))))
        {
            return;
        }

        var bytes = new BytesAsNumbers(function);
        bytes.Find();
        if (bytes._numbers.Count + bytes._storedAt.Count > 0)
        {
            bytes.ReplaceEach(bytes.Replace);
            bytes.DropAddresses();
        }
    }

    private void Find()
    {
        foreach (var block in Function.Blocks)
        {
            int writes = 0;
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];
                foreach (var operand in instruction.Operands)
                {
                    if (operand is Instruction definition)
                    {
                        _uses[definition.Id]++;
                    }
                }

                if (instruction is LoadInst load && IsPlain(load))
                {
                    _loads[load] = (writes, i);
                }
                else if (AccessesMemory(instruction))
                {
                    writes++;
                }
            }
        }

        var taken = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        foreach (var block in Function.Blocks)
        {
            // (a number is put together from the last instruction on: what it is made of is found with it. One that is made longer in
            // the end is put together as a long one)
            for (int i = block.Instructions.Count; i-- > 0;)
            {
                if (block.Instructions[i] is { Type: IntType { Bits: <= Widest } } number && !taken.Contains(number) &&
                    (number.Op == Opcode.Or || number is { Op: Opcode.ZExt, Operands: [Instruction { Op: Opcode.Or }] }))
                {
                    FindLoads(number, taken);
                }
            }
        }

        Function.Blocks.ForEach(FindStores);
    }

    // ---- What is read ----

    /// <summary>Looks for loads among what a number is put together of, all that comes into it by <c>|</c>.</summary>
    private void FindLoads(Instruction number, HashSet<Instruction> taken)
    {
        int bits = number.Type.IntegerBits;
        var inner = new List<Instruction>();
        var others = new List<(Value Value, int Shift)>();
        var loads = new List<(Place Place, BasicBlock Block, int Writes, Piece Piece)>();
        if (!Gather(number, 0, bits) || loads.Count < 2)
        {
            return;
        }

        var pieces = new List<Piece>();
        bool isAny = false;
        foreach (var group in loads.GroupBy(static load => (load.Place, load.Block, load.Writes)))
        {
            Piece[] each = [.. group.Select(static load => load.Piece)];
            var joined = Join(each);
            isAny |= joined.Count < each.Length;
            pieces.AddRange(joined);
        }

        if (!isAny)
        {
            return;
        }

        foreach (var instruction in inner)
        {
            taken.Add(instruction);
            if (instruction != number)
            {
                Drop(instruction);
            }
        }

        foreach (var piece in pieces)
        {
            if (piece.Accesses.Length > 1)
            {
                // Where the last of them is: every address is known there
                var last = piece.Accesses.MaxBy(load => _loads[load].Position)!;
                (_loadedAt.TryGetValue(last, out var at) ? at : _loadedAt[last] = []).Add(piece);
                Array.ForEach(piece.Accesses, Drop);
            }
        }

        _numbers[number] = new Assembled(pieces, others);

        // Takes a value apart whose lowest bit is one of the number's, and of which so many bits come into it. (A number of an earlier
        // block that is put together already comes into it as it is)
        bool Gather(Value value, int shift, int room)
        {
            if (inner.Count > Limit)
            {
                return false;
            }

            if (value is Instruction instruction && (value == number || (_uses[instruction.Id] == 1 && !taken.Contains(instruction))))
            {
                switch (instruction)
                {
                    case { Op: Opcode.Or }:
                        inner.Add(instruction);
                        return Gather(instruction.Operands[0], shift, room) && Gather(instruction.Operands[1], shift, room);

                    case { Op: Opcode.Shl, Operands: [var shifted, ConstantInt { ZExtValue: var by }] } when by < (ulong)room:
                        inner.Add(instruction);
                        return Gather(shifted, shift + (int)by, room - (int)by);

                    case { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: var from } } narrow] }:
                        inner.Add(instruction);
                        return Gather(narrow, shift, Math.Min(room, from));

                    // (the sign goes to the end of the number)
                    case { Op: Opcode.SExt, Operands: [LoadInst load] } when room + shift == bits && _uses[load.Id] == 1 && IsPart(load, room):
                        inner.Add(instruction);
                        Take(load, isSigned: true);
                        return true;

                    case LoadInst load when IsPart(load, room):
                        Take(load, isSigned: false);
                        return true;
                }
            }

            // Something else. What the number does not take of it has to go beyond its end
            others.Add((value, shift));
            return value.Type is IntType { Bits: var has } && (has <= room || room + shift == bits);

            void Take(LoadInst load, bool isSigned)
            {
                var (place, offset) = PlaceOf(load.Operands[0]);
                int size = load.Type.IntegerBits / 8;
                loads.Add((place, load.Parent, _loads[load].Writes, new Piece(offset, size, shift, size == 1 ? ByteOrder.Either : ByteOrder.Little, isSigned, [load])));
            }
        }

        bool IsPart(LoadInst load, int room) => _loads.ContainsKey(load) && load.Type is IntType { Bits: (8 or 16 or 32) and var size } && size <= room;
    }

    // ---- What is written ----

    private void FindStores(BasicBlock block)
    {
        // The stores since something else was done with the memory, all to one place
        var open = new List<(StoreInst Store, long Offset, int Size, Value? Number, Piece? Piece)>();
        Place place = default;
        for (int i = 0; i < block.Instructions.Count; i++)
        {
            var instruction = block.Instructions[i];
            if (instruction is StoreInst store && IsPlain(store) && SizeOf(store.Operands[0].Type) is > 0 and var size)
            {
                var (to, offset) = PlaceOf(store.Operands[1]);
                if (open.Count > 0 && (to != place || open.Count == Limit || open.Exists(other => IsWithin(offset, other.Offset, other.Size) || IsWithin(other.Offset, offset, size))))
                {
                    Close();
                }

                place = to;
                var (number, piece) = NumberOf(store, offset);
                open.Add((store, offset, size, number, piece));
            }
            else if (AccessesMemory(instruction))
            {
                Close();
            }
        }

        Close();

        // (from one offset to the other is as far as addresses go around)
        bool IsWithin(long at, long from, int size) => AsOffset(at - from, place.Pointer.Type) is >= 0 and var further && further < size;

        void Close()
        {
            // One vector store can be rewritten by itself. A scalar needs a partner.
            if (open.Count == 0)
            {
                return;
            }

            if (open.Count == 1 && open[0].Store.Operands[0].Type is not VectorType)
            {
                open.Clear();
                return;
            }

            foreach (var group in open.Where(static each => each.Number is not null).GroupBy(static each => each.Number!, ReferenceEqualityComparer.Instance))
            {
                Piece[] each = [.. group.Select(static written => written.Piece!)];
                foreach (var piece in Join(each))
                {
                    if (piece.Accesses.Length > 1 || piece.Accesses[0].Operands[0].Type is VectorType)
                    {
                        // Where the last of them is, or the only one
                        var last = open.FindLast(written => piece.Accesses.Contains(written.Store)).Store;
                        (_storedAt.TryGetValue(last, out var at) ? at : _storedAt[last] = []).Add((piece, (Value)group.Key!));
                        Array.ForEach(piece.Accesses, Drop);
                    }
                }
            }

            open.Clear();
        }
    }

    /// <summary>The number whose bits a store writes, and which.</summary>
    private (Value? Number, Piece? Piece) NumberOf(StoreInst store, long offset)
    {
        var value = store.Operands[0];
        if (value.Type is IntType { Bits: (8 or 16 or 32) and var bits })
        {
            int shift = 0;
            var number = SourceOf(value, bits, 0, ref shift);
            int size = bits / 8;
            return number is Constant || number.Type is not IntType { Bits: <= Widest }
                ? default
                : (number, new Piece(offset, size, shift, size == 1 ? ByteOrder.Either : ByteOrder.Little, false, [store]));
        }

        // Each element another part of one number: as a whole that is the number, or it with its bytes turned round
        if (value is Instruction { Op: Opcode.Trunc, Type: VectorType { Element: IntType { Bits: (8 or 16) and var part }, Count: var count }, Operands: [Instruction { Op: Opcode.LShr } shifted] } &&
            shifted.Operands is [ShuffleVectorInst { Operands: [Instruction { Op: Opcode.InsertElement, Operands: [_, { Type: IntType { Bits: <= Widest and var from } } whole, ConstantInt { IsZero: true }] }, _], Mask: var mask }, Constant by] &&
            Array.TrueForAll(mask, static index => index == 0))
        {
            var parts = new Piece[count];
            for (int i = 0; i < count; i++)
            {
                if (ElementOf(by, i) is not { } amount || amount + (ulong)part > (ulong)from)
                {
                    return default;
                }

                parts[i] = new Piece(offset + (i * part / 8), part / 8, (int)amount, part == 8 ? ByteOrder.Either : ByteOrder.Little, false, [store]);
            }

            if (Join(parts) is [var one])
            {
                int further = 0;
                var number = SourceOf(whole, 8 * one.Size, one.Shift, ref further);
                return (number, one with { Shift = one.Shift + further, Accesses = [store] });
            }
        }

        return default;
    }

    /// <summary>
    /// What a value was shifted to the right and cut from, if some bits of it from a place on are such of that, which are then so
    /// many places further. What is put together of loads is not taken apart: only the whole of it is left.
    /// </summary>
    private Value SourceOf(Value value, int bits, int from, ref int shift)
    {
        while (value is Instruction instruction && !_numbers.ContainsKey(instruction))
        {
            switch (instruction)
            {
                case { Op: Opcode.Trunc, Operands: [{ Type: IntType } wide] }:
                    value = wide;
                    continue;

                case { Op: Opcode.LShr or Opcode.AShr, Type: IntType { Bits: var width }, Operands: [var shifted, ConstantInt { ZExtValue: var by }] }
                    when by + (ulong)(from + shift + bits) <= (ulong)width:
                    (value, shift) = (shifted, shift + (int)by);
                    continue;

                case { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: IntType { Bits: var narrow } } extended] } when from + shift + bits <= narrow:
                    value = extended;
                    continue;
            }

            break;
        }

        return value;
    }

    /// <summary>An element of a vector of numbers that are known.</summary>
    private static ulong? ElementOf(Constant vector, int index) => vector switch
    {
        ConstantZero => 0,
        ConstantAggregate { Elements: var elements } => (elements[index] as ConstantInt)?.ZExtValue,
        ConstantBytes { Type: VectorType { Element: IntType { Bits: var bits and (8 or 16 or 32 or 64) } }, Data: var data } =>
            data.AsSpan(index * bits / 8, bits / 8).ToArray().Reverse().Aggregate(0UL, static (number, next) => (number << 8) | next),
        _ => null,
    };

    // ---- What follows what ----

    /// <summary>
    /// Puts parts of a number together that follow each other in memory as they do in the number, or the other way round: two
    /// of a size become one of twice as many bytes.
    /// </summary>
    private static List<Piece> Join(Piece[] parts)
    {
        List<Piece> pieces = [.. parts.OrderBy(static piece => piece.Offset)];
        for (int size = 1; size < Widest / 8; size *= 2)
        {
            for (int i = 0; i + 1 < pieces.Count; i++)
            {
                Piece first = pieces[i], second = pieces[i + 1];
                if (first.Size != size || second.Size != size || second.Offset != first.Offset + size)
                {
                    continue;
                }

                if (second.Shift == first.Shift + (8 * size) && first is { Order: not ByteOrder.Big, IsSigned: false } && second.Order != ByteOrder.Big)
                {
                    pieces[i] = new Piece(first.Offset, 2 * size, first.Shift, ByteOrder.Little, second.IsSigned, [.. first.Accesses, .. second.Accesses]);
                }
                else if (first.Shift == second.Shift + (8 * size) && second is { Order: not ByteOrder.Little, IsSigned: false } && first.Order != ByteOrder.Little)
                {
                    pieces[i] = new Piece(first.Offset, 2 * size, second.Shift, ByteOrder.Big, first.IsSigned, [.. first.Accesses, .. second.Accesses]);
                }
                else
                {
                    continue;
                }

                pieces.RemoveAt(i + 1);
            }
        }

        return pieces;
    }

    /// <summary>What an address is counted from, and how many bytes it is from there. Addresses go around.</summary>
    private static (Place Place, long Offset) PlaceOf(Value pointer)
    {
        long offset = 0;
        var place = new Place(pointer, null, 0);
        var indices = new List<(Value Index, long Size)>();
        while (place.Pointer is GetElementPtrInst { Type: PointerType { Bits: var bits } } gep)
        {
            indices.Clear();
            var (constant, hasVariable) = FunctionCompiler.OffsetOf(gep, indices);
            if (hasVariable)
            {
                if (place.Index is not null || indices is not [var (index, size)])
                {
                    break;
                }

                // (an index of as many bits as an address goes around as that does)
                if (index is Instruction { Op: Opcode.Add, Type: IntType { Bits: var width }, Operands: [var number, ConstantInt more] } && width == bits)
                {
                    index = number;
                    constant += more.SExtValue * size;
                }

                place = new Place(place.Pointer, index, size);
            }

            offset = unchecked(offset + constant);
            place = place with { Pointer = gep.Operands[0] };
        }

        return (place, AsOffset(offset, place.Pointer.Type));
    }

    /// <summary>A number of bytes from an address on: of all that lead to the same address the nearest.</summary>
    private static long AsOffset(long bytes, IRType pointer) => pointer is PointerType { Bits: 32 } ? (int)bytes : bytes;

    private static bool IsPlain(Instruction access) =>
        access is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } or StoreInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic };

    private static int SizeOf(IRType type) => type is IntType or FloatType or PointerType or VectorType && !FunctionCompiler.IsMask(type) ? (int)type.StoreSize : 0;

    /// <summary>
    /// Whether an instruction reads memory or writes to it, or may be the last that the function does: what is stored before that is
    /// stored.
    /// </summary>
    private static bool AccessesMemory(Instruction instruction) => instruction switch
    {
        { Op: >= Opcode.UDiv and <= Opcode.SRem } => true,
        CallInst { IntrinsicName: { } name } => FunctionCompiler.IntrinsicEffects(name) != FunctionCompiler.Effects.None,
        CallInst or LoadInst or StoreInst => true,
        _ => instruction.Op is Opcode.Alloca or Opcode.Fence or Opcode.AtomicCmpXchg or Opcode.AtomicRMW or Opcode.VAArg or Opcode.Unsupported,
    };

    /// <summary>Whether an instruction stores a part of a number.</summary>
    private static bool IsPartOfNumber(Instruction instruction) =>
        instruction is StoreInst { Operands: [Instruction { Op: Opcode.Trunc or Opcode.LShr }, _] };

    // ---- What is made of it ----

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (_loadedAt.TryGetValue(instruction, out var loaded))
        {
            foreach (var piece in loaded)
            {
                var first = (LoadInst)piece.Accesses[0];
                piece.Loaded = Append(code, new LoadInst
                {
                    Type = FunctionLowering.IntegerOf(8 * piece.Size),
                    Op = Opcode.Load,
                    Align = first.Align,
                    Operands = [Now(first.Operands[0])],
                });
            }
        }

        if (_storedAt.TryGetValue(instruction, out var stored))
        {
            foreach (var (piece, number) in stored)
            {
                var first = (StoreInst)piece.Accesses[0];
                var part = PartOf(code, Now(number), piece.Shift, 8 * piece.Size);
                Append(code, new StoreInst
                {
                    Type = first.Type,
                    Op = Opcode.Store,
                    Align = first.Align,
                    Operands = [piece.Order == ByteOrder.Big ? SwapBytes(code, part) : part, Now(first.Operands[1])],
                });
            }
        }

        return _numbers.TryGetValue(instruction, out var assembled) ? Assemble(instruction.Type, assembled, code) : null;
    }

    private Value Assemble(IRType type, Assembled number, List<Instruction> code)
    {
        Value? made = null;
        foreach (var (value, shift) in number.Others)
        {
            Add(Now(value), shift, isSigned: false);
        }

        foreach (var piece in number.Pieces)
        {
            var value = piece.Loaded ?? Now(piece.Accesses[0]);
            int unused = type.IntegerBits - (8 * piece.Size);
            if (piece.Order != ByteOrder.Big)
            {
                Add(value, piece.Shift, piece.IsSigned);
            }
            else if (unused == 0 || type.IntegerBits is not (32 or 64))
            {
                // (no processor turns the bytes of a number of 24 bits or of 40 round)
                Add(SwapBytes(code, value), piece.Shift, piece.IsSigned);
            }
            else
            {
                // Turned round as a part of all bits it is at their upper end, from where one shift takes it to its place. (The JIT
                // cuts a number of 16 bits that it has turned round once more, and extends one of 32)
                value = SwapBytes(code, Append(code, new Instruction { Type = type, Op = Opcode.ZExt, Operands = [value] }));
                Add(
                    unused == piece.Shift ? value : Append(code, new Instruction
                    {
                        Type = type,
                        Op = piece.IsSigned ? Opcode.AShr : Opcode.LShr,
                        Operands = [value, Known(type, unused - piece.Shift)],
                    }),
                    0,
                    isSigned: false);
            }
        }

        return made!;

        void Add(Value value, int shift, bool isSigned)
        {
            if (value.Type.IntegerBits < type.IntegerBits)
            {
                value = Append(code, new Instruction { Type = type, Op = isSigned ? Opcode.SExt : Opcode.ZExt, Operands = [value] });
            }

            if (shift > 0)
            {
                value = Append(code, new Instruction { Type = type, Op = Opcode.Shl, Operands = [value, Known(type, shift)] });
            }

            made = made is null ? value : Append(code, new Instruction { Type = type, Op = Opcode.Or, Operands = [made, value] });
        }
    }

    /// <summary>So many bits of a number from one on.</summary>
    private static Value PartOf(List<Instruction> code, Value number, int from, int bits)
    {
        if (from > 0)
        {
            number = Append(code, new Instruction { Type = number.Type, Op = Opcode.LShr, Operands = [number, Known(number.Type, from)] });
        }

        return number.Type.IntegerBits == bits
            ? number
            : Append(code, new Instruction { Type = FunctionLowering.IntegerOf(bits), Op = Opcode.Trunc, Operands = [number] });
    }

    /// <summary>Takes out what only computed the addresses that nothing is loaded from any more, and the parts that nothing stores.</summary>
    private void DropAddresses()
    {
        var uses = new Dictionary<Value, int>(ReferenceEqualityComparer.Instance);
        foreach (var operand in Instructions.SelectMany(static instruction => instruction.Operands))
        {
            uses[operand] = uses.GetValueOrDefault(operand) + 1;
        }

        var unused = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        var open = new Stack<Value>(_loadedAt.Values.SelectMany(static pieces => pieces).Concat(_storedAt.Values.SelectMany(static pieces => pieces).Select(static each => each.Piece))
            .SelectMany(static piece => piece.Accesses).SelectMany(static access => access.Operands));
        while (open.TryPop(out var value))
        {
            if (value is Instruction { Type: IntType or PointerType, Op: Opcode.GetElementPtr or Opcode.Add or Opcode.Trunc or Opcode.LShr or Opcode.AShr or Opcode.ZExt or Opcode.SExt } instruction &&
                uses.GetValueOrDefault(instruction) == 0 && unused.Add(instruction))
            {
                foreach (var operand in instruction.Operands)
                {
                    uses[operand]--;
                    open.Push(operand);
                }
            }
        }

        foreach (var block in Function.Blocks)
        {
            block.Instructions.RemoveAll(unused.Contains);
        }
    }

    private static ConstantInt Known(IRType type, int number) => new() { Type = type, Value = (UInt128)number };
}
