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
    public const string Landed = "llvm.rilica.unwind.landed";
}
