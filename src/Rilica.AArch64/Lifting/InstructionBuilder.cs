using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// Writes instructions of the IR at the end of a block. What can be computed at once, or is one of the operands, is no
/// instruction: machine code says much in several steps that is one thing (<c>movz</c> and <c>movk</c>, <c>mov</c> as
/// <c>orr</c> with zero, a register of 32 bits as the lower half of one of 64), and the compiler knows its patterns in the
/// form that clang writes.
/// </summary>
/// <param name="declare">Gives the function of a name that LLVM or the compiler gives a meaning to.</param>
internal sealed partial class InstructionBuilder(Func<string, FunctionType, Function> declare)
{
    /// <summary>The block that is written to.</summary>
    public BasicBlock Block { get; set; } = null!;

    // ---- Constants ----

    public static ConstantInt Constant(IRType type, UInt128 value) => IRTypes.Constant((IntType)type, value);

    // (a literal could be either, and neither is the better one)
    [OverloadResolutionPriority(1)]
    public static ConstantInt Constant(IRType type, long value) => IRTypes.Constant((IntType)type, (UInt128)(Int128)value);

    public static ConstantInt Truth(bool value) => IRTypes.Constant(IRTypes.I1, value ? UInt128.One : UInt128.Zero);

    /// <summary>A value that machine code leaves open: what a register has that nothing was put into.</summary>
    public static ConstantUndef Undefined(IRType type) => new() { Type = type };

    public static bool IsZero(Value value) => value is ConstantInt { IsZero: true } or ConstantZero;

    private static bool IsAllOnes(Value value) =>
        value is ConstantInt constant ? constant.Value == Mask(constant.Bits) : value is ConstantBytes bytes && !bytes.Data.AsSpan().ContainsAnyExcept((byte)0xFF);

    private static UInt128 Mask(int bits) => bits >= 128 ? UInt128.MaxValue : (UInt128.One << bits) - 1;

    private static Int128 Signed(ConstantInt constant)
    {
        int shift = 128 - constant.Bits;
        return (Int128)(constant.Value << shift) >> shift;
    }

    private static bool AreConstants(Value left, Value right, [NotNullWhen(true)] out ConstantInt? one, [NotNullWhen(true)] out ConstantInt? other)
    {
        (one, other) = (left as ConstantInt, right as ConstantInt);
        return one is not null && other is not null;
    }

    // ---- Instructions ----

    /// <summary>Appends an instruction to the block.</summary>
    public T Append<T>(T instruction)
        where T : Instruction
    {
        instruction.Parent = Block;
        Block.Instructions.Add(instruction);
        return instruction;
    }

    private Instruction Append(Opcode op, IRType type, params Value[] operands) =>
        Append(new Instruction { Op = op, Type = type, Operands = operands });

    /// <summary>
    /// Whether the first of two operands that may change places belongs after the second: a number comes last, and an address
    /// of the program's data after what the program computes.
    /// </summary>
    private static bool IsBeforeItsPlace(Value left, Value right) => left is IR.Constant && (left is ConstantInt || right is not IR.Constant);

    public Value Add(Value left, Value right)
    {
        if (IsBeforeItsPlace(left, right))
        {
            (left, right) = (right, left);
        }

        if (IsZero(right))
        {
            return left;
        }

        if (AreConstants(left, right, out var one, out var other))
        {
            return Constant(left.Type, unchecked(one.Value + other.Value));
        }

        if (right is ConstantInt by)
        {
            // An address of the program's data stays one constant, and steps one after another are one step
            if (left is ConstantExpr { Op: Opcode.PtrToInt, Operands: [var pointer] } && left.Type is IntType { Bits: 64 })
            {
                return IRTypes.Number(PlaceAfter(pointer, by.SExtValue));
            }

            if (left is Instruction { Op: Opcode.Add, Operands: [var first, ConstantInt before] })
            {
                return Add(first, Constant(left.Type, unchecked(before.Value + by.Value)));
            }
        }

        return Append(Opcode.Add, left.Type, left, right);
    }

    /// <summary>The place that is some bytes after one that may be such a place itself.</summary>
    private static IR.Constant PlaceAfter(IR.Constant pointer, long offset) =>
        pointer is ConstantExpr { Op: Opcode.GetElementPtr, SourceElementType: IntType { Bits: 8 }, Operands: [var start, ConstantInt before] }
            ? IRTypes.Place(start, unchecked(before.SExtValue + offset))
            : IRTypes.Place(pointer, offset);

    public Value Subtract(Value left, Value right)
    {
        if (right is ConstantInt by)
        {
            return Add(left, Constant(right.Type, unchecked(UInt128.Zero - by.Value)));
        }

        return ReferenceEquals(left, right) ? Zero(left.Type) : Append(Opcode.Sub, left.Type, left, right);
    }

    public Value Multiply(Value left, Value right) =>
        IsZero(left) || IsZero(right) ? Zero(left.Type)
        : AreConstants(left, right, out var one, out var other) ? Constant(left.Type, unchecked(one.Value * other.Value))
        : left is ConstantInt { Value: var first } && first == UInt128.One ? right
        : right is ConstantInt { Value: var second } && second == UInt128.One ? left
        : Append(Opcode.Mul, left.Type, left, right);

    public Value And(Value left, Value right)
    {
        if (IsBeforeItsPlace(left, right))
        {
            (left, right) = (right, left);
        }

        if (Known(left, right, static (one, other) => one & other) is { } known)
        {
            return known;
        }

        if (IsZero(right))
        {
            return right;
        }

        if (IsAllOnes(right) || ReferenceEquals(left, right) || (right is ConstantInt mask && (PossibleBits(left) & ~mask.Value) == UInt128.Zero))
        {
            return left;
        }

        return Append(Opcode.And, left.Type, left, right);
    }

    public Value Or(Value left, Value right)
    {
        if (IsBeforeItsPlace(left, right))
        {
            (left, right) = (right, left);
        }

        return Known(left, right, static (one, other) => one | other) is { } known ? known
            : IsZero(right) || ReferenceEquals(left, right) ? left
            : IsAllOnes(right) ? right
            : Append(Opcode.Or, left.Type, left, right);
    }

    public Value Xor(Value left, Value right)
    {
        if (IsBeforeItsPlace(left, right))
        {
            (left, right) = (right, left);
        }

        if (Known(left, right, static (one, other) => one ^ other) is { } known)
        {
            return known;
        }

        if (IsZero(right))
        {
            return left;
        }

        if (ReferenceEquals(left, right))
        {
            return Zero(left.Type);
        }

        if (IsAllOnes(right) && left is Instruction { Op: Opcode.Xor, Operands: [var turned, var by] } && IsAllOnes(by))
        {
            return turned;
        }

        return Append(Opcode.Xor, left.Type, left, right);
    }

    /// <summary>All bits turned.</summary>
    public Value Not(Value value) => value switch
    {
        ICmpInst comparison => Append(new ICmpInst { Op = Opcode.ICmp, Type = IRTypes.I1, Operands = comparison.Operands, Predicate = Opposite(comparison.Predicate) }),

        // (the numbers of the predicates are the cases in which they hold)
        FCmpInst comparison => Compare(FloatPredicate.True - (int)comparison.Predicate, comparison.Operands[0], comparison.Operands[1]),
        _ => Xor(value, NumberFor(value.Type, UInt128.MaxValue)),
    };

    /// <summary>A shift by a number that is smaller than the width.</summary>
    public Value Shift(Opcode op, Value value, Value by)
    {
        if (IsZero(by) || IsZero(value))
        {
            return value;
        }

        if (AreConstants(value, by, out var number, out var count))
        {
            int bits = (int)count.Value;
            return Constant(value.Type, op switch
            {
                Opcode.Shl => number.Value << bits,
                Opcode.LShr => number.Value >> bits,
                _ => (UInt128)(Signed(number) >> bits),
            });
        }

        return Append(op, value.Type, value, by);
    }

    public Value Shift(Opcode op, Value value, int by) => Shift(op, value, NumberFor(value.Type, (UInt128)by));

    /// <summary>
    /// The bits that may be one in a value: what is known without looking far, for the masks that a byte or a half of a
    /// register gets though it has nothing above.
    /// </summary>
    internal static UInt128 PossibleBits(Value value) => value switch
    {
        ConstantInt constant => constant.Value,
        Instruction { Op: Opcode.ZExt, Operands: [var narrow] } => PossibleBits(narrow),
        Instruction { Op: Opcode.And, Operands: [_, ConstantInt mask] } => mask.Value,
        Instruction { Op: Opcode.LShr, Operands: [{ Type: IntType type }, ConstantInt { Value: var by }] } when by < (UInt128)type.Bits => Mask(type.Bits - (int)by),
        _ => Mask(value.Type.IntegerBits),
    };

    // ---- Widths ----

    public Value Truncate(Value value, IntType type)
    {
        int from = value.Type.IntegerBits;
        return from == type.Bits ? value : value switch
        {
            ConstantInt constant => Constant(type, constant.Value),
            Instruction { Op: Opcode.ZExt or Opcode.SExt, Operands: [var narrow] } extension => narrow.Type.IntegerBits switch
            {
                var bits when bits == type.Bits => narrow,
                var bits when bits > type.Bits => Truncate(narrow, type),
                _ => extension.Op == Opcode.ZExt ? ZeroExtend(narrow, type) : SignExtend(narrow, type),
            },
            Instruction { Op: Opcode.Trunc, Operands: [var wide] } => Truncate(wide, type),
            _ => Append(Opcode.Trunc, type, value),
        };
    }

    public Value ZeroExtend(Value value, IntType type) =>
        value.Type.IntegerBits == type.Bits ? value
        : value is ConstantInt constant ? Constant(type, constant.Value)
        : value is Instruction { Op: Opcode.ZExt, Operands: [var narrow] } ? Append(Opcode.ZExt, type, narrow)
        : Append(Opcode.ZExt, type, value);

    public Value SignExtend(Value value, IntType type) =>
        value.Type.IntegerBits == type.Bits ? value
        : value is ConstantInt constant ? Constant(type, (UInt128)Signed(constant))
        : value is Instruction { Op: Opcode.SExt, Operands: [var narrow] } ? Append(Opcode.SExt, type, narrow)
        : value is Instruction { Op: Opcode.ZExt, Operands: [var positive] } && positive.Type.IntegerBits < value.Type.IntegerBits ? ZeroExtend(positive, type)
        : Append(Opcode.SExt, type, value);

    // ---- Comparisons ----

    public Value Compare(IntPredicate predicate, Value left, Value right)
    {
        if (AreConstants(left, right, out var one, out var other))
        {
            return Truth(predicate switch
            {
                IntPredicate.Eq => one.Value == other.Value,
                IntPredicate.Ne => one.Value != other.Value,
                IntPredicate.Ugt => one.Value > other.Value,
                IntPredicate.Uge => one.Value >= other.Value,
                IntPredicate.Ult => one.Value < other.Value,
                IntPredicate.Ule => one.Value <= other.Value,
                IntPredicate.Sgt => Signed(one) > Signed(other),
                IntPredicate.Sge => Signed(one) >= Signed(other),
                IntPredicate.Slt => Signed(one) < Signed(other),
                _ => Signed(one) <= Signed(other),
            });
        }

        if (IsZero(right))
        {
            switch (predicate)
            {
                case IntPredicate.Uge:
                    return Truth(true);
                case IntPredicate.Ult:
                    return Truth(false);

                // What a condition was made a number of (cset) is that condition
                case IntPredicate.Eq or IntPredicate.Ne when left is Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: 1 } } condition] }:
                    return predicate == IntPredicate.Ne ? condition : Not(condition);
            }
        }

        return Append(new ICmpInst { Op = Opcode.ICmp, Type = IRTypes.I1, Operands = [left, right], Predicate = predicate });
    }

    private static IntPredicate Opposite(IntPredicate predicate) => predicate switch
    {
        IntPredicate.Eq => IntPredicate.Ne,
        IntPredicate.Ne => IntPredicate.Eq,
        IntPredicate.Ugt => IntPredicate.Ule,
        IntPredicate.Uge => IntPredicate.Ult,
        IntPredicate.Ult => IntPredicate.Uge,
        IntPredicate.Ule => IntPredicate.Ugt,
        IntPredicate.Sgt => IntPredicate.Sle,
        IntPredicate.Sge => IntPredicate.Slt,
        IntPredicate.Slt => IntPredicate.Sge,
        _ => IntPredicate.Sgt,
    };

    public Value Select(Value condition, Value whenTrue, Value whenFalse)
    {
        if (condition is ConstantInt known)
        {
            return known.IsZero ? whenFalse : whenTrue;
        }

        if (ReferenceEquals(whenTrue, whenFalse))
        {
            return whenTrue;
        }

        if (whenTrue.Type is IntType { Bits: 1 })
        {
            if (whenTrue is ConstantInt first)
            {
                return first.IsZero ? And(Not(condition), whenFalse) : Or(condition, whenFalse);
            }

            if (whenFalse is ConstantInt second)
            {
                return second.IsZero ? And(condition, whenTrue) : Or(Not(condition), whenTrue);
            }
        }

        return Append(Opcode.Select, whenTrue.Type, condition, whenTrue, whenFalse);
    }

    // ---- Division ----

    /// <summary>A division whose divisor is never zero, and whose result the type has.</summary>
    public Value Divide(bool signed, Value left, Value right) => Append(signed ? Opcode.SDiv : Opcode.UDiv, left.Type, left, right);

    // ---- Memory ----

    /// <summary>The pointer that a register's number is, some bytes further on.</summary>
    public Value PointerTo(Value number, long offset)
    {
        if (number is ConstantExpr { Op: Opcode.PtrToInt, Operands: [var place] })
        {
            return PlaceAfter(place, offset);
        }

        if (number is Instruction { Op: Opcode.Add, Operands: [var start, ConstantInt by] } && start is not IR.Constant)
        {
            (number, offset) = (start, unchecked(by.SExtValue + offset));
        }

        return Step(number is Instruction { Op: Opcode.PtrToInt, Operands: [var known] } ? known : Append(Opcode.IntToPtr, IRTypes.Pointer, number), offset);
    }

    /// <summary>A load of any alignment, as those of machine code are.</summary>
    public Value Load(IRType type, Value pointer) =>
        Append(new LoadInst { Op = Opcode.Load, Type = type, Operands = [pointer], Align = 1 });

    public void Store(Value value, Value pointer) => StoreAligned(value, pointer, align: 1);

    public Value LoadAligned(IRType type, Value pointer, int align) =>
        Append(new LoadInst { Op = Opcode.Load, Type = type, Operands = [pointer], Align = align });

    public Instruction StoreAligned(Value value, Value pointer, int align) =>
        Append(new StoreInst { Op = Opcode.Store, Type = IRTypes.Void, Operands = [value, pointer], Align = align });

    /// <summary>A load that is done once where it is, whatever other threads do. (The address is one that the size divides.)</summary>
    public Value LoadInOrder(IRType type, Value pointer, AtomicOrdering ordering) =>
        Append(new LoadInst { Op = Opcode.Load, Type = type, Operands = [pointer], Align = (int)type.Size, Ordering = ordering });

    public void StoreInOrder(Value value, Value pointer, AtomicOrdering ordering) =>
        Append(new StoreInst { Op = Opcode.Store, Type = IRTypes.Void, Operands = [value, pointer], Align = (int)value.Type.Size, Ordering = ordering });

    /// <summary>Stores a value if another one is there, in one step.</summary>
    public (Value Found, Value IsStored) CompareExchange(Value pointer, Value expected, Value value)
    {
        var both = Append(new AtomicCmpXchgInst
        {
            Op = Opcode.AtomicCmpXchg,
            Type = IRTypes.Packed([value.Type, IRTypes.I1]),
            Operands = [pointer, expected, value],
            SuccessOrdering = AtomicOrdering.SequentiallyConsistent,
            FailureOrdering = AtomicOrdering.SequentiallyConsistent,
        });
        return (ExtractLeaf(both, [0], value.Type), ExtractLeaf(both, [1], IRTypes.I1));
    }

    /// <summary>Changes a number in memory in one step, and gives what it was.</summary>
    public Value ReadModifyWrite(AtomicRMWOp operation, Value pointer, Value value) => Append(new AtomicRMWInst
    {
        Op = Opcode.AtomicRMW,
        Type = value.Type,
        Operands = [pointer, value],
        Operation = operation,
        Ordering = AtomicOrdering.SequentiallyConsistent,
    });

    /// <summary>A place some bytes after a pointer that is one of the IR.</summary>
    public Value Step(Value pointer, long offset) => offset == 0 ? pointer : Append(new GetElementPtrInst
    {
        Op = Opcode.GetElementPtr,
        Type = IRTypes.Pointer,
        SourceElementType = IRTypes.I8,
        Operands = [pointer, Constant(IRTypes.I64, offset)],
    });

    // ---- Other ----

    public Value NumberOf(Value pointer) => pointer switch
    {
        IR.Constant constant => IRTypes.Number(constant),
        Instruction { Op: Opcode.IntToPtr, Operands: [var number] } => number,
        _ => Append(Opcode.PtrToInt, IRTypes.I64, pointer),
    };

    public Value Convert(Opcode op, Value value, IRType type) => Append(op, type, value);

    public Value ExtractLeaf(Value aggregate, int[] path, IRType type) =>
        path.Length == 0 ? aggregate : Append(new ExtractValueInst { Op = Opcode.ExtractValue, Type = type, Operands = [aggregate], Indices = path });

    /// <summary>Gives a function a variable.</summary>
    /// <param name="entry">The function's first block, which begins with it then.</param>
    public static Value Allocate(BasicBlock entry, IRType type, int align)
    {
        var variable = new AllocaInst
        {
            Op = Opcode.Alloca,
            Type = IRTypes.Pointer,
            AllocatedType = type,
            Align = align,
            Operands = [Constant(IRTypes.I32, 1)],
            Parent = entry,
        };
        entry.Instructions.Insert(0, variable);
        return variable;
    }

    public Value InsertLeaf(Value aggregate, Value leaf, int[] path) =>
        path.Length == 0 ? leaf : Append(new InsertValueInst { Op = Opcode.InsertValue, Type = aggregate.Type, Operands = [aggregate, leaf], Indices = path });

    /// <summary>A number rotated to the right, or the upper bits of one and the lower of another (<c>llvm.fshr</c>).</summary>
    public Value RotateRight(Value upper, Value lower, Value by)
    {
        if (by is ConstantInt constant)
        {
            int bits = upper.Type.IntegerBits, count = (int)(constant.Value % (UInt128)bits);
            if (count == 0)
            {
                return lower;
            }

            if (AreConstants(upper, lower, out var high, out var low))
            {
                return Constant(upper.Type, (high.Value << (bits - count)) | (low.Value >> count));
            }
        }

        return Call($"llvm.fshr.{upper.Type}", upper.Type, upper, lower, by);
    }

    /// <summary>A call of a function that LLVM or the compiler gives a meaning to.</summary>
    public Value Call(string name, IRType result, params Value[] arguments)
    {
        var type = new FunctionType { Return = result, Params = [.. arguments.Select(static argument => argument.Type)] };
        return Call(declare(name, type), type, [], arguments);
    }

    /// <summary>A call of a function, or of what a pointer points to.</summary>
    /// <param name="hasList">Whether the last argument is all the variable ones (<see cref="CallInst.HasList"/>).</param>
    public Value Call(Value callee, FunctionType type, ParameterAttributes[] attributes, Value[] arguments, bool hasList = false) => Append(new CallInst
    {
        Op = Opcode.Call,
        Type = type.Return,
        FunctionType = type,
        ArgumentAttributes = attributes,
        Callee = callee,
        Operands = arguments,
        HasList = hasList,
    });

    /// <summary>The number of leading zeros; that of zero is the width.</summary>
    public Value CountLeadingZeros(Value value) => value is ConstantInt constant
        ? Constant(value.Type, (UInt128)((int)UInt128.LeadingZeroCount(constant.Value) - (128 - constant.Bits)))
        : Call($"llvm.ctlz.{value.Type}", value.Type, value, Truth(false));

    // ---- Ends of blocks ----

    public void Branch(BasicBlock target) => Append(new BranchInst { Op = Opcode.Br, Type = IRTypes.Void, TrueTarget = target });

    /// <summary>
    /// A branch on a condition. (One that is known is not made a branch to the one block: which blocks lead to which is
    /// settled before the instructions are written.)
    /// </summary>
    public void Branch(Value condition, BasicBlock whenTrue, BasicBlock whenFalse) =>
        Append(new BranchInst { Op = Opcode.Br, Type = IRTypes.Void, Operands = [condition], TrueTarget = whenTrue, FalseTarget = whenFalse });

    /// <summary>A branch by a number: to the block of each that there is one for, and else to the last.</summary>
    public void Switch(Value number, IEnumerable<(long Number, BasicBlock Target)> targets, BasicBlock other) => Append(new SwitchInst
    {
        Op = Opcode.Switch,
        Type = IRTypes.Void,
        Operands = [number],
        Cases = [.. targets.Select(target => (Constant(number.Type, target.Number), target.Target))],
        DefaultTarget = other,
    });

    public void Return(Value? value) => Append(new Instruction { Op = Opcode.Ret, Type = IRTypes.Void, Operands = value is null ? [] : [value] });

    /// <summary>Ends the block where the program does not go on: the instruction is illegal, or there is none.</summary>
    public void Trap()
    {
        Call("llvm.trap", IRTypes.Void);
        Append(new Instruction { Op = Opcode.Unreachable, Type = IRTypes.Void });
    }

    /// <summary>Something that is not translated.</summary>
    public void Unsupported(string description, string place, string? note) =>
        Append(new UnsupportedInst { Op = Opcode.Unsupported, Type = IRTypes.Void, Description = description, Place = place, Note = note });
}
