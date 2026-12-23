using Rilica.IR;

namespace Rilica.Compiler;

internal enum InlineAssemblyKind
{
    /// <summary>Nothing happens: a barrier that only keeps the C compiler from optimizing across it.</summary>
    Nothing,

    /// <summary>The result is the input (hiding a value from the C compiler's optimizer).</summary>
    Identity,

    /// <summary>The input is stored through the pointer that is the first argument.</summary>
    StoreIdentity,

    /// <summary>The result is a register global.</summary>
    GlobalGet,

    /// <summary>The argument is stored into a register global.</summary>
    GlobalSet,
}

/// <summary>What a piece of inline assembly does, and the register global it names if it names one.</summary>
internal sealed record InlineAssembly(InlineAssemblyKind Kind, string? Global = null)
{
    public bool IsGet => Kind == InlineAssemblyKind.GlobalGet;

    /// <summary>
    /// Reads inline assembly. The only assembly a program compiled this way can have is what reads and writes the
    /// globals of a WebAssembly module, which are the register globals here, and the empty templates that C code
    /// hides values from its compiler with. Anything else is an error: it cannot be compiled.
    /// </summary>
    public static InlineAssembly Parse(InlineAsm asm) =>
        TryParse(asm) ?? throw new CompileException($"inline assembly that is not supported: \"{asm.AsmString.Trim()}\" (constraints: {asm.Constraints})");

    /// <summary>Reads inline assembly, and returns null for what cannot be compiled.</summary>
    public static InlineAssembly? TryParse(InlineAsm asm)
    {
        string[] words = asm.AsmString.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            // Outputs begin with '=', an indirect one with "=*"; an input that is tied to an output is its number
            string[] constraints = asm.Constraints.Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool hasTiedInput = constraints.Any(static c => c.Length > 0 && char.IsAsciiDigit(c[0]));
            if (hasTiedInput && constraints.Any(static c => c.StartsWith("=*", StringComparison.Ordinal)))
            {
                return new InlineAssembly(InlineAssemblyKind.StoreIdentity);
            }

            if (hasTiedInput && constraints.Any(static c => c.StartsWith('=')))
            {
                return new InlineAssembly(InlineAssemblyKind.Identity);
            }

            return new InlineAssembly(InlineAssemblyKind.Nothing);
        }

        // "$0" is the operand; clang writes "%0" in C as "$0" in the IR
        if (words is ["global.get", var read, "local.set", "$0"])
        {
            return new InlineAssembly(InlineAssemblyKind.GlobalGet, read);
        }

        if (words is ["local.get", "$0", "global.set", var written])
        {
            return new InlineAssembly(InlineAssemblyKind.GlobalSet, written);
        }

        return null;
    }
}
