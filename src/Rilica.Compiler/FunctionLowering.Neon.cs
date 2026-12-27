using Rilica.IR;

namespace Rilica.Compiler;

/// <remarks>
/// <para>The intrinsics of LLVM's for the vectors of AArch64 (<c>llvm.aarch64.neon.*</c>). clang makes plain instructions
/// of most of <c>arm_neon.h</c>; what it leaves as an intrinsic is what no instruction of the IR is by itself: sums that
/// stay in their range, halves of sums, shifts by a count that may be negative, results of half the bits, structures of
/// vectors in memory, tables.</para>
/// <para>Each is made of plain instructions here, as Arm's manual describes it for an element, for a vector and for a
/// number by itself alike. One is left as an intrinsic for the compiler, because the runtime has it: the bytes of one
/// vector by the numbers in another (<see cref="OneTable"/>).</para>
/// </remarks>
internal sealed partial class FunctionLowering
{
    // (some of those for a number by itself are under the other name)
    private const string NeonPrefix = "llvm.aarch64.neon.", ScalarPrefix = "llvm.aarch64.sisd.";

    /// <summary>The bytes of a vector that another has the places of, and zero for a place that there is not.</summary>
    internal const string OneTable = "aarch64.neon.tbl1";

    private static readonly HashSet<string> s_neon =
    [
        // Element by element
        "smax", "smin", "umax", "umin", "fmax", "fmin", "fmaxnm", "fminnm", "abs", "sabd", "uabd", "fabd", "cls",
        "sqadd", "uqadd", "sqsub", "uqsub", "suqadd", "usqadd", "sqabs", "sqneg",
        "shadd", "uhadd", "srhadd", "urhadd", "shsub", "uhsub",
        "sshl", "ushl", "srshl", "urshl", "sqshl", "uqshl", "sqrshl", "uqrshl", "sqshlu", "vsli", "vsri",
        "smull", "umull", "sqdmull", "sqdmulls.scalar", "pmul", "pmull",
        "sqdmulh", "sqdmulh.lane", "sqdmulh.laneq", "sqrdmulh", "sqrdmulh.lane", "sqrdmulh.laneq", "sqrdmlah", "sqrdmlsh",
        "sqxtn", "uqxtn", "sqxtun", "scalar.sqxtn", "scalar.uqxtn", "scalar.sqxtun",
        "rshrn", "sqshrn", "uqshrn", "sqshrun", "sqrshrn", "uqrshrn", "sqrshrun", "raddhn", "rsubhn", "addhn", "subhn",
        "fcvtzs", "fcvtzu", "fcvtns", "fcvtnu", "fcvtas", "fcvtau", "fcvtms", "fcvtmu", "fcvtps", "fcvtpu",
        "facge", "facgt", "fmulx", "frecps", "frsqrts", "frecpe", "frsqrte", "frecpx", "urecpe", "ursqrte",
        "fcvtxn", "vcvtfxs2fp", "vcvtfxu2fp", "vcvtfp2fxs", "vcvtfp2fxu",

        // Of pairs, and of all elements
        "addp", "faddp", "smaxp", "sminp", "umaxp", "uminp", "fmaxp", "fminp", "fmaxnmp", "fminnmp", "saddlp", "uaddlp",
        "saddv", "uaddv", "saddlv", "uaddlv", "smaxv", "sminv", "umaxv", "uminv",
        "faddv", "fmaxv", "fminv", "fmaxnmv", "fminnmv",

        // Of four products of bytes, and of eight
        "sdot", "udot", "usdot", "smmla", "ummla", "usmmla",

        "tbl1", "tbl2", "tbl3", "tbl4", "tbx1", "tbx2", "tbx3", "tbx4",

        // Memory
        "ld2", "ld3", "ld4", "ld2r", "ld3r", "ld4r", "ld2lane", "ld3lane", "ld4lane", "ld1x2", "ld1x3", "ld1x4",
        "st2", "st3", "st4", "st2lane", "st3lane", "st4lane", "st1x2", "st1x3", "st1x4",
    ];

    /// <summary>Whether an intrinsic of LLVM's for the vectors of AArch64 is one that is made of others here.</summary>
    private static bool IsNeon(string intrinsic) =>
        (intrinsic.StartsWith(NeonPrefix, StringComparison.Ordinal) || intrinsic.StartsWith(ScalarPrefix, StringComparison.Ordinal)) &&
        s_neon.Contains(FunctionCompiler.BaseName(intrinsic)["aarch64.neon.".Length..]);

    /// <summary>The leaves of what such an intrinsic computes, and nothing for one that stores.</summary>
    private Value[] LowerNeon(CallInst call, string name, List<Instruction> code) => ComputeNeon(call, name, MapAll(call.Operands), code);

    private Value[] ComputeNeon(CallInst call, string name, Value[] operands, List<Instruction> code)
    {
        string operation = FunctionCompiler.BaseName(name)["aarch64.neon.".Length..];
        var on = new Computation(this, call, code);
        if (operation.StartsWith("ld", StringComparison.Ordinal))
        {
            return LoadStructures(on, operation, call.Type, operands);
        }

        if (operation.StartsWith("st", StringComparison.Ordinal))
        {
            StoreStructures(on, operation, operands);
            return [];
        }

        if (operation.StartsWith("tb", StringComparison.Ordinal))
        {
            return [LookUp(on, operation, operands)];
        }

        var a = operands[0];
        var b = operands.Length > 1 ? operands[1] : a;
        bool isSigned = operation[0] == 's';
        int bits = BitsOf(a.Type);
        if (OfOneInstruction() is { } whole)
        {
            return [whole];
        }

        var steps = operation switch
        {
            "smax" or "smin" or "umax" or "umin" => on.Call(operation, a, b),
            "abs" => on.Call("abs", a, new ConstantInt { Type = _int1, Value = 0 }),
            "sabd" => on.Do(Opcode.Sub, on.Call("smax", a, b), on.Call("smin", a, b)),
            "uabd" => on.Do(Opcode.Sub, on.Call("umax", a, b), on.Call("umin", a, b)),
            "fabd" => on.Call("fabs", on.Do(Opcode.FSub, a, b)),
            "cls" => CountSigns(),

            // (the numbered ones take a number before what is none, the others give what is none)
            "fmax" or "fmin" or "fmaxnm" or "fminnm" => on.Call(NameOfFloat(operation), a, b),

            "sqadd" or "uqadd" => on.Call(isSigned ? "sadd.sat" : "uadd.sat", a, b),
            "sqsub" or "uqsub" => on.Call(isSigned ? "ssub.sat" : "usub.sat", a, b),
            "sqneg" => on.Call("ssub.sat", on.Number(a.Type, 0), a),
            "sqabs" => on.Call("smax", a, on.Call("ssub.sat", on.Number(a.Type, 0), a)),
            "suqadd" => AddUnsigned(),
            "usqadd" => on.If(
                IntPredicate.Slt, b, on.Number(b.Type, 0), on.Call("usub.sat", a, on.Do(Opcode.Sub, on.Number(b.Type, 0), b)), on.Call("uadd.sat", a, b)),

            // Half of a sum: what both have, and half of what one has (which of two bits is the carry's)
            "uhadd" when bits <= 16 => on.Call(VectorIdioms.Average, a, b),
            "urhadd" when bits <= 16 => on.Call(VectorIdioms.RoundedAverage, a, b),
            "shadd" or "uhadd" => on.Do(Opcode.Add, on.Do(Opcode.And, a, b), Half(on.Do(Opcode.Xor, a, b))),
            "srhadd" or "urhadd" => on.Do(Opcode.Sub, on.Do(Opcode.Or, a, b), Half(on.Do(Opcode.Xor, a, b))),
            "shsub" or "uhsub" => on.Do(
                Opcode.Sub,
                on.Do(Opcode.Sub, Half(a), Half(b)),
                on.Do(Opcode.And, on.Do(Opcode.And, on.Do(Opcode.Xor, a, on.Number(a.Type, UInt128.MaxValue)), b), on.Number(a.Type, 1))),

            "sshl" or "ushl" or "srshl" or "urshl" or "sqshl" or "uqshl" or "sqrshl" or "uqrshl" => ShiftBySigned(on, operation, a, b),
            "sqshlu" => ShiftBySigned(on, "uqshl", on.Call("smax", a, on.Number(a.Type, 0)), b),
            "vsli" or "vsri" => ShiftAndInsert(),

            "smull" or "umull" => on.Do(Opcode.Mul, Widen(a, isSigned), Widen(b, isSigned)),
            "sqdmull" or "sqdmulls.scalar" => DoubleProduct(),
            "sqdmulh" or "sqrdmulh" => HighHalfOfProduct(b),
            "sqdmulh.lane" or "sqdmulh.laneq" or "sqrdmulh.lane" or "sqrdmulh.laneq" => HighHalfOfProduct(
                Shuffle(code, call, b, null, [.. Enumerable.Repeat(ConstantOf(name, operands[2]), CountOf(a))])),
            "sqrdmlah" or "sqrdmlsh" => HighHalfAndSum(),
            "smmla" or "ummla" or "usmmla" => ProductOfMatrices(),
            "pmul" => on.OnArm("u.PolynomialMultiply", ProductOfBits(a, b), a, b),
            "pmull" => ProductOfHalves("u.PolynomialMultiplyWidening{0}", ProductOfBits(Widen(a, isSigned: false), Widen(b, isSigned: false))),

            "sqxtn" or "uqxtn" or "sqxtun" => Narrow(on, a, call.Type, isSigned, operation.EndsWith("un", StringComparison.Ordinal)),
            "scalar.sqxtn" or "scalar.uqxtn" or "scalar.sqxtun" => Narrow(on, a, call.Type, operation[7] == 's', operation.EndsWith("un", StringComparison.Ordinal)),
            "rshrn" => on.Cast(Opcode.Trunc, ShiftRight(on, a, ConstantOf(name, b), isSigned: false, rounds: true), call.Type),
            "sqshrn" or "uqshrn" or "sqshrun" or "sqrshrn" or "uqrshrn" or "sqrshrun" => Narrow(
                on,
                ShiftRight(on, a, ConstantOf(name, b), isSigned, rounds: operation[2] == 'r'),
                call.Type,
                isSigned,
                operation.EndsWith("un", StringComparison.Ordinal)),
            "addhn" or "raddhn" or "subhn" or "rsubhn" => HighHalfOfSum(),

            "fcvtzs" or "fcvtzu" or "fcvtns" or "fcvtnu" or "fcvtas" or "fcvtau" or "fcvtms" or "fcvtmu" or "fcvtps" or "fcvtpu" => ToIntegers(),

            "facge" or "facgt" => on.Cast(
                Opcode.SExt, on.Compare(operation == "facge" ? FloatPredicate.Oge : FloatPredicate.Ogt, on.Call("fabs", a), on.Call("fabs", b)), call.Type),
            "fmulx" => ProductOrTwo(on, a, b),
            "frecps" or "frsqrts" => StepOf(on, a, b, isRoot: operation == "frsqrts"),
            "frecpe" or "frsqrte" => EstimateOf(on, a, isRoot: operation == "frsqrte"),
            "urecpe" or "ursqrte" => EstimateOfDigits(on, a, isRoot: operation == "ursqrte"),
            "frecpx" => PowerFor(on, a),
            "fcvtxn" => RoundedToOdd(on, a, call.Type),
            "vcvtfxs2fp" or "vcvtfxu2fp" or "vcvtfp2fxs" or "vcvtfp2fxu" => WithFixedPoint(
                on, a, call.Type, ConstantOf(name, b), isSigned: operation.Contains("fxs", StringComparison.Ordinal)),

            "addp" or "faddp" => OfPairs(on, operation, a, b),
            "smaxp" or "sminp" or "umaxp" or "uminp" or "fmaxp" or "fminp" or "fmaxnmp" or "fminnmp" => OfPairs(on, operation, a, b),
            "saddlp" or "uaddlp" => SumOfHalves(),
            "saddv" or "uaddv" => AsWideAsResult(on.OnArm(AcrossOf("Add"), on.Reduce("add", a), AcrossOperands())),
            "smaxv" or "sminv" or "umaxv" or "uminv" => AsWideAsResult(
                on.OnArm(AcrossOf(operation[2] == 'a' ? "Max" : "Min"), on.Reduce(operation[..^1], a), AcrossOperands())),
            "saddlv" or "uaddlv" => AsWideAsResult(on.OnArm(
                Kind() + (CountOf(a) == 2 ? ".AddPairwiseWideningScalar" : ".AddAcrossWidening"), on.Reduce("add", Widen(a, isSigned)), a)),
            "faddv" or "fmaxv" or "fminv" or "fmaxnmv" or "fminnmv" => OfAll(on, operation, a),

            _ => throw new CompileException($"the intrinsic '{name}' is not supported"),
        };
        return [OnArm(steps)];

        // (a method for vectors of 64 bits where the upper half of a register would change the result)
        string Kind() => (a.Type is FloatType or VectorType { Element: FloatType } ? "f" : isSigned ? "s" : "u") + (a.Type is VectorType { Size: 8 } ? "d" : "");

        // Of two elements there is no instruction for all, but one for pairs
        string AcrossOf(string name) => Kind() + "." + name + (CountOf(a) == 2 ? bits == 64 ? "PairwiseScalar" : "Pairwise" : "Across");

        Value[] AcrossOperands() => CountOf(a) == 2 && bits == 32 ? [a, a] : [a];

        // What the runtime has a method for that is the one instruction on Arm64, and these steps elsewhere
        Value? OfOneInstruction() => a.Type is VectorType { Size: <= 16 } && operation switch
        {
            "uhadd" or "urhadd" => bits == 32,
            "shadd" or "srhadd" or "shsub" or "uhsub" or "sabd" or "uabd" or "saddlp" or "uaddlp" => true,
            "addp" => a.Type.Size == 16 && bits <= 32,
            "sdot" or "udot" or "usdot" or "sqrdmlah" or "sqrdmlsh" => true,
            _ => false,
        }
            ? Append(code, call, IntrinsicOf(FusedOperations.Neon + operation, call.Type, operands))
            : null;

        // What .NET has a method for that is the one instruction, and the steps for other processors
        Value OnArm(Value steps)
        {
            if (Array.Exists([.. operands, steps], static value => value.Type is VectorType { Size: > 16 }))
            {
                return steps;
            }

            if (WithDoubled() is (var doubled, var factors))
            {
                return on.OnArm("s." + doubled, steps, [a, .. factors]);
            }

            // The count of a shift, or the place of an element, that is known: a number in the instruction
            bool isShift = operation is "vsli" or "vsri" || operation.Contains("shl", StringComparison.Ordinal) || operation.Contains("shr", StringComparison.Ordinal);
            bool hasPlace = operation.Contains(".lane", StringComparison.Ordinal);
            int? by = !(isShift || hasPlace) || operands.Length < 2 ? null : operands[^1] is ConstantInt count ? (sbyte)count.ZExtValue : FunctionCompiler.SplatConstant(operands[^1]) is { } all ? (sbyte)all : null;
            string kind = operation is "faddv" or "fmaxv" or "fminv" or "fmaxnmv" or "fminnmv" ? Kind() : operation is "cls" or "scalar.sqxtn" or "scalar.sqxtun" ? "s" : operation == "scalar.uqxtn" ? "u" : Kind()[..1];
            string? method = operation switch
            {
                "sqabs" => "AbsSaturate",
                "sqneg" => "NegateSaturate",
                "cls" => "LeadingSignCount",

                // (these take numbers with a sign and without one, and are AdvSimd's by the same name where both are alike)
                "suqadd" or "usqadd" => "Arm64.AddSaturate",

                "vsli" when by < bits => "ShiftLeftAndInsert",
                "vsri" when by < bits => "ShiftRightAndInsert",
                "sqshlu" when by >= 0 => "ShiftLeftLogicalSaturateUnsigned",
                "sqshl" or "uqshl" or "sqrshl" or "uqrshl" when by > 0 && by < bits => "ShiftLeftLogicalSaturate",
                "sshl" or "ushl" or "srshl" or "urshl" or "sqshl" or "uqshl" or "sqrshl" or "uqrshl" when by is null =>
                    "Shift" + (isSigned ? "Arithmetic" : "Logical") + (operation.Contains("rshl", StringComparison.Ordinal) ? "Rounded" : "") + (operation[1] == 'q' ? "Saturate" : ""),

                "sqdmulh" or "sqrdmulh" when bits == 32 => Doubling("SaturateHigh"),
                "sqdmulh.lane" or "sqdmulh.laneq" or "sqrdmulh.lane" or "sqrdmulh.laneq" => Doubling("BySelectedScalarSaturateHigh"),

                // (those of fewer bits are what x64 has instructions for as well, and are found later: FusedOperations)
                "sqxtn" or "uqxtn" when bits == 64 => "ExtractNarrowingSaturateLower",
                "sqxtun" when bits == 64 => "ExtractNarrowingSaturateUnsignedLower",
                "scalar.sqxtn" or "scalar.uqxtn" => "ExtractNarrowingSaturateScalar",
                "scalar.sqxtun" => "ExtractNarrowingSaturateUnsignedScalar",
                "sqshrn" or "uqshrn" or "sqshrun" or "sqrshrn" or "uqrshrn" or "sqrshrun" when bits == 64 =>
                    $"ShiftRight{(isSigned ? "Arithmetic" : "Logical")}{(operation[2] == 'r' ? "Rounded" : "")}NarrowingSaturate{(operation[^2] == 'u' ? "Unsigned" : "")}{(a.Type is VectorType ? "Lower" : "Scalar")}",

                "facge" => "AbsoluteCompareGreaterThanOrEqual",
                "facgt" => "AbsoluteCompareGreaterThan",
                "fmulx" => "MultiplyExtended",
                "frecps" => "ReciprocalStep",
                "frsqrts" => "ReciprocalSquareRootStep",
                "fmaxv" or "fminv" or "fmaxnmv" or "fminnmv" when CountOf(a) == 4 => NameOfAll() + "Across",
                "faddv" or "fmaxv" or "fminv" or "fmaxnmv" or "fminnmv" when CountOf(a) == 2 => NameOfAll() + "PairwiseScalar",
                "frecpe" or "urecpe" => "ReciprocalEstimate",
                "frsqrte" or "ursqrte" => "ReciprocalSquareRootEstimate",
                "frecpx" => "ReciprocalExponentScalar",
                "fcvtxn" => "ConvertToSingleRoundToOddLower",
                "fmaxnm" => "MaxNumber",
                "fminnm" => "MinNumber",
                "fcvtns" or "fcvtnu" or "fcvtas" or "fcvtau" or "fcvtms" or "fcvtmu" or "fcvtps" or "fcvtpu" when bits == BitsOf(call.Type) =>
                    $"ConvertTo{(operation[^1] == 'u' ? "UInt" : "Int")}{bits}Round" + operation[4] switch
                    {
                        'n' => "ToEven",
                        'a' => "AwayFromZero",
                        'm' => "ToNegativeInfinity",
                        _ => "ToPositiveInfinity",
                    },
                _ => null,
            };
            if (method is null)
            {
                return steps;
            }

            return by is { } known
                ? on.OnArm($"{kind}.{method}", steps, [.. operands[..^1], new ConstantInt { Type = IntegerOf(8), Value = (byte)known }])
                : on.OnArm($"{kind}.{method}", steps, operands);

            string NameOfAll() => operation switch { "faddv" => "Add", "fmaxv" => "Max", "fminv" => "Min", "fmaxnmv" => "MaxNumber", _ => "MinNumber" };

            string Doubling(string what) => (operation[2] == 'r' ? "MultiplyRoundedDoubling" : "MultiplyDoubling") + what;
        }

        Value Half(Value of) => on.Do(isSigned ? Opcode.AShr : Opcode.LShr, of, on.Number(of.Type, 1));

        Value Widen(Value of, bool isSigned) => on.Cast(isSigned ? Opcode.SExt : Opcode.ZExt, of, WithBits(of.Type, 2 * BitsOf(of.Type)));

        Value AsWideAsResult(Value value) =>
            value.Type.IntegerBits == call.Type.IntegerBits ? value : on.Cast(isSigned ? Opcode.SExt : Opcode.ZExt, value, call.Type);

        // How many bits below the highest are as it is: the zeros above the others, once those are made zeros
        Value CountSigns()
        {
            var signs = on.Do(Opcode.Xor, a, on.Do(Opcode.AShr, a, on.Number(a.Type, (uint)bits - 1)));
            return on.Do(Opcode.Sub, on.Call("ctlz", signs, new ConstantInt { Type = _int1, Value = 0 }), on.Number(a.Type, 1));
        }

        // A signed number and one without a sign: counted from the least there is, both are without one
        Value AddUnsigned()
        {
            var least = on.Number(a.Type, UInt128.One << (bits - 1));
            return on.Do(Opcode.Xor, on.Call("uadd.sat", on.Do(Opcode.Xor, a, least), b), least);
        }

        // The elements of the second shifted, and where that leaves nothing of them, the bits of the first
        Value ShiftAndInsert()
        {
            int by = ConstantOf(name, operands[2]);
            if (by == bits)
            {
                return a;
            }

            bool left = operation == "vsli";
            var ones = UInt128.MaxValue >> (128 - bits);
            var kept = on.Do(Opcode.And, a, on.Number(a.Type, ~(left ? ones << by : ones >> by)));
            return on.Do(Opcode.Or, kept, on.Do(left ? Opcode.Shl : Opcode.LShr, b, on.Number(b.Type, (uint)by)));
        }

        // (twice the product of the least number with itself is one more than there is)
        Value DoubleProduct()
        {
            var product = on.Do(Opcode.Mul, Widen(a, isSigned: true), Widen(b, isSigned: true));
            var twice = on.Call("sadd.sat", product, product);
            return a.Type is VectorType ? ProductOfHalves("s.MultiplyDoublingWideningSaturate{0}", twice) : on.OnArm("s.MultiplyDoublingWideningSaturateScalar", twice, a, b);
        }

        // An instruction that multiplies the lower halves of two vectors, or the upper ones: what a program does with those is by
        // vectors of 64 bits that it takes of them
        Value ProductOfHalves(string method, Value steps) => UpperOf(a) is { } first && UpperOf(b) is { } second
            ? on.OnArm(string.Format(null, method, "Upper"), steps, first, second)
            : on.OnArm(string.Format(null, method, "Lower"), steps, a, b);

        // Products that are doubled for a sum in which they stay in their range as well
        (string Method, Value[] Factors)? WithDoubled() =>
            operation is "sqadd" or "sqsub" && b is CallInst { IntrinsicName: { } name, Operands: [.. var factors, _] } && ArmInstructions.MethodIn(name) is { } product &&
            product.StartsWith("MultiplyDoublingWideningSaturate", StringComparison.Ordinal)
                ? ("MultiplyDoublingWidening" + product["MultiplyDoublingWideningSaturate".Length..].Replace("Scalar", "", StringComparison.Ordinal) + (operation == "sqadd" ? "AndAddSaturate" : "AndSubtractSaturate") +
                    (product.EndsWith("Scalar", StringComparison.Ordinal) ? "Scalar" : ""), factors)
                : null;

        Value HighHalfOfProduct(Value by)
        {
            if (a.Type is VectorType { Size: <= 16 } && bits == 16)
            {
                return on.Call(operation[2] == 'r' ? VectorIdioms.RoundedHigh : VectorIdioms.DoubledHigh, a, by);
            }

            var product = on.Do(Opcode.Mul, Widen(a, isSigned: true), Widen(by, isSigned: true));
            if (operation[2] == 'r')
            {
                product = on.Do(Opcode.Add, product, on.Number(product.Type, UInt128.One << (bits - 2)));
            }

            var high = on.Do(Opcode.AShr, product, on.Number(product.Type, (uint)bits - 1));
            return on.Cast(Opcode.Trunc, on.Call("smin", high, on.Number(high.Type, (UInt128.One << (bits - 1)) - 1)), a.Type);
        }

        // The same added to a number, or taken from it, before the lower half is cut off and the sum brought into its range
        // (all of it is half as much here, so that the least number by itself is not too much)
        Value HighHalfAndSum()
        {
            var sum = on.Do(Opcode.Shl, Widen(a, isSigned: true), on.Number(WithBits(a.Type, 2 * bits), (uint)bits - 1));
            var product = on.Do(Opcode.Mul, Widen(b, isSigned: true), Widen(operands[2], isSigned: true));
            sum = on.Do(operation == "sqrdmlah" ? Opcode.Add : Opcode.Sub, sum, product);
            return Narrow(on, ShiftRight(on, sum, bits - 1, isSigned: true, rounds: true), a.Type, isSigned: true, toUnsigned: false);
        }

        // Two rows of eight bytes by two columns: a row beside itself by both columns is half of each of two sums, and the
        // sums of pairs are those of all
        Value ProductOfMatrices()
        {
            string products = FusedOperations.Neon + operation[..^4] + "dot";
            return on.Do(Opcode.Add, a, Append(code, call, IntrinsicOf(FusedOperations.Neon + "addp", a.Type, [OfRow(0), OfRow(1)])));

            Value OfRow(int row)
            {
                var twice = Shuffle(code, call, b, null, [.. Enumerable.Range(0, 16).Select(i => (row * 8) + (i % 8))]);
                return Append(code, call, IntrinsicOf(products, a.Type, [on.Number(a.Type, 0), twice, operands[2]]));
            }
        }

        // Polynomials whose coefficients are bits: the first by each power that the second has
        Value ProductOfBits(Value first, Value second)
        {
            Value? product = null;
            for (int power = 0; power < bits; power++)
            {
                // (all ones for a bit that is set)
                var has = on.Do(Opcode.And, on.Do(Opcode.LShr, second, on.Number(second.Type, (uint)power)), on.Number(second.Type, 1));
                var part = on.Do(
                    Opcode.And, on.Do(Opcode.Shl, first, on.Number(first.Type, (uint)power)), on.Do(Opcode.Sub, on.Number(second.Type, 0), has));
                product = product is null ? part : on.Do(Opcode.Xor, product, part);
            }

            return product!;
        }

        Value HighHalfOfSum()
        {
            var sum = on.Do(operation.EndsWith("addhn", StringComparison.Ordinal) ? Opcode.Add : Opcode.Sub, a, b);
            if (operation[0] == 'r')
            {
                sum = on.Do(Opcode.Add, sum, on.Number(sum.Type, UInt128.One << ((bits / 2) - 1)));
            }

            return on.Cast(Opcode.Trunc, on.Do(Opcode.LShr, sum, on.Number(sum.Type, (uint)bits / 2)), call.Type);
        }

        // The nearest integer in the direction that the name has, or the furthest there is
        Value ToIntegers()
        {
            var whole = operation[4] switch
            {
                'n' => on.Call("roundeven", a),
                'a' => on.Call("round", a),
                'm' => on.Call("floor", a),
                'p' => on.Call("ceil", a),
                _ => a,
            };
            return Append(code, call, IntrinsicOf(operation[^1] == 's' ? "fptosi.sat" : "fptoui.sat", call.Type, [whole]));
        }

        // The two elements that are the halves of one of twice the bits, the first the lower
        Value SumOfHalves()
        {
            var both = on.Cast(Opcode.BitCast, a, call.Type);
            var half = on.Number(both.Type, (uint)bits);
            return isSigned
                ? on.Do(Opcode.Add, on.Do(Opcode.AShr, both, half), on.Do(Opcode.AShr, on.Do(Opcode.Shl, both, half), half))
                : on.Do(Opcode.Add, on.Do(Opcode.LShr, both, half), on.Do(Opcode.And, both, on.Number(both.Type, (UInt128.One << bits) - 1)));
        }
    }

    // ---- Shifts ----

    /// <summary>
    /// Elements shifted to the left by the count that the lowest byte of another vector's is, and to the right where that
    /// is negative.
    /// </summary>
    private Value ShiftBySigned(Computation on, string operation, Value value, Value by)
    {
        bool isSigned = operation[0] == 's', saturates = operation[1] == 'q', rounds = operation.Contains("rshl", StringComparison.Ordinal);
        int bits = BitsOf(value.Type);
        if ((by is ConstantInt number ? number.ZExtValue : FunctionCompiler.SplatConstant(by)) is { } known)
        {
            int count = (sbyte)known;
            if (count == 0)
            {
                return value;
            }

            if (count < 0 && (-count <= bits || (isSigned && !rounds)))
            {
                return ShiftRight(on, value, Math.Min(-count, bits), isSigned, rounds);
            }

            if (count < 0 || (count >= bits && !saturates))
            {
                // (nothing is left: a constant count of more than all the bits is no count to the shifts below)
                return on.Number(value.Type, 0);
            }

            if (count > 0 && count < bits)
            {
                var to = on.Number(value.Type, (uint)count);
                var made = on.Do(Opcode.Shl, value, to);
                return saturates ? Saturated(made, on.Do(isSigned ? Opcode.AShr : Opcode.LShr, made, to), value) : made;
            }
        }

        // A count for all elements is computed once, and shifts them all by one instruction, which has no count of all
        // the bits: two shifts then make that. Where each element has its own, a shift gives what a count of all the bits
        // or more leaves (Rilica.Runtime.Ops.VectorShiftLeft and those after it)
        bool isUniform = value.Type is not VectorType || FunctionCompiler.IsSplat(by);
        var counts = by.Type is VectorType && isUniform ? on.ElementOf(by, 0) : by;
        var type = counts.Type;
        if (bits > 8)
        {
            var rest = on.Number(type, (uint)bits - 8);
            counts = on.Do(Opcode.AShr, on.Do(Opcode.Shl, counts, rest), rest);
        }

        // A negative count is one of more than all the bits to a shift, which leaves nothing: that of the opposite count
        // is the result then, and nothing itself otherwise (or the sign)
        if (!isUniform && !saturates && !rounds)
        {
            var toLeft = on.Do(Opcode.Shl, value, counts);
            var toRight = on.Do(isSigned ? Opcode.AShr : Opcode.LShr, value, on.Do(Opcode.Sub, on.Number(type, 0), counts));
            return isSigned ? on.If(IntPredicate.Slt, counts, on.Number(type, 0), toRight, toLeft) : on.Do(Opcode.Or, toLeft, toRight);
        }

        // One of the two is zero, and shifts nothing. More than one bit further than all of them is no different
        var zero = on.Number(type, 0);
        var left = on.If(IntPredicate.Slt, counts, zero, zero, counts);
        var right = on.If(IntPredicate.Slt, counts, zero, on.Do(Opcode.Sub, zero, counts), zero);
        right = on.Call("umin", right, on.Number(type, (uint)bits + (isSigned ? 0u : 1u)));

        var shifted = Shift(isSigned ? Opcode.AShr : Opcode.LShr, value, right);
        if (rounds)
        {
            // (the highest bit that is lost, where there is one)
            var isRight = on.If(IntPredicate.Eq, right, zero, zero, on.Number(type, 1));
            var lost = Shift(Opcode.LShr, value, on.Do(Opcode.Sub, right, isRight));
            shifted = on.Do(Opcode.Add, shifted, on.Do(Opcode.And, lost, isUniform ? ForAll(isRight) : isRight));
        }

        var result = Shift(Opcode.Shl, shifted, left);
        return saturates ? Saturated(result, Shift(isSigned ? Opcode.AShr : Opcode.LShr, result, left), shifted) : result;

        Value ForAll(Value count) => value.Type is VectorType ? on.Splat(count, value.Type) : count;

        Value Shift(Opcode shift, Value of, Value count)
        {
            if (!isUniform)
            {
                return on.Do(shift, of, count);
            }

            var first = on.Call("umin", count, on.Number(type, (uint)bits - 1));
            var made = on.Do(shift, of, ForAll(first));
            return shift == Opcode.AShr
                ? made
                : on.Do(shift, made, ForAll(on.Call("umin", on.Do(Opcode.Sub, count, first), on.Number(type, (uint)bits - 1))));
        }

        // What was shifted to the left, where shifting it back gives what it was, and otherwise the furthest number there is
        Value Saturated(Value made, Value back, Value was)
        {
            var most = on.Number(was.Type, UInt128.MaxValue >> (128 - bits + (isSigned ? 1 : 0)));
            var furthest = isSigned ? on.Do(Opcode.Xor, on.Do(Opcode.AShr, was, on.Number(was.Type, (uint)bits - 1)), most) : most;
            return on.If(IntPredicate.Eq, back, was, made, furthest);
        }
    }

    /// <summary>Elements shifted to the right by a constant from 1 to all their bits, down or to the nearest.</summary>
    private static Value ShiftRight(Computation on, Value value, int by, bool isSigned, bool rounds)
    {
        int bits = BitsOf(value.Type);
        if (rounds && by < bits && value.Type is VectorType { Size: <= 16 })
        {
            return on.Call(FusedOperations.Neon + (isSigned ? "srshr" : "urshr"), value, new ConstantInt { Type = IntegerOf(8), Value = (uint)by });
        }

        var shifted = by < bits ? on.Do(isSigned ? Opcode.AShr : Opcode.LShr, value, on.Number(value.Type, (uint)by))
            : isSigned ? on.Do(Opcode.AShr, value, on.Number(value.Type, (uint)bits - 1)) : on.Number(value.Type, 0);
        if (!rounds)
        {
            return shifted;
        }

        var lost = by == 1 ? value : on.Do(Opcode.LShr, value, on.Number(value.Type, (uint)by - 1));
        return on.Do(Opcode.Add, shifted, on.Do(Opcode.And, lost, on.Number(value.Type, 1)));
    }

    /// <summary>Elements with half the bits, or the furthest number that those have.</summary>
    private static Value Narrow(Computation on, Value value, IRType to, bool isSigned, bool toUnsigned)
    {
        int bits = BitsOf(to);
        if (isSigned)
        {
            // (a negative number is a great one without a sign)
            var least = toUnsigned ? 0 : UInt128.MaxValue << (bits - 1);
            value = on.Call("smax", value, on.Number(value.Type, least));
        }

        var most = (UInt128.One << (isSigned && !toUnsigned ? bits - 1 : bits)) - 1;
        return on.Cast(Opcode.Trunc, on.Call(isSigned ? "smin" : "umin", value, on.Number(value.Type, most)), to);
    }

    // ---- Pairs ----

    /// <summary>The vector whose upper half a value is, or null.</summary>
    private static Value? UpperOf(Value half) =>
        half is ShuffleVectorInst { Operands: [{ Type: VectorType { Size: 16 } whole } from, _], Mask: var mask } && mask.Length == whole.Count / 2 && mask[0] == mask.Length &&
        Array.TrueForAll([.. mask.Index()], each => each.Item == each.Index + mask.Length)
            ? from
            : null;

    /// <summary>What an operation makes of each two elements that follow each other, of the first vector and then of the second.</summary>
    private Value OfPairs(Computation on, string operation, Value first, Value second)
    {
        var steps = OfPairsByShuffles(on, operation, first, second);
        string? method = operation switch
        {
            "addp" or "faddp" => "AddPairwise",
            "fmaxnmp" => "MaxNumberPairwise",
            "fminnmp" => "MinNumberPairwise",
            _ => operation[^4..^1] == "max" ? "MaxPairwise" : "MinPairwise",
        };
        return first.Type.Size > 16 ? steps : on.OnArm($"{(operation is "addp" ? 'u' : operation[0])}{(first.Type.Size == 8 ? "d" : "")}.{method}", steps, first, second);
    }

    private Value OfPairsByShuffles(Computation on, string operation, Value first, Value second)
    {
        int count = CountOf(first);
        Value Every(int odd) => Shuffle(on.Code, on.At, first, second, [.. Enumerable.Range(0, count).Select(i => (2 * i) + odd)]);
        Value even = Every(0), odd = Every(1);
        return operation switch
        {
            "addp" => on.Do(Opcode.Add, even, odd),
            "faddp" => on.Do(Opcode.FAdd, even, odd),
            _ => on.Call(operation[0] == 'f' ? NameOfFloat(operation[..^1]) : operation[..^1], even, odd),
        };
    }

    /// <summary>What an operation makes of all elements: of each two, and of what that makes again.</summary>
    private Value OfAll(Computation on, string operation, Value vector)
    {
        string pairs = operation[..^1] + "p";
        for (int count = CountOf(vector); count > 1; count /= 2)
        {
            vector = OfPairs(on, pairs, vector, vector);
        }

        return on.ElementOf(vector, 0);
    }

    private static string NameOfFloat(string operation) => operation switch
    {
        "fmax" => "maximum",
        "fmin" => "minimum",
        "fmaxnm" => "maxnum",
        _ => "minnum",
    };

    // ---- Tables ----

    /// <summary>
    /// The bytes that others give the places of, in up to four vectors that follow each other. A place that there is not
    /// gives zero (<c>tbl</c>) or the byte there is (<c>tbx</c>).
    /// </summary>
    private Value LookUp(Computation on, string operation, Value[] operands)
    {
        bool keeps = operation.StartsWith("tbx", StringComparison.Ordinal);
        var tables = operands[(keeps ? 1 : 0)..^1];
        var places = operands[^1];
        int count = CountOf(places), all = CountOf(tables[0]);
        var wide = count == all ? places : Shuffle(on.Code, on.At, places, null, [.. Enumerable.Range(0, all).Select(i => i < count ? i : -1)]);

        // Places that are known are a shuffle, unless there is none for one
        if (tables.Length <= 2 && places is Constant && VectorIdioms.NumbersOf(places) is { } known && Array.TrueForAll(known, place => place < (ulong)(tables.Length * all)))
        {
            return Shuffle(on.Code, on.At, tables[0], tables.Length == 2 ? tables[1] : null, Array.ConvertAll(known, static place => (int)place));
        }

        // Of each table what it has, which is zero for a place in another
        Value? found = tables.Length == 2 ? on.Call(FusedOperations.Neon + "tbl2", tables[0], tables[1], wide) : null;
        foreach (var (i, table) in found is null ? tables.Index() : [])
        {
            var within = i == 0 ? wide : on.Do(Opcode.Sub, wide, on.Number(wide.Type, (uint)(i * all)));
            var bytes = on.Call(OneTable, table, within);
            found = found is null ? bytes : on.Do(Opcode.Or, found, bytes);
        }

        var result = count == all ? found! : Shuffle(on.Code, on.At, found!, null, [.. Enumerable.Range(0, count)]);
        return keeps
            ? on.OnArm("u.VectorTableLookupExtension", on.If(IntPredicate.Ult, places, on.Number(places.Type, (uint)(tables.Length * all)), result, operands[0]), operands)
            : tables.Length > 2 ? on.OnArm("u.VectorTableLookup", result, operands) : result;
    }

    // ---- Structures in memory ----

    /// <summary>
    /// Loads of two to four vectors: structures of as many elements, the first of each to one vector, the second to another
    /// (<c>ld2</c>); one structure to a place of the vectors (<c>ld2lane</c>) or to all of them (<c>ld2r</c>); and vectors
    /// that follow each other (<c>ld1x2</c>).
    /// </summary>
    private Value[] LoadStructures(Computation on, string operation, IRType type, Value[] operands)
    {
        var address = operands[^1];
        if (operation.Length == 3 && ((StructType)type).Elements is [VectorType part, ..] parts && ArePoints(parts.Length, part))
        {
            // (as bytes, whatever they are)
            var bytes = WithBytes(part);
            var points = Append(on.Code, on.At, IntrinsicOf(
                VectorIdioms.LoadPoints,
                new StructType { Elements = [.. parts.Select(_ => (IRType)bytes)], Offsets = [.. parts.Select((_, i) => (long)i * bytes.Count)] },
                [address, Int64(BitsOf(part) / 8)]));
            return [.. parts.Select((_, i) => on.Copied(
                Append(on.Code, on.At, new ExtractValueInst { Type = bytes, Op = Opcode.ExtractValue, Indices = [i], Operands = [points] }), part))];
        }

        if (operation.StartsWith("ld1x", StringComparison.Ordinal) || operation.Length == 3)
        {
            var vectors = LoadLeaves(on.Code, on.At, type, address, 0, 1, isVolatile: false);
            return operation.Length == 3 ? Deinterleave(on.Code, on.At, vectors) : vectors;
        }

        var made = new Value[operation[2] - '0'];
        for (int i = 0; i < made.Length; i++)
        {
            var vector = (VectorType)((StructType)type).Elements[i];
            var element = Load(on.Code, on.At, vector.Element, address, i * BitsOf(vector) / 8, 1, isVolatile: false);
            made[i] = operation[3] == 'r' ? on.Splat(element, vector) : on.With(operands[i], element, operands[^2]);
        }

        return made;
    }

    /// <summary>The stores that are the opposite of those loads.</summary>
    private void StoreStructures(Computation on, string operation, Value[] operands)
    {
        var address = operands[^1];
        if (operation.EndsWith("lane", StringComparison.Ordinal))
        {
            if (operands is [{ Type: VectorType type }, _, _, ConstantInt place, _] && ArePoints(3, type) && place.ZExtValue < (ulong)type.Count)
            {
                Points(VectorIdioms.StorePoint, operands[..3], place);
                return;
            }

            for (int i = 0; i < operands.Length - 2; i++)
            {
                Store(on.Code, on.At, on.ElementOf(operands[i], operands[^2]), address, i * BitsOf(operands[i].Type) / 8, 1);
            }

            return;
        }

        var vectors = operands[..^1];
        if (operation.Length == 3)
        {
            if (ArePoints(vectors.Length, (VectorType)vectors[0].Type))
            {
                Points(VectorIdioms.StorePoints, vectors);
                return;
            }

            vectors = Interleave(on.Code, on.At, vectors);
        }

        for (int i = 0; i < vectors.Length; i++)
        {
            Store(on.Code, on.At, vectors[i], address, i * vectors[i].Type.Size, 1);
        }

        void Points(string name, Value[] parts, params Value[] place)
        {
            var part = (VectorType)parts[0].Type;
            Append(on.Code, on.At, IntrinsicOf(
                name, _void, [.. parts.Select(each => on.Copied(each, WithBytes(part))), address, Int64(BitsOf(part) / 8), .. place]));
        }
    }

    /// <summary>Whether there is one step for so many vectors of the elements of points in memory (<see cref="VectorIdioms.LoadPoints"/>).</summary>
    private static bool ArePoints(int ways, VectorType type) => ways is 3 or 4 && type.Size is 8 or 16 && BitsOf(type) is 8 or 16 or 32;

    private static VectorType WithBytes(VectorType type) => Aggregates.VectorOf(IntegerOf(8), (int)type.Size);

    /// <summary>
    /// Of vectors that follow each other, the first element and each that is their number after it, the second and those
    /// after that, and so on.
    /// </summary>
    private Value[] Deinterleave(List<Instruction> code, Instruction at, Value[] vectors)
    {
        int ways = vectors.Length, count = CountOf(vectors[0]);
        return ways % 2 == 0 || ElementGroups.HasSteps(ways, (VectorType)vectors[0].Type)
            ? GroupsAt(code, at).Split(vectors)
            : [.. Enumerable.Range(0, ways).Select(way => Gather(
                code, at, ((VectorType)vectors[0].Type).Element, count,
                [.. Enumerable.Range(0, count).Select(i => (vectors[((i * ways) + way) / count], ((i * ways) + way) % count))]))];
    }

    /// <summary>The first element of each vector, then the second of each, and so on, in as many vectors.</summary>
    private Value[] Interleave(List<Instruction> code, Instruction at, Value[] vectors)
    {
        int ways = vectors.Length, count = CountOf(vectors[0]);
        return ways % 2 == 0 || ElementGroups.HasSteps(ways, (VectorType)vectors[0].Type)
            ? GroupsAt(code, at).Join(vectors)
            : [.. Enumerable.Range(0, ways).Select(vector => Gather(
                code, at, ((VectorType)vectors[0].Type).Element, count,
                [.. Enumerable.Range(vector * count, count).Select(i => (vectors[i % ways], i / ways))]))];
    }

    private ElementGroups GroupsAt(List<Instruction> code, Instruction at) => new(
        instruction => Append(code, at, instruction),
        (name, type, operands) => Append(code, at, IntrinsicOf(name, type, operands)));

    // ---- What the instructions are made with ----

    private static int BitsOf(IRType type) => FunctionCompiler.ElementBits(type is VectorType vector ? vector.Element : type);

    /// <summary>The type with integers of so many bits as its elements, or as itself.</summary>
    private static IRType WithBits(IRType type, int bits) =>
        type is VectorType vector ? Aggregates.VectorOf(IntegerOf(bits), vector.Count) : IntegerOf(bits);

    private static int ConstantOf(string intrinsic, Value value) =>
        value is ConstantInt constant ? (int)constant.ZExtValue : throw new CompileException($"the intrinsic '{intrinsic}' by no constant is not supported");

    /// <summary>Appends instructions for one that is replaced, of vectors or of numbers by themselves.</summary>
    private readonly struct Computation(FunctionLowering lowering, Instruction at, List<Instruction> code)
    {
        public Instruction At => at;

        public List<Instruction> Code => code;

        public Value Do(Opcode op, Value first, Value second) =>
            Append(code, at, new Instruction { Type = first.Type, Op = op, Operands = [first, second] });

        /// <summary>An intrinsic that gives what is of the type of its first operand.</summary>
        public Value Call(string name, params Value[] operands) => Append(code, at, lowering.IntrinsicOf(name, operands[0].Type, operands));

        /// <summary>What Arm64 has an instruction for (<see cref="ArmInstructions"/>), and other processors compute by steps.</summary>
        public Value OnArm(string method, Value steps, params Value[] operands) =>
            Append(code, at, lowering.IntrinsicOf(ArmInstructions.Prefix + method, steps.Type, [.. operands, steps]));

        public Value Cast(Opcode op, Value value, IRType to) => Append(code, at, new Instruction { Type = to, Op = op, Operands = [value] });

        /// <summary>For each element one of two, by how two others compare.</summary>
        public Value If(IntPredicate predicate, Value first, Value second, Value then, Value otherwise) => Select(
            Append(code, at, new ICmpInst { Type = TruthsOf(first), Op = Opcode.ICmp, Predicate = predicate, Operands = [first, second] }), then, otherwise);

        public Value If(FloatPredicate predicate, Value first, Value second, Value then, Value otherwise) =>
            Select(Compare(predicate, first, second), then, otherwise);

        public Value Compare(FloatPredicate predicate, Value first, Value second) =>
            Append(code, at, new FCmpInst { Type = TruthsOf(first), Op = Opcode.FCmp, Predicate = predicate, Operands = [first, second] });

        public Value Select(Value holds, Value then, Value otherwise) =>
            Append(code, at, new Instruction { Type = then.Type, Op = Opcode.Select, Operands = [holds, then, otherwise] });

        private IRType TruthsOf(Value compared) =>
            compared.Type is VectorType vector ? Aggregates.VectorOf(lowering._int1, vector.Count) : lowering._int1;

        /// <summary>The bits of floating point as integers.</summary>
        public Value Bits(Value value) => Copied(value, WithBits(value.Type, BitsOf(value.Type)));

        /// <summary>The same bits as another type.</summary>
        public Value Copied(Value value, IRType to) => Cast(Opcode.BitCast, value, to);

        /// <summary>A number of floating point as all elements of a type.</summary>
        public Value Float(IRType type, double value)
        {
            var number = new ConstantFloat { Type = type is VectorType { Element: var each } ? each : type, Value = value };
            return type is VectorType vector ? new ConstantAggregate { Type = type, Elements = [.. Enumerable.Repeat(number, vector.Count)] } : number;
        }

        /// <summary>The lowest bits of a number, as all elements of a type.</summary>
        public Value Number(IRType type, UInt128 value)
        {
            var element = type is VectorType { Element: var each } ? each : type;
            var number = new ConstantInt { Type = element, Value = value & (UInt128.MaxValue >> (128 - element.IntegerBits)) };
            return type is VectorType vector
                ? new ConstantAggregate { Type = type, Elements = [.. Enumerable.Repeat(number, vector.Count)] }
                : number;
        }

        public Value ElementOf(Value vector, int place) => ElementOf(vector, lowering.Int64(place));

        public Value ElementOf(Value vector, Value place) => lowering.Element(code, at, vector, place);

        /// <summary>A vector with another element at a place.</summary>
        public Value With(Value vector, Value element, Value place) =>
            Append(code, at, new Instruction { Type = vector.Type, Op = Opcode.InsertElement, Operands = [vector, element, place] });

        /// <summary>A vector whose elements are all a number.</summary>
        public Value Splat(Value element, IRType type)
        {
            var one = With(new ConstantUndef { Type = type, IsPoison = true }, element, lowering.Int64(0));
            return Append(code, at, new ShuffleVectorInst
            {
                Type = type,
                Op = Opcode.ShuffleVector,
                Mask = new int[CountOf(one)],
                Operands = [one, new ConstantUndef { Type = type, IsPoison = true }],
            });
        }

        /// <summary>What an operation makes of all elements, in no order that is told.</summary>
        public Value Reduce(string operation, Value vector) => Append(
            code, at, lowering.Intrinsic($"{ReductionPrefix}{operation}.{SuffixOf(vector.Type)}", ((VectorType)vector.Type).Element, [vector]));
    }
}
