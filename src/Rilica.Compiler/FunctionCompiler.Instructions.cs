using System.Numerics;
using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

internal sealed partial class FunctionCompiler
{
    /// <summary>Pushes the value an instruction computes from its operands.</summary>
    private void EmitComputation(Instruction instruction)
    {
        if (IsVectorComputation(instruction))
        {
            EmitVectorComputation(instruction);
            return;
        }

        switch (instruction.Op)
        {
            case Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.And or Opcode.Or or Opcode.Xor:
                EmitBinary(instruction, instruction.Op switch
                {
                    Opcode.Add => ILOpCode.Add,
                    Opcode.Sub => ILOpCode.Sub,
                    Opcode.Mul => ILOpCode.Mul,
                    Opcode.And => ILOpCode.And,
                    Opcode.Or => ILOpCode.Or,
                    _ => ILOpCode.Xor,
                }, Extension.Any);
                break;

            case Opcode.UDiv:
                EmitBinary(instruction, ILOpCode.Div_un, Extension.Zero);
                break;
            case Opcode.SDiv:
                EmitBinary(instruction, ILOpCode.Div, Extension.Sign);
                break;
            case Opcode.URem:
                EmitBinary(instruction, ILOpCode.Rem_un, Extension.Zero);
                break;
            case Opcode.SRem:
                EmitBinary(instruction, ILOpCode.Rem, Extension.Sign);
                break;

            case Opcode.Shl:
                EmitShift(instruction, ILOpCode.Shl, Extension.Any);
                break;
            case Opcode.LShr:
                EmitShift(instruction, ILOpCode.Shr_un, Extension.Zero);
                break;
            case Opcode.AShr:
                EmitShift(instruction, ILOpCode.Shr, Extension.Sign);
                break;

            case Opcode.FAdd or Opcode.FSub or Opcode.FMul or Opcode.FDiv or Opcode.FRem when IsQuad(instruction.Type):
                EmitValue(instruction.Operands[0]);
                EmitValue(instruction.Operands[1]);
                Ops(
                    instruction.Op switch
                    {
                        Opcode.FAdd => "AddF128",
                        Opcode.FSub => "SubtractF128",
                        Opcode.FMul => "MultiplyF128",
                        Opcode.FDiv => "DivideF128",
                        _ => "RemainderF128",
                    },
                    CilType.I128,
                    CilType.I128,
                    CilType.I128);
                break;

            case Opcode.FAdd or Opcode.FSub or Opcode.FMul or Opcode.FDiv or Opcode.FRem:
                EmitValue(instruction.Operands[0]);
                EmitValue(instruction.Operands[1]);
                _il.Emit(instruction.Op switch
                {
                    Opcode.FAdd => ILOpCode.Add,
                    Opcode.FSub => ILOpCode.Sub,
                    Opcode.FMul => ILOpCode.Mul,
                    Opcode.FDiv => ILOpCode.Div,
                    _ => ILOpCode.Rem,
                });
                break;

            case Opcode.FNeg when IsQuad(instruction.Type):
                EmitValue(instruction.Operands[0]);
                Ops("NegateF128", CilType.I128, CilType.I128);
                break;

            case Opcode.FNeg:
                EmitValue(instruction.Operands[0]);
                _il.Emit(ILOpCode.Neg);
                break;

            case Opcode.ICmp:
                EmitCompare((ICmpInst)instruction);
                break;
            case Opcode.FCmp:
                EmitFloatCompare((FCmpInst)instruction);
                break;

            case Opcode.Trunc or Opcode.ZExt or Opcode.SExt or Opcode.PtrToInt or Opcode.IntToPtr:
                EmitIntegerCast(instruction);
                break;

            case Opcode.BitCast or Opcode.AddrSpaceCast:
                EmitBitCast(instruction);
                break;

            case Opcode.FPToUI or Opcode.FPToSI or Opcode.UIToFP or Opcode.SIToFP or Opcode.FPTrunc or Opcode.FPExt:
                EmitFloatCast(instruction);
                break;

            case Opcode.Freeze when instruction is TableAddress table:
                EmitPlaceOfTable(table, isHeld: true);
                EmitWhere(isArm: true);
                _il.Emit(ILOpCode.Conv_u8);
                break;

            case Opcode.Freeze:
                // An undefined value is zero here, so there is nothing to freeze
                EmitValue(instruction.Operands[0]);
                break;

            case Opcode.Select:
                EmitSelect(instruction);
                break;

            case Opcode.GetElementPtr:
                EmitGetElementPtr((GetElementPtrInst)instruction);
                break;

            case Opcode.Load:
                EmitLoad((LoadInst)instruction);
                break;

            case Opcode.ExtractValue:
            {
                var extract = (ExtractValueInst)instruction;
                if (extract.Indices.Length != 1 || extract.Operands[0].Type is not StructType)
                {
                    throw new CompileException($"extractvalue of {extract.Operands[0].Type} is not supported");
                }

                EmitLeaf(extract.Operands[0], extract.Indices[0]);
                break;
            }

            default:
                throw new CompileException($"the instruction '{instruction.Op}' of type {instruction.Type} is not supported");
        }
    }

    private void EmitBinary(Instruction instruction, ILOpCode op, Extension extension)
    {
        if (EmitCutAndShift(instruction))
        {
            return;
        }

        var type = CilTypes.Of(instruction.Type);
        Value left = instruction.Operands[0], right = instruction.Operands[1];
        if (op is ILOpCode.And or ILOpCode.Xor && left is Instruction { Op: Opcode.Add, Operands: [var number, ConstantInt { SExtValue: -1 }] } less && number == right && IsInlined(less))
        {
            // x & (x - 1) and x ^ (x - 1), for which the JIT has an instruction of x64 each, if x comes first (Lowering::TryLowerAndOpToResetLowestSetBit)
            (left, right) = (right, left);
        }

        EmitValue(left, extension);
        EmitValue(right, extension);
        if (type != CilType.I128)
        {
            _il.Emit(op);
            return;
        }

        // The operands were extended to 128 bits where the operation looks at their high bits
        Ops(
            op switch
            {
                ILOpCode.Add => "Add128",
                ILOpCode.Sub => "Subtract128",
                ILOpCode.Mul => "Multiply128",
                ILOpCode.And => "And128",
                ILOpCode.Or => "Or128",
                ILOpCode.Xor => "Xor128",
                ILOpCode.Div_un => "Divide128",
                ILOpCode.Rem_un => "Remainder128",
                ILOpCode.Div => "SignedDivide128",
                _ => "SignedRemainder128",
            },
            CilType.I128,
            CilType.I128,
            CilType.I128);
    }

    /// <summary>
    /// Emits a number of 8, 16 or 32 bits that is shifted to the left, or returns false where an instruction does not compute one. LLVM shifts
    /// first and cuts then, <c>(x &lt;&lt; 1) &amp; 0x1fffffffe</c>, and the JIT has one instruction of Arm64 for the two only the other way round,
    /// where the cut is a conversion (<c>ubfiz</c>, in <c>Lowering::LowerShift</c>). x64 is spared a constant of 64 bits.
    /// </summary>
    private bool EmitCutAndShift(Instruction instruction)
    {
        if (instruction is not { Op: Opcode.And, Type: IntType { Bits: 32 or 64 } type, Operands: [Instruction { Op: Opcode.Shl, Operands: [var number, ConstantInt by] } shifted, ConstantInt mask] } ||
            !IsInlined(shifted) || by.ZExtValue is 0 or >= 32 || by.ZExtValue >= (ulong)type.Bits)
        {
            return false;
        }

        // (bits of the mask that the shift has made zeros count for nothing)
        ulong all = ulong.MaxValue >> (64 - type.Bits);
        ulong kept = mask.ZExtValue & all;
        int bits = (kept >> (int)by.ZExtValue) switch
        {
            byte.MaxValue => 8,
            ushort.MaxValue => 16,
            uint.MaxValue => 32,
            _ => 0,
        };
        if (bits == 0 || bits + (int)by.ZExtValue > type.Bits)
        {
            return false;
        }

        EmitValue(number, Extension.Any);
        _il.Emit(bits switch
        {
            8 => ILOpCode.Conv_u1,
            16 => ILOpCode.Conv_u2,
            _ => ILOpCode.Conv_u4,
        });
        if (type.Bits == 64)
        {
            _il.Emit(ILOpCode.Conv_u8);
        }

        _il.LoadConstant((int)by.ZExtValue);
        _il.Emit(ILOpCode.Shl);
        return true;
    }

    private void EmitShift(Instruction instruction, ILOpCode op, Extension extension)
    {
        var type = CilTypes.Of(instruction.Type);
        EmitValue(instruction.Operands[0], extension);

        // The count is a value of the same type as what is shifted; CIL takes it as 32 bits
        if (type == CilType.I8 && instruction.Operands[1] is Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: <= 32 } } number] } widened && IsInlined(widened))
        {
            EmitValue(number, Extension.Zero);
            _il.Emit(op);
            return;
        }

        EmitValue(instruction.Operands[1], Extension.Zero);
        if (type == CilType.I8)
        {
            _il.Emit(ILOpCode.Conv_i4);
        }
        else if (type == CilType.I128)
        {
            Ops("Truncate128To64", CilType.I8, CilType.I128);
            _il.Emit(ILOpCode.Conv_i4);
            Ops(
                op switch
                {
                    ILOpCode.Shl => "ShiftLeft128",
                    ILOpCode.Shr_un => "ShiftRight128",
                    _ => "ShiftRightArithmetic128",
                },
                CilType.I128,
                CilType.I128,
                CilType.I4);
            return;
        }

        _il.Emit(op);
    }

    private void EmitCompare(ICmpInst compare)
    {
        var predicate = compare.Predicate;
        bool isSigned = predicate is IntPredicate.Sgt or IntPredicate.Sge or IntPredicate.Slt or IntPredicate.Sle;
        var extension = isSigned ? Extension.Sign : Extension.Zero;
        var type = CilTypes.Of(compare.Operands[0].Type);
        Value left = compare.Operands[0], right = compare.Operands[1];

        if (type == CilType.I128)
        {
            // Greater is less with the operands exchanged
            bool swap = predicate is IntPredicate.Ugt or IntPredicate.Ule or IntPredicate.Sgt or IntPredicate.Sle;
            EmitValue(swap ? right : left, extension);
            EmitValue(swap ? left : right, extension);
            Ops(
                predicate is IntPredicate.Eq or IntPredicate.Ne ? "Equals128" : isSigned ? "SignedLessThan128" : "LessThan128",
                CilType.I4,
                CilType.I128,
                CilType.I128);
            if (predicate is IntPredicate.Ne or IntPredicate.Uge or IntPredicate.Ule or IntPredicate.Sge or IntPredicate.Sle)
            {
                EmitNot();
            }

            return;
        }

        EmitValue(left, extension);
        EmitValue(right, extension);
        switch (predicate)
        {
            case IntPredicate.Eq:
                _il.Emit(ILOpCode.Ceq);
                break;
            case IntPredicate.Ne:
                _il.Emit(ILOpCode.Ceq);
                EmitNot();
                break;
            case IntPredicate.Ult:
                _il.Emit(ILOpCode.Clt_un);
                break;
            case IntPredicate.Ugt:
                _il.Emit(ILOpCode.Cgt_un);
                break;
            case IntPredicate.Slt:
                _il.Emit(ILOpCode.Clt);
                break;
            case IntPredicate.Sgt:
                _il.Emit(ILOpCode.Cgt);
                break;

            // Not less is greater or equal, and the other way around
            case IntPredicate.Uge:
                _il.Emit(ILOpCode.Clt_un);
                EmitNot();
                break;
            case IntPredicate.Ule:
                _il.Emit(ILOpCode.Cgt_un);
                EmitNot();
                break;
            case IntPredicate.Sge:
                _il.Emit(ILOpCode.Clt);
                EmitNot();
                break;
            case IntPredicate.Sle:
                _il.Emit(ILOpCode.Cgt);
                EmitNot();
                break;
        }
    }

    /// <summary>Turns the 0 or 1 on the stack into the other.</summary>
    private void EmitNot()
    {
        _il.LoadConstant(0);
        _il.Emit(ILOpCode.Ceq);
    }

    /// <summary>Whether a type is the floating point number of 128 bits, whose arithmetic is the runtime's.</summary>
    private static bool IsQuad(IRType type) => type is FloatType { Bits: 128 };

    private static bool IsHalf(IRType type) => type is FloatType { Bits: 16 };

    private void EmitFloatCompare(FCmpInst compare)
    {
        // CIL's comparisons are the ordered ones, and their ".un" forms are true for an unordered pair as well
        Value left = compare.Operands[0], right = compare.Operands[1];
        if (IsQuad(left.Type))
        {
            // A predicate's number has a bit for each way two numbers compare: the helper tests the one they do
            EmitValue(left);
            EmitValue(right);
            _il.LoadConstant((int)compare.Predicate);
            Ops("CompareF128", CilType.I4, CilType.I128, CilType.I128, CilType.I4);
            return;
        }

        void Operands()
        {
            EmitValue(left);
            EmitValue(right);
        }

        switch (compare.Predicate)
        {
            case FloatPredicate.False:
                _il.LoadConstant(0);
                break;
            case FloatPredicate.True:
                _il.LoadConstant(1);
                break;
            case FloatPredicate.Oeq:
                Operands();
                _il.Emit(ILOpCode.Ceq);
                break;
            case FloatPredicate.Ogt:
                Operands();
                _il.Emit(ILOpCode.Cgt);
                break;
            case FloatPredicate.Olt:
                Operands();
                _il.Emit(ILOpCode.Clt);
                break;
            case FloatPredicate.Oge:
                Operands();
                _il.Emit(ILOpCode.Clt_un);
                EmitNot();
                break;
            case FloatPredicate.Ole:
                Operands();
                _il.Emit(ILOpCode.Cgt_un);
                EmitNot();
                break;
            case FloatPredicate.Une:
                Operands();
                _il.Emit(ILOpCode.Ceq);
                EmitNot();
                break;
            case FloatPredicate.Ugt:
                Operands();
                _il.Emit(ILOpCode.Cgt_un);
                break;
            case FloatPredicate.Ult:
                Operands();
                _il.Emit(ILOpCode.Clt_un);
                break;
            case FloatPredicate.Uge:
                Operands();
                _il.Emit(ILOpCode.Clt);
                EmitNot();
                break;
            case FloatPredicate.Ule:
                Operands();
                _il.Emit(ILOpCode.Cgt);
                EmitNot();
                break;

            // Ordered and not equal: less or greater
            case FloatPredicate.One:
                Operands();
                _il.Emit(ILOpCode.Clt);
                Operands();
                _il.Emit(ILOpCode.Cgt);
                _il.Emit(ILOpCode.Or);
                break;

            // Unordered or equal: neither less nor greater
            case FloatPredicate.Ueq:
                Operands();
                _il.Emit(ILOpCode.Clt);
                Operands();
                _il.Emit(ILOpCode.Cgt);
                _il.Emit(ILOpCode.Or);
                EmitNot();
                break;

            // A number equals itself, and what is not a number does not
            case FloatPredicate.Ord:
                EmitValue(left);
                EmitValue(left);
                _il.Emit(ILOpCode.Ceq);
                EmitValue(right);
                EmitValue(right);
                _il.Emit(ILOpCode.Ceq);
                _il.Emit(ILOpCode.And);
                break;
            case FloatPredicate.Uno:
                EmitValue(left);
                EmitValue(left);
                _il.Emit(ILOpCode.Ceq);
                EmitValue(right);
                EmitValue(right);
                _il.Emit(ILOpCode.Ceq);
                _il.Emit(ILOpCode.And);
                EmitNot();
                break;
        }
    }

    private void EmitIntegerCast(Instruction cast)
    {
        var source = cast.Operands[0];
        var from = CilTypes.Of(source.Type);
        var to = CilTypes.Of(cast.Type);

        // A pointer is an unsigned offset: widening one, or an integer to one, fills with zeros
        bool signed = cast.Op == Opcode.SExt;
        bool widens = cast.Type.IntegerBits > source.Type.IntegerBits;
        if (signed && source is not Constant && source.Type.IntegerBits == 1 && to is CilType.I4 or CilType.I8 && KnownExtension(source, 0) == Extension.Zero)
        {
            // All bits of a condition, which is 0 or 1: two instructions, and no widening by the sign
            EmitValue(source);
            EmitConvert(from, to, signed: false);
            _il.Emit(ILOpCode.Neg);
            return;
        }

        EmitValue(source, !widens ? Extension.Any : signed ? Extension.Sign : Extension.Zero);
        EmitConvert(from, to, signed);
    }

    /// <summary>Converts the integer on the stack from one CIL type to another.</summary>
    private void EmitConvert(CilType from, CilType to, bool signed)
    {
        if (from == to)
        {
            return;
        }

        switch (from, to)
        {
            case (CilType.I4, CilType.I8):
                _il.Emit(signed ? ILOpCode.Conv_i8 : ILOpCode.Conv_u8);
                break;
            case (CilType.I8, CilType.I4):
                _il.Emit(ILOpCode.Conv_i4);
                break;
            case (CilType.I4, CilType.I128):
                _il.Emit(signed ? ILOpCode.Conv_i8 : ILOpCode.Conv_u8);
                Ops(signed ? "SignExtend64To128" : "ZeroExtend64To128", CilType.I128, CilType.I8);
                break;
            case (CilType.I8, CilType.I128):
                Ops(signed ? "SignExtend64To128" : "ZeroExtend64To128", CilType.I128, CilType.I8);
                break;
            case (CilType.I128, CilType.I8):
                Ops("Truncate128To64", CilType.I8, CilType.I128);
                break;
            case (CilType.I128, CilType.I4):
                Ops("Truncate128To64", CilType.I8, CilType.I128);
                _il.Emit(ILOpCode.Conv_i4);
                break;
            default:
                throw new CompileException($"a conversion from {from} to {to}");
        }
    }

    private void EmitBitCast(Instruction cast)
    {
        var from = CilTypes.Of(cast.Operands[0].Type);
        var to = CilTypes.Of(cast.Type);
        EmitValue(cast.Operands[0]);
        EmitReinterpret(from, to);
    }

    /// <summary>Has the bits of the value on the stack be one of another type of the same width.</summary>
    private void EmitReinterpret(CilType from, CilType to)
    {
        switch (from, to)
        {
            case var (a, b) when a == b:
                break;
            case (CilType.I4, CilType.R4):
                KeepFromStoreBefore(from);
                Ops("Int32BitsToSingle", CilType.R4, CilType.I4);
                break;
            case (CilType.R4, CilType.I4):
                Ops("SingleToInt32Bits", CilType.I4, CilType.R4);
                break;
            case (CilType.I8, CilType.R8):
                KeepFromStoreBefore(from);
                Ops("Int64BitsToDouble", CilType.R8, CilType.I8);
                break;
            case (CilType.R8, CilType.I8):
                Ops("DoubleToInt64Bits", CilType.I8, CilType.R8);
                break;
            default:
                throw new CompileException($"a bitcast from {from} to {to}");
        }
    }

    private void EmitFloatCast(Instruction cast)
    {
        var source = cast.Operands[0];
        var to = CilTypes.Of(cast.Type);
        var from = CilTypes.Of(source.Type);
        if (IsHalf(source.Type) || IsHalf(cast.Type))
        {
            EmitHalfCast(cast, from, to);
            return;
        }

        if (IsQuad(source.Type) || IsQuad(cast.Type) || to == CilType.I128 || from == CilType.I128)
        {
            EmitWideFloatCast(cast, from, to);
            return;
        }

        switch (cast.Op)
        {
            case Opcode.FPTrunc or Opcode.FPExt:
                // (conv.r4 and conv.r8 of x64 wait for more than the number: see the runtime's)
                EmitValue(source);
                Ops(to == CilType.R4 ? "DoubleToSingle" : "SingleToDouble", to, from);
                break;

            case Opcode.SIToFP:
                EmitValue(source, Extension.Sign);
                KeepFromStoreBefore(from);
                _il.Emit(to == CilType.R4 ? ILOpCode.Conv_r4 : ILOpCode.Conv_r8);
                break;

            case Opcode.UIToFP:
                EmitValue(source, Extension.Zero);
                KeepFromStoreBefore(from);
                _il.Emit(ILOpCode.Conv_r_un);
                _il.Emit(to == CilType.R4 ? ILOpCode.Conv_r4 : ILOpCode.Conv_r8);
                break;

            case Opcode.FPToSI:
                EmitValue(source);
                _il.Emit(to == CilType.I8 ? ILOpCode.Conv_i8 : ILOpCode.Conv_i4);
                break;

            case Opcode.FPToUI:
                EmitValue(source);
                _il.Emit(to == CilType.I8 ? ILOpCode.Conv_u8 : ILOpCode.Conv_u4);
                break;
        }
    }

    /// <summary>
    /// A number of 16 bits as a float, or the one nearest to another number. The other conversions are made of these
    /// before (<c>FunctionLowering.HalfPromotion</c>).
    /// </summary>
    private void EmitHalfCast(Instruction cast, CilType from, CilType to)
    {
        EmitValue(cast.Operands[0]);
        switch (cast.Op, from, to)
        {
            case (Opcode.FPExt, _, CilType.R4):
                Ops("HalfToSingle", CilType.R4, CilType.I4);
                break;

            case (Opcode.FPTrunc, CilType.R4, _):
                Ops("SingleToHalf", CilType.I4, CilType.R4);
                break;

            case (Opcode.FPTrunc, CilType.R8, _):
                Ops("DoubleToHalf", CilType.I4, CilType.R8);
                break;

            case (Opcode.FPTrunc, CilType.I128, _):
                Ops("F128ToHalf", CilType.I4, CilType.I128);
                break;

            default:
                throw new CompileException($"the instruction '{cast.Op}' from {cast.Operands[0].Type} to {cast.Type} is not supported");
        }
    }

    /// <summary>
    /// A conversion to or from a floating point number of 128 bits, or between a float or a double and an integer of
    /// more than 64: the runtime's, since CIL has neither the number nor the integer.
    /// </summary>
    private void EmitWideFloatCast(Instruction cast, CilType from, CilType to)
    {
        var source = cast.Operands[0];
        bool signed = cast.Op is Opcode.SIToFP or Opcode.FPToSI;
        switch (cast.Op)
        {
            case Opcode.FPExt:
                // A float is a double first, which is exact
                EmitValue(source);
                _il.Emit(ILOpCode.Conv_r8);
                Ops("F64ToF128", CilType.I128, CilType.R8);
                break;

            case Opcode.FPTrunc:
                // Each from the number itself: rounding it to a double and that to a float is not the nearest float
                EmitValue(source);
                Ops(to == CilType.R4 ? "F128ToF32" : "F128ToF64", to, CilType.I128);
                break;

            case Opcode.SIToFP or Opcode.UIToFP:
            {
                EmitValue(source, signed ? Extension.Sign : Extension.Zero);
                string target = IsQuad(cast.Type) ? "F128" : to == CilType.R4 ? "F32" : "F64";
                if (from == CilType.I128)
                {
                    Ops((signed ? "Int128To" : "UInt128To") + target, to, CilType.I128);
                }
                else
                {
                    _il.Emit(signed ? ILOpCode.Conv_i8 : ILOpCode.Conv_u8);
                    Ops((signed ? "Int64To" : "UInt64To") + target, to, CilType.I8);
                }

                break;
            }

            default:
            {
                // To an integer. One of up to 32 bits is cut from the 64 that hold every value it has, of either sign
                EmitValue(source);
                string origin = "F128";
                if (!IsQuad(source.Type))
                {
                    _il.Emit(ILOpCode.Conv_r8);
                    (origin, from) = ("F64", CilType.R8);
                }

                if (to == CilType.I128)
                {
                    Ops(origin + (signed ? "ToInt128" : "ToUInt128"), CilType.I128, from);
                }
                else
                {
                    Ops(origin + (signed || to == CilType.I4 ? "ToInt64" : "ToUInt64"), CilType.I8, from);
                    if (to == CilType.I4)
                    {
                        _il.Emit(ILOpCode.Conv_i4);
                    }
                }

                break;
            }
        }
    }

    private void EmitSelect(Instruction select)
    {
        var type = CilTypes.Of(select.Type);
        Value whenTrue = select.Operands[1], whenFalse = select.Operands[2];
        if (type == CilType.I128)
        {
            EmitValue(whenTrue);
            EmitValue(whenFalse);
            EmitValue(select.Operands[0], Extension.Zero);
            Ops("Select128", type, type, type, CilType.I4);
            return;
        }

        // What && and || of C are where the second half may be computed whatever the first is: the bits themselves
        if (select.Type is IntType { Bits: 1 } && (whenTrue is ConstantInt { IsZero: false } || whenFalse is ConstantInt { IsZero: true }))
        {
            bool isEither = whenTrue is ConstantInt { IsZero: false };
            EmitValue(isEither ? whenFalse : whenTrue);
            EmitValue(select.Operands[0], Extension.Zero);
            _il.Emit(isEither ? ILOpCode.Or : ILOpCode.And);
            return;
        }

        // One value, and the other in its place where the condition holds: the JIT makes a conditional move of
        // that outside a loop and a jump over a move inside one, which is what it makes of a helper that it has
        // inlined. No helper is called for it, since a method that has come to the JIT's limit of locals has
        // nothing inlined into it any more, and a select is then a call. The three are computed in the order they
        // were before, and all of them: one that is computed here may be a call
        int result = RentScratch(type), kept = -1;
        if (IsInlined(whenTrue))
        {
            kept = RentScratch(type);
            EmitValue(whenTrue);
            _il.StoreLocal(kept);
        }

        EmitValue(whenFalse);
        _il.StoreLocal(result);
        var end = _il.DefineLabel();
        EmitValue(select.Operands[0], Extension.Zero);
        _il.Branch(ILOpCode.Brfalse, end);
        if (kept >= 0)
        {
            _il.LoadLocal(kept);
            ReturnScratch(type, kept);
        }
        else
        {
            EmitValue(whenTrue);
        }

        _il.StoreLocal(result);
        _il.MarkLabel(end);
        _il.LoadLocal(result);
        ReturnScratch(type, result);
    }

    /// <summary>
    /// Emits a select, the lesser or the greater of two numbers right in the local of its value: one value is assigned, and the
    /// other over it where that is the one. Where the local has one of the two already (a variable that is assigned under a
    /// condition), there is one assignment alone.
    /// </summary>
    private bool TryEmitChoice(Instruction instruction)
    {
        int local = SlotsOf(instruction)[0];
        var type = CilTypes.Of(instruction.Type);
        var end = _il.DefineLabel();
        if (instruction is CallInst call)
        {
            string operation = BaseName(call.IntrinsicName!);
            var extension = operation[0] == 'u' ? Extension.Zero : Extension.Sign;
            bool least = operation.EndsWith("min", StringComparison.Ordinal);
            var (first, second) = (call.Operands[0], call.Operands[1]);
            if (IsHeldIn(second, local) || (first is Constant && second is not Constant && !IsInlined(second)))
            {
                (first, second) = (second, first);
            }

            if (IsHeldIn(second, local) || Reads(second, local))
            {
                return false;
            }

            EmitValue(first, extension);
            _il.StoreLocal(local);
            int kept = Keep(second, type, extension);
            Load(second, kept, extension);
            _il.LoadLocal(local);
            _il.Branch((operation[0] == 'u', least) switch
            {
                (true, true) => ILOpCode.Bge_un,
                (true, false) => ILOpCode.Ble_un,
                (false, true) => ILOpCode.Bge,
                (false, false) => ILOpCode.Ble,
            }, end);
            Load(second, kept, extension);
            Return(kept, type);
        }
        else
        {
            var (condition, whenTrue, whenFalse) = (instruction.Operands[0], instruction.Operands[1], instruction.Operands[2]);
            bool isTrueThere = IsHeldIn(whenTrue, local), isFalseThere = IsHeldIn(whenFalse, local);
            if (!isTrueThere && !isFalseThere && (Reads(whenTrue, local) || Reads(condition, local)))
            {
                return false;
            }

            var other = isTrueThere ? whenFalse : whenTrue;
            int kept = Keep(other, type, Extension.Any);
            if (!isTrueThere && !isFalseThere)
            {
                EmitValue(whenFalse);
                _il.StoreLocal(local);
            }

            EmitValue(condition, Extension.Zero);
            _il.Branch(isTrueThere ? ILOpCode.Brtrue : ILOpCode.Brfalse, end);
            Load(other, kept, Extension.Any);
            Return(kept, type);
        }

        _il.StoreLocal(local);
        _il.MarkLabel(end);
        return true;

        // (all are computed, before the jump: one that is computed here may be a call)
        int Keep(Value value, CilType type, Extension extension)
        {
            if (!IsInlined(value))
            {
                return -1;
            }

            int kept = RentScratch(type);
            EmitValue(value, extension);
            _il.StoreLocal(kept);
            return kept;
        }

        void Load(Value value, int kept, Extension extension)
        {
            if (kept >= 0)
            {
                _il.LoadLocal(kept);
            }
            else
            {
                EmitValue(value, extension);
            }
        }

        void Return(int kept, CilType type)
        {
            if (kept >= 0)
            {
                ReturnScratch(type, kept);
            }
        }
    }

    /// <summary>Whether a value is held in a local, which has it already then.</summary>
    private bool IsHeldIn(Value value, int local) => value is Instruction instruction && !IsInlined(value) && IsOneOf(instruction, local);

    /// <summary>Whether the code that computes a value here, or takes it from where it is held, reads a local.</summary>
    private bool Reads(Value value, int local)
    {
        if (value is not Instruction instruction)
        {
            return false;
        }

        if (!IsInlined(value))
        {
            return IsOneOf(instruction, local);
        }

        for (int i = 0; i < instruction.Operands.Length; i++)
        {
            // (an access reads the pointer that its address is computed from, which may not be its operand)
            if (Reads(OperandOf(instruction, i), local))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsOneOf(Instruction instruction, int local) => _slots.TryGetValue(instruction, out int[]? slots) && Array.IndexOf(slots, local) >= 0;

    private void EmitGetElementPtr(GetElementPtrInst gep)
    {
        // The constant indices add up to one offset; an index that is a value is multiplied by its element's size
        EmitBaseOfElement(gep);
        bool hasConstant = OffsetOf(gep).Constant != 0 || gep.Operands[0] is Constant || (gep.Operands[0] is GetElementPtrInst from && IsInlined(from) && OffsetOf(from) is (not 0, false));
        IRType type = gep.SourceElementType;
        for (int i = 1; i < gep.Operands.Length; i++)
        {
            var index = gep.Operands[i];
            long size;
            if (i == 1)
            {
                size = type.Size;
            }
            else if (type is StructType structure)
            {
                type = structure.Elements[(int)((ConstantInt)index).ZExtValue];
                continue;
            }
            else
            {
                size = StepInto(ref type);
            }

            if (index is ConstantInt || size == 0)
            {
                continue;
            }

            // (Arm64 scales an index by the size of what is accessed alone. x64 has the address of a table with its constant.)
            bool isPartOfAccess = size <= 8 && _uses[gep.Id] <= 1 && !hasConstant && (gep.Operands[0] is not TableAddress || _accessed[gep.Id] == size);
            if (EmitScaledBits(index, size, isPartOfAccess))
            {
                _il.Emit(ILOpCode.Add);
                continue;
            }

            // The offset is computed in the width of a pointer, whatever the width of the index
            EmitValue(index, Extension.Sign);
            EmitConvert(CilTypes.Of(index.Type), _module.PointerType, signed: true);
            if (size != 1)
            {
                EmitPointerConstant(size);
                _il.Emit(ILOpCode.Mul);
            }

            _il.Emit(ILOpCode.Add);
        }

        // (the accesses add the constant themselves where it was left to them: PlanAddresses)
        long constant = OffsetOf(gep).Constant - _omittedConstant[gep.Id];
        if (constant != 0)
        {
            EmitPointerConstant(constant);
            _il.Emit(ILOpCode.Add);
        }
    }

    /// <summary>
    /// Pushes what a getelementptr adds its indices to. Of a table whose address was computed before the loop, that is this address
    /// on Arm64, and elsewhere it is computed here as without it (<see cref="TablesBeforeLoops"/>).
    /// </summary>
    private void EmitBaseOfElement(GetElementPtrInst gep) => EmitPlaceOrTable(gep.Operands[0]);

    /// <summary>Pushes an address, which may be that of a table from before a loop.</summary>
    private void EmitPlaceOrTable(Value address)
    {
        EmitValue(address);
        if (address is TableAddress table)
        {
            _il.Emit(ILOpCode.Conv_u);
            EmitWhere(isArm: true);
            EmitPlaceOfTable(table, isHeld: false);
            EmitWhere(isArm: false);
            _il.Emit(ILOpCode.Add);
            _il.Emit(ILOpCode.Conv_u8);
        }
    }

    /// <summary>Computes the address of a table or of an array in the frame, for a loop that holds it, or where an element is looked up.</summary>
    private void EmitPlaceOfTable(TableAddress table, bool isHeld)
    {
        if (table.Operands[0] is AllocaInst array)
        {
            EmitFrameAddress();
            if (isHeld)
            {
                // The JIT knows the address of a local wherever it is the value of another, and computes it there again ("propagate VNF_PtrToLoc",
                // optVNBasedFoldConstExpr). This is the same number, since a frame is aligned, and nothing that it knows.
                _il.LoadConstant(-2);
                _il.Emit(ILOpCode.Conv_i);
                _il.Emit(ILOpCode.And);
            }

            EmitAddToAddress(_frameOffsets[array] + table.Offset);
        }
        else
        {
            _il.LoadLocal(MemoryLocal);
            EmitAddToAddress(table.Offset);
        }

        _il.Emit(ILOpCode.Conv_u);
    }

    /// <summary>
    /// Keeps the number on the stack on Arm64, or on every other processor, and makes it zero elsewhere. The JIT knows as it reads
    /// the code which it is: of a product with one it takes the other factor, and one with zero is gone with what it is of.
    /// </summary>
    private void EmitWhere(bool isArm)
    {
        _il.EmitToken(ILOpCode.Call, _module.ArmMethod(null), 0, 1);
        if (!isArm)
        {
            _il.LoadConstant(1);
            _il.Emit(ILOpCode.Xor);
        }

        _il.Emit(ILOpCode.Mul);
    }

    /// <summary>
    /// Emits an index that is some of the bits of a value, times the size of an element, by taking the bits to where the size
    /// puts them, or returns false if it is none.
    /// </summary>
    /// <remarks>
    /// The instructions of an interpreter name their variables so: <c>&amp;base[(code >> 16) &amp; 0xff]</c>, where a variable has 16
    /// bytes, is <c>base + ((code >> 12) &amp; 0xff0)</c>. The JIT makes neither one of the other nor what LLVM has for it on Arm64
    /// (an extended register, shifted), and shifts twice. A size of up to 8 bytes is a part of an access where nothing else is
    /// added to the address, as it is to one in the second of several tables. Then only the bits that are where they belong already are
    /// taken so: <c>shorts[(x >> 1) &amp; 63]</c> needs no shift at all.
    /// </remarks>
    private bool EmitScaledBits(Value index, long size, bool isPartOfAccess)
    {
        if (size == 1 || !long.IsPow2(size))
        {
            return false;
        }

        var bits = index is Instruction { Op: Opcode.ZExt, Type: IntType { Bits: 64 }, Operands: [{ Type: IntType { Bits: 32 } } narrow] } cast && IsInlined(cast) ? narrow : index;
        int scale = BitOperations.Log2((ulong)size);
        if (bits is not Instruction { Op: Opcode.And, Type: IntType { Bits: 32 or 64 } type, Operands: [var number, ConstantInt mask] } masked || !IsInlined(masked))
        {
            return false;
        }

        var kind = CilTypes.Of(type);
        if (number is Instruction { Op: Opcode.LShr, Operands: [var value, ConstantInt by] } shifted && IsInlined(shifted) && by.ZExtValue >= (ulong)scale && by.ZExtValue < (ulong)type.Bits &&
            (!isPartOfAccess || by.ZExtValue == (ulong)scale))
        {
            // (no bit of the mask is lost by its shift, once those are gone that the value has no bits for)
            ulong kept = (mask.ZExtValue & (ulong.MaxValue >> (64 - type.Bits + (int)by.ZExtValue))) << scale;
            EmitValue(value);
            if ((int)by.ZExtValue != scale)
            {
                _il.LoadConstant((int)by.ZExtValue - scale);
                _il.Emit(ILOpCode.Shr_un);
            }

            if (kind == CilType.I8)
            {
                _il.LoadConstant((long)kept);
            }
            else
            {
                _il.LoadConstant((int)(uint)kept);
            }

            _il.Emit(ILOpCode.And);
            EmitConvert(kind, _module.PointerType, signed: false);
            return true;
        }

        // The lowest 8 or 16 bits: a conversion and a shift are one instruction of Arm64 (as in EmitCutAndShift). To shift by up to 3 is a part of an
        // address on x64, with an offset as well: a look-up would take one instruction more there (xz's CRC-64 7% more time)
        if (!isPartOfAccess && mask.ZExtValue is byte.MaxValue or ushort.MaxValue && scale is > 3 and < 16)
        {
            EmitValue(number, Extension.Any);
            _il.Emit(mask.ZExtValue == byte.MaxValue ? ILOpCode.Conv_u1 : ILOpCode.Conv_u2);
            _il.LoadConstant(scale);
            _il.Emit(ILOpCode.Shl);
            EmitConvert(CilType.I4, _module.PointerType, signed: false);
            return true;
        }

        return false;
    }

    // ---- Memory ----

    /// <summary>The prefixes of an access: its alignment where that is less than its size, and volatility.</summary>
    private void EmitAccessPrefixes(int align, long size, bool isVolatile)
    {
        if (align < size && align is 1 or 2 or 4)
        {
            _il.Unaligned(align);
        }

        if (isVolatile)
        {
            _il.Emit(ILOpCode.Volatile);
        }
    }

    /// <summary>
    /// What an address is a multiple of, as the program says; 1 for a volatile access of C, which may not keep to that: LZO copies 4 and 8 bytes from
    /// anywhere to anywhere so. The JIT has an instruction for Arm64 that also orders accesses between threads, which faults at such an address, where machine
    /// code has an ordinary load or store. For an address that may be anything it has an ordinary one and a barrier. (All of a kernel's are aligned.)
    /// </summary>
    private int AlignOf(int align, bool isVolatile, AtomicOrdering ordering) =>
        isVolatile && ordering == AtomicOrdering.NotAtomic && _module.Options.Host != HostKind.Rulidot ? 1 : align;

    private void EmitLoad(LoadInst load)
    {
        if (_module.IsThreadPointer(load.Operands[0]))
        {
            EmitLoadState(_module.ThreadPointerField!);
            return;
        }

        // An atomic load is one the JIT must not move or merge: a volatile one
        EmitAccessAddress(load);
        EmitLoadFromAddress(load.Type, AlignOf(load.Align, load.IsVolatile, load.Ordering), load.IsVolatile || load.Ordering != AtomicOrdering.NotAtomic);
    }

    /// <summary>Whether CIL has an instruction that loads or stores so many bytes, which can be volatile.</summary>
    private static bool IsOneAccess(long size) => size is 1 or 2 or 4 or 8;

    /// <summary>Loads a value of a type from the host address on the stack, zero-extended to its CIL type.</summary>
    private void EmitLoadFromAddress(IRType type, int align, bool isVolatile)
    {
        long size = type.StoreSize;
        switch (type)
        {
            case VectorType vector:
                EmitVectorLoad(vector, isVolatile);
                return;
            case FloatType { Bits: 32 }:
                EmitAccessPrefixes(isVolatile ? 1 : align, size, isVolatile);
                _il.Emit(ILOpCode.Ldind_r4);
                return;
            case FloatType { Bits: 64 }:
                EmitAccessPrefixes(isVolatile ? 1 : align, size, isVolatile);
                _il.Emit(ILOpCode.Ldind_r8);
                return;
        }

        switch (size)
        {
            case 1:
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Ldind_u1);
                break;
            case 2:
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Ldind_u2);
                break;
            case 4:
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Ldind_i4);
                break;
            case 8:
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Ldind_i8);
                break;
            case 3 or 5 or 6 or 7:
                _il.LoadConstant((int)size);
                _il.EmitToken(ILOpCode.Call, _module.Ops("LoadBytes", SigType.Int64, SigType.NativeInt, SigType.Int32), 2, 1);
                if (CilTypes.Of(type) == CilType.I4)
                {
                    _il.Emit(ILOpCode.Conv_i4);
                }

                break;
            case > 8 and < 16:
                _il.LoadConstant((int)size);
                _il.EmitToken(ILOpCode.Call, _module.Ops("LoadBytes128", _module.Sig(CilType.I128), SigType.NativeInt, SigType.Int32), 2, 1);
                break;
            case 16:
                _il.EmitToken(ILOpCode.Call, _module.Ops("Load128", _module.Sig(CilType.I128), SigType.NativeInt), 1, 1);
                break;
            default:
                throw new CompileException($"a load of {type} ({size} bytes) is not supported");
        }

        if (isVolatile && !IsOneAccess(size))
        {
            // (the methods that load these read a part after the other, which the JIT may do once before a loop)
            Ops("ReadBarrier", CilType.Void);
        }

        // A pointer of 32 bits and the like: the CIL type is wider than what was loaded
        if (size == 4 && CilTypes.Of(type) == CilType.I8)
        {
            _il.Emit(ILOpCode.Conv_u8);
        }
    }

    private void EmitStore(StoreInst store)
    {
        var value = store.Operands[0];
        if (IsBarrierWord(store.Operands[1]))
        {
            // (what a barrier's word holds is nobody's to read)
            return;
        }

        if (_module.IsThreadPointer(store.Operands[1]))
        {
            EmitTyped(value, Extension.Any);
            EmitStoreState(_module.ThreadPointerField!, CilType.I8);
            return;
        }

        if (TryEmitElementStore(store) || TryEmitStoreOfHalves(store))
        {
            return;
        }

        EmitAccessAddress(store);

        // An integer whose width is no whole number of bytes is stored with zeros above it
        bool isPartial = value.Type is IntType { Bits: var bits } && bits % 8 != 0;
        EmitTyped(value, isPartial ? Extension.Zero : Extension.Any);
        EmitStoreToAddress(value.Type, AlignOf(store.Align, store.IsVolatile, store.Ordering), store.IsVolatile || store.Ordering != AtomicOrdering.NotAtomic);
        if (store.Ordering == AtomicOrdering.SequentiallyConsistent)
        {
            EmitFence();
        }
    }

    /// <summary>
    /// Before the store of a whole number that the JIT may read from the flags, or before what makes another kind of value of it: has the number computed
    /// on its own. .NET 10 for Arm64 would move the store beside the one before it, and read the flags before they are set
    /// (<see cref="ILBuilder.MayReadFlags"/>).
    /// </summary>
    /// <remarks>
    /// A local alone is not enough, since the JIT puts what is written to a local in the place of its only use. So there are two uses, of which it makes
    /// one later.
    /// </remarks>
    private void KeepFromStoreBefore(CilType type)
    {
        if (!_il.MayReadFlags())
        {
            return;
        }

        int value = RentScratch(type);
        _il.StoreLocal(value);
        _il.LoadLocal(value);
        _il.LoadLocal(value);
        _il.Emit(ILOpCode.And);
        ReturnScratch(type, value);
    }

    /// <summary>Stores the value on the stack through the host address under it.</summary>
    private void EmitStoreToAddress(IRType type, int align, bool isVolatile)
    {
        long size = type.StoreSize;
        if (type is VectorType or FloatType { Bits: not 128 })
        {
            // (what KeepFromStoreBefore is for: a volatile store stays where it is. No instruction reads a number of 128 bits from the flags)
            isVolatile |= _il.MayReadFlags();
        }

        switch (type)
        {
            case VectorType vector:
                EmitVectorStore(vector, isVolatile);
                return;
            case FloatType { Bits: 32 }:
                EmitAccessPrefixes(isVolatile ? 1 : align, size, isVolatile);
                _il.Emit(ILOpCode.Stind_r4);
                return;
            case FloatType { Bits: 64 }:
                EmitAccessPrefixes(isVolatile ? 1 : align, size, isVolatile);
                _il.Emit(ILOpCode.Stind_r8);
                return;
        }

        if (isVolatile && !IsOneAccess(size))
        {
            Ops("WriteBarrier", CilType.Void);
        }

        var cil = CilTypes.Of(type);
        switch (size)
        {
            case 1:
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Stind_i1);
                break;
            case 2:
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Stind_i2);
                break;
            case 4:
                if (cil == CilType.I8)
                {
                    _il.Emit(ILOpCode.Conv_i4);
                }

                KeepFromStoreBefore(CilType.I4);
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Stind_i4);
                break;
            case 8:
                KeepFromStoreBefore(CilType.I8);
                EmitAccessPrefixes(align, size, isVolatile);
                _il.Emit(ILOpCode.Stind_i8);
                break;
            case 3 or 5 or 6 or 7:
                if (cil == CilType.I4)
                {
                    _il.Emit(ILOpCode.Conv_u8);
                }

                _il.LoadConstant((int)size);
                _il.EmitToken(ILOpCode.Call, _module.Ops("StoreBytes", SigType.Void, SigType.NativeInt, SigType.Int64, SigType.Int32), 3, 0);
                break;
            case > 8 and < 16:
                _il.LoadConstant((int)size);
                _il.EmitToken(ILOpCode.Call, _module.Ops("StoreBytes128", SigType.Void, SigType.NativeInt, _module.Sig(CilType.I128), SigType.Int32), 3, 0);
                break;
            case 16:
                _il.EmitToken(ILOpCode.Call, _module.Ops("Store128", SigType.Void, SigType.NativeInt, _module.Sig(CilType.I128)), 2, 0);
                break;
            default:
                throw new CompileException($"a store of {type} ({size} bytes) is not supported");
        }
    }
}
