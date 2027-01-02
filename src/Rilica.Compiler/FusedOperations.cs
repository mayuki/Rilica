using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds two or three operations on vectors that Arm64 has one instruction for, before a function is compiled: elements
/// that are widened to be added, multiplied or shifted, products and shifted elements that are added to something, and shifted
/// elements that are cut to half of their bits. LLVM's back end finds these; the JIT compiles each step by itself.
/// </summary>
/// <remarks>
/// <para>What is found becomes a call of an intrinsic that only the function compiler knows, and that one of a method of the
/// runtime. A processor of x64 has no such instruction, and the method does the same steps there as the IR said: this
/// is for Arm64 only, and is to change nothing for x64.</para>
/// <para>This is the last of the passes on vectors: what x64 has something for is found before.</para>
/// </remarks>
internal sealed partial class FusedOperations : FunctionRewriting
{
    /// <summary>
    /// The instructions of NEON's that the compiler has as intrinsics of its own: this and AArch64's name.
    /// <see cref="FunctionLowering"/> makes these of the program's own.
    /// </summary>
    internal const string Neon = VectorIdioms.Prefix + "neon.";

    /// <summary>Those for ciphers, which <see cref="FunctionLowering"/> makes as well.</summary>
    internal const string Cipher = VectorIdioms.Prefix + "cipher.";

    /// <summary>The products of polynomials of 64 bits: of the lower halves, and with the ends of the others.</summary>
    internal const string Product = Cipher + "pmull", OfUpper = "2", OfBoth = ".both";

    /// <summary>The last round of AES both ways, and any other: with the columns mixed, which x64 has as one instruction.</summary>
    internal const string AesEncryptLast = Cipher + "aese", AesDecryptLast = Cipher + "aesd", AesEncrypt = AesEncryptLast + AndMixed, AesDecrypt = AesDecryptLast + AndMixed;

    private const string AesMix = Cipher + "aesmc", AesMixBack = Cipher + "aesimc", AndMixed = ".mc";

    /// <summary>What there is, by the name of AArch64: the method that does it.</summary>
    private static readonly Dictionary<string, RuntimeMethod> s_methods = [];

    /// <summary>
    /// The end of the names for elements of 256 bits that are made of all of 128 (<see cref="OfUpper"/> is for the last halves
    /// of these, and no end for the first ones).
    /// </summary>
    private const string OfAll = ".all";

    /// <summary>The end of the names for shifts by counts that are the same in all elements.</summary>
    internal const string OfSame = ".same";

    /// <summary>What the names of higher halves of products begin with where there are no more than four.</summary>
    private const string HighOfFour = VectorIdioms.Prefix + "fused.four.";

    /// <summary>Higher halves of products with constants that Arm64 can take from twice the products.</summary>
    private const string HighByTwice = VectorIdioms.Prefix + "fused.sqdmulh", HighOfOthers = VectorIdioms.Prefix + "fused.sqdmulh.half";

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);

    static FusedOperations()
    {
        Add("addw", "VectorAddWidened", sameName: true);
        Add("addl", "VectorAddBothWidened");
        Add("subl", "VectorSubtractBothWidened");
        Add("mull", "VectorMultiplyWidened");
        Add("shll", "VectorShiftLeftWidened");
        Add("mlal", "VectorMultiplyWidened{0}AndAdd", sameName: true);
        Add("mlsl", "VectorMultiplyWidened{0}AndSubtract", sameName: true);
        s_methods[VectorIdioms.Prefix + "umla"] = new("VectorMultiplyAndAdd");
        s_methods[VectorIdioms.Prefix + "umls"] = new("VectorMultiplyAndSubtract");
        foreach (bool isSigned in (ReadOnlySpan<bool>)[false, true])
        {
            string sign = Neon + (isSigned ? "s" : "u"), saturated = Neon + (isSigned ? "sq" : "uq");
            s_methods[sign + "hadd"] = new("VectorAverage", isSigned, isSigned);
            s_methods[sign + "rhadd"] = new("VectorAverageRounded", isSigned, isSigned);
            s_methods[sign + "hsub"] = new("VectorHalfOfDifference", isSigned, isSigned);
            s_methods[sign + "abd"] = new("VectorAbsoluteDifference", isSigned);
            s_methods[sign + "addlp"] = new("VectorAddPairsWidened", isSigned, isSigned);
            s_methods[sign + "adalp"] = new("VectorAddPairsWidenedAndAdd", isSigned, isSigned);
            s_methods[sign + "rshr"] = new("VectorShiftRightRounded", isSigned, isSigned);
            s_methods[sign + "sra"] = new("VectorShiftRightAndAdd", isSigned, isSigned);
            AddShift(sign + "shl", "", isSigned);
            AddShift(sign + "rshl", "Rounded", isSigned);
            AddShift(saturated + "shl", "Saturated", isSigned);
            AddShift(saturated + "rshl", "RoundedSaturated", isSigned);
            s_methods[saturated + "shrn"] = new("VectorShiftRightAndNarrowSaturated", isSigned, isSigned);
            s_methods[saturated + "rshrn"] = new("VectorShiftRightRoundedAndNarrowSaturated", isSigned, isSigned);
        }

        s_methods[ShiftsByOneCount.Logical] = new("VectorShiftRightByOne", IsGeneric: true);
        s_methods[ShiftsByOneCount.Arithmetic] = new("VectorShiftRightArithmeticByOne", IsGeneric: true);
        s_methods[Neon + "sqshrun"] = new("VectorShiftRightAndNarrowToUnsigned", IsSigned: true);
        s_methods[Neon + "sqrshrun"] = new("VectorShiftRightRoundedAndNarrowToUnsigned", IsSigned: true);
        s_methods[Neon + "shrn"] = new("VectorShiftRightNarrowed");
        s_methods[Neon + "rshrn"] = new("VectorShiftRightRoundedNarrowed");
        s_methods[Neon + "addp"] = new("VectorAddPairs");
        s_methods[Neon + "tbl2"] = new("VectorLookUp");
        s_methods[Neon + "sdot"] = new("VectorDotProductAndAdd", true, true);
        s_methods[Neon + "udot"] = new("VectorDotProductAndAdd");
        s_methods[Neon + "usdot"] = new("VectorMixedDotProductAndAdd", true, true);
        s_methods[Neon + "sqrdmlah"] = new("VectorMultiplyRoundedHighAndAdd", true, true);
        s_methods[Neon + "sqrdmlsh"] = new("VectorMultiplyRoundedHighAndSubtract", true, true);
        s_methods[HighOfFour + VectorIdioms.SignedHigh] = new("VectorMultiplyHighOfFour", true, true);
        s_methods[HighOfFour + VectorIdioms.UnsignedHigh] = new("VectorMultiplyHighOfFour");
        s_methods[HighByTwice] = new("VectorMultiplyHighByTwice", true, true);
        s_methods[HighByTwice + ".add"] = new("VectorMultiplyHighByTwiceAndAdd", true, true);
        s_methods[HighByTwice + ".sub"] = new("VectorMultiplyHighByTwiceAndSubtract", true, true);
        s_methods[HighOfOthers] = new("VectorMultiplyHighOfOthers", true, true);
        s_methods[HighOfOthers + ".add"] = new("VectorMultiplyHighOfOthersAndAdd", true, true);
        s_methods[AesMix] = new("AesMixColumns");
        s_methods[AesMixBack] = new("AesMixColumnsBack");
        s_methods[CipherRounds.Keyed] = new("AesKeyed");
        foreach (var (name, method) in (ReadOnlySpan<(string, string)>)[(AesEncrypt, "AesEncrypt"), (AesEncryptLast, "AesEncryptLast"), (AesDecrypt, "AesDecrypt"), (AesDecryptLast, "AesDecryptLast")])
        {
            s_methods[name] = new(method);
            s_methods[name + CipherRounds.ToNext] = new(method + "KeyedToNext");
            s_methods[name + CipherRounds.ToAdded] = new(method + "KeyedAndAdd");
            s_methods[name + CipherRounds.ToEnd] = new(method + "Keyed");
        }

        s_methods[Product] = new("MultiplyWithoutCarry");
        s_methods[Product + OfUpper] = new("MultiplyWithoutCarryUpper");
        s_methods[Product + OfBoth] = new("MultiplyWithoutCarryLowerUpper");
        s_methods[Cipher + "sha1c"] = new("Sha1Choose");
        s_methods[Cipher + "sha1p"] = new("Sha1Parity");
        s_methods[Cipher + "sha1m"] = new("Sha1Majority");
        s_methods[Cipher + "sha1h"] = new("Sha1Rotate");
        s_methods[Cipher + "sha1su0"] = new("Sha1Schedule0");
        s_methods[Cipher + "sha1su1"] = new("Sha1Schedule1");
        s_methods[Cipher + "sha256h"] = new("Sha256Rounds");
        s_methods[Cipher + "sha256h2"] = new("Sha256RoundsUpper");
        s_methods[Cipher + "sha256su0"] = new("Sha256Schedule0");
        s_methods[Cipher + "sha256su1"] = new("Sha256Schedule1");
        s_methods[Cipher + "sha512h"] = new("Sha512Sums");
        s_methods[Cipher + "sha512h2"] = new("Sha512Rounds");
        s_methods[Cipher + "sha512su0"] = new("Sha512Schedule0");
        s_methods[Cipher + "sha512su1"] = new("Sha512Schedule1");
        AddSum(ElementSums.Bytes, "VectorSumOfBytes");
        AddSum(ElementSums.SignedBytes, "VectorSumOfBytes", isSigned: true);
        AddSum(ElementSums.Bytes + ElementSums.To64, "VectorSumOfBytesTo64");
        AddSum(ElementSums.Differences, "VectorSumOfDifferences");
        AddSum(ElementSums.Differences + ElementSums.To64, "VectorSumOfDifferencesTo64");
        foreach (var (part, of) in (ReadOnlySpan<(string, string)>)[("", ""), (ElementSums.Of8, "Of8"), (ElementSums.Of4, "Of4")])
        {
            AddSum(ElementSums.Differences + part + ElementSums.To16, $"VectorSumOfDifferences{of}To16");
            s_methods[ElementSums.Differences + part + ElementSums.All] = new("VectorSumOfAllDifferences" + of);
            s_methods[ElementSums.AllOfSums + part] = new("VectorSumOfAll" + of);
        }

        AddSum(ElementSums.ByteProducts, "VectorSumOfByteProducts");
        AddSum(ElementSums.SignedByteProducts, "VectorSumOfByteProducts", isSigned: true);
        AddSum(ElementSums.Products, "VectorSumOfProductPairs", isSigned: true);

        // (where a method takes a vector of 256 bits as well, that one is another of the same name)
        static void Add(string name, string method, bool sameName = false)
        {
            foreach (bool isSigned in (ReadOnlySpan<bool>)[false, true])
            {
                string start = VectorIdioms.Prefix + "fused." + (isSigned ? "s" : "u") + name;
                s_methods[start] = new(Named(""), isSigned, isSigned);
                s_methods[start + OfUpper] = new(Named("Upper"), isSigned, isSigned);
                s_methods[start + OfAll] = new(Named(sameName ? "" : "256"), isSigned, isSigned);
            }

            string Named(string part) => method.Contains("{0}", StringComparison.Ordinal) ? string.Format(null, method, part) : method + part;
        }

        static void AddShift(string name, string kind, bool isSigned)
        {
            s_methods[name] = new("VectorShiftBySigned" + kind, isSigned, isSigned, IsGeneric: true);
            s_methods[name + OfSame] = new("VectorShiftAllBySigned" + kind, isSigned, isSigned, IsGeneric: true);
        }

        static void AddSum(string name, string method, bool isSigned = false)
        {
            s_methods[name] = new(method, isSigned, isSigned);
            s_methods[name + ElementSums.Added] = new(method + "AndAdd", isSigned, isSigned);
        }
    }

    private FusedOperations(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
            }

            if (instruction is StoreInst store)
            {
                _stored.Add(store.Operands[0]);
            }
        }
    }

    /// <summary>
    /// A method of the runtime, whether the elements that it takes and those that it gives have a sign, and whether it is one for
    /// all types of them.
    /// </summary>
    internal readonly record struct RuntimeMethod(string Name, bool IsSigned = false, bool IsResultSigned = false, bool IsGeneric = false);

    /// <summary>The method of the runtime for one of these, or null for any other intrinsic.</summary>
    public static RuntimeMethod? MethodOf(string intrinsic) => s_methods.TryGetValue(intrinsic, out var method) ? method : null;

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => i.Type is VectorType)))
        {
            var fused = new FusedOperations(function);
            fused.ReplaceEach(fused.Replace);
        }
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (instruction is not { Type: VectorType { Size: 8 or 16 } type, Op: not (Opcode.Phi or Opcode.Load) } || FunctionCompiler.IsMask(type))
        {
            return Fuse(instruction, code);
        }

        var found = Fuse(instruction, code);
        if (OnArm(instruction, found, type) is not (var method, var operands) || Array.Exists(operands, static operand => operand.Type.Size > 16))
        {
            return found;
        }

        // (the steps of a method that was called already are that one's)
        var steps = instruction is CallInst { IntrinsicName: { } name } call && ArmInstructions.MethodIn(name) is not null ? call.Operands[^1] : found ?? Copy(code, instruction);
        return Call(code, ArmInstructions.Prefix + method, type, [.. operands, steps]);
    }

    /// <summary>What the runtime has a method for.</summary>
    private Value? Fuse(Instruction instruction, List<Instruction> code)
    {
        if (instruction.Type is not VectorType { Element: IntType { Bits: 8 or 16 or 32 or 64 } } type || SizeOf(type) is not (<= 16 or 32))
        {
            return null;
        }

        return instruction switch
        {
            { Op: Opcode.Add, Operands: [var left, var right] } =>
                WithProduct(code, type, left, right, "mla") ?? WithProduct(code, type, right, left, "mla") ??
                BothWidened(code, type, instruction, "addl") ??
                WithWidened(code, type, instruction, left, right) ?? WithWidened(code, type, instruction, right, left) ??
                HighWithValue(code, type, left, right, isAdded: true) ?? HighWithValue(code, type, right, left, isAdded: true) ??
                WithHigh(code, type, left, right) ?? WithHigh(code, type, right, left) ??
                WithSumOfProducts(code, type, left, right) ?? WithSumOfProducts(code, type, right, left) ??
                WithPairs(code, type, left, right) ?? WithPairs(code, type, right, left) ??
                WithShifted(code, type, left, right) ?? WithShifted(code, type, right, left),
            { Op: Opcode.Sub, Operands: [var left, var right] } =>
                HighWithValue(code, type, left, right, isAdded: false) ??
                WithProduct(code, type, left, right, "mls") ?? BothWidened(code, type, instruction, "subl"),
            { Op: Opcode.Shl, Operands: [var value, var by] } => WidenedAndShifted(code, type, instruction, value, by) ?? WidenedToUpperHalves(code, type, instruction, value, by),
            { Op: Opcode.Mul } => ProductOf(code, instruction) is (var name, var factors) ? Call(code, name, type, factors) : null,
            CallInst or ShuffleVectorInst => WholeRound(code, type, instruction) ?? HighByConstant(code, type, instruction) ?? HighOfNoMoreThanFour(code, type, instruction) ?? ShiftedAndCut(code, type, instruction),
            _ => null,
        };
    }

    // ---- Ciphers ----

    /// <summary>
    /// A round of AES whose columns are mixed: two instructions of AArch64, which its processors do as one if one follows the
    /// other, and one of x64.
    /// </summary>
    private CallInst? WholeRound(List<Instruction> code, VectorType type, Instruction instruction) =>
        instruction is CallInst { IntrinsicName: { } mixing, Operands: [CallInst { IntrinsicName: { } round, Operands: [var state, var key] } last, ..] } &&
        _uses[last] == 1 && (FunctionCompiler.BaseName(mixing), FunctionCompiler.BaseName(round)) is (AesMix, AesEncryptLast) or (AesMixBack, AesDecryptLast)
            ? Call(code, FunctionCompiler.BaseName(round) + AndMixed, type, state, key)
            : null;

    /// <summary>The last round that belongs to one with the columns mixed: its name without the end.</summary>
    internal static string LastOf(string round) => round[..^AndMixed.Length];

    // ---- Elements that are widened ----

    /// <summary>What elements are widened from: the vector, whether with a sign, and which of its halves (or all of it) that is.</summary>
    private readonly record struct Widened(Value From, bool IsSigned, string Part)
    {
        public string Named(string name) => VectorIdioms.Prefix + "fused." + (IsSigned ? "s" : "u") + name + Part;
    }

    /// <summary>
    /// The elements of half the bits, or of a quarter, that a value is made of if nothing but what is computed next takes it,
    /// or null.
    /// </summary>
    private Widened? WidenedFrom(Value value, Instruction user)
    {
        if (value is not Instruction { Type: VectorType type } widening || _uses[value] != 1 || widening.Parent != user.Parent)
        {
            return null;
        }

        int bits = FunctionCompiler.ElementBits(type.Element);
        return widening switch
        {
            CallInst { IntrinsicName: { } name, Operands: [{ Type: VectorType { Element: IntType whole } } upper] }
                when FunctionCompiler.BaseName(name) is VectorIdioms.SignedUpper or VectorIdioms.UnsignedUpper && whole.Bits == bits / 2 =>
                new Widened(upper, FunctionCompiler.BaseName(name) == VectorIdioms.SignedUpper, OfUpper),
            { Op: Opcode.ZExt or Opcode.SExt, Operands: [{ Type: VectorType { Element: IntType { Bits: 8 or 16 or 32 } element } } narrow] } when element.Bits >= bits / 4 =>
                new Widened(narrow, widening.Op == Opcode.SExt, SizeOf(type) == 32 ? OfAll : ""),
            _ => null,
        };
    }

    /// <summary>These elements with half the bits of what is computed: those of a quarter are widened once by themselves.</summary>
    private Value Halves(List<Instruction> code, Widened widened, VectorType type)
    {
        var half = Aggregates.VectorOf(FunctionLowering.IntegerOf(FunctionCompiler.ElementBits(type.Element) / 2), type.Count);
        return widened.Part == OfUpper || FunctionCompiler.ElementBits(((VectorType)widened.From.Type).Element) == FunctionCompiler.ElementBits(half.Element)
            ? widened.From
            : Append(code, new Instruction { Type = half, Op = widened.IsSigned ? Opcode.SExt : Opcode.ZExt, Operands = [Now(widened.From)] });
    }

    /// <summary>A sum of elements that are widened and others.</summary>
    private CallInst? WithWidened(List<Instruction> code, VectorType type, Instruction sum, Value other, Value value) =>
        !IsOfHalf(other) && !IsOfHalf(Now(other)) && WidenedFrom(value, sum) is { } widened ? Call(code, widened.Named("addw"), type, other, Halves(code, widened, type)) : null;

    /// <summary>
    /// Whether a vector may be no more than the lower half of its register to the JIT, as what a method gives as a
    /// <c>Vector64</c> is. By that the JIT of .NET 11.0 tells the two methods of the name <c>AddWideningLower</c> apart, after it
    /// has taken the <c>ToVector128Unsafe</c> behind it away: such elements were widened as well.
    /// </summary>
    private static bool IsOfHalf(Value value) => value switch
    {
        Instruction { Op: Opcode.BitCast, Operands: [var same] } => IsOfHalf(same),
        ShuffleVectorInst { Operands: [var from, _] } => value.Type.Size < 16 || IsOfHalf(from),

        // (the steps of one of Arm64's own instructions, which may be what is computed there as well)
        CallInst { IntrinsicName: { } name } call when ArmInstructions.Is(FunctionCompiler.BaseName(name)) => value.Type.Size < 16 || IsOfHalf(call.Operands[^1]),
        CallInst or Instruction { Op: Opcode.Trunc or Opcode.FPTrunc } => value.Type.Size < 16,

        // (what is read, handed or computed by elements is of 128 bits, whatever of them the vector is)
        _ => false,
    };

    /// <summary>A sum or a difference of elements that are both widened, in the same way.</summary>
    private CallInst? BothWidened(List<Instruction> code, VectorType type, Instruction sum, string name) =>
        FunctionCompiler.ElementBits(type.Element) < 64 && BothFrom(sum) is (var one, var two)
            ? Call(code, one.Named(name), type, Halves(code, one, type), Halves(code, two, type))
            : null;

    /// <summary>What both operands are widened from, if in the same way.</summary>
    private (Widened One, Widened Two)? BothFrom(Instruction user) =>
        WidenedFrom(user.Operands[0], user) is { } one && WidenedFrom(user.Operands[1], user) is { } two && one.IsSigned == two.IsSigned && one.Part == two.Part
            ? (one, two)
            : null;

    /// <summary>Elements that are widened and shifted to the left, by less than they had bits.</summary>
    private CallInst? WidenedAndShifted(List<Instruction> code, VectorType type, Instruction shift, Value value, Value by) =>
        SizeOf(type) <= 16 && FunctionCompiler.SplatConstant(by) is > 0 and var places && places < (ulong)FunctionCompiler.ElementBits(type.Element) / 2 &&
        WidenedFrom(value, shift) is { } widened
            ? Call(code, widened.Named("shll"), type, Halves(code, widened, type), CountOf((int)places))
            : null;

    /// <summary>Elements that are widened and shifted to the left by all the bits that they had: they are the upper halves then, between zeros.</summary>
    private Instruction? WidenedToUpperHalves(List<Instruction> code, VectorType type, Instruction shift, Value value, Value by)
    {
        int bits = FunctionCompiler.ElementBits(type.Element) / 2;
        if (SizeOf(type) != 16 || FunctionCompiler.SplatConstant(by) != (ulong)bits || WidenedFrom(value, shift) is not { } widened)
        {
            return null;
        }

        var halves = Halves(code, widened, type);
        var from = (VectorType)halves.Type;
        int first = widened.Part == OfUpper ? from.Count / 2 : 0;
        var between = Append(code, new ShuffleVectorInst
        {
            Type = Aggregates.VectorOf(from.Element, 2 * type.Count),
            Op = Opcode.ShuffleVector,
            Mask = [.. Enumerable.Range(0, 2 * type.Count).Select(place => (place / 2) + first + (place % 2 == 0 ? from.Count : 0))],
            Operands = [halves, new ConstantZero { Type = from }],
        });
        return Append(code, new Instruction { Type = type, Op = Opcode.BitCast, Operands = [between] });
    }

    // ---- Products ----

    /// <summary>A product that is added to a number, or taken from it.</summary>
    private CallInst? WithProduct(List<Instruction> code, VectorType type, Value other, Value value, string name)
    {
        if (value is not Instruction product || _uses[value] != 1 || other is Constant)
        {
            return null;
        }

        if (ProductOf(code, product) is (var kind, var factors))
        {
            return Call(code, kind.Replace("mull", name + "l", StringComparison.Ordinal), type, [other, .. factors]);
        }

        // (those of 64 bits no processor of Arm64 has)
        return product.Op == Opcode.Mul && FunctionCompiler.ElementBits(type.Element) < 64
            ? Call(code, VectorIdioms.Prefix + "u" + name, type, other, product.Operands[0], product.Operands[1])
            : null;
    }

    /// <summary>
    /// The factors of a product of elements that are widened for it, and which it is: one that was found before
    /// (<see cref="VectorIdioms.SignedProduct"/> and those after it), or one that is no less to do for x64 in this way: of
    /// bytes, and of 16 bits without a sign to 256. A constant is the second factor.
    /// </summary>
    private (string Name, Value[] Factors)? ProductOf(List<Instruction> code, Instruction product)
    {
        var type = (VectorType)product.Type;
        int bits = FunctionCompiler.ElementBits(type.Element) / 2;
        string part = SizeOf(type) == 32 ? OfAll : "";
        if (product is CallInst { IntrinsicName: { } intrinsic, Operands: [var first, var second] } && bits == 16)
        {
            string? found = FunctionCompiler.BaseName(intrinsic) switch
            {
                VectorIdioms.SignedProduct => "smull" + part,
                VectorIdioms.UnsignedProduct => "umull" + part,
                VectorIdioms.SignedLowerProduct => "smull",
                VectorIdioms.SignedUpperProduct => "smull" + OfUpper,
                VectorIdioms.UnsignedUpperProduct => "umull" + OfUpper,
                _ => null,
            };
            return found is null ? null : (VectorIdioms.Prefix + "fused." + found, first is Constant ? [second, first] : [first, second]);
        }

        if (product.Op != Opcode.Mul || !(bits == 8 || (bits == 16 && part == OfAll)))
        {
            return null;
        }

        if (BothFrom(product) is (var left, var right))
        {
            return IsLess(left) ? (left.Named("mull"), [Halves(code, left, type), Halves(code, right, type)]) : null;
        }

        // A constant whose numbers have no more than half of the bits. Of an upper half it is the upper half of one as well
        var (other, constant) = product.Operands[0] is Constant ? (product.Operands[1], product.Operands[0]) : (product.Operands[0], product.Operands[1]);
        if (VectorIdioms.NumbersOf(constant) is not { } numbers || WidenedFrom(other, product) is not { } one || !IsLess(one) || !Array.TrueForAll(numbers, number => one.IsSigned
            ? (short)number == (sbyte)number
            : number >> bits == 0))
        {
            return null;
        }

        var half = Aggregates.VectorOf(FunctionLowering.IntegerOf(bits), one.Part == OfUpper ? 2 * numbers.Length : numbers.Length);
        var narrow = new ConstantAggregate
        {
            Type = half,
            Elements = [.. Enumerable.Range(0, half.Count).Select(i => new ConstantInt { Type = half.Element, Value = numbers[i % numbers.Length] & ((1UL << bits) - 1) })],
        };
        return (one.Named("mull"), [Halves(code, one, type), narrow]);

        bool IsLess(Widened widened) => bits == 8 || !widened.IsSigned;
    }

    /// <summary>A sum of two products that is added to a number (a constant is one instruction to copy, and nothing is gained).</summary>
    private CallInst? WithSumOfProducts(List<Instruction> code, VectorType type, Value other, Value value) =>
        other is not Constant && _uses[value] == 1 && value is CallInst { IntrinsicName: { } intrinsic, Operands: { Length: 4 } factors } &&
        FunctionCompiler.BaseName(intrinsic) is VectorIdioms.SumOfProducts or VectorIdioms.UpperSumOfProducts
            ? Call(code, FunctionCompiler.BaseName(intrinsic), type, [other, .. factors])
            : null;

    // ---- Higher halves of products with a constant ----

    /// <summary>
    /// The value and the constants of a higher half of products with a sign that <see cref="VectorIdioms"/> has made, if none of
    /// the constants is the least number: only that one times itself is too far for twice the product.
    /// </summary>
    private static (Value Value, Value Constant, ulong[] Numbers)? HighOf(Value value) =>
        value is CallInst { IntrinsicName: { } intrinsic, Operands: [var left, var right], Type: VectorType { Element: IntType { Bits: 16 } } type } && SizeOf(type) <= 16 &&
        FunctionCompiler.BaseName(intrinsic) == VectorIdioms.SignedHigh && (left is Constant ? (right, left) : (left, right)) is var (factor, constant) &&
        VectorIdioms.NumbersOf(constant) is { } numbers && Array.TrueForAll(numbers, static number => (ushort)number != 0x8000)
            ? (factor, constant, numbers)
            : null;

    private CallInst? HighByConstant(List<Instruction> code, VectorType type, Instruction call)
    {
        if (HighOf(call) is not (var value, var constant, var numbers))
        {
            return null;
        }

        return Array.TrueForAll(numbers, static number => (number & 1) == 0)
            ? Call(code, HighByTwice, type, value, HalfOf(numbers, type, 0), constant)
            : Call(code, HighOfOthers, type, value, constant);
    }

    private CallInst? HighOfNoMoreThanFour(List<Instruction> code, VectorType type, Instruction instruction) =>
        type is { Count: <= 4, Element: IntType { Bits: 16 } } && instruction is CallInst { IntrinsicName: { } intrinsic } call &&
        FunctionCompiler.BaseName(intrinsic) is (VectorIdioms.SignedHigh or VectorIdioms.UnsignedHigh) and var name
            ? Call(code, HighOfFour + name, type, call.Operands)
            : null;

    /// <summary>One that the value itself is added to or taken from: of a constant that is 65536 more or less than what is even.</summary>
    private CallInst? HighWithValue(List<Instruction> code, VectorType type, Value left, Value right, bool isAdded)
    {
        // (the products come first in a difference)
        var (high, other) = isAdded ? (right, left) : (left, right);
        return _uses[high] == 1 && HighOf(high) is (var value, var constant, var numbers) && ReferenceEquals(value, other) &&
            Array.TrueForAll(numbers, number => (number & 1) == 0 && (isAdded ? (short)number < 0 : (short)number > 0))
            ? Call(code, HighByTwice + (isAdded ? ".add" : ".sub"), type, value, HalfOf(numbers, type, isAdded ? 0x10000 : -0x10000), constant)
            : null;
    }

    private static ConstantAggregate HalfOf(ulong[] numbers, VectorType type, int more) => new()
    {
        Type = type,
        Elements = [.. numbers.Select(number => new ConstantInt { Type = type.Element, Value = (ushort)(((short)number + more) / 2) })],
    };

    /// <summary>One of numbers that are not even, which is half of the higher half of twice the product, added to others.</summary>
    private CallInst? WithHigh(List<Instruction> code, VectorType type, Value other, Value value) =>
        other is not Constant && _uses[value] == 1 && HighOf(value) is (var factor, var constant, var numbers) && Array.Exists(numbers, static number => (number & 1) != 0)
            ? Call(code, HighOfOthers + ".add", type, other, factor, constant)
            : null;

    // ---- Pairs and shifts ----

    /// <summary>Sums of two elements that follow each other, which are added to others.</summary>
    private CallInst? WithPairs(List<Instruction> code, VectorType type, Value other, Value value) =>
        CallOf(value) is ({ Operands: [var pairs] }, ("saddlp" or "uaddlp") and var name) ? Call(code, Neon + (name[0] == 's' ? "sadalp" : "uadalp"), type, other, pairs) : null;

    /// <summary>Elements shifted to the right by a constant, which are added to others.</summary>
    private CallInst? WithShifted(List<Instruction> code, VectorType type, Value other, Value value) =>
        SizeOf(type) <= 16 && FunctionCompiler.ElementBits(type.Element) >= 16 && other is not Constant && _uses[value] == 1 && ShiftOf(value) is { IsRounded: false } shift
            ? Call(code, Neon + (shift.IsSigned ? "ssra" : "usra"), type, other, shift.Value, CountOf(shift.By))
            : null;

    /// <summary>
    /// Elements shifted to the right by a constant, of one vector or of two, and cut to half of their bits (by a shuffle:
    /// <see cref="ShuffleCombining"/> has made one of it) or limited to what those can be.
    /// </summary>
    private CallInst? ShiftedAndCut(List<Instruction> code, VectorType type, Instruction cut)
    {
        var (kind, values) = cut switch
        {
            CallInst { IntrinsicName: { } name } => (FunctionCompiler.BaseName(name) switch
            {
                VectorIdioms.SignedNarrow => "sq{0}n",
                VectorIdioms.UnsignedNarrow => "uq{0}n",
                VectorIdioms.UnsignedOfSigned => "sq{0}un",
                _ => null,
            }, cut.Operands),
            ShuffleVectorInst shuffle => ("{0}n", CutBy(shuffle)),
            _ => (null, null),
        };

        // (of two vectors the instruction takes all of both registers: each has to be one of 128 bits)
        if (kind is null || values is null || SizeOf(type) > 16 || values[0].Type.Size > 16 || (values.Length > 1 && ShuffleCombining.SizeOf(values[0].Type) != 16) || !Array.TrueForAll(values, value => _uses[value] == 1) ||
            ShiftOf(values[0]) is not { } shift || FunctionCompiler.ElementBits(((VectorType)shift.Value.Type).Element) != 2 * FunctionCompiler.ElementBits(type.Element))
        {
            return null;
        }

        // (of bits that are only cut it is no matter whether the shift is one with the sign)
        if (shift.By > FunctionCompiler.ElementBits(type.Element) || (cut is CallInst && shift.IsSigned != (kind[0] == 's')))
        {
            return null;
        }

        var shifted = new Value[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (ShiftOf(values[i]) is not { } other || other with { Value = shift.Value } != shift)
            {
                return null;
            }

            shifted[i] = other.Value;
        }

        return Call(code, Neon + string.Format(null, kind, shift.IsRounded ? "rshr" : "shr"), type, [.. shifted, CountOf(shift.By)]);
    }

    /// <summary>The one or two vectors whose elements a shuffle cuts to the lower half of their bits, or null.</summary>
    private Value[]? CutBy(ShuffleVectorInst shuffle)
    {
        int count = ((VectorType)shuffle.Operands[0].Type).Count;
        bool isOfBoth = Array.Exists(shuffle.Mask, place => place >= count);
        if (!Array.TrueForAll([.. shuffle.Mask.Index()], each => each.Item < 0 || each.Item == 2 * each.Index) || (isOfBoth && shuffle.Mask.Length != count))
        {
            return null;
        }

        var values = new Value[isOfBoth ? 2 : 1];
        for (int i = 0; i < values.Length; i++)
        {
            if (shuffle.Operands[i] is not Instruction { Op: Opcode.BitCast, Operands: [{ Type: VectorType { Element: IntType } } same] } cast || _uses[cast] != 1)
            {
                return null;
            }

            values[i] = same;
        }

        return values;
    }

    /// <summary>One of NEON's instructions, by its name, that something was made or replaced by and that is taken once.</summary>
    private (CallInst Call, string Name)? CallOf(Value value) =>
        _uses.GetValueOrDefault(value) == 1 && Now(value) is CallInst { IntrinsicName: { } intrinsic } call && FunctionCompiler.BaseName(intrinsic) is var name &&
        name.StartsWith(Neon, StringComparison.Ordinal)
            ? (call, name[Neon.Length..])
            : null;

    /// <summary>What is shifted to the right by a constant that is not zero.</summary>
    private readonly record struct Shift(Value Value, int By, bool IsSigned, bool IsRounded);

    private Shift? ShiftOf(Value value)
    {
        if (value is Instruction { Op: Opcode.LShr or Opcode.AShr, Operands: [var shifted, var by] } shift && FunctionCompiler.SplatConstant(by) is > 0 and var places &&
            places < (ulong)FunctionCompiler.ElementBits(((VectorType)value.Type).Element))
        {
            return new Shift(shifted, (int)places, shift.Op == Opcode.AShr, IsRounded: false);
        }

        return CallOf(value) is ({ Operands: [var rounded, ConstantInt count] }, ("srshr" or "urshr") and var name)
            ? new Shift(rounded, (int)count.ZExtValue, name[0] == 's', IsRounded: true)
            : null;
    }

    private static ConstantInt CountOf(int places) => new() { Type = FunctionLowering.IntegerOf(8), Value = (uint)places };

    private static int SizeOf(VectorType type) => type.Count * FunctionCompiler.ElementBits(type.Element) / 8;
}
