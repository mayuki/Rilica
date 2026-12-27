using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>The arithmetic of vectors of integers.</summary>
/// <remarks>
/// <para>
/// What an instruction computes is said by its name, and by its group which elements it takes: those of two registers in
/// their places, one element of the second for all of the first, or those of a half that become twice as wide. So each of
/// the names is here once.
/// </para>
/// <para>
/// What the IR has no instruction for is an intrinsic of LLVM's, which has the instruction's name
/// (<c>llvm.aarch64.neon.sqadd</c>).
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    /// <summary>A call of an intrinsic with the name of an instruction, or with the one that clang uses for it.</summary>
    private Value Neon(string name, IRType result, params Value[] arguments)
    {
        string types = IRTypes.NameOf(result);
        if (Array.Find(arguments, argument => argument.Type is VectorType or FloatType && !IRTypes.AreSame(argument.Type, result)) is { } other)
        {
            types += $".{IRTypes.NameOf(other.Type)}";
        }

        return _build.Call($"llvm.aarch64.neon.{name}.{types}", result, arguments);
    }

    /// <summary>A vector with as many elements that are twice as wide.</summary>
    private static VectorType Wider(VectorType type) => IRTypes.Vector(IRTypes.OfBits(type.Element.IntegerBits * 2), type.Count);

    /// <summary>Whether an instruction is for a number by itself, which is the lowest element of its registers.</summary>
    private static bool IsOfOneNumber(A64Instruction instruction) =>
        instruction.Group is A64Group.asisdsame or A64Group.asisdmisc or A64Group.asisdshf or A64Group.asisdelem or A64Group.asisddiff or A64Group.asisdsame2 or
            A64Group.asisdpair or A64Group.asisdsamefp16 or A64Group.asisdmiscfp16;

    /// <summary>Writes what was computed: all of it, or the lowest element where the instruction is for one.</summary>
    private void WriteComputed(A64Instruction instruction, Value value)
    {
        if (IsOfOneNumber(instruction))
        {
            var element = ((VectorType)value.Type).Element;
            value = element.IntegerBits < 64 ? _build.Extract(value, 0) : value.Type.Size == 8 ? value : _build.LowerHalf(value, IRTypes.VectorOf(64, 8));
        }

        WriteVector(instruction.Rd, value);
    }

    /// <summary>The vector that an instruction is for, or one that begins with the number that it is for.</summary>
    private static VectorType TypeOfElements(A64Instruction instruction) =>
        IsOfOneNumber(instruction) ? IRTypes.VectorOf(8 << (int)instruction.size, 8) : VectorOf(instruction);

    /// <summary>The element of the second register that an instruction takes for all of the first's, in each place of a vector.</summary>
    private Value ReadForAll(A64Instruction instruction, VectorType type)
    {
        var (all, index) = ElementOfSecond(instruction, type.Element);
        return _build.Shuffle(all, null, [.. Enumerable.Repeat(index, type.Count)]);
    }

    /// <summary>The second register of an instruction that takes one element of it, and which that is.</summary>
    private (Value All, int Index) ElementOfSecond(A64Instruction instruction, IRType element)
    {
        // (the larger an element is, the fewer bits say which, and the more are left for the register)
        var (register, index) = element.Size switch
        {
            2 => (instruction.Rm, (instruction.H << 2) | (instruction.L << 1) | instruction.M),
            4 => ((instruction.M << 4) | instruction.Rm, (instruction.H << 1) | instruction.L),
            _ => ((instruction.M << 4) | instruction.Rm, instruction.H),
        };
        return (ReadVector(register, IRTypes.Vector(element, (int)(16 / element.Size))), (int)index);
    }

    // ---- As wide as what it is computed from ----

    /// <summary>What an instruction makes of two vectors, or null for one that is not translated.</summary>
    /// <param name="name">The instruction's.</param>
    /// <param name="before">Gives what the register for the result has, as a vector of the type.</param>
    private Func<Value, Value, Value>? OfTwo(string name, Func<VectorType, Value> before)
    {
        Value Before(Value like) => before((VectorType)like.Type);
        return name switch
        {
            "add" => _build.Add,
            "sub" => _build.Subtract,
            "mul" => _build.Multiply,
            "mla" => (a, b) => _build.Add(Before(a), _build.Multiply(a, b)),
            "mls" => (a, b) => _build.Subtract(Before(a), _build.Multiply(a, b)),
            "cmeq" => Compared(IntPredicate.Eq),
            "cmge" => Compared(IntPredicate.Sge),
            "cmgt" => Compared(IntPredicate.Sgt),
            "cmhi" => Compared(IntPredicate.Ugt),
            "cmhs" => Compared(IntPredicate.Uge),
            "cmtst" => (a, b) => _build.CompareElements(IntPredicate.Ne, _build.And(a, b), InstructionBuilder.Zero(a.Type)),
            "saba" => (a, b) => _build.Add(Before(a), Neon("sabd", a.Type, a, b)),
            "uaba" => (a, b) => _build.Add(Before(a), Neon("uabd", a.Type, a, b)),
            "sqrdmlah" or "sqrdmlsh" => (a, b) => Neon(name, a.Type, Before(a), a, b),
            "sqadd" or "uqadd" or "sqsub" or "uqsub" or "shadd" or "uhadd" or "srhadd" or "urhadd" or "shsub" or "uhsub" or
            "sshl" or "ushl" or "srshl" or "urshl" or "sqshl" or "uqshl" or "sqrshl" or "uqrshl" or
            "smax" or "smin" or "umax" or "umin" or "sabd" or "uabd" or "pmul" or "sqdmulh" or "sqrdmulh" or
            "addp" or "smaxp" or "sminp" or "umaxp" or "uminp" => (a, b) => Neon(name, a.Type, a, b),
            _ => null,
        };

        Func<Value, Value, Value> Compared(IntPredicate predicate) => (a, b) => _build.CompareElements(predicate, a, b);
    }

    /// <summary>What an instruction makes of one vector, or null for one that is not translated.</summary>
    /// <param name="before">Gives what the register for the result has, as a vector of the type.</param>
    private Func<Value, Value>? OfOne(string name, Func<VectorType, Value> before)
    {
        return name switch
        {
            "cmeq" => WithZero(IntPredicate.Eq),
            "cmge" => WithZero(IntPredicate.Sge),
            "cmgt" => WithZero(IntPredicate.Sgt),
            "cmle" => WithZero(IntPredicate.Sle),
            "cmlt" => WithZero(IntPredicate.Slt),
            "neg" => value => _build.Subtract(InstructionBuilder.Zero(value.Type), value),
            "abs" or "sqabs" or "sqneg" or "cls" => value => Neon(name, value.Type, value),
            "clz" => value => _build.Call($"llvm.ctlz.{IRTypes.NameOf(value.Type)}", value.Type, value, InstructionBuilder.Constant(IRTypes.I1, 0)),
            "cnt" => value => _build.Call($"llvm.ctpop.{IRTypes.NameOf(value.Type)}", value.Type, value),
            "suqadd" or "usqadd" => value => Neon(name, value.Type, before((VectorType)value.Type), value),
            "saddlp" or "uaddlp" => value => SumOfPairs(name, value),
            "sadalp" or "uadalp" => value =>
            {
                var sum = SumOfPairs(name[0] + "addlp", value);
                return _build.Add(before((VectorType)sum.Type), sum);
            },
            "rev64" => value => Turned(value, 64),
            "rev32" => value => Turned(value, 32),
            "rev16" => value => Turned(value, 16),
            _ => null,
        };

        Func<Value, Value> WithZero(IntPredicate predicate) => value => _build.CompareElements(predicate, value, InstructionBuilder.Zero(value.Type));

        Value SumOfPairs(string of, Value value)
        {
            var type = (VectorType)value.Type;
            return Neon(of, IRTypes.VectorOf(type.Element.IntegerBits * 2, type.Size), value);
        }

        // The elements of each group of so many bits in the opposite order
        Value Turned(Value value, int bits)
        {
            var type = (VectorType)value.Type;
            int last = (bits / type.Element.IntegerBits) - 1;
            return _build.Shuffle(value, null, [.. Enumerable.Range(0, type.Count).Select(i => i ^ last)]);
        }
    }

    /// <summary>What computes each element from one or two of another register, makes them narrower or wider, or puts them in another order.</summary>
    private void ComputeVectorOfOne(A64Instruction instruction)
    {
        string name = instruction.Mnemonic;
        if (OfOne(name, type => ReadVector(instruction.Rd, type)) is { } compute)
        {
            WriteComputed(instruction, compute(ReadVector(instruction.Rn, TypeOfElements(instruction))));
            return;
        }

        switch (name)
        {
            // (these have another field in the place of the size, or none)
            case "not" or "mvn":
                WriteVector(instruction.Rd, _build.Not(ReadVector(instruction.Rn, VectorOfBits(instruction, instruction.Rn))));
                break;
            case "rbit":
            {
                var bytes = IRTypes.VectorOf(8, instruction.Q != 0 ? 16 : 8);
                WriteVector(instruction.Rd, _build.Call($"llvm.bitreverse.{IRTypes.NameOf(bytes)}", bytes, ReadVector(instruction.Rn, bytes)));
                break;
            }

            case "urecpe" or "ursqrte":
            {
                var words = IRTypes.VectorOf(32, instruction.Q != 0 ? 16 : 8);
                WriteVector(instruction.Rd, Neon(name, words, ReadVector(instruction.Rn, words)));
                break;
            }

            case "xtn":
            {
                var half = IRTypes.VectorOf(8 << (int)instruction.size, 8);
                WriteHalf(instruction, _build.Convert(Opcode.Trunc, ReadVector(instruction.Rn, Wider(half)), half));
                break;
            }

            case "sqxtn" or "uqxtn" or "sqxtun":
            {
                var half = IRTypes.VectorOf(8 << (int)instruction.size, 8);
                WriteHalf(instruction, Neon(name, half, ReadVector(instruction.Rn, Wider(half))));
                break;
            }

            case "shll":
            {
                var half = IRTypes.VectorOf(8 << (int)instruction.size, 8);
                WriteVector(instruction.Rd, _build.Shift(Opcode.Shl, Widened(ReadHalf(instruction, instruction.Rn, half), "ushll"), half.Element.IntegerBits));
                break;
            }

            default:
                Missing(instruction);
                break;
        }
    }

    // ---- Twice as wide, or half ----

    /// <summary>
    /// What an instruction makes of two vectors whose elements are half as wide as those of the result, or null for one that
    /// is not translated.
    /// </summary>
    private Func<Value, Value, Value>? OfTwoHalves(string name, Func<VectorType, Value> before)
    {
        Value Before(Value like) => before(Wider((VectorType)like.Type));
        Value Product(string of, Value a, Value b) => Neon(of, Wider((VectorType)a.Type), a, b);
        Value Difference(string of, Value a, Value b) => _build.Convert(Opcode.ZExt, Neon(of, a.Type, a, b), Wider((VectorType)a.Type));
        return name switch
        {
            "saddl" or "uaddl" => (a, b) => _build.Add(Widened(a, name), Widened(b, name)),
            "ssubl" or "usubl" => (a, b) => _build.Subtract(Widened(a, name), Widened(b, name)),
            "sabdl" => (a, b) => Difference("sabd", a, b),
            "uabdl" => (a, b) => Difference("uabd", a, b),
            "sabal" => (a, b) => _build.Add(Before(a), Difference("sabd", a, b)),
            "uabal" => (a, b) => _build.Add(Before(a), Difference("uabd", a, b)),
            "smull" or "umull" or "sqdmull" => (a, b) => Product(name, a, b),
            "smlal" or "umlal" => (a, b) => _build.Add(Before(a), Product(name[0] + "mull", a, b)),
            "smlsl" or "umlsl" => (a, b) => _build.Subtract(Before(a), Product(name[0] + "mull", a, b)),
            "sqdmlal" => (a, b) => Neon("sqadd", Wider((VectorType)a.Type), Before(a), Product("sqdmull", a, b)),
            "sqdmlsl" => (a, b) => Neon("sqsub", Wider((VectorType)a.Type), Before(a), Product("sqdmull", a, b)),
            _ => null,
        };
    }

    /// <summary>Elements twice as wide, with the sign or without as the first letter of an instruction's name says.</summary>
    private Value Widened(Value value, string name) => _build.Convert(name[0] == 's' ? Opcode.SExt : Opcode.ZExt, value, Wider((VectorType)value.Type));

    /// <summary>The half of a register that an instruction takes which makes its elements wider: the upper one for <c>saddl2</c>.</summary>
    private Value ReadHalf(A64Instruction instruction, uint register, VectorType half) =>
        !IsOfOneNumber(instruction) && instruction.Q != 0 ? _build.UpperHalf(ReadWhole(register), half) : ReadVector(register, half);

    /// <summary>
    /// Writes a vector of 64 bits whose elements were made narrower: with zero above, or as the upper half of what the
    /// register has (<c>xtn2</c>).
    /// </summary>
    private void WriteHalf(A64Instruction instruction, Value half)
    {
        var type = (VectorType)half.Type;
        if (IsOfOneNumber(instruction) || instruction.Q == 0)
        {
            WriteComputed(instruction, half);
            return;
        }

        WriteVector(instruction.Rd, _build.Shuffle(ReadVector(instruction.Rd, type), half, [.. Enumerable.Range(0, type.Count * 2)]));
    }

    /// <summary>Instructions of two registers whose results have elements of another width.</summary>
    private void ComputeOtherWidth(A64Instruction instruction)
    {
        string name = instruction.Mnemonic;
        var half = IRTypes.VectorOf(8 << (int)instruction.size, 8);
        var whole = Wider(half);
        switch (name)
        {
            case "saddw" or "uaddw" or "ssubw" or "usubw":
            {
                Value a = ReadVector(instruction.Rn, whole), b = Widened(ReadHalf(instruction, instruction.Rm, half), name);
                WriteVector(instruction.Rd, name is "saddw" or "uaddw" ? _build.Add(a, b) : _build.Subtract(a, b));
                break;
            }

            case "addhn" or "subhn":
            {
                Value a = ReadVector(instruction.Rn, whole), b = ReadVector(instruction.Rm, whole);
                var result = name == "addhn" ? _build.Add(a, b) : _build.Subtract(a, b);
                WriteHalf(instruction, _build.Convert(Opcode.Trunc, _build.Shift(Opcode.LShr, result, half.Element.IntegerBits), half));
                break;
            }

            case "raddhn" or "rsubhn":
                WriteHalf(instruction, Neon(name, half, ReadVector(instruction.Rn, whole), ReadVector(instruction.Rm, whole)));
                break;

            case "pmull" when IsLongProduct(instruction):
                MultiplyLong(instruction);
                break;

            case "pmull":
                WriteVector(instruction.Rd, Neon(name, whole, ReadHalf(instruction, instruction.Rn, half), ReadHalf(instruction, instruction.Rm, half)));
                break;

            default:
                if (OfTwoHalves(name, type => ReadVector(instruction.Rd, type)) is { } compute)
                {
                    WriteComputed(instruction, compute(ReadHalf(instruction, instruction.Rn, half), ReadHalf(instruction, instruction.Rm, half)));
                }
                else
                {
                    Missing(instruction);
                }

                break;
        }
    }

    /// <summary>Instructions that take one element of the second register for all of the first.</summary>
    private void ComputeWithElement(A64Instruction instruction)
    {
        Value Before(VectorType type) => ReadVector(instruction.Rd, type);
        if (OfTwo(instruction.Mnemonic, Before) is { } compute)
        {
            var type = TypeOfElements(instruction);
            WriteComputed(instruction, compute(ReadVector(instruction.Rn, type), ReadForAll(instruction, type)));
        }
        else if (instruction.Mnemonic is "sdot" or "udot" or "usdot" or "sudot")
        {
            // (four bytes are an element here)
            var sum = IRTypes.VectorOf(32, instruction.Q != 0 ? 16 : 8);
            AddProductsOfBytes(instruction, ReadForAll(instruction, sum));
        }
        else if (OfTwoHalves(instruction.Mnemonic, Before) is { } widen)
        {
            var half = IRTypes.VectorOf(8 << (int)instruction.size, 8);
            WriteComputed(instruction, widen(ReadHalf(instruction, instruction.Rn, half), ReadForAll(instruction, half)));
        }
        else
        {
            Missing(instruction);
        }
    }

    // ---- Sums of products of bytes ----

    /// <summary>
    /// Instructions of three registers that came after Armv8.0: products added with the rounding of their sum, and sums of
    /// four or eight products of bytes.
    /// </summary>
    private void ComputeWithSum(A64Instruction instruction)
    {
        switch (instruction.Mnemonic)
        {
            case "sqrdmlah" or "sqrdmlsh":
                ComputeVector(instruction);
                break;
            case "sdot" or "udot" or "usdot" or "smmla" or "ummla" or "usmmla":
                AddProductsOfBytes(instruction, ReadVector(instruction.Rm, BytesOf(instruction)));
                break;
            default:
                Missing(instruction);
                break;
        }
    }

    /// <summary>The bytes that such sums are of: of a whole register for matrices.</summary>
    private static VectorType BytesOf(A64Instruction instruction) =>
        IRTypes.VectorOf(8, instruction.Mnemonic.EndsWith("mmla", StringComparison.Ordinal) || instruction.Q != 0 ? 16 : 8);

    /// <summary>Adds the sums of the products of a register's bytes with others to elements of 32 bits.</summary>
    private void AddProductsOfBytes(A64Instruction instruction, Value factors)
    {
        var bytes = BytesOf(instruction);
        var sum = IRTypes.VectorOf(32, bytes.Size);
        Value first = ReadVector(instruction.Rn, bytes), second = _build.Reinterpret(factors, bytes);

        // The bytes without a sign are the intrinsic's first ones
        (string name, first, second) = instruction.Mnemonic == "sudot" ? ("usdot", second, first) : (instruction.Mnemonic, first, second);
        WriteVector(instruction.Rd, Neon(name, sum, ReadVector(instruction.Rd, sum), first, second));
    }

    // ---- Shifts by a number in the instruction ----

    private void ShiftVector(A64Instruction instruction)
    {
        // The highest bit that is set says the size of an element, and what is less than twice that the distance
        int number = (int)((instruction.immh << 3) | instruction.immb), bits = 8 << int.Log2((int)instruction.immh), left = number - bits, right = (2 * bits) - number;
        string name = instruction.Mnemonic;
        var type = IRTypes.VectorOf(bits, IsOfOneNumber(instruction) || instruction.Q == 0 ? 8 : 16);
        Value Of() => ReadVector(instruction.Rn, type);
        Value Before() => ReadVector(instruction.Rd, type);
        Value By(int count) => InstructionBuilder.Repeated(type, (UInt128)(Int128)count);
        Value Shifted(Opcode op) => right < bits ? _build.Shift(op, Of(), right) : op == Opcode.LShr ? InstructionBuilder.Zero(type) : _build.Shift(op, Of(), bits - 1);
        Value? result = name switch
        {
            "sshr" => Shifted(Opcode.AShr),
            "ushr" => Shifted(Opcode.LShr),
            "ssra" => _build.Add(Before(), Shifted(Opcode.AShr)),
            "usra" => _build.Add(Before(), Shifted(Opcode.LShr)),
            "srshr" => Neon("srshl", type, Of(), By(-right)),
            "urshr" => Neon("urshl", type, Of(), By(-right)),
            "srsra" => _build.Add(Before(), Neon("srshl", type, Of(), By(-right))),
            "ursra" => _build.Add(Before(), Neon("urshl", type, Of(), By(-right))),
            "shl" => _build.Shift(Opcode.Shl, Of(), left),
            "sli" => Neon("vsli", type, Before(), Of(), InstructionBuilder.Constant(IRTypes.I32, left)),
            "sri" => Neon("vsri", type, Before(), Of(), InstructionBuilder.Constant(IRTypes.I32, right)),
            "sqshl" or "uqshl" or "sqshlu" => Neon(name, type, Of(), By(left)),
            _ => null,
        };
        if (result is not null)
        {
            WriteComputed(instruction, result);
            return;
        }

        // From elements twice as wide, or to those
        var half = IRTypes.VectorOf(bits, 8);
        switch (name)
        {
            case "shrn":
                WriteHalf(instruction, _build.Convert(Opcode.Trunc, _build.Shift(Opcode.LShr, ReadVector(instruction.Rn, Wider(half)), right), half));
                break;
            case "rshrn" or "sqshrn" or "uqshrn" or "sqshrun" or "sqrshrn" or "uqrshrn" or "sqrshrun":
                WriteHalf(instruction, Neon(name, half, ReadVector(instruction.Rn, Wider(half)), InstructionBuilder.Constant(IRTypes.I32, right)));
                break;
            case "sshll" or "ushll":
                WriteVector(instruction.Rd, _build.Shift(Opcode.Shl, Widened(ReadHalf(instruction, instruction.Rn, half), name), left));
                break;
            default:
                Missing(instruction);
                break;
        }
    }

    // ---- All elements of a register ----

    /// <summary>One number of all elements, or of two.</summary>
    private void ReduceVector(A64Instruction instruction)
    {
        string name = instruction.Mnemonic;
        if (name == "addp")
        {
            WriteVector(instruction.Rd, _build.Call("llvm.vector.reduce.add.v2i64", IRTypes.I64, ReadVector(instruction.Rn, IRTypes.Whole)));
            return;
        }

        if (name is not ("addv" or "smaxv" or "sminv" or "umaxv" or "uminv" or "saddlv" or "uaddlv"))
        {
            Missing(instruction);
            return;
        }

        var type = VectorOf(instruction);
        int bits = type.Element.IntegerBits;
        var value = ReadVector(instruction.Rn, type);
        if (name is "saddlv" or "uaddlv")
        {
            // (the intrinsic has no result of 16 bits)
            var sum = Neon(name, IRTypes.OfBits(Math.Max(32, bits * 2)), value);
            WriteVector(instruction.Rd, _build.Truncate(sum, IRTypes.OfBits(bits * 2)));
            return;
        }

        WriteVector(instruction.Rd, _build.Call($"llvm.vector.reduce.{name[..^1]}.{IRTypes.NameOf(type)}", type.Element, value));
    }

    // ---- Tables ----

    /// <summary>Bytes of one to four registers by their numbers, and zero, or what was there, for a number that is too large.</summary>
    private void LookUp(A64Instruction instruction)
    {
        if (instruction.Mnemonic is not ("tbl" or "tbx") || instruction.op2 != 0)
        {
            Missing(instruction);
            return;
        }

        int registers = (int)instruction.len + 1;
        VectorType whole = IRTypes.VectorOf(8, 16), type = IRTypes.VectorOf(8, instruction.Q != 0 ? 16 : 8);
        var arguments = Enumerable.Range(0, registers).Select(i => ReadVector(After(instruction.Rn, i), whole)).Append(ReadVector(instruction.Rm, type));
        WriteVector(instruction.Rd, _build.Call(
            $"llvm.aarch64.neon.{instruction.Mnemonic}{registers}.{IRTypes.NameOf(type)}",
            type,
            [.. instruction.Mnemonic == "tbx" ? [ReadVector(instruction.Rd, type)] : Array.Empty<Value>(), .. arguments]));
    }
}
