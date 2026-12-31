using System.Buffers.Binary;
using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Thrown for a constant whose value the place of the program's data decides in another way than by being added to it.
/// </summary>
internal sealed class RelocationException(string message) : LinkException(message);

/// <summary>
/// Evaluates constants of a linked program: what a relocation is in an object file is here a constant whose value is
/// known once everything has an address.
/// </summary>
/// <remarks>
/// With <see cref="AddressModel.Host"/> an address is known but for the place of the program's data, its base. So a
/// constant is computed as a number and a multiple of the base (<see cref="Sum"/>), both modulo the constant's width.
/// Sums, differences and products with a number keep that form, and a distance between two addresses has no base in it
/// any more, also where both were cut to 32 bits before. Every other operation takes numbers only, and what a constant
/// comes to is a number, an address and a number, or in code a number less an address. A thread-local variable has a
/// base of its own kind: that of the variables of the thread that asks.
/// </remarks>
internal sealed class ConstantEvaluator(LinkedProgram program)
{
    /// <summary>What a constant is computed as: <c>Number + Bases * base + ThreadBases * the thread's base</c>.</summary>
    private readonly record struct Sum(UInt128 Number, UInt128 Bases, UInt128 ThreadBases)
    {
        public bool IsNumber => Bases == UInt128.Zero && ThreadBases == UInt128.Zero;

        public static implicit operator Sum(UInt128 number) => new(number, UInt128.Zero, UInt128.Zero);

        public static Sum operator +(Sum left, Sum right) =>
            new(left.Number + right.Number, left.Bases + right.Bases, left.ThreadBases + right.ThreadBases);

        public static Sum operator -(Sum left, Sum right) =>
            new(left.Number - right.Number, left.Bases - right.Bases, left.ThreadBases - right.ThreadBases);

        public Sum Times(UInt128 factor) => new(Number * factor, Bases * factor, ThreadBases * factor);

        public Sum Truncate(int bits) => new(
            ConstantEvaluator.Truncate(Number, bits), ConstantEvaluator.Truncate(Bases, bits), ConstantEvaluator.Truncate(ThreadBases, bits));
    }

    /// <summary>
    /// The value of a constant as an integer of its type's width (a pointer: of the pointer's width, a floating-point
    /// number: its bits). One of fewer bits than an address has may be an address as well, of which it is the lowest bits.
    /// </summary>
    public LinkedValue Evaluate(Constant constant)
    {
        var sum = Compute(constant);
        if (sum.IsNumber)
        {
            return new LinkedValue(sum.Number, IsAddress: false);
        }

        int bits = Bits(constant.Type);
        if ((sum.Bases == UInt128.Zero || sum.ThreadBases == UInt128.Zero) && bits <= 64)
        {
            var bases = sum.Bases + sum.ThreadBases;
            bool isThreadLocal = sum.ThreadBases != UInt128.Zero;
            if (bases == UInt128.One)
            {
                return new LinkedValue(sum.Number, IsAddress: true) { IsThreadLocal = isThreadLocal };
            }

            if (bases == Truncate(UInt128.MaxValue, bits))
            {
                return new LinkedValue(sum.Number, IsAddress: false) { IsLessAddress = true, IsThreadLocal = isThreadLocal };
            }
        }

        throw NoRelocation(constant);
    }

    private static RelocationException NoRelocation(Constant constant) =>
        new($"a value of type {constant.Type} that is computed from an address, and is not one address and a number");

    /// <summary>The value of a constant that has to be a number: an operand of what does not only add.</summary>
    private UInt128 Number(Constant constant, Opcode of)
    {
        var sum = Compute(constant);
        return sum.IsNumber
            ? sum.Number
            : throw new RelocationException($"a constant expression of '{of}' of an address");
    }

    private Sum Compute(Constant constant)
    {
        switch (constant)
        {
            case ConstantInt integer:
                return integer.Value;

            case ConstantNull or ConstantZero or ConstantUndef:
                return UInt128.Zero;

            case GlobalValue global:
                return ComputeGlobal(global);

            case BlockAddress address:
                return (UInt128)(uint)address.Block.Number;

            case ConstantExpr expression:
                return ComputeExpression(expression).Truncate(Bits(expression.Type));

            case ConstantFloat real:
                return real.Type switch
                {
                    FloatType { Bits: 16 } => (UInt128)BitConverter.HalfToUInt16Bits((Half)real.Value),
                    FloatType { Bits: 32 } => (UInt128)BitConverter.SingleToUInt32Bits((float)real.Value),
                    FloatType { Bits: 128 } => real.QuadBits,
                    _ => (UInt128)BitConverter.DoubleToUInt64Bits(real.Value),
                };

            default:
                throw new LinkException($"a constant of type {constant.Type} has no value as an integer");
        }
    }

    /// <summary>An address of the layout as a pointer's value: from the base on, where pointers are the host's addresses.</summary>
    private Sum Address(long address, bool isThreadLocal = false)
    {
        UInt128 number = (ulong)address;
        return program.AddressModel != AddressModel.Host ? number
            : isThreadLocal ? new Sum(number, UInt128.Zero, UInt128.One)
            : new Sum(number, UInt128.One, UInt128.Zero);
    }

    private Sum ComputeGlobal(GlobalValue global)
    {
        switch (global.Resolved)
        {
            case GlobalVariable variable:
                // A variable of a discarded section has no address; what refers to it reads null
                return program.TryGetAddress(variable, out long address) ? Address(address, variable.IsThreadLocal) : UInt128.Zero;

            case Function function:
                return PointerTo(function);

            case GlobalAlias alias:
                return Compute(alias.Aliasee);
        }

        if (global is Function declaration)
        {
            return PointerTo(declaration);
        }

        if (program.ScriptSymbols.TryGetValue(global.Name!, out long value))
        {
            // (the symbols of the default layout are addresses, and no other script goes with the host's)
            return Address(value);
        }

        if (program.FunctionSectionBounds.TryGetValue(global.Name!, out int number))
        {
            return Entry(number);
        }

        if (global.Linkage == Linkage.ExternalWeak)
        {
            return UInt128.Zero;
        }

        throw new LinkException($"undefined symbol: {global.Name} (referenced by {global.Parent.Name})") { IsOfMachineCode = global.Parent.MachineCode is not null, IsOfUndefinedSymbols = true };
    }

    private Sum PointerTo(Function function)
    {
        var target = program.ResolveFunction(function);
        if (target is null)
        {
            return UInt128.Zero;
        }

        if (target.TableIndex == 0)
        {
            throw new LinkException($"the address of '{target.Name}' is taken, and it has no entry in the function table");
        }

        return Entry(target.TableIndex);
    }

    private Sum Entry(int number) => Address(program.PointerToEntry(number));

    private Sum ComputeExpression(ConstantExpr expression)
    {
        var operands = expression.Operands;
        var op = expression.Op;
        switch (op)
        {
            case Opcode.PtrToInt or Opcode.IntToPtr or Opcode.ZExt when Bits(expression.Type) > Bits(operands[0].Type):
                return Number(operands[0], op);

            case Opcode.PtrToInt or Opcode.IntToPtr or Opcode.BitCast or Opcode.AddrSpaceCast or Opcode.Trunc or Opcode.ZExt:
                return Compute(operands[0]);

            case Opcode.SExt:
                return SignExtend(Number(operands[0], op), Bits(operands[0].Type));

            case Opcode.GetElementPtr:
                return Compute(operands[0]) + (UInt128)(Int128)ElementOffset(expression.SourceElementType!, operands.AsSpan(1));

            case Opcode.Add:
                return Compute(operands[0]) + Compute(operands[1]);
            case Opcode.Sub:
                return Compute(operands[0]) - Compute(operands[1]);
            case Opcode.Mul when Compute(operands[0]).IsNumber:
                return Compute(operands[1]).Times(Number(operands[0], op));
            case Opcode.Mul:
                return Compute(operands[0]).Times(Number(operands[1], op));
            case Opcode.And:
                return Number(operands[0], op) & Number(operands[1], op);
            case Opcode.Or:
                return Number(operands[0], op) | Number(operands[1], op);

            // (all bits turned are the number taken from -1, and an address can be taken from a number)
            case Opcode.Xor when IsAllOnes(Compute(operands[1]), expression.Type):
                return Compute(operands[1]) - Compute(operands[0]);
            case Opcode.Xor when IsAllOnes(Compute(operands[0]), expression.Type):
                return Compute(operands[0]) - Compute(operands[1]);
            case Opcode.Xor:
                return Number(operands[0], op) ^ Number(operands[1], op);
            case Opcode.Shl:
                return Number(operands[0], op) << (int)Number(operands[1], op);
            case Opcode.LShr:
                return Number(operands[0], op) >> (int)Number(operands[1], op);
            case Opcode.AShr:
            {
                int bits = Bits(operands[0].Type);
                return (UInt128)((Int128)SignExtend(Number(operands[0], op), bits) >> (int)Number(operands[1], op));
            }

            case Opcode.ICmp:
                return Compare(expression) ? UInt128.One : UInt128.Zero;

            default:
                throw new LinkException($"a constant expression of '{expression.Op}' is not supported");
        }
    }

    private bool Compare(ConstantExpr expression)
    {
        // Two addresses compare as their offsets do, since both have the base; of an address and a number nothing is
        // known, but that no address is null
        Sum one = Compute(expression.Operands[0]), other = Compute(expression.Operands[1]);
        if (one.Bases != other.Bases || one.ThreadBases != other.ThreadBases)
        {
            bool withNull = one == UInt128.Zero || other == UInt128.Zero;
            return withNull && expression.Predicate is IntPredicate.Eq or IntPredicate.Ne
                ? expression.Predicate == IntPredicate.Ne
                : throw new RelocationException($"a constant expression of '{expression.Op}' of an address");
        }

        int bits = Bits(expression.Operands[0].Type);
        UInt128 left = one.Number, right = other.Number;
        Int128 signedLeft = (Int128)SignExtend(left, bits), signedRight = (Int128)SignExtend(right, bits);
        if (one.Bases == UInt128.One && bits == 64)
        {
            // (what is before the data, as the functions' entries are, is less than what is in it)
            left ^= UInt128.One << 63;
            right ^= UInt128.One << 63;
        }

        return expression.Predicate switch
        {
            IntPredicate.Eq => left == right,
            IntPredicate.Ne => left != right,
            IntPredicate.Ugt => left > right,
            IntPredicate.Uge => left >= right,
            IntPredicate.Ult => left < right,
            IntPredicate.Ule => left <= right,
            IntPredicate.Sgt => signedLeft > signedRight,
            IntPredicate.Sge => signedLeft >= signedRight,
            IntPredicate.Slt => signedLeft < signedRight,
            _ => signedLeft <= signedRight,
        };
    }

    /// <summary>The offset in bytes that constant indices of a <c>getelementptr</c> add up to.</summary>
    private long ElementOffset(IRType sourceType, ReadOnlySpan<Constant> indices)
    {
        long offset = 0;
        IRType type = sourceType;
        for (int i = 0; i < indices.Length; i++)
        {
            long index = (long)(ulong)SignExtend(Number(indices[i], Opcode.GetElementPtr), Bits(indices[i].Type));
            if (i == 0)
            {
                offset += index * type.Size;
                continue;
            }

            switch (type)
            {
                case StructType structure:
                    offset += structure.Offsets[index];
                    type = structure.Elements[index];
                    break;
                case ArrayType array:
                    offset += index * array.Element.Size;
                    type = array.Element;
                    break;
                case VectorType vector:
                    offset += index * vector.Element.StoreSize;
                    type = vector.Element;
                    break;
                default:
                    throw new LinkException($"getelementptr steps into {type}, which has no elements");
            }
        }

        return offset;
    }

    private static int Bits(IRType type) => type switch
    {
        FloatType real => real.Bits,
        VectorType vector => vector.Count * Bits(vector.Element),
        _ => type.IntegerBits is > 0 and var bits ? bits : 64,
    };

    private static bool IsAllOnes(Sum value, IRType type) => value == Truncate(UInt128.MaxValue, Bits(type));

    private static UInt128 Truncate(UInt128 value, int bits) => bits >= 128 ? value : value & ((UInt128.One << bits) - 1);

    private static UInt128 SignExtend(UInt128 value, int bits)
    {
        if (bits >= 128)
        {
            return value;
        }

        int shift = 128 - bits;
        return (UInt128)((Int128)(value << shift) >> shift);
    }

    /// <summary>Writes a constant as its bytes in memory. The destination is zero where nothing is written.</summary>
    /// <param name="offset">Where the destination is in what is written.</param>
    /// <param name="addresses">Gets the offsets of the words that are addresses.</param>
    /// <param name="ofThread">Gets those of the words that are addresses of thread-local variables; null where there can be none.</param>
    public void Write(Constant constant, Span<byte> destination, int offset, ICollection<int> addresses, ICollection<int>? ofThread)
    {
        switch (constant)
        {
            case ConstantNull or ConstantZero or ConstantUndef:
                return;

            case ConstantBytes bytes:
                bytes.Data.CopyTo(destination);
                return;

            case ConstantAggregate aggregate:
                WriteAggregate(aggregate, destination, offset, addresses, ofThread);
                return;

            case ConstantFloat real when real.Type is FloatType { Bits: 32 }:
                BinaryPrimitives.WriteSingleLittleEndian(destination, (float)real.Value);
                return;

            case ConstantFloat real when real.Type is FloatType { Bits: 64 }:
                BinaryPrimitives.WriteDoubleLittleEndian(destination, real.Value);
                return;

            default:
            {
                // An integer or an address: the bytes of its store size, least significant first
                var value = Evaluate(constant);
                int size = (int)constant.Type.StoreSize;
                if (value.IsLessAddress)
                {
                    // (what is written is added to, not taken from)
                    throw NoRelocation(constant);
                }

                if (value.IsAddress)
                {
                    // (a word that is relocated is a whole one)
                    var words = !value.IsThreadLocal
                        ? addresses
                        : ofThread ?? throw new RelocationException("the address of a thread-local variable, of which each thread has its own");
                    words.Add(Bits(constant.Type) == 64 ? offset : throw NoRelocation(constant));
                }

                // (a shift by 128 bits is one by none: what is above them stays zero)
                for (int i = 0; i < Math.Min(size, 16); i++)
                {
                    destination[i] = (byte)(value.Number >> (8 * i));
                }

                return;
            }
        }
    }

    private void WriteAggregate(ConstantAggregate aggregate, Span<byte> destination, int offset, ICollection<int> addresses, ICollection<int>? ofThread)
    {
        if (aggregate.Type is VectorType { Element: IntType { Bits: var bits } } && bits % 8 != 0)
        {
            WriteBitByBit(aggregate, bits, destination);
            return;
        }

        for (int i = 0; i < aggregate.Elements.Length; i++)
        {
            long at = aggregate.Type switch
            {
                StructType structure => structure.Offsets[i],
                ArrayType array => i * array.Element.Size,
                VectorType vector => i * vector.Element.StoreSize,
                _ => throw new LinkException($"an aggregate constant of type {aggregate.Type}"),
            };
            Write(aggregate.Elements[i], destination[(int)at..], offset + (int)at, addresses, ofThread);
        }
    }

    /// <summary>
    /// Writes a vector of integers that are no whole bytes. They have no places of their own in memory: each begins at
    /// the bit after the one before it.
    /// </summary>
    private void WriteBitByBit(ConstantAggregate vector, int bits, Span<byte> destination)
    {
        byte[] element = new byte[(bits + 7) / 8];
        int at = 0;
        foreach (var constant in vector.Elements)
        {
            // (what is relocated is of 64 bits, so none of these is)
            element.AsSpan().Clear();
            Write(constant, element, 0, [], null);
            for (int i = 0; i < bits; i++, at++)
            {
                destination[at / 8] |= (byte)(((element[i / 8] >> (i % 8)) & 1) << (at % 8));
            }
        }
    }
}
