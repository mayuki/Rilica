using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Finds in the vectors of a function what a processor has an instruction for and the IR has none, before a function is
/// compiled: a product of 16 bits as one of 32, the higher half of one, and elements cut in half that stop at the
/// furthest number there is. LLVM's back ends find these as well, each for its target; the JIT compiles what it is given.
/// </summary>
/// <remarks>
/// What is found becomes a call of an intrinsic that only the function compiler knows (<see cref="IsIdiom"/>), by the name
/// that AArch64 has for it. The elements are integers and the vectors of any number of bits that there is a type for.
/// </remarks>
internal sealed class VectorIdioms : FunctionRewriting
{
    private const string Prefix = "rilica.vector.";

    /// <summary>The higher halves of the products of 16 bits, with a sign and without one.</summary>
    internal const string SignedHigh = Prefix + "smulh", UnsignedHigh = Prefix + "umulh";

    /// <summary>The products of elements of 16 or 32 bits, twice as wide.</summary>
    internal const string SignedProduct = Prefix + "smull", UnsignedProduct = Prefix + "umull";

    /// <summary>
    /// Elements of half the bits, the nearest number there is: with a sign, of such with a sign to one without, and without
    /// one. With two operands the elements of the second come after those of the first.
    /// </summary>
    internal const string SignedNarrow = Prefix + "sqxtn", UnsignedOfSigned = Prefix + "sqxtun", UnsignedNarrow = Prefix + "uqxtn";

    /// <summary>
    /// The higher halves of twice the products of 16 bits, and the same rounded. <see cref="RoundedHighOfOthers"/> is of
    /// numbers that are not both the least there is.
    /// </summary>
    internal const string DoubledHigh = Prefix + "sqdmulh", RoundedHigh = Prefix + "sqrdmulh", RoundedHighOfOthers = Prefix + "pmulhrsw";

    private readonly PointerType _pointer;

    private VectorIdioms(Function function) : base(function) => _pointer = function.Parent.PointerType;

    public static bool IsIdiom(string intrinsic) => intrinsic.StartsWith(Prefix, StringComparison.Ordinal);

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(IsStart)))
        {
            var idioms = new VectorIdioms(function);
            idioms.ReplaceEach(idioms.Replace);
        }

        static bool IsStart(Instruction instruction) =>
            instruction.Type is VectorType &&
            (instruction.Op is Opcode.Mul or Opcode.Trunc || (instruction is CallInst { IntrinsicName: { } name } && IsIdiom(FunctionCompiler.BaseName(name))));
    }

    private Value? Replace(Instruction instruction, List<Instruction> code) => instruction switch
    {
        { Type: not VectorType { Element: IntType { Bits: 8 or 16 or 32 or 64 } } } => null,
        { Op: Opcode.Mul } => Product(code, instruction),
        { Op: Opcode.Trunc } => HighHalf(code, instruction) ?? Narrowed(code, instruction),
        { Op: Opcode.AShr, Operands: [CallInst { Operands: [var left, var right] } call, var by] } when IsCallOf(call, DoubledHigh) =>
            FunctionCompiler.SplatConstant(by) is 1 && (IsAboveLeast(left) || IsAboveLeast(right)) ? Call(code, SignedHigh, (VectorType)call.Type, left, right) : null,
        CallInst { Operands: [var left, var right] } call when IsCallOf(call, DoubledHigh) => ByConstant(code, left, right) ?? ByConstant(code, right, left),
        CallInst { Operands: [var left, var right] } call when IsCallOf(call, RoundedHigh) =>
            IsAboveLeast(left) || IsAboveLeast(right) ? Call(code, RoundedHighOfOthers, (VectorType)call.Type, left, right) : null,
        ShuffleVectorInst shuffle => BothNarrowed(code, shuffle),
        _ => null,
    };

    // ---- Products ----

    /// <summary>A product of numbers that have no more than half of the bits, of those halves.</summary>
    private Value? Product(List<Instruction> code, Instruction product)
    {
        var type = (VectorType)product.Type;
        int bits = FunctionCompiler.ElementBits(type.Element) / 2;
        if (bits is not (16 or 32) || Array.TrueForAll(product.Operands, static operand => operand is Constant))
        {
            return null;
        }

        // Without a sign it is less to do for 16 bits than the product of 32 only where the vector has 128
        foreach (bool isSigned in (ReadOnlySpan<bool>)[true, false])
        {
            if (Array.TrueForAll(product.Operands, operand => IsWithin(operand, bits, isSigned)) && (isSigned || bits == 32 || type.Size <= 16))
            {
                return Call(code, isSigned ? SignedProduct : UnsignedProduct, type, Halves(code, product, bits, isSigned));
            }
        }

        return null;
    }

    /// <summary>The higher half of a product of 16 bits, or some of its bits.</summary>
    private Value? HighHalf(List<Instruction> code, Instruction cut)
    {
        if (cut.Type is not VectorType { Element: IntType { Bits: 16 } } type ||
            cut.Operands[0] is not Instruction { Op: Opcode.LShr or Opcode.AShr, Operands: [Instruction { Op: Opcode.Mul } product, var by] } shift ||
            FunctionCompiler.ElementBits(((VectorType)product.Type).Element) != 32 || FunctionCompiler.SplatConstant(by) is not (>= 16 and < 32 and var places) ||
            Array.TrueForAll(product.Operands, static operand => operand is Constant))
        {
            return null;
        }

        foreach (bool isSigned in (ReadOnlySpan<bool>)[true, false])
        {
            if (!Array.TrueForAll(product.Operands, operand => IsWithin(operand, 16, isSigned)))
            {
                continue;
            }

            // (what is shifted in from above is the sign of 32 bits, which is that of the higher half)
            var high = Call(code, isSigned ? SignedHigh : UnsignedHigh, type, Halves(code, product, 16, isSigned));
            return places == 16
                ? high
                : Append(code, new Instruction { Type = type, Op = shift.Op, Operands = [high, Number(type, places - 16)] });
        }

        return null;
    }

    /// <summary>
    /// The higher half of twice a product with one constant: that of the product with twice the constant, where that is a
    /// number of 16 bits. Else twice the constant is 65536 more or less than one that is, which is the other number once.
    /// </summary>
    private Value? ByConstant(List<Instruction> code, Value value, Value constant)
    {
        if (value is Constant || !IsAboveLeast(constant) || FunctionCompiler.SplatConstant(constant) is not { } number)
        {
            return null;
        }

        var type = (VectorType)value.Type;
        int twice = 2 * (short)number;
        var high = Call(code, SignedHigh, type, value, Number(type, (ushort)twice));
        return twice == (short)twice
            ? high
            : Append(code, new Instruction { Type = type, Op = twice > 0 ? Opcode.Add : Opcode.Sub, Operands = [high, Now(value)] });
    }

    /// <summary>Whether a vector is a constant without the least number of 16 bits.</summary>
    private static bool IsAboveLeast(Value value) => NumbersOf(value) is { } numbers && Array.TrueForAll(numbers, static number => (ushort)number != 0x8000);

    // ---- Elements of half the bits ----

    private Value? Narrowed(List<Instruction> code, Instruction cut)
    {
        if (Limited(cut) is not (var name, var value))
        {
            return null;
        }

        // Those of 32 bits to 16, and those to 8: the first of them can only make a number nearer that is too far for both
        var type = (VectorType)cut.Type;
        if (FunctionCompiler.ElementBits(((VectorType)value.Type).Element) == 4 * FunctionCompiler.ElementBits(type.Element))
        {
            value = Call(code, name == UnsignedNarrow ? name : SignedNarrow, Aggregates.VectorOf(FunctionLowering.IntegerOf(16), type.Count), value);
        }

        return Call(code, name, type, value);
    }

    /// <summary>Two vectors of 128 bits cut in half and put after each other.</summary>
    private Value? BothNarrowed(List<Instruction> code, ShuffleVectorInst shuffle)
    {
        if (shuffle.Type.Size != 16 || shuffle.Operands is not [Instruction { Op: Opcode.Trunc } first, Instruction { Op: Opcode.Trunc } second] ||
            shuffle.Mask.Where(static (place, i) => place >= 0 && place != i).Any() ||
            shuffle.Mask.Length != 2 * ((VectorType)first.Type).Count ||
            Limited(first) is not (var name, var one) || Limited(second) is not (var other, var two) || name != other || one.Type.Size != 16 || two.Type.Size != 16)
        {
            return null;
        }

        return Call(code, name, (VectorType)shuffle.Type, one, two);
    }

    /// <summary>What an instruction that cuts elements does where they are limited first to what the narrower ones can be.</summary>
    private static (string Name, Value Value)? Limited(Instruction cut)
    {
        int bits = FunctionCompiler.ElementBits(((VectorType)cut.Type).Element), from = FunctionCompiler.ElementBits(((VectorType)cut.Operands[0].Type).Element);
        if (bits < 8 || from is not (16 or 32))
        {
            return null;
        }

        ulong mask = (1UL << from) - 1, most = (1UL << bits) - 1, mostSigned = most >> 1, leastSigned = ~mostSigned & mask;
        return cut.Operands[0] switch
        {
            CallInst outer when Limit(outer, "smin") is (var inner, var high) && Limit(inner, "smax") is (var value, var low) => Of(low, high, value),
            CallInst outer when Limit(outer, "smax") is (var inner, var low) && Limit(inner, "smin") is (var value, var high) => Of(low, high, value),
            CallInst outer when Limit(outer, "umin") is (var inner, var high) && high == most =>
                Limit(inner, "smax") is (var value, 0) ? (UnsignedOfSigned, value) : (UnsignedNarrow, inner),
            _ => null,
        };

        (string, Value)? Of(ulong low, ulong high, Value value) =>
            low == 0 && high == most ? (UnsignedOfSigned, value) : low == leastSigned && high == mostSigned ? (SignedNarrow, value) : null;

        static (Value Value, ulong By)? Limit(Value value, string name) =>
            value is CallInst { IntrinsicName: { } intrinsic, Operands: [var of, var by] } && FunctionCompiler.BaseName(intrinsic) == name &&
            FunctionCompiler.SplatConstant(by) is { } limit
                ? (of, limit)
                : null;
    }

    // ---- What the elements can be ----

    /// <summary>Whether the elements are numbers of so many bits, with a sign or without one, that were widened or are constants.</summary>
    private static bool IsWithin(Value value, int bits, bool isSigned)
    {
        if (NumbersOf(value) is { } numbers)
        {
            int size = FunctionCompiler.ElementBits(((VectorType)value.Type).Element);
            return Array.TrueForAll(numbers, number =>
                isSigned ? (long)(number << (64 - size)) >> (64 - size) is var signed && signed == (signed << (64 - bits)) >> (64 - bits) : number >> bits == 0);
        }

        return value is Instruction { Op: Opcode.SExt or Opcode.ZExt, Operands: [{ Type: VectorType { Element: IntType { Bits: > 1 and var from } } }] } widened &&
            (widened.Op == Opcode.SExt ? isSigned && from <= bits : from < bits || (from == bits && !isSigned));
    }

    /// <summary>The operands of a product as numbers of so many bits, which they are within.</summary>
    private Value[] Halves(List<Instruction> code, Instruction product, int bits, bool isSigned) => Array.ConvertAll(product.Operands, operand =>
    {
        var type = Aggregates.VectorOf(FunctionLowering.IntegerOf(bits), ((VectorType)product.Type).Count);
        if (NumbersOf(operand) is { } numbers)
        {
            return new ConstantAggregate
            {
                Type = type,
                Elements = Array.ConvertAll(numbers, number => (Constant)new ConstantInt { Type = type.Element, Value = number & ((1UL << bits) - 1) }),
            };
        }

        var widened = (Instruction)operand;
        var narrow = widened.Operands[0];
        return FunctionCompiler.ElementBits(((VectorType)narrow.Type).Element) == bits
            ? Now(narrow)
            : Append(code, new Instruction { Type = type, Op = widened.Op, Operands = [Now(narrow)] });
    });

    /// <summary>The elements of a constant vector of integers of up to 64 bits, or null for any other value.</summary>
    private static ulong[]? NumbersOf(Value value)
    {
        if (value.Type is not VectorType { Element: IntType { Bits: var bits }, Count: var count } || bits is not (8 or 16 or 32 or 64))
        {
            return null;
        }

        switch (value)
        {
            case ConstantZero:
                return new ulong[count];

            // (what is not defined may be zero)
            case ConstantAggregate { Elements: var elements } when Array.TrueForAll(elements, static element => element is ConstantInt or ConstantUndef or ConstantZero):
                return Array.ConvertAll(elements, static element => (element as ConstantInt)?.ZExtValue ?? 0);

            case ConstantBytes { Data: var data }:
            {
                int size = bits / 8;
                var numbers = new ulong[count];
                for (int i = 0; i < data.Length; i++)
                {
                    numbers[i / size] |= (ulong)data[i] << (8 * (i % size));
                }

                return numbers;
            }

            default:
                return null;
        }
    }

    private static ConstantAggregate Number(VectorType type, ulong number) => new()
    {
        Type = type,
        Elements = [.. Enumerable.Repeat(new ConstantInt { Type = type.Element, Value = number }, type.Count)],
    };

    private static bool IsCallOf(CallInst call, string name) => call.IntrinsicName is { } intrinsic && FunctionCompiler.BaseName(intrinsic) == name;

    private CallInst Call(List<Instruction> code, string name, VectorType type, params Value[] operands)
    {
        operands = Array.ConvertAll(operands, Now);
        var signature = new FunctionType { Return = type, Params = Array.ConvertAll(operands, static operand => operand.Type) };
        return Append(code, new CallInst
        {
            Type = type,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function
            {
                Type = _pointer,
                Name = $"llvm.{name}.v{type.Count}i{FunctionCompiler.ElementBits(type.Element)}",
                FunctionType = signature,
                Linkage = Linkage.External,
            },
            Operands = operands,
        });
    }
}
