using System.Buffers.Binary;
using System.Reflection.Metadata;

namespace Rilica.Compiler.Merging;

/// <summary>Finds the tokens in the code of a method: the instructions that name a type, a member, a signature or a text.</summary>
internal static class CodeTokens
{
    /// <summary>The offsets of the tokens, four bytes each, and whether the code asks for memory on the stack (<c>localloc</c>).</summary>
    public static (List<int> Offsets, bool HasLocalloc) In(ReadOnlySpan<byte> code)
    {
        var offsets = new List<int>();
        bool hasLocalloc = false;
        for (int at = 0; at < code.Length;)
        {
            // An instruction of two bytes begins with 0xFE, which is the high byte of its number
            var op = (ILOpCode)(code[at] == 0xFE ? 0xFE00 | code[at + 1] : code[at]);
            at += op >= (ILOpCode)0xFE00 ? 2 : 1;
            hasLocalloc |= op == ILOpCode.Localloc;
            if (HasToken(op))
            {
                offsets.Add(at);
                at += 4;
            }
            else
            {
                at += op == ILOpCode.Switch ? 4 + (4 * BinaryPrimitives.ReadInt32LittleEndian(code[at..])) : OperandSize(op);
            }
        }

        return (offsets, hasLocalloc);
    }

    /// <summary>Whether the operand of an instruction is a token.</summary>
    public static bool HasToken(ILOpCode op) => op is
        ILOpCode.Jmp or ILOpCode.Call or ILOpCode.Calli or ILOpCode.Callvirt or ILOpCode.Newobj or ILOpCode.Ldftn or ILOpCode.Ldvirtftn or
        ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Stfld or ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld or
        ILOpCode.Cpobj or ILOpCode.Ldobj or ILOpCode.Stobj or ILOpCode.Initobj or ILOpCode.Sizeof or ILOpCode.Constrained or
        ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any or
        ILOpCode.Newarr or ILOpCode.Ldelema or ILOpCode.Ldelem or ILOpCode.Stelem or
        ILOpCode.Refanyval or ILOpCode.Mkrefany or ILOpCode.Ldtoken or ILOpCode.Ldstr;

    /// <summary>The bytes of the operand of an instruction whose operand is no token, but for <c>switch</c>, whose has no one size.</summary>
    public static int OperandSize(ILOpCode op) => op switch
    {
        >= ILOpCode.Ldarg_s and <= ILOpCode.Stloc_s or ILOpCode.Ldc_i4_s or ILOpCode.Unaligned or (ILOpCode)0xFE19 => 1,
        >= ILOpCode.Br_s and <= ILOpCode.Blt_un_s or ILOpCode.Leave_s => 1,
        >= ILOpCode.Ldarg and <= ILOpCode.Stloc => 2,
        >= ILOpCode.Br and <= ILOpCode.Blt_un or ILOpCode.Leave or ILOpCode.Ldc_i4 or ILOpCode.Ldc_r4 => 4,
        ILOpCode.Ldc_i8 or ILOpCode.Ldc_r8 => 8,
        _ => 0,
    };
}
