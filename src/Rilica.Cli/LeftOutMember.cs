using Rilica.AArch64;

namespace Rilica.Cli;

/// <summary>A member of an input that no module is made of, so that a link goes on without it.</summary>
/// <param name="Name">Its name for messages.</param>
/// <param name="What">What it is, as a message goes on after the name and "is".</param>
/// <param name="Code">Its code where it is an object of AArch64.</param>
/// <param name="Reason">Why it is left out, as a message ends with it; empty where what it is says it.</param>
internal sealed record LeftOutMember(string Name, string What, MachineCode? Code, string Reason = "")
{
    /// <summary>Tells what a member is that is neither IR nor an object of WebAssembly.</summary>
    /// <remarks>
    /// Nothing about it is an error, a damaged one included: programs are linked that do without what such a member has.
    /// </remarks>
    /// <param name="name">Its name for messages.</param>
    /// <param name="data">Its content.</param>
    /// <param name="reason">Why it is left out if it is an object of AArch64, which may be linked.</param>
    public static LeftOutMember Of(string name, ReadOnlyMemory<byte> data, string reason = "")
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
                0 => "without functions",
                1 => "with 1 function",
                int count => $"with {count} functions",
            };
            return new LeftOutMember(name, $"{identity} {content}", code, reason);
        }
        catch (ElfException e)
        {
            return new LeftOutMember(name, $"{identity} that cannot be read ({e.Message})", null, reason);
        }
    }

    /// <summary>
    /// Whether an object is one of those that a C compiler puts before and after a program's own when it links (GCC's and
    /// LLVM's). They are for programs that start in machine code: a program here has its start from its C library, which calls
    /// the constructors itself.
    /// </summary>
    /// <remarks>
    /// The names are all that tells them, as they do for lld and GNU ld, which find the order of the constructors by them. What
    /// is in them is the beginning and the end of functions that the linker is to put together.
    /// </remarks>
    public static bool IsOfTheCompiler(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.StartsWith("clang_rt.", StringComparison.Ordinal))
        {
            name = name["clang_rt.".Length..];
        }

        return name is "crti" or "crtn" or "crtfastmath" ||
            name.StartsWith("crtbegin", StringComparison.Ordinal) || name.StartsWith("crtend", StringComparison.Ordinal);
    }
}
