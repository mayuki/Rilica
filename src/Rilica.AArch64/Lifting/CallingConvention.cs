using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>A scalar of an argument or of a result, and where it is.</summary>
/// <param name="Path">Where it is in the value that the IR has, from the outermost element in; empty for one that is a scalar itself.</param>
/// <param name="Register">
/// The number in <see cref="Registers"/> of a general register or a vector register; -1 for one on the stack. An integer of
/// 128 bits is in a general one and the next.
/// </param>
/// <param name="StackOffset">The bytes from the stack pointer that a function is called with, for one on the stack.</param>
internal readonly record struct PassedScalar(int[] Path, IRType Type, int Register, long StackOffset = 0)
{
    public bool IsOnStack => Register < 0;

    public bool IsInVector => Register >= Registers.FirstVector;
}

/// <summary>
/// Where functions of C take their arguments and leave their results (AAPCS64, the "Procedure Call Standard for the Arm
/// 64-bit Architecture"). clang has done the part of it that depends on the types of C (small structures are numbers or
/// arrays of them, large ones pointers), and what is left goes by the types of the IR.
/// </summary>
internal static class CallingConvention
{
    /// <summary>The numbers of the registers that arguments are in, of either kind.</summary>
    private const int ArgumentRegisters = 8;

    /// <summary>The register with the address of a structure that is the function's result.</summary>
    public const int StructResultRegister = 8;

    /// <summary>The bytes of the stack that an argument takes a multiple of.</summary>
    public const int StackSlot = 8;

    /// <summary>What the stack pointer is a multiple of where functions call each other.</summary>
    public const int StackAlign = 16;

    /// <summary>
    /// The registers whose values a function of C need not keep for its caller: a program finds in them whatever was left
    /// there. (Of the vector registers that it keeps, a function has to keep the lower halves only. What the upper ones have
    /// then is what they had, which is as good as anything else.)
    /// </summary>
    public static IEnumerable<int> LostRegisters { get; } =
    [
        .. Enumerable.Range(0, 19),
        .. Enumerable.Range(Registers.Negative, 4),
        .. Enumerable.Range(Registers.FirstVector, 8),
        .. Enumerable.Range(Registers.FirstVector + 16, 16),
    ];

    /// <summary>
    /// Whether a general register is one that a function of C keeps for its caller. Functions in machine code that only others
    /// in machine code call need not.
    /// </summary>
    public static bool IsKept(int register) => register is >= 19 and < Registers.LinkRegister;

    /// <summary>Where the arguments of a function are that are in its type.</summary>
    /// <param name="General">How many of the general registers for arguments are taken; what follows is in the next, or on the stack.</param>
    /// <param name="Vectors">How many of the vector registers for arguments are.</param>
    /// <param name="StackSize">The bytes of the stack that arguments are in.</param>
    /// <param name="Problem">What is not supported, or null.</param>
    public sealed record PlacesOfArguments(List<PassedScalar>[] Scalars, int General, int Vectors, long StackSize, string? Problem);

    /// <summary>Finds the place of each argument.</summary>
    /// <param name="attributes">What is said of the parameters, or nothing of the last ones.</param>
    public static PlacesOfArguments Arguments(FunctionType type, ReadOnlySpan<ParameterAttributes> attributes)
    {
        string? problem = null;
        long stackSize = 0;
        var result = new List<PassedScalar>[type.Params.Length];
        int general = 0, vectors = 0;
        for (int i = 0; i < result.Length; i++)
        {
            var parameter = type.Params[i];
            result[i] = [];
            var attribute = i < attributes.Length ? attributes[i] : default;
            if (attribute.IsStructReturn)
            {
                result[i].Add(new PassedScalar([], parameter, StructResultRegister));
                continue;
            }

            if (attribute.ByValType is not null || LeavesOf(parameter) is not { } leaves || leaves.Exists(leaf => IsVector(leaf.Type) != IsVector(leaves[0].Type)))
            {
                problem ??= $"an argument of type {attribute.ByValType ?? parameter} for machine code";
                continue;
            }

            // All of one argument is in registers, or none of it is, and then nothing of its kind that follows is either
            bool isInVector = IsVector(leaves[0].Type), isPair = leaves[0].Type is IntType { Bits: 128 };
            ref int next = ref isInVector ? ref vectors : ref general;
            if (isPair)
            {
                next += next % 2;
            }

            int each = isPair ? 2 : 1;
            if (next + (leaves.Count * each) > ArgumentRegisters)
            {
                next = ArgumentRegisters;
                AddOnStack(result[i], leaves, ref stackSize);
                continue;
            }

            foreach (var (path, leaf) in leaves)
            {
                result[i].Add(new PassedScalar(path, leaf, next + (isInVector ? Registers.FirstVector : 0)));
                next += each;
            }
        }

        return new PlacesOfArguments(result, general, vectors, stackSize, problem);
    }

    /// <summary>Puts an argument on the stack: as it is in memory, from a multiple of 8 bytes on, or of 16 if it is aligned to that.</summary>
    private static void AddOnStack(List<PassedScalar> scalars, List<(int[] Path, IRType Type)> leaves, ref long stackSize)
    {
        stackSize = AlignUp(stackSize, Math.Clamp(leaves[0].Type.Align, StackSlot, StackAlign));
        foreach (var (path, leaf) in leaves)
        {
            scalars.Add(new PassedScalar(path, leaf, Register: -1, stackSize));
            stackSize += leaf.Size;
        }
    }

    public static long AlignUp(long value, int align) => (value + align - 1) & -align;

    /// <summary>
    /// Finds the registers of the result; null for a type that is returned in none. A structure of numbers of both kinds is no
    /// result of C's. Assembly in C has such, if it has one operand of each kind, and LLVM counts the registers of each by
    /// themselves.
    /// </summary>
    public static List<PassedScalar>? Result(IRType type)
    {
        var result = new List<PassedScalar>();
        if (type.IsVoid)
        {
            return result;
        }

        if (LeavesOf(type, most: 2 * ArgumentRegisters) is not { } leaves)
        {
            return null;
        }

        int general = 0, vectors = 0;
        foreach (var (path, leaf) in leaves)
        {
            if (IsVector(leaf))
            {
                result.Add(new PassedScalar(path, leaf, Registers.FirstVector + vectors++));
            }
            else
            {
                result.Add(new PassedScalar(path, leaf, general));
                general += leaf is IntType { Bits: 128 } ? 2 : 1;
            }
        }

        return Math.Max(general, vectors) <= ArgumentRegisters ? result : null;
    }

    /// <summary>
    /// Finds where a result is that has more scalars than there are registers: in memory of the caller's, whose address is in
    /// <see cref="StructResultRegister"/>, as the type is laid out there. Null for a type that is no such result. (That of
    /// assembly in C with more than eight operands of a kind; for a structure of C clang says so in the function's type.)
    /// </summary>
    public static List<(int[] Path, IRType Type, long Offset)>? ResultInMemory(IRType type)
    {
        return type is StructType && LeavesOf(type, most: Registers.Count) is { } leaves
            ? [.. leaves.Select(leaf => (leaf.Path, leaf.Type, OffsetOf(leaf.Path)))]
            : null;

        long OffsetOf(int[] path)
        {
            long offset = 0;
            var within = type;
            foreach (int index in path)
            {
                (offset, within) = within switch
                {
                    StructType structure => (offset + structure.Offsets[index], structure.Elements[index]),
                    ArrayType array => (offset + (index * array.Element.Size), array.Element),
                    _ => throw new InvalidOperationException($"{within} has no parts"),
                };
            }

            return offset;
        }
    }

    private static bool IsVector(IRType type) => type is FloatType or VectorType;

    /// <summary>The scalars of a type; null for one that is passed in no registers.</summary>
    /// <param name="most">What a structure or an array may have at most.</param>
    private static List<(int[] Path, IRType Type)>? LeavesOf(IRType type, int most = ArgumentRegisters)
    {
        var leaves = new List<(int[] Path, IRType Type)>();
        return Add(type, []) && leaves.Count > 0 ? leaves : null;

        bool Add(IRType of, int[] path)
        {
            switch (of)
            {
                case IntType { Bits: <= 64 or 128 } or PointerType or FloatType or VectorType { Size: 8 or 16 }:
                    leaves.Add((path, of));
                    return true;
                case ArrayType array when array.Count <= most:
                    return Enumerable.Range(0, (int)array.Count).All(i => Add(array.Element, [.. path, i]));
                case StructType structure when structure.Elements.Length <= most:
                    return Enumerable.Range(0, structure.Elements.Length).All(i => Add(structure.Elements[i], [.. path, i]));
                default:
                    return false;
            }
        }
    }

    // ---- Values ----

    /// <summary>
    /// What registers have of a scalar that C passes. What is above a narrow number a function in assembly is not to rely
    /// on. Here it is zero, or the sign where the type says that the caller extended it, and zero in a vector register.
    /// </summary>
    public static IEnumerable<(int Register, Value Value)> ToRegisters(InstructionBuilder build, PassedScalar scalar, Value value, bool isSigned)
    {
        if (scalar.Type is IntType { Bits: 128 })
        {
            yield return (scalar.Register, build.Truncate(value, IRTypes.I64));
            yield return (scalar.Register + 1, build.Truncate(build.Shift(Opcode.LShr, value, 64), IRTypes.I64));
            yield break;
        }

        if (scalar.IsInVector)
        {
            yield return (scalar.Register, build.Reinterpret(value.Type.Size == 16 ? value : build.Widen(value), IRTypes.Whole));
            yield break;
        }

        yield return (scalar.Register, NumberOf(build, scalar.Type, value, isSigned));
    }

    /// <summary>A scalar of up to 64 bits that is no number of floating point as a register has it.</summary>
    public static Value NumberOf(InstructionBuilder build, IRType type, Value value, bool isSigned)
    {
        if (type is PointerType)
        {
            value = build.NumberOf(value);
        }
        else if (isSigned && type.IntegerBits < 32)
        {
            value = build.SignExtend(value, IRTypes.I32);
        }

        return build.ZeroExtend(value, IRTypes.I64);
    }

    /// <summary>The scalar that registers have.</summary>
    public static Value FromRegisters(InstructionBuilder build, PassedScalar scalar, Func<int, Value> read)
    {
        var number = read(scalar.Register);
        return scalar.Type switch
        {
            VectorType { Size: 8 } half => build.LowerHalf(number, half),
            { Size: 16 } whole when scalar.IsInVector => build.Reinterpret(number, whole),
            _ when scalar.IsInVector => build.Lowest(number, scalar.Type),
            IntType { Bits: 128 } => build.Or(
                build.ZeroExtend(number, IRTypes.I128),
                build.Shift(Opcode.Shl, build.ZeroExtend(read(scalar.Register + 1), IRTypes.I128), 64)),
            IntType narrow => build.Truncate(number, narrow),
            _ => build.PointerTo(number, 0),
        };
    }

    /// <summary>What a function has as arguments, by where machine code looks for them.</summary>
    /// <param name="Problem">What is not supported of the function's type, or null.</param>
    public sealed record TakenArguments(List<(int Register, Value Value)> InRegisters, List<(PassedScalar Scalar, Value Value)> OnStack, long StackSize, string? Problem);

    /// <summary>Takes the arguments of a function apart as its type says, for machine code that is to have them.</summary>
    public static TakenArguments Take(InstructionBuilder build, FunctionType type, Argument[] arguments)
    {
        var places = Arguments(type, [.. arguments.Select(static argument => argument.Attributes)]);
        var taken = new TakenArguments([], [], places.StackSize, places.Problem);
        foreach (var (argument, scalars) in arguments.Zip(places.Scalars))
        {
            foreach (var scalar in scalars)
            {
                var value = build.ExtractLeaf(argument, scalar.Path, scalar.Type);
                bool isSigned = argument.Attributes.SignExtend;
                if (scalar.IsOnStack)
                {
                    // (a narrow one has all of its place)
                    taken.OnStack.Add((scalar, scalar.Type is PointerType or IntType { Bits: <= 64 } ? NumberOf(build, scalar.Type, value, isSigned) : value));
                }
                else
                {
                    taken.InRegisters.AddRange(ToRegisters(build, scalar, value, isSigned));
                }
            }
        }

        return taken;
    }

    /// <summary>Puts a result together of what machine code has left in registers.</summary>
    /// <param name="places">Where it is (<see cref="Result"/>).</param>
    public static Value Give(InstructionBuilder build, IRType type, List<PassedScalar> places, Func<int, Value> read)
    {
        Value result = InstructionBuilder.Undefined(type);
        foreach (var scalar in places)
        {
            result = build.InsertLeaf(result, FromRegisters(build, scalar, read), scalar.Path);
        }

        return result;
    }

    /// <summary>
    /// The registers that a function takes arguments from. One with variable arguments may have them in any that is left: only
    /// it knows how many there are, and of which kind.
    /// </summary>
    public static IEnumerable<int> RegistersOf(FunctionType type, ParameterAttributes[] attributes)
    {
        var places = Arguments(type, attributes);
        var registers = places.Scalars.SelectMany(static scalars => scalars).Where(static scalar => !scalar.IsOnStack).SelectMany(RegistersOf);
        return type.IsVarArg
            ? [
                .. registers,
                .. Enumerable.Range(places.General, ArgumentRegisters - places.General),
                .. Enumerable.Range(Registers.FirstVector + places.Vectors, ArgumentRegisters - places.Vectors),
            ]
            : registers;
    }

    /// <summary>The registers that one scalar is in.</summary>
    public static IEnumerable<int> RegistersOf(PassedScalar scalar) =>
        Enumerable.Range(scalar.Register, scalar.Type is IntType { Bits: 128 } ? 2 : 1);

    /// <summary>Calls a function of C with what registers and the stack have, and gives back what it returns in registers.</summary>
    /// <param name="read">What a register has.</param>
    /// <param name="stack">The stack pointer.</param>
    /// <param name="variable">What the function gets for its variable arguments, if it has such (<see cref="ListOf"/>).</param>
    public static List<(int Register, Value Value)> Call(
        InstructionBuilder build, Value callee, FunctionType type, ParameterAttributes[] attributes, Func<int, Value> read, Func<Value> stack, Value? variable = null)
    {
        var places = Arguments(type, attributes).Scalars;
        var arguments = new Value[places.Length];
        for (int i = 0; i < arguments.Length; i++)
        {
            Value argument = InstructionBuilder.Undefined(type.Params[i]);
            foreach (var scalar in places[i])
            {
                var value = scalar.IsOnStack ? build.Load(scalar.Type, build.PointerTo(stack(), scalar.StackOffset)) : FromRegisters(build, scalar, read);
                argument = build.InsertLeaf(argument, value, scalar.Path);
            }

            arguments[i] = argument;
        }

        var returned = build.Call(callee, type, attributes, variable is null ? arguments : [.. arguments, variable], hasList: variable is not null);
        var results = new List<(int, Value)>();
        foreach (var scalar in Result(type.Return)!)
        {
            results.AddRange(ToRegisters(build, scalar, build.ExtractLeaf(returned, scalar.Path, scalar.Type), isSigned: false));
        }

        return results;
    }

    /// <summary>
    /// Makes the list of the variable arguments of a call (AAPCS64's <c>va_list</c>), as the function would of the registers
    /// that it has saved: with the addresses behind these and behind the arguments of its type on the stack, and how far
    /// before the end of each kind of registers the next argument is.
    /// </summary>
    /// <param name="entry">The first block of the function that calls, which gets the list among its variables.</param>
    /// <param name="block">The registers (<see cref="RegisterBlock"/>), in which those of a kind are as such a function saves them.</param>
    /// <param name="stack">The stack pointer.</param>
    /// <returns>What is passed for such arguments (<see cref="MachineCodeFunctions.List"/>).</returns>
    public static Value ListOf(InstructionBuilder build, BasicBlock entry, FunctionType type, ParameterAttributes[] attributes, Value block, Value stack)
    {
        var places = Arguments(type, attributes);
        var list = InstructionBuilder.Allocate(entry, IRTypes.Bytes(32), align: 8);
        Store(0, build.PointerTo(stack, AlignUp(places.StackSize, StackSlot)));
        Store(8, build.Step(block, RegisterBlock.OffsetOf(ArgumentRegisters)));
        Store(16, build.Step(block, RegisterBlock.OffsetOf(Registers.FirstVector + ArgumentRegisters)));
        Store(24, InstructionBuilder.Constant(IRTypes.I32, (places.General - ArgumentRegisters) * 8));
        Store(28, InstructionBuilder.Constant(IRTypes.I32, (places.Vectors - ArgumentRegisters) * 16));
        return build.Call(MachineCodeFunctions.List, IRTypes.Pointer, list);

        void Store(int offset, Value value) => build.StoreAligned(value, build.Step(list, offset), (int)value.Type.Size);
    }

    /// <summary>What there is of a function's type for which machine code cannot call it, or null.</summary>
    public static string? ProblemOf(FunctionType type, ParameterAttributes[] attributes) =>
        Arguments(type, attributes).Problem ?? (Result(type.Return) is null ? $"a result of type {type.Return} for machine code" : null);
}
