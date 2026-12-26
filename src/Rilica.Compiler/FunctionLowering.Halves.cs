using Rilica.IR;

namespace Rilica.Compiler;

/// <remarks>
/// <para>Floating point of 16 bits (<c>half</c>: C's <c>_Float16</c> and <c>__fp16</c>). Neither CIL nor the vectors of .NET have
/// such numbers, so one is its bits, which are loaded, stored, selected and shuffled like an integer's. What is computed of
/// them is computed of floats and rounded, as LLVM's back ends do for a processor without the instructions.</para>
/// <para>That is exact for one operation: a float has more than twice the digits, so that a sum, a difference, a product, a
/// quotient or a square root that is rounded to a float and then to a half is the half next to the exact result. It is so for
/// every operation by itself, which is why a sum of three is rounded twice here, too. A product and a sum that are rounded once
/// (<c>fma</c>) need more digits than a float has, and none that a double has not.</para>
/// </remarks>
internal sealed partial class FunctionLowering
{
    private static bool IsHalf(IRType type) => (type is VectorType { Element: var element } ? element : type) is FloatType { Bits: 16 };

    /// <summary>
    /// Has a function compute with floats where it does with halves. It is done before the function is lowered: vectors of floats
    /// are twice as wide, and may have to be taken apart where those of halves are not.
    /// </summary>
    private sealed class HalfPromotion : FunctionRewriting
    {
        private const int Sign = 0x8000;

        private static readonly FloatType s_half = new() { Bits = 16, Size = 2, StoreSize = 2, Align = 2 };
        private static readonly FloatType s_single = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
        private static readonly FloatType s_double = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };

        /// <summary>The intrinsics that give of floats, once that is rounded, what they give of halves.</summary>
        private static readonly HashSet<string> s_byWayOfFloats =
        [
            "sqrt", "floor", "ceil", "trunc", "rint", "nearbyint", "round", "roundeven", "canonicalize",
            "minnum", "maxnum", "minimum", "maximum", "minimumnum", "maximumnum",
            "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "sinh", "cosh", "tanh",
            "exp", "exp2", "exp10", "log", "log2", "log10", "pow", "powi", "ldexp",
            "lrint", "llrint", "lround", "llround",
            "vector.reduce.fmax", "vector.reduce.fmin", "vector.reduce.fmaximum", "vector.reduce.fminimum",
        ];

        /// <summary>The same of those for the vectors of AArch64.</summary>
        private static readonly HashSet<string> s_neonByWayOfFloats =
        [
            "fmax", "fmin", "fmaxnm", "fminnm", "fabd", "fmulx", "frecpe", "frsqrte",
            "faddp", "fmaxp", "fminp", "fmaxnmp", "fminnmp", "fmaxv", "fminv", "fmaxnmv", "fminnmv",
        ];

        private readonly FunctionLowering _lowering;

        // The floats that halves of the block that is looked at are, each made once
        private readonly Dictionary<(Value Half, int Bits), Value> _extended = [];
        private BasicBlock? _block;

        private HalfPromotion(FunctionLowering lowering) : base(lowering._function) => _lowering = lowering;

        public static void Run(FunctionLowering lowering)
        {
            // (few functions have any)
            var promotion = new HalfPromotion(lowering);
            if (promotion.Instructions.Any(IsOfHalves))
            {
                promotion.ReplaceEach(promotion.Replace);
            }
        }

        private static bool IsOfHalves(Instruction instruction) =>
            IsHalf(instruction.Type) || Array.Exists(instruction.Operands, static operand => IsHalf(operand.Type)) ||
            instruction is CallInst { IntrinsicName: { } name } && IsConversionOfBits(FunctionCompiler.BaseName(name));

        /// <summary>
        /// The conversions that have a half as an integer: what clang makes of <c>__fp16</c> for a processor that has no such
        /// numbers, and of <c>vcvt_f32_f16</c>.
        /// </summary>
        private static bool IsConversionOfBits(string operation) =>
            operation is "convert.from.fp16" or "convert.to.fp16" or "aarch64.neon.vcvthf2fp" or "aarch64.neon.vcvtfp2hf";

        private Value? Replace(Instruction instruction, List<Instruction> code)
        {
            if (!IsOfHalves(instruction))
            {
                return null;
            }

            if (instruction.Parent != _block)
            {
                _block = instruction.Parent;
                _extended.Clear();
            }

            var on = new Computation(_lowering, instruction, code);
            if (instruction is CallInst { IntrinsicName: { } name } call && name.StartsWith(ConstrainedPrefix, StringComparison.Ordinal))
            {
                var plain = _lowering.LowerConstrained(call, name[ConstrainedPrefix.Length..]);
                return Promoted(on, plain) ?? Append(code, plain);
            }

            return Promoted(on, instruction);
        }

        /// <summary>What stands for an instruction, or null where it stays.</summary>
        private Value? Promoted(Computation on, Instruction instruction)
        {
            var type = instruction.Type;
            var operands = instruction.Operands;
            switch (instruction)
            {
                case { Op: Opcode.FAdd or Opcode.FSub or Opcode.FMul or Opcode.FDiv or Opcode.FRem }:
                    return Computed(on, instruction.Op, operands[0], operands[1]);

                case { Op: Opcode.FNeg }:
                    return on.Copied(on.Do(Opcode.Xor, on.Bits(operands[0]), Bits(on, operands[0], Sign)), type);

                case FCmpInst compare:
                    return on.Compare(compare.Predicate, Extended(on, operands[0]), Extended(on, operands[1]));

                // To a float it is the runtime's. That is exact, and so is a float as any longer number
                case { Op: Opcode.FPExt }:
                    return BitsOf(type) == 32 ? null : on.Cast(Opcode.FPExt, Extended(on, operands[0]), type);

                // So it is from one, and from a number by itself
                case { Op: Opcode.FPTrunc }:
                    return type is VectorType && BitsOf(operands[0].Type) == 64 ? Rounded(on, operands[0], type) : null;

                case { Op: Opcode.FPToSI or Opcode.FPToUI }:
                    return on.Cast(instruction.Op, Extended(on, operands[0]), type);

                // (an integer that a float is not exactly is more than a half can be)
                case { Op: Opcode.SIToFP or Opcode.UIToFP }:
                    return Rounded(on, on.Cast(instruction.Op, operands[0], As(type, s_single)), type);

                case CallInst { IntrinsicName: { } name } when !FunctionCompiler.IsIgnoredIntrinsic(name):
                    return OfIntrinsic(on, name, FunctionCompiler.BaseName(name), type, operands);

                default:
                    return null;
            }
        }

        private Value? OfIntrinsic(Computation on, string name, string operation, IRType type, Value[] operands)
        {
            var first = operands[0];
            switch (operation)
            {
                case "fabs":
                    return on.Copied(on.Do(Opcode.And, on.Bits(first), Bits(on, first, Sign - 1)), type);

                case "copysign":
                    return on.Copied(
                        on.Do(
                            Opcode.Or,
                            on.Do(Opcode.And, on.Bits(first), Bits(on, first, Sign - 1)),
                            on.Do(Opcode.And, on.Bits(operands[1]), Bits(on, first, Sign))),
                        type);

                // A double has all digits of the product. Of the sum it has all as well, but where the product is so much less than
                // the third number that it says only on which side of it the sum is, which is then that number
                case "fma":
                    return Rounded(
                        on,
                        on.Do(Opcode.FAdd, on.Do(Opcode.FMul, Extended(on, first, 64), Extended(on, operands[1], 64)), Extended(on, operands[2], 64)),
                        type);

                // (which may be rounded once and is rounded twice, as of floats)
                case "fmuladd":
                    return Computed(on, Opcode.FAdd, Computed(on, Opcode.FMul, first, operands[1]), operands[2]);

                case "fptosi.sat" or "fptoui.sat":
                    return ToIntegers(on, operation, isSigned: operation == "fptosi.sat", type, operands);

                // In the order of the elements, each sum rounded
                case "vector.reduce.fadd" or "vector.reduce.fmul":
                {
                    var made = first;
                    for (int i = 0; i < CountOf(operands[1]); i++)
                    {
                        made = Computed(on, operation == "vector.reduce.fadd" ? Opcode.FAdd : Opcode.FMul, made, on.ElementOf(operands[1], i));
                    }

                    return made;
                }

                case "convert.from.fp16" or "aarch64.neon.vcvthf2fp":
                {
                    var single = on.Cast(Opcode.FPExt, on.Copied(first, As(first.Type, s_half)), As(type, s_single));
                    return BitsOf(type) == 32 ? single : on.Cast(Opcode.FPExt, single, type);
                }

                case "convert.to.fp16" or "aarch64.neon.vcvtfp2hf":
                    return on.Copied(on.Cast(Opcode.FPTrunc, first, As(type, s_half)), type);

                case var _ when s_byWayOfFloats.Contains(operation):
                    return ByWayOf(on, operation, 32, type, operands);

                case var _ when IsNeon(name):
                    return OfNeon(on, name, operation, type, operands);

                // (its kinds are those of its own size)
                case "is.fpclass":
                    return null;

                default:
                    throw new CompileException($"the intrinsic '{name}' is not supported");
            }
        }

        /// <summary>One of the intrinsics for the vectors of AArch64, which its extension for halves has for them.</summary>
        private Value? OfNeon(Computation on, string name, string operation, IRType type, Value[] operands)
        {
            string instruction = operation["aarch64.neon.".Length..];
            switch (instruction)
            {
                case var _ when s_neonByWayOfFloats.Contains(instruction):
                    return ByWayOf(on, operation, 32, type, operands);

                // A step is rounded once: a double has all digits of it
                case "frecps" or "frsqrts":
                    return ByWayOf(on, operation, 64, type, operands);

                case "frecpx":
                {
                    var number = Extended(on, operands[0]);
                    return on.Select(on.Compare(FloatPredicate.Uno, number, number), Rounded(on, number, type), OppositeExponent(on, operands[0]));
                }

                case "facge" or "facgt" when BitsOf(type) == 16:
                    return on.Cast(Opcode.Trunc, ByWayOf(on, operation, 32, WithBits(type, 32), operands), type);
                case "facge" or "facgt":
                    return ByWayOf(on, operation, 32, type, operands);

                case "fcvtzs" or "fcvtns" or "fcvtas" or "fcvtms" or "fcvtps":
                    return ToIntegers(on, operation, isSigned: true, type, operands);
                case "fcvtzu" or "fcvtnu" or "fcvtau" or "fcvtmu" or "fcvtpu":
                    return ToIntegers(on, operation, isSigned: false, type, operands);

                // One half and an integer with digits after the point: Arm describes the functions of <arm_neon.h> by the
                // instructions for 16 bits, also those with a longer integer, and clang uses them for this. Of such an integer
                // the lower 16 bits are taken. One that is given has the limits of 16, and zeros above, also if it is negative:
                // that is what the instruction leaves in the register
                case "vcvtfxs2fp" or "vcvtfxu2fp":
                    return ByWayOf(on, operation, 32, type, [Resized(operands[0], WithBits(operands[0].Type, 16)), operands[1]]);
                case "vcvtfp2fxs" or "vcvtfp2fxu":
                    return Resized(ToIntegers(on, operation, isSigned: instruction[^1] == 's', WithBits(type, 16), operands), type);

                // What moves them does not compute
                case var _ when instruction.StartsWith("ld", StringComparison.Ordinal) || instruction.StartsWith("st", StringComparison.Ordinal):
                    return null;

                default:
                    throw new CompileException($"the intrinsic '{name}' is not supported");
            }

            Value Resized(Value value, IRType to) =>
                BitsOf(value.Type) == BitsOf(to) ? value : on.Cast(BitsOf(value.Type) < BitsOf(to) ? Opcode.ZExt : Opcode.Trunc, value, to);
        }

        // ---- What it is computed with ----

        /// <summary>The type with other numbers as its elements, or as itself.</summary>
        private static IRType As(IRType type, FloatType number) => type is VectorType vector ? Aggregates.VectorOf(number, vector.Count) : number;

        private static FloatType FloatOf(int bits) => bits == 64 ? s_double : s_single;

        /// <summary>A number of 16 bits as all integers that are as many as the halves of a value.</summary>
        private static Value Bits(Computation on, Value of, uint number) => on.Number(WithBits(of.Type, 16), number);

        private Value Computed(Computation on, Opcode op, Value first, Value second) =>
            Rounded(on, on.Do(op, Extended(on, first), Extended(on, second)), first.Type);

        /// <summary>
        /// An intrinsic as it is there for floats or for doubles, by which its halves are extended before it and its result is
        /// rounded after it.
        /// </summary>
        private Value ByWayOf(Computation on, string operation, int bits, IRType type, Value[] operands)
        {
            var extended = Array.ConvertAll(operands, operand => IsHalf(operand.Type) ? Extended(on, operand, bits) : operand);
            var call = At(
                on.At, _lowering.Intrinsic($"llvm.{operation}.{SuffixOf(extended[0].Type)}", IsHalf(type) ? As(type, FloatOf(bits)) : type, extended));

            // (one for the vectors of AArch64 is made of others at once: what it takes may be longer now than any vector of those)
            string name = call.IntrinsicName!;
            var made = IsNeon(name) ? _lowering.ComputeNeon(call, name, extended, on.Code)[0] : Append(on.Code, call);
            return IsHalf(type) ? Rounded(on, made, type) : made;
        }

        /// <summary>
        /// The nearest integers that there are of a width. Of fewer than 32 bits they are the nearest of 32, and then of those: that
        /// is one instruction for all elements of a vector.
        /// </summary>
        private Value ToIntegers(Computation on, string operation, bool isSigned, IRType type, Value[] operands)
        {
            int bits = BitsOf(type);
            if (bits >= 32)
            {
                return ByWayOf(on, operation, 32, type, operands);
            }

            var made = ByWayOf(on, operation, 32, WithBits(type, 32), operands);
            var most = (UInt128.One << (isSigned ? bits - 1 : bits)) - 1;
            made = on.Call(isSigned ? "smin" : "umin", made, on.Number(made.Type, most));
            return on.Cast(Opcode.Trunc, isSigned ? on.Call("smax", made, on.Number(made.Type, ~most)) : made, type);
        }

        /// <summary>The nearest halves to floats or doubles.</summary>
        private static Value Rounded(Computation on, Value value, IRType type)
        {
            // (the nearest half to the nearest float is not the one that is nearest to a double)
            if (type is VectorType && BitsOf(value.Type) == 64)
            {
                value = RoundedToOdd(on, value, As(type, s_single));
            }

            return on.Cast(Opcode.FPTrunc, value, type);
        }

        /// <summary>The floats or doubles that halves are.</summary>
        private Value Extended(Computation on, Value value, int bits = 32)
        {
            var type = As(value.Type, FloatOf(bits));
            switch (value)
            {
                case ConstantZero:
                    return new ConstantZero { Type = type };
                case ConstantUndef { IsPoison: var isPoison }:
                    return new ConstantUndef { Type = type, IsPoison = isPoison };
                case ConstantFloat number:
                    return on.Float(type, number.Value);
                case ConstantAggregate { Elements: var elements }:
                    return new ConstantAggregate { Type = type, Elements = Array.ConvertAll(elements, each => (Constant)Extended(on, each, bits)) };
                case ConstantBytes when value.Type is VectorType vector:
                    return Extended(on, new ConstantAggregate { Type = vector, Elements = Array.ConvertAll(Aggregates.StretchesOf((Constant)value, 1), static each => (Constant)each) }, bits);
            }

            if (!_extended.TryGetValue((value, bits), out var made))
            {
                var single = bits == 32 ? value : Extended(on, value);
                _extended[(value, bits)] = made = on.Cast(Opcode.FPExt, single, type);
            }

            return made;
        }
    }
}
