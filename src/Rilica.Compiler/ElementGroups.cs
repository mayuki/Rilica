using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Takes vectors of points apart, of two, three or four elements each (the colours of an image, the channels of a sound),
/// into a vector for each element of a point, and puts such together again: with as few instructions as x64 and Arm64
/// need, which is not the same for both.
/// </summary>
/// <remarks>
/// <para>For four bytes or shorts, Arm64 takes every other element of two vectors and does so again. x64 has no such
/// instruction for them; it puts those of one element of a point next to each other in each vector, by one permutation,
/// and then takes them as numbers of 32 bits and of 64, which are two steps as well. Each step is an intrinsic that both
/// have something for (<see cref="VectorIdioms.Arranged"/>, <see cref="VectorIdioms.PairsLow"/> and what follows it).</para>
/// <para>Of three no step is in halves. The places of an element of the points are others in each of the three vectors: x64
/// chooses by place and permutes once. Arm64 has one instruction that takes elements from up to four vectors.</para>
/// </remarks>
/// <param name="append">Puts an instruction after those that were made before.</param>
/// <param name="call">Makes the call of an intrinsic that only the function compiler knows.</param>
internal sealed class ElementGroups(Func<Instruction, Instruction> append, Func<string, VectorType, Value[], CallInst> call)
{
    private const int Bytes = 16;

    private static readonly VectorType s_bytes = Aggregates.VectorOf(FunctionLowering.IntegerOf(8), Bytes);

    /// <summary>Whether vectors of a type have so many elements of a point that there is a way for, other than with two at a time.</summary>
    public static bool HasSteps(int ways, VectorType type) =>
        ways is 3 or 4 && type is { Size: Bytes, Element: IntType { Bits: 8 or 16 } };

    /// <summary>
    /// Of vectors that follow each other, the first element and each that is their number after it, the second and those
    /// after that, and so on. Their number is a power of two, or there are steps for it (<see cref="HasSteps"/>).
    /// </summary>
    public Value[] Split(Value[] vectors)
    {
        int ways = vectors.Length;
        var type = (VectorType)vectors[0].Type;
        int count = type.Count, size = FunctionCompiler.ElementBits(type.Element) / 8;
        if (ways == 1 || count == 1)
        {
            return vectors;
        }

        if (!HasSteps(ways, type))
        {
            // With four, the ones at even places of those at even places are the first
            Value[] Half(int odd) => Split([.. vectors.Chunk(2).Select(pair => Shuffle(pair[0], pair[1], [.. Enumerable.Range(0, count).Select(i => (2 * i) + odd)]))]);
            Value[] even = Half(0), others = Half(1);
            return [.. even.Zip(others, static (first, second) => (Value[])[first, second]).SelectMany(static both => both)];
        }

        if (ways == 3)
        {
            return [.. Enumerable.Range(0, 3).Select(way =>
            {
                int[] places = [.. Enumerable.Range(0, count).Select(i => (3 * i) + way)];
                return OfThree(VectorIdioms.OneOfThree, vectors, size, places, Places(size, places.Select(place => place % count)));
            })];
        }

        // (the ones that Arm64 has at even places come before the others)
        int each = count / 4;
        var arrangement = Places(size, Enumerable.Range(0, count).Select(i => (4 * (i % each)) + ((int[])[0, 2, 1, 3])[i / each]));
        Value[] arranged = [.. vectors.Select(vector => call(VectorIdioms.Arranged, type, [vector, arrangement]))];
        Value Pairs(string step, Value first, Value second) => call(step, type, [first, second]);
        Value[] low = [.. arranged.Chunk(2).Select(pair => Pairs(VectorIdioms.PairsLow, pair[0], pair[1]))];
        Value[] high = [.. arranged.Chunk(2).Select(pair => Pairs(VectorIdioms.PairsHigh, pair[0], pair[1]))];
        return
        [
            Pairs(VectorIdioms.HalvesLow, low[0], low[1]), Pairs(VectorIdioms.HalvesLow, high[0], high[1]),
            Pairs(VectorIdioms.HalvesHigh, low[0], low[1]), Pairs(VectorIdioms.HalvesHigh, high[0], high[1]),
        ];
    }

    /// <summary>The first element of each vector, then the second of each, and so on, in as many vectors.</summary>
    public Value[] Join(Value[] vectors)
    {
        int ways = vectors.Length;
        var type = (VectorType)vectors[0].Type;
        int count = type.Count, size = FunctionCompiler.ElementBits(type.Element) / 8;
        if (ways == 1 || count == 1)
        {
            return vectors;
        }

        if (ways == 3)
        {
            // An element is at the same place of a vector for all three that there will be, so one permutation is enough
            Value[] arranged = [.. vectors.Select((vector, way) =>
            {
                int[] places = new int[count];
                for (int i = 0; i < count; i++)
                {
                    places[((3 * i) + way) % count] = i;
                }

                return call(VectorIdioms.Arranged, type, [vector, Places(size, places)]);
            })];
            return [.. Enumerable.Range(0, 3).Select(vector =>
                OfThree(VectorIdioms.JoinOfThree, arranged, size, [.. Enumerable.Range(vector * count, count).Select(i => (i % 3 * count) + (i / 3))], null))];
        }

        // The ones at even places by themselves and the others, and then an element of the one and of the other in turns
        Value[] even = Join([.. vectors.Where(static (_, i) => i % 2 == 0)]);
        Value[] odd = Join([.. vectors.Where(static (_, i) => i % 2 != 0)]);
        return [.. even.Zip(odd).SelectMany(pair => (Value[])[InTurns(pair, 0), InTurns(pair, count / 2)])];

        Value InTurns((Value First, Value Second) pair, int from) =>
            Shuffle(pair.First, pair.Second, [.. Enumerable.Range(0, count).Select(i => from + (i / 2) + (i % 2 * count))]);
    }

    /// <summary>
    /// Elements of three vectors, by their places among those of all: for each place all ones where it is of the first,
    /// and where it is of the second, for the processors that choose, and the places themselves for the one that has them.
    /// </summary>
    /// <param name="permuted">Where the elements are in what was chosen, or null where they are in their places then.</param>
    private CallInst OfThree(string step, Value[] vectors, int size, int[] places, ConstantAggregate? permuted)
    {
        int count = places.Length;
        ConstantAggregate Chosen(int vector)
        {
            // (one is chosen for the place that it has in its vector, which is where it is to be if it is not permuted)
            var chosen = new int[count];
            for (int i = 0; i < count; i++)
            {
                chosen[permuted is null ? i : places[i] % count] = places[i] / count == vector ? 0xFF : 0;
            }

            return BytesOf([.. chosen.SelectMany(each => Enumerable.Repeat(each, size))]);
        }

        Value[] operands = [.. vectors, Chosen(0), Chosen(1), Places(size, places)];
        return call(step, (VectorType)vectors[0].Type, permuted is null ? operands : [.. operands, permuted]);
    }

    /// <summary>The places of bytes for those of elements.</summary>
    private static ConstantAggregate Places(int size, IEnumerable<int> places) =>
        BytesOf([.. places.SelectMany(place => Enumerable.Range(place * size, size))]);

    private static ConstantAggregate BytesOf(int[] bytes) => new()
    {
        Type = s_bytes,
        Elements = [.. bytes.Select(static value => new ConstantInt { Type = s_bytes.Element, Value = (UInt128)value })],
    };

    private Instruction Shuffle(Value first, Value second, int[] mask) => append(new ShuffleVectorInst
    {
        Type = Aggregates.VectorOf(((VectorType)first.Type).Element, mask.Length),
        Op = Opcode.ShuffleVector,
        Mask = mask,
        Operands = [first, second],
    });
}
