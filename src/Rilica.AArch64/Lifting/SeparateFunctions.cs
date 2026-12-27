namespace Rilica.AArch64.Lifting;

/// <summary>
/// The functions of an object that others branch to and that stay functions of their own: such a branch is a call and a
/// return then, and the code is there once.
/// </summary>
/// <remarks>
/// <para>
/// What a function branches to is part of it otherwise (<see cref="CodeGraph"/>). That is as good for a few instructions, but
/// assembly has functions of a few that set a register and go on in one of a thousand, eight of them for the same one, and
/// others that choose one of several long ones by what the processor has. The JIT does little for a method that has all of it.
/// </para>
/// <para>
/// Whether a call and a return do the same as a certain branch shows when both functions are translated. Where they do not,
/// the long one is part of the other all the same (<see cref="FunctionLifter"/>).
/// </para>
/// </remarks>
internal sealed class SeparateFunctions
{
    /// <summary>The fewest instructions of such a function: a call takes about as long as twenty.</summary>
    private const int Fewest = 200;

    private readonly HashSet<CodePlace> _starts = [];

    public SeparateFunctions(MachineCodeObject source)
    {
        foreach (var symbol in source.Code.Object.Symbols)
        {
            if (symbol is { Type: ElfSymbolType.Function, Size: >= Fewest * A64Instruction.Size, Section: { } section } && source.IsCode(section))
            {
                _starts.Add(new CodePlace(section, (int)symbol.Value));
            }
        }
    }

    /// <summary>Whether a function of its own begins at a place.</summary>
    public bool BeginAt(CodePlace place) => _starts.Contains(place);
}
