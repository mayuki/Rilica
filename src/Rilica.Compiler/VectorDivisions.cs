using System.Diagnostics.CodeAnalysis;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Divisions of all elements of a vector by one constant, before a function is compiled: as a product of which the higher half
/// is kept. No processor divides vectors of integers, so a back end does it like this, and clang leaves it to that. Without it
/// the runtime would divide one element after the other.
/// </summary>
/// <remarks>
/// <para>A number <c>x</c> of <c>n</c> bits divided by <c>d</c> is <c>x * m >> (n + s)</c>, where <c>m</c> is the least number above
/// <c>2^(n + s) / d</c>. That is too much by <c>x * e / d / 2^(n + s)</c>, if <c>m * d</c> is <c>2^(n + s) + e</c>: too little to come
/// to the next whole number while <c>x * e</c> is no more than <c>2^(n + s)</c>. The least <c>s</c> is taken for which that holds
/// for every <c>x</c> (Granlund and Montgomery, "Division by Invariant Integers using Multiplication").</para>
/// <para>Bytes are divided as numbers of 16 bits: up to eight widened, more as the even ones and the odd ones, which stay where
/// they are in the vector.</para>
/// </remarks>
internal sealed class VectorDivisions : FunctionRewriting
{
    private VectorDivisions(Function function) : base(function)
    {
    }

    public static void Run(Function function)
    {
        var divisions = new VectorDivisions(function);
        divisions.ReplaceEach((instruction, code) =>
            IsByOneConstant(instruction, out var type, out ulong by) ? divisions.Divide(code, instruction, type, by) : null);
    }

    /// <summary>Whether an instruction divides all elements of a vector by one number that this knows a product for.</summary>
    public static bool IsByOneConstant(Instruction instruction, [NotNullWhen(true)] out VectorType? type, out ulong by)
    {
        type = instruction.Type as VectorType;
        by = 0;
        if (instruction.Op is Opcode.UDiv or Opcode.SDiv or Opcode.URem or Opcode.SRem && type is { Element: IntType { Bits: 8 or 16 or 32 } } &&
            (type.Element.IntegerBits != 8 || type.Count <= 8 || type.Count % 2 == 0) && FunctionCompiler.SplatConstant(instruction.Operands[1]) is { } constant and not 0)
        {
            by = constant;
            return true;
        }

        return false;
    }

    private Value Divide(List<Instruction> code, Instruction division, VectorType type, ulong by)
    {
        bool isSigned = division.Op is Opcode.SDiv or Opcode.SRem, isRemainder = division.Op is Opcode.URem or Opcode.SRem;
        int bits = type.Element.IntegerBits;
        long divisor = isSigned ? (long)(by << (64 - bits)) >> (64 - bits) : (long)by;
        var value = Now(division.Operands[0]);
        if (bits != 8)
        {
            return Of(value, type);
        }

        if (type.Count <= 8)
        {
            var wide = Aggregates.VectorOf(FunctionLowering.IntegerOf(16), type.Count);
            var widened = Append(code, new Instruction { Type = wide, Op = isSigned ? Opcode.SExt : Opcode.ZExt, Operands = [value] });
            return Append(code, new Instruction { Type = type, Op = Opcode.Trunc, Operands = [Of(widened, wide)] });
        }

        // The even bytes are the lower halves of 16 bits, and the odd ones the upper halves
        var pairs = Aggregates.VectorOf(FunctionLowering.IntegerOf(16), type.Count / 2);
        var both = Append(code, new Instruction { Type = pairs, Op = Opcode.BitCast, Operands = [value] });
        var shift = isSigned ? Opcode.AShr : Opcode.LShr;
        var even = Of(isSigned ? Do(shift, Do(Opcode.Shl, both, 8), 8) : Do(Opcode.And, both, 0xFF), pairs);
        var odd = Of(Do(shift, both, 8), pairs);
        return Append(code, new Instruction
        {
            Type = type,
            Op = Opcode.BitCast,
            Operands = [With(Opcode.Or, isSigned ? Do(Opcode.And, even, 0xFF) : even, Do(Opcode.Shl, odd, 8))],
        });

        Value Of(Value number, VectorType its)
        {
            var quotient = isSigned ? SignedQuotient(code, number, its, divisor, bits) : UnsignedQuotient(code, number, its, by, bits);
            return !isRemainder ? quotient : Append(code, new Instruction { Type = its, Op = Opcode.Sub, Operands = [number, Times(quotient)] });
        }

        Value Times(Value quotient) => long.IsPow2(divisor)
            ? Shifted(code, Opcode.Shl, quotient, long.TrailingZeroCount(divisor))
            : Append(code, new Instruction { Type = quotient.Type, Op = Opcode.Mul, Operands = [quotient, Number((VectorType)quotient.Type, Cut(quotient, divisor))] });

        Instruction Do(Opcode op, Value left, ulong right) => With(op, left, Number(pairs, right));

        Instruction With(Opcode op, Value left, Value right) => Append(code, new Instruction { Type = pairs, Op = op, Operands = [left, right] });
    }

    /// <summary>The quotients of elements that are numbers without a sign of so many bits, or fewer than they have.</summary>
    private Value UnsignedQuotient(List<Instruction> code, Value value, VectorType type, ulong by, int bits)
    {
        int size = type.Element.IntegerBits, zeros = (int)ulong.TrailingZeroCount(by);
        if (ulong.IsPow2(by))
        {
            return Shifted(code, Opcode.LShr, value, zeros);
        }

        var (factor, places) = Factor(by, size, bits);
        if (factor >> size == 0)
        {
            return Shifted(code, Opcode.LShr, High(code, VectorIdioms.UnsignedHigh, value, type, factor), places);
        }

        // One bit too many. A number that is even leaves one bit less to divide by the half of it
        if (zeros != 0)
        {
            (factor, places) = Factor(by >> zeros, size, bits - zeros);
            return Shifted(code, Opcode.LShr, High(code, VectorIdioms.UnsignedHigh, Shifted(code, Opcode.LShr, value, zeros), type, factor), places);
        }

        // Else the number itself is added for that bit: half of what it is more than the product, since the sum has a bit more too
        var high = High(code, VectorIdioms.UnsignedHigh, value, type, factor - (1UL << size));
        var half = Shifted(code, Opcode.LShr, Append(code, new Instruction { Type = type, Op = Opcode.Sub, Operands = [value, high] }), 1);
        return Shifted(code, Opcode.LShr, Append(code, new Instruction { Type = type, Op = Opcode.Add, Operands = [half, high] }), places - 1);
    }

    private Value SignedQuotient(List<Instruction> code, Value value, VectorType type, long by, int bits)
    {
        int size = type.Element.IntegerBits;
        ulong magnitude = (ulong)Math.Abs(by);
        Value quotient;
        if (ulong.IsPow2(magnitude))
        {
            // (what is below zero is rounded up: by all ones that the shift takes away)
            int places = (int)ulong.TrailingZeroCount(magnitude);
            quotient = value;
            if (places != 0)
            {
                var ones = Shifted(code, Opcode.LShr, Shifted(code, Opcode.AShr, value, size - 1), size - places);
                quotient = Shifted(code, Opcode.AShr, Append(code, new Instruction { Type = type, Op = Opcode.Add, Operands = [value, ones] }), places);
            }
        }
        else
        {
            var (factor, places) = Factor(magnitude, size, bits - 1);
            quotient = High(code, VectorIdioms.SignedHigh, value, type, factor);
            if (factor >> (size - 1) != 0)
            {
                // The factor is taken as one with a sign, which is 2^size less
                quotient = Append(code, new Instruction { Type = type, Op = Opcode.Add, Operands = [quotient, value] });
            }

            // (one more below zero, where the shift rounds down)
            quotient = Append(code, new Instruction
            {
                Type = type,
                Op = Opcode.Add,
                Operands = [Shifted(code, Opcode.AShr, quotient, places), Shifted(code, Opcode.LShr, value, size - 1)],
            });
        }

        return by > 0 ? quotient : Append(code, new Instruction { Type = type, Op = Opcode.Sub, Operands = [Number(type, 0), quotient] });
    }

    /// <summary>
    /// The factor for numbers of up to <c>2^bits</c>, and how many places the higher half of the product is shifted by. With the least
    /// such number the factor has at most one bit more than an element.
    /// </summary>
    private static (ulong Factor, int Places) Factor(ulong by, int size, int bits)
    {
        for (int places = 0; ; places++)
        {
            var whole = UInt128.One << (size + places);
            ulong factor = (ulong)(whole / by) + 1;
            if ((((UInt128)factor * by) - whole) << bits <= whole)
            {
                return (factor, places);
            }
        }
    }

    private Value High(List<Instruction> code, string name, Value value, VectorType type, ulong factor) =>
        Call(code, name, type, value, Number(type, Cut(value, (long)factor)));

    /// <summary>A number as an element of a vector has it.</summary>
    private static ulong Cut(Value vector, long number) => (ulong)number & ((1UL << ((VectorType)vector.Type).Element.IntegerBits) - 1);

    private static Value Shifted(List<Instruction> code, Opcode op, Value value, long places) => places == 0
        ? value
        : Append(code, new Instruction { Type = value.Type, Op = op, Operands = [value, Number((VectorType)value.Type, (ulong)places)] });
}
