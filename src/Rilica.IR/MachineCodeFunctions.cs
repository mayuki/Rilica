namespace Rilica.IR;

/// <summary>
/// The names of the functions that stand for what code which was translated from machine code asks of the compiler: a
/// stack that is one piece of memory, and calls of functions whose types it does not know.
/// </summary>
public static class MachineCodeFunctions
{
    public const string Prefix = "rilica.machine.";

    /// <summary>
    /// <c>i64 rilica.machine.stack.enter()</c>: where the machine's stack begins for a function that C calls, which asks
    /// for it once, in its first block. The function has the memory below it, and whatever it does with the position, the
    /// caller finds the one that it had.
    /// </summary>
    public const string EnterStack = Prefix + "stack.enter";

    /// <summary><c>i64 rilica.machine.stack()</c>: the position of the machine's stack.</summary>
    public const string Stack = Prefix + "stack";

    /// <summary><c>void rilica.machine.stack.set(i64)</c>: gives the machine's stack a position.</summary>
    public const string SetStack = Prefix + "stack.set";

    /// <summary>
    /// <c>void rilica.machine.call(ptr registers, i64 number)</c>: calls the function that a pointer is, one that takes
    /// the registers of a machine (<see cref="Function.TakesRegisters"/>). Any other is a trap.
    /// </summary>
    public const string Call = Prefix + "call";

    /// <summary>
    /// <c>i32 rilica.machine.shape(i64 number)</c>: what was noted of the function that a pointer is
    /// (<see cref="Function.CallShape"/>), or 0 for one of which nothing was, and for a pointer that is no function.
    /// </summary>
    public const string Shape = Prefix + "shape";
}
