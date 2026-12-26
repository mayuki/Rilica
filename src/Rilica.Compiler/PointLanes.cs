using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds points of two or four elements that are read or written one at a time into places of as many vectors
/// (AArch64's <c>ld4</c> and <c>st4</c> of a lane), before a function is lowered: what an image's filter does with the
/// pixels of a column, whose rows are not next to each other.
/// </summary>
/// <remarks>
/// Element by element that is a load and an insertion for each. A point is a number of 16 to 64 bits as well, which a
/// vector of such numbers takes in one instruction, and all the points together are taken apart by a few steps then
/// (<see cref="VectorGroups"/>, which comes after this).
/// </remarks>
internal sealed class PointLanes : FunctionRewriting
{
    private const int Bytes = 16;

    /// <summary>For each load of a point to one place, all that fill the same vectors in turn.</summary>
    private readonly Dictionary<CallInst, Fill> _fills = new(ReferenceEqualityComparer.Instance);

    /// <summary>For each store of a point, the vectors that it and others store from.</summary>
    private readonly Dictionary<CallInst, Spill> _spills = new(ReferenceEqualityComparer.Instance);

    /// <summary>The points of two such loads after each other.</summary>
    private readonly Dictionary<(Fill, Fill, BasicBlock), Value> _pairs = [];

    /// <summary>Loads of a point to each place of so many vectors, and the vectors of whole points that they become.</summary>
    private sealed class Fill
    {
        public required Lane Shape { get; init; }

        public required CallInst Last { get; init; }

        public Value?[] Parts { get; init; } = [];

        public Value? Points { get; set; }
    }

    private sealed class Spill
    {
        public Value[]? Parts { get; set; }
    }

    /// <summary>A load or store of one point: the elements of a point, the type of the vectors, and which place it is.</summary>
    private readonly record struct Lane(int Ways, VectorType Type, int Place)
    {
        public int PointBits => Ways * FunctionCompiler.ElementBits(Type.Element);

        /// <summary>The points of a vector of 128 bits.</summary>
        public int Each => 8 * Bytes / PointBits;
    }

    private PointLanes(Function function) : base(function)
    {
        var users = new Dictionary<Value, List<Instruction>>(ReferenceEqualityComparer.Instance);
        var loads = new List<(CallInst Call, Lane Lane)>();
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is ExtractValueInst or CallInst { Type: StructType })
                {
                    (users.TryGetValue(operand, out var list) ? list : users[operand] = []).Add(instruction);
                }
            }

            if (instruction is CallInst call && LaneOf(call, "ld") is { } lane)
            {
                loads.Add((call, lane));
            }
        }

        FindFills(loads, users);
        FindSpills();
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => i is CallInst call && (LaneOf(call, "ld") ?? LaneOf(call, "st")) is not null)))
        {
            var lanes = new PointLanes(function);
            lanes.ReplaceEach(lanes.Replace);
        }
    }

    // ---- Which they are ----

    private static Lane? LaneOf(CallInst call, string kind)
    {
        if (call.IntrinsicName is not { } name || FunctionCompiler.BaseName(name) is not { } known ||
            known != $"aarch64.neon.{kind}2lane" && known != $"aarch64.neon.{kind}4lane" ||
            call.Operands is not [{ Type: VectorType type }, .., ConstantInt place, _])
        {
            return null;
        }

        var lane = new Lane(call.Operands.Length - 2, type, (int)place.ZExtValue);
        return lane.PointBits is >= 16 and <= 64 && lane.Place < type.Count ? lane : null;
    }

    /// <summary>Loads of which each takes the vectors that the one before it gives, for nothing else, up to one that has all places.</summary>
    private void FindFills(List<(CallInst Call, Lane Lane)> loads, Dictionary<Value, List<Instruction>> users)
    {
        var before = new Dictionary<CallInst, CallInst>(ReferenceEqualityComparer.Instance);
        var lanes = new Dictionary<CallInst, Lane>(ReferenceEqualityComparer.Instance);
        foreach (var (call, lane) in loads)
        {
            if (users.TryGetValue(call, out var taking) && taking.TrueForAll(static user => user is ExtractValueInst { Indices.Length: 1 }))
            {
                lanes[call] = lane;
                if (Previous(call, lane) is { } previous)
                {
                    before[call] = previous;
                }
            }
        }

        foreach (var last in lanes.Keys.Except(before.Values))
        {
            // (the first of them may get any vectors: nothing of those is left)
            var all = new List<CallInst> { last };
            while (all.Count < lanes[last].Type.Count && before.TryGetValue(all[^1], out var previous))
            {
                all.Add(previous);
            }

            if (all.Select(call => lanes[call].Place).Distinct().Count() == lanes[last].Type.Count)
            {
                var fill = new Fill { Shape = lanes[last], Last = last, Parts = new Value?[lanes[last].Type.Count / lanes[last].Each] };
                all.ForEach(call => _fills[call] = fill);
            }
        }

        CallInst? Previous(CallInst call, Lane lane)
        {
            CallInst? previous = null;
            for (int way = 0; way < lane.Ways; way++)
            {
                if (call.Operands[way] is not ExtractValueInst { Operands: [CallInst from], Indices: [var index] } taken || index != way || users[taken].Count != 1 ||
                    (previous ??= from) != from)
                {
                    return null;
                }
            }

            return lanes.TryGetValue(previous!, out var other) && other.Ways == lane.Ways && other.Type.Count == lane.Type.Count && users[previous!].Count == lane.Ways &&
                previous!.Parent == call.Parent
                ? previous
                : null;
        }
    }

    /// <summary>Stores of two points or more of the same vectors in a block.</summary>
    private void FindSpills()
    {
        foreach (var block in Function.Blocks)
        {
            var groups = new List<(Value[] Vectors, List<(CallInst Call, int Place)> Stores)>();
            foreach (var instruction in block.Instructions)
            {
                if (instruction is CallInst call && LaneOf(call, "st") is { } lane && lane.Type.Count >= lane.Each)
                {
                    Value[] vectors = call.Operands[..^2];
                    int found = groups.FindIndex(group => group.Vectors.SequenceEqual(vectors, ReferenceEqualityComparer.Instance));
                    if (found < 0)
                    {
                        (found, groups) = (groups.Count, [.. groups, (vectors, [])]);
                    }

                    groups[found].Stores.Add((call, lane.Place));
                }
            }

            foreach (var (_, stores) in groups)
            {
                if (stores.DistinctBy(static store => store.Place).Count() > 1)
                {
                    var spill = new Spill();
                    stores.ForEach(store => _spills[store.Call] = spill);
                }
            }
        }
    }

    // ---- What they become ----

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        switch (instruction)
        {
            case CallInst call when _fills.TryGetValue(call, out var fill):
                Load(code, call, fill);
                Drop(call);
                return null;

            case ExtractValueInst { Operands: [CallInst call], Indices: [int way] } when _fills.TryGetValue(call, out var fill):
                Drop(instruction);
                return call == fill.Last ? Taken(code, fill.Points!, way, fill.Shape.Ways) : null;

            // Those of one element from two such loads after each other are those of all their points
            case ShuffleVectorInst { Operands: [var first, var second], Mask: var mask } when OneOf(first) is (var fill, var way) && OneOf(second) is (var other, var same) &&
                way == same && fill.Shape.Ways == other.Shape.Ways && mask.Length == 2 * fill.Shape.Type.Count && Array.TrueForAll([.. mask.Index()], static each => each.Item < 0 || each.Item == each.Index):
                if (!_pairs.TryGetValue((fill, other, instruction.Parent!), out var points))
                {
                    _pairs[(fill, other, instruction.Parent!)] = points = Together(code, [fill.Points!, other.Points!]);
                }

                return Taken(code, points, way, fill.Shape.Ways);

            case CallInst call when _spills.TryGetValue(call, out var spill):
                Store(code, call, spill);
                Drop(call);
                return null;

            default:
                return null;
        }

        (Fill Fill, int Way)? OneOf(Value value) =>
            value is ExtractValueInst { Operands: [CallInst call], Indices: [int way] } && _fills.TryGetValue(call, out var fill) && call == fill.Last && fill.Points is not null
                ? (fill, way)
                : null;
    }

    private static void Load(List<Instruction> code, CallInst call, Fill fill)
    {
        var lane = LaneOf(call, "ld")!.Value;
        var point = FunctionLowering.IntegerOf(lane.PointBits);
        var type = Aggregates.VectorOf(point, lane.Each);
        var loaded = Append(code, new LoadInst { Type = point, Op = Opcode.Load, Align = 1, Operands = [call.Operands[^1]] });
        ref var part = ref fill.Parts[lane.Place / lane.Each];
        part = Append(code, new Instruction
        {
            Type = type,
            Op = Opcode.InsertElement,
            Operands = [part ?? new ConstantUndef { Type = type, IsPoison = true }, loaded, Place(lane.Place % lane.Each)],
        });

        if (call == fill.Last)
        {
            var elements = Aggregates.VectorOf(lane.Type.Element, lane.Each * lane.Ways);
            fill.Points = Together(code, [.. fill.Parts.Select(vector => Append(code, new Instruction { Type = elements, Op = Opcode.BitCast, Operands = [vector!] }))]);
        }
    }

    private static void Store(List<Instruction> code, CallInst call, Spill spill)
    {
        var lane = LaneOf(call, "st")!.Value;
        int count = lane.Type.Count;
        var point = FunctionLowering.IntegerOf(lane.PointBits);
        if (spill.Parts is null)
        {
            Value[] halves = [.. call.Operands[..^2].Chunk(lane.Ways / 2).Select(vectors => Together(code, vectors))];
            var points = Append(code, new ShuffleVectorInst
            {
                Type = Aggregates.VectorOf(lane.Type.Element, lane.Ways * count),
                Op = Opcode.ShuffleVector,
                Mask = [.. Enumerable.Range(0, lane.Ways * count).Select(i => (i % lane.Ways * count) + (i / lane.Ways))],
                Operands = halves,
            });
            int elements = lane.Each * lane.Ways;
            spill.Parts = [.. Enumerable.Range(0, count / lane.Each).Select(i => Append(code, new Instruction
            {
                Type = Aggregates.VectorOf(point, lane.Each),
                Op = Opcode.BitCast,
                Operands = [count == lane.Each ? points : Append(code, new ShuffleVectorInst
                {
                    Type = Aggregates.VectorOf(lane.Type.Element, elements),
                    Op = Opcode.ShuffleVector,
                    Mask = [.. Enumerable.Range(i * elements, elements)],
                    Operands = [points, new ConstantUndef { Type = points.Type, IsPoison = true }],
                })],
            }))];
        }

        var taken = Append(code, new Instruction
        {
            Type = point,
            Op = Opcode.ExtractElement,
            Operands = [spill.Parts[lane.Place / lane.Each], Place(lane.Place % lane.Each)],
        });
        Append(code, new StoreInst { Type = call.Type, Op = Opcode.Store, Align = 1, Operands = [taken, call.Operands[^1]] });
    }

    /// <summary>Of points in a vector, the same element of each.</summary>
    private static ShuffleVectorInst Taken(List<Instruction> code, Value points, int way, int ways)
    {
        var type = (VectorType)points.Type;
        return Append(code, new ShuffleVectorInst
        {
            Type = Aggregates.VectorOf(type.Element, type.Count / ways),
            Op = Opcode.ShuffleVector,
            Mask = [.. Enumerable.Range(0, type.Count / ways).Select(i => (i * ways) + way)],
            Operands = [points, new ConstantUndef { Type = type, IsPoison = true }],
        });
    }

    /// <summary>Vectors, a power of two of them, one after the other as one.</summary>
    private static Value Together(List<Instruction> code, Value[] vectors)
    {
        while (vectors.Length > 1)
        {
            vectors = [.. vectors.Chunk(2).Select(pair => Append(code, new ShuffleVectorInst
            {
                Type = Aggregates.VectorOf(((VectorType)pair[0].Type).Element, 2 * ((VectorType)pair[0].Type).Count),
                Op = Opcode.ShuffleVector,
                Mask = [.. Enumerable.Range(0, 2 * ((VectorType)pair[0].Type).Count)],
                Operands = pair,
            }))];
        }

        return vectors[0];
    }

    private static ConstantInt Place(int place) => new() { Type = FunctionLowering.IntegerOf(32), Value = (UInt128)place };
}
