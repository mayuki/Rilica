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

    /// <summary>
    /// <c>ptr rilica.machine.list(ptr)</c>: what a function gets for its variable arguments (<see cref="CallInst.HasList"/>)
    /// from machine code, which has them in registers and on the stack: they are where a <c>va_list</c> of the platform says.
    /// In a program with a call of this, <c>va_start</c> looks which of the two it has: that, or the address of arguments that
    /// all are on the stack, as C passes them.
    /// </summary>
    public const string List = Prefix + "list";

    /// <summary>
    /// <c>i1 rilica.machine.has.aes()</c>: whether the processor that the program finds has the instructions for AES and the
    /// products of polynomials of 64 bits (<c>Rilica.Runtime.MachineCpu</c>).
    /// </summary>
    public const string HasAes = Prefix + "has.aes";

    /// <summary><c>i1 rilica.machine.has.sha2()</c>: the same of those for SHA-1 and SHA-256.</summary>
    public const string HasSha2 = Prefix + "has.sha2";

    /// <summary>
    /// <c>void rilica.machine.illegal()</c>: an instruction that the program's processor does not have, or none at all, in
    /// a program that asks for no signal. It is a trap that says so.
    /// </summary>
    public const string Illegal = Prefix + "illegal";

    /// <summary>
    /// <c>void rilica.machine.expect(i64 value, i64 expected)</c>: says that a value is the one that the code around it was
    /// translated for. If it is another, the program ends.
    /// </summary>
    public const string Expect = Prefix + "expect";

    /// <summary><c>i64 rilica.machine.clock()</c>: a count that grows with the time, the same for all threads.</summary>
    public const string Clock = Prefix + "clock";

    /// <summary><c>i64 rilica.machine.clock.frequency()</c>: by how much that grows in a second.</summary>
    public const string ClockFrequency = Prefix + "clock.frequency";

    /// <summary>
    /// <c>i64 rilica.machine.identity(i32 number)</c>: what a register has by which the processor says what it is and has: of
    /// those with <c>op0</c> 3, <c>op1</c> 0 and <c>CRn</c> 0 the one with <c>CRm</c> and <c>op2</c> in the number's bits.
    /// </summary>
    public const string Identity = Prefix + "identity";

    /// <summary>
    /// <c>void rilica.machine.point.control(i64)</c>: sets the register that says how numbers of floating point are rounded
    /// (<c>fpcr</c>), which can only have zero.
    /// </summary>
    public const string SetPointControl = Prefix + "point.control";
}
