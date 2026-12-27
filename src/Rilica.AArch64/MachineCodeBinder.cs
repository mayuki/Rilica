using Rilica.AArch64.Lifting;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.AArch64;

/// <summary>What is done with machine code that is not translated yet.</summary>
public enum MissingMachineCode
{
    /// <summary>The program is not compiled, and the error names all of it.</summary>
    Error,

    /// <summary>A program that comes to it ends there, as at an instruction that the processor does not have.</summary>
    Trap,
}

/// <summary>
/// Translates the machine code of a program's AArch64 objects (<see cref="MachineCodeObject"/>) when the program is linked.
/// </summary>
/// <remarks>
/// A function is translated for each type that C has for it, since the type says which registers have the arguments, and
/// only a function that something of the program names. What C has no type for is not translated yet.
/// </remarks>
public sealed class MachineCodeBinder(MissingMachineCode missing = MissingMachineCode.Error) : IMachineCodeBinder
{
    public BoundMachineCode Bind(MachineCodeRequest request) => new MachineCodeBinding(request, missing).Run();
}
