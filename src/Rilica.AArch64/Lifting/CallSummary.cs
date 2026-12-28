namespace Rilica.AArch64.Lifting;

/// <summary>What those that call a function in machine code know of it.</summary>
/// <param name="Uses">
/// The registers (a bit for each, by their numbers in <see cref="Registers"/>) that it may read before it writes them. One
/// that it writes on some ways only is of them: on the others it is handed back as it came.
/// </param>
/// <param name="Changes">The registers that may have another value when it returns.</param>
/// <param name="UsesStack">Whether it, or what it calls, looks at the position of the machine's stack.</param>
/// <param name="KeepsStack">Whether the position is known to be the same when it returns.</param>
/// <param name="Returns">Whether it may come back at all.</param>
/// <param name="IsComplete">Whether all of it is translated, as a function that knows nothing of what branches to it.</param>
/// <remarks>
/// Nothing is taken for granted of which registers a function keeps for its caller: only functions that C calls have to do
/// as the calling convention says, and the others agree with each other on what they like.
/// </remarks>
internal sealed record CallSummary(UInt128 Uses, UInt128 Changes, bool UsesStack, bool KeepsStack, bool Returns, bool IsComplete)
{
    /// <summary>What there is to suppose of a function that is not known, or not yet: one that calls itself, by whatever others.</summary>
    public static CallSummary Anything { get; } = new(AllRegisters, AllRegisters, UsesStack: true, KeepsStack: false, Returns: true, IsComplete: false);

    /// <summary>
    /// All but the one with the way back. Whoever calls puts the same into that (<see cref="FunctionLifter"/>), and what it
    /// is after the call nobody asks.
    /// </summary>
    private static UInt128 AllRegisters =>
        ((UInt128.One << Registers.LinkRegister) - 1) | ((UInt128)0b1111 << Registers.Negative) | ((UInt128)uint.MaxValue << Registers.FirstVector);

    public static IEnumerable<int> In(UInt128 registers)
    {
        for (; registers != UInt128.Zero; registers &= registers - 1)
        {
            yield return (int)UInt128.TrailingZeroCount(registers);
        }
    }
}
