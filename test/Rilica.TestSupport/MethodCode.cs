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
