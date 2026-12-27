using Microsoft.Extensions.Logging;
using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// Translates the machine code of a program into functions of the IR, in the middle of the link: after it is known what
/// every symbol is (<see cref="GlobalValue.Resolved"/>), and before anything goes by what a function takes. The linker
/// does not know what machine code is, and gives the work to this.
/// </summary>
public interface IMachineCodeBinder
{
    /// <summary>
    /// Puts functions of the IR in the modules with machine code (<see cref="Module.MachineCode"/>), in place of those
    /// without content that stood for its names. It changes no <see cref="GlobalValue.Resolved"/>: the linker resolves the
    /// symbols again, by what is returned.
    /// </summary>
    /// <exception cref="LinkException">An object of the program has something that is not supported.</exception>
    BoundMachineCode Bind(MachineCodeRequest request);
}

/// <summary>A program whose machine code is to be translated.</summary>
/// <param name="Modules">All modules of the program.</param>
/// <param name="Exports">The names that must be known to the host.</param>
/// <param name="AddressModel">What the value of a pointer is.</param>
/// <param name="Logger">Gets what is to be told of the machine code.</param>
public sealed record MachineCodeRequest(IReadOnlyList<Module> Modules, IReadOnlyList<string> Exports, AddressModel AddressModel, ILogger Logger);

/// <summary>What the names of machine code stand for once it is translated.</summary>
/// <param name="Definitions">
/// For each function that stood for a name: the one that takes its place, or null where nothing of the program asks for it.
/// </param>
/// <param name="Declarations">
/// The declarations that do not stand for what their name does. Machine code has no types, and one that modules declare
/// with different ones is translated for each.
/// </param>
public sealed record BoundMachineCode(IReadOnlyDictionary<Function, Function?> Definitions, IReadOnlyDictionary<Function, Function> Declarations);
