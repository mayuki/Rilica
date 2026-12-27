using System.Buffers.Binary;
using System.Numerics;
using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

/// <content>
/// Vectors. A vector of the IR is one value of <c>Vector128&lt;T&gt;</c>, <c>Vector256&lt;T&gt;</c> or
/// <c>Vector512&lt;T&gt;</c>: the narrowest that holds it, with any bits in the elements it has too many
/// (<see cref="CilTypes.WidthFor"/>). An operation is a call of the method of <c>System.Runtime.Intrinsics</c> that the
/// JIT makes the processor's instruction of, where there is one; the others are the runtime's, element by element
/// (<c>Rilica.Runtime.Ops.VectorBinary</c> and those after it).
/// </content>
internal sealed partial class FunctionCompiler
{
    // By the number of an instruction whose value is a vector of truth values: the bits of an element of it here, or
    // 0 for every other instruction
    private int[] _maskLanes = [];

    // Locals whose address a helper is given. They are apart from the other scratch locals, which the JIT keeps in
    // registers as long as nothing takes their address
    private readonly Dictionary<CilType, Stack<int>> _freeExposed = [];

    private static readonly SigType s_t0 = SigType.MethodParameter(0);

    internal static bool IsMask(IRType type) => type is VectorType { Element: IntType { Bits: 1 } };

    internal static int ElementBits(IRType element) => element switch
    {
        IntType integer => integer.Bits,
        PointerType pointer => pointer.Bits,
        FloatType real => real.Bits,
        _ => 0,
    };

    /// <summary>The type of a vector of truth values whose elements are of a number of bits here.</summary>
    private static CilType MaskType(int count, int laneBits) =>
        CilTypes.WidthFor(count * laneBits) is > 0 and var width
            ? CilTypes.Vector(width, CilTypes.IntegerOf(laneBits))
            : throw new CompileException($"a vector of {count} truth values with elements of {laneBits} bits is not supported");

    /// <summary>
    /// Decides how wide the elements of each vector of truth values are. A truth value of a vector is an element of
    /// all ones or all zeros, as a comparison of vectors makes it and a selection takes it, and as wide as what was
    /// compared: so a comparison's result is selected by, counted and combined with others as it is. What only passes
    /// such a value on (a logical operation, a phi, a selection among them) has the width of what it passes on, and
    /// where nothing says, an element is a byte. A use that needs another width converts
    /// (<see cref="EmitVector"/>).
    /// </summary>
    private void PlanMaskLanes()
    {
        _maskLanes = new int[_uses.Length];
        List<Instruction>? open = null;
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (!IsMask(instruction.Type))
                {
                    continue;
                }

                var vector = (VectorType)instruction.Type;
                int bits = instruction.Op switch
                {
                    Opcode.ICmp or Opcode.FCmp or Opcode.Trunc when !IsMask(instruction.Operands[0].Type) =>
                        ElementBits(((VectorType)instruction.Operands[0].Type).Element),
                    _ => Inherited(instruction),
                };

                if (bits == 0)
                {
                    (open ??= []).Add(instruction);
                }
                else
                {
                    _maskLanes[instruction.Id] = CilTypes.WidthFor(vector.Count * bits) > 0 ? bits : 8;
                }
            }
        }

        // What a loop carries around takes its width from what comes after it in the function
        if (open is not null)
        {
            foreach (var instruction in open)
            {
                int bits = Inherited(instruction);
                _maskLanes[instruction.Id] = bits > 0 && CilTypes.WidthFor(((VectorType)instruction.Type).Count * bits) > 0 ? bits : 8;
            }
        }

        int Inherited(Instruction instruction)
        {
            if (instruction.Op is not (Opcode.And or Opcode.Or or Opcode.Xor or Opcode.Phi or Opcode.Select or Opcode.Freeze
                or Opcode.ICmp))
            {
                return 8;
            }

            for (int i = instruction.Op == Opcode.Select ? 1 : 0; i < instruction.Operands.Length; i++)
            {
                if (instruction.Operands[i] is Instruction { Id: >= 0 } operand && IsMask(operand.Type) && _maskLanes[operand.Id] > 0 &&
                    ((VectorType)operand.Type).Count == ((VectorType)instruction.Type).Count)
                {
                    return _maskLanes[operand.Id];
                }
            }

            // (constants only: any width does)
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction)
                {
                    return 0;
                }
            }

            return 8;
        }
    }

    /// <summary>
    /// The type a value has on the stack and in its local: that of its type in the IR, but for a vector of truth
    /// values, whose elements are as wide as <see cref="PlanMaskLanes"/> decided for the instruction.
    /// </summary>
    private CilType TypeOf(Value value)
    {
        if (value is Instruction { Id: >= 0 } instruction && instruction.Id < _maskLanes.Length && _maskLanes[instruction.Id] is > 0 and var bits)
        {
            return MaskType(((VectorType)value.Type).Count, bits);
        }

        return CilTypes.Of(value.Type);
    }

    // ---- Calls of the vector types' methods ----

    private static SigType Elem(Lane lane, bool signed = false) => ModuleCompiler.LaneSig(lane, signed);

    private SigType VSig(int width, SigType element) => _module.VectorSig(width, element);

    /// <summary>Calls a method of <c>Vector128</c>, <c>Vector256</c> or <c>Vector512</c> that returns a value.</summary>
    private void VecMethod(int width, string name, SigType returns, SigType[] parameters, params SigType[] typeArguments) =>
        _il.EmitToken(ILOpCode.Call, _module.VectorMethod(width, name, returns, parameters, typeArguments), parameters.Length, 1);

    /// <summary>
    /// The first element of the vector on the stack. An integer is taken out by a helper and not by <c>ToScalar</c>, which .NET 10
    /// compiles wrongly for a vector whose first element was read as floating point (<c>Ops.VectorFirst</c>).
    /// </summary>
    private void EmitFirst(int width, Lane lane, bool signed = false)
    {
        var element = Elem(lane, signed);
        if (CilTypes.IsFloat(lane))
        {
            VecMethod(width, "ToScalar", s_t0, [VSig(width, s_t0)], element);
            return;
        }

        for (; width > 128; width /= 2)
        {
            VecMethod(width, "GetLower", VSig(width / 2, s_t0), [VSig(width, s_t0)], element);
        }

        _il.EmitToken(ILOpCode.Call, _module.Ops("VectorFirst", element, VSig(128, element)), 1, 1);
    }

    /// <summary>Calls a generic method that takes vectors of one type and returns one of the same.</summary>
    private void VecCall(CilType type, string name, int operands, bool signed = false)
    {
        int width = CilTypes.WidthOf(type);
        string? @operator = name switch
        {
            "Add" => "op_Addition",
            "Subtract" => "op_Subtraction",
            "Multiply" => "op_Multiply",
            "Divide" => "op_Division",
            "BitwiseAnd" => "op_BitwiseAnd",
            "BitwiseOr" => "op_BitwiseOr",
            "Xor" => "op_ExclusiveOr",
            "OnesComplement" => "op_OnesComplement",
            "Negate" => "op_UnaryNegation",
            _ => null,
        };
        if (@operator is not null)
        {
            _il.EmitToken(ILOpCode.Call, _module.VectorOperator(width, @operator, Elem(CilTypes.LaneOf(type), signed), operands), operands, 1);
            return;
        }

        var vector = VSig(width, s_t0);
        var parameters = new SigType[operands];
        Array.Fill(parameters, vector);
        VecMethod(width, name, vector, parameters, Elem(CilTypes.LaneOf(type), signed));
    }

    /// <summary>
    /// Shifts all elements of the vector on the stack by the count after it. To the right with the sign, the elements are
    /// ones with a sign.
    /// </summary>
    private void EmitShiftOfAll(CilType type, Opcode shift) => _il.EmitToken(
        ILOpCode.Call,
        _module.VectorOperator(
            CilTypes.WidthOf(type),
            shift switch { Opcode.Shl => "op_LeftShift", Opcode.LShr => "op_UnsignedRightShift", _ => "op_RightShift" },
            Elem(CilTypes.LaneOf(type), signed: shift == Opcode.AShr),
            vectors: 1,
            byCount: true),
        2,
        1);

    /// <summary>Takes the vector on the stack as one of elements of another type: the same bits.</summary>
    private void EmitAs(int width, Lane from, bool fromSigned, Lane to, bool toSigned)
    {
        if (from == to && (fromSigned == toSigned || CilTypes.IsFloat(from)))
        {
            return;
        }

        VecMethod(width, "As", VSig(width, SigType.MethodParameter(1)), [VSig(width, s_t0)], Elem(from, fromSigned), Elem(to, toSigned));
    }

    /// <summary>Takes the vector of unsigned integers on the stack as one of signed integers, or back.</summary>
    private void EmitSignedness(CilType type, bool toSigned)
    {
        var lane = CilTypes.LaneOf(type);
        if (!CilTypes.IsFloat(lane))
        {
            EmitAs(CilTypes.WidthOf(type), lane, !toSigned, lane, toSigned);
        }
    }

    /// <summary>Takes the vector on the stack as one of signed integers where an operation is the signed one.</summary>
    private void EmitSigned(CilType type, bool signed)
    {
        if (signed)
        {
            EmitSignedness(type, toSigned: true);
        }
    }

    private int RentExposed(CilType type) =>
        _freeExposed.TryGetValue(type, out var free) && free.Count > 0 ? free.Pop() : NewScratch(type);

    private void ReturnExposed(CilType type, int local)
    {
        if (!_freeExposed.TryGetValue(type, out var free))
        {
            _freeExposed[type] = free = new Stack<int>();
        }

        free.Push(local);
    }

    /// <summary>Pushes the address of a local as a helper of the runtime takes it.</summary>
    private void EmitLocalAddress(int local)
    {
        _il.LoadLocalAddress(local);
        _il.Emit(ILOpCode.Conv_u);
    }

    // ---- Values ----

    /// <summary>A vector with the given bytes, which the JIT makes a constant of.</summary>
    private void EmitVectorBytes(CilType type, ReadOnlySpan<byte> bytes)
    {
        int width = CilTypes.WidthOf(type);
        var parameters = new SigType[width / 64];
        for (int i = 0; i < parameters.Length; i++)
        {
            _il.LoadConstant(BinaryPrimitives.ReadInt64LittleEndian(bytes[(8 * i)..]));
            parameters[i] = SigType.UInt64;
        }

        VecMethod(width, "Create", VSig(width, SigType.UInt64), parameters);
        EmitAs(width, Lane.U64, false, CilTypes.LaneOf(type), false);
    }

    /// <summary>A vector of integers with every element the same.</summary>
    private void EmitVectorSplat(CilType type, ulong element)
    {
        Span<byte> bytes = stackalloc byte[CilTypes.WidthOf(type) / 8];
        int size = CilTypes.BitsOf(CilTypes.LaneOf(type)) / 8;
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(element >> (8 * (i % size)));
        }

        EmitVectorBytes(type, bytes);
    }

    private void EmitVectorConstant(Constant constant, CilType wanted)
    {
        var vector = (VectorType)constant.Type;
        if (constant is not (ConstantZero or ConstantUndef or ConstantBytes or ConstantAggregate))
        {
            throw new CompileException($"a constant of type {vector} that is computed ({constant.GetType().Name}) is not supported");
        }

        var bytes = new byte[CilTypes.WidthOf(wanted) / 8];
        List<int> addresses = [], ofThread = [];
        if (IsMask(vector))
        {
            int size = CilTypes.BitsOf(CilTypes.LaneOf(wanted)) / 8;
            for (int i = 0; i < vector.Count; i++)
            {
                bool set = constant switch
                {
                    ConstantAggregate aggregate => IsSet(aggregate.Elements[i]),
                    ConstantBytes data => data.Data[i] != 0,
                    _ => false,
                };

                if (set)
                {
                    bytes.AsSpan(i * size, size).Fill(0xFF);
                }
            }
        }
        else
        {
            if (wanted != CilTypes.Of(vector))
            {
                throw new CompileException($"a constant of type {vector} as {wanted}");
            }

            // (without variables of a thread's own, the thread-local ones are in the data like all others)
            _program.WriteBytes(constant, bytes, addresses, _module.ThreadLocals is null ? addresses : ofThread);
            foreach (int at in ofThread)
            {
                var word = bytes.AsSpan(at, 8);
                BinaryPrimitives.WriteInt64LittleEndian(word, BinaryPrimitives.ReadInt64LittleEndian(word) - _module.ThreadLocals!.Address);
            }
        }

        // (what is above a small vector is any value: the same once more is the constant that every element has, where one is, and
        // that a processor needs no memory for)
        int used = IsMask(vector) ? vector.Count * CilTypes.BitsOf(CilTypes.LaneOf(wanted)) / 8 : VectorBytes(vector);
        if (addresses.Count == 0 && ofThread.Count == 0)
        {
            for (int i = used; i < bytes.Length; i++)
            {
                bytes[i] = bytes[i - used];
            }
        }

        EmitVectorBytes(wanted, bytes);
        AddToElements(addresses, () => _il.LoadLocal(MemoryLocal));
        AddToElements(ofThread, EmitThreadLocals);

        // (a truth value may be computed from an address, whose lowest bit is known where the layout gives the address)
        bool IsSet(Constant element) => _program.Evaluate(element) is var value && !value.IsAddress && !value.IsLessAddress
            ? value.Number != UInt128.Zero
            : throw new CompileException($"a constant of type {vector} that is computed from an address of the host is not supported");

        // What the elements that are addresses are counted from is added to them
        void AddToElements(List<int> at, Action loadBase)
        {
            if (at.Count == 0)
            {
                return;
            }

            // (as numbers, whatever the elements are: a sum of floating-point numbers would be another one than that of their bits)
            int width = CilTypes.WidthOf(wanted);
            var lane = CilTypes.LaneOf(wanted);
            var words = CilTypes.Vector(width, Lane.U64);
            if (lane != Lane.U64)
            {
                EmitAs(width, lane, false, Lane.U64, false);
            }

            loadBase();
            _il.Emit(ILOpCode.Conv_u8);
            VecMethod(width, "Create", VSig(width, s_t0), [s_t0], Elem(Lane.U64));
            if (at.Count < vector.Count)
            {
                var only = new byte[bytes.Length];
                foreach (int element in at)
                {
                    only.AsSpan(element, 8).Fill(0xFF);
                }

                EmitVectorBytes(words, only);
                VecCall(words, "BitwiseAnd", 2);
            }

            VecCall(words, "Add", 2);
            if (lane != Lane.U64)
            {
                EmitAs(width, Lane.U64, false, lane, false);
            }
        }
    }

    /// <summary>
    /// Pushes a vector as a type. Only a vector of truth values can be of another than its own: its elements are
    /// then made as wide as asked, each still all ones or all zeros.
    /// </summary>
    private void EmitVector(Value value, CilType wanted)
    {
        if (value is Constant constant)
        {
            EmitVectorConstant(constant, wanted);
            return;
        }

        EmitValue(value);
        var have = TypeOf(value);
        if (have == wanted)
        {
            return;
        }

        if (!IsMask(value.Type))
        {
            throw new CompileException($"a value of type {value.Type} ({have}) where {wanted} is taken");
        }

        var made = EmitResize(((VectorType)value.Type).Count, have, CilTypes.LaneOf(wanted), signed: true);
        if (made != wanted)
        {
            throw new CompileException($"a vector of truth values as {wanted}: {made} was made of {have}");
        }
    }

    /// <summary>
    /// Computes a vector of more than 128 bits in one way where the processor has vectors as wide, and in another where the
    /// runtime would take them apart element by element. The JIT knows which, and compiles that one alone.
    /// </summary>
    private void EmitByWidth(CilType type, Action whole, Action inParts)
    {
        int result = RentScratch(type);
        var otherwise = _il.DefineLabel();
        var end = _il.DefineLabel();
        VecMethod(CilTypes.WidthOf(type), "get_IsHardwareAccelerated", SigType.Boolean, []);
        _il.Branch(ILOpCode.Brfalse, otherwise);
        whole();
        _il.StoreLocal(result);
        _il.Branch(ILOpCode.Br, end);
        _il.MarkLabel(otherwise);
        inParts();
        _il.StoreLocal(result);
        _il.MarkLabel(end);
        _il.LoadLocal(result);
        ReturnScratch(type, result);
    }

    /// <summary>Makes a vector of each 128 bits of one in a local, as what is done to those on the stack gives them.</summary>
    private void EmitInParts(int local, CilType type, Action each)
    {
        var lane = CilTypes.LaneOf(type);
        Parts(0, CilTypes.WidthOf(type));

        void Parts(int at, int wide)
        {
            if (wide == 128)
            {
                EmitPart(local, type, at, 128);
                each();
                return;
            }

            Parts(at, wide / 2);
            Parts(at + (wide / 2), wide / 2);
            VecMethod(wide, "Create", VSig(wide, s_t0), [VSig(wide / 2, s_t0), VSig(wide / 2, s_t0)], Elem(lane));
        }
    }

    /// <summary>Pushes so many bits of a vector in a local, from a bit on that is a multiple of them.</summary>
    private void EmitPart(int local, CilType type, int at, int wide)
    {
        var lane = CilTypes.LaneOf(type);
        _il.LoadLocal(local);
        for (int have = CilTypes.WidthOf(type); have > wide; have /= 2)
        {
            VecMethod(have, at >= have / 2 ? "GetUpper" : "GetLower", VSig(have / 2, s_t0), [VSig(have, s_t0)], Elem(lane));
            at %= have / 2;
        }
    }

    /// <summary>Evaluates a vector into a local of its own for the code of one instruction.</summary>
    private int Hold(Value value, CilType type, bool exposed = false)
    {
        EmitVector(value, type);
        int local = exposed ? RentExposed(type) : RentScratch(type);
        _il.StoreLocal(local);
        return local;
    }

    /// <summary>
    /// Makes the elements of the vector on the stack wider or narrower, the first <paramref name="count"/> of them:
    /// integers by their sign or with zeros and by cutting, and a float a double or back. The vector's own width
    /// follows what the elements then need. Returns the type that is on the stack afterwards.
    /// </summary>
    private CilType EmitResize(int count, CilType from, Lane to, bool signed)
    {
        var lane = CilTypes.LaneOf(from);
        int width = CilTypes.WidthOf(from);
        bool isFloat = CilTypes.IsFloat(lane);
        if (isFloat != CilTypes.IsFloat(to))
        {
            throw new CompileException($"a vector of {lane} as one of {to}");
        }

        while (CilTypes.BitsOf(lane) < CilTypes.BitsOf(to))
        {
            var wider = isFloat ? Lane.F64 : CilTypes.IntegerOf(CilTypes.BitsOf(lane) * 2);
            int target = CilTypes.WidthFor(count * CilTypes.BitsOf(wider));
            if (target == 0)
            {
                throw new CompileException($"a vector of {count} elements of {CilTypes.BitsOf(wider)} bits is not supported");
            }

            if (target > width)
            {
                // The elements to widen are the lower half of a vector twice as wide
                VecMethod(width, $"ToVector{target}Unsafe", VSig(target, s_t0), [VSig(width, s_t0)], Elem(lane));
                width = target;
            }

            bool asSigned = signed && !isFloat;
            EmitAs(width, lane, false, lane, asSigned);
            VecMethod(width, "WidenLower", VSig(width, Elem(wider, asSigned)), [VSig(width, Elem(lane, asSigned))]);
            EmitAs(width, wider, asSigned, wider, false);
            lane = wider;
        }

        if (width > 128 && !isFloat && CilTypes.WidthFor(count * CilTypes.BitsOf(to)) is var cut && cut < width)
        {
            // Integers of a wide vector cut to those of a narrower one: a processor may have an instruction for all of it
            _il.EmitToken(ILOpCode.Call, _module.Ops("VectorCutTo" + to, VSig(cut, Elem(to)), VSig(width, Elem(lane))), 1, 1);
            return CilTypes.Vector(cut, to);
        }

        while (CilTypes.BitsOf(lane) > CilTypes.BitsOf(to))
        {
            var narrower = isFloat ? Lane.F32 : CilTypes.IntegerOf(CilTypes.BitsOf(lane) / 2);
            int target = CilTypes.WidthFor(count * CilTypes.BitsOf(narrower));
            _il.Emit(ILOpCode.Dup);
            if (target < width)
            {
                // The two halves, narrowed into one vector of half the width
                int half = width / 2;
                var halfType = CilTypes.Vector(half, lane);
                int upper = RentScratch(halfType);
                VecMethod(width, "GetUpper", VSig(half, s_t0), [VSig(width, s_t0)], Elem(lane));
                _il.StoreLocal(upper);
                VecMethod(width, "GetLower", VSig(half, s_t0), [VSig(width, s_t0)], Elem(lane));
                _il.LoadLocal(upper);
                ReturnScratch(halfType, upper);
                width = half;
            }

            var wide = VSig(width, Elem(lane));
            VecMethod(width, "Narrow", VSig(width, Elem(narrower)), [wide, wide]);
            lane = narrower;
        }

        return CilTypes.Vector(width, lane);
    }

    /// <summary>Pushes a scalar as an element of a vector is passed: a truth value as all ones or all zeros.</summary>
    private void EmitLaneScalar(Value scalar, Lane lane)
    {
        if (scalar.Type is IntType { Bits: 1 })
        {
            EmitValue(scalar, Extension.Zero);
            _il.Emit(ILOpCode.Neg);
            if (lane == Lane.U64)
            {
                _il.Emit(ILOpCode.Conv_i8);
            }
        }
        else
        {
            EmitValue(scalar);
        }

        if (lane == Lane.U8)
        {
            _il.Emit(ILOpCode.Conv_u1);
        }
        else if (lane == Lane.U16)
        {
            _il.Emit(ILOpCode.Conv_u2);
        }
    }

    /// <summary>The element every element of a constant vector of integers is, or null where they differ.</summary>
    internal static ulong? SplatConstant(Value value)
    {
        switch (value)
        {
            case ConstantZero:
                return 0;

            case ConstantAggregate aggregate:
            {
                ulong? element = null;
                foreach (var each in aggregate.Elements)
                {
                    if (each is not ConstantInt integer || (element is { } seen && seen != integer.ZExtValue))
                    {
                        return null;
                    }

                    element = integer.ZExtValue;
                }

                return element;
            }

            case ConstantBytes { Type: VectorType { Element: IntType { Bits: var bits and (8 or 16 or 32 or 64) }, Count: var count } } data:
            {
                int size = bits / 8;
                ulong first = 0;
                for (int i = 0; i < count; i++)
                {
                    ulong element = 0;
                    for (int b = 0; b < size; b++)
                    {
                        element |= (ulong)data.Data[(i * size) + b] << (8 * b);
                    }

                    if (i == 0)
                    {
                        first = element;
                    }
                    else if (element != first)
                    {
                        return null;
                    }
                }

                return first;
            }

            default:
                return null;
        }
    }

    /// <summary>True for a vector that is known to have its first element in every element.</summary>
    internal static bool IsSplat(Value value) => value switch
    {
        ShuffleVectorInst shuffle => Array.TrueForAll(shuffle.Mask, static index => index <= 0),
        CallInst call => IsOnArm(call) && IsSplat(call.Operands[^1]),
        _ => false,
    };

    // ---- Instructions ----

    /// <summary>Whether an instruction's code is that of a vector's operation.</summary>
    private static bool IsVectorComputation(Instruction instruction) =>
        instruction.Op is not (Opcode.Load or Opcode.ExtractValue) &&
        (instruction.Type is VectorType || (instruction.Operands.Length > 0 && instruction.Operands[0].Type is VectorType));

    private void EmitVectorComputation(Instruction instruction)
    {
        var operands = instruction.Operands;
        switch (instruction.Op)
        {
            case Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.And or Opcode.Or or Opcode.Xor
                or Opcode.FAdd or Opcode.FSub or Opcode.FMul or Opcode.FDiv:
            {
                // (truth values add and subtract as they differ, and multiply as both hold)
                var type = TypeOf(instruction);
                bool isMask = IsMask(instruction.Type);
                EmitVector(operands[0], type);
                EmitVector(operands[1], type);
                VecCall(
                    type,
                    instruction.Op switch
                    {
                        Opcode.Add or Opcode.Sub when isMask => "Xor",
                        Opcode.Mul when isMask => "BitwiseAnd",
                        Opcode.Add or Opcode.FAdd => "Add",
                        Opcode.Sub or Opcode.FSub => "Subtract",
                        Opcode.Mul or Opcode.FMul => "Multiply",
                        Opcode.FDiv => "Divide",
                        Opcode.And => "BitwiseAnd",
                        Opcode.Or => "BitwiseOr",
                        _ => "Xor",
                    },
                    2);
                break;
            }

            case Opcode.FNeg:
                EmitVector(operands[0], TypeOf(instruction));
                VecCall(TypeOf(instruction), "Negate", 1);
                break;

            // (of truth values, one that is divided by the only divisor there is, which holds)
            case Opcode.UDiv or Opcode.SDiv when IsMask(instruction.Type):
                EmitVector(operands[0], TypeOf(instruction));
                EmitVector(operands[1], TypeOf(instruction));
                VecCall(TypeOf(instruction), "BitwiseAnd", 2);
                break;

            case Opcode.UDiv:
                EmitElementwise(instruction, VectorOperation.UDiv);
                break;
            case Opcode.SDiv:
                EmitElementwise(instruction, VectorOperation.SDiv);
                break;
            case Opcode.URem:
                EmitElementwise(instruction, VectorOperation.URem);
                break;
            case Opcode.SRem:
                EmitElementwise(instruction, VectorOperation.SRem);
                break;
            case Opcode.FRem:
                EmitElementwise(instruction, VectorOperation.FRem);
                break;

            case Opcode.Shl or Opcode.LShr or Opcode.AShr:
                EmitVectorShift(instruction);
                break;

            case Opcode.ICmp:
                EmitVectorCompare((ICmpInst)instruction);
                break;
            case Opcode.FCmp:
                EmitVectorFloatCompare((FCmpInst)instruction);
                break;

            case Opcode.Trunc or Opcode.ZExt or Opcode.SExt or Opcode.PtrToInt or Opcode.IntToPtr or Opcode.FPExt or Opcode.FPTrunc:
                EmitVectorCast(instruction);
                break;

            case Opcode.SIToFP or Opcode.UIToFP or Opcode.FPToSI or Opcode.FPToUI:
                EmitVectorFloatCast(instruction, instruction.Op);
                break;

            case Opcode.BitCast or Opcode.AddrSpaceCast:
                EmitVectorBitCast(instruction);
                break;

            case Opcode.Freeze:
                EmitVector(operands[0], TypeOf(instruction));
                break;

            case Opcode.Select:
                EmitVectorSelect(instruction);
                break;

            case Opcode.ExtractElement:
                EmitExtractElement(instruction);
                break;
            case Opcode.InsertElement:
                EmitInsertElement(instruction);
                break;
            case Opcode.ShuffleVector:
                EmitShuffle((ShuffleVectorInst)instruction);
                break;

            case Opcode.GetElementPtr:
                EmitVectorGetElementPtr((GetElementPtrInst)instruction);
                break;

            default:
                throw new CompileException($"the instruction '{instruction.Op}' of type {instruction.Type} is not supported");
        }
    }

    /// <summary>
    /// The operations of the runtime that take each element in turn. The numbers are part of the interface between
    /// the compiler and compiled assemblies (<c>Rilica.Runtime.Ops.VectorBinary</c> and those after it).
    /// </summary>
    private enum VectorOperation
    {
        // Of two vectors
        UDiv = 0,
        SDiv = 1,
        URem = 2,
        SRem = 3,
        FRem = 7,

        // Of one
        BitReverse = 4,
        Round = 5,

        // Of the elements of one, to a scalar
        ReduceAdd = 0,
        ReduceMul = 1,
        ReduceAnd = 2,
        ReduceOr = 3,
        ReduceXor = 4,
        ReduceSMax = 5,
        ReduceSMin = 6,
        ReduceUMax = 7,
        ReduceUMin = 8,
        ReduceFAdd = 0,
        ReduceFMul = 1,
        ReduceFMax = 2,
        ReduceFMin = 3,
    }

    /// <summary>An operation of two vectors that the runtime does element by element: no instruction does it.</summary>
    private void EmitElementwise(Instruction instruction, VectorOperation operation)
    {
        var type = TypeOf(instruction);
        int left = Hold(instruction.Operands[0], type, exposed: true);
        int right = Hold(instruction.Operands[1], type, exposed: true);
        int result = RentExposed(type);
        EmitElementwise(left, right, result, type, ((VectorType)instruction.Type).Count, operation);
        _il.LoadLocal(result);
        ReturnExposed(type, left);
        ReturnExposed(type, right);
        ReturnExposed(type, result);
    }

    /// <summary>The runtime's operation of the vectors in two locals, into a third.</summary>
    private void EmitElementwise(int left, int right, int result, CilType type, int count, VectorOperation operation)
    {
        EmitLocalAddress(left);
        EmitLocalAddress(right);
        EmitLocalAddress(result);
        _il.LoadConstant((int)operation);
        _il.LoadConstant((int)CilTypes.LaneOf(type));
        _il.LoadConstant(count);
        _il.EmitToken(
            ILOpCode.Call,
            _module.Ops("VectorBinary", SigType.Void, SigType.NativeInt, SigType.NativeInt, SigType.NativeInt, SigType.Int32, SigType.Int32, SigType.Int32),
            6,
            0);
    }

    /// <summary>An operation of one vector that the runtime does element by element.</summary>
    private void EmitElementwise(Value operand, CilType type, int count, VectorOperation operation)
    {
        int held = Hold(operand, type, exposed: true);
        int result = RentExposed(type);
        EmitLocalAddress(held);
        EmitLocalAddress(result);
        _il.LoadConstant((int)operation);
        _il.LoadConstant((int)CilTypes.LaneOf(type));
        _il.LoadConstant(count);
        _il.EmitToken(
            ILOpCode.Call,
            _module.Ops("VectorUnary", SigType.Void, SigType.NativeInt, SigType.NativeInt, SigType.Int32, SigType.Int32, SigType.Int32),
            5,
            0);
        _il.LoadLocal(result);
        ReturnExposed(type, held);
        ReturnExposed(type, result);
    }

    /// <summary>
    /// Shifts each element of the first vector on the stack by the count that is the same element of the second. The
    /// runtime has the instructions that some processors have for that, and does without on others.
    /// </summary>
    private void EmitShiftOfEach(CilType type, Opcode shift)
    {
        var vector = VSig(CilTypes.WidthOf(type), s_t0);
        _il.EmitToken(
            ILOpCode.Call,
            _module.VectorOps(
                shift switch { Opcode.Shl => "VectorShiftLeft", Opcode.LShr => "VectorShiftRight", _ => "VectorShiftRightArithmetic" },
                vector,
                [vector, vector],
                Elem(CilTypes.LaneOf(type))),
            2,
            1);
    }

    private void EmitVectorShift(Instruction instruction)
    {
        var type = TypeOf(instruction);
        var lane = CilTypes.LaneOf(type);
        int width = CilTypes.WidthOf(type);
        var count = instruction.Operands[1];
        ulong? constant = SplatConstant(count);
        if (constant is null && !IsSplat(count))
        {
            // Every element by a count of its own
            EmitVector(instruction.Operands[0], type);
            EmitVector(count, type);
            EmitShiftOfEach(type, instruction.Op);
            return;
        }

        // Every element by the same count, which the instructions that shift a vector take as a scalar
        bool signed = instruction.Op == Opcode.AShr;
        EmitVector(instruction.Operands[0], type);
        EmitSigned(type, signed);
        if (constant is { } known)
        {
            _il.LoadConstant((int)known);
        }
        else
        {
            EmitVector(count, type);
            EmitFirst(width, lane);
            if (lane == Lane.U64)
            {
                _il.Emit(ILOpCode.Conv_i4);
            }
        }

        EmitShiftOfAll(type, instruction.Op);
        if (signed)
        {
            EmitSignedness(type, toSigned: false);
        }
    }

    /// <summary>Makes of the vector of truth values on the stack what an instruction's value is to be.</summary>
    private void EmitAsMaskOf(Instruction instruction, CilType made)
    {
        var wanted = TypeOf(instruction);
        if (made != wanted)
        {
            EmitResize(((VectorType)instruction.Type).Count, made, CilTypes.LaneOf(wanted), signed: true);
        }
    }

    private void EmitVectorCompare(ICmpInst compare)
    {
        Value left = compare.Operands[0], right = compare.Operands[1];
        var type = left is Constant ? TypeOf(right) : TypeOf(left);
        var predicate = compare.Predicate;
        bool signed = predicate is IntPredicate.Sgt or IntPredicate.Sge or IntPredicate.Slt or IntPredicate.Sle;
        if (predicate == IntPredicate.Ne && right is Constant && SplatConstant(right) is 0 && CilTypes.WidthOf(type) == 128)
        {
            // (one instruction of Arm64, also with the operation that takes the bits that two have in common)
            var vector = VSig(128, Elem(CilTypes.LaneOf(type)));
            bool isCommon = left is Instruction { Op: Opcode.And } and && _inlined[and.Id];
            EmitVector(isCommon ? ((Instruction)left).Operands[0] : left, type);
            if (isCommon)
            {
                EmitVector(((Instruction)left).Operands[1], type);
            }

            _il.EmitToken(
                ILOpCode.Call,
                _module.Ops(isCommon ? "VectorHasCommonBits" : "VectorIsNotZero", vector, isCommon ? [vector, vector] : [vector]),
                isCommon ? 2 : 1,
                1);
            EmitAsMaskOf(compare, type);
            return;
        }

        EmitVector(left, type);
        EmitSigned(type, signed);
        EmitVector(right, type);
        EmitSigned(type, signed);
        VecCall(
            type,
            predicate switch
            {
                IntPredicate.Eq or IntPredicate.Ne => "Equals",
                IntPredicate.Ugt or IntPredicate.Sgt => "GreaterThan",
                IntPredicate.Uge or IntPredicate.Sge => "GreaterThanOrEqual",
                IntPredicate.Ult or IntPredicate.Slt => "LessThan",
                _ => "LessThanOrEqual",
            },
            2,
            signed);
        if (signed)
        {
            EmitSignedness(type, toSigned: false);
        }

        if (predicate == IntPredicate.Ne)
        {
            VecCall(type, "OnesComplement", 1);
        }

        EmitAsMaskOf(compare, type);
    }

    private void EmitVectorFloatCompare(FCmpInst compare)
    {
        // The comparisons of vectors are the ordered ones: an unordered one is the opposite of the ordered one that
        // holds where it does not. (The operands are held in locals and can be pushed more than once.)
        Value left = compare.Operands[0], right = compare.Operands[1];
        var type = CilTypes.Of(left.Type);
        int width = CilTypes.WidthOf(type);
        var mask = CilTypes.Vector(width, CilTypes.IntegerOf(CilTypes.BitsOf(CilTypes.LaneOf(type))));

        void Compare(string name, Value a, Value b)
        {
            EmitVector(a, type);
            EmitVector(b, type);
            VecCall(type, name, 2);
        }

        bool negate = false;
        switch (compare.Predicate)
        {
            case FloatPredicate.False or FloatPredicate.True:
                EmitVectorSplat(mask, compare.Predicate == FloatPredicate.True ? ulong.MaxValue : 0);
                EmitAsMaskOf(compare, mask);
                return;

            case FloatPredicate.Oeq:
                Compare("Equals", left, right);
                break;
            case FloatPredicate.Ogt:
                Compare("GreaterThan", left, right);
                break;
            case FloatPredicate.Oge:
                Compare("GreaterThanOrEqual", left, right);
                break;
            case FloatPredicate.Olt:
                Compare("LessThan", left, right);
                break;
            case FloatPredicate.Ole:
                Compare("LessThanOrEqual", left, right);
                break;
            case FloatPredicate.Une:
                Compare("Equals", left, right);
                negate = true;
                break;
            case FloatPredicate.Ugt:
                Compare("LessThanOrEqual", left, right);
                negate = true;
                break;
            case FloatPredicate.Uge:
                Compare("LessThan", left, right);
                negate = true;
                break;
            case FloatPredicate.Ult:
                Compare("GreaterThanOrEqual", left, right);
                negate = true;
                break;
            case FloatPredicate.Ule:
                Compare("GreaterThan", left, right);
                negate = true;
                break;

            // Ordered and not equal is less or greater; unordered or equal is neither
            case FloatPredicate.One or FloatPredicate.Ueq:
                Compare("LessThan", left, right);
                Compare("GreaterThan", left, right);
                VecCall(type, "BitwiseOr", 2);
                negate = compare.Predicate == FloatPredicate.Ueq;
                break;

            // A number equals itself, and what is not a number does not
            default:
                Compare("Equals", left, left);
                Compare("Equals", right, right);
                VecCall(type, "BitwiseAnd", 2);
                negate = compare.Predicate == FloatPredicate.Uno;
                break;
        }

        EmitAs(width, CilTypes.LaneOf(type), false, CilTypes.LaneOf(mask), false);
        if (negate)
        {
            VecCall(mask, "OnesComplement", 1);
        }

        EmitAsMaskOf(compare, mask);
    }

    /// <summary>A conversion that changes the width of every element: of integers, or a float to a double and back.</summary>
    private void EmitVectorCast(Instruction cast)
    {
        var source = cast.Operands[0];
        var from = (VectorType)source.Type;
        var to = (VectorType)cast.Type;
        if (IsMask(to))
        {
            // The lowest bit of each element, as a truth value
            var type = TypeOf(source);
            EmitVector(source, type);
            EmitVectorSplat(type, 1);
            VecCall(type, "BitwiseAnd", 2);
            EmitVectorSplat(type, 1);
            VecCall(type, "Equals", 2);
            EmitAsMaskOf(cast, type);
            return;
        }

        var target = CilTypes.Of(to);
        if (IsMask(from))
        {
            // All ones is -1, which is what a truth value is with its sign; with zeros above it, it is 1
            var mask = MaskType(to.Count, CilTypes.BitsOf(CilTypes.LaneOf(target)));
            EmitVector(source, mask);
            if (cast.Op != Opcode.SExt)
            {
                EmitVectorSplat(mask, 1);
                VecCall(mask, "BitwiseAnd", 2);
            }

            return;
        }

        var have = CilTypes.Of(from);
        EmitVector(source, have);
        if (IsHalf(from.Element) || IsHalf(to.Element))
        {
            EmitHalvesCast(cast.Op, to.Count, have, target);
            return;
        }

        EmitResize(to.Count, have, CilTypes.LaneOf(target), signed: cast.Op == Opcode.SExt);
    }

    /// <summary>
    /// Makes of the numbers of 16 bits on the stack floats, or the nearest of them of floats: the runtime does, which has a
    /// number of 16 bits in each element of 32.
    /// </summary>
    private void EmitHalvesCast(Opcode op, int count, CilType have, CilType target)
    {
        switch (op, CilTypes.LaneOf(have), CilTypes.LaneOf(target))
        {
            case (Opcode.FPExt, Lane.U16, Lane.F32):
            {
                int width = CilTypes.WidthOf(EmitResize(count, have, Lane.U32, signed: false));
                _il.EmitToken(ILOpCode.Call, _module.Ops("HalvesToSingles", VSig(width, Elem(Lane.F32)), VSig(width, Elem(Lane.U32))), 1, 1);
                break;
            }

            case (Opcode.FPTrunc, Lane.F32, Lane.U16):
            {
                int width = CilTypes.WidthOf(have);
                _il.EmitToken(ILOpCode.Call, _module.Ops("SinglesToHalves", VSig(width, Elem(Lane.U32)), VSig(width, Elem(Lane.F32))), 1, 1);
                EmitResize(count, CilTypes.Vector(width, Lane.U32), Lane.U16, signed: false);
                break;
            }

            default:
                throw new CompileException($"the instruction '{op}' from {CilTypes.LaneOf(have)} to {CilTypes.LaneOf(target)} for vectors of half is not supported");
        }
    }

    /// <summary>
    /// A conversion between integers and floating point. To integers it is the runtime's, which gives the furthest number
    /// there is for one that is further, and zero for what is no number.
    /// </summary>
    private void EmitVectorFloatCast(Instruction cast, Opcode op)
    {
        var source = cast.Operands[0];
        var from = (VectorType)source.Type;
        var to = (VectorType)cast.Type;
        bool signed = op is Opcode.SIToFP or Opcode.FPToSI;
        if (IsMask(from) && !IsMask(to))
        {
            // The bits of the number that a truth is, which is -1 as a number with a sign, where it holds
            var number = CilTypes.Of(to);
            int size = CilTypes.BitsOf(CilTypes.LaneOf(number));
            var mask = MaskType(to.Count, size);
            double truth = signed ? -1 : 1;
            EmitVector(source, mask);
            EmitVectorSplat(mask, size == 32 ? BitConverter.SingleToUInt32Bits((float)truth) : BitConverter.DoubleToUInt64Bits(truth));
            VecCall(mask, "BitwiseAnd", 2);
            EmitAs(CilTypes.WidthOf(number), CilTypes.LaneOf(mask), false, CilTypes.LaneOf(number), false);
            return;
        }

        if (IsMask(to))
        {
            throw new CompileException($"a conversion from {from} to {to} is not supported");
        }

        var have = CilTypes.Of(from);
        var target = CilTypes.Of(to);
        int count = to.Count;
        if (op is Opcode.SIToFP or Opcode.UIToFP)
        {
            int bits = CilTypes.BitsOf(CilTypes.LaneOf(target));
            if (CilTypes.BitsOf(CilTypes.LaneOf(have)) > bits)
            {
                // An integer of 64 bits to a float: rounded once, which a way through a double is not
                int held = Hold(source, have, exposed: true);
                int result = RentExposed(target);
                EmitLocalAddress(held);
                EmitLocalAddress(result);
                _il.LoadConstant(signed ? 1 : 0);
                _il.LoadConstant(count);
                _il.EmitToken(
                    ILOpCode.Call,
                    _module.Ops("VectorInt64ToSingle", SigType.Void, SigType.NativeInt, SigType.NativeInt, SigType.Int32, SigType.Int32),
                    4,
                    0);
                _il.LoadLocal(result);
                ReturnExposed(have, held);
                ReturnExposed(target, result);
                return;
            }

            // As wide as the number first, which is exact, and then the conversion that the processor has
            EmitVector(source, have);
            var integers = EmitResize(count, have, CilTypes.IntegerOf(bits), signed);
            var lane = CilTypes.LaneOf(integers);
            int width = CilTypes.WidthOf(integers);
            EmitSigned(integers, signed);
            VecMethod(
                width, bits == 32 ? "ConvertToSingle" : "ConvertToDouble", VSig(width, Elem(CilTypes.LaneOf(target))), [VSig(width, Elem(lane, signed))]);
            return;
        }

        // To an integer as wide as the number (a float of 32 bits as a double where the integer has 64), then cut
        EmitVector(source, have);
        if (CilTypes.LaneOf(have) == Lane.F32 && CilTypes.LaneOf(target) == Lane.U64)
        {
            have = EmitResize(count, have, Lane.F64, signed: false);
        }

        {
            var lane = CilTypes.LaneOf(have);
            int bits = CilTypes.BitsOf(lane), width = CilTypes.WidthOf(have);
            var integer = CilTypes.IntegerOf(bits);

            // (an integer narrower than the number is cut from the signed one, which has every value of it)
            bool asSigned = signed || CilTypes.BitsOf(CilTypes.LaneOf(target)) < bits;
            string name = (asSigned ? "ConvertToInt" : "ConvertToUInt") + bits;
            VecMethod(width, name, VSig(width, Elem(integer, asSigned)), [VSig(width, Elem(lane))]);
            EmitAs(width, integer, asSigned, integer, false);
            EmitResize(count, CilTypes.Vector(width, integer), CilTypes.LaneOf(target), signed: false);
        }
    }

    /// <summary>
    /// Pushes the truth values of a vector as the bits of an integer, the first as the lowest, and returns the
    /// integer's type.
    /// </summary>
    private CilType EmitMaskBits(Value mask)
    {
        var type = TypeOf(mask);
        int width = CilTypes.WidthOf(type);
        int count = ((VectorType)mask.Type).Count;
        EmitVector(mask, type);
        VecMethod(
            width, "ExtractMostSignificantBits", width == 512 ? SigType.UInt64 : SigType.UInt32, [VSig(width, s_t0)], Elem(CilTypes.LaneOf(type)));

        // (the elements the vector has too many are of any bits)
        if (count < CilTypes.LaneCount(type))
        {
            if (width == 512)
            {
                _il.LoadConstant((long)((1UL << count) - 1));
            }
            else
            {
                _il.LoadConstant((int)((1u << count) - 1));
            }

            _il.Emit(ILOpCode.And);
        }

        return width == 512 ? CilType.I8 : CilType.I4;
    }

    private void EmitVectorBitCast(Instruction cast)
    {
        var source = cast.Operands[0];
        if (source.Type is VectorType from && cast.Type is VectorType to)
        {
            if (IsMask(from) && IsMask(to))
            {
                EmitVector(source, TypeOf(cast));
                return;
            }

            var have = CilTypes.Of(from);
            var target = CilTypes.Of(to);
            if (IsMask(from) || IsMask(to) || CilTypes.WidthOf(have) != CilTypes.WidthOf(target))
            {
                throw new CompileException($"a bitcast from {from} to {to} is not supported");
            }

            EmitVector(source, have);
            EmitAs(CilTypes.WidthOf(have), CilTypes.LaneOf(have), false, CilTypes.LaneOf(target), false);
            return;
        }

        var scalar = CilTypes.Of(source.Type is VectorType ? cast.Type : source.Type);
        if (source.Type is VectorType vector)
        {
            if (IsMask(vector))
            {
                // The truth values as the bits of an integer
                var bits = EmitMaskBits(source);
                if (bits != scalar && scalar is CilType.I4 or CilType.I8)
                {
                    EmitConvert(bits, scalar, signed: false);
                }
                else if (bits != scalar)
                {
                    throw new CompileException($"a bitcast from {vector} to {cast.Type} is not supported");
                }

                return;
            }

            var have = CilTypes.Of(vector);
            int size = vector.Count * ElementBits(vector.Element);
            if (CilTypes.WidthOf(have) != 128)
            {
                throw new CompileException($"a bitcast from {vector} to {cast.Type} is not supported");
            }

            // (the bits above those of the vector are any, as those above a number's are)
            EmitVector(source, have);
            if (size > 64)
            {
                EmitAs(128, CilTypes.LaneOf(have), false, Lane.U64, false);
                _il.EmitToken(ILOpCode.Call, _module.Ops("VectorToInt128", _module.Sig(CilType.I128), VSig(128, SigType.UInt64)), 1, 1);
                return;
            }

            var lane = CilTypes.IntegerOf(FunctionLowering.IntegerOf(size).Align * 8);
            EmitAs(128, CilTypes.LaneOf(have), false, lane, false);
            EmitFirst(128, lane);
            if (scalar == CilType.R4)
            {
                Ops("Int32BitsToSingle", CilType.R4, CilType.I4);
            }
            else if (scalar == CilType.R8)
            {
                Ops("Int64BitsToDouble", CilType.R8, CilType.I8);
            }

            return;
        }

        {
            // A scalar as the bits of a vector
            var result = (VectorType)cast.Type;
            var target = CilTypes.Of(result);
            int size = result.Count * ElementBits(result.Element);
            if (IsMask(result) || CilTypes.WidthOf(target) != 128)
            {
                throw new CompileException($"a bitcast from {source.Type} to {result} is not supported");
            }

            EmitValue(source);
            if (size > 64)
            {
                _il.EmitToken(ILOpCode.Call, _module.Ops("Int128ToVector", VSig(128, SigType.UInt64), _module.Sig(CilType.I128)), 1, 1);
                EmitAs(128, Lane.U64, false, CilTypes.LaneOf(target), false);
                return;
            }

            if (scalar == CilType.R4)
            {
                Ops("SingleToInt32Bits", CilType.I4, CilType.R4);
            }
            else if (scalar == CilType.R8)
            {
                Ops("DoubleToInt64Bits", CilType.I8, CilType.R8);
            }

            var lane = size > 32 ? Lane.U64 : Lane.U32;
            EmitScalarVector(128, lane);
            EmitAs(128, lane, false, CilTypes.LaneOf(target), false);
        }
    }

    private void EmitVectorSelect(Instruction select)
    {
        var type = TypeOf(select);
        Value condition = select.Operands[0], whenTrue = select.Operands[1], whenFalse = select.Operands[2];
        if (condition.Type is VectorType)
        {
            // Element by element: the bits of the one where the condition's element is all ones, of the other where
            // it is all zeros
            int width = CilTypes.WidthOf(type);
            var lane = CilTypes.LaneOf(type);
            var mask = CilTypes.Vector(width, CilTypes.IntegerOf(CilTypes.BitsOf(lane)));
            EmitVector(condition, mask);
            EmitAs(width, CilTypes.LaneOf(mask), false, lane, false);
            EmitVector(whenTrue, type);
            EmitVector(whenFalse, type);
            VecCall(type, "ConditionalSelect", 3);
            return;
        }

        // One of two vectors as a whole
        int first = Hold(whenTrue, type), result = Hold(whenFalse, type);
        var end = _il.DefineLabel();
        EmitValue(condition, Extension.Zero);
        _il.Branch(ILOpCode.Brfalse, end);
        _il.LoadLocal(first);
        _il.StoreLocal(result);
        _il.MarkLabel(end);
        _il.LoadLocal(result);
        ReturnScratch(type, first);
        ReturnScratch(type, result);
    }

    /// <summary>
    /// Pushes the index of an element as the methods that get and set one take it. Any element is right for one that the vector
    /// does not have, and no exception is: LLVM moves such an instruction before what keeps the index within the vector.
    /// </summary>
    private void EmitElementIndex(Value index, CilType type)
    {
        int last = (CilTypes.WidthOf(type) / CilTypes.BitsOf(CilTypes.LaneOf(type))) - 1;
        if (index is ConstantInt constant)
        {
            _il.LoadConstant((int)constant.ZExtValue & last);
            return;
        }

        EmitValue(index, Extension.Zero);
        EmitConvert(CilTypes.Of(index.Type), CilType.I4, signed: false);
        _il.LoadConstant(last);
        _il.Emit(ILOpCode.And);
    }

    /// <summary>Whether the element that an instruction takes out of a vector has all the bits that the runtime's has, which are 8 or 16.</summary>
    private bool IsWholeLane(Instruction extract) =>
        CilTypes.BitsOf(CilTypes.LaneOf(TypeOf(extract.Operands[0]))) is (8 or 16) and var bits && bits == extract.Type.IntegerBits;

    private void EmitExtractElement(Instruction extract, bool signed = false)
    {
        var source = extract.Operands[0];
        var type = TypeOf(source);
        int width = CilTypes.WidthOf(type);
        var lane = CilTypes.LaneOf(type);
        var index = extract.Operands[1];
        EmitVector(source, type);
        if (index is ConstantInt { IsZero: true })
        {
            EmitSigned(type, signed);
            EmitFirst(width, lane, signed);
        }
        else if (index is ConstantInt || CilTypes.IsFloat(lane))
        {
            EmitSigned(type, signed);
            EmitElementIndex(index, type);
            VecMethod(width, "GetElement", s_t0, [VSig(width, s_t0), SigType.Int32], Elem(lane, signed));
        }
        else if (((VectorType)source.Type).Count * CilTypes.BitsOf(lane) <= 64)
        {
            // (GetElement stores the vector and reads the element, and is the first one's way where the JIT knows that it is 0:
            // the elements of a small vector are an integer, which is shifted)
            EmitAs(width, lane, false, Lane.U64, false);
            EmitFirst(width, Lane.U64);
            EmitElementIndex(index, type);
            _il.LoadConstant(BitOperations.Log2((uint)CilTypes.BitsOf(lane)));
            _il.Emit(ILOpCode.Shl);
            _il.Emit(ILOpCode.Shr_un);
            switch (lane)
            {
                case Lane.U8:
                    _il.Emit(signed ? ILOpCode.Conv_i1 : ILOpCode.Conv_u1);
                    break;
                case Lane.U16:
                    _il.Emit(signed ? ILOpCode.Conv_i2 : ILOpCode.Conv_u2);
                    break;
                case Lane.U32:
                    _il.Emit(ILOpCode.Conv_i4);
                    break;
            }
        }
        else
        {
            EmitSigned(type, signed);
            EmitElementIndex(index, type);
            _il.EmitToken(ILOpCode.Call, _module.VectorOps("VectorElement", s_t0, [VSig(width, s_t0), SigType.Int32], Elem(lane, signed)), 2, 1);
        }

        // (a truth value of an element of 64 bits)
        if (lane == Lane.U64 && CilTypes.Of(extract.Type) == CilType.I4)
        {
            _il.Emit(ILOpCode.Conv_i4);
        }
    }

    /// <summary>The bytes of an element that is whole ones, as it is in memory, and 0 for one that is not.</summary>
    private static int WholeBytesOf(VectorType type) => type.Element switch
    {
        IntType { Bits: 8 or 16 or 32 or 64 } or FloatType { Bits: 32 or 64 } or PointerType => ElementBits(type.Element) / 8,
        _ => 0,
    };

    private void EmitInsertElement(Instruction insert)
    {
        var type = TypeOf(insert);
        int width = CilTypes.WidthOf(type);
        var lane = CilTypes.LaneOf(type);
        Value vector = insert.Operands[0], element = insert.Operands[1], index = insert.Operands[2];
        bool isFirst = vector is ConstantUndef && index is ConstantInt { IsZero: true };
        if (element is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } load && _inlined[load.Id] &&
            WholeBytesOf((VectorType)insert.Type) is var size and not 0 && (isFirst ? size >= 4 : width == 128 && index is ConstantInt))
        {
            if (isFirst)
            {
                EmitAccessAddress(load);
                EmitScalarLoad(size, width, isVolatile: false);
                EmitAs(width, IntegerLaneOf(size), false, lane, false);
                return;
            }

            var integer = CilTypes.IntegerOf(8 * size);
            EmitVector(vector, type);
            EmitAs(width, lane, false, integer, false);
            EmitAccessAddress(load);
            EmitElementLoad(integer, (int)((ConstantInt)index).ZExtValue);
            EmitAs(width, integer, false, lane, false);
            return;
        }

        if (isFirst)
        {
            // The first element of a vector that has no other yet
            EmitLaneScalar(element, lane);
            EmitScalarVector(width, lane);
            return;
        }

        EmitVector(vector, type);
        EmitElementIndex(index, type);
        EmitLaneScalar(element, lane);
        VecMethod(width, "WithElement", VSig(width, s_t0), [VSig(width, s_t0), SigType.Int32, s_t0], Elem(lane));
    }

    /// <summary>Whether the code of a shuffle pushes one of its operands, and does so once.</summary>
    private static bool TakesOnce(ShuffleVectorInst shuffle, int operand)
    {
        var from = (VectorType)shuffle.Operands[0].Type;
        var type = (VectorType)shuffle.Type;
        if (IsMask(from) || !Array.Exists(shuffle.Mask, index => index >= 0 && index / from.Count == operand))
        {
            return false;
        }

        // (one element in all of them)
        int single = Array.Find(shuffle.Mask, static index => index >= 0);
        if (Array.TrueForAll(shuffle.Mask, index => index < 0 || index == single))
        {
            return true;
        }

        int bits = ElementBits(type.Element), width = CilTypes.WidthFor(type.Count * bits), sourceWidth = CilTypes.WidthFor(from.Count * bits);
        return width <= 128 && sourceWidth <= 128;
    }

    private void EmitShuffle(ShuffleVectorInst shuffle)
    {
        Value first = shuffle.Operands[0], second = shuffle.Operands[1];
        var from = (VectorType)first.Type;
        var type = TypeOf(shuffle);
        var lane = CilTypes.LaneOf(type);
        int width = CilTypes.WidthOf(type), bits = CilTypes.BitsOf(lane);
        var sourceType = IsMask(from) ? MaskType(from.Count, bits) : CilTypes.Of(from);
        int sourceWidth = CilTypes.WidthOf(sourceType);
        int count = from.Count;
        var mask = shuffle.Mask;
        bool usesSecond = Array.Exists(mask, index => index >= count);
        bool usesFirst = Array.Exists(mask, index => index >= 0 && index < count);

        // (the operands are held in locals: each is pushed as often as the code needs it)
        void Element(int index)
        {
            EmitVector(index < count ? first : second, sourceType);
            if (index % count == 0)
            {
                EmitFirst(sourceWidth, lane);
                return;
            }

            _il.LoadConstant(index % count);
            VecMethod(sourceWidth, "GetElement", s_t0, [VSig(sourceWidth, s_t0), SigType.Int32], Elem(lane));
        }

        // One element in all of them
        int single = Array.Find(mask, static index => index >= 0);
        if (Array.TrueForAll(mask, index => index < 0 || index == single))
        {
            single = Math.Max(single, 0);
            if ((single < count ? first : second) is Instruction { Op: Opcode.InsertElement, Operands: [var rest, var element, ConstantInt place] } insert && _inlined[insert.Id] &&
                !IsInlined(rest) && place.ZExtValue == (ulong)(single % count) && !IsMask(from))
            {
                // A number that is made a vector only for this
                EmitLaneScalar(element, lane);
            }
            else
            {
                Element(single);
            }

            VecMethod(width, "Create", VSig(width, s_t0), [s_t0], Elem(lane));
            return;
        }

        bool inOrder = true;
        for (int i = 0; i < mask.Length; i++)
        {
            inOrder &= mask[i] < 0 || mask[i] == mask[0] + i;
        }

        if (inOrder && mask[0] >= 0 && !(usesFirst && usesSecond))
        {
            // A stretch of one operand: the operand itself, a half or a quarter of it, or the lower part of a wider vector
            var source = usesSecond ? second : first;
            int start = usesSecond ? mask[0] - count : mask[0];
            int sourceLanes = CilTypes.LaneCount(sourceType), lanes = CilTypes.LaneCount(type);
            if (start == 0 && sourceWidth <= width)
            {
                EmitVector(source, sourceType);
                for (int w = sourceWidth; w < width; w *= 2)
                {
                    VecMethod(w, $"ToVector{w * 2}Unsafe", VSig(w * 2, s_t0), [VSig(w, s_t0)], Elem(lane));
                }

                return;
            }

            if (sourceWidth > width && start % lanes == 0 && mask.Length <= lanes)
            {
                EmitVector(source, sourceType);
                int at = start, span = sourceLanes;
                for (int w = sourceWidth; w > width; w /= 2)
                {
                    span /= 2;
                    VecMethod(w, at >= span ? "GetUpper" : "GetLower", VSig(w / 2, s_t0), [VSig(w, s_t0)], Elem(lane));
                    at %= span;
                }

                return;
            }
        }

        if (inOrder && mask[0] == 0 && mask.Length == 2 * count && count == CilTypes.LaneCount(sourceType) && width == 2 * sourceWidth)
        {
            // One after the other
            EmitVector(first, sourceType);
            EmitVector(second, sourceType);
            VecMethod(width, "Create", VSig(width, s_t0), [VSig(sourceWidth, s_t0), VSig(sourceWidth, s_t0)], Elem(lane));
            return;
        }

        // Each 128 bits of the result of those of the operands that they have elements of. That is what every processor
        // permutes in one instruction, and no matter which they are
        if (sourceWidth == width && width > 128)
        {
            EmitByWidth(type, Whole, () => Pieces(0, width));
        }
        else
        {
            Pieces(0, width);
        }

        // The elements of each operand put where the mask has them, with zeros where it has the other's
        void Whole()
        {
            if (usesFirst)
            {
                EmitVector(first, sourceType);
                EmitPermute(type, mask, 0, count);
            }

            if (usesSecond)
            {
                EmitVector(second, sourceType);
                EmitPermute(type, mask, count, count);
                if (usesFirst)
                {
                    VecCall(type, "BitwiseOr", 2);
                }
            }
        }

        void Pieces(int at, int wide)
        {
            if (wide > 128)
            {
                Pieces(at, wide / 2);
                Pieces(at + (wide / 2), wide / 2);
                VecMethod(wide, "Create", VSig(wide, s_t0), [VSig(wide / 2, s_t0), VSig(wide / 2, s_t0)], Elem(lane));
                return;
            }

            var piece = CilTypes.Vector(128, lane);
            int lanes = 128 / bits;
            int[] part = [.. Enumerable.Range(at / bits, lanes).Select(i => i < mask.Length ? mask[i] : -1)];

            // (an operand that is narrower than its type here has the second after the elements that it has)
            int[] from = [.. part.Where(static index => index >= 0).Select(StretchOf).Distinct()];
            if (from.Length is 1 or 2)
            {
                var bytes = new int[16];
                for (int i = 0; i < bytes.Length; i++)
                {
                    int size = bits / 8, index = part[i / size];
                    bytes[i] = index < 0
                        ? -1
                        : (16 * Array.IndexOf(from, StretchOf(index))) + ((index < count ? index : index - count) % lanes * size) + (i % size);
                }

                EmitPlanned(ShufflePlan.Of(bytes), piece, i => Stretch(from[Math.Min(i, from.Length - 1)]));
                return;
            }

            bool isFirst = true;
            foreach (int stretch in from)
            {
                Stretch(stretch);
                int start = stretch >= 0 ? stretch * lanes : count + (~stretch * lanes);
                EmitPermute(piece, part, start, Math.Min(lanes, (stretch >= 0 ? count : 2 * count) - start));
                if (!isFirst)
                {
                    VecCall(piece, "BitwiseOr", 2);
                }

                isFirst = false;
            }

            if (isFirst)
            {
                EmitVectorBytes(piece, new byte[16]);
            }

            // Which 128 bits an element is in: of the first operand their number, of the second its complement
            int StretchOf(int index) => index < count ? index / lanes : ~((index - count) / lanes);

            void Stretch(int number)
            {
                EmitVector(number >= 0 ? first : second, sourceType);
                int place = number >= 0 ? number : ~number, span = sourceWidth / 128;
                for (int w = sourceWidth; w > 128; w /= 2)
                {
                    span /= 2;
                    VecMethod(w, place >= span ? "GetUpper" : "GetLower", VSig(w / 2, s_t0), [VSig(w, s_t0)], Elem(lane));
                    place %= span;
                }
            }
        }
    }

    /// <summary>
    /// Puts 128 bits together from one or two vectors of a type, each pushed by <paramref name="push"/>, which gets its
    /// number, as a plan says.
    /// </summary>
    private void EmitPlanned(ShufflePlan plan, CilType type, Action<int> push)
    {
        var lane = CilTypes.LaneOf(type);
        var taken = plan.Kind == ShuffleKind.Extract ? Lane.U8 : CilTypes.IntegerOf(8 * plan.Size);
        var places = plan.Places;
        int count = places.Length;
        var vector = VSig(128, Elem(taken));

        void Operand(int number)
        {
            if (plan.Before is { } before)
            {
                EmitPlanned(before, type, push);
            }
            else
            {
                push(plan.IsSwapped ? 1 - number : number);
            }

            EmitAs(128, lane, false, taken, false);
        }

        // The bytes of the first vector's elements in their places, and all ones, which is no place, for the others
        void Indices(int first, int outside)
        {
            var indices = new byte[16];
            for (int i = 0; i < count; i++)
            {
                int index = places[i] - first;
                bool isInside = index >= 0 && index < count;
                indices.AsSpan(i * plan.Size, plan.Size).Fill(isInside ? (byte)0 : (byte)0xFF);
                if (isInside)
                {
                    indices[i * plan.Size] = (byte)index;
                }
                else if (outside >= 0)
                {
                    indices.AsSpan(i * plan.Size, plan.Size).Clear();
                    indices[i * plan.Size] = (byte)((outside + i) & (count - 1));
                }
            }

            EmitVectorBytes(CilTypes.Vector(128, taken), indices);
        }

        void Permuted(int first, int outside)
        {
            Indices(first, outside);
            VecMethod(128, "Shuffle", vector, [vector, vector]);
        }

        void Helper(string name, params ReadOnlySpan<SigType> more) =>
            _il.EmitToken(ILOpCode.Call, _module.Ops(name, vector, [vector, vector, .. more]), 2 + more.Length, 1);

        switch (plan.Kind)
        {
            case ShuffleKind.Same:
                push(plan.IsSwapped ? 1 : 0);
                return;

            // (what is not used gets what would be there if the elements followed each other)
            case ShuffleKind.Permute when plan.KindWithItself is { } kind:
                Operand(0);
                Indices(0, ShufflePlan.StartOf(places) & (count - 1));
                if (kind == ShuffleKind.Extract)
                {
                    _il.LoadConstant(ShufflePlan.StartOf(places) & (count - 1));
                    Helper("VectorPermuteExtract", SigType.UInt8);
                }
                else
                {
                    Helper("VectorPermute" + kind);
                }

                break;

            case ShuffleKind.Permute:
                Operand(0);
                Permuted(0, ShufflePlan.StartOf(places) & (count - 1));
                break;

            case ShuffleKind.Extract:
                Operand(0);
                Operand(1);
                _il.LoadConstant(ShufflePlan.StartOf(places) * plan.Size);
                Helper("VectorExtract", SigType.UInt8);
                break;

            case ShuffleKind.Select:
            {
                var chosen = new byte[16];
                for (int i = 0; i < count; i++)
                {
                    chosen.AsSpan(i * plan.Size, plan.Size).Fill(places[i] < count ? (byte)0xFF : (byte)0);
                }

                EmitVectorBytes(CilTypes.Vector(128, taken), chosen);
                Operand(0);
                Operand(1);
                VecCall(CilTypes.Vector(128, taken), "ConditionalSelect", 3);
                break;
            }

            // The number of each element among the four that it is taken of, two bits each
            case ShuffleKind.Halves:
                Operand(0);
                Operand(1);
                _il.LoadConstant(Enumerable.Range(0, 4).Sum(i => (places[i] < 0 ? i : places[i] & 3) << (2 * i)));
                Indices(0, -1);
                Indices(count, -1);
                Helper("VectorHalves", SigType.UInt8, vector, vector);
                break;

            // (the numbers of bytes among those of both vectors, and among those of each)
            case ShuffleKind.Any:
            {
                var bytes = VSig(128, SigType.UInt8);
                Operand(0);
                EmitAs(128, taken, false, Lane.U8, false);
                Operand(1);
                EmitAs(128, taken, false, Lane.U8, false);
                foreach (int from in (ReadOnlySpan<int>)[-1, 0, count])
                {
                    var numbers = new byte[16];
                    for (int i = 0; i < 16; i++)
                    {
                        int place = places[i / plan.Size] - Math.Max(from, 0);
                        bool isInside = place >= 0 && (from < 0 || place < count);
                        numbers[i] = isInside ? (byte)((place * plan.Size) + (i % plan.Size)) : (byte)0xFF;
                    }

                    EmitVectorBytes(CilTypes.Vector(128, Lane.U8), numbers);
                }

                _il.EmitToken(ILOpCode.Call, _module.Ops("VectorLookUp", bytes, [bytes, bytes, bytes, bytes, bytes]), 5, 1);
                EmitAs(128, Lane.U8, false, taken, false);
                break;
            }

            default:
                Operand(0);
                Operand(1);
                Helper("Vector" + plan.Kind);
                break;
        }

        EmitAs(128, taken, false, lane, false);
    }

    /// <summary>
    /// Puts the elements of the vector on the stack where a mask names them, which begins to count so many elements
    /// before the vector's first: an index outside a vector gives zero.
    /// </summary>
    private void EmitPermute(CilType type, int[] mask, int offset, int count)
    {
        var lane = CilTypes.LaneOf(type);
        int width = CilTypes.WidthOf(type), size = CilTypes.BitsOf(lane) / 8;
        var indexLane = CilTypes.IntegerOf(8 * size);
        bool signedIndex = CilTypes.IsFloat(lane);
        var indices = new byte[width / 8];
        indices.AsSpan().Fill(0xFF);
        for (int i = 0; i < mask.Length; i++)
        {
            int index = mask[i] - offset;
            if (index >= 0 && index < count)
            {
                indices.AsSpan(i * size, size).Clear();
                indices[i * size] = (byte)index;
            }
        }

        EmitVectorBytes(CilTypes.Vector(width, indexLane), indices);
        EmitAs(width, indexLane, false, indexLane, signedIndex);
        VecMethod(width, "Shuffle", VSig(width, Elem(lane)), [VSig(width, Elem(lane)), VSig(width, Elem(indexLane, signedIndex))]);
    }

    /// <summary>
    /// The number of the field that an index of a getelementptr names: a constant, or for several pointers at once a vector
    /// that is the same constant throughout.
    /// </summary>
    private static int FieldOf(Value index) =>
        (int)((index is ConstantInt known ? known.ZExtValue : SplatConstant(index)) ??
            throw new CompileException("a getelementptr steps into a structure by an index that is no constant"));

    /// <summary>The addresses of the elements of several objects at once: a vector of pointers.</summary>
    private void EmitVectorGetElementPtr(GetElementPtrInst gep)
    {
        var type = TypeOf(gep);
        int width = CilTypes.WidthOf(type);
        var lane = CilTypes.LaneOf(type);
        int count = ((VectorType)gep.Type).Count;

        // A scalar is the same for every element
        void Splat()
        {
            if (lane == Lane.U64 && _module.PointerType == CilType.I4)
            {
                _il.Emit(ILOpCode.Conv_u8);
            }

            VecMethod(width, "Create", VSig(width, s_t0), [s_t0], Elem(lane));
        }

        if (gep.Operands[0].Type is VectorType)
        {
            EmitVector(gep.Operands[0], type);
        }
        else
        {
            EmitValue(gep.Operands[0]);
            Splat();
        }

        IRType stepped = gep.SourceElementType;
        long constant = 0;
        for (int i = 1; i < gep.Operands.Length; i++)
        {
            var index = gep.Operands[i];
            long size;
            if (i == 1)
            {
                size = stepped.Size;
            }
            else if (stepped is StructType structure)
            {
                int field = FieldOf(index);
                constant += structure.Offsets[field];
                stepped = structure.Elements[field];
                continue;
            }
            else
            {
                size = StepInto(ref stepped);
            }

            if (index is ConstantInt scalar)
            {
                constant += scalar.SExtValue * size;
                continue;
            }

            if (size == 0)
            {
                continue;
            }

            if (index.Type is VectorType indices)
            {
                var have = CilTypes.Of(indices);
                EmitVector(index, have);
                EmitResize(count, have, lane, signed: true);
            }
            else
            {
                EmitValue(index, Extension.Sign);
                EmitConvert(CilTypes.Of(index.Type), _module.PointerType, signed: true);
                Splat();
            }

            if (size != 1)
            {
                EmitVectorSplat(type, (ulong)size);
                VecCall(type, "Multiply", 2);
            }

            VecCall(type, "Add", 2);
        }

        if (constant != 0)
        {
            EmitVectorSplat(type, (ulong)constant);
            VecCall(type, "Add", 2);
        }
    }

    // ---- Memory ----

    /// <summary>Loads a vector from the host address on the stack: the bytes of its elements, and no byte more.</summary>
    private void EmitVectorLoad(VectorType vector, bool isVolatile)
    {
        var type = CilTypes.Of(vector);
        int size = VectorBytes(vector);
        int width = CilTypes.WidthOf(type);
        var lane = CilTypes.LaneOf(type);
        if (size * 8 == width)
        {
            EmitAccessPrefixes(1, size, isVolatile);
            _il.EmitToken(ILOpCode.Ldobj, _module.VectorToken(type), 1, 1);
            return;
        }

        if (size is 1 or 2 or 4 or 8)
        {
            EmitScalarLoad(size, width, isVolatile);
            EmitAs(width, IntegerLaneOf(size), false, lane, false);
            return;
        }

        int address = RentScratch(CilType.Ptr);
        _il.StoreLocal(address);
        Load(0, size, width);
        ReturnScratch(CilType.Ptr, address);

        // Pushes so many of the bytes from a place on as the first of a vector of a width: a half of it in one move, and of
        // the rest what is a power of two each. No local is written on the way: a processor that reads one as a whole
        // waits for the pieces that were written to it
        void Load(int at, int bytes, int wide)
        {
            if (bytes * 8 == wide)
            {
                Address(at);
                EmitAccessPrefixes(1, bytes, isVolatile);
                _il.EmitToken(ILOpCode.Ldobj, _module.VectorToken(CilTypes.Vector(wide, lane)), 1, 1);
            }
            else if (wide > 128 && bytes <= wide / 16)
            {
                Load(at, bytes, wide / 2);
                VecMethod(wide / 2, $"ToVector{wide}Unsafe", VSig(wide, s_t0), [VSig(wide / 2, s_t0)], Elem(lane));
            }
            else if (wide > 128)
            {
                int half = wide / 2;
                Load(at, half / 8, half);
                Load(at + (half / 8), bytes - (half / 8), half);
                VecMethod(wide, "Create", VSig(wide, s_t0), [VSig(half, s_t0), VSig(half, s_t0)], Elem(lane));
            }
            else
            {
                int first = 1 << BitOperations.Log2((uint)bytes);
                Address(at);
                EmitScalarLoad(first, wide, isVolatile);
                var have = IntegerLaneOf(first);
                for (int done = first; done < bytes;)
                {
                    int piece = 1 << BitOperations.Log2((uint)(bytes - done));
                    var with = CilTypes.IntegerOf(piece * 8);
                    EmitAs(wide, have, false, with, false);
                    if (isVolatile)
                    {
                        _il.LoadConstant(done / piece);
                        Address(at + done);
                        EmitAccessPrefixes(1, piece, isVolatile);
                        _il.Emit(LoadOf(piece));
                        VecMethod(wide, "WithElement", VSig(wide, s_t0), [VSig(wide, s_t0), SigType.Int32, s_t0], Elem(with));
                    }
                    else
                    {
                        Address(at + done);
                        EmitElementLoad(with, done / piece);
                    }

                    have = with;
                    done += piece;
                }

                EmitAs(wide, have, false, lane, false);
            }
        }

        void Address(int at)
        {
            _il.LoadLocal(address);
            EmitAddressOffset(at);
        }
    }

    /// <summary>
    /// What a scalar of 1, 2, 4 or 8 bytes loads from the address on the stack, as the lowest element of a vector. One of 4 or
    /// 8 is loaded as a floating point number, which is into a register of vectors.
    /// </summary>
    private void EmitScalarLoad(int size, int width, bool isVolatile)
    {
        EmitAccessPrefixes(1, size, isVolatile);
        var lane = size switch { 4 => Lane.F32, 8 => Lane.F64, _ => Lane.U32 };
        _il.Emit(size switch { 4 => ILOpCode.Ldind_r4, 8 => ILOpCode.Ldind_r8, _ => LoadOf(size) });
        EmitScalarVector(width, lane);
        EmitAs(width, lane, false, IntegerLaneOf(size), false);
    }

    /// <summary>Loads an element from the address on the stack into the vector of 128 bits under it.</summary>
    private void EmitElementLoad(Lane integer, int index)
    {
        var vector = VSig(128, Elem(integer));
        _il.LoadConstant(index);
        _il.EmitToken(ILOpCode.Call, _module.Ops("VectorLoadElement", vector, vector, SigType.NativeInt, SigType.UInt8), 3, 1);
    }

    /// <summary>Stores a constant element of a vector of 128 bits by itself, if that is all that a store does.</summary>
    private bool TryEmitElementStore(StoreInst store)
    {
        if (store is not { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Operands: [Instruction { Op: Opcode.ExtractElement, Operands: [var vector, ConstantInt index] } extract, _] } ||
            !_inlined[extract.Id] || TypeOf(vector) is var type && CilTypes.WidthOf(type) != 128 || WholeBytesOf((VectorType)vector.Type) is var size && size == 0)
        {
            return false;
        }

        var lane = CilTypes.LaneOf(type);
        EmitAccessAddress(store);
        EmitVector(vector, type);
        EmitElementStore(size, lane, (int)index.ZExtValue);
        return true;
    }

    /// <summary>Stores an element of so many bytes of the vector of 128 bits on the stack through the address under it.</summary>
    private void EmitElementStore(int size, Lane lane, int index)
    {
        var integer = CilTypes.IntegerOf(8 * size);
        EmitAs(128, lane, false, integer, false);
        _il.LoadConstant(index);
        _il.EmitToken(ILOpCode.Call, _module.Ops("VectorStoreElement", SigType.Void, SigType.NativeInt, VSig(128, Elem(integer)), SigType.UInt8), 3, 0);
    }

    /// <summary>
    /// Makes the scalar on the stack the first element of a vector, of which the others are not defined. They are zeros where
    /// that is the same instruction: a processor of Arm64 puts an element into a register that it has to wait for, and
    /// moves a scalar to one of which nothing is left.
    /// </summary>
    private void EmitScalarVector(int width, Lane lane) =>
        VecMethod(width, lane is Lane.U32 or Lane.U64 ? "CreateScalar" : "CreateScalarUnsafe", VSig(width, s_t0), [s_t0], Elem(lane));

    /// <summary>The element that a scalar of so many bytes is moved to a vector as: of 32 bits, or of 64.</summary>
    private static Lane IntegerLaneOf(int size) => size == 8 ? Lane.U64 : Lane.U32;

    private static ILOpCode LoadOf(int size) =>
        size switch { 1 => ILOpCode.Ldind_u1, 2 => ILOpCode.Ldind_u2, 4 => ILOpCode.Ldind_i4, _ => ILOpCode.Ldind_i8 };

    private void EmitAddressOffset(int offset)
    {
        if (offset != 0)
        {
            _il.LoadConstant(offset);
            _il.Emit(ILOpCode.Add);
        }
    }

    /// <summary>
    /// Stores two vectors of 64 bits that are put together only for that: a processor of Arm64 stores them from the two
    /// registers that they are in.
    /// </summary>
    private bool TryEmitStoreOfHalves(StoreInst store)
    {
        if (store is not { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Operands: [ShuffleVectorInst { Operands: [var first, var second], Mask: var mask } shuffle, _] } ||
            !IsInlined(shuffle) || first.Type is not VectorType half || IsMask(half) || VectorBytes(half) != 8 || mask.Length != 2 * half.Count ||
            !Array.TrueForAll([.. mask.Index()], static each => each.Item == each.Index))
        {
            return false;
        }

        EmitAccessAddress(store);
        var type = CilTypes.Of(half);
        foreach (var part in (ReadOnlySpan<Value>)[first, second])
        {
            EmitVector(part, type);
            EmitAs(128, CilTypes.LaneOf(type), false, Lane.U64, false);
        }

        var vector = VSig(128, Elem(Lane.U64));
        _il.EmitToken(ILOpCode.Call, _module.Ops("VectorStoreHalves", SigType.Void, SigType.NativeInt, vector, vector), 3, 0);
        return true;
    }

    private void EmitPoints(CallInst call, string name)
    {
        if (name == VectorIdioms.LoadPoints)
        {
            EmitLoadPoints(call);
        }
        else
        {
            EmitStorePoints(call, name == VectorIdioms.StorePoint);
        }
    }

    /// <summary>Loads points into the locals of a structure's elements, a vector of bytes for each element of a point.</summary>
    private void EmitLoadPoints(CallInst call)
    {
        // (a load is for what it gives alone)
        if (!IsUsed(call))
        {
            return;
        }

        int[] slots = SlotsOf(call);
        var vector = VSig(128, SigType.UInt8);
        EmitAddress(call.Operands[0]);
        foreach (int slot in slots.AsSpan(1))
        {
            _il.LoadLocalAddress(slot);
        }

        EmitPointsShape((VectorType)((StructType)call.Type).Elements[0], call.Operands[1]);
        SigType[] parameters = [SigType.NativeInt, .. Enumerable.Repeat(SigType.ByRef(vector), slots.Length - 1), SigType.Int32, SigType.Boolean];
        _il.EmitToken(ILOpCode.Call, _module.Ops("VectorLoadPoints", vector, parameters), parameters.Length, 1);
        _il.StoreLocal(slots[0]);
    }

    /// <summary>Stores points, or one from a place of the vectors, that have a vector for each of their elements.</summary>
    private void EmitStorePoints(CallInst call, bool isOne)
    {
        Value[] vectors = call.Operands[..^(isOne ? 3 : 2)];
        EmitAddress(call.Operands[vectors.Length]);
        var size = call.Operands[vectors.Length + 1];
        var lane = isOne ? CilTypes.IntegerOf(8 * (int)((ConstantInt)size).ZExtValue) : Lane.U8;
        foreach (var part in vectors)
        {
            var type = CilTypes.Of(part.Type);
            EmitVector(part, type);
            EmitAs(128, CilTypes.LaneOf(type), false, lane, false);
        }

        var vector = VSig(128, Elem(lane));
        SigType[] parameters = [SigType.NativeInt, .. Enumerable.Repeat(vector, vectors.Length), .. isOne ? (SigType[])[SigType.UInt8] : [SigType.Int32, SigType.Boolean]];
        if (isOne)
        {
            _il.LoadConstant((int)((ConstantInt)call.Operands[^1]).ZExtValue);
        }
        else
        {
            EmitPointsShape((VectorType)vectors[0].Type, size);
        }

        _il.EmitToken(ILOpCode.Call, _module.Ops(isOne ? "VectorStorePoint" : "VectorStorePoints", SigType.Void, parameters), parameters.Length, 0);
    }

    /// <summary>Pushes how many bytes an element of points has, and whether their vectors have 64 bits.</summary>
    private void EmitPointsShape(VectorType vector, Value size)
    {
        _il.LoadConstant((int)((ConstantInt)size).ZExtValue);
        _il.LoadConstant(VectorBytes(vector) == 8 ? 1 : 0);
    }

    /// <summary>Stores the vector on the stack through the host address under it: the bytes of its elements.</summary>
    private void EmitVectorStore(VectorType vector, bool isVolatile)
    {
        var type = CilTypes.Of(vector);
        int size = VectorBytes(vector);
        int width = CilTypes.WidthOf(type);
        var lane = CilTypes.LaneOf(type);
        if (size * 8 == width)
        {
            EmitAccessPrefixes(1, size, isVolatile);
            _il.EmitToken(ILOpCode.Stobj, _module.VectorToken(type), 2, 0);
            return;
        }

        if (size is 1 or 2 or 4 or 8)
        {
            if (!isVolatile)
            {
                EmitElementStore(size, lane, 0);
                return;
            }

            var scalar = IntegerLaneOf(size);
            EmitAs(width, lane, false, scalar, false);
            EmitFirst(width, scalar);
            EmitAccessPrefixes(1, size, isVolatile);
            _il.Emit(StoreOf(size));
            return;
        }

        int value = RentScratch(type), address = RentScratch(CilType.Ptr);
        _il.StoreLocal(value);
        _il.StoreLocal(address);
        Store(0, size, width);
        ReturnScratch(type, value);
        ReturnScratch(CilType.Ptr, address);

        // Stores the first of the bytes from a place on, in the same moves as they are loaded in (EmitVectorLoad)
        void Store(int at, int bytes, int wide)
        {
            if (bytes * 8 == wide)
            {
                Address(at);
                Part(at, wide);
                EmitAccessPrefixes(1, bytes, isVolatile);
                _il.EmitToken(ILOpCode.Stobj, _module.VectorToken(CilTypes.Vector(wide, lane)), 2, 0);
            }
            else if (wide > 128 && bytes <= wide / 16)
            {
                Store(at, bytes, wide / 2);
            }
            else if (wide > 128)
            {
                int half = wide / 2;
                Store(at, half / 8, half);
                Store(at + (half / 8), bytes - (half / 8), half);
            }
            else
            {
                for (int done = 0; done < bytes;)
                {
                    int piece = 1 << BitOperations.Log2((uint)(bytes - done));
                    var element = CilTypes.IntegerOf(piece * 8);
                    Address(at + done);
                    Part(at, wide);
                    if (!isVolatile)
                    {
                        EmitElementStore(piece, lane, done / piece);
                        done += piece;
                        continue;
                    }

                    EmitAs(wide, lane, false, element, false);
                    if (done == 0)
                    {
                        EmitFirst(wide, element);
                    }
                    else
                    {
                        _il.LoadConstant(done / piece);
                        VecMethod(wide, "GetElement", s_t0, [VSig(wide, s_t0), SigType.Int32], Elem(element));
                    }

                    EmitAccessPrefixes(1, piece, isVolatile);
                    _il.Emit(StoreOf(piece));
                    done += piece;
                }
            }
        }

        void Address(int at)
        {
            _il.LoadLocal(address);
            EmitAddressOffset(at);
        }

        // Pushes the part of a width that the value has from a byte on
        void Part(int at, int wide) => EmitPart(value, type, 8 * at, wide);
    }

    private static ILOpCode StoreOf(int size) =>
        size switch { 1 => ILOpCode.Stind_i1, 2 => ILOpCode.Stind_i2, 4 => ILOpCode.Stind_i4, _ => ILOpCode.Stind_i8 };

    /// <summary>The bytes of a vector in memory: those of its elements, one after the other.</summary>
    private static int VectorBytes(VectorType vector)
    {
        int bits = ElementBits(vector.Element);
        if (bits < 8 || bits % 8 != 0)
        {
            throw new CompileException($"a load or a store of {vector} is not supported");
        }

        return vector.Count * bits / 8;
    }

    // ---- Intrinsics ----

    private static bool IsVectorCall(CallInst call) =>
        call.Type is VectorType || Array.Exists(call.Operands, static operand => operand.Type is VectorType) || IsOnArm(call);

    /// <summary>
    /// Emits an operation of integers of one bit, if it is one. An element here has more bits, all of them the same: it
    /// is no number that could be counted, shifted or saturated, so what the operation makes of one bit is said in logic.
    /// </summary>
    private bool TryEmitIntrinsicOfTruths(CallInst call, string operation)
    {
        // (a bit that is set is -1 where it has a sign: the least of the two numbers, and -2 is not to be had)
        string? logic = operation switch
        {
            "ctpop" or "bitreverse" or "abs" or "fshl" or "fshr" => "",
            "ctlz" or "cttz" => "OnesComplement",
            "sadd.sat" or "uadd.sat" or "umax" or "smin" => "BitwiseOr",
            "ssub.sat" or "usub.sat" => "AndNot",
            "umin" or "smax" => "BitwiseAnd",
            _ => null,
        };
        if (logic is null || !IsMask(call.Type))
        {
            return false;
        }

        // Any count of a shift is one of whole turns, after which there is the first or the second as it was. (The
        // other operands are evaluated all the same)
        var type = TypeOf(call);
        int kept = operation == "fshr" ? 1 : 0;
        int operands = operation is "fshl" or "fshr" ? 3 : logic is "" or "OnesComplement" ? 1 : 2;
        for (int i = 0; i < operands; i++)
        {
            EmitVector(call.Operands[i], type);
            if (operands == 3 && i != kept)
            {
                _il.Emit(ILOpCode.Pop);
            }
        }

        if (logic.Length > 0)
        {
            VecCall(type, logic, operands);
        }

        return true;
    }

    private void EmitVectorIntrinsic(CallInst call)
    {
        string name = call.IntrinsicName!;
        var arguments = call.Operands;
        if (ArmInstructions.Is(BaseName(name)))
        {
            EmitOnArm(call);
            return;
        }

        if (VectorIdioms.IsIdiom(BaseName(name)))
        {
            EmitIdiom(call, BaseName(name));
            StoreResult(call);
            return;
        }

        if (TryEmitIntrinsicOfTruths(call, BaseName(name)))
        {
            StoreResult(call);
            return;
        }

        switch (BaseName(name))
        {
            case "smax" or "smin" or "umax" or "umin" or "sadd.sat" or "ssub.sat" or "uadd.sat" or "usub.sat":
            {
                string operation = BaseName(name);
                var type = TypeOf(call);
                bool signed = operation[0] == 's';
                EmitVector(arguments[0], type);
                EmitSigned(type, signed);
                EmitVector(arguments[1], type);
                EmitSigned(type, signed);
                VecCall(
                    type,
                    operation[1..] switch { "max" => "Max", "min" => "Min", "add.sat" => "AddSaturate", _ => "SubtractSaturate" },
                    2,
                    signed);
                if (signed)
                {
                    EmitSignedness(type, toSigned: false);
                }

                break;
            }

            case "abs":
            {
                var type = TypeOf(call);
                EmitVector(arguments[0], type);
                EmitSignedness(type, toSigned: true);
                VecCall(type, "Abs", 1, signed: true);
                EmitSignedness(type, toSigned: false);
                break;
            }

            case "fabs":
                EmitVector(arguments[0], TypeOf(call));
                VecCall(TypeOf(call), "Abs", 1);
                break;

            case "sqrt":
                EmitVector(arguments[0], TypeOf(call));
                VecCall(TypeOf(call), "Sqrt", 1);
                break;

            case "minnum" or "maxnum" or "minimum" or "maximum" or "copysign":
                EmitVector(arguments[0], TypeOf(call));
                EmitVector(arguments[1], TypeOf(call));
                VecCall(
                    TypeOf(call),
                    BaseName(name) switch
                    {
                        "minnum" => "MinNumber",
                        "maxnum" => "MaxNumber",
                        "minimum" => "Min",
                        "maximum" => "Max",
                        _ => "CopySign",
                    },
                    2);
                break;

            case "floor" or "ceil" or "trunc" or "rint" or "nearbyint" or "roundeven":
            {
                var type = TypeOf(call);
                int width = CilTypes.WidthOf(type);
                var vector = VSig(width, Elem(CilTypes.LaneOf(type)));
                EmitVector(arguments[0], type);
                VecMethod(
                    width, BaseName(name) switch { "floor" => "Floor", "ceil" => "Ceiling", "trunc" => "Truncate", _ => "Round" }, vector, [vector]);
                break;
            }

            case "round":
                EmitElementwise(arguments[0], TypeOf(call), ((VectorType)call.Type).Count, VectorOperation.Round);
                break;

            case "fmuladd":
                // The product and the sum, each rounded: what a processor without the fused instruction does
                EmitVector(arguments[0], TypeOf(call));
                EmitVector(arguments[1], TypeOf(call));
                VecCall(TypeOf(call), "Multiply", 2);
                EmitVector(arguments[2], TypeOf(call));
                VecCall(TypeOf(call), "Add", 2);
                break;

            case "fma":
            {
                var type = TypeOf(call);
                int width = CilTypes.WidthOf(type);
                var vector = VSig(width, Elem(CilTypes.LaneOf(type)));
                EmitVector(arguments[0], type);
                EmitVector(arguments[1], type);
                EmitVector(arguments[2], type);
                VecMethod(width, "FusedMultiplyAdd", vector, [vector, vector, vector]);
                break;
            }

            case "fshl" or "fshr":
            {
                // Two values put one after the other and shifted: by a constant, a shift of each and their sum
                var type = TypeOf(call);
                int width = CilTypes.WidthOf(type), bits = CilTypes.BitsOf(CilTypes.LaneOf(type));
                bool left = BaseName(name) == "fshl";
                if (SplatConstant(arguments[2]) is not { } amount)
                {
                    // Each element by a count of its own: the runtime's shifts, which give zero for a count of all
                    // the bits, as the half that a count of zero shifts out is to be
                    int[] halves = [Hold(arguments[0], type), Hold(arguments[1], type)];
                    int by = RentScratch(type);
                    EmitVector(arguments[2], type);
                    EmitVectorSplat(type, (ulong)(bits - 1));
                    VecCall(type, "BitwiseAnd", 2);
                    _il.StoreLocal(by);
                    foreach (bool isLeft in (bool[])[true, false])
                    {
                        _il.LoadLocal(halves[isLeft ? 0 : 1]);
                        if (isLeft == left)
                        {
                            _il.LoadLocal(by);
                        }
                        else
                        {
                            EmitVectorSplat(type, (ulong)bits);
                            _il.LoadLocal(by);
                            VecCall(type, "Subtract", 2);
                        }

                        EmitShiftOfEach(type, isLeft ? Opcode.Shl : Opcode.LShr);
                    }

                    VecCall(type, "BitwiseOr", 2);
                    ReturnScratch(type, by);
                    ReturnScratch(type, halves[0]);
                    ReturnScratch(type, halves[1]);
                    break;
                }

                int constant = (int)(amount % (ulong)bits);
                var vector = VSig(width, Elem(CilTypes.LaneOf(type)));
                EmitVector(arguments[0], type);
                if (constant == 0)
                {
                    // Nothing is shifted in from the other, which is evaluated all the same
                    if (!left)
                    {
                        _il.Emit(ILOpCode.Pop);
                    }

                    EmitVector(arguments[1], type);
                    if (left)
                    {
                        _il.Emit(ILOpCode.Pop);
                    }

                    break;
                }

                _il.LoadConstant(left ? constant : bits - constant);
                EmitShiftOfAll(type, Opcode.Shl);
                EmitVector(arguments[1], type);
                _il.LoadConstant(left ? bits - constant : constant);
                EmitShiftOfAll(type, Opcode.LShr);
                VecCall(type, "BitwiseOr", 2);
                break;
            }

            case "ctpop" or "ctlz" or "cttz":
            {
                var type = TypeOf(call);
                var vector = VSig(CilTypes.WidthOf(type), s_t0);
                EmitVector(arguments[0], type);
                string count = BaseName(name) switch { "ctpop" => "VectorPopCount", "ctlz" => "VectorLeadingZeroCount", _ => "VectorTrailingZeroCount" };
                _il.EmitToken(ILOpCode.Call, _module.VectorOps(count, vector, [vector], Elem(CilTypes.LaneOf(type))), 1, 1);
                break;
            }

            // The bytes of the vector in another order
            case "bswap":
            {
                var type = TypeOf(call);
                int width = CilTypes.WidthOf(type), size = CilTypes.BitsOf(CilTypes.LaneOf(type)) / 8;
                if (width == 128)
                {
                    EmitVector(arguments[0], type);
                    Swap(128);
                }
                else
                {
                    int value = Hold(arguments[0], type);
                    EmitByWidth(
                        type,
                        () =>
                        {
                            _il.LoadLocal(value);
                            Swap(width);
                        },
                        () => EmitInParts(value, type, () => Swap(128)));
                    ReturnScratch(type, value);
                }

                break;

                void Swap(int wide)
                {
                    EmitAs(wide, CilTypes.LaneOf(type), false, Lane.U8, false);
                    EmitPermute(CilTypes.Vector(wide, Lane.U8), [.. Enumerable.Range(0, wide / 8).Select(i => i ^ (size - 1))], 0, wide / 8);
                    EmitAs(wide, Lane.U8, false, CilTypes.LaneOf(type), false);
                }
            }

            case "bitreverse":
                EmitElementwise(arguments[0], TypeOf(call), ((VectorType)call.Type).Count, VectorOperation.BitReverse);
                break;

            // (elements that a narrower one is made of are converted one by one: FunctionLowering)
            case "fptosi.sat" or "fptoui.sat":
                EmitVectorFloatCast(call, BaseName(name) == "fptosi.sat" ? Opcode.FPToSI : Opcode.FPToUI);
                break;

            // Bytes by their places, and zero for a place that there is not: what the runtime's method gives as well
            case FunctionLowering.OneTable:
            {
                var type = TypeOf(call);
                var bytes = VSig(CilTypes.WidthOf(type), Elem(CilTypes.LaneOf(type)));
                EmitVector(arguments[0], type);
                EmitVector(arguments[1], type);
                VecMethod(CilTypes.WidthOf(type), "Shuffle", bytes, [bytes, bytes]);
                break;
            }

            case "vector.reduce.add" or "vector.reduce.mul" or "vector.reduce.and" or "vector.reduce.or" or "vector.reduce.xor"
                or "vector.reduce.smax" or "vector.reduce.smin" or "vector.reduce.umax" or "vector.reduce.umin":
                EmitVectorReduce(call, BaseName(name)["vector.reduce.".Length..]);
                break;

            case "vector.reduce.fadd" or "vector.reduce.fmul":
                EmitVectorReduceFloat(
                    call, arguments[1], arguments[0], BaseName(name) == "vector.reduce.fadd" ? VectorOperation.ReduceFAdd : VectorOperation.ReduceFMul);
                break;

            case "vector.reduce.fmax" or "vector.reduce.fmin":
                EmitVectorReduceFloat(
                    call, arguments[0], null, BaseName(name) == "vector.reduce.fmax" ? VectorOperation.ReduceFMax : VectorOperation.ReduceFMin);
                break;

            default:
                throw Unsupported(name);
        }

        StoreResult(call);
    }

    /// <summary>What <see cref="VectorIdioms"/> found, by the method of the runtime for it.</summary>
    private void EmitIdiom(CallInst call, string name)
    {
        var arguments = call.Operands;
        CilType type = TypeOf(call), from = CilTypes.Of(arguments[0].Type);
        int width = CilTypes.WidthOf(type), sourceWidth = CilTypes.WidthOf(from);
        Lane lane = CilTypes.LaneOf(type), source = CilTypes.LaneOf(from);
        if (FusedOperations.MethodOf(name) is { } oneStep)
        {
            if (oneStep.IsGeneric)
            {
                SigType element = Elem(lane, oneStep.IsSigned), parameter = VSig(width, s_t0);
                foreach (var argument in arguments)
                {
                    Push(argument, oneStep.IsSigned);
                }

                _il.EmitToken(ILOpCode.Call, _module.VectorOps(oneStep.Name, parameter, [.. arguments.Select(_ => parameter)], element), arguments.Length, 1);
                EmitAs(width, lane, oneStep.IsResultSigned, lane, false);
                return;
            }

            Fused(oneStep.Name, oneStep.IsSigned, oneStep.IsResultSigned);
            return;
        }

        switch (name)
        {
            // (by one number: only divisions have those of 32 bits)
            case VectorIdioms.SignedHigh or VectorIdioms.UnsignedHigh when lane == Lane.U32:
            {
                SigType element = Elem(lane, name == VectorIdioms.SignedHigh), vector = VSig(width, element);
                Push(arguments[0], name == VectorIdioms.SignedHigh);
                _il.LoadConstant((int)SplatConstant(arguments[1])!.Value);
                Helper("VectorMultiplyHigh", vector, vector, element);
                EmitAs(width, lane, name == VectorIdioms.SignedHigh, lane, false);
                break;
            }

            case VectorIdioms.SignedHigh or VectorIdioms.UnsignedHigh or VectorIdioms.DoubledHigh or VectorIdioms.RoundedHigh
                or VectorIdioms.RoundedHighOfOthers:
            {
                bool isSigned = name != VectorIdioms.UnsignedHigh;
                Push(arguments[0], isSigned);
                Push(arguments[1], isSigned);
                Helper(
                    name switch
                    {
                        VectorIdioms.DoubledHigh => "VectorMultiplyDoubledHigh",
                        VectorIdioms.RoundedHigh => "VectorMultiplyRoundedHigh",
                        VectorIdioms.RoundedHighOfOthers => "VectorMultiplyRounded",
                        _ => "VectorMultiplyHigh",
                    },
                    VSig(width, Elem(lane, isSigned)),
                    VSig(width, Elem(lane, isSigned)),
                    VSig(width, Elem(lane, isSigned)));
                EmitAs(width, lane, isSigned, lane, false);
                break;
            }

            case VectorIdioms.SignedProduct or VectorIdioms.UnsignedProduct:
            {
                bool isSigned = name == VectorIdioms.SignedProduct;
                SigType half = VSig(sourceWidth, Elem(source, isSigned)), whole = VSig(width, Elem(lane, isSigned));
                string method = "VectorMultiplyWidened" + (width == 128 ? "" : width);
                var (left, right) = arguments[0] is Constant ? (arguments[1], arguments[0]) : (arguments[0], arguments[1]);
                Push(left, isSigned);
                Push(right, isSigned);
                if (isSigned && source == Lane.U16 && right is Constant constant)
                {
                    // (a constant as the helper would widen it, which the JIT does not compute by itself)
                    Span<byte> narrow = stackalloc byte[32], wide = stackalloc byte[64];
                    narrow.Clear();
                    wide.Clear();
                    _program.WriteBytes(constant, narrow, [], []);
                    for (int i = 0; i < narrow.Length; i++)
                    {
                        wide[(2 * i) - (i % 2)] = narrow[i];
                    }

                    EmitVectorBytes(type, wide[..(width / 8)]);
                    EmitAs(width, lane, false, lane, true);
                    Helper(method, whole, half, half, whole);
                }
                else
                {
                    Helper(method, whole, half, half);
                }

                EmitAs(width, lane, isSigned, lane, false);
                break;
            }

            case VectorIdioms.SignedUpperProduct or VectorIdioms.UnsignedUpperProduct or VectorIdioms.SignedLowerProduct:
            {
                bool isSigned = name != VectorIdioms.UnsignedUpperProduct;
                SigType whole = VSig(sourceWidth, Elem(source, isSigned));
                Push(arguments[0], isSigned);
                Push(arguments[1], isSigned);
                Helper(name == VectorIdioms.SignedLowerProduct ? "VectorMultiplyWidenedLower" : "VectorMultiplyWidenedUpper", VSig(width, Elem(lane, isSigned)), whole, whole);
                EmitAs(width, lane, isSigned, lane, false);
                break;
            }

            // (of constants those of both products in turns as well, which the JIT does not compute by itself)
            case VectorIdioms.SumOfProducts or VectorIdioms.UpperSumOfProducts:
            {
                // (five where a number is added to them, which is the first then)
                bool isUpper = name == VectorIdioms.UpperSumOfProducts, isAdded = arguments.Length == 5;
                source = CilTypes.LaneOf(CilTypes.Of(arguments[^1].Type));
                SigType part = VSig(128, Elem(source, true));
                var parameters = new List<SigType>();
                foreach (var argument in arguments)
                {
                    Push(argument, true);
                    parameters.Add(isAdded && parameters.Count == 0 ? VSig(128, Elem(lane, true)) : part);
                }

                if (arguments[^3] is Constant one && arguments[^1] is Constant other)
                {
                    Span<byte> first = stackalloc byte[16], second = stackalloc byte[16], both = stackalloc byte[16];
                    first.Clear();
                    second.Clear();
                    _program.WriteBytes(one, first, [], []);
                    _program.WriteBytes(other, second, [], []);
                    for (int i = 0; i < 4; i++)
                    {
                        int at = (isUpper ? 8 : 0) + (2 * i);
                        first.Slice(at, 2).CopyTo(both[(4 * i)..]);
                        second.Slice(at, 2).CopyTo(both[((4 * i) + 2)..]);
                    }

                    EmitVectorBytes(CilTypes.Vector(128, source), both);
                    EmitAs(128, source, false, source, true);
                    parameters.Add(part);
                }

                Helper("VectorSumOfProducts" + (isUpper ? "Upper" : "") + (isAdded ? "AndAdd" : ""), VSig(128, Elem(lane, true)), [.. parameters]);
                EmitAs(width, lane, true, lane, false);
                break;
            }

            case VectorIdioms.Average or VectorIdioms.RoundedAverage:
            {
                var vector = VSig(width, Elem(lane));
                Push(arguments[0], false);
                Push(arguments[1], false);
                Helper(name == VectorIdioms.Average ? "VectorAverage" : "VectorAverageRounded", vector, vector, vector);
                break;
            }

            case VectorIdioms.SignedUpper or VectorIdioms.UnsignedUpper:
            {
                bool isSigned = name == VectorIdioms.SignedUpper;
                Push(arguments[0], isSigned);
                Helper("VectorWidenUpper", VSig(width, Elem(lane, isSigned)), VSig(sourceWidth, Elem(source, isSigned)));
                EmitAs(width, lane, isSigned, lane, false);
                break;
            }

            case VectorIdioms.PairsLow or VectorIdioms.PairsHigh or VectorIdioms.HalvesLow or VectorIdioms.HalvesHigh:
            {
                var vector = VSig(width, Elem(lane));
                Push(arguments[0], false);
                Push(arguments[1], false);
                Helper(
                    name switch
                    {
                        VectorIdioms.PairsLow => "VectorPairsLow",
                        VectorIdioms.PairsHigh => "VectorPairsHigh",
                        VectorIdioms.HalvesLow => "VectorHalvesLow",
                        _ => "VectorHalvesHigh",
                    },
                    vector,
                    vector,
                    vector);
                break;
            }

            // (all by places of bytes, whatever the elements are)
            case VectorIdioms.Arranged or VectorIdioms.OneOfThree or VectorIdioms.JoinOfThree:
            {
                var bytes = VSig(128, SigType.UInt8);
                foreach (var argument in arguments)
                {
                    Push(argument, false);
                    EmitAs(128, CilTypes.LaneOf(CilTypes.Of(argument.Type)), false, Lane.U8, false);
                }

                Helper(
                    name switch { VectorIdioms.Arranged => "VectorArrange", VectorIdioms.OneOfThree => "VectorOneOfThree", _ => "VectorJoinOfThree" },
                    bytes,
                    [.. Enumerable.Repeat(bytes, arguments.Length)]);
                EmitAs(128, Lane.U8, false, lane, false);
                break;
            }

            default:
            {
                bool isSigned = name != VectorIdioms.UnsignedNarrow, givesSigned = name == VectorIdioms.SignedNarrow;
                string method = name == VectorIdioms.UnsignedOfSigned ? "VectorNarrowToUnsigned" : "VectorNarrowSaturated";
                SigType part = VSig(128, Elem(source, isSigned)), narrow = VSig(128, Elem(lane, givesSigned));
                if (arguments.Length == 2)
                {
                    Push(arguments[0], isSigned);
                    Push(arguments[1], isSigned);
                    Helper(method, narrow, part, part);
                }
                else
                {
                    // Each 128 bits with the next, or by themselves where there are no more
                    Push(arguments[0], isSigned);
                    int value = RentScratch(from);
                    if (isSigned)
                    {
                        EmitAs(sourceWidth, source, true, source, false);
                    }

                    _il.StoreLocal(value);
                    Parts(value, sourceWidth, 0, sourceWidth);
                    ReturnScratch(from, value);
                }

                EmitAs(width, lane, givesSigned, lane, false);
                break;

                void Parts(int value, int wide, int at, int taken)
                {
                    if (taken == 512)
                    {
                        Parts(value, wide, at, 256);
                        Parts(value, wide, at + 256, 256);
                        VecMethod(256, "Create", VSig(256, s_t0), [VSig(128, s_t0), VSig(128, s_t0)], Elem(lane, givesSigned));
                        return;
                    }

                    Part(value, wide, at);
                    if (taken == 128)
                    {
                        Helper(method, narrow, part);
                        return;
                    }

                    Part(value, wide, at + 128);
                    Helper(method, narrow, part, part);
                }

                void Part(int value, int wide, int at)
                {
                    EmitPart(value, CilTypes.Vector(wide, source), at, 128);
                    EmitAs(128, source, false, source, isSigned);
                }
            }
        }

        // Vectors as they are, with a sign or without one, and a constant to shift by
        void Fused(string method, bool isSigned, bool isResultSigned)
        {
            var parameters = new List<SigType>();
            foreach (var argument in arguments)
            {
                if (argument is ConstantInt count)
                {
                    _il.LoadConstant((int)count.ZExtValue);
                    parameters.Add(SigType.UInt8);
                    continue;
                }

                Push(argument, isSigned);
                parameters.Add(VectorOf(argument.Type));
            }

            // A constant factor as the method would widen it, which the JIT does not compute by itself (of 16 bits without its
            // sign, for the instruction of x64 that VectorMultiplyWidened has), where the method takes one
            if (method.StartsWith("VectorMultiplyWidened", StringComparison.Ordinal) && arguments[^1] is Constant factor && VectorIdioms.NumbersOf(factor) is { } numbers && CilTypes.LaneOf(CilTypes.Of(factor.Type)) is var narrow &&
                CilTypes.BitsOf(narrow) == CilTypes.BitsOf(lane) / 2 && (narrow == Lane.U8 || (isSigned ? !method.Contains("Upper", StringComparison.Ordinal) : width == 256)))
            {
                int size = CilTypes.BitsOf(lane) / 8;
                var wide = new byte[width / 8];
                for (int i = 0; i < Math.Min(width / CilTypes.BitsOf(lane), numbers.Length); i++)
                {
                    int number = narrow == Lane.U8 && isSigned ? (sbyte)numbers[i] : (ushort)numbers[i];
                    BitConverter.GetBytes(number).AsSpan(0, size).CopyTo(wide.AsSpan(i * size));
                }

                EmitVectorBytes(type, wide);
                EmitAs(width, lane, false, lane, isSigned);
                parameters.Add(VSig(width, Elem(lane, isSigned)));
            }

            Helper(method, VSig(width, Elem(lane, isResultSigned)), [.. parameters]);
            EmitAs(width, lane, isResultSigned, lane, false);

            SigType VectorOf(IRType type)
            {
                var vector = CilTypes.Of(type);
                return VSig(CilTypes.WidthOf(vector), Elem(CilTypes.LaneOf(vector), isSigned));
            }
        }

        void Push(Value value, bool isSigned)
        {
            var type = CilTypes.Of(value.Type);
            EmitVector(value, type);
            EmitSigned(type, isSigned);
        }

        void Helper(string method, SigType returns, params SigType[] parameters) =>
            _il.EmitToken(ILOpCode.Call, _module.Ops(method, returns, parameters), parameters.Length, 1);
    }

    private void EmitVectorReduce(CallInst call, string operation)
    {
        var source = call.Operands[0];
        var vector = (VectorType)source.Type;
        var result = CilTypes.Of(call.Type);
        if (IsMask(vector))
        {
            // Of truth values: whether any holds, or all, or an odd number of them (the sum's only bit)
            if (operation is "add" or "xor")
            {
                var truths = EmitMaskBits(source);
                Ops(truths == CilType.I8 ? "PopCount64" : "PopCount32", truths, truths);
                EmitConvert(truths, CilType.I4, signed: false);
                _il.LoadConstant(1);
                _il.Emit(ILOpCode.And);
                return;
            }

            // (as signed numbers a truth that holds is the lesser)
            bool any = operation is "or" or "umax" or "smin";
            var bits = EmitMaskBits(source);
            if (any)
            {
                EmitInteger(UInt128.Zero, bits);
                _il.Emit(ILOpCode.Cgt_un);
            }
            else
            {
                EmitInteger(vector.Count == 64 ? ulong.MaxValue : (1UL << vector.Count) - 1, bits);
                _il.Emit(ILOpCode.Ceq);
            }

            return;
        }

        var type = CilTypes.Of(vector);
        var lane = CilTypes.LaneOf(type);
        int width = CilTypes.WidthOf(type);
        if (operation == "add" && vector.Count == CilTypes.LaneCount(type))
        {
            EmitVector(source, type);
            VecMethod(width, "Sum", s_t0, [VSig(width, s_t0)], Elem(lane));
            return;
        }

        if (int.IsPow2(vector.Count))
        {
            EmitFold(source, vector.Count, type, operation);
            return;
        }

        int held = Hold(source, type, exposed: true);
        EmitLocalAddress(held);
        _il.LoadConstant((int)(operation switch
        {
            "add" => VectorOperation.ReduceAdd,
            "mul" => VectorOperation.ReduceMul,
            "and" => VectorOperation.ReduceAnd,
            "or" => VectorOperation.ReduceOr,
            "xor" => VectorOperation.ReduceXor,
            "smax" => VectorOperation.ReduceSMax,
            "smin" => VectorOperation.ReduceSMin,
            "umax" => VectorOperation.ReduceUMax,
            _ => VectorOperation.ReduceUMin,
        }));
        _il.LoadConstant((int)lane);
        _il.LoadConstant(vector.Count);
        _il.EmitToken(ILOpCode.Call, _module.Ops("VectorReduce", SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int32, SigType.Int32), 4, 1);
        if (result == CilType.I4)
        {
            _il.Emit(ILOpCode.Conv_i4);
        }

        ReturnExposed(type, held);
    }

    /// <summary>
    /// One number of all elements, which are a power of two, by an operation that may take them in any order: the upper
    /// half of them with the lower, and so on until there is one.
    /// </summary>
    private void EmitFold(Value source, int count, CilType type, string operation)
    {
        bool signed = operation is "smax" or "smin";
        string method = operation switch
        {
            "add" => "Add",
            "mul" => "Multiply",
            "and" => "BitwiseAnd",
            "or" => "BitwiseOr",
            "xor" => "Xor",
            "smax" or "umax" => "Max",
            _ => "Min",
        };
        EmitVector(source, type);
        for (int half = count / 2; half > 0; half /= 2)
        {
            int width = CilTypes.WidthOf(type);
            var lane = CilTypes.LaneOf(type);
            if (method is "Max" or "Min" && width == 128 && 2 * half == CilTypes.LaneCount(type) && CilTypes.BitsOf(lane) <= 32)
            {
                // (one instruction of Arm64)
                EmitSigned(type, signed);
                var all = VSig(128, Elem(lane, signed));
                _il.EmitToken(ILOpCode.Call, _module.Ops($"Vector{method}Across", all, all), 1, 1);
                if (signed)
                {
                    EmitSignedness(type, toSigned: false);
                }

                break;
            }

            int whole = RentScratch(type);
            _il.StoreLocal(whole);
            foreach (bool upper in (bool[])[false, true])
            {
                _il.LoadLocal(whole);
                if (width > 128)
                {
                    // (a vector of the runtime's that is wider than 128 bits is full)
                    VecMethod(width, upper ? "GetUpper" : "GetLower", VSig(width / 2, s_t0), [VSig(width, s_t0)], Elem(lane));
                }
                else if (upper)
                {
                    int lanes = CilTypes.LaneCount(type);
                    EmitPermute(type, [.. Enumerable.Range(0, lanes).Select(i => i < half ? half + i : i)], 0, lanes);
                }

                EmitSigned(CilTypes.Vector(Math.Max(width / 2, 128), lane), signed);
            }

            ReturnScratch(type, whole);
            type = CilTypes.Vector(Math.Max(width / 2, 128), lane);
            VecCall(type, method, 2, signed);
            if (signed)
            {
                EmitSignedness(type, toSigned: false);
            }
        }

        EmitFirst(CilTypes.WidthOf(type), CilTypes.LaneOf(type));
    }

    private void EmitVectorReduceFloat(CallInst call, Value source, Value? start, VectorOperation operation)
    {
        // One element after the other, from the first: the order the sum of numbers that are rounded is defined in
        var vector = (VectorType)source.Type;
        var type = CilTypes.Of(vector);
        bool isSingle = CilTypes.LaneOf(type) == Lane.F32;
        int held = Hold(source, type, exposed: true);
        EmitLocalAddress(held);
        if (start is null)
        {
            _il.LoadConstant(0d);
        }
        else
        {
            EmitValue(start);
            if (isSingle)
            {
                _il.Emit(ILOpCode.Conv_r8);
            }
        }

        _il.LoadConstant((int)operation);
        _il.LoadConstant((int)CilTypes.LaneOf(type));
        _il.LoadConstant(vector.Count);
        _il.EmitToken(
            ILOpCode.Call,
            _module.Ops("VectorReduceFloat", SigType.Double, SigType.NativeInt, SigType.Double, SigType.Int32, SigType.Int32, SigType.Int32),
            5,
            1);
        if (isSingle)
        {
            _il.Emit(ILOpCode.Conv_r4);
        }

        ReturnExposed(type, held);
    }
}
