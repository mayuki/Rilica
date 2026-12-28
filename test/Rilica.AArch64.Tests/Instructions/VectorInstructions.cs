namespace Rilica.AArch64.Tests.Instructions;

/// <summary>
/// Pieces of assembly that load, store, move, join and compare vectors (<see cref="InstructionProgram"/>, in a group with
/// vectors).
/// </summary>
internal static class VectorInstructions
{
    /// <summary>The ways to take a register as elements, the ones of 64 bits first.</summary>
    private static readonly string[] s_all = ["8b", "4h", "2s", "16b", "8h", "4s", "2d"];

    public static IReadOnlyList<string> All { get; } =
    [
        .. Memory(), .. Structures(), .. Elements(), .. Moves(), .. Constants(), .. Logic(), .. Sums(), .. Comparisons(), .. Orders(), .. Together(),

        // (each piece has the values that its number gives it, so what is new comes last)
        "fmov d0, d1", "fmov s0, s1", "fmov d0, d0; fmov s1, s1",
        .. Halves(),
    ];

    private static int SizeOf(string element) => element[^1] switch { 'b' => 1, 'h' => 2, 's' => 4, _ => 8 };

    private static IEnumerable<string> Memory()
    {
        foreach (char r in "bhsdq")
        {
            int size = r switch { 'b' => 1, 'h' => 2, 's' => 4, 'd' => 8, _ => 16 }, scale = int.TrailingZeroCount(size);
            foreach (string op in (string[])["ldr", "str"])
            {
                yield return $"{op} {r}0, [x8]";
                yield return $"{op} {r}0, [x8, #{size * 2}]";
                yield return $"{op} {r}0, [x8, #-17]";
                yield return $"{op} {r}0, [x8], #{size}";
                yield return $"{op} {r}0, [x8, #-{size}]!";
                yield return $"and x9, x1, #31; {op} {r}0, [x8, x9]";
                yield return $"and x9, x1, #1; {op} {r}0, [x8, w9, uxtw #{scale}]";
                yield return $"orr w9, w1, #0xfffffff0; {op} {r}0, [x8, w9, sxtw]";
            }

            if (size >= 4)
            {
                foreach (string op in (string[])["ldp", "stp"])
                {
                    yield return $"{op} {r}0, {r}3, [x8]";
                    yield return $"{op} {r}0, {r}3, [x8, #-{size}]";
                    yield return $"{op} {r}0, {r}3, [x8], #{size * 2}";
                    yield return $"{op} {r}0, {r}3, [x8, #-{size * 2}]!";
                    yield return $"{(op == "ldp" ? "ldnp" : "stnp")} {r}0, {r}3, [x8, #{size}]";
                }

                yield return $"ldr {r}0, 1f; b 2f; .p2align 4; 1: ; .quad 0x0123456789abcdef, 0xfedcba9876543210; 2:";
            }
        }
    }

    private static IEnumerable<string> Structures()
    {
        foreach (string kind in (string[])["ld", "st"])
        {
            foreach (string of in (string[])[.. s_all, "1d"])
            {
                int size = of is "8b" or "4h" or "2s" or "1d" ? 8 : 16;
                foreach (var (name, count) in ((string, int)[])[("1", 1), ("1", 2), ("1", 3), ("1", 4), ("2", 2), ("3", 3), ("4", 4)])
                {
                    if (of == "1d" && name != "1")
                    {
                        continue;
                    }

                    string registers = string.Join(", ", Enumerable.Range(2, count).Select(i => $"v{i}.{of}"));
                    yield return $"{kind}{name} {{{registers}}}, [x8]";
                    yield return $"{kind}{name} {{{registers}}}, [x8], #{count * size}";
                    yield return $"and x9, x1, #31; {kind}{name} {{{registers}}}, [x8], x9";
                }
            }
        }

        // The register after the last is the first
        yield return "ld1 {v31.16b, v0.16b, v1.16b}, [x8]; mov v2.16b, v31.16b";
        yield return "mov v30.16b, v3.16b; mov v31.16b, v4.16b; st4 {v30.8h, v31.8h, v0.8h, v1.8h}, [x8]";
    }

    private static IEnumerable<string> Elements()
    {
        foreach (string of in (string[])["b", "h", "s", "d"])
        {
            int size = SizeOf(of);
            for (int count = 1; count <= 4; count++)
            {
                string registers = string.Join(", ", Enumerable.Range(2, count).Select(i => $"v{i}.{of}"));
                foreach (int index in (int[])[0, (16 / size) - 1, 8 / size / 2, 16 / size * 3 / 4])
                {
                    yield return $"ld{count} {{{registers}}}[{index}], [x8]";
                    yield return $"st{count} {{{registers}}}[{index}], [x8]";
                }

                yield return $"ld{count} {{{registers}}}[1], [x8], #{size * count}";
                yield return $"and x9, x1, #31; st{count} {{{registers}}}[1], [x8], x9";
            }
        }

        foreach (string of in (string[])[.. s_all, "1d"])
        {
            for (int count = 1; count <= 4; count++)
            {
                string registers = string.Join(", ", Enumerable.Range(2, count).Select(i => $"v{i}.{of}"));
                yield return $"ld{count}r {{{registers}}}, [x8]";
                yield return $"ld{count}r {{{registers}}}, [x8], #{SizeOf(of) * count}";
            }
        }
    }

    private static IEnumerable<string> Moves()
    {
        foreach (string of in s_all)
        {
            char element = of[^1], general = element == 'd' ? 'x' : 'w';
            yield return $"dup v0.{of}, {general}1";
            yield return $"dup v0.{of}, wzr".Replace("wzr", element == 'd' ? "xzr" : "wzr", StringComparison.Ordinal);
            yield return $"dup v0.{of}, v1.{element}[0]";
            yield return $"dup v0.{of}, v1.{element}[{(16 / SizeOf(of)) - 1}]";
        }

        foreach (char element in "bhsd")
        {
            int last = (element switch { 'b' => 16, 'h' => 8, 's' => 4, _ => 2 }) - 1;
            char general = element == 'd' ? 'x' : 'w';
            foreach (int index in (int[])[0, 1, last])
            {
                yield return $"dup {element}0, v1.{element}[{index}]";
                yield return $"ins v0.{element}[{index}], {general}1";
                yield return $"ins v0.{element}[{index}], v1.{element}[{last - index}]";
                yield return $"umov {general}0, v1.{element}[{index}]";
                if (element != 'd')
                {
                    yield return $"smov x0, v1.{element}[{index}]";
                }

                if (element is 'b' or 'h')
                {
                    yield return $"smov w0, v1.{element}[{index}]";
                }
            }
        }

        foreach (string move in (string[])["fmov s0, w1", "fmov w0, s1", "fmov d0, x1", "fmov x0, d1", "fmov v0.d[1], x1", "fmov x0, v1.d[1]", "fmov d0, xzr"])
        {
            yield return move;
        }

        yield return "ins v0.b[3], w1; ins v0.b[4], w2; ins v0.b[3], w3; umov w0, v0.b[3]; umov w1, v0.b[4]; umov w2, v0.b[5]";
        yield return "fmov d0, x1; mov v0.d[1], x2; umov x3, v0.d[0]; umov x4, v0.d[1]";
        yield return "dup v0.4s, w1; umov w2, v0.s[3]; mov v0.s[1], w3; umov w4, v0.s[1]; umov w5, v0.s[2]";
    }

    private static IEnumerable<string> Constants()
    {
        foreach (string constant in (string[])
            [
                "movi v0.8b, #0x5a", "movi v0.16b, #0xff", "movi v0.16b, #0", "movi d0, #0xff00ff0000ffff00", "movi v0.2d, #0xff00ff0000ffff00", "movi v0.2d, #0",
                "fmov v0.2s, #1.0", "fmov v0.4s, #-0.375", "fmov v0.4s, #31.0", "fmov v0.2d, #0.5", "fmov v0.2d, #-2.25", "fmov v0.2d, #1.9375",
            ])
        {
            yield return constant;
        }

        foreach (string op in (string[])["movi", "mvni", "orr", "bic"])
        {
            foreach (string of in (string[])["4h", "8h", "2s", "4s"])
            {
                yield return $"{op} v0.{of}, #0x9c";
                yield return $"{op} v0.{of}, #0x9c, lsl #8";
                if (of[^1] == 's')
                {
                    yield return $"{op} v0.{of}, #0x9c, lsl #16";
                    yield return $"{op} v0.{of}, #0x9c, lsl #24";
                    if (op is "movi" or "mvni")
                    {
                        yield return $"{op} v0.{of}, #0x9c, msl #8";
                        yield return $"{op} v0.{of}, #0x9c, msl #16";
                    }
                }
            }
        }
    }

    private static IEnumerable<string> Logic()
    {
        foreach (string of in (string[])["8b", "16b"])
        {
            foreach (string op in (string[])["and", "bic", "orr", "orn", "eor", "bsl", "bit", "bif"])
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
                yield return $"{op} v0.{of}, v1.{of}, v1.{of}";
                yield return $"{op} v0.{of}, v0.{of}, v2.{of}";
            }

            yield return $"not v0.{of}, v1.{of}";
            yield return $"mov v0.{of}, v1.{of}";
        }

        // Of what was computed as other elements
        yield return "add v0.4s, v1.4s, v2.4s; eor v0.16b, v0.16b, v3.16b; add v0.4s, v0.4s, v4.4s";
        yield return "cmhi v0.8h, v1.8h, v2.8h; bsl v0.16b, v1.16b, v2.16b";
        yield return "cmgt v3.2d, v1.2d, v2.2d; bit v0.16b, v1.16b, v3.16b";
        yield return "cmgt v3.8b, v1.8b, v2.8b; bif v0.8b, v1.8b, v3.8b";
    }

    private static IEnumerable<string> Sums()
    {
        foreach (string op in (string[])["add", "sub"])
        {
            foreach (string of in s_all)
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
                yield return $"{op} v0.{of}, v1.{of}, v1.{of}";
            }

            yield return $"{op} d0, d1, d2";
        }

        foreach (string of in s_all)
        {
            yield return $"neg v0.{of}, v1.{of}";
        }

        yield return "neg d0, d1";
    }

    private static IEnumerable<string> Comparisons()
    {
        foreach (string op in (string[])["cmeq", "cmge", "cmgt", "cmhi", "cmhs", "cmtst"])
        {
            foreach (string of in s_all)
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
            }

            yield return $"{op} v0.16b, v1.16b, v1.16b";
            yield return $"{op} d0, d1, d2";
        }

        foreach (string op in (string[])["cmeq", "cmge", "cmgt", "cmle", "cmlt"])
        {
            foreach (string of in s_all)
            {
                yield return $"{op} v0.{of}, v1.{of}, #0";
            }

            yield return $"{op} d0, d1, #0";
        }
    }

    private static IEnumerable<string> Orders()
    {
        foreach (string op in (string[])["zip1", "zip2", "uzp1", "uzp2", "trn1", "trn2"])
        {
            foreach (string of in s_all)
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
            }

            yield return $"{op} v0.8h, v1.8h, v1.8h";
        }

        foreach (int from in (int[])[0, 1, 3, 4, 7])
        {
            yield return $"ext v0.8b, v1.8b, v2.8b, #{from}";
        }

        foreach (int from in (int[])[0, 1, 4, 8, 13, 15])
        {
            yield return $"ext v0.16b, v1.16b, v2.16b, #{from}";
            yield return $"ext v0.16b, v1.16b, v1.16b, #{from}";
        }

        foreach (string rest in (string[])["64 v0.8b, v1.8b", "64 v0.16b, v1.16b", "64 v0.4h, v1.4h", "64 v0.8h, v1.8h", "64 v0.2s, v1.2s", "64 v0.4s, v1.4s",
            "32 v0.8b, v1.8b", "32 v0.16b, v1.16b", "32 v0.4h, v1.4h", "32 v0.8h, v1.8h", "16 v0.8b, v1.8b", "16 v0.16b, v1.16b"])
        {
            yield return $"rev{rest}";
        }
    }

    /// <summary>What needs more than one instruction to go wrong.</summary>
    private static IEnumerable<string> Together()
    {
        // The upper half that one of 64 bits makes zero, and the lower one of what follows
        yield return "add v0.8b, v1.8b, v2.8b; add v0.16b, v0.16b, v3.16b";
        yield return "add v0.8b, v1.8b, v2.8b; add v0.4h, v0.4h, v3.4h; sub v0.2s, v4.2s, v0.2s";
        yield return "add v0.4s, v1.4s, v2.4s; add v0.2s, v0.2s, v3.2s; ext v0.16b, v0.16b, v1.16b, #8";
        yield return "fmov s1, w1; add v0.4s, v1.4s, v2.4s; fmov w0, s1";
        yield return "ldr d0, [x8]; ld1 {v0.d}[1], [x8]; zip1 v0.8b, v0.8b, v1.8b; str d0, [x8, #8]";
        yield return "ldr s0, [x8]; str s0, [x8, #4]; ldr h1, [x8]; str h1, [x8, #8]; str b1, [x8, #12]; str d1, [x8, #16]";
        yield return "mov v0.d[0], v1.d[1]; mov v0.d[1], v1.d[0]; fmov x0, d0";

        yield return "movi v0.2d, #0; mov v0.d[1], x1; add v3.8b, v0.8b, v2.8b; fmov x0, d0; umov w2, v0.s[2]; umov w3, v0.s[1]";
        yield return "movi v0.2d, #0; mov v0.s[1], w1; add v3.8b, v0.8b, v2.8b; fmov w0, s0; fmov x2, d0; umov w3, v0.h[2]";
        yield return "fmov s0, w1; fmov x0, d0; umov w2, v0.b[0]; umov w3, v0.h[1]; add v3.4h, v0.4h, v2.4h";

        // Vectors that a loop hands on, and those of the ways to one place
        yield return "mov x9, #5; 1: ; add v0.4s, v0.4s, v1.4s; eor v1.16b, v1.16b, v0.16b; ext v2.16b, v2.16b, v1.16b, #4; subs x9, x9, #1; b.ne 1b";
        yield return "mov x9, #5; 1: ; add v0.8b, v0.8b, v1.8b; mov v3.16b, v2.16b; mov v2.16b, v0.16b; subs x9, x9, #1; b.ne 1b";
        yield return "cmp x1, x2; b.hi 1f; add v0.8h, v1.8h, v2.8h; b 2f; 1: ; add v0.2s, v1.2s, v2.2s; 2: ; sub v0.16b, v0.16b, v3.16b";
        yield return "tbz x1, #0, 1f; movi v0.16b, #7; b 2f; 1: ; movi v0.4s, #1, lsl #8; 2: ; eor v1.16b, v1.16b, v0.16b";
        yield return "tbz x1, #0, 1f; fmov d0, x2; b 2f; 1: ; ldr q0, [x8]; 2: ; str q0, [x8, #16]";
        yield return "mov x9, #3; 1: ; mov v16.16b, v0.16b; mov v0.16b, v1.16b; mov v1.16b, v16.16b; subs x9, x9, #1; b.ne 1b";

        // The stack
        yield return "stp q0, q1, [sp, #-32]!; add v0.16b, v0.16b, v1.16b; ldp q2, q3, [sp], #32";
        yield return "stp d0, d1, [sp, #-16]!; str x1, [sp, #8]; ldr q2, [sp], #16";
        yield return "sub sp, sp, #64; st4 {v0.16b, v1.16b, v2.16b, v3.16b}, [sp]; ld1 {v4.16b, v5.16b}, [sp], #32; ld1 {v6.16b, v7.16b}, [sp], #32";
    }

    private static IEnumerable<string> Halves()
    {
        // (a half that stays in its place, one of the vector itself, and several)
        yield return "ins v0.d[0], v1.d[0]";
        yield return "ins v0.d[1], v1.d[1]";
        yield return "ins v0.d[0], v0.d[1]; ins v1.d[1], v1.d[0]; ins v2.d[1], v2.d[1]";
        yield return "ins v0.d[0], v1.d[1]; ins v0.d[1], v2.d[1]; ins v3.d[1], v0.d[0]; ins v3.d[0], v1.d[0]";
    }
}
