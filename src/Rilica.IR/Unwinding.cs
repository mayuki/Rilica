namespace Rilica.IR;

/// <summary>
/// The names by which the IR says where an exception of the program's language (C++'s <c>throw</c>, a panic of Rust's) may
/// come out of a call and be taken by a landing pad of the function: LLVM's <c>invoke</c>.
/// </summary>
/// <remarks>
/// An <c>invoke</c> is read as four instructions of one block, in this order:
/// <code>
/// call void @llvm.rilica.unwind.begin()
/// %result = call i32 @callee(i32 %x)
/// %landed = call i1 @llvm.rilica.unwind.landed()
/// br i1 %landed, label %pad, label %normal
/// </code>
/// There is no instruction with a call and two targets, since a block ends with a branch for every analysis of the ways
/// through a function, and a value that a call gives is computed by the call. As it is, the pad is a block like any other, and
/// what it uses is live to the end of the block of the call.
/// </remarks>
public static class Unwinding
{
    /// <summary>Begins the code that an exception may come out of: up to the branch on <see cref="Landed"/>.</summary>
    public const string Begin = "llvm.rilica.unwind.begin";

    /// <summary>
    /// Ends that code: whether an exception came out of it that the pad takes. It is no computation. It stands for what
    /// handles the exception, which goes on at one target of the branch or the other.
    /// </summary>
    /// <remarks>
    /// The linker gives it operands. The first is where the function keeps what a pad is entered with, a pointer to the
    /// exception and a number that says what the pad takes it for (the "selector"), and is all that a pad has which only
    /// cleans up. One that takes some exceptions has the function that decides (<see cref="Lander"/>) with its further
    /// arguments: the personality, the table of the function's pads, and the number of this pad in it.
    /// </remarks>
    public const string Landed = "llvm.rilica.unwind.landed";

    /// <summary>Throws an exception, which its one operand points to: a <c>resume</c>, and what a language throws by.</summary>
    public const string Throw = "llvm.rilica.unwind.throw";

    /// <summary>
    /// The function that asks a personality whether a pad takes an exception, and leaves in the function's frame what the pad
    /// is entered with then. The linker makes it.
    /// </summary>
    public const string Lander = "__rilica_unwind_land";

    /// <summary>
    /// Throws to the host what says that an exception came out of the program, which has ended it by then. Its one operand points
    /// to the text that names the type of what was thrown, which is empty where that is not known.
    /// </summary>
    public const string Left = "llvm.rilica.unwind.left";
}
