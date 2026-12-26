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
    public static OpCode[] Of(MethodInfo method)
    {
        byte[] code = method.GetMethodBody()!.GetILAsByteArray()!;
        var instructions = new List<OpCode>();
        for (int at = 0; at < code.Length;)
        {
            // An instruction of two bytes begins with 0xFE, which is the high byte of its number
            ushort number = code[at] == 0xFE ? (ushort)(0xFE00 | code[at + 1]) : code[at];
            var op = s_opcodes[number];
            at += op.Size;
            at += OperandSize(op, code, at);
            instructions.Add(op);
        }

        return [.. instructions];
    }

    /// <summary>The instructions of a function of a compiled program.</summary>
    public static OpCode[] Of(CompiledProgram program, string function) => Of(program.Type("F0").GetMethod(function)!);

    /// <summary>The names of the methods that a function of a compiled program calls, in the order of its code.</summary>
    public static string[] CallsOf(CompiledProgram program, string function) => [.. MethodsOf(program, function).Select(static called => called.Name)];

    /// <summary>The methods that a function of a compiled program calls, in the order of its code.</summary>
    public static MethodBase[] MethodsOf(CompiledProgram program, string function)
    {
        var method = program.Type("F0").GetMethod(function)!;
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
