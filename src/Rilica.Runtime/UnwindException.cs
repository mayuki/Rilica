namespace Rilica.Runtime;

/// <summary>
/// An exception of a program's language, C++'s <c>throw</c> or a panic of Rust's. It is this on its way through the program's functions,
/// from where it is thrown to where it is caught, and for whoever calls a library that lets one out.
/// </summary>
/// <remarks>
/// A library's exception ends where it leaves the function that was called: what was thrown is destroyed, and the library can be called
/// again. What it was, the message says. A function that the host calls in another way than by an export of the library, through a
/// pointer that the library gave it, lets the exception out as it is (<see cref="Object"/>).
/// </remarks>
public sealed class UnwindException : Exception
{
    /// <summary>One that is on its way through a program.</summary>
    internal UnwindException(long exception, object owner)
        : base("An exception of the program (of C++, or a panic of Rust's) is on its way, which nothing has caught.") =>
        (Object, Owner) = (exception, owner);

    /// <summary>What is left of one that came out of a program.</summary>
    /// <param name="type">C++'s name of its type, or nothing.</param>
    internal UnwindException(string type)
        : base($"The program threw an exception{(type.Length > 0 ? $" of the type '{type}'" : "")}, and nothing of it caught that.")
    {
    }

    /// <summary>
    /// The program's pointer to the exception, to the <c>_Unwind_Exception</c> of the Itanium C++ ABI, or 0 where the exception has
    /// ended.
    /// </summary>
    public long Object { get; }

    /// <summary>What says which program's the exception is, and which run's of that. Null where it has ended.</summary>
    internal object? Owner { get; }
}
