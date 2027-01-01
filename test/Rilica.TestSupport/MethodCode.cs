using System.Reflection;
using System.Reflection.Emit;

namespace Rilica.TestSupport;

/// <summary>
/// The code of a compiled method as its instructions, one after the other, for a test that looks at what the compiler
/// wrote: which instructions there are, how many of them, and in which order.
/// </summary>
public static class MethodCode
{
    private static readonly Dictionary<ushort, OpCode> s_opcodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(static field => (OpCode)field.GetValue(null)!)
        .ToDictionary(static op => unchecked((ushort)op.Value));

    /// <summary>The instructions of a method, without their operands.</summary>
    public static OpCode[] Of(MethodInfo method) => [.. InstructionsOf(method).Select(static instruction => instruction.Op)];

    /// <summary>The instructions of a method, with the bytes of their operands.</summary>
    public static (OpCode Op, byte[] Operand)[] InstructionsOf(MethodInfo method)
    {
        byte[] code = method.GetMethodBody()!.GetILAsByteArray()!;
        var instructions = new List<(OpCode, byte[])>();
        for (int at = 0; at < code.Length;)
        {
            // An instruction of two bytes begins with 0xFE, which is the high byte of its number
            ushort number = code[at] == 0xFE ? (ushort)(0xFE00 | code[at + 1]) : code[at];
            var op = s_opcodes[number];
            at += op.Size;
            int next = at + OperandSize(op, code, at);
            instructions.Add((op, code[at..next]));
            at = next;
        }

        return [.. instructions];
    }

    /// <summary>The offsets in a method's code of the instructions that nothing leads to, neither from its start nor from that of code for exceptions.</summary>
    public static int[] LedToByNothing(MethodInfo method)
    {
        var body = method.GetMethodBody()!;
        var after = new Dictionary<int, int[]>();
        int at = 0;
        foreach (var (op, operand) in InstructionsOf(method))
        {
            int next = at + op.Size + operand.Length;
            int[] targets = op.OperandType switch
            {
                OperandType.ShortInlineBrTarget => [next + (sbyte)operand[0]],
                OperandType.InlineBrTarget => [next + BitConverter.ToInt32(operand)],
                OperandType.InlineSwitch => [.. Enumerable.Range(1, BitConverter.ToInt32(operand)).Select(i => next + BitConverter.ToInt32(operand, 4 * i))],
                _ => [],
            };
            after[at] = op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw ? targets : [next, .. targets];
            at = next;
        }

        var found = new HashSet<int>();
        var left = new Stack<int>([0, .. body.ExceptionHandlingClauses.Select(static clause => clause.HandlerOffset)]);
        foreach (var clause in body.ExceptionHandlingClauses.Where(static clause => clause.Flags == ExceptionHandlingClauseOptions.Filter))
        {
            left.Push(clause.FilterOffset);
        }

        while (left.TryPop(out int offset))
        {
            if (found.Add(offset))
            {
                Array.ForEach(after[offset], left.Push);
            }
        }

        return [.. after.Keys.Except(found).Order()];
    }

    /// <summary>The instructions of a function of a compiled program.</summary>
    public static OpCode[] Of(CompiledProgram program, string function) => Of(program.Type("F0").GetMethod(function)!);

    /// <summary>The names of the methods that a function of a compiled program calls, in the order of its code.</summary>
    public static string[] CallsOf(CompiledProgram program, string function) => [.. MethodsOf(program, function).Select(static called => called.Name)];

    /// <summary>The methods that a function of a compiled program calls, in the order of its code.</summary>
    public static MethodBase[] MethodsOf(CompiledProgram program, string function) => MethodsOf(program.Type("F0").GetMethod(function)!);

    /// <summary>The methods that a method calls, in the order of its code.</summary>
    public static MethodBase[] MethodsOf(MethodInfo method)
    {
        byte[] code = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<MethodBase>();
        for (int at = 0; at < code.Length;)
        {
            ushort number = code[at] == 0xFE ? (ushort)(0xFE00 | code[at + 1]) : code[at];
            var op = s_opcodes[number];
            at += op.Size;
            if (op.OperandType == OperandType.InlineMethod)
            {
                calls.Add(method.Module.ResolveMethod(BitConverter.ToInt32(code, at))!);
            }

            at += OperandSize(op, code, at);
        }

        return [.. calls];
    }

    /// <summary>
    /// For each call of a method of a name, in the order of the code, how many loops it stands in: how many places of the code there are
    /// to which a jump goes back over it.
    /// </summary>
    public static int[] LoopsAroundCalls(CompiledProgram program, string function, string name)
    {
        var method = program.Type("F0").GetMethod(function)!;
        byte[] code = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<int>();
        var back = new List<(int Target, int Jump)>();
        for (int at = 0; at < code.Length;)
        {
            int start = at;
            ushort number = code[at] == 0xFE ? (ushort)(0xFE00 | code[at + 1]) : code[at];
            var op = s_opcodes[number];
            at += op.Size;
            int next = at + OperandSize(op, code, at);
            switch (op.OperandType)
            {
                case OperandType.InlineMethod when method.Module.ResolveMethod(BitConverter.ToInt32(code, at))!.Name == name:
                    calls.Add(start);
                    break;
                case OperandType.ShortInlineBrTarget:
                    back.Add((next + (sbyte)code[at], start));
                    break;
                case OperandType.InlineBrTarget:
                    back.Add((next + BitConverter.ToInt32(code, at), start));
                    break;
            }

            at = next;
        }

        return [.. calls.Select(call => back.Where(jump => jump.Target <= call && call < jump.Jump).DistinctBy(static jump => jump.Target).Count())];
    }

    /// <summary>
    /// The numbers of the locals that a function writes (<c>stloc</c>), reads (<c>ldloc</c>) or takes the address of (<c>ldloca</c>), by each
    /// instruction that does.
    /// </summary>
    public static (int[] Written, int[] Read, int[] Addressed) LocalsOf(CompiledProgram program, string function)
    {
        byte[] code = program.Type("F0").GetMethod(function)!.GetMethodBody()!.GetILAsByteArray()!;
        List<int> written = [], read = [], addressed = [];
        for (int at = 0; at < code.Length;)
        {
            ushort number = code[at] == 0xFE ? (ushort)(0xFE00 | code[at + 1]) : code[at];
            var op = s_opcodes[number];
            at += op.Size;
            if (op.Value is var value && value >= OpCodes.Stloc_0.Value && value <= OpCodes.Stloc_3.Value)
            {
                written.Add(value - OpCodes.Stloc_0.Value);
            }
            else if (value >= OpCodes.Ldloc_0.Value && value <= OpCodes.Ldloc_3.Value)
            {
                read.Add(value - OpCodes.Ldloc_0.Value);
            }
            else if (op == OpCodes.Stloc_S || op == OpCodes.Ldloc_S || op == OpCodes.Ldloca_S)
            {
                (op == OpCodes.Stloc_S ? written : op == OpCodes.Ldloc_S ? read : addressed).Add(code[at]);
            }
            else if (op == OpCodes.Stloc || op == OpCodes.Ldloc || op == OpCodes.Ldloca)
            {
                (op == OpCodes.Stloc ? written : op == OpCodes.Ldloc ? read : addressed).Add(BitConverter.ToUInt16(code, at));
            }

            at += OperandSize(op, code, at);
        }

        return ([.. written], [.. read], [.. addressed]);
    }

    /// <summary>
    /// The offsets in a method's code of the jumps, and of the places that jumps lead to, at which an object or an address in one is
    /// on the evaluation stack. What is on the stack there becomes a local of the JIT's own, and the JIT clears those of objects that it
    /// does not track when the method begins, with all of the frame between the first of them and the last: in a method of more locals
    /// than it tracks, and in one that is too large for it to optimize.
    /// </summary>
    public static int[] ObjectsAtJumps(MethodInfo method)
    {
        var body = method.GetMethodBody()!;
        var module = method.Module;
        var stack = new List<bool>();
        var at = new Dictionary<int, bool[]>();
        var found = new SortedSet<int>();
        foreach (var clause in body.ExceptionHandlingClauses)
        {
            // (a handler begins with what was thrown)
            at[clause.HandlerOffset] = clause.Flags is ExceptionHandlingClauseOptions.Clause or ExceptionHandlingClauseOptions.Filter ? [false] : [];
            if (clause.Flags == ExceptionHandlingClauseOptions.Filter)
            {
                at[clause.FilterOffset] = [false];
            }
        }

        bool isReached = true;
        int offset = 0;
        foreach (var (op, operand) in InstructionsOf(method))
        {
            int next = offset + op.Size + operand.Length;
            if (at.TryGetValue(offset, out bool[]? led))
            {
                // What jumps lead to: the stack is the same on all ways
                if (isReached)
                {
                    Note(offset, stack);
                }

                stack = [.. isReached ? led.Zip(stack, static (a, b) => a || b) : led];
            }
            else if (!isReached)
            {
                stack.Clear();
            }

            isReached = true;
            int token = op.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineSig or OperandType.InlineType or OperandType.InlineTok
                ? BitConverter.ToInt32(operand) : 0;
            var called = op.OperandType == OperandType.InlineMethod ? module.ResolveMethod(token)! : null;
            byte[] signature = op == OpCodes.Calli ? module.ResolveSignature(token) : [];
            int pops = op.StackBehaviourPop switch
            {
                StackBehaviour.Pop0 => 0,
                StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
                StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or
                    StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
                StackBehaviour.Varpop when op == OpCodes.Ret => stack.Count,
                StackBehaviour.Varpop when op == OpCodes.Calli => signature[1] + 1,
                StackBehaviour.Varpop => called!.GetParameters().Length + (called.IsStatic || op == OpCodes.Newobj ? 0 : 1),
                _ => 3,
            };
            if (op == OpCodes.Leave || op == OpCodes.Leave_S || op == OpCodes.Endfinally || op == OpCodes.Throw || op == OpCodes.Rethrow)
            {
                pops = stack.Count;
            }

            bool top = stack.Count > 0 && stack[^1], below = stack.Count >= pops && pops > 0 && stack[^pops];
            stack.RemoveRange(stack.Count - pops, pops);

            const byte voidType = 0x01, stringType = 0x0E, classType = 0x12, arrayType = 0x14, objectType = 0x1C, vectorType = 0x1D;
            bool? pushed = op.StackBehaviourPush switch
            {
                StackBehaviour.Push0 => null,
                StackBehaviour.Pushref => true,
                StackBehaviour.Varpush when op == OpCodes.Calli => signature[2] == voidType ? null : signature[2] is stringType or classType or arrayType or objectType or vectorType,
                StackBehaviour.Varpush => called is MethodInfo { ReturnType: var returned } ? returned == typeof(void) ? null : IsObject(returned) : IsObject(called!.DeclaringType!),
                _ when op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3 => IsObject(ArgumentType(op.Value - OpCodes.Ldarg_0.Value)),
                _ when op == OpCodes.Ldarg_S => IsObject(ArgumentType(operand[0])),
                _ when op == OpCodes.Ldarg => IsObject(ArgumentType(BitConverter.ToUInt16(operand))),
                _ when op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3 => IsObject(body.LocalVariables[op.Value - OpCodes.Ldloc_0.Value].LocalType),
                _ when op == OpCodes.Ldloc_S => IsObject(body.LocalVariables[operand[0]].LocalType),
                _ when op == OpCodes.Ldloc => IsObject(body.LocalVariables[BitConverter.ToUInt16(operand)].LocalType),
                _ when op == OpCodes.Ldfld || op == OpCodes.Ldsfld => IsObject(module.ResolveField(token)!.FieldType),
                _ when op == OpCodes.Ldflda => below,
                _ when op == OpCodes.Ldsflda || op == OpCodes.Ldelema || op == OpCodes.Box => true,
                _ when op == OpCodes.Dup => top,
                _ => false,
            };
            if (op == OpCodes.Dup)
            {
                stack.Add(top);
            }

            if (pushed is { } isObject)
            {
                stack.Add(isObject);
            }

            int[] targets = op.OperandType switch
            {
                OperandType.ShortInlineBrTarget => [next + (sbyte)operand[0]],
                OperandType.InlineBrTarget => [next + BitConverter.ToInt32(operand)],
                OperandType.InlineSwitch => [.. Enumerable.Range(1, BitConverter.ToInt32(operand)).Select(i => next + BitConverter.ToInt32(operand, 4 * i))],
                _ => [],
            };
            if (targets.Length > 0)
            {
                Note(offset, stack);
                foreach (int target in targets)
                {
                    at[target] = at.TryGetValue(target, out bool[]? other) ? [.. other.Zip(stack, static (a, b) => a || b)] : [.. stack];
                }
            }

            if (op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
            {
                isReached = false;
            }

            offset = next;
        }

        return [.. found];

        void Note(int place, List<bool> held)
        {
            if (held.Contains(true))
            {
                found.Add(place);
            }
        }

        Type ArgumentType(int number) =>
            method.IsStatic ? method.GetParameters()[number].ParameterType : number == 0 ? method.DeclaringType! : method.GetParameters()[number - 1].ParameterType;

        static bool IsObject(Type type) => !type.IsValueType && !type.IsPointer && !type.IsFunctionPointer && !type.IsUnmanagedFunctionPointer || type.IsByRef;
    }

    /// <summary>The methods of a compiled program's functions at whose jumps an object is on the stack (<see cref="ObjectsAtJumps(MethodInfo)"/>).</summary>
    public static string[] ObjectsAtJumps(CompiledProgram program) =>
    [
        .. program.Assembly.GetTypes()
            .SelectMany(static type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(static method => method.GetMethodBody() is not null && ObjectsAtJumps(method).Length > 0)
            .Select(static method => $"{method.DeclaringType!.Name}.{method.Name}"),
    ];

    private static int OperandSize(OpCode op, byte[] code, int at) => op.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(code, at)),
        _ => 4,
    };

    /// <summary>How often a sequence of instructions is in the code.</summary>
    public static int CountOf(this OpCode[] code, params OpCode[] sequence)
    {
        int count = 0;
        for (int at = 0; at + sequence.Length <= code.Length; at++)
        {
            if (code.AsSpan(at, sequence.Length).SequenceEqual(sequence))
            {
                count++;
            }
        }

        return count;
    }
}
