using System.Runtime.CompilerServices;

namespace Rilica.Runtime;

/// <content>
/// <c>setjmp</c> and <c>longjmp</c>. A program's buffer has what says where to go, in its first 20 bytes: the call of the
/// function (8 bytes), how far the stack was taken (8), and which of the function's calls of <c>setjmp</c> it was (4).
/// It is in the buffer and nowhere else, since a program copies a buffer and jumps by the copy. Nothing says how the
/// buffer is aligned.
/// </content>
public static unsafe partial class Ops
{
    private const int JumpStackOffset = 8, JumpLabelOffset = 16;

    /// <summary>Notes a place in a buffer.</summary>
    /// <param name="frame">What tells this call of the function from every other that is running: the address in the host of a variable of its frame.</param>
    /// <param name="label">Which of the function's places it is, from 1.</param>
    /// <param name="stack">How far the program's stack is taken.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SaveJump(nint buffer, long frame, int label, long stack)
    {
        Unsafe.WriteUnaligned((void*)buffer, frame);
        Unsafe.WriteUnaligned((byte*)buffer + JumpStackOffset, stack);
        Unsafe.WriteUnaligned((byte*)buffer + JumpLabelOffset, label);
    }

    /// <summary>
    /// Makes the exception that goes to the place a buffer has. <c>setjmp</c> returns the value there, and 1 for a value
    /// of 0, which is what it returns when it notes the place.
    /// </summary>
    public static Exception LongJump(nint buffer, int value)
    {
        long frame = Unsafe.ReadUnaligned<long>((void*)buffer);
        int label = Unsafe.ReadUnaligned<int>((byte*)buffer + JumpLabelOffset);
        if (frame == 0 || label <= 0)
        {
            return new TrapException("longjmp with a buffer that no setjmp has filled");
        }

        return new LongJumpException(frame, label, value == 0 ? 1 : value, Unsafe.ReadUnaligned<long>((byte*)buffer + JumpStackOffset));
    }

    /// <summary>The filter of a function that has noted places: 1 for an exception that goes to one of this call of it, and else 0.</summary>
    public static int IsJumpTo(object exception, long frame) => exception is LongJumpException jump && jump.Frame == frame ? 1 : 0;

    public static int JumpLabel(object exception) => ((LongJumpException)exception).Label;

    public static int JumpValue(object exception) => ((LongJumpException)exception).Value;

    public static long JumpStack(object exception) => ((LongJumpException)exception).Stack;

    public static Exception SetJumpThroughPointer() =>
        new TrapException("setjmp was called through a pointer: a place is noted only by a call that names the function");
}
