using Rilica.AArch64;

namespace Rilica.Cli;

/// <summary>A member of an input that no module is made of, so that a link goes on without it.</summary>
/// <param name="Name">Its name for messages.</param>
/// <param name="What">What it is, as a message goes on after the name and "is".</param>
/// <param name="Code">Its code where it is an object of AArch64.</param>
internal sealed record LeftOutMember(string Name, string What, MachineCode? Code)
{
    /// <summary>Tells what a member is that is neither IR nor an object of WebAssembly.</summary>
    /// <remarks>
    /// Nothing about it is an error, as long as machine code is only translated where it is asked for: programs are linked
    /// that do without what such a member has, a damaged one included.
    /// </remarks>
    public static LeftOutMember Of(string name, ReadOnlyMemory<byte> data)
    {
        if (ElfObject.Identify(data.Span) is not { } identity)
        {
            return new LeftOutMember(name, "neither LLVM IR nor an object of assembly", null);
        }

        if (!identity.IsAArch64Object)
        {
            return new LeftOutMember(name, identity.ToString(), null);
        }

        try
        {
            var code = MachineCode.Of(ElfObject.Read(data));
            string content = code.Functions.Count switch
            {
                0 => "without functions, which is linked only with --machine-code lift",
                1 => "with 1 function, whose machine code is linked only with --machine-code lift",
                int count => $"with {count} functions, whose machine code is linked only with --machine-code lift",
            };
            return new LeftOutMember(name, $"{identity} {content}", code);
        }
        catch (ElfException e)
        {
            return new LeftOutMember(name, $"{identity} that cannot be read ({e.Message})", null);
        }
    }
}
