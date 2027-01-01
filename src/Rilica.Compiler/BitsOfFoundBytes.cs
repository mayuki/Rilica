using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Has x64 ask which bytes of a vector were found in its own way, where a program for Arm64 asks for four bits of each.</summary>
/// <remarks>
/// <para>NEON has no instruction that makes an integer of a comparison's result. Programs shift its pairs of bytes by four and cut them in half
/// (<c>vshrn_n_u16</c>), which leaves four bits for each byte: Zstandard's match finder, and searches in memory. x64 has one bit for each byte by one instruction
/// (<c>pmovmskb</c>), and needs four for the other.</para>
/// <para>The integer is a number of either kind, depending on the processor, and so is all that is computed of it: turned by whole bytes, cut to one bit for each byte,
/// and without the lowest of these. Only the place of the first one is a number of the program again. Where the program does anything else with one of them, all stay
/// as they are.</para>
/// </remarks>
internal sealed class BitsOfFoundBytes : FunctionRewriting
{
    /// <summary>The integer of a comparison; that turned to the right by a multiple of four; with one bit of the four for each byte; the place of the lowest bit that is set.</summary>
    internal const string Found = VectorIdioms.Prefix + "found", Turned = Found + ".turned", OneBit = Found + ".one.bit", First = Found + ".first";

    private const int BitsOfAByte = 4;
    private const ulong LowestOfEach = 0x1111_1111_1111_1111;

    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    /// <summary>What is computed of a comparison's integer, with that itself: which of a byte's four bits it has, or null for all of them.</summary>
    private readonly Dictionary<Value, int?> _bits = new(ReferenceEqualityComparer.Instance);

    private BitsOfFoundBytes(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction)
                {
                    (_users.TryGetValue(operand, out var users) ? users : _users[operand] = []).Add(instruction);
                }
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => ComparedOf(instruction) is not null)))
        {
            var bits = new BitsOfFoundBytes(function);
            foreach (var found in bits.Instructions.Where(static instruction => ComparedOf(instruction) is not null).ToArray())
            {
                bits.Follow(found);
            }

            if (bits._bits.Count > 0)
            {
                bits.AskSooner();
                bits.ReplaceEach(bits.Replace);
            }
        }
    }

    /// <summary>The comparison's result of which an instruction makes the integer: 16 bytes, each all ones or 0.</summary>
    private static Value? ComparedOf(Instruction instruction) => BytesOf(instruction) is Instruction
    {
        Op: Opcode.Trunc,
        Type: VectorType { Count: 8, Element: IntType { Bits: 8 } },
        Operands: [Instruction
        {
            Op: Opcode.LShr,
            Type: VectorType { Element: IntType { Bits: 16 } },
            Operands: [Instruction { Op: Opcode.BitCast, Operands: [Instruction { Op: Opcode.SExt, Type: VectorType { Count: 16 } } compared] }, var by],
        }],
    } && compared.Operands[0].Type is VectorType { Element: IntType { Bits: 1 } } && FunctionCompiler.SplatConstant(by) is BitsOfAByte
        ? compared
        : null;

    /// <summary>The vector whose bytes an instruction takes as one integer of 64 bits: at once, or as the only element of another vector, as clang 18 has it.</summary>
    private static Value? BytesOf(Instruction instruction) => instruction switch
    {
        { Op: Opcode.BitCast, Type: IntType { Bits: 64 }, Operands: [var bytes] } => bytes,
        {
            Op: Opcode.ExtractElement,
            Type: IntType { Bits: 64 },
            Operands: [Instruction { Op: Opcode.BitCast, Type: VectorType { Count: 1 }, Operands: [var bytes] }, ConstantInt { IsZero: true }],
        } => bytes,
        _ => null,
    };

    /// <summary>Takes up what is computed of a comparison's integer, unless the program needs the bits themselves of any of it.</summary>
    private void Follow(Instruction found)
    {
        var computed = new Dictionary<Value, int?>(ReferenceEqualityComparer.Instance) { [found] = null };
        var open = new Stack<Instruction>([found]);
        while (open.TryPop(out var of))
        {
            foreach (var user in _users.GetValueOrDefault(of, []))
            {
                switch (user)
                {
                    case ICmpInst { Predicate: IntPredicate.Eq or IntPredicate.Ne, Operands: [_, ConstantInt { IsZero: true }] }:
                        continue;
                    case CallInst { IntrinsicName: { } name, Operands: [_, ConstantInt { IsZero: false }] } when FunctionCompiler.BaseName(name) == "cttz":
                        continue;
                    case { Op: Opcode.Add, Operands: [_, ConstantInt { ZExtValue: ulong.MaxValue }] } when computed[of] is not null && _users.GetValueOrDefault(user, []).TrueForAll(rest => IsWithoutLowest(rest, of)):
                        continue;
                    case CallInst { IntrinsicName: { } name, Operands: [var left, var right, var by] }
                        when FunctionCompiler.BaseName(name) == "fshr" && left == right && by != of && IsOfWholeBytes(by) && Add(user, computed[of]):
                    case { Op: Opcode.And, Operands: [_, ConstantInt { ZExtValue: var mask }] } when computed[of] is null && BitOf(mask) is { } bit && Add(user, bit):
                    case { Op: Opcode.And } when computed[of] is not null && IsWithoutLowest(user, of) && Add(user, computed[of]):
                    case PhiInst when computed[of] is not null && Add(user, computed[of]):
                        continue;
                    default:
                        return;
                }
            }
        }

        // What meets at a phi has to be one of these on every way, or none
        if (!computed.Keys.OfType<PhiInst>().All(phi => Array.TrueForAll(phi.Operands, operand => operand is ConstantInt { IsZero: true } || computed.ContainsKey(operand))))
        {
            return;
        }

        foreach (var (value, bit) in computed)
        {
            _bits[value] = bit;
        }

        bool Add(Instruction value, int? bit)
        {
            if (computed.TryGetValue(value, out int? known))
            {
                return known == bit;
            }

            computed.Add(value, bit);
            open.Push(value);
            return true;
        }
    }

    /// <summary>
    /// Has what asks if any byte was found ask the comparison's integer itself: turned, or cut to one bit for each byte, it is 0 for none as well.
    /// </summary>
    /// <remarks>The processor finds out sooner then that it went on the wrong way.</remarks>
    private void AskSooner()
    {
        foreach (var asked in Instructions.OfType<ICmpInst>())
        {
            while (asked.Operands is [Instruction { Op: Opcode.Call or Opcode.And, Operands: [var of, ..] } bits, var zero] &&
                _bits.ContainsKey(bits) && (bits.Op == Opcode.Call || bits.Operands[1] is ConstantInt))
            {
                asked.Operands = [of, zero];
            }
        }
    }

    private static int? BitOf(ulong mask) => Enumerable.Range(0, BitsOfAByte).Cast<int?>().FirstOrDefault(bit => mask == LowestOfEach << bit);

    /// <summary>Whether it is <c>x &amp; (x - 1)</c>, either way round.</summary>
    private static bool IsWithoutLowest(Instruction instruction, Value of) =>
        instruction is { Op: Opcode.And, Operands: [var left, var right] } &&
        (left == of ? right : right == of ? left : null) is Instruction { Op: Opcode.Add, Operands: [var number, ConstantInt { ZExtValue: ulong.MaxValue }] } && number == of;

    private static bool IsOfWholeBytes(Value count) => count switch
    {
        ConstantInt { ZExtValue: var number } => number % BitsOfAByte == 0,
        Instruction { Op: Opcode.Shl, Operands: [_, ConstantInt { ZExtValue: >= 2 }] } => true,
        Instruction { Op: Opcode.And, Operands: [_, ConstantInt { ZExtValue: var mask }] } when mask % BitsOfAByte == 0 => true,
        Instruction { Op: Opcode.ZExt or Opcode.SExt or Opcode.Trunc, Type: IntType { Bits: >= 2 }, Operands: [var number] } => IsOfWholeBytes(number),
        _ => false,
    };

    private CallInst? Replace(Instruction instruction, List<Instruction> code)
    {
        var number = instruction.Type;
        if (_bits.ContainsKey(instruction))
        {
            return instruction switch
            {
                CallInst => CallNamed(code, $"llvm.{Turned}.i64", number, instruction.Operands[0], instruction.Operands[2]),
                { Op: Opcode.And, Operands: [_, ConstantInt] } => CallNamed(code, $"llvm.{OneBit}.i64", number, instruction.Operands),
                _ => ComparedOf(instruction) is { } compared ? CallNamed(code, $"llvm.{Found}.v16i8", number, compared) : null,
            };
        }

        return instruction is CallInst { IntrinsicName: { } name, Operands: [var of, ..] } && _bits.TryGetValue(of, out int? bit) && FunctionCompiler.BaseName(name) == "cttz"
            ? CallNamed(code, $"llvm.{First}.i64", number, of, new ConstantInt { Type = number, Value = (ulong)(bit ?? 0) })
            : null;
    }
}
