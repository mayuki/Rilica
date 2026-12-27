namespace Rilica.AArch64.Tests.Instructions;

/// <summary>Pieces of assembly with the instructions of the general registers (<see cref="InstructionProgram"/>).</summary>
internal static class IntegerInstructions
{
    private static readonly string[] s_conditions = ["eq", "ne", "cs", "cc", "mi", "pl", "vs", "vc", "hi", "ls", "ge", "lt", "gt", "le", "al", "nv"];

    public static IReadOnlyList<string> All { get; } =
    [
        .. Sums(), .. Logic(), .. Bits(), .. Conditions(), .. Products(), .. OfOneOrTwo(), .. Memory(), .. Branches(), .. Addresses(), .. Flags(),
    ];

    private static IEnumerable<string> Sums()
    {
        foreach (char r in "wx")
        {
            int last = r == 'w' ? 31 : 63;
            foreach (string op in (string[])["add", "sub", "adds", "subs"])
            {
                foreach (string number in (string[])["#0", "#1", "#4095", "#1, lsl #12", "#4095, lsl #12"])
                {
                    yield return $"{op} {r}0, {r}1, {number}";
                }

                foreach (string shift in (string[])["", ", lsl #1", $", lsl #{last}", ", lsr #1", $", lsr #{last}", ", asr #7", $", asr #{last}"])
                {
                    yield return $"{op} {r}0, {r}1, {r}2{shift}";
                }

                foreach (string extension in (string[])["uxtb", "uxth", "uxtw", "sxtb", "sxth", "sxtw", "uxtb #1", "sxth #2", "sxtb #4", "uxtw #3"])
                {
                    yield return $"{op} {r}0, {r}1, w2, {extension}";
                }

                yield return $"{op} {r}0, {r}zr, {r}2";
                yield return $"{op} {r}0, {r}1, {r}1";
            }

            foreach (string op in (string[])["adds", "subs"])
            {
                yield return $"{op} {r}zr, {r}1, {r}2";
                yield return $"{op} {r}1, {r}1, {r}2";
            }

            foreach (string op in (string[])["adc", "sbc", "adcs", "sbcs"])
            {
                yield return $"{op} {r}0, {r}1, {r}2";
                yield return $"{op} {r}0, {r}1, {r}zr";
                yield return $"{op} {r}0, {r}zr, {r}2";
            }

            // Numbers of several words, as libraries for large numbers add them
            yield return $"adds {r}0, {r}1, {r}2; adcs {r}3, {r}4, {r}5; adc {r}6, {r}zr, {r}zr";
            yield return $"subs {r}0, {r}1, {r}2; sbcs {r}3, {r}4, {r}5; sbc {r}6, {r}zr, {r}zr";
        }

        yield return "add x0, x1, x2, uxtx #2";
        yield return "sub x0, x1, x2, sxtx #1";
        yield return "add x0, x1, x2, uxtx";
        yield return "subs x0, x1, x2, sxtx #4";
    }

    private static IEnumerable<string> Logic()
    {
        foreach (char r in "wx")
        {
            int last = r == 'w' ? 31 : 63;
            foreach (string op in (string[])["and", "orr", "eor", "ands", "bic", "orn", "eon", "bics"])
            {
                foreach (string shift in (string[])["", ", lsl #3", ", lsr #5", $", asr #{last}", ", ror #13"])
                {
                    yield return $"{op} {r}0, {r}1, {r}2{shift}";
                }
            }

            foreach (string op in (string[])["and", "orr", "eor", "ands"])
            {
                foreach (string number in (string[])["1", "ff", "fffffffe", "7fffffff"])
                {
                    yield return $"{op} {r}0, {r}1, #0x{number}";
                }

                foreach (string half in (string[])["55555555", "0f0f0f0f", "80000001", "00ff00ff", "e0e0e0e0"])
                {
                    yield return $"{op} {r}0, {r}1, #0x{half}{(r == 'w' ? "" : half)}";
                }
            }

            yield return $"mov {r}0, {r}1";
            yield return $"mvn {r}0, {r}1";
            yield return $"mvn {r}0, {r}1, lsr #4";
            yield return $"tst {r}1, {r}2";
            yield return $"tst {r}1, #0x80";
            yield return $"mov {r}0, #0x1234";
            yield return $"movn {r}0, #0x1234";
            yield return $"movn {r}0, #0xffff, lsl #16";
            yield return $"movz {r}0, #0xffff, lsl #16";
            yield return $"movk {r}0, #0xabcd";
            yield return $"movk {r}0, #0xabcd, lsl #16";
            yield return $"movz {r}0, #0x1234; movk {r}0, #0x5678, lsl #16";
        }

        yield return "and x0, x1, #0xfffffffffffffff0";
        yield return "eor x0, x1, #0x5555555555555555";
        yield return "orr x0, x1, #0x8000000000000001";
        yield return "ands x0, x1, #0xffff0000ffff0000";
        yield return "movk x0, #0xabcd, lsl #32";
        yield return "movk x0, #0xabcd, lsl #48";
        yield return "movn x0, #0x1234, lsl #48";
        yield return "movz x0, #0xffff, lsl #32; movk x0, #1, lsl #48";
    }

    private static IEnumerable<string> Bits()
    {
        foreach (char r in "wx")
        {
            int last = r == 'w' ? 31 : 63;
            foreach (string op in (string[])["sbfm", "bfm", "ubfm"])
            {
                foreach (var (first, end) in ((int, int)[])[(0, 7), (0, 15), (0, 0), (0, last), (4, 11), (1, last), (last, last), (last, last - 1), (8, 3), (last, 0), (20, 19), (16, 15), (5, 5)])
                {
                    yield return $"{op} {r}0, {r}1, #{first}, #{end}";
                }
            }

            yield return $"extr {r}0, {r}1, {r}2, #0";
            yield return $"extr {r}0, {r}1, {r}2, #1";
            yield return $"extr {r}0, {r}1, {r}2, #{last}";
            yield return $"ror {r}0, {r}1, #17";
            foreach (string op in (string[])["lsl", "lsr", "asr", "ror"])
            {
                yield return $"{op} {r}0, {r}1, {r}2";
                yield return $"mov {r}3, #{last}; {op} {r}0, {r}1, {r}3";
                yield return $"mov {r}3, #{last + 2}; {op} {r}0, {r}1, {r}3";
            }

            yield return $"clz {r}0, {r}1";
            yield return $"cls {r}0, {r}1";
            yield return $"rbit {r}0, {r}1";
            yield return $"rev {r}0, {r}1";
            yield return $"rev16 {r}0, {r}1";
        }

        yield return "rev32 x0, x1";
        yield return "sxtw x0, w1";
        yield return "ubfm x0, x1, #0, #31";
        yield return "ubfm x0, x1, #32, #63";
        yield return "sbfm x0, x1, #32, #31";
    }

    private static IEnumerable<string> Conditions()
    {
        // What the flags are from makes a difference to how the condition is computed
        string[] sources =
        [
            "nop", "cmp {0}1, {0}2", "cmp {0}1, #1", "cmp {0}1, #0", "cmn {0}1, {0}2", "cmn {0}1, #1", "adds {0}4, {0}1, #0", "tst {0}1, {0}2", "ands {0}4, {0}1, #0x80000000",
            "subs {0}1, {0}1, #1", "adcs {0}4, {0}1, {0}2", "sbcs {0}4, {0}1, {0}2", "bics {0}4, {0}1, {0}2", "cmp {0}1, {0}2, asr #3",
            "cmp {0}1, {0}2; ccmp {0}3, {0}4, #0, ne", "cmp {0}1, #3; ccmp {0}2, #7, #4, hi", "tst {0}1, {0}2; ccmn {0}1, {0}2, #11, lt", "ccmp {0}1, {0}2, #2, vs",
            "cmp {0}1, {0}2; ccmp {0}1, #0, #8, eq; ccmn {0}2, #1, #13, ge",
        ];
        foreach (char r in "wx")
        {
            foreach (string source in sources)
            {
                string from = string.Format(null, source, r);
                foreach (string condition in s_conditions)
                {
                    // (cset is not written with the conditions that always hold)
                    yield return $"{from}; csinc {r}0, {r}zr, {r}zr, {condition}";
                }
            }

            foreach (string op in (string[])["csel", "csinc", "csinv", "csneg"])
            {
                yield return $"{op} {r}0, {r}1, {r}2, lt";
                yield return $"{op} {r}0, {r}1, {r}1, hi";
                yield return $"{op} {r}0, {r}1, {r}zr, eq";
                yield return $"{op} {r}0, {r}zr, {r}2, cs";
                yield return $"{op} {r}0, {r}zr, {r}zr, vs";
            }

            foreach (string condition in s_conditions)
            {
                yield return $"ccmp {r}1, {r}2, #5, {condition}";
                yield return $"ccmn {r}1, #31, #10, {condition}";
            }

            // Flags of two instructions, and those of one that something else was set in between
            yield return $"cmp {r}1, {r}2; csel {r}0, {r}1, {r}2, gt; cmp {r}0, {r}3; csel {r}0, {r}0, {r}3, gt";
            yield return $"cmp {r}1, {r}2; mov {r}1, #5; csel {r}0, {r}1, {r}2, ls";
        }
    }

    private static IEnumerable<string> Products()
    {
        foreach (char r in "wx")
        {
            yield return $"madd {r}0, {r}1, {r}2, {r}3";
            yield return $"msub {r}0, {r}1, {r}2, {r}3";
            yield return $"mul {r}0, {r}1, {r}2";
            yield return $"mneg {r}0, {r}1, {r}2";
            yield return $"udiv {r}0, {r}1, {r}2";
            yield return $"sdiv {r}0, {r}1, {r}2";
            yield return $"udiv {r}0, {r}1, {r}zr";
            yield return $"udiv {r}0, {r}1, {r}2; msub {r}0, {r}0, {r}2, {r}1";
        }

        foreach (string op in (string[])["smaddl", "smsubl", "umaddl", "umsubl"])
        {
            yield return $"{op} x0, w1, w2, x3";
            yield return $"{op} x0, w1, w2, xzr";
        }

        yield return "smulh x0, x1, x2";
        yield return "umulh x0, x1, x2";
        yield return "mul x0, x1, x2; umulh x3, x1, x2; adds x0, x0, x4; adc x3, x3, xzr";
    }

    private static IEnumerable<string> OfOneOrTwo()
    {
        foreach (string op in (string[])["crc32b", "crc32h", "crc32w", "crc32cb", "crc32ch", "crc32cw"])
        {
            yield return $"{op} w0, w1, w2";
        }

        yield return "crc32x w0, w1, x2";
        yield return "crc32cx w0, w1, x2";
    }

    private static IEnumerable<string> Memory()
    {
        (string Load, string Store, int Size)[] whole = [("ldr x0", "str x1", 8), ("ldr w0", "str w1", 4), ("ldrh w0", "strh w1", 2), ("ldrb w0", "strb w1", 1)];
        (string Load, int Size)[] signed = [("ldrsw x0", 4), ("ldrsh x0", 2), ("ldrsh w0", 2), ("ldrsb x0", 1), ("ldrsb w0", 1)];
        foreach (var (op, size) in whole.SelectMany(static of => ((string, int)[])[(of.Load, of.Size), (of.Store, of.Size)]).Concat(signed))
        {
            string scaled = size == 1 ? "" : $" #{int.Log2(size)}", shifted = size == 1 ? "" : $", lsl #{int.Log2(size)}";
            yield return $"{op}, [x8]";
            yield return $"{op}, [x8, #{size * 3}]";
            yield return $"{op}, [x8, #16]!";
            yield return $"{op}, [x8, #-7]!";
            yield return $"{op}, [x8], #8";
            yield return $"{op}, [x8], #-3";
            yield return $"{op.Insert(op.IndexOf('r'), "u")}, [x8, #-5]";
            yield return $"and x2, x2, #7; {op}, [x8, x2]";
            yield return $"and x2, x2, #7; {op}, [x8, x2{shifted}]";
            yield return $"orr x2, x2, #0xfffffffffffffff8; {op}, [x8, w2, sxtw]";
            yield return $"orr x2, x2, #0xfffffffffffffff8; {op}, [x8, w2, sxtw{scaled}]";
            yield return $"and w2, w2, #7; orr x2, x2, x1, lsl #32; {op}, [x8, w2, uxtw{scaled}]";
            yield return $"mov x3, #-8; {op}, [x8, x3, sxtx]";
        }

        foreach (char r in "wx")
        {
            int size = r == 'w' ? 4 : 8;
            foreach (string op in (string[])[$"ldp {r}0, {r}1", $"stp {r}1, {r}2", $"stp {r}zr, {r}3"])
            {
                yield return $"{op}, [x8]";
                yield return $"{op}, [x8, #{size * 2}]";
                yield return $"{op}, [x8, #-{size * 4}]!";
                yield return $"{op}, [x8], #{size * 2}";
            }

            yield return $"ldnp {r}0, {r}1, [x8, #{size}]";
            yield return $"stnp {r}0, {r}1, [x8, #-{size}]";
        }

        yield return "ldpsw x0, x1, [x8]";
        yield return "ldpsw x0, x1, [x8, #-8]!";
        yield return "ldpsw x0, x1, [x8], #8";
        yield return "ldr xzr, [x8], #8";
        yield return "prfm pldl1keep, [x8, #64]";
        yield return "prfum pldl1strm, [x8, #-1]";

        // What is written is read again, by another width and across words
        yield return "str x1, [x8, #3]; ldrh w0, [x8, #5]; ldrsb x2, [x8, #10]";
        yield return "strb w1, [x8]; strb w2, [x8, #1]; ldr w0, [x8]";
        yield return "ldr x0, [x8]; ldr x1, [x8, #8]; str x1, [x8]; str x0, [x8, #8]";
    }

    private static IEnumerable<string> Branches()
    {
        foreach (char r in "wx")
        {
            int last = r == 'w' ? 31 : 63;
            yield return $"cbz {r}1, 1f; mov x0, #1; 1:";
            yield return $"cbnz {r}1, 1f; mov x0, #1; 1:";
            foreach (int bit in (int[])[0, 7, last])
            {
                yield return $"tbz {r}1, #{bit}, 1f; mov x0, #1; 1:";
                yield return $"tbnz {r}1, #{bit}, 1f; mov x0, #1; 1:";
            }

            // Loops: over a number, over memory, with flags from the end of the turn before, and one in another
            yield return $"and {r}2, {r}2, #15; mov {r}0, {r}zr; 1:; add {r}0, {r}0, {r}1; subs {r}2, {r}2, #1; b.gt 1b";
            yield return $"and {r}3, {r}1, #31; cmp {r}3, #9; mov {r}0, #0; 1:; b.ls 2f; add {r}0, {r}0, {r}3; subs {r}3, {r}3, #1; b 1b; 2:";
            yield return $"mov {r}0, #0; mov {r}4, #3; 1:; mov {r}5, #4; 2:; madd {r}0, {r}0, {r}1, {r}5; sub {r}5, {r}5, #1; cbnz {r}5, 2b; subs {r}4, {r}4, #1; b.ne 1b";
        }

        foreach (string condition in s_conditions)
        {
            yield return $"b.{condition} 1f; mov x0, #1; 1:";
            yield return $"cmp x1, x2; b.{condition} 1f; mov x0, #1; add x3, x3, x0; 1:";
        }

        yield return "b 1f; mov x0, #1; 1:";
        yield return "sub x9, x8, #64; mov x10, #128; mov x0, #0; 1:; ldrb w11, [x9], #1; ror x0, x0, #7; add x0, x0, x11; subs x10, x10, #1; b.ne 1b";
        yield return "ands x9, x1, #7; b.eq 2f; 1:; ldr x10, [x8]; eor x10, x10, x9; str x10, [x8], #8; subs x9, x9, #1; b.ne 1b; 2:";

        // Two ways that set the flags differently, and one that leaves them
        yield return "tbz x3, #0, 1f; cmp x1, x2; b 2f; 1:; cmp w1, #7; 2:; csel x0, x1, x2, hi; cset w3, lt";
        yield return "tbz x3, #0, 1f; cmn x1, x2; 1:; cset w0, cs; cset w3, vs";

        // A way that ends where another goes on, a block before the one that it comes from, and code that nothing reaches
        yield return "b 3f; 1:; add x0, x0, #1; b 4f; 2:; add x0, x0, #2; b 1b; 3:; tbnz x1, #2, 2b; tbnz x1, #3, 1b; 4:";
        yield return "cbz x1, 1f; cbz x1, 2f; add x0, x0, #3; b 1f; 2:; mov x0, #99; 1:; add x0, x0, #4";
    }

    /// <summary>What is computed of a register that an address was put into, which the compiler may know to be a constant.</summary>
    private static IEnumerable<string> Addresses()
    {
        yield return "adr x9, 1f; ldr w0, [x9]; ldr w1, [x9, #4]!; ldrb w2, [x9, #-1]; b 2f; .p2align 3; 1:; .word 0x01020304, 0x85868788; 2:";
        yield return "ldr x0, 1f; ldr w1, 1f; ldrsw x2, 1f; b 2f; .p2align 3; 1:; .quad 0x8182838485868788; 2:";
        yield return "adr x9, 1f; and x1, x1, #3; ldrsb x0, [x9, x1]; b 2f; 1:; .byte 1, 0xfe, 3, 0xfc; 2:";
        yield return "mov x9, x8; add x9, x9, #8; ldr x0, [x9, #-8]; sub x9, x9, #16; ldr x1, [x9]; str x2, [x9, #24]";
    }

    private static IEnumerable<string> Flags()
    {
        yield return "mrs x0, nzcv";
        yield return "msr nzcv, x1";
        yield return "msr nzcv, x1; mrs x0, nzcv";
        yield return "msr nzcv, x1; cset w0, hi; cset w2, le";
        yield return "cmp x1, x2; mrs x0, nzcv; adds x3, x3, x4; msr nzcv, x0";
        yield return "nop; yield; dmb ish; dsb sy; isb";
        yield return "bti c; csdb; esb";
    }
}
