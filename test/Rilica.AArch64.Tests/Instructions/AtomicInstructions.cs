namespace Rilica.AArch64.Tests.Instructions;

/// <summary>
/// Pieces of assembly with loads and stores that are ordered or exclusive, and with operations on memory that are one step
/// (<see cref="InstructionProgram"/>): what they do for one thread.
/// </summary>
internal static class AtomicInstructions
{
    /// <summary>The sizes: what a name has at its end, and the registers for the value.</summary>
    private static readonly (string Suffix, char Register, int Size)[] s_sizes = [("b", 'w', 1), ("h", 'w', 2), ("", 'w', 4), ("", 'x', 8)];

    // (after what it is made of)
    public static IReadOnlyList<string> All { get; } = [.. Ordered(), .. Exclusive(), .. Swaps(), .. Operations(), .. System()];

    private static IEnumerable<string> Ordered()
    {
        foreach (var (suffix, r, size) in s_sizes)
        {
            yield return $"ldar{suffix} {r}0, [x8]";
            yield return $"stlr{suffix} {r}1, [x8]";
            yield return $"add x9, x8, #{size * 3}; stlr{suffix} {r}1, [x9]; ldar{suffix} {r}2, [x9]; stlr{suffix} {r}zr, [x8]; ldar{suffix} {r}zr, [x9]";
        }
    }

    /// <remarks>
    /// A processor may let any of these stores fail, though no other thread is near, and a busy one does. So each is
    /// tried until it does what is expected here.
    /// </remarks>
    private static IEnumerable<string> Exclusive()
    {
        foreach (var (suffix, r, size) in s_sizes)
        {
            foreach (string order in (string[])["", "a"])
            {
                string load = $"ld{order}xr{suffix}", store = $"st{(order == "" ? "" : "l")}xr{suffix}";
                yield return $"1: {load} {r}0, [x8]; {store} w3, {r}1, [x8]; cbnz w3, 1b";

                // What a loop with them does: add, and store where a condition holds
                yield return $"1: {load} {r}0, [x8]; add {r}4, {r}0, {r}1; {store} w3, {r}4, [x8]; cbnz w3, 1b";
                yield return $"1: {load} {r}0, [x8]; cmp {r}0, {r}1; b.hi 2f; {store} w3, {r}2, [x8]; cbnz w3, 1b; b 3f; 2: clrex; 3: mov w9, wzr";
            }

            // One that has nothing to go by stores nothing: after another one, and after clrex. The last load counts
            yield return $"1: ldxr{suffix} {r}0, [x8]; stxr{suffix} w3, {r}1, [x8]; cbnz w3, 1b; stxr{suffix} w4, {r}2, [x8]";
            yield return $"1: ldxr{suffix} {r}0, [x8]; tbz x1, #0, 2f; clrex; 2: stxr{suffix} w3, {r}2, [x8]; tbnz x1, #0, 3f; cbnz w3, 1b; 3: mov w9, wzr";
            yield return $"and x9, x1, #7; add x9, x8, x9, lsl #3; ldaxr{suffix} {r}0, [x9]; add x10, x8, #8; add x9, x8, #8; 1: ldaxr{suffix} {r}4, [x9]; stlxr{suffix} w3, {r}2, [x10]; cbnz w3, 1b";
        }

        yield return "1: ldxp w0, w3, [x8]; stxp w4, w1, w2, [x8]; cbnz w4, 1b";
        yield return "1: ldaxp w0, w3, [x8]; stlxp w4, w3, w0, [x8]; cbnz w4, 1b";
        yield return "1: ldxp w0, wzr, [x8]; stxp w4, wzr, w2, [x8]; cbnz w4, 1b";

        // On the stack
        yield return "str x1, [sp, #-16]!; 1: ldxr x0, [sp]; add x0, x0, x2; stxr w3, x0, [sp]; cbnz w3, 1b; ldr x4, [sp], #16";
    }

    private static IEnumerable<string> Swaps()
    {
        foreach (var (suffix, r, _) in s_sizes)
        {
            // With what is there, for which the number is stored, and with what is mostly not
            foreach (string order in (string[])["", "a", "l", "al"])
            {
                yield return $"ldr {r}1, [x8]; cas{order}{suffix} {r}1, {r}2, [x8]";
                yield return $"cas{order}{suffix} {r}1, {r}2, [x8]";
                yield return $"swp{order}{suffix} {r}1, {r}0, [x8]";
            }

            yield return $"str {r}1, [x8]; cas{suffix} {r}2, {r}3, [x8]";
            yield return $"cas{suffix} {r}zr, {r}2, [x8]";
            yield return $"cas{suffix} {r}1, {r}zr, [x8]";
            yield return $"swp{suffix} {r}1, {r}zr, [x8]";
            yield return $"swp{suffix} {r}zr, {r}1, [x8]";
            yield return $"swp{suffix} {r}1, {r}1, [x8]";
        }

        yield return "ldp w0, w1, [x8]; casp w0, w1, w2, w3, [x8]";
        yield return "ldp w0, w1, [x8]; caspal w0, w1, w4, w5, [x8]";
        yield return "caspa w0, w1, w2, w3, [x8]";
        yield return "ldr w0, [x8]; caspl w0, w1, w2, w3, [x8]";
    }

    private static IEnumerable<string> Operations()
    {
        foreach (var (suffix, r, _) in s_sizes)
        {
            foreach (string op in (string[])["add", "clr", "eor", "set", "smax", "smin", "umax", "umin"])
            {
                foreach (string order in (string[])["", "a", "l", "al"])
                {
                    yield return $"ld{op}{order}{suffix} {r}1, {r}0, [x8]";
                }

                yield return $"st{op}{suffix} {r}1, [x8]";
                yield return $"ld{op}{suffix} {r}1, {r}1, [x8]";
                yield return $"str {r}1, [x8]; ld{op}{suffix} {r}2, {r}0, [x8]";
                yield return $"ld{op}{suffix} {r}zr, {r}0, [x8]";
            }
        }
    }

    private static IEnumerable<string> System()
    {
        yield return "dc cvau, x8; dc cvac, x8; dc civac, x8; dsb ish; ic ivau, x8; dsb ish; isb";
        yield return "mrs x9, fpcr; str x9, [x8]; ldr x10, [x8]; msr fpcr, x10; msr fpcr, x9; mrs x0, fpcr";
    }
}
