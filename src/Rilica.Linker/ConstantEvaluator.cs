using System.Buffers.Binary;
using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Evaluates constants of a linked program: what a relocation is in an object file is here a constant whose value is
/// known once everything has an address.
/// </summary>
internal sealed class ConstantEvaluator(LinkedProgram program)
{
    /// <summary>The value of a constant as an integer of its type's width (a pointer: of the pointer's width).</summary>
    public UInt128 Evaluate(Constant constant)
    {
        switch (constant)
        {
            case ConstantInt integer:
                return integer.Value;

            case ConstantNull or ConstantZero or ConstantUndef:
                return UInt128.Zero;

            case GlobalValue global:
                return EvaluateGlobal(global);

            case BlockAddress address:
                return BlockNumber(address.Block);

            case ConstantExpr expression:
                return Truncate(EvaluateExpression(expression), Bits(expression.Type));

            case ConstantFloat real:
                return real.Type switch
                {
                    FloatType { Bits: 32 } => BitConverter.SingleToUInt32Bits((float)real.Value),
                    FloatType { Bits: 128 } => real.QuadBits,
                    _ => BitConverter.DoubleToUInt64Bits(real.Value),
                };

            default:
                throw new LinkException($"a constant of type {constant.Type} has no value as an integer");
        }
    }

    /// <summary>
    /// The number an <c>indirectbr</c> finds a block by: the block's position in its function, from 1 so that no
    /// block's address is null.
    /// </summary>
    public static uint BlockNumber(BasicBlock block) => (uint)block.Index + 1;

    private UInt128 EvaluateGlobal(GlobalValue global)
    {
        switch (global.Resolved)
        {
            case GlobalVariable variable:
                // A variable of a discarded section has no address; what refers to it reads null
                return program.TryGetAddress(variable, out long address) ? (ulong)address : UInt128.Zero;

            case Function function:
                return TableIndex(function);

            case GlobalAlias alias:
                return Evaluate(alias.Aliasee);
        }

        if (global is Function declaration)
        {
            return TableIndex(declaration);
        }

        if (program.ScriptSymbols.TryGetValue(global.Name!, out long value))
        {
            return (ulong)value;
        }

        if (global.Linkage == Linkage.ExternalWeak)
        {
            return UInt128.Zero;
        }

        throw new LinkException($"undefined symbol: {global.Name} (referenced by {global.Parent.Name})");
    }

    private UInt128 TableIndex(Function function)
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

        return (uint)target.TableIndex;
    }

    private UInt128 EvaluateExpression(ConstantExpr expression)
    {
        var operands = expression.Operands;
        switch (expression.Op)
        {
            case Opcode.PtrToInt or Opcode.IntToPtr or Opcode.BitCast or Opcode.AddrSpaceCast or Opcode.Trunc or Opcode.ZExt:
                return Evaluate(operands[0]);

            case Opcode.SExt:
                return SignExtend(Evaluate(operands[0]), Bits(operands[0].Type));

            case Opcode.GetElementPtr:
                return Evaluate(operands[0]) + (UInt128)(Int128)ElementOffset(expression.SourceElementType!, operands.AsSpan(1));

            case Opcode.Add:
                return Evaluate(operands[0]) + Evaluate(operands[1]);
            case Opcode.Sub:
                return Evaluate(operands[0]) - Evaluate(operands[1]);
            case Opcode.Mul:
                return Evaluate(operands[0]) * Evaluate(operands[1]);
            case Opcode.And:
                return Evaluate(operands[0]) & Evaluate(operands[1]);
            case Opcode.Or:
                return Evaluate(operands[0]) | Evaluate(operands[1]);
            case Opcode.Xor:
                return Evaluate(operands[0]) ^ Evaluate(operands[1]);
            case Opcode.Shl:
                return Evaluate(operands[0]) << (int)Evaluate(operands[1]);
            case Opcode.LShr:
                return Evaluate(operands[0]) >> (int)Evaluate(operands[1]);
            case Opcode.AShr:
            {
                int bits = Bits(operands[0].Type);
                return (UInt128)((Int128)SignExtend(Evaluate(operands[0]), bits) >> (int)Evaluate(operands[1]));
            }

            case Opcode.ICmp:
            {
                int bits = Bits(operands[0].Type);
                UInt128 left = Evaluate(operands[0]), right = Evaluate(operands[1]);
                Int128 signedLeft = (Int128)SignExtend(left, bits), signedRight = (Int128)SignExtend(right, bits);
                bool result = expression.Predicate switch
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
                return result ? UInt128.One : UInt128.Zero;
            }

            default:
                throw new LinkException($"a constant expression of '{expression.Op}' is not supported");
        }
    }

    /// <summary>The offset in bytes that constant indices of a <c>getelementptr</c> add up to.</summary>
    private long ElementOffset(IRType sourceType, ReadOnlySpan<Constant> indices)
    {
        long offset = 0;
        IRType type = sourceType;
        for (int i = 0; i < indices.Length; i++)
        {
            long index = (long)(ulong)SignExtend(Evaluate(indices[i]), Bits(indices[i].Type));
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
                    offset += index * vector.Element.Size;
                    type = vector.Element;
                    break;
                default:
                    throw new LinkException($"getelementptr steps into {type}, which has no elements");
            }
        }

        return offset;
    }

    private static int Bits(IRType type) => type.IntegerBits is > 0 and var bits ? bits : 64;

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
    public void Write(Constant constant, Span<byte> destination)
    {
        switch (constant)
        {
            case ConstantNull or ConstantZero or ConstantUndef:
                return;

            case ConstantBytes bytes:
                bytes.Data.CopyTo(destination);
                return;

            case ConstantAggregate aggregate:
                WriteAggregate(aggregate, destination);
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
                UInt128 value = Evaluate(constant);
                int size = (int)constant.Type.StoreSize;
                for (int i = 0; i < size; i++)
                {
                    destination[i] = (byte)(value >> (8 * i));
                }

                return;
            }
        }
    }

    private void WriteAggregate(ConstantAggregate aggregate, Span<byte> destination)
    {
        switch (aggregate.Type)
        {
            case StructType structure:
                for (int i = 0; i < aggregate.Elements.Length; i++)
                {
                    Write(aggregate.Elements[i], destination[(int)structure.Offsets[i]..]);
                }

                break;

            case ArrayType array:
                for (int i = 0; i < aggregate.Elements.Length; i++)
                {
                    Write(aggregate.Elements[i], destination[(int)(i * array.Element.Size)..]);
                }

                break;

            case VectorType vector:
                for (int i = 0; i < aggregate.Elements.Length; i++)
                {
                    Write(aggregate.Elements[i], destination[(int)(i * vector.Element.StoreSize)..]);
                }

                break;

            default:
                throw new LinkException($"an aggregate constant of type {aggregate.Type}");
        }
    }
}
