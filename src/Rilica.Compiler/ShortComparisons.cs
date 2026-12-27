using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Compares a few bytes of memory in place, before a function is lowered, where a program calls <c>memcmp</c> with a constant.</summary>
/// <remarks>
/// <para>It is how C asks whether a name begins with four letters. LLVM's back ends make loads and a comparison of it
/// (<c>ExpandMemCmp.cpp</c>), after the last pass that the IR shows. Here it was a call of the runtime's comparison, which is made for
/// runs of any length (<c>Ops.CompareBlocks</c>).</para>
/// <para>Where the program only asks whether they are equal, the bytes are compared as numbers of up to eight bytes, of which two may
/// have some bytes in common, and all that differs is put together: there is no jump but the program's own. Which one is less is asked
/// of up to eight bytes, as one number with the first byte in its highest place. Bytes that the program never writes, as those of
/// a string literal, are constants.</para>
/// <para>What is called is known by what it does: <c>rilica.memory.compare</c>, as which the C library defines <c>memcmp</c>, or a function
/// that only hands its arguments on to that, as <c>bcmp</c>, which LLVM makes of a comparison for equality.</para>
/// </remarks>
internal sealed class ShortComparisons : FunctionRewriting
{
    /// <summary>How many bytes are compared in place for equality, and for which is less.</summary>
    private const int MostForEquality = 32, MostForOrder = 8;

    /// <summary>What the users of a comparison take: whether two numbers are equal, or which is less.</summary>
    private readonly Dictionary<Instruction, (Value Left, Value Right)> _compared = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    private ShortComparisons(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            if (IsShort(instruction, out _, out _))
            {
                _users[instruction] = [];
            }
        }

        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction compared && _users.TryGetValue(compared, out var users))
                {
                    users.Add(instruction);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Exists(static i => IsShort(i, out _, out _))))
        {
            var comparisons = new ShortComparisons(function);
            comparisons.ReplaceEach(comparisons.Replace);
        }
    }

    /// <summary>Whether an instruction compares so few bytes that they are compared in place, if equality is all that is asked.</summary>
    private static bool IsShort(Instruction instruction, [NotNullWhen(true)] out CallInst? call, out int count)
    {
        (call, count) = (null, 0);
        if (instruction is CallInst { Callee: Function callee, IsMustTail: false, Operands: [_, _, ConstantInt { Value: var length }] } comparison && length <= MostForEquality && IsComparison(callee, 0))
        {
            (call, count) = (comparison, (int)length);
            return true;
        }

        return false;
    }

    private static bool IsComparison(Function function, int depth)
    {
        function = function.Resolved as Function ?? function;
        return function.IsMemoryComparison ||
            (depth < 4 && function is { IsIntrinsic: false, Blocks: [{ Instructions: [CallInst { Callee: Function next, Operands: [var left, var right, var length] } call, Instruction { Op: Opcode.Ret, Operands: [var result] }] }] } &&
                function.Arguments is [var a, var b, var n] && left == a && right == b && length == n && result == call && IsComparison(next, depth + 1));
    }

    private static bool IsForEquality(Instruction user) =>
        user is ICmpInst { Predicate: IntPredicate.Eq or IntPredicate.Ne, Operands: [_, ConstantInt { IsZero: true }] };

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (IsShort(instruction, out var call, out int count))
        {
            var users = _users[instruction];
            bool isForEquality = users.TrueForAll(IsForEquality);
            if (!isForEquality && count > MostForOrder)
            {
                return null;
            }

            if (users.Count == 0)
            {
                Drop(instruction);
                return null;
            }

            if (count == 0)
            {
                return Known(call.Type, 0);
            }

            var (left, right) = _compared[instruction] = isForEquality ? Different(call, count, code) : InOrder(call, count, code);
            if (!users.TrueForAll(IsSign))
            {
                // The number itself. That of two bytes at most is a difference, which is in the range
                return count <= 2
                    ? Append(code, new Instruction { Type = call.Type, Op = Opcode.Sub, Operands = [left, right] })
                    : CallNamed(code, $"llvm.ucmp.i{call.Type.IntegerBits}.i{left.Type.IntegerBits}", call.Type, left, right);
            }

            Drop(instruction);
            return null;
        }

        // Whether the number is less than zero, or more, is whether the one is less than the other
        return IsSign(instruction) && instruction.Operands[0] is Instruction compared && _compared.TryGetValue(compared, out var numbers)
            ? Append(code, new ICmpInst
            {
                Type = instruction.Type,
                Op = Opcode.ICmp,
                Predicate = ((ICmpInst)instruction).Predicate switch
                {
                    IntPredicate.Slt => IntPredicate.Ult,
                    IntPredicate.Sle => IntPredicate.Ule,
                    IntPredicate.Sgt => IntPredicate.Ugt,
                    IntPredicate.Sge => IntPredicate.Uge,
                    var equality => equality,
                },
                Operands = [numbers.Left, numbers.Right],
            })
            : null;
    }

    private static bool IsSign(Instruction user) =>
        user is ICmpInst { Predicate: IntPredicate.Eq or IntPredicate.Ne or IntPredicate.Slt or IntPredicate.Sle or IntPredicate.Sgt or IntPredicate.Sge, Operands: [Instruction, ConstantInt { IsZero: true }] };

    /// <summary>Two numbers that are equal where the bytes are.</summary>
    private (Value Left, Value Right) Different(CallInst call, int count, List<Instruction> code)
    {
        var parts = new List<(int Offset, int Size)>();
        int at = 0;
        for (; count - at >= sizeof(ulong); at += sizeof(ulong))
        {
            parts.Add((at, sizeof(ulong)));
        }

        while (at < count)
        {
            // (a number that begins before what is left, and ends with it, is one instead of two or three)
            int size = (int)BitOperations.RoundUpToPowerOf2((uint)(count - at));
            size = size <= count ? size : size / 2;
            int from = Math.Min(at, count - size);
            parts.Add((from, size));
            at = from + size;
        }

        if (parts is [var (_, only)])
        {
            return (Load(code, call.Operands[0], 0, only), Load(code, call.Operands[1], 0, only));
        }

        var type = FunctionLowering.IntegerOf(8 * Math.Max(4, parts.Max(static part => part.Size)));
        Value? different = null;
        foreach (var (offset, size) in parts)
        {
            Value differs = Append(code, new Instruction
            {
                Type = type,
                Op = Opcode.Xor,
                Operands = [Extend(code, Load(code, call.Operands[0], offset, size), type), Extend(code, Load(code, call.Operands[1], offset, size), type)],
            });
            different = different is null ? differs : Append(code, new Instruction { Type = type, Op = Opcode.Or, Operands = [different, differs] });
        }

        return (different!, Known(type, 0));
    }

    /// <summary>Two numbers of which that is less whose bytes are.</summary>
    private (Value Left, Value Right) InOrder(CallInst call, int count, List<Instruction> code)
    {
        return (Side(call.Operands[0]), Side(call.Operands[1]));

        Value Side(Value from)
        {
            switch (count)
            {
                case 1:
                    return Extend(code, Load(code, from, 0, 1), FunctionLowering.IntegerOf(32));
                case 2:
                    return Extend(code, Swap(Load(code, from, 0, 2)), FunctionLowering.IntegerOf(32));
                case 4 or 8:
                    return Swap(Load(code, from, 0, count));
            }

            // The first half and the last, which may have some bytes in common: where these differ, those before them do or none
            int size = count < 4 ? 2 : 4;
            var type = FunctionLowering.IntegerOf(16 * size);
            var first = Extend(code, Load(code, from, 0, size), type);
            var last = Extend(code, Load(code, from, count - size, size), type);
            return Swap(Combine(code, Opcode.Or, first, Combine(code, Opcode.Shl, last, Known(type, (ulong)(8 * size)))));
        }

        Value Swap(Value number) => number is ConstantInt known
            ? Known(number.Type, Reversed(known.ZExtValue, number.Type.IntegerBits))
            : SwapBytes(code, number);
    }

    private static ulong Reversed(ulong number, int bits) => BinaryPrimitives.ReverseEndianness(number) >> (64 - bits);

    private static Value Extend(List<Instruction> code, Value number, IntType type) =>
        number.Type.IntegerBits == type.Bits ? number
        : number is ConstantInt known ? Known(type, known.ZExtValue)
        : Append(code, new Instruction { Type = type, Op = Opcode.ZExt, Operands = [number] });

    private static Value Combine(List<Instruction> code, Opcode op, Value left, Value right) =>
        left is ConstantInt a && right is ConstantInt b
            ? Known((IntType)left.Type, op == Opcode.Or ? a.ZExtValue | b.ZExtValue : a.ZExtValue << (int)b.ZExtValue)
            : Append(code, new Instruction { Type = left.Type, Op = op, Operands = [left, right] });

    private static ConstantInt Known(IRType type, ulong number) => new() { Type = type, Value = number };

    /// <summary>So many bytes from an offset on, or what they are if they are never written.</summary>
    private Value Load(List<Instruction> code, Value from, int offset, int size)
    {
        var type = FunctionLowering.IntegerOf(8 * size);
        if (BytesOf(from) is { } bytes && offset + size <= bytes.Length)
        {
            ulong number = 0;
            for (int i = size; i-- > 0;)
            {
                number = (number << 8) | bytes[offset + i];
            }

            return Known(type, number);
        }

        var pointer = (PointerType)from.Type;
        from = Now(from);
        if (offset != 0)
        {
            from = Append(code, new GetElementPtrInst
            {
                Type = pointer,
                Op = Opcode.GetElementPtr,
                SourceElementType = FunctionLowering.IntegerOf(8),
                Operands = [from, Known(FunctionLowering.IntegerOf(pointer.Bits), (ulong)offset)],
            });
        }

        return Append(code, new LoadInst { Type = type, Op = Opcode.Load, Align = 1, Operands = [from] });
    }

    /// <summary>The bytes of a constant array.</summary>
    private static byte[]? BytesOf(Value pointer) =>
        pointer is GlobalVariable named && (named.Resolved ?? named) is GlobalVariable { IsConstant: true, IsThreadLocal: false, Initializer: ConstantBytes { Data: var bytes } } variable &&
        !(variable.IsWeakDefinition && named.Resolved is null)
            ? bytes
            : null;
}
