using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Makes one shuffle of several that follow each other, before a function is compiled: where what a shuffle takes its
/// elements from are shuffles themselves, it takes them from what those have them from.
/// </summary>
/// <remarks>
/// <para><c>arm_neon.h</c> has vectors of 64 bits and of 128. A program that turns a matrix or widens pixels cuts vectors
/// in halves, zips those and puts them together again, each a shuffle, and more so where the elements are taken as wider
/// ones in between. For AArch64 most of these are nothing but another name of a register, or are instructions of their
/// own that LLVM's back end finds in the end. Here they are what the JIT is given, which joins none of them.</para>
/// <para>What is made has no more than two vectors to take from, as the shuffles of the IR have, and is not more to do
/// than what it replaces (<see cref="ShufflePlan.Cost"/>). It is done for vectors of up to 128 bits: a wider one that is
/// put together of parts is so already.</para>
/// </remarks>
internal sealed class ShuffleCombining : FunctionRewriting
{
    private const int MostBytes = ShufflePlan.Bytes;

    /// <summary>How many shuffles that follow each other are looked through.</summary>
    private const int Depth = 8;

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);

    /// <summary>What something else takes than an instruction that widens its elements.</summary>
    private readonly HashSet<Value> _isTakenAsIs = new(ReferenceEqualityComparer.Instance);

    /// <summary>What stands for all zeros of the IR, so that they are one vector.</summary>
    private readonly ConstantZero _zeros = new() { Type = Aggregates.VectorOf(FunctionLowering.IntegerOf(8), MostBytes) };

    /// <summary>A byte of a vector: which byte of which vector it is. Without one, it is not defined.</summary>
    private readonly record struct Origin(Value? Vector, int Place);

    private ShuffleCombining(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
                if (instruction.Op is not (Opcode.ZExt or Opcode.SExt))
                {
                    _isTakenAsIs.Add(operand);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => IsCut(i) || HalfOf(i) is not null || (i is ShuffleVectorInst or { Op: Opcode.ZExt or Opcode.SExt } && Array.Exists(i.Operands, IsMade)))))
        {
            var combining = new ShuffleCombining(function);
            combining.ReplaceEach(combining.Replace);
        }

        static bool IsMade(Value value) => IsShuffle(Bits(value));
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (instruction.Op is Opcode.ZExt or Opcode.SExt)
        {
            return OfUpperHalf(instruction, code);
        }

        if (HalfOf(instruction) is { } half)
        {
            return AsVector(half, (VectorType)instruction.Type, code);
        }

        if (!IsShuffle(instruction) || SizeOf(instruction.Type) is not (> 0 and <= MostBytes) ||
            !Array.TrueForAll(instruction.Operands, static operand => SizeOf(operand.Type) > 0) || Simplify(instruction) is not { } origins)
        {
            return null;
        }

        var made = Make(code, (VectorType)instruction.Type, origins);
        _uses[made] = _uses.GetValueOrDefault(made) + _uses.GetValueOrDefault(instruction);
        return made;
    }

    /// <summary>
    /// Elements that are widened of the upper half of 128 bits: a processor of Arm64 has an instruction for that, and one
    /// of x64 one that puts zeros between them.
    /// </summary>
    private Instruction? OfUpperHalf(Instruction widening, List<Instruction> code)
    {
        if (Now(widening.Operands[0]) is not ShuffleVectorInst { Operands: [var vector, _], Mask: var mask } shuffle || SizeOf(vector.Type) != MostBytes ||
            SizeOf(shuffle.Type) != MostBytes / 2 || !Array.TrueForAll([.. mask.Index()], each => each.Item == mask.Length + each.Index))
        {
            return null;
        }

        int bits = 8 * ElementSizeOf(shuffle.Type);
        if (bits == 0 || ((VectorType)shuffle.Type).Element is not IntType)
        {
            return null;
        }

        var twice = Aggregates.VectorOf(FunctionLowering.IntegerOf(2 * bits), mask.Length);
        var upper = Call(code, widening.Op == Opcode.SExt ? VectorIdioms.SignedUpper : VectorIdioms.UnsignedUpper, twice, vector);
        return FunctionCompiler.ElementBits(((VectorType)widening.Type).Element) == 2 * bits
            ? upper
            : Append(code, new Instruction { Type = widening.Type, Op = widening.Op, Operands = [upper] });
    }

    /// <summary>
    /// The vector whose bits an instruction makes the first element of another, as a number in between, and null for any other:
    /// what <c>vcombine_s64</c> of <c>arm_neon.h</c> takes are vectors of one element, which clang has as numbers.
    /// </summary>
    private static Value? HalfOf(Instruction instruction) =>
        instruction is { Op: Opcode.InsertElement, Operands: [ConstantUndef, Instruction { Op: Opcode.BitCast, Operands: [{ } vector] }, ConstantInt { ZExtValue: 0UL }] } &&
        SizeOf(vector.Type) is > 0 and var size && size == ElementSizeOf(instruction.Type) && SizeOf(instruction.Type) <= MostBytes
            ? vector
            : null;

    /// <summary>A vector as the first element of a type, with nothing in the others. It does not leave its register for that.</summary>
    private Instruction AsVector(Value vector, VectorType type, List<Instruction> code)
    {
        vector = Now(vector);
        _uses[vector] = _uses.GetValueOrDefault(vector) + 1;
        if (type.Count > 1)
        {
            var from = (VectorType)vector.Type;
            vector = Append(code, new ShuffleVectorInst
            {
                Type = Aggregates.VectorOf(from.Element, from.Count * type.Count),
                Op = Opcode.ShuffleVector,
                Mask = [.. Enumerable.Range(0, from.Count * type.Count).Select(i => i < from.Count ? i : -1)],
                Operands = [vector, new ConstantUndef { Type = from, IsPoison = true }],
            });
        }

        return Append(code, new Instruction { Type = type, Op = Opcode.BitCast, Operands = [vector] });
    }

    /// <summary>Whether an instruction only puts bytes of vectors in other places.</summary>
    private static bool IsShuffle(Value value) => value is ShuffleVectorInst or Instruction { Op: Opcode.Trunc, Type: VectorType { Element: IntType { Bits: > 1 } } };

    /// <summary>
    /// Whether it cuts the elements of one vector of up to 128 bits, which is a shuffle of its bytes: of the lower ones, or
    /// of others where the elements are shifted first.
    /// </summary>
    private static bool IsCut(Instruction instruction) =>
        instruction.Op == Opcode.Trunc && IsShuffle(instruction) && SizeOf(instruction.Operands[0].Type) is > 0 and <= MostBytes;

    // ---- Where the bytes come from ----

    /// <summary>
    /// Where each byte of a shuffle comes from if shuffles before it are looked through, or null where that is no less
    /// to do.
    /// </summary>
    private Origin[]? Simplify(Instruction shuffle)
    {
        var first = OriginsOf(shuffle);
        bool isCut = IsCut(shuffle);
        if (!isCut && !Array.Exists(VectorsOf(first), IsShuffle))
        {
            return null;
        }

        // The upper half of a vector is nothing to do where its elements are widened (OfUpperHalf)
        bool isWidened = !_isTakenAsIs.Contains(shuffle);
        int cost = Cost(first);
        Origin[]? best = isCut ? first : null;

        // Through all of them, and else through as many as leave two vectors
        var all = first;
        for (int depth = 0; depth < Depth && Array.Exists(VectorsOf(all), IsShuffle); depth++)
        {
            all = Through(all, static _ => true);
            Consider(all);
        }

        Origin[]? some = first;
        for (int depth = 0; depth < Depth && ReferenceEquals(best, isCut ? first : null) && some is not null; depth++)
        {
            var from = some;
            some = VectorsOf(from).Where(IsShuffle).Select(one => Through(from, vector => vector == one))
                .FirstOrDefault(static origins => VectorsOf(origins).Length <= 2);
            if (some is not null)
            {
                Consider(some);
            }
        }

        return best;

        void Consider(Origin[] origins)
        {
            if (VectorsOf(origins).Length > 2)
            {
                return;
            }

            // (a shuffle that nothing else takes from is not made any more)
            int spared = VectorsOf(first).Except(VectorsOf(origins)).Where(vector => IsShuffle(vector) && _uses.GetValueOrDefault(vector) == 1)
                .Sum(vector => CostOf(OriginsOf((Instruction)vector)));
            int now = Cost(origins);
            if (now <= cost + spared && (best is null || now < Cost(best)))
            {
                best = origins;
            }
        }

        int Cost(Origin[] origins) => isWidened && IsUpperHalf(origins) ? 0 : CostOf(origins);
    }

    private static bool IsUpperHalf(Origin[] origins) =>
        origins is [{ Vector: { } vector }, ..] && origins.Length == MostBytes / 2 && SizeOf(vector.Type) == MostBytes &&
        Array.TrueForAll([.. origins.Index()], each => each.Item.Vector == vector && each.Item.Place == origins.Length + each.Index);

    /// <summary>The same bytes, where those of the shuffles that are chosen are what the shuffle has them from.</summary>
    private Origin[] Through(Origin[] origins, Func<Value, bool> isChosen)
    {
        var known = new Dictionary<Value, Origin[]>(ReferenceEqualityComparer.Instance);
        return Array.ConvertAll(origins, origin =>
        {
            if (origin.Vector is not Instruction shuffle || !IsShuffle(shuffle) || !isChosen(shuffle))
            {
                return origin;
            }

            if (!known.TryGetValue(shuffle, out var bytes))
            {
                known[shuffle] = bytes = OriginsOf(shuffle);
            }

            return bytes[origin.Place];
        });
    }

    private Origin[] OriginsOf(Instruction instruction)
    {
        int size = ElementSizeOf(instruction.Type), from = ElementSizeOf(instruction.Operands[0].Type);
        var origins = new Origin[SizeOf(instruction.Type)];
        if (instruction is not ShuffleVectorInst shuffle)
        {
            // Elements that are cut, from the byte on that they are shifted to the lowest place
            var (cut, first) = Now(instruction.Operands[0]) is var operand &&
                operand is Instruction { Op: Opcode.LShr or Opcode.AShr, Operands: [var shifted, var by] } &&
                FunctionCompiler.SplatConstant(by) is { } bits && bits % 8 == 0 && (bits / 8) + (uint)size <= (uint)from
                ? (shifted, (int)bits / 8)
                : (operand, 0);
            var vector = Bits(Now(cut));
            return [.. Enumerable.Range(0, origins.Length).Select(i => new Origin(vector, (i / size * from) + first + (i % size)))];
        }

        int count = ((VectorType)shuffle.Operands[0].Type).Count;
        for (int i = 0; i < origins.Length; i++)
        {
            if (shuffle.Mask[i / size] is >= 0 and var element && Bits(Now(shuffle.Operands[element / count])) is var vector and not ConstantUndef)
            {
                origins[i] = vector is ConstantZero ? new Origin(_zeros, 0) : new Origin(vector, (element % count * size) + (i % size));
            }
        }

        return origins;
    }

    /// <summary>The vector that has the same bits, whatever its elements are taken as.</summary>
    private static Value Bits(Value vector)
    {
        while (vector is Instruction { Op: Opcode.BitCast, Operands: [var source] } && SizeOf(source.Type) > 0)
        {
            vector = source;
        }

        return vector;
    }

    private static Value[] VectorsOf(Origin[] origins) =>
        [.. origins.Select(static origin => origin.Vector).OfType<Value>().Distinct(ReferenceEqualityComparer.Instance).Cast<Value>()];

    private static int CostOf(Origin[] origins)
    {
        var vectors = VectorsOf(origins);
        if (vectors.Length > 2)
        {
            return int.MaxValue;
        }

        // (a wider one is cut into its parts, or put together of them, of which there may be more than two)
        if (origins.Length > MostBytes || Array.Exists(vectors, static vector => SizeOf(vector.Type) > MostBytes))
        {
            return 2 * vectors.Length;
        }

        Span<int> places = stackalloc int[MostBytes];
        places.Fill(-1);
        for (int i = 0; i < origins.Length; i++)
        {
            places[i] = origins[i].Vector is { } vector ? (MostBytes * Array.IndexOf(vectors, vector)) + (vector is ConstantZero ? i : origins[i].Place) : -1;
        }

        // Of one vector and zeros it is one instruction in any order
        return Array.Exists(vectors, static vector => vector is ConstantZero) ? 1 : ShufflePlan.Of(places).Cost;
    }

    /// <summary>The bytes of a vector whose elements are whole bytes, and 0 for any other type.</summary>
    internal static int SizeOf(IRType type) => ElementSizeOf(type) * ((type as VectorType)?.Count ?? 0);

    private static int ElementSizeOf(IRType type) => type is VectorType { Element: IntType { Bits: 8 or 16 or 32 or 64 } or FloatType { Bits: 16 or 32 or 64 } } vector
        ? CilTypes.BitsOf(CilTypes.LaneOf(vector.Element)!.Value) / 8
        : 0;

    // ---- What is put in its place ----

    private Value Make(List<Instruction> code, VectorType type, Origin[] origins)
    {
        var vectors = VectorsOf(origins);
        if (vectors.Length == 0)
        {
            return new ConstantUndef { Type = type, IsPoison = true };
        }

        // In elements of the type that is wanted, or of narrower ones where some are put together of parts, or a vector is
        // not made of such elements (one of 32 bits, of which more are not defined, beside one of 64)
        int bytes = vectors.Max(static vector => SizeOf(vector.Type)), size = ElementSizeOf(type);
        int[]? mask;
        while (Array.Exists(vectors, vector => vector is not ConstantZero && SizeOf(vector.Type) % size != 0) || (mask = MaskOf(size)) is null)
        {
            size /= 2;
        }

        var element = size == ElementSizeOf(type) ? type.Element : FunctionLowering.IntegerOf(8 * size);
        var taken = Aggregates.VectorOf(element, bytes / size);
        var operands = Array.ConvertAll(vectors, vector =>
        {
            if (vector is ConstantZero)
            {
                return new ConstantZero { Type = taken };
            }

            // (a vector of 64 bits beside one of 128 is the lower half of one)
            var own = Aggregates.VectorOf(element, SizeOf(vector.Type) / size);
            var cast = As(vector, own);
            return own.Count == taken.Count
                ? cast
                : Add(new ShuffleVectorInst
                {
                    Type = taken,
                    Op = Opcode.ShuffleVector,
                    Mask = [.. Enumerable.Range(0, taken.Count).Select(i => i < own.Count ? i : -1)],
                    Operands = [cast, Undefined(own)],
                });
        });

        return As(
            Add(new ShuffleVectorInst
            {
                Type = Aggregates.VectorOf(element, origins.Length / size),
                Op = Opcode.ShuffleVector,
                Mask = mask,
                Operands = [operands[0], operands.Length > 1 ? operands[1] : Undefined(taken)],
            }),
            type);

        Value As(Value vector, VectorType wanted) =>
            CilTypes.LaneOf(((VectorType)vector.Type).Element) == CilTypes.LaneOf(wanted.Element)
                ? vector
                : Add(new Instruction { Type = wanted, Op = Opcode.BitCast, Operands = [vector] });

        static Value Undefined(IRType of) => new ConstantUndef { Type = of, IsPoison = true };

        Instruction Add(Instruction instruction)
        {
            Append(code, instruction);
            foreach (var operand in instruction.Operands)
            {
                _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
            }

            return instruction;
        }

        int[]? MaskOf(int size)
        {
            int count = bytes / size;
            var mask = new int[origins.Length / size];
            mask.AsSpan().Fill(-1);
            for (int i = 0; i < origins.Length; i++)
            {
                if (origins[i].Vector is not { } vector)
                {
                    continue;
                }

                int place = vector is ConstantZero ? i % size : origins[i].Place;
                int index = (Array.IndexOf(vectors, vector) * count) + (place / size);
                if (place % size != i % size || (mask[i / size] >= 0 && mask[i / size] != index))
                {
                    return null;
                }

                mask[i / size] = index;
            }

            return mask;
        }
    }
}
