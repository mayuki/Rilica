using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Rilica.IR;

namespace Rilica.Compiler;

/// <remarks>
/// <para>Vectors of more bits than the runtime has a type for (<see cref="Aggregates.IsSplit"/>). clang makes them where
/// it is told of a processor with vectors: a loop that counts in elements of 64 bits what it reads as bytes has 16 of
/// them at once, which are eight registers to its back end. Here they are vectors of 512 bits, as the leaves of an
/// aggregate are.</para>
/// <para>What computes each element from the same element of its operands is done in stretches: of as many elements as
/// the widest of what it takes and gives has in 512 bits. So <c>zext &lt;64 x i8> to &lt;64 x i64></c> is eight times
/// one of 8 elements, of a stretch each of the one vector that the bytes are. Elements of 128 bits, which no vector of
/// the runtime has, are computed one by one.</para>
/// <para>A vector of truth values is no wider than 64 of them for being compared of a wide one, but is wanted in the
/// same stretches where it selects such: it is kept as it was computed, and made one value where something asks for
/// that.</para>
/// </remarks>
internal sealed partial class FunctionLowering
{
    private const string ReductionPrefix = "llvm.vector.reduce.";

    /// <summary>The intrinsics that compute each element from the same element of their operands.</summary>
    private static readonly HashSet<string> s_elementwise =
    [
        "smax", "smin", "umax", "umin", "sadd.sat", "ssub.sat", "uadd.sat", "usub.sat", "abs", "fshl", "fshr",
        "ctpop", "ctlz", "cttz", "bswap", "bitreverse",
        "fabs", "copysign", "sqrt", "fma", "fmuladd", "minnum", "maxnum", "minimum", "maximum",
        "floor", "ceil", "trunc", "rint", "nearbyint", "round", "roundeven",
    ];

    // Of an instruction whose truth values are computed in stretches: those
    private readonly Dictionary<Instruction, Value[]> _masks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, int> _atOnce = new(ReferenceEqualityComparer.Instance);

    // ---- What is taken apart ----

    /// <summary>Whether an instruction of vectors is done in more than one, for how wide they are.</summary>
    private bool IsTakenApart(Instruction instruction) => instruction switch
    {
        { Op: Opcode.ShuffleVector or Opcode.InsertElement } => IsOfWideVectors(instruction),
        { Op: Opcode.BitCast or Opcode.ExtractElement } =>
            IsOfWideVectors(instruction) || IsMaskInStretches(instruction.Operands[0]) || IsOfWideIntegers(instruction),
        CallInst call when IsReduction(call) => IsOfWideVectors(call) || IsMaskInStretches(call.Operands[^1]),
        _ => ElementsAtOnce(instruction) > 0 || IsOfWideIntegers(instruction),
    };

    private static bool IsOfWideVectors(Instruction instruction) =>
        (instruction.Type is VectorType && Aggregates.IsSplit(instruction.Type)) ||
        Array.Exists(instruction.Operands, static operand => operand.Type is VectorType && Aggregates.IsSplit(operand.Type));

    private static bool IsReduction(CallInst call) => call.IntrinsicName?.StartsWith(ReductionPrefix, StringComparison.Ordinal) == true;

    private static bool IsElementwise(Instruction instruction) => instruction.Type is VectorType && instruction switch
    {
        CallInst { IntrinsicName: { } name } => s_elementwise.Contains(FunctionCompiler.BaseName(name)),
        _ => instruction.Op is (>= Opcode.Add and <= Opcode.FNeg) or (>= Opcode.Trunc and <= Opcode.IntToPtr) or Opcode.AddrSpaceCast
            or Opcode.ICmp or Opcode.FCmp or Opcode.Select or Opcode.Freeze or Opcode.GetElementPtr,
    };

    /// <summary>
    /// How many elements an instruction computes at once that computes each from the same of its operands: as many as
    /// the widest of them has in 512 bits. 0 where that is all of them, or the instruction is no such.
    /// </summary>
    private int ElementsAtOnce(Instruction instruction)
    {
        if (!IsElementwise(instruction))
        {
            return 0;
        }

        if (_atOnce.TryGetValue(instruction, out int known))
        {
            return known;
        }

        // (code that is not reached may have a value that is made of itself)
        _atOnce[instruction] = 0;
        int most = MostOf(instruction.Type);
        foreach (var operand in instruction.Operands)
        {
            most = Math.Min(most, MostOf(operand.Type));
        }

        if (most == int.MaxValue)
        {
            // Of truth values alone, as many as those are computed of
            most = Aggregates.MostElements(((VectorType)instruction.Type).Element);
            foreach (var operand in instruction.Operands)
            {
                most = IsMaskInStretches(operand) ? Math.Min(most, ElementsAtOnce((Instruction)operand)) : most;
            }
        }

        return _atOnce[instruction] = most == 1 || most < ((VectorType)instruction.Type).Count ? most : 0;

        static int MostOf(IRType type) =>
            type is VectorType vector && !FunctionCompiler.IsMask(type) ? Aggregates.MostElements(vector.Element) : int.MaxValue;
    }

    private bool IsMaskInStretches([NotNullWhen(true)] Value? value) =>
        value is Instruction instruction && FunctionCompiler.IsMask(value.Type) && ElementsAtOnce(instruction) > 0;

    // ---- Values in stretches ----

    /// <summary>The vectors that a vector is, or its elements where no vector has them: each a value, if one in parts.</summary>
    private Value[] ValuesOf(Value value) => !Aggregates.IsSplit(value.Type) ? [Map(value)]
        : value.Type is VectorType { Element: var element } && Aggregates.IsWideInteger(element) ? InParts(LeavesOf(value), element)
        : LeavesOf(value);

    /// <summary>The truth values an instruction computes, in the stretches it computes them in.</summary>
    private Value[] MaskOf(Instruction instruction)
    {
        if (!_masks.TryGetValue(instruction, out var stretches))
        {
            int length = ElementsAtOnce(instruction);
            _masks[instruction] = Aggregates.StretchesOf(new ConstantUndef { Type = instruction.Type }, length);
            var code = _code[instruction] = [];
            _masks[instruction] = stretches = ComputeEach(instruction, length, code);
        }

        return stretches;
    }

    /// <summary>The length of the stretches a vector is there in.</summary>
    private int LengthOf(Value value) =>
        IsMaskInStretches(value) ? ElementsAtOnce((Instruction)value) : Aggregates.MostElements(((VectorType)value.Type).Element);

    /// <summary>A vector in stretches of a length.</summary>
    private Value[] StretchesOf(List<Instruction> code, Instruction at, Value value, int length) => value is Constant constant
        ? Aggregates.StretchesOf(constant, length)
        : Regroup(code, at, IsMaskInStretches(value) ? MaskOf((Instruction)value) : ValuesOf(value), LengthOf(value), length, (VectorType)value.Type);

    /// <summary>The leaves of a vector that is there in stretches of a length.</summary>
    private Value[] LeavesOfStretches(List<Instruction> code, Instruction at, Value[] stretches, int length, VectorType vector) =>
        Regroup(code, at, stretches, length, Aggregates.MostElements(vector.Element), vector);

    /// <summary>
    /// Makes stretches of one length of those of another. Both are powers of two: one of the longer is some whole ones
    /// of the shorter.
    /// </summary>
    private Value[] Regroup(List<Instruction> code, Instruction at, Value[] stretches, int have, int want, VectorType vector)
    {
        if (have == want)
        {
            return stretches;
        }

        var made = new Value[Aggregates.CountOfStretches(vector, want)];
        for (int i = 0; i < made.Length; i++)
        {
            if (have < want)
            {
                int each = want / have;
                made[i] = Join(code, at, stretches[(i * each)..Math.Min(stretches.Length, (int)Math.Min((i + 1L) * each, int.MaxValue))], have, vector.Element);
                continue;
            }

            int first = i * want;
            var from = stretches[first / have];
            made[i] = want == 1
                ? Element(code, at, from, Int64(first % have))
                : Shuffle(code, at, from, null, [.. Enumerable.Range(first % have, Math.Min(want, vector.Count - first))]);
        }

        return made;
    }

    /// <summary>One vector of stretches that follow each other, of which only the last may be shorter.</summary>
    private Value Join(List<Instruction> code, Instruction at, Value[] stretches, int length, IRType element)
    {
        if (length == 1)
        {
            var type = Aggregates.VectorOf(element, stretches.Length);
            Value vector = new ConstantUndef { Type = type, IsPoison = true };
            for (int i = 0; i < stretches.Length; i++)
            {
                vector = Append(code, at, new Instruction { Type = type, Op = Opcode.InsertElement, Operands = [vector, stretches[i], Int64(i)] });
            }

            return vector;
        }

        while (stretches.Length > 1)
        {
            var joined = new Value[(stretches.Length + 1) / 2];
            for (int i = 0; i < joined.Length; i++)
            {
                joined[i] = (2 * i) + 1 < stretches.Length
                    ? Shuffle(
                        code, at, stretches[2 * i], stretches[(2 * i) + 1],
                        [.. Enumerable.Range(0, CountOf(stretches[2 * i]) + CountOf(stretches[(2 * i) + 1]))])
                    : stretches[2 * i];
            }

            stretches = joined;
        }

        return stretches[0];
    }

    private static int CountOf(Value vector) => ((VectorType)vector.Type).Count;

    private Instruction Element(List<Instruction> code, Instruction at, Value vector, Value index) => Append(code, at, new Instruction
    {
        Type = ((VectorType)vector.Type).Element,
        Op = Opcode.ExtractElement,
        Operands = [vector, index],
    });

    /// <summary>
    /// Elements of one vector or of two, which may be of different lengths here (the first then the longer): the vector
    /// itself where they are all of its.
    /// </summary>
    private Value Shuffle(List<Instruction> code, Instruction at, Value first, Value? second, int[] mask)
    {
        int count = CountOf(first);
        if (Array.TrueForAll(mask, index => index < count))
        {
            second = null;
            if (mask.Length == count && mask.Index().All(static each => each.Item < 0 || each.Item == each.Index))
            {
                return first;
            }
        }

        var element = ((VectorType)first.Type).Element;
        if (second is not null && CountOf(second) is var shorter && shorter < count)
        {
            second = Shuffle(code, at, second, null, [.. Enumerable.Range(0, count).Select(index => index < shorter ? index : -1)]);
        }

        return Append(code, at, new ShuffleVectorInst
        {
            Type = Aggregates.VectorOf(element, mask.Length),
            Op = Opcode.ShuffleVector,
            Mask = mask,
            Operands = [first, second ?? new ConstantUndef { Type = first.Type, IsPoison = true }],
        });
    }

    // ---- What is computed of them ----

    /// <summary>The leaves of what an instruction computes that is taken apart (<see cref="IsTakenApart"/>).</summary>
    private Value[] ComputeApart(Instruction instruction, List<Instruction> code)
    {
        switch (instruction)
        {
            case ShuffleVectorInst shuffle:
                return AsLeaves(ComputeShuffle(shuffle, code));
            case { Op: Opcode.BitCast } when IsWide(instruction.Type) || IsWide(instruction.Operands[0].Type):
                return ComputeWideBitCast(instruction, code);
            case { Op: Opcode.BitCast }:
                return ComputeBitCast(instruction, code);
            case { Op: Opcode.ExtractElement }:
                return AsLeaves([ComputeExtraction(instruction, code)]);
            case { Op: Opcode.InsertElement }:
                return AsLeaves(ComputeInsertion(instruction, code));
            case CallInst call when IsReduction(call):
                return AsLeaves([ComputeReduction(call, FunctionCompiler.BaseName(call.IntrinsicName!)["vector.reduce.".Length..], code)]);
        }

        if (ElementsAtOnce(instruction) is > 0 and var length)
        {
            return AsLeaves(LeavesOfStretches(code, instruction, ComputeEach(instruction, length, code), length, (VectorType)instruction.Type));
        }

        return ComputeWide(instruction, MapAll(instruction.Operands), code);
    }

    /// <summary>An instruction that computes each element from the same of its operands, in stretches of a length.</summary>
    private Value[] ComputeEach(Instruction instruction, int length, List<Instruction> code)
    {
        var vector = (VectorType)instruction.Type;
        var operands = new Value[instruction.Operands.Length][];
        var made = new Value[Aggregates.CountOfStretches(vector, length)];
        for (int i = 0; i < operands.Length; i++)
        {
            // (a scalar is the same for all: what an address is counted from, what selects a vector as a whole)
            var operand = instruction.Operands[i];
            operands[i] = operand.Type is VectorType
                ? StretchesOf(code, instruction, operand, length)
                : [.. Enumerable.Repeat(Map(operand), made.Length)];
        }

        for (int i = 0; i < made.Length; i++)
        {
            var type = Aggregates.StretchOf(vector.Element, Math.Min(length, vector.Count - (i * length)), length);
            made[i] = AppendOne(code, instruction, Again(instruction, type, [.. operands.Select(stretches => stretches[i])]));
        }

        return made;
    }

    /// <summary>An instruction as another is, of another type and other operands.</summary>
    private Instruction Again(Instruction instruction, IRType type, Value[] operands) => instruction switch
    {
        ICmpInst compare => new ICmpInst { Type = type, Op = compare.Op, Predicate = compare.Predicate, Operands = operands },
        FCmpInst compare => new FCmpInst { Type = type, Op = compare.Op, Predicate = compare.Predicate, Operands = operands },
        GetElementPtrInst address => new GetElementPtrInst
        {
            Type = type,
            Op = address.Op,
            SourceElementType = address.SourceElementType,
            IsInBounds = address.IsInBounds,
            Operands = operands,
        },
        CallInst { IntrinsicName: { } name } => IntrinsicOf(FunctionCompiler.BaseName(name), type, operands),
        _ => new Instruction { Type = type, Op = instruction.Op, Operands = operands },
    };

    /// <summary>The call of an intrinsic that is there for each type of what it computes.</summary>
    private CallInst IntrinsicOf(string name, IRType type, Value[] operands) => Intrinsic($"llvm.{name}.{SuffixOf(type)}", type, operands);

    private static string SuffixOf(IRType type) => type switch
    {
        VectorType vector => $"v{vector.Count}{SuffixOf(vector.Element)}",
        IntType integer => $"i{integer.Bits}",
        FloatType real => $"f{real.Bits}",
        _ => "p0",
    };

    // ---- Elements in another order, and by themselves ----

    private Value[] ComputeShuffle(ShuffleVectorInst shuffle, List<Instruction> code)
    {
        var from = (VectorType)shuffle.Operands[0].Type;
        int length = Aggregates.MostElements(from.Element);
        Value[] first = ValuesOf(shuffle.Operands[0]), second = ValuesOf(shuffle.Operands[1]);
        var made = new Value[Aggregates.CountOfStretches((VectorType)shuffle.Type, length)];
        for (int i = 0; i < made.Length; i++)
        {
            // (one element for all of them is the same vector several times)
            int[] mask = shuffle.Mask[(i * length)..Math.Min((i + 1) * length, shuffle.Mask.Length)];
            int same = Enumerable.Range(0, i).FirstOrDefault(k => mask.AsSpan().SequenceEqual(shuffle.Mask.AsSpan(k * length, length)[..mask.Length]), -1);
            made[i] = same >= 0 && mask.Length == length
                ? made[same]
                : Gather(code, shuffle, from.Element, length, [.. mask.Select(index =>
                    index < 0 ? default : index < from.Count
                        ? (first[index / length], index % length)
                        : (second[(index - from.Count) / length], (index - from.Count) % length))]);
        }

        return made;
    }

    /// <summary>
    /// A vector of elements that are each in some vector: those of two at a time put where they are wanted, and then
    /// what that makes put together.
    /// </summary>
    private Value Gather(List<Instruction> code, Instruction at, IRType element, int length, (Value? Vector, int Index)[] elements)
    {
        if (length == 1)
        {
            return elements[0].Vector ?? new ConstantUndef { Type = element, IsPoison = true };
        }

        // (the longest first, so that a shorter one is made as long)
        Value[] sources = [.. elements.Select(static each => each.Vector).OfType<Value>().Where(static v => v is not ConstantUndef)
            .Distinct(ReferenceEqualityComparer.Instance).Cast<Value>().OrderByDescending(CountOf)];
        if (sources.Length == 0)
        {
            return new ConstantUndef { Type = Aggregates.VectorOf(element, elements.Length), IsPoison = true };
        }

        Value? made = null;
        for (int s = 0; s < sources.Length; s += 2)
        {
            var (first, second) = (sources[s], s + 1 < sources.Length ? sources[s + 1] : null);
            var pair = Shuffle(code, at, first, second, [.. elements.Select(each =>
                each.Vector is null ? -1 : each.Vector == first ? each.Index : each.Vector == second ? CountOf(first) + each.Index : -1)]);
            made = made is null
                ? pair
                : Shuffle(code, at, made, pair, [.. elements.Select((each, i) => Array.IndexOf(sources, each.Vector) switch
                {
                    < 0 => -1,
                    var source when source < s => i,
                    var source when source <= s + 1 => elements.Length + i,
                    _ => -1,
                })]);
        }

        return made!;
    }

    private Value ComputeExtraction(Instruction extract, List<Instruction> code)
    {
        var source = extract.Operands[0];
        int length = LengthOf(source);
        var stretches = StretchesOf(code, extract, source, length);
        if (extract.Operands[1] is ConstantInt constant)
        {
            return constant.Value >= (UInt128)((VectorType)source.Type).Count
                ? new ConstantUndef { Type = extract.Type, IsPoison = true }
                : ElementIn(stretches[(int)constant.ZExtValue / length], Int64((int)constant.ZExtValue % length));
        }

        // The element at the place in each stretch, and of those the one of the stretch that has it
        var index = Map(extract.Operands[1]);
        Value? element = null;
        for (int i = stretches.Length - 1; i >= 0; i--)
        {
            var other = ElementIn(stretches[i], PlaceIn(code, extract, stretches[i], index, length));
            element = element is null ? other : AppendOne(code, extract, new Instruction
            {
                Type = extract.Type,
                Op = Opcode.Select,
                Operands = [IsIn(code, extract, index, i, length), other, element],
            });
        }

        return element!;

        Value ElementIn(Value stretch, Value at) => length == 1 ? stretch : Element(code, extract, stretch, at);
    }

    private Value[] ComputeInsertion(Instruction insert, List<Instruction> code)
    {
        int length = Aggregates.MostElements(((VectorType)insert.Type).Element);
        Value[] leaves = [.. ValuesOf(insert.Operands[0])];
        Value element = Map(insert.Operands[1]), index = Map(insert.Operands[2]);
        if (index is ConstantInt constant)
        {
            if (constant.Value < (UInt128)((VectorType)insert.Type).Count)
            {
                int leaf = (int)constant.ZExtValue / length;
                leaves[leaf] = With(leaves[leaf], Int64((int)constant.ZExtValue % length));
            }

            return leaves;
        }

        for (int i = 0; i < leaves.Length; i++)
        {
            leaves[i] = AppendOne(code, insert, new Instruction
            {
                Type = leaves[i].Type,
                Op = Opcode.Select,
                Operands = [IsIn(code, insert, index, i, length), With(leaves[i], PlaceIn(code, insert, leaves[i], index, length)), leaves[i]],
            });
        }

        return leaves;

        Value With(Value leaf, Value at) => length == 1 ? element : Append(code, insert, new Instruction
        {
            Type = leaf.Type,
            Op = Opcode.InsertElement,
            Operands = [leaf, element, at],
        });
    }

    /// <summary>
    /// The place in a stretch that an index into the vector is, in whichever it is: of one that is not in this, some
    /// place that this has.
    /// </summary>
    private Value PlaceIn(List<Instruction> code, Instruction at, Value stretch, Value index, int length) => length == 1 ? index : Append(code, at, new Instruction
    {
        Type = index.Type,
        Op = Opcode.And,
        Operands = [index, new ConstantInt { Type = index.Type, Value = BitOperations.RoundUpToPowerOf2((uint)CountOf(stretch)) - 1 }],
    });

    /// <summary>Whether an index into a vector is in the stretch of a number.</summary>
    private ICmpInst IsIn(List<Instruction> code, Instruction at, Value index, int stretch, int length)
    {
        var number = length == 1 ? index : Append(code, at, new Instruction
        {
            Type = index.Type,
            Op = Opcode.LShr,
            Operands = [index, new ConstantInt { Type = index.Type, Value = (uint)BitOperations.Log2((uint)length) }],
        });
        return Append(code, at, new ICmpInst
        {
            Type = _int1,
            Op = Opcode.ICmp,
            Predicate = IntPredicate.Eq,
            Operands = [number, new ConstantInt { Type = index.Type, Value = (uint)stretch }],
        });
    }

    // ---- The same bits as another type ----

    private Value[] ComputeBitCast(Instruction cast, List<Instruction> code)
    {
        var source = cast.Operands[0];
        if (FunctionCompiler.IsMask(source.Type) && cast.Type is IntType { Bits: <= 128 } bits)
        {
            // Truth values as the bits of an integer, the first as the lowest: those of each stretch at their place
            int each = LengthOf(source);
            Value? all = null;
            foreach (var (i, stretch) in StretchesOf(code, cast, source, each).Index())
            {
                // (by itself a truth value is its bit)
                Value part = stretch.Type is VectorType { Count: var count }
                    ? Append(code, cast, new Instruction { Type = IntegerOf(count), Op = Opcode.BitCast, Operands = [stretch] })
                    : stretch;
                part = part.Type.IntegerBits == bits.Bits ? part : Append(code, cast, new Instruction { Type = bits, Op = Opcode.ZExt, Operands = [part] });
                all = all is null ? part : Append(code, cast, new Instruction
                {
                    Type = bits,
                    Op = Opcode.Or,
                    Operands =
                    [
                        all,
                        Append(code, cast, new Instruction
                        {
                            Type = bits,
                            Op = Opcode.Shl,
                            Operands = [part, new ConstantInt { Type = bits, Value = (uint)(i * each) }],
                        }),
                    ],
                });
            }

            return [all!];
        }

        // Stretches of as many bits as a leaf of the one and of the other has
        var (from, fromBits, fromMost) = Shape(source.Type);
        var (to, toBits, toMost) = Shape(cast.Type);
        long atOnce = Math.Min(fromBits * fromMost, toBits * toMost);
        if (FunctionCompiler.IsMask(source.Type) || FunctionCompiler.IsMask(cast.Type) || fromBits == 0 || toBits == 0 ||
            atOnce % fromBits != 0 || atOnce % toBits != 0 || atOnce > 512)
        {
            _module.Report(_function, $"a bitcast from {source.Type} to {cast.Type} is not supported", cast.Line);
            return Aggregates.LeavesOf(new ConstantUndef { Type = cast.Type });
        }

        int fromLength = (int)(atOnce / fromBits), toLength = (int)(atOnce / toBits);
        var stretches = source.Type is VectorType ? StretchesOf(code, cast, source, fromLength) : [Map(source)];
        var made = new Value[stretches.Length];
        for (int i = 0; i < made.Length; i++)
        {
            long size = stretches[i].Type is VectorType stretch ? stretch.Count * fromBits : fromBits;
            made[i] = Append(code, cast, new Instruction
            {
                Type = Aggregates.StretchOf(to, (int)(size / toBits), toLength),
                Op = Opcode.BitCast,
                Operands = [stretches[i]],
            });
        }

        return cast.Type is VectorType vector ? LeavesOfStretches(code, cast, made, toLength, vector) : made;

        static (IRType Element, long Bits, long Most) Shape(IRType type) => type is VectorType vector
            ? (vector.Element, FunctionCompiler.ElementBits(vector.Element), Aggregates.MostElements(vector.Element))
            : (type, FunctionCompiler.ElementBits(type), 1);
    }

    /// <summary>The type of the integers of a number of bits, of 64 at most.</summary>
    internal static IntType IntegerOf(int bits)
    {
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)(bits + 7) / 8);
        return new IntType { Bits = bits, Size = size, StoreSize = (bits + 7) / 8, Align = size };
    }

    // ---- All elements as one ----

    /// <summary>
    /// What an operation makes of all elements: of each stretch and the next, element by element, and then of the one
    /// that is left. Numbers that are rounded are summed one after the other, as the IR has it.
    /// </summary>
    private Value ComputeReduction(CallInst call, string operation, List<Instruction> code)
    {
        var source = call.Operands[^1];
        int length = LengthOf(source);
        var stretches = StretchesOf(code, call, source, length);
        if (operation is "fadd" or "fmul")
        {
            var result = Map(call.Operands[0]);
            foreach (var stretch in stretches)
            {
                result = Append(code, call, length == 1
                    ? new Instruction { Type = call.Type, Op = operation == "fadd" ? Opcode.FAdd : Opcode.FMul, Operands = [result, stretch] }
                    : Reduce(stretch, [result, stretch]));
            }

            return result;
        }

        // (the last may be shorter, and is by itself then)
        bool isLastShorter = length > 1 && CountOf(stretches[^1]) < CountOf(stretches[0]);
        var made = stretches[0];
        foreach (var stretch in stretches[1..^(isLastShorter ? 1 : 0)])
        {
            made = Both(made, stretch);
        }

        if (length > 1)
        {
            made = Append(code, call, Reduce(made, [made]));
        }

        return isLastShorter ? Both(made, Append(code, call, Reduce(stretches[^1], [stretches[^1]]))) : made;

        CallInst Reduce(Value vector, Value[] operands) =>
            Intrinsic($"{ReductionPrefix}{operation}.{SuffixOf(vector.Type)}", call.Type, operands);

        Value Both(Value first, Value second)
        {
            // (a truth that holds is the greatest without a sign, and the least with one)
            bool isMask = FunctionCompiler.IsMask(source.Type);
            var opcode = operation switch
            {
                "add" => Opcode.Add,
                "mul" => Opcode.Mul,
                "and" => Opcode.And,
                "or" => Opcode.Or,
                "xor" => Opcode.Xor,
                "umax" or "smin" when isMask => Opcode.Or,
                "umin" or "smax" when isMask => Opcode.And,
                _ => Opcode.Unsupported,
            };
            return AppendOne(code, call, opcode != Opcode.Unsupported
                ? new Instruction { Type = first.Type, Op = opcode, Operands = [first, second] }
                : IntrinsicOf(
                    operation switch { "fmax" => "maxnum", "fmin" => "minnum", "fmaximum" => "maximum", "fminimum" => "minimum", _ => operation },
                    first.Type,
                    [first, second]));
        }
    }

    // ---- Intrinsics of AArch64 ----

    /// <summary>
    /// Whether an intrinsic of LLVM's for the vectors of AArch64 is one that is made of others here. clang has other
    /// instructions for most of <c>arm_neon.h</c>; these are left of what programs were seen to use.
    /// </summary>
    private static bool IsNeon(string intrinsic) =>
        intrinsic.StartsWith("llvm.aarch64.neon.", StringComparison.Ordinal) &&
        FunctionCompiler.BaseName(intrinsic)["aarch64.neon.".Length..] is "ld2" or "ld3" or "ld4" or "vsli" or "vsri";

    private Value[] LowerNeon(CallInst call, string name, List<Instruction> code)
    {
        string operation = FunctionCompiler.BaseName(name)["aarch64.neon.".Length..];
        if (operation.StartsWith("ld", StringComparison.Ordinal))
        {
            // Structures of two to four elements, the first of each to one vector, the second to another
            return Deinterleave(code, call, LoadLeaves(code, call, call.Type, Map(call.Operands[0]), 0, 1, isVolatile: false));
        }

        // The elements of one shifted, and where that leaves nothing of them, the bits of the other
        var vector = (VectorType)call.Type;
        Value under = Map(call.Operands[0]), shifted = Map(call.Operands[1]);
        int bits = FunctionCompiler.ElementBits(vector.Element);
        ulong ones = ulong.MaxValue >> (64 - bits);
        int by = call.Operands[2] is ConstantInt constant ? (int)constant.ZExtValue : throw new CompileException($"the intrinsic '{name}' by no constant");
        if (by == bits)
        {
            return [under];
        }

        bool left = operation == "vsli";
        var kept = Append(code, call, new Instruction
        {
            Type = vector,
            Op = Opcode.And,
            Operands = [under, Splat(left ? ~(ones << by) & ones : ~(ones >> by) & ones)],
        });
        var moved = Append(code, call, new Instruction { Type = vector, Op = left ? Opcode.Shl : Opcode.LShr, Operands = [shifted, Splat((uint)by)] });
        return [Append(code, call, new Instruction { Type = vector, Op = Opcode.Or, Operands = [kept, moved] })];

        ConstantAggregate Splat(ulong value) => new()
        {
            Type = vector,
            Elements = [.. Enumerable.Repeat(new ConstantInt { Type = vector.Element, Value = value }, vector.Count)],
        };
    }

    /// <summary>
    /// Of vectors that follow each other, the first element and each that is their number after it, the second and those
    /// after that, and so on. With four, the ones at even places of those at even places are the first.
    /// </summary>
    private Value[] Deinterleave(List<Instruction> code, Instruction at, Value[] vectors)
    {
        int ways = vectors.Length, count = CountOf(vectors[0]);
        if (ways == 1 || count == 1)
        {
            return vectors;
        }

        if (ways % 2 != 0)
        {
            return [.. Enumerable.Range(0, ways).Select(way => Gather(
                code, at, ((VectorType)vectors[0].Type).Element, count,
                [.. Enumerable.Range(0, count).Select(i => (vectors[((i * ways) + way) / count], ((i * ways) + way) % count))]))];
        }

        Value[] Half(int odd) => Deinterleave(code, at, [.. vectors.Chunk(2).Select(pair =>
            Shuffle(code, at, pair[0], pair[1], [.. Enumerable.Range(0, count).Select(i => (2 * i) + odd)]))]);
        Value[] even = Half(0), odd = Half(1);
        return [.. even.Zip(odd, static (first, second) => (Value[])[first, second]).SelectMany(static both => both)];
    }
}
