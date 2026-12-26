namespace Rilica.Runtime;

/// <summary>
/// Thrown by generated code for a program's <c>longjmp</c>, and caught by the function that called <c>setjmp</c> with
/// the buffer, which goes on after that call. The functions between the two are left as an exception leaves them.
/// </summary>
/// <remarks>
/// Nobody else catches it for good: a host that a program has called and that calls the program again sees it pass, and
/// lets it. It is unhandled where the place it goes to is not there any more, which a program must not do: the function
/// that called <c>setjmp</c> has returned, or another thread runs it.
/// </remarks>
public sealed class LongJumpException : Exception
{
    internal LongJumpException(long frame, int label, int value, long stack)
        : base("longjmp to a place that is not there: the function that called setjmp has returned, or another thread runs it")
    {
        Frame = frame;
        Label = label;
        Value = value;
        Stack = stack;
    }

    /// <summary>Which call of which function it goes to: the address of a variable of that function's.</summary>
    internal long Frame { get; }

    /// <summary>Which of the function's calls of <c>setjmp</c> it goes to, counted from 1.</summary>
    internal int Label { get; }

    /// <summary>What <c>setjmp</c> returns this time.</summary>
    public int Value { get; }

    /// <summary>How far the program's stack was taken when the place was noted.</summary>
    internal long Stack { get; }
}
