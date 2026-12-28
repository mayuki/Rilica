namespace Rilica.Linker;

/// <summary>
/// What a program's modules were compiled for, as far as it matters here: a front end writes much of a target's
/// calling convention into the IR, and what it leaves to the back end is this compiler's to know.
/// </summary>
public enum ProgramTarget
{
    /// <summary>WebAssembly, of 32-bit or 64-bit pointers. IR that names no target is taken for it.</summary>
    Wasm,

    /// <summary>Linux on AArch64: the procedure call standard AAPCS64, whose <c>va_list</c> is a structure.</summary>
    AArch64Linux,
}

/// <summary>The targets a program can be of, by the triples that name them.</summary>
public static class ProgramTargets
{
    /// <summary>The triples of the supported targets, for a message.</summary>
    public const string Supported = "wasm32-*, wasm64-* or aarch64-*-linux-*";

    /// <summary>
    /// The start of a program of a target with its C library: what musl's <c>crt1.o</c> has here (<c>eng/musl</c>), and
    /// wasi-libc's <c>crt1-command.o</c>. Both call <c>main</c>.
    /// </summary>
    public static string StartOf(ProgramTarget target) => target == ProgramTarget.AArch64Linux ? "_start_c" : "_start";

    /// <summary>The start of a library with its C library: what <c>crt1-reactor.o</c> has for either target.</summary>
    public const string StartOfLibrary = "_initialize";

    /// <summary>The target a triple names, or null for one that is not supported. No triple names WebAssembly.</summary>
    public static ProgramTarget? Of(string triple)
    {
        if (triple.Length == 0)
        {
            return ProgramTarget.Wasm;
        }

        string[] parts = triple.Split('-');
        return parts[0] switch
        {
            "wasm32" or "wasm64" => ProgramTarget.Wasm,

            // (The vendor may be left out. The ABI of 32-bit pointers, "gnu_ilp32", is another.)
            "aarch64" when parts.AsSpan(1).Contains("linux") && !triple.EndsWith("ilp32", StringComparison.Ordinal) => ProgramTarget.AArch64Linux,
            _ => null,
        };
    }
}
