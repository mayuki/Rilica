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

    /// <summary>
    /// The product of the low 32 bits of two numbers, without a sign, and a third of 64 bits (AArch64's <c>umaddl</c>).
    /// </summary>
    MultiplyAndAdd,
}

/// <summary>What a piece of inline assembly does, and the register global it names if it names one.</summary>
internal sealed record InlineAssembly(InlineAssemblyKind Kind, string? Global = null)
{
    public bool IsGet => Kind == InlineAssemblyKind.GlobalGet;

    /// <summary>
    /// Reads inline assembly. The only assembly a program compiled this way can have is what reads and writes the
    /// globals of a WebAssembly module, which are the register globals here, the empty templates that C code hides
    /// values from its compiler with, and one instruction of AArch64 that a library has beside its functions of
    /// <c>arm_neon.h</c>, so that clang makes no vectors of the products there (xxHash). Anything else is an error: it
    /// cannot be compiled.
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

        // (":x" is the register of 64 bits, ":w" its low 32)
        if (words is ["umaddl", "${0:x},", "${1:w},", "${2:w},", "${3:x}"] && asm.Constraints == "=r,r,r,r")
        {
            return new InlineAssembly(InlineAssemblyKind.MultiplyAndAdd);
        }

        return null;
    }
}
