using System.Reflection.Metadata;
using System.Runtime.InteropServices;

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
        bool ReadsFlags = false, bool IsComparison = false, bool IsInverted = false, bool IsMasked = false, bool SetsFlags = false, bool IsOfAnother = false, long? Constant = null);

    /// <summary>Notes that the argument or the call's result that was just pushed may be made of a comparison (<see cref="ComparedValues"/>).</summary>
    public void NoteCompared() => CollectionsMarshal.AsSpan(_instructions)[^1].IsCompared = true;

    /// <summary>
    /// Whether the value on top of the stack may be one that the JIT for Arm64 computes from the flags: two comparisons joined by
    /// <c>and</c> or <c>or</c> (<c>cmp; ccmp; cset</c>), a remainder of 2 (<c>cmp; cneg</c>), a sum compared with 0 (<c>adds; cset</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// To make one instruction of two stores side by side, .NET 10 moves what computes the second value before the first store: the instruction that
    /// reads the flags, but not the one that sets them, so that the value is of whatever left the flags before (dotnet/runtime#135521,
    /// <c>Lowering::TryMakeIndirsAdjacent</c>; .NET 11 does not).
    /// </para>
    /// <para>
    /// The JIT has the caller's computation in the place of an argument, and the callee's in that of a call, where it inlines the one into the other. So
    /// what is made of an argument or a result that may be a comparison (<see cref="NoteCompared"/>) is one of these as well, and where one is compared
    /// it is taken for a number that sets the flags, or for a constant.
    /// </para>
    /// </remarks>
    public bool MayReadFlags()
    {
        int from = Math.Max(0, _instructions.Count - FlagWindow);
        if (_instructions.FindIndex(from, static each => each.Op is ILOpCode.Rem or >= ILOpCode.Ceq and <= ILOpCode.Clt_un || each.IsCompared) < 0)
        {
            return false;
        }

        var stack = new Stack<Known>();
        Dictionary<int, (Known Value, int Block)>? locals = null;
        int block = 0;
        for (int i = from; i < _instructions.Count; i++)
        {
            var instruction = _instructions[i];
            block += instruction.Kind is Kind.Label or Kind.Branch or Kind.Switch ? 1 : 0;
            var (local, isStore, isAddress) = LocalOf(i);
            if (local is { } index && !isAddress)
            {
                if (isStore)
                {
                    (locals ??= [])[index] = (Pop(), block);
                }
                else
                {
                    // (The JIT puts what a local holds in the place of the local where that is its one use. A use in another block does not count: the JIT
                    // may leave that out, for the value of an argument.)
                    var (value, storedIn) = locals?.GetValueOrDefault(index) ?? default;
                    stack.Push(value);
                    if (value != default && storedIn == block)
                    {
                        locals![index] = default;
                    }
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

            // (a value that was computed on its own before: see FunctionCompiler.KeepFromStoreBefore)
            if (instruction.Op is ILOpCode.And && i > from + 1 && LocalOf(i - 1) is ({ } one, false, false) && LocalOf(i - 2) == (one, false, false))
            {
                Pop();
                Pop();
                stack.Push(default);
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
                ILOpCode.Call or >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 or ILOpCode.Ldarg_s or ILOpCode.Ldarg =>
                    new(readsFlags || instruction.IsCompared, IsInverted: true, IsOfAnother: true),

                // (whatever it is loaded from: the JIT does not move a load over the first store)
                >= ILOpCode.Ldind_i1 and <= ILOpCode.Ldind_r8 or ILOpCode.Ldobj => default,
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
                    IsMasked: first.IsOfAnother || first.Constant is not null || second.IsOfAnother || second.Constant is not null,
                    SetsFlags: first.IsInverted || second.IsInverted),
                ILOpCode.Or => new(readsFlags || first.IsComparison || second.IsComparison),
                ILOpCode.Xor => new(readsFlags, IsComparison: first.IsComparison || second.IsComparison, IsInverted: first.Constant == -1 || second.Constant == -1),
                ILOpCode.Add or ILOpCode.Sub => new(readsFlags, SetsFlags: true),
                ILOpCode.Rem => new(readsFlags || second.Constant is null or 2 or -2),
                ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un =>
                    new(readsFlags || SetsFlagsOf(first, second) || SetsFlagsOf(second, first), IsComparison: true),
                _ => new(readsFlags),
            };
        }

        // (that all bits of a mask are set is for the JIT that none is of the inverted number; whether any is set is one instruction, "tst")
        static bool SetsFlagsOf(Known value, Known number) =>
            (number.IsOfAnother || number.Constant is not null) && (value.SetsFlags || value.IsOfAnother || (value.IsMasked && number.Constant != 0));

        static long? ConstantOf(in Instruction instruction) => instruction.Op switch
        {
            >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8 => (int)instruction.Op - (int)ILOpCode.Ldc_i4_0,
            ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4 or ILOpCode.Ldc_i8 => instruction.Operand,
            _ => null,
        };
    }
}
