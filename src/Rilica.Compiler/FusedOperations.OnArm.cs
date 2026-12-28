using Rilica.IR;

namespace Rilica.Compiler;

// What only Arm64 has one instruction for, and that .NET has a method for: products by one element of a vector, the choice
// of bits, differences that are added, elements that are cut into the upper half of a vector, and elements in another
// order. The steps stay beside it for other processors (ArmInstructions): the instruction as it was, or what the runtime's
// methods have made of it.
internal sealed partial class FusedOperations
{
    private const string Lower = "Lower", Upper = "Upper", ToAll = "DuplicateSelectedScalarToVector128";

    /// <summary>The vectors that a store alone takes: one that is put together of two halves is stored as those.</summary>
    private readonly HashSet<Value> _stored = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The method for what an instruction computes, with what it takes, or null where Arm64 does no better than
    /// <paramref name="found"/> (what the instruction was replaced by) or the instruction as it is.
    /// </summary>
    private (string Method, Value[] Operands)? OnArm(Instruction instruction, Value? found, VectorType type)
    {
        if (ProductOnArm(instruction, found as CallInst) is { } product)
        {
            return product;
        }

        switch (instruction)
        {
            case { Op: Opcode.Add, Operands: [var left, var right] }:
                return AddedOnArm(left, right, found) ?? AddedOnArm(right, left, found);

            case { Op: Opcode.Sub, Operands: [var from, var value] } when found is null && !IsOfHalf(from) && !IsOfHalf(Now(from)) && WidenedFrom(value, instruction) is { } taken &&
                2 * FunctionCompiler.ElementBits(((VectorType)taken.From.Type).Element) == FunctionCompiler.ElementBits(type.Element):
                return ($"{(taken.IsSigned ? 's' : 'u')}.SubtractWidening{(taken.Part == OfUpper ? Upper : Lower)}", [from, taken.From]);

            case { Op: Opcode.Or, Operands: [var one, var other] }:
                return ChoiceOfBits(one, other) ?? ChoiceOfBits(other, one);

            case { Op: Opcode.ZExt, Operands: [var difference] } when DifferenceOf(difference) is (var isSigned, var a, var b):
                return UpperOf(a) is { } upperA && UpperOf(b) is { } upperB
                    ? ($"{(isSigned ? 's' : 'u')}.AbsoluteDifferenceWideningUpper", [upperA, upperB])
                    : ($"{(isSigned ? 's' : 'u')}.AbsoluteDifferenceWideningLower", [a, b]);

            case { Op: Opcode.FPExt, Operands: [var half] } when UpperOf(half) is { Type: VectorType { Element: FloatType { Size: 4 } } } whole:
                return ("f.ConvertToDoubleUpper", [whole]);

            case CallInst { IntrinsicName: { } name, Operands: var operands }:
                return FunctionCompiler.BaseName(name) switch
                {
                    "bitreverse" when FunctionCompiler.ElementBits(type.Element) == 8 => ("u.ReverseElementBits", [operands[0]]),
                    "round" => ("f.RoundAwayFromZero", [operands[0]]),
                    "minnum" => ("f.MinNumber", operands),
                    "maxnum" => ("f.MaxNumber", operands),
                    _ => null,
                };

            case ShuffleVectorInst shuffle:
                return ShuffleOnArm(shuffle, type);

            default:
                return null;
        }
    }

    // ---- Products ----

    /// <summary>What is a product or has one: which it is by AArch64's names, and the factors.</summary>
    /// <param name="IsUpper">Whether the factors are vectors of 128 bits of which the upper halves are multiplied.</param>
    private readonly record struct WideProduct(string Kind, bool IsSigned, bool IsUpper, Value? Sum, Value Left, Value Right);

    /// <summary>A product by one element of a vector, or one of upper halves, that no method of the runtime is for.</summary>
    private (string Method, Value[] Operands)? ProductOnArm(Instruction instruction, CallInst? found)
    {
        if (ProductIn(instruction, found) is not { } product)
        {
            return null;
        }

        var (left, right) = (product.Left, product.Right);
        bool isWidening = product.Kind is "mull" or "mlal" or "mlsl" or "sqdmull" or "sqdmlal" or "sqdmlsl";
        bool isUpper = product.IsUpper;
        if (isWidening && !isUpper && (UpperOf(left) ?? UpperOf(right)) is not null && UpperOrAll(left) is { } upperLeft && UpperOrAll(right) is { } upperRight)
        {
            (left, right, isUpper) = (upperLeft, upperRight, true);
        }

        var element = ElementOf(right);
        if (element is null && ElementOf(left) is { } first)
        {
            (left, element) = (right, first);
        }

        string sign = product.Kind[0] == 'f' ? "f" : product.IsSigned ? "s" : "u", part = isUpper ? Upper : Lower;
        string by = element is null ? "" : "BySelectedScalar";
        string? method = product.Kind switch
        {
            "mull" => $"Multiply{by}Widening{part}",
            "mlal" => $"Multiply{by}Widening{part}AndAdd",
            "mlsl" => $"Multiply{by}Widening{part}AndSubtract",
            "sqdmull" => $"MultiplyDoublingWideningSaturate{part}{by}",
            "sqdmlal" => $"MultiplyDoublingWidening{part}{by}AndAddSaturate",
            "sqdmlsl" => $"MultiplyDoublingWidening{part}{by}AndSubtractSaturate",
            "fmls" when element is null => "FusedMultiplySubtract",
            _ when element is null => null,
            "mul" or "fmul" => "MultiplyBySelectedScalar",
            "mla" => "MultiplyAddBySelectedScalar",
            "mls" => "MultiplySubtractBySelectedScalar",
            "fmla" => "FusedMultiplyAddBySelectedScalar",
            "fmls" => "FusedMultiplySubtractBySelectedScalar",
            "fmulx" => "MultiplyExtendedBySelectedScalar",
            "sqdmulh" => "MultiplyDoublingBySelectedScalarSaturateHigh",
            "sqrdmulh" => "MultiplyRoundedDoublingBySelectedScalarSaturateHigh",
            _ => null,
        };

        // (what has a method already that is the same instruction)
        if (method is null || (element is null && isUpper == product.IsUpper && isWidening && (found is not null || instruction is CallInst)))
        {
            return null;
        }

        Value[] factors = element is (var vector, var at) ? [left, vector, CountOf(at)] : [left, right];
        return ($"{sign}.{method}", product.Sum is { } sum ? [sum, .. factors] : factors);
    }

    private WideProduct? ProductIn(Instruction instruction, CallInst? found)
    {
        if ((found ?? instruction as CallInst) is { IntrinsicName: { } intrinsic, Operands: var operands })
        {
            string name = FunctionCompiler.BaseName(intrinsic);
            switch (name)
            {
                case VectorIdioms.SignedProduct or VectorIdioms.UnsignedProduct or VectorIdioms.SignedLowerProduct when instruction.Type.Size <= 16:
                    return new("mull", name != VectorIdioms.UnsignedProduct, false, null, operands[0], operands[1]);
                case VectorIdioms.SignedUpperProduct or VectorIdioms.UnsignedUpperProduct:
                    return new("mull", name == VectorIdioms.SignedUpperProduct, true, null, operands[0], operands[1]);
                case VectorIdioms.DoubledHigh:
                    return new("sqdmulh", true, false, null, operands[0], operands[1]);
                case VectorIdioms.RoundedHigh:
                    return new("sqrdmulh", true, false, null, operands[0], operands[1]);
                case VectorIdioms.Prefix + "umla" or VectorIdioms.Prefix + "umls":
                    return new(name[^3..], false, false, operands[0], operands[1], operands[2]);
                case "fma":
                    // (a factor with the other sign is a product that is taken from the sum)
                    return operands switch
                    {
                        [Instruction { Op: Opcode.FNeg, Operands: [var a] }, var b, var sum] => new("fmls", true, false, sum, a, b),
                        [var a, Instruction { Op: Opcode.FNeg, Operands: [var b] }, var sum] => new("fmls", true, false, sum, a, b),
                        [var a, var b, var sum] => new("fmla", true, false, sum, a, b),
                        _ => null,
                    };
            }

            if (name.StartsWith(VectorIdioms.Prefix + "fused.", StringComparison.Ordinal) && name[(VectorIdioms.Prefix.Length + 6)..] is var fused &&
                !fused.EndsWith(OfAll, StringComparison.Ordinal) && fused.TrimEnd('2')[1..] is ("mull" or "mlal" or "mlsl") and var kind)
            {
                return new(kind, fused[0] == 's', fused[^1] == '2', operands.Length == 3 ? operands[0] : null, operands[^2], operands[^1]);
            }

            if (ArmInstructions.MethodIn(intrinsic) is not { } method)
            {
                return null;
            }

            if (method == "MultiplyExtended")
            {
                return new("fmulx", true, false, null, operands[0], operands[1]);
            }

            const string Doubling = "MultiplyDoublingWidening";
            bool isSaturated = method is Doubling + "Saturate" + Lower or Doubling + "Saturate" + Upper;
            return isSaturated || method is Doubling + Lower + "AndAddSaturate" or Doubling + Upper + "AndAddSaturate" or Doubling + Lower + "AndSubtractSaturate" or Doubling + Upper + "AndSubtractSaturate"
                ? new(isSaturated ? "sqdmull" : method.Contains("Add", StringComparison.Ordinal) ? "sqdmlal" : "sqdmlsl", true, method.Contains(Upper, StringComparison.Ordinal), isSaturated ? null : operands[0], operands[^3], operands[^2])
                : null;
        }

        if (found is not null)
        {
            return null;
        }

        return instruction switch
        {
            { Op: Opcode.Mul, Operands: [var a, var b] } when FunctionCompiler.ElementBits(((VectorType)instruction.Type).Element) is 16 or 32 => new("mul", false, false, null, a, b),
            { Op: Opcode.FMul, Operands: [var a, var b] } => new("fmul", true, false, null, a, b),

            // (sums of products of 64 bits, which the runtime has no method for)
            { Op: Opcode.Add, Operands: [var a, var b] } => SumOf(a, b, "mlal") ?? SumOf(b, a, "mlal"),
            { Op: Opcode.Sub, Operands: [var a, var b] } => SumOf(a, b, "mlsl"),
            _ => null,
        };

        WideProduct? SumOf(Value sum, Value value, string kind) =>
            sum is not Constant && _uses[value] == 1 && value is CallInst { IntrinsicName: not null } product && ProductIn(product, null) is { Kind: "mull" } factors
                ? factors with { Kind = kind, Sum = sum }
                : null;
    }

    /// <summary>
    /// The one element of a vector that all elements of another are, with its place, or null. A number that is an integer is in
    /// a register of the other kind, from which it goes to all elements in one instruction.
    /// </summary>
    private static (Value Vector, int At)? ElementOf(Value value)
    {
        if (value is CallInst { IntrinsicName: { } name, Operands: [var elements, ConstantInt element, ..] } && ArmInstructions.MethodIn(name) == ToAll)
        {
            // (where that was found to be an instruction before)
            return FunctionCompiler.ElementBits(((VectorType)value.Type).Element) is 16 or 32 || value.Type is VectorType { Element: FloatType } ? (elements, (int)element.ZExtValue) : null;
        }

        if (value is not ShuffleVectorInst { Operands: [{ Type: VectorType { Size: <= 16 } from }, _] pair, Mask: var mask, Type: VectorType type } ||
            FunctionCompiler.ElementBits(type.Element) is not (16 or 32 or 64) || (type.Element is IntType && FunctionCompiler.ElementBits(type.Element) == 64) || SingleOf(mask) is not { } single)
        {
            return null;
        }

        var (vector, at) = (pair[single / from.Count], single % from.Count);
        return vector switch
        {
            Constant => null,
            Instruction { Op: Opcode.InsertElement, Operands: [_, var number, ConstantInt place] } when place.ZExtValue == (uint)at => number.Type is FloatType ? (number, 0) : null,
            _ => (vector, at),
        };
    }

    /// <summary>The place of the one element that a mask has everywhere, or null.</summary>
    private static int? SingleOf(int[] mask) =>
        Array.Find(mask, static place => place >= 0) is var single && single >= 0 && Array.TrueForAll(mask, place => place < 0 || place == single) && Array.Exists(mask, place => place == single) ? single : null;

    /// <summary>The vector of 128 bits whose upper half a value is, or null.</summary>
    private static Value? UpperOf(Value half) =>
        half is ShuffleVectorInst { Operands: [{ Type: VectorType whole } from, _], Mask: var mask } && SizeOf(whole) == 16 && 2 * mask.Length == whole.Count && IsInOrder(mask, mask.Length) ? from : null;

    private static bool IsInOrder(ReadOnlySpan<int> mask, int first)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] >= 0 && mask[i] != first + i)
            {
                return false;
            }
        }

        return mask.Length > 0 && mask.ContainsAnyExcept(-1);
    }

    /// <summary>
    /// The same, or a value whose register has its one number in the upper half as well: a constant is repeated there, and a
    /// number is put into all elements of the register.
    /// </summary>
    private static Value? UpperOrAll(Value half) => UpperOf(half) ?? half switch
    {
        Constant => half,
        ShuffleVectorInst { Mask: var mask } when SingleOf(mask) is not null => half,
        CallInst { IntrinsicName: { } name } when ArmInstructions.MethodIn(name) == ToAll => half,
        _ => null,
    };

    // ---- Sums ----

    private (string Method, Value[] Operands)? AddedOnArm(Value sum, Value value, Value? found)
    {
        if (sum is Constant)
        {
            return null;
        }

        if (DifferenceOf(value) is (var isSigned, var a, var b))
        {
            return ($"{(isSigned ? 's' : 'u')}.AbsoluteDifferenceAdd", [sum, a, b]);
        }

        if (_uses[value] == 1 && value is Instruction { Op: Opcode.ZExt, Operands: [var narrow] } && DifferenceOf(narrow) is (var isOfSigned, var c, var d))
        {
            return UpperOf(c) is { } upperC && UpperOf(d) is { } upperD
                ? ($"{(isOfSigned ? 's' : 'u')}.AbsoluteDifferenceWideningUpperAndAdd", [sum, upperC, upperD])
                : ($"{(isOfSigned ? 's' : 'u')}.AbsoluteDifferenceWideningLowerAndAdd", [sum, c, d]);
        }

        return found is null && _uses[value] == 1 && ShiftOf(value) is { } shift
            ? ($"{(shift.IsSigned ? "s.ShiftRightArithmetic" : "u.ShiftRightLogical")}{(shift.IsRounded ? "Rounded" : "")}Add", [sum, shift.Value, CountOf(shift.By)])
            : null;
    }

    /// <summary>What a value is the absolute difference of, if nothing else takes it.</summary>
    private (bool IsSigned, Value Left, Value Right)? DifferenceOf(Value value) =>
        CallOf(value) is ({ Operands: [var left, var right] }, ("sabd" or "uabd") and var name) ? (name[0] == 's', left, right) : null;

    // ---- Bits ----

    /// <summary>The bits of one vector where a third has ones, and those of another where it has zeros.</summary>
    private static (string Method, Value[] Operands)? ChoiceOfBits(Value chosen, Value rest)
    {
        if (chosen is not Instruction { Op: Opcode.And, Operands: var ones } || rest is not Instruction { Op: Opcode.And, Operands: var zeros })
        {
            return null;
        }

        for (int i = 0; i < 2; i++)
        {
            for (int k = 0; k < 2; k++)
            {
                if (zeros[k] is Instruction { Op: Opcode.Xor, Operands: [var mask, var all] } && ReferenceEquals(mask, ones[i]) &&
                    FunctionCompiler.SplatConstant(all) is { } bits && bits == ulong.MaxValue >> (64 - FunctionCompiler.ElementBits(((VectorType)all.Type).Element)))
                {
                    return ("u.BitwiseSelect", [mask, ones[1 - i], zeros[1 - k]]);
                }
            }
        }

        return null;
    }

    // ---- Elements in another order ----

    private (string Method, Value[] Operands)? ShuffleOnArm(ShuffleVectorInst shuffle, VectorType type)
    {
        var from = (VectorType)shuffle.Operands[0].Type;
        int bits = FunctionCompiler.ElementBits(type.Element), count = from.Count;
        var mask = shuffle.Mask;
        if (from.Size is not (8 or 16) || type.Size is not (8 or 16) || bits < 8)
        {
            return null;
        }

        string kind = type.Element is FloatType ? "f" : "u";
        var (first, second) = (shuffle.Operands[0], shuffle.Operands[1]);
        if (SingleOf(mask) is { } single)
        {
            // (a number that was put there comes from another register)
            var vector = shuffle.Operands[single / count];
            return vector is Constant or Instruction { Op: Opcode.InsertElement } ? null : ($"{kind}.{ToAll}", [vector, CountOf(single % count)]);
        }

        if (CutOf(shuffle.Operands[0], mask) is (var of, true) && HighNarrowed(of) is { } high)
        {
            return ("u." + high.Method + Lower, high.Operands);
        }

        if (IntoUpperHalf(shuffle, type) is { } upper)
        {
            return upper;
        }

        // The elements of 16, 32 or 64 bits the other way round
        for (int group = 2; type.Element is not FloatType && group * bits <= 64; group *= 2)
        {
            if (Array.TrueForAll([.. mask.Index()], each => each.Item < 0 || each.Item == (each.Index ^ (group - 1))) && mask.Length <= count && mask.Length % group == 0)
            {
                return ($"u{group * bits}.ReverseElement{bits}", [first]);
            }
        }

        if (mask.Length == count && !Array.Exists(mask, static place => place < 0))
        {
            // One element of a vector in the place of another's
            for (int side = 0; side < 2 && count > 2; side++)
            {
                int others = mask.Index().Count(each => each.Item != (side * count) + each.Index);
                if (others == 1)
                {
                    int at = Array.FindIndex([.. mask.Index()], each => each.Item != (side * count) + each.Index);
                    var taken = shuffle.Operands[mask[at] / count];
                    return taken is Constant or Instruction { Op: Opcode.InsertElement }
                        ? null
                        : ($"{kind}.InsertSelectedScalar", [shuffle.Operands[side], CountOf(at), taken, CountOf(mask[at] % count)]);
                }
            }

            // Elements of two vectors of 64 bits, which are put together for this elsewhere
            if (SizeOf(type) == 8 && second is not Constant)
            {
                string? method =
                    IsEach(static (i, _) => 2 * i) ? "UnzipEven" :
                    IsEach(static (i, _) => (2 * i) + 1) ? "UnzipOdd" :
                    IsEach(static (i, count) => ((count + i) / 2) + ((i & 1) * count)) ? "ZipHigh" :
                    IsEach(static (i, count) => (i & ~1) + ((i & 1) * count)) ? "TransposeEven" :
                    IsEach(static (i, count) => (i | 1) + ((i & 1) * count)) ? "TransposeOdd" : null;
                return method is not null ? ($"{kind}d.{method}", [first, second])
                    : IsInOrder(mask, mask[0]) && mask[0] > 0 && mask[0] < count ? ($"{kind}d.ExtractVector64", [first, second, CountOf(mask[0])])
                    : null;
            }
        }

        return null;

        bool IsEach(Func<int, int, int> place) => Array.TrueForAll([.. mask.Index()], each => each.Item == place(each.Index, count));
    }

    /// <summary>
    /// A sum or a difference, which may be rounded, of whose elements only the upper halves are taken: what is computed of
    /// what, without the end of the name.
    /// </summary>
    private (string Method, Value[] Operands)? HighNarrowed(Value value)
    {
        if (value is not Instruction { Op: Opcode.Add or Opcode.Sub } sum || _uses[sum] != 1)
        {
            return null;
        }

        ulong half = 1UL << ((FunctionCompiler.ElementBits(((VectorType)sum.Type).Element) / 2) - 1);
        bool isRounded = sum.Op == Opcode.Add && FunctionCompiler.SplatConstant(sum.Operands[1]) == half && sum.Operands[0] is Instruction { Op: Opcode.Add or Opcode.Sub } && _uses[sum.Operands[0]] == 1;
        if (isRounded)
        {
            sum = (Instruction)sum.Operands[0];
        }

        return ($"{(sum.Op == Opcode.Add ? "Add" : "Subtract")}{(isRounded ? "Rounded" : "")}HighNarrowing", sum.Operands);
    }

    /// <summary>The vector of which a shuffle takes the lower or the upper half of each element's bits, and which.</summary>
    private (Value Of, bool IsUpper)? CutOf(Value value, ReadOnlySpan<int> mask)
    {
        if (value is not Instruction { Op: Opcode.BitCast, Operands: [{ Type: VectorType { Size: 16, Element: IntType } wide } of], Type: VectorType narrow } || narrow.Count != 2 * wide.Count ||
            mask.Length != wide.Count || mask[0] is not (0 or 1) || _uses[value] != 1)
        {
            return null;
        }

        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != (2 * i) + mask[0])
            {
                return null;
            }
        }

        return (of, mask[0] == 1);
    }

    /// <summary>What cuts elements to half of their bits into the upper half of a vector whose lower half is there.</summary>
    private (string Method, Value[] Operands)? IntoUpperHalf(ShuffleVectorInst shuffle, VectorType type)
    {
        int half = type.Count / 2;
        if (SizeOf(type) != 16 || half < 2 || _stored.Contains(shuffle) || !IsInOrder(shuffle.Mask.AsSpan(0, half), 0) || shuffle.Mask.AsSpan(0, half).Contains(-1))
        {
            return null;
        }

        var (lower, value) = (shuffle.Operands[0], shuffle.Operands[1]);
        var rest = new int[half];
        for (int i = 0; i < half; i++)
        {
            int place = shuffle.Mask[half + i], first = ((VectorType)lower.Type).Count;
            if (place >= 0 && place < first)
            {
                return null;
            }

            rest[i] = place < 0 ? place : place - first;
        }

        if (value is ShuffleVectorInst { Operands: [var part, _], Mask: var places } && ShuffleCombining.SizeOf(part.Type) == 8 && places.Length == type.Count && IsInOrder(places.AsSpan(0, half), 0) && _uses[value] == 1)
        {
            // (a half that is made a whole one only for this shuffle)
            value = part;
        }

        int size = ShuffleCombining.SizeOf(value.Type);
        if (size == 16)
        {
            // (the two shuffles are one already)
            return CutOf(value, rest) is (var of, var isUpper) ? Cut(of, isUpper) : null;
        }

        if (!IsInOrder(rest, 0) || size != 8 || _uses[value] != 1)
        {
            return null;
        }

        if (Now(value) is CallInst { IntrinsicName: { } intrinsic, Operands: var operands })
        {
            string name = FunctionCompiler.BaseName(intrinsic);
            string rounded = name.Contains("rshr", StringComparison.Ordinal) ? "Rounded" : "";
            string? method = name switch
            {
                VectorIdioms.SignedNarrow => "s.ExtractNarrowingSaturate",
                VectorIdioms.UnsignedNarrow => "u.ExtractNarrowingSaturate",
                VectorIdioms.UnsignedOfSigned => "u.ExtractNarrowingSaturateUnsigned",
                Neon + "shrn" or Neon + "rshrn" => $"u.ShiftRightLogical{rounded}Narrowing",
                Neon + "sqshrn" or Neon + "sqrshrn" => $"s.ShiftRightArithmetic{rounded}NarrowingSaturate",
                Neon + "uqshrn" or Neon + "uqrshrn" => $"u.ShiftRightLogical{rounded}NarrowingSaturate",
                Neon + "sqshrun" or Neon + "sqrshrun" => $"u.ShiftRightArithmetic{rounded}NarrowingSaturateUnsigned",
                _ => null,
            };
            if (method is not null)
            {
                return operands.Length == (name.Contains("shr", StringComparison.Ordinal) ? 2 : 1) ? (method + Upper, [lower, .. operands]) : null;
            }

            // (one that has no method of the runtime)
            return ArmInstructions.MethodIn(intrinsic) is { } arm && arm.EndsWith(Lower, StringComparison.Ordinal) && (arm.Contains("Narrowing", StringComparison.Ordinal) || arm.StartsWith("ConvertToSingle", StringComparison.Ordinal))
                ? ($"{(arm.Contains("Unsigned", StringComparison.Ordinal) ? "u" : name[ArmInstructions.Prefix.Length..name.IndexOf('.', ArmInstructions.Prefix.Length)])}.{arm[..^Lower.Length]}{Upper}", [lower, .. operands[..^1]])
                : null;
        }

        return value switch
        {
            Instruction { Op: Opcode.Trunc, Operands: [{ Type.Size: 16 } wide] } => Cut(wide, false),
            Instruction { Op: Opcode.FPTrunc, Operands: [{ Type: VectorType { Element: FloatType { Size: 8 } } } wide] } => ("f.ConvertToSingleUpper", [lower, wide]),
            ShuffleVectorInst narrow when CutOf(narrow.Operands[0], narrow.Mask) is (var of, var isUpper) => Cut(of, isUpper),
            _ => null,
        };

        (string, Value[]) Cut(Value of, bool isUpper)
        {
            int bits = FunctionCompiler.ElementBits(((VectorType)of.Type).Element);
            if (isUpper)
            {
                return HighNarrowed(of) is { } high ? ("u." + high.Method + Upper, [lower, .. high.Operands]) : ("u.ShiftRightLogicalNarrowingUpper", [lower, of, CountOf(bits / 2)]);
            }

            return _uses[of] == 1 && ShiftOf(of) is { } shift && shift.By <= bits / 2
                ? ($"u.ShiftRightLogical{(shift.IsRounded ? "Rounded" : "")}NarrowingUpper", [lower, shift.Value, CountOf(shift.By)])
                : ("u.ExtractNarrowingUpper", [lower, of]);
        }
    }

    /// <summary>An instruction once more, as one of the steps for other processors.</summary>
    private Instruction Copy(List<Instruction> code, Instruction instruction)
    {
        var operands = Array.ConvertAll(instruction.Operands, Now);
        return Append(code, instruction switch
        {
            ShuffleVectorInst shuffle => new ShuffleVectorInst { Type = shuffle.Type, Op = shuffle.Op, Mask = shuffle.Mask, Operands = operands },
            CallInst call => new CallInst { Type = call.Type, Op = call.Op, FunctionType = call.FunctionType, Callee = call.Callee, ArgumentAttributes = call.ArgumentAttributes, Operands = operands },
            _ => new Instruction { Type = instruction.Type, Op = instruction.Op, Operands = operands },
        });
    }
}
