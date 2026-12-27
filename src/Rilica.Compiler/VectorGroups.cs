using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds vectors of points of three or four elements that are taken apart or put together, before a function is lowered: a
/// loop over the colours of an image reads 64 bytes, takes each fourth of them, and stores what it made in the same way.
/// </summary>
/// <remarks>
/// <para>In the IR each colour is a shuffle of the whole by itself. One after the other they take a permutation and a join
/// for each 128 bits of the whole, and nothing is shared; together they are half as much (<see cref="ElementGroups"/>).
/// LLVM's back end has instructions of AArch64 that do it while they read memory, and finds the rest for x64.</para>
/// <para>This is done while the vectors are whole. What is read or stored whole for nothing else is what <c>ld3</c>,
/// <c>ld4</c>, <c>st3</c> and <c>st4</c> do, and becomes the intrinsics of those (<see cref="VectorIdioms.LoadPoints"/>).</para>
/// </remarks>
internal sealed class VectorGroups : FunctionRewriting
{
    private const int Bytes = 16;

    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>For points that are only taken apart after they are read, the vectors of each element, for each so many of them in turn.</summary>
    private readonly Dictionary<Value, Value[][]> _read = new(ReferenceEqualityComparer.Instance);

    /// <summary>For points and a block that takes them apart, the vectors of each element, for each so many of them in turn.</summary>
    private readonly Dictionary<(Value Points, BasicBlock Block, int Ways), Value[][]> _split = [];

    /// <summary>For points that are only stored, the same.</summary>
    private readonly Dictionary<Value, Value[][]> _stored = new(ReferenceEqualityComparer.Instance);

    private List<Instruction> _code = [];
    private readonly ElementGroups _groups;

    private VectorGroups(Function function) : base(function)
    {
        _groups = new ElementGroups(
            instruction => Append(_code, instruction), (name, type, operands) => Call(_code, name, type, operands));
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands.Where(static operand => operand.Type is VectorType))
            {
                if (!_users.TryGetValue(operand, out var users))
                {
                    _users[operand] = users = [];
                }

                users.Add(instruction);
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => WaysOfSplit(i, out _) > 0 || WaysOfJoin(i) > 0)))
        {
            var groups = new VectorGroups(function);
            groups.ReplaceEach(groups.Replace);
        }
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        _code = code;
        switch (instruction)
        {
            case LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } load when WaysOfRead(load) is > 0 and var ways:
            {
                var part = PartOf((VectorType)load.Type, ways);
                _read[load] = [.. Enumerable.Range(0, SizeOf(load.Type) / SizeOf(part) / ways).Select(i => Read(part, ways, Near(load.Operands[0], i * ways * SizeOf(part))))];
                Drop(load);
                return null;
            }

            case StoreInst store when _stored.TryGetValue(store.Operands[0], out var stored):
            {
                int each = stored[0].Length * SizeOf(stored[0][0].Type);
                foreach (var (i, vectors) in stored.Index())
                {
                    Call(_code, $"aarch64.neon.st{vectors.Length}", (VectorType)vectors[0].Type, store.Type, [.. vectors, Near(store.Operands[1], i * each)]);
                }

                Drop(store);
                return null;
            }

            case ShuffleVectorInst shuffle when _read.TryGetValue(shuffle.Operands[0], out var read):
                WaysOfSplit(shuffle, out int taken);
                return Together([.. read.Select(each => each[taken])]);

            case ShuffleVectorInst shuffle when WaysOfSplit(shuffle, out int way) is > 0 and var ways && !IsHalf(shuffle.Type):
                return Split(shuffle, ways, way);

            case ShuffleVectorInst shuffle when WaysOfJoin(shuffle) is > 0 and var ways:
                return Join(shuffle, ways);

            default:
                return null;
        }
    }

    /// <summary>Points in memory as a vector for each of their elements.</summary>
    private Value[] Read(VectorType part, int ways, Value address)
    {
        var points = Call(_code, $"aarch64.neon.ld{ways}", part, new StructType
        {
            Elements = [.. Enumerable.Repeat((IRType)part, ways)],
            Offsets = [.. Enumerable.Range(0, ways).Select(way => (long)way * SizeOf(part))],
        }, [address]);
        return [.. Enumerable.Range(0, ways).Select(way =>
            Append(_code, new ExtractValueInst { Type = part, Op = Opcode.ExtractValue, Indices = [way], Operands = [points] }))];
    }

    // ---- Which shuffles they are ----

    /// <summary>
    /// The elements of a point, where nothing is done with points that are read but to take them apart, or zero. For
    /// these vectors of 64 bits are one step as well.
    /// </summary>
    private int WaysOfRead(LoadInst load)
    {
        if (load.Type is not VectorType || !_users.TryGetValue(load, out var users))
        {
            return 0;
        }

        int ways = WaysOfSplit(users[0], out _);
        return users.TrueForAll(user => WaysOfSplit(user, out _) == ways) ? ways : 0;
    }

    /// <summary>
    /// The elements of a point, where a shuffle takes the same one of each of all points in a vector, and which one that is;
    /// or zero where it does not.
    /// </summary>
    private static int WaysOfSplit(Instruction instruction, out int way)
    {
        way = 0;
        if (instruction is not ShuffleVectorInst { Operands: [{ Type: VectorType points }, _], Mask: var mask, Type: VectorType type } || !AreParts(type, 1) && !IsHalf(type))
        {
            return 0;
        }

        int ways = points.Count / mask.Length, first = Array.FindIndex(mask, static place => place >= 0);
        if (points.Count != ways * mask.Length || !HasWay(ways, type) || first < 0)
        {
            return 0;
        }

        way = mask[first] - (first * ways);
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] >= 0 && mask[i] != (i * ways) + way)
            {
                return 0;
            }
        }

        return way >= 0 && way < ways ? ways : 0;
    }

    /// <summary>
    /// The elements of a point, where a shuffle puts points together from two vectors that have all first elements, all
    /// second ones, and so on; or zero where it does not.
    /// </summary>
    private static int WaysOfJoin(Instruction instruction)
    {
        if (instruction is not ShuffleVectorInst { Operands: [{ Type: VectorType from }, _], Mask: var mask, Type: VectorType type })
        {
            return 0;
        }

        foreach (int ways in (ReadOnlySpan<int>)[4, 3])
        {
            // (with four, two of eight bytes are one vector that the steps can take)
            int count = mask.Length / ways;
            if (mask.Length % ways == 0 && count > 1 && 2 * from.Count >= mask.Length && HasWay(ways, type) && (AreParts(type, ways == 4 ? 2 : 3) || SizeOf(type) == ways * Bytes / 2) &&
                Array.TrueForAll([.. mask.Index()], each => each.Item < 0 || each.Item == (each.Index % ways * count) + (each.Index / ways)) &&
                Array.Exists(mask, static place => place >= 0))
            {
                return ways;
            }
        }

        return 0;
    }

    /// <summary>Whether a vector is some whole ones of 128 bits, in so many equal shares.</summary>
    private static bool AreParts(VectorType type, int shares) => SizeOf(type) is > 0 and var size && size % (Bytes * shares) == 0;

    private static bool IsHalf(IRType type) => SizeOf(type) == Bytes / 2;

    private static bool HasWay(int ways, VectorType type) =>
        type.Element is IntType { Bits: 8 or 16 } ? ways is 3 or 4 : ways == 4 && FunctionCompiler.ElementBits(type.Element) == 32;

    // ---- What they become ----

    private Value Split(ShuffleVectorInst shuffle, int ways, int way)
    {
        // (what is computed for one element of the points is there for the others in the same block)
        var points = shuffle.Operands[0];
        if (!_split.TryGetValue((points, shuffle.Parent, ways), out var vectors))
        {
            int each = PartOf(points.Type).Count;
            Value[] parts = [.. Enumerable.Range(0, SizeOf(points.Type) / Bytes).Select(i => Stretch(points, null, i * each, each))];
            _split[(points, shuffle.Parent, ways)] = vectors = [.. parts.Chunk(ways).Select(_groups.Split)];
        }

        return Together([.. vectors.Select(each => each[way])]);
    }

    private Value? Join(ShuffleVectorInst shuffle, int ways)
    {
        var type = (VectorType)shuffle.Type;
        bool isStored = _users.TryGetValue(shuffle, out var users) &&
            users.TrueForAll(user => user is StoreInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic });
        if (!isStored && ways == 3)
        {
            return null;
        }

        int each = PartOf(type, ways).Count, count = type.Count / ways;
        Value Of(int start, int length) => Stretch(shuffle.Operands[0], shuffle.Operands[1], start, length);
        if (isStored)
        {
            // (only the stores take it, and they are dropped as well)
            _stored[shuffle] = [.. Enumerable.Range(0, count / each).Select(i =>
                (Value[])[.. Enumerable.Range(0, ways).Select(way => Of((way * count) + (i * each), each))])];
            Drop(shuffle);
            return null;
        }

        int whole = PartOf(type).Count;
        return Together(count < whole
            ? _groups.Join([Of(0, whole), Of(whole, whole)]) is [var even, var odd]
                ? _groups.Join([even, odd])
                : []
            : [.. Enumerable.Range(0, count / each).SelectMany(i => _groups.Join([.. Enumerable.Range(0, ways).Select(way => Of((way * count) + (i * each), each))]))]);
    }

    /// <summary>So many elements that follow each other of one vector, or of two that do: one that is there already if one is.</summary>
    private Value Stretch(Value first, Value? second, int start, int count)
    {
        (first, second) = (Now(first), second is null ? null : Now(second));
        int have = ((VectorType)first.Type).Count;
        if (start >= have && second is not null)
        {
            (first, second, start) = (second, null, start - have);
        }

        if (start == 0 && count == have)
        {
            return first;
        }

        // Of what was put together from others
        if (first is ShuffleVectorInst { Mask: var mask, Operands: [var one, var other] } && start + count <= mask.Length)
        {
            var places = mask.AsSpan(start, count);
            if (places.ContainsAnyExcept(-1) is false)
            {
                return new ConstantUndef { Type = Aggregates.VectorOf(((VectorType)first.Type).Element, count), IsPoison = true };
            }

            int from = places[0], length = ((VectorType)one.Type).Count;
            bool isStretch = from >= 0 && from / length == (from + count - 1) / length;
            for (int i = 0; i < count; i++)
            {
                isStretch &= places[i] == from + i;
            }

            if (isStretch)
            {
                return Stretch(one, other, from, count);
            }
        }

        return Append(_code, new ShuffleVectorInst
        {
            Type = Aggregates.VectorOf(((VectorType)first.Type).Element, count),
            Op = Opcode.ShuffleVector,
            Mask = [.. Enumerable.Range(start, count)],
            Operands = [first, second ?? new ConstantUndef { Type = first.Type, IsPoison = true }],
        });
    }

    /// <summary>Vectors, a power of two of them, one after the other as one.</summary>
    private Value Together(Value[] vectors)
    {
        while (vectors.Length > 1)
        {
            vectors = [.. vectors.Chunk(2).Select(pair => Append(_code, new ShuffleVectorInst
            {
                Type = Aggregates.VectorOf(((VectorType)pair[0].Type).Element, 2 * ((VectorType)pair[0].Type).Count),
                Op = Opcode.ShuffleVector,
                Mask = [.. Enumerable.Range(0, 2 * ((VectorType)pair[0].Type).Count)],
                Operands = pair,
            }))];
        }

        return vectors[0];
    }

    /// <summary>The bytes of the elements, without what memory has after them where their number is no power of two.</summary>
    private static int SizeOf(IRType type) => ((VectorType)type).Count * FunctionCompiler.ElementBits(((VectorType)type).Element) / 8;

    /// <summary>The vectors of an element of points: of 128 bits, or of 64 where the points have no more.</summary>
    private static VectorType PartOf(IRType type, int ways) => SizeOf(type) < ways * Bytes
        ? Aggregates.VectorOf(((VectorType)type).Element, ((VectorType)type).Count / ways)
        : PartOf(type);

    private static VectorType PartOf(IRType type) =>
        Aggregates.VectorOf(((VectorType)type).Element, 8 * Bytes / FunctionCompiler.ElementBits(((VectorType)type).Element));

    /// <summary>The address so many bytes after another.</summary>
    private Value Near(Value address, int offset) => offset == 0 ? address : Append(_code, new GetElementPtrInst
    {
        Type = address.Type,
        Op = Opcode.GetElementPtr,
        SourceElementType = FunctionLowering.IntegerOf(8),
        IsInBounds = true,
        Operands = [address, new ConstantInt { Type = FunctionLowering.IntegerOf(64), Value = (UInt128)offset }],
    });
}
