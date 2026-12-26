using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds two or three operations on vectors that Arm64 has one instruction for, before a function is compiled: elements
/// that are widened to be added or multiplied, and products that are added to something. LLVM's back end finds these; the
/// JIT compiles each step by itself.
/// </summary>
/// <remarks>
/// <para>What is found becomes a call of an intrinsic that only the function compiler knows, and that one of a method of the
/// runtime. A processor of x64 has no such instruction, and the method does the same steps there as the IR said: this
/// is for Arm64 only, and is to change nothing for x64.</para>
/// <para>This is the last of the passes on vectors: what x64 has something for is found before.</para>
/// </remarks>
internal sealed class FusedOperations : FunctionRewriting
{
    /// <summary>What there is, by the name of AArch64: the method that does it and whether its elements have a sign.</summary>
    private static readonly Dictionary<string, (string Method, bool IsSigned)> s_methods = [];

    /// <summary>The ends of the names: of the first halves of 128 bits, of the last ones, and of all to 256 bits.</summary>
    private const string OfUpper = "2", OfAll = ".all";

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);

    static FusedOperations()
    {
        Add("addw", "VectorAddWidened", sameName: true);
        Add("addl", "VectorAddBothWidened");
        Add("subl", "VectorSubtractBothWidened");
        Add("mull", "VectorMultiplyWidened");
        Add("mlal", "VectorMultiplyWidened{0}AndAdd", sameName: true);
        Add("mlsl", "VectorMultiplyWidened{0}AndSubtract", sameName: true);
        s_methods[VectorIdioms.Prefix + "umla"] = ("VectorMultiplyAndAdd", false);
        s_methods[VectorIdioms.Prefix + "umls"] = ("VectorMultiplyAndSubtract", false);

        // (where a method takes a vector of 256 bits as well, that one is another of the same name)
        static void Add(string name, string method, bool sameName = false)
        {
            foreach (bool isSigned in (ReadOnlySpan<bool>)[false, true])
            {
                string start = VectorIdioms.Prefix + "fused." + (isSigned ? "s" : "u") + name;
                s_methods[start] = (Named(""), isSigned);
                s_methods[start + OfUpper] = (Named("Upper"), isSigned);
                s_methods[start + OfAll] = (Named(sameName ? "" : "256"), isSigned);
            }

            string Named(string part) => method.Contains("{0}", StringComparison.Ordinal) ? string.Format(null, method, part) : method + part;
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
        }
    }

    /// <summary>The method of the runtime for one of these, or null for any other intrinsic.</summary>
    public static (string Method, bool IsSigned)? MethodOf(string intrinsic) => s_methods.TryGetValue(intrinsic, out var method) ? method : null;

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => i.Op is Opcode.Add or Opcode.Sub or Opcode.Mul && i.Type is VectorType)))
        {
            var fused = new FusedOperations(function);
            fused.ReplaceEach(fused.Replace);
        }
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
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
                WithWidened(code, type, instruction, left, right) ?? WithWidened(code, type, instruction, right, left),
            { Op: Opcode.Sub, Operands: [var left, var right] } =>
                WithProduct(code, type, left, right, "mls") ?? BothWidened(code, type, instruction, "subl"),
            { Op: Opcode.Mul } => ProductOf(code, instruction) is (var name, var factors) ? Call(code, name, type, factors) : null,
            _ => null,
        };
    }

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
        WidenedFrom(value, sum) is { } widened ? Call(code, widened.Named("addw"), type, other, Halves(code, widened, type)) : null;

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

    private static int SizeOf(VectorType type) => type.Count * FunctionCompiler.ElementBits(type.Element) / 8;
}
