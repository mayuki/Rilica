using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <content>Exceptions of a program's language (<see cref="UnwindException"/>).</content>
public static partial class Ops
{
    /// <summary>Makes what a program throws.</summary>
    /// <param name="exception">The program's pointer to its exception.</param>
    /// <param name="owner">An object that every function of this run of the program knows it by.</param>
    public static Exception Unwind(long exception, object owner) => new UnwindException(exception, owner);

    /// <summary>Makes what the host gets of an exception that the program has let out and that has ended there.</summary>
    /// <param name="name">The name that C++ has for the type of what was thrown, as text that a zero ends: empty where it is not known.</param>
    public static unsafe Exception UnwindLeft(nint name) => new UnwindException(Marshal.PtrToStringUTF8(name)!);

    /// <summary>
    /// The program's exception of one that a function has caught, unless it is another program's: that goes on, as if the function
    /// had not caught it.
    /// </summary>
    public static long Caught(UnwindException exception, object owner) => exception.Owner == owner ? exception.Object : throw exception;

    /// <summary>Has an exception go on that a landing pad does not take.</summary>
    public static void ThrowUnlessTaken(int isTaken, UnwindException exception)
    {
        if (isTaken == 0)
        {
            throw exception;
        }
    }
}
