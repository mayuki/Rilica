using System.Globalization;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

internal enum InlineAssemblyKind
{
    /// <summary>
    /// Nothing happens: a barrier that only keeps the C compiler from optimizing across it, or an instruction that wakes
    /// threads which sleep in <c>wfe</c>, where none does.
    /// </summary>
    Nothing,

    /// <summary>Each result is an input (hiding a value from the C compiler's optimizer).</summary>
    Identity,

    /// <summary>
    /// The same, where inputs are stored through pointers that are arguments as well: a variable that is hidden in memory.
    /// </summary>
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

    /// <summary>The thread waits a little for another one (AArch64's <c>yield</c>, <c>wfe</c>, <c>isb</c>).</summary>
    Pause,

    /// <summary>A barrier of the processor's (AArch64's <c>dmb</c> and <c>dsb</c>).</summary>
    Fence,

    /// <summary>The result is the thread pointer of the C library (AArch64's <c>mrs x0, tpidr_el0</c>).</summary>
    ThreadPointer,
}

/// <summary>
/// An output of an empty template: which argument of the call is its address, if it is in memory, and which one is the
/// input that is tied to it, whose value it has then. Each is -1 where there is none.
/// </summary>
internal readonly record struct HiddenValue(int Address, int Source);

/// <summary>What a piece of inline assembly does, and the register global it names if it names one.</summary>
internal sealed record InlineAssembly(InlineAssemblyKind Kind, string? Global = null)
{
    public bool IsGet => Kind == InlineAssemblyKind.GlobalGet;

    /// <summary>The results of an empty template, in their order. Several are taken apart before a function is compiled.</summary>
    public HiddenValue[] Results { get; private init; } = [];

    /// <summary>What is stored, of <see cref="InlineAssemblyKind.StoreIdentity"/>.</summary>
    public HiddenValue[] Stores { get; private init; } = [];

    /// <summary>The instruction, of <see cref="InlineAssemblyKind.Checksum"/>.</summary>
    public string? Instruction { get; private init; }

    /// <summary>Which arguments of the call are the instruction's sources, of <see cref="InlineAssemblyKind.Checksum"/>.</summary>
    public (int Sum, int Data) Sources { get; private init; }

    /// <summary>Whether the C compiler was told that memory changes, so that nothing moves across the assembly.</summary>
    public bool IsBarrier { get; private init; }

    /// <summary>
    /// Reads inline assembly. The only assembly a program compiled this way can have is what reads and writes the
    /// globals of a WebAssembly module, which are the register globals here, the empty templates that C code hides
    /// values from its compiler with (or templates of comments alone), and the few instructions of AArch64 that libraries write so: one beside functions
    /// of <c>arm_neon.h</c>, so that clang makes no vectors of the products there (xxHash), those for a checksum (zlib),
    /// and those by which threads wait for each other and know themselves (mimalloc). Anything else is an error: it
    /// cannot be compiled. (Of a program for AArch64 whoever reads the modules has machine code made of the rest, which is
    /// translated; the few stay here, since code in place is better than a call.)
    /// </summary>
    public static InlineAssembly Parse(InlineAsm asm) =>
        TryParse(asm) ?? throw new CompileException(
            $"inline assembly that is not supported: \"{asm.AsmString.Trim()}\" (constraints: {asm.Constraints}){(asm.Problem is null ? "" : $": {asm.Problem}")}");

    /// <summary>Reads inline assembly, and returns null for what cannot be compiled.</summary>
    public static InlineAssembly? TryParse(InlineAsm asm)
    {
        if (asm.Statements is [])
        {
            return TryParseEmpty(asm);
        }

        string[][] words = [.. asm.Statements.Select(static statement => statement.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))];

        // "$0" is the operand; clang writes "%0" in C as "$0" in the IR
        if (words is [["global.get", var read], ["local.set", "$0"]])
        {
            return new InlineAssembly(InlineAssemblyKind.GlobalGet, read);
        }

        if (words is [["local.get", "$0"], ["global.set", var written]])
        {
            return new InlineAssembly(InlineAssemblyKind.GlobalSet, written);
        }

        // (":x" is the register of 64 bits, ":w" its low 32)
        if (words is [["umaddl", "${0:x},", "${1:w},", "${2:w},", "${3:x}"]] && asm.Constraints == "=r,r,r,r")
        {
            return new InlineAssembly(InlineAssemblyKind.MultiplyAndAdd);
        }

        if (Libcalls.NameOf(asm) == Libcalls.ThreadPointer)
        {
            return new InlineAssembly(InlineAssemblyKind.ThreadPointer);
        }

        // (clang takes no load across such an instruction, whether it was told that memory changes or not)
        return TryParseWait(asm) is { } wait ? new InlineAssembly(wait) { IsBarrier = true } : TryParseChecksum(asm);
    }

    /// <summary>
    /// Reads the constraints of an empty template: the operands in the order of their numbers, the outputs first. An
    /// output begins with '='. One in memory ("=*") takes an argument of the call, its address, and any other is a
    /// result. An input takes an argument, and is tied to an output where it is that one's number ("+r" of C is an
    /// output and such an input, which clang puts after all others). What is in memory and is read there ("*m", "*0")
    /// stays as it is.
    /// </summary>
    private static InlineAssembly? TryParseEmpty(InlineAsm asm)
    {
        var outputs = new List<HiddenValue>();
        int argument = 0;
        string[] constraints = asm.Constraints.Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (string constraint in constraints.Where(static c => !c.StartsWith('~')))
        {
            if (constraint.StartsWith('='))
            {
                outputs.Add(new HiddenValue(constraint.StartsWith("=*", StringComparison.Ordinal) ? argument++ : -1, Source: -1));
                continue;
            }

            if (int.TryParse(constraint, NumberStyles.None, CultureInfo.InvariantCulture, out int output) && output < outputs.Count)
            {
                outputs[output] = outputs[output] with { Source = argument };
            }

            argument++;
        }

        HiddenValue[] results = [.. outputs.Where(static o => o.Address < 0)], stores = [.. outputs.Where(static o => o is { Address: >= 0, Source: >= 0 })];
        if (Array.Exists(results, static r => r.Source < 0))
        {
            // Nothing says what such a result is
            return null;
        }

        var kind = stores.Length > 0 ? InlineAssemblyKind.StoreIdentity : results.Length > 0 ? InlineAssemblyKind.Identity : InlineAssemblyKind.Nothing;
        return new InlineAssembly(kind) { Results = results, Stores = stores, IsBarrier = constraints.Contains("~{memory}") };
    }

    /// <summary>
    /// Reads one instruction by which a thread waits for others, wakes them, or orders what they see of it. It has no
    /// operands, and may say that memory changes.
    /// </summary>
    private static InlineAssemblyKind? TryParseWait(InlineAsm asm)
    {
        if (asm.Constraints.Split(',', StringSplitOptions.RemoveEmptyEntries).Any(static constraint => !constraint.StartsWith('~')))
        {
            return null;
        }

        if (asm.Statements is not [var statement])
        {
            return null;
        }

        return statement.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) switch
        {
            // isb is no hint by its name: it empties the processor's pipeline, and loops that wait have it for the time
            // that takes, since many processors do nothing for yield. wfe may always return without an event
            ["yield" or "wfe" or "isb"] or ["isb", "sy"] => InlineAssemblyKind.Pause,

            // No thread sleeps until an event
            ["sev" or "sevl"] => InlineAssemblyKind.Nothing,
            ["dmb" or "dsb", "sy" or "ld" or "st" or "ish" or "ishld" or "ishst" or "osh" or "oshld" or "oshst" or "nsh" or "nshld" or "nshst"] =>
                InlineAssemblyKind.Fence,
            _ => null,
        };
    }

    /// <summary>
    /// Reads <c>crc32b Wd, Wn, Wm</c> and its kin, <c>crc32x</c> with a third register of 64 bits, by whichever of the
    /// operands' numbers and constraints the C code has them. "+r" of C is an output and an input that is tied to it
    /// ("0"), before the other inputs or after them, and the output's number means that input where it is read.
    /// </summary>
    private static InlineAssembly? TryParseChecksum(InlineAsm asm)
    {
        if (asm.Statements is not [var statement] ||
            statement.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries) is not [var instruction, "${0:w}", var sum, var data] ||
            FunctionCompiler.ChecksumMethod(instruction) is null)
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
