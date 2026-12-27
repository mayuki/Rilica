using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Computes the parts of a product of 128 bits whose factors have 64 by themselves, before a function is compiled:
/// <c>(unsigned __int128)a * b >> 64</c> is how C asks for the upper half, and what AArch64's <c>umulh</c> gives.
/// </summary>
/// <remarks>
/// A number of 128 bits is a structure of .NET's, and each step with one a method. In a function with hundreds of such
/// products, as OpenSSL's arithmetic with long numbers has them, the JIT stops putting methods in line, and every product
/// was four calls. The upper half alone is one instruction, and the lower one a product of 64 bits.
/// </remarks>
internal sealed class WideProducts : FunctionRewriting
{
    /// <summary>The upper half of the product of two numbers of 64 bits, without a sign and with one.</summary>
    internal const string Upper = "rilica.product.upper", UpperSigned = Upper + ".signed";

    private const int Half = 64;

    private readonly IntType _int64 = new() { Bits = Half, Size = 8, StoreSize = 8, Align = 8 };
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, Parts> _parts = new(ReferenceEqualityComparer.Instance);

    /// <summary>What computes the two halves of a product, and what that takes.</summary>
    /// <param name="Before">What makes numbers of 64 bits of the factors.</param>
    private sealed record Parts(List<Instruction> Before, Instruction Lower, Instruction Upper);

    private WideProducts(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction && IsWide(operand))
                {
                    if (!_users.TryGetValue(operand, out var users))
                    {
                        _users.Add(operand, users = []);
                    }

                    users.Add(instruction);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => i.Op == Opcode.Mul && IsWide(i))))
        {
            new WideProducts(function).Run();
        }
    }

    private static bool IsWide(Value value) => value.Type is IntType { Bits: 2 * Half };

    private void Run()
    {
        foreach (var product in Instructions.Where(static i => i.Op == Opcode.Mul && IsWide(i)).ToList())
        {
            if (_users.TryGetValue(product, out var users) && users.TrueForAll(user => IsCut(user) || (CountOf(user, product) > 0 && _users[user].TrueForAll(IsCut))))
            {
                Split(product);
            }
        }

        if (_parts.Count > 0)
        {
            ReplaceEach(Replace);
        }

        // (a shift that nothing uses is not of interest: it has no users)
        int CountOf(Instruction user, Value product) => _users.ContainsKey(user) ? CountOfShift(user, product) : 0;
    }

    /// <summary>Whether an instruction takes no more of a number than its lower half.</summary>
    private static bool IsCut(Instruction user) => user is { Op: Opcode.Trunc, Type: IntType { Bits: <= Half } };

    /// <summary>By how many bits an instruction shifts a value to the right, or 0 where it does something else.</summary>
    private static int CountOfShift(Instruction user, Value value) =>
        user is { Op: Opcode.LShr or Opcode.AShr, Operands: [var shifted, ConstantInt { Value: var count }] } && ReferenceEquals(shifted, value) && count < 2 * Half ? (int)count : 0;

    private void Split(Instruction product)
    {
        Value left = product.Operands[0], right = product.Operands[1];
        bool isUnsigned = IsNumber(left, isSigned: false) && IsNumber(right, isSigned: false);
        if (!isUnsigned && !(IsNumber(left, isSigned: true) && IsNumber(right, isSigned: true)))
        {
            return;
        }

        var before = new List<Instruction>();
        Value[] factors = [NumberOf(left, before), NumberOf(right, before)];
        var type = new FunctionType { Return = _int64, Params = [_int64, _int64] };
        _parts.Add(product, new Parts(
            before,
            Do(Opcode.Mul, factors),
            new CallInst
            {
                Type = _int64,
                Op = Opcode.Call,
                FunctionType = type,
                Callee = new Function { Type = Function.Parent.PointerType, Name = $"llvm.{(isUnsigned ? Upper : UpperSigned)}", FunctionType = type, Linkage = Linkage.External },
                Operands = factors,
            }));
        Drop(product);
        _users[product].Where(static user => !IsCut(user)).ToList().ForEach(Drop);
    }

    /// <summary>Whether a factor is a number of 64 bits that was extended, with its sign or without one.</summary>
    private static bool IsNumber(Value factor, bool isSigned) => factor switch
    {
        ConstantInt { Value: var number } => isSigned ? (Int128)number >= long.MinValue && (Int128)number <= long.MaxValue : number <= ulong.MaxValue,
        Instruction { Op: Opcode.SExt, Operands: [{ Type: IntType { Bits: <= Half } }] } => isSigned,

        // (one of fewer bits without a sign is one with a sign as well, and not negative)
        Instruction { Op: Opcode.ZExt, Operands: [{ Type: IntType { Bits: var bits } }] } => bits < Half || (bits == Half && !isSigned),
        _ => false,
    };

    private Value NumberOf(Value factor, List<Instruction> code)
    {
        if (factor is ConstantInt { Value: var number })
        {
            return Number((ulong)number);
        }

        var extension = (Instruction)factor;
        return extension.Operands[0].Type is IntType { Bits: Half } ? extension.Operands[0] : Append(code, Do(extension.Op, extension.Operands[0]));
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (_parts.TryGetValue(instruction, out var made))
        {
            code.AddRange(made.Before);
            if (_users[instruction].Exists(user => CountOfShift(user, instruction) < Half))
            {
                code.Add(made.Lower);
            }

            if (_users[instruction].Exists(static user => !IsCut(user)))
            {
                code.Add(made.Upper);
            }

            return null;
        }

        if (!IsCut(instruction) || instruction.Operands[0] is not Instruction from)
        {
            return null;
        }

        int count = 0;
        if (!_parts.TryGetValue(from, out var parts))
        {
            if (from.Operands is not [Instruction product, _] || !_parts.TryGetValue(product, out parts))
            {
                return null;
            }

            count = CountOfShift(from, product);
        }

        Value value = count switch
        {
            0 => parts.Lower,
            < Half => Append(code, Do(
                Opcode.Or, Append(code, Do(Opcode.LShr, parts.Lower, Number((uint)count))), Append(code, Do(Opcode.Shl, parts.Upper, Number((uint)(Half - count)))))),
            Half => parts.Upper,
            _ => Append(code, Do(from.Op, parts.Upper, Number((uint)(count - Half)))),
        };
        return instruction.Type is IntType { Bits: Half }
            ? value
            : Append(code, new Instruction { Type = instruction.Type, Op = Opcode.Trunc, Operands = [value] });
    }

    private Instruction Do(Opcode op, params Value[] operands) => new() { Type = _int64, Op = op, Operands = operands };

    private ConstantInt Number(ulong value) => new() { Type = _int64, Value = value };
}
