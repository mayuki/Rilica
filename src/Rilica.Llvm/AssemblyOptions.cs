using Rilica.IR;

namespace Rilica.Llvm;

/// <summary>
/// What is to become of the assembly in modules for AArch64: machine code beside the module
/// (<see cref="Module.Assembled"/>), with a function for each piece of inline assembly that the module then calls.
/// Modules for other processors stay as they are.
/// </summary>
/// <param name="IsCompiled">Whether the compiler knows a piece of inline assembly by its text, so that it stays in the IR.</param>
/// <param name="HasModuleLevel">
/// Whether the assembly between a module's functions is wanted too. What it defines is a part of the program then, as what
/// an object of assembly does.
/// </param>
public sealed record AssemblyOptions(Func<InlineAsm, bool> IsCompiled, bool HasModuleLevel = false);
