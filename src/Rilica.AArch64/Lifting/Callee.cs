using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What a branch to another function leads to.</summary>
internal abstract record Callee
{
    /// <summary>A function in machine code, which takes the registers.</summary>
    public sealed record OfMachineCode(Function Function, CallSummary Summary) : Callee;

    /// <summary>A function of C, or one of the host's: it takes what the calling convention says of its type.</summary>
    /// <param name="Function">The function, or a declaration of it.</param>
    public sealed record OfC(Function Function, FunctionType Type, ParameterAttributes[] Attributes) : Callee;

    /// <summary>Nothing that can be called.</summary>
    /// <param name="Problem">What it is, the same for all of a kind.</param>
    /// <param name="Name">What the branch names, or null.</param>
    public sealed record OfNothing(string Problem, string? Name) : Callee;
}
