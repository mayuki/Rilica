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

    /// <summary>An instruction for a checksum (AArch64's <c>crc32b</c> and its kin).</summary>
    Checksum,
}

/// <summary>What a piece of inline assembly does, and the register global it names if it names one.</summary>
internal sealed record InlineAssembly(InlineAssemblyKind Kind, string? Global = null)
{
    public bool IsGet => Kind == InlineAssemblyKind.GlobalGet;

    /// <summary>The instruction, of <see cref="InlineAssemblyKind.Checksum"/>.</summary>
    public string? Instruction { get; private init; }

    /// <summary>Which arguments of the call are the instruction's sources, of <see cref="InlineAssemblyKind.Checksum"/>.</summary>
    public (int Sum, int Data) Sources { get; private init; }

    /// <summary>Whether the C compiler was told that memory changes, so that nothing moves across the assembly.</summary>
    public bool IsBarrier { get; private init; }

    /// <summary>
    /// Reads inline assembly. The only assembly a program compiled this way can have is what reads and writes the
    /// globals of a WebAssembly module, which are the register globals here, the empty templates that C code hides
    /// values from its compiler with, and the few instructions of AArch64 that libraries write so: one beside functions
    /// of <c>arm_neon.h</c>, so that clang makes no vectors of the products there (xxHash), and those for a checksum
    /// (zlib). Anything else is an error: it cannot be compiled.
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

        return TryParseChecksum(asm);
    }

    /// <summary>
    /// Reads <c>crc32b Wd, Wn, Wm</c> and its kin, <c>crc32x</c> with a third register of 64 bits, by whichever of the
    /// operands' numbers and constraints the C code has them. "+r" of C is an output and an input that is tied to it
    /// ("0"), before the other inputs or after them, and the output's number means that input where it is read.
    /// </summary>
    private static InlineAssembly? TryParseChecksum(InlineAsm asm)
    {
        string[] words = asm.AsmString.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
        if (words is not [var instruction, "${0:w}", var sum, var data] || FunctionCompiler.ChecksumMethod(instruction) is null)
        {
            return null;
        }

        string[] constraints = asm.Constraints.Split(',');
        string[] clobbers = [.. constraints.Where(static c => c.StartsWith('~'))];
        if (constraints is not ["=r" or "=&r", var first, var second, ..] || constraints.Length != 3 + clobbers.Length ||
            (first, second) is not (("r", "r") or ("r", "0") or ("0", "r")))
        {
            return null;
        }

        int Argument(string register) => register switch
        {
            "0" => first == "0" ? 0 : second == "0" ? 1 : -1,
            "1" => 0,
            "2" => 1,
            _ => -1,
        };

        // (a register without a letter is the whole one)
        bool isWide = instruction[^1] == 'x';
        int Source(string word, bool isWide) =>
            word is ['$', '{', .. var number, ':', var size, '}'] ? size == (isWide ? 'x' : 'w') ? Argument(number) : -1
            : word is ['$', .. var whole] && isWide ? Argument(whole)
            : -1;

        var sources = (Sum: Source(sum, isWide: false), Data: Source(data, isWide));
        return sources is ( >= 0, >= 0)
            ? new InlineAssembly(InlineAssemblyKind.Checksum) { Instruction = instruction, Sources = sources, IsBarrier = clobbers.Contains("~{memory}") }
            : null;
    }
}
