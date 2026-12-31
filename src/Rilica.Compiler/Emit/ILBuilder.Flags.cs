using System.Reflection.Metadata;

namespace Rilica.Compiler.Emit;

/// <content>Finds values that the JIT reads from the flags of the processor.</content>
internal sealed partial class ILBuilder
{
    /// <summary>
    /// How far back a value is followed. The JIT looks for a store to put beside another among 16 nodes before it, and a node is
    /// most often one instruction of CIL, of which some (conversions, additions to an address) are none.
    /// </summary>
    private const int FlagWindow = 64;

    /// <summary>What is known of a value on the stack or in a local.</summary>
    /// <param name="ReadsFlags">It may be computed by an instruction that reads the flags which another left.</param>
    /// <param name="IsComparison">It is the result of a comparison, 0 or 1.</param>
    /// <param name="IsInverted">All its bits are inverted.</param>
    /// <param name="IsMasked">It is some bits of a number, by a mask that is a constant.</param>
    /// <param name="SetsFlags">What computes it can leave the flags of a comparison with 0 as well.</param>
    /// <param name="Constant">Its number, if that is known.</param>
    private readonly record struct Known(
        bool ReadsFlags = false, bool IsComparison = false, bool IsInverted = false, bool IsMasked = false, bool SetsFlags = false, long? Constant = null);

    /// <summary>
    /// Whether the value on top of the stack may be one that the JIT for Arm64 computes from the flags: two comparisons joined by
    /// <c>and</c> or <c>or</c> (<c>cmp; ccmp; cset</c>), a remainder of 2 (<c>cmp; cneg</c>), a sum compared with 0 (<c>adds; cset</c>).
    /// </summary>
    /// <remarks>
    /// To make one instruction of two stores side by side, .NET 10 moves what computes the second value before the first store: the instruction that
    /// reads the flags, but not the one that sets them, so that the value is of whatever left the flags before (dotnet/runtime#135521,
    /// <c>Lowering::TryMakeIndirsAdjacent</c>; .NET 11 does not).
    /// </remarks>
    public bool MayReadFlags()
    {
        int from = Math.Max(0, _instructions.Count - FlagWindow);
        if (_instructions.FindIndex(from, static each => each.Op is ILOpCode.Rem or >= ILOpCode.Ceq and <= ILOpCode.Clt_un) < 0)
        {
            return false;
        }

        var stack = new Stack<Known>();
        Dictionary<int, Known>? locals = null;
        for (int i = from; i < _instructions.Count; i++)
        {
            var instruction = _instructions[i];
            var (local, isStore, isAddress) = LocalOf(i);
            if (local is { } index && !isAddress)
            {
                if (isStore)
                {
                    (locals ??= [])[index] = Pop();
                }
                else
                {
                    // (the JIT puts what a local holds in the place of the local, where that is its one use)
                    stack.Push(locals?.GetValueOrDefault(index) ?? default);
                }

                continue;
            }

            if (instruction.Op is ILOpCode.Dup)
            {
                var value = Pop();
                stack.Push(value);
                stack.Push(value);
                continue;
            }

            if (instruction.Pop == 2 && instruction.Push == 1 && instruction.Kind == Kind.None)
            {
                var second = Pop();
                stack.Push(Combine(instruction.Op, Pop(), second));
                continue;
            }

            var (operand, readsFlags) = (default(Known), false);
            for (int popped = 0; popped < instruction.Pop; popped++)
            {
                operand = Pop();
                readsFlags |= operand.ReadsFlags;
            }

            var known = instruction.Op switch
            {
                >= ILOpCode.Conv_i1 and <= ILOpCode.Conv_u8 or ILOpCode.Conv_u1 or ILOpCode.Conv_u2 or ILOpCode.Conv_i or ILOpCode.Conv_u => operand,
                ILOpCode.Neg => new(readsFlags, SetsFlags: true),
                ILOpCode.Not => new(readsFlags, IsInverted: true),
                _ => new(readsFlags, Constant: ConstantOf(instruction)),
            };
            if (instruction.Op is ILOpCode.Br or ILOpCode.Ret or ILOpCode.Throw)
            {
                stack.Clear();
            }

            for (int pushed = 0; pushed < instruction.Push; pushed++)
            {
                stack.Push(known);
            }
        }

        return Pop().ReadsFlags;

        // (what was pushed before the window is not known)
        Known Pop() => stack.TryPop(out var value) ? value : default;

        static Known Combine(ILOpCode op, Known first, Known second)
        {
            bool readsFlags = first.ReadsFlags || second.ReadsFlags;
            return op switch
            {
                ILOpCode.And => new(
                    readsFlags || first.IsComparison || second.IsComparison,
                    IsMasked: first.Constant is not null || second.Constant is not null,
                    SetsFlags: first.IsInverted || second.IsInverted),
                ILOpCode.Or => new(readsFlags || first.IsComparison || second.IsComparison),
                ILOpCode.Xor => new(readsFlags, IsComparison: first.IsComparison || second.IsComparison, IsInverted: first.Constant == -1 || second.Constant == -1),
                ILOpCode.Add or ILOpCode.Sub => new(readsFlags, SetsFlags: true),
                ILOpCode.Rem => new(readsFlags || second.Constant is null or 2 or -2),
                ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un =>
                    new(readsFlags || SetsFlagsOf(first, second.Constant) || SetsFlagsOf(second, first.Constant), IsComparison: true),
                _ => new(readsFlags),
            };
        }

        // (that all bits of a mask are set is for the JIT that none is of the inverted number; whether any is set is one instruction, "tst")
        static bool SetsFlagsOf(Known value, long? constant) => constant is { } number && (value.SetsFlags || (value.IsMasked && number != 0));

        static long? ConstantOf(in Instruction instruction) => instruction.Op switch
        {
            >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8 => (int)instruction.Op - (int)ILOpCode.Ldc_i4_0,
            ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4 or ILOpCode.Ldc_i8 => instruction.Operand,
            _ => null,
        };
    }
}
