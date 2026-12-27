namespace Rilica.AArch64.Tests.Instructions;

/// <summary>
/// Pieces of assembly that calculate with the integers in vectors (<see cref="InstructionProgram"/>, in a group with
/// vectors).
/// </summary>
internal static class VectorArithmeticInstructions
{
    private static readonly string[] s_bytes = ["8b", "16b"], s_halfwords = ["4h", "8h"], s_words = ["2s", "4s"];

    /// <summary>The ways to take a register as elements that are narrower than 64 bits.</summary>
    private static readonly string[] s_narrow = [.. s_bytes, .. s_halfwords, .. s_words];

    private static readonly string[] s_all = [.. s_narrow, "2d"];

    public static IReadOnlyList<string> All { get; } =
    [
        .. AsWide(), .. OfOne(), .. OtherWidths(), .. WithElement(), .. Shifts(), .. ShiftsToOtherWidths(), .. SumsOfProducts(), .. OfAllElements(), .. Tables(), .. Together(),
    ];

    private static int BitsOf(string elements) => elements[^1] switch { 'b' => 8, 'h' => 16, 's' => 32, _ => 64 };

    /// <summary>The vector of 128 bits whose elements are twice as wide.</summary>
    private static string Wider(string elements) => elements[^1] switch { 'b' => "8h", 'h' => "4s", _ => "2d" };

    /// <summary>What the name of an instruction ends with that takes the upper half of a register.</summary>
    private static string Half(string elements) => elements is "16b" or "8h" or "4s" ? "2" : "";

    /// <summary>The number by itself with elements of a width, as one twice as wide is called.</summary>
    private static char WiderNumber(char number) => number switch { 'b' => 'h', 'h' => 's', _ => 'd' };

    private static IEnumerable<string> AsWide()
    {
        foreach (string op in (string[])["mul", "mla", "mls", "smax", "smin", "umax", "umin", "sabd", "uabd", "saba", "uaba",
            "shadd", "uhadd", "srhadd", "urhadd", "shsub", "uhsub", "smaxp", "sminp", "umaxp", "uminp"])
        {
            foreach (string of in s_narrow)
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
            }

            yield return $"{op} v0.8h, v0.8h, v0.8h";
        }

        foreach (string op in (string[])["sqadd", "uqadd", "sqsub", "uqsub", "sshl", "ushl", "srshl", "urshl", "sqshl", "uqshl", "sqrshl", "uqrshl"])
        {
            foreach (string of in s_all)
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
            }

            yield return $"{op} v0.4s, v1.4s, v0.4s";
            foreach (char number in op.Contains('q', StringComparison.Ordinal) ? "bhsd" : "d")
            {
                yield return $"{op} {number}0, {number}1, {number}2";
            }
        }

        // Distances of a shift that are near to the width
        foreach (string op in (string[])["sshl", "ushl", "srshl", "urshl", "sqshl", "uqshl", "sqrshl", "uqrshl"])
        {
            foreach (string of in (string[])["16b", "8h", "4s", "2d"])
            {
                string limits = BitsOf(of) switch { 8 => "0x0709", 16 => "0x0f11", 32 => "0x1f21", _ => "0x3f41" };
                yield return $"mov w9, #{limits}; dup v16.8h, w9; ext v2.16b, v2.16b, v16.16b, #8; neg v17.16b, v16.16b; {op} v0.{of}, v1.{of}, v16.{of}; {op} v3.{of}, v1.{of}, v17.{of}; {op} v4.{of}, v1.{of}, v2.{of}";
            }
        }

        foreach (string op in (string[])["sqdmulh", "sqrdmulh"])
        {
            foreach (string of in (string[])[.. s_halfwords, .. s_words])
            {
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
            }

            yield return $"{op} h0, h1, h2";
            yield return $"{op} s0, s1, s2";
        }

        foreach (string of in s_all)
        {
            yield return $"addp v0.{of}, v1.{of}, v2.{of}";
        }

        foreach (string of in s_bytes)
        {
            yield return $"pmul v0.{of}, v1.{of}, v2.{of}";
        }
    }

    private static IEnumerable<string> OfOne()
    {
        foreach (string op in (string[])["abs", "sqabs", "sqneg", "suqadd", "usqadd"])
        {
            foreach (string of in s_all)
            {
                yield return $"{op} v0.{of}, v1.{of}";
            }

            foreach (char number in op == "abs" ? "d" : "bhsd")
            {
                yield return $"{op} {number}0, {number}1";
            }
        }

        foreach (string op in (string[])["cls", "clz"])
        {
            foreach (string of in s_narrow)
            {
                yield return $"{op} v0.{of}, v1.{of}";
            }
        }

        foreach (string op in (string[])["cnt", "rbit"])
        {
            foreach (string of in s_bytes)
            {
                yield return $"{op} v0.{of}, v1.{of}";
            }
        }

        foreach (string op in (string[])["urecpe", "ursqrte"])
        {
            foreach (string of in s_words)
            {
                yield return $"{op} v0.{of}, v1.{of}";
            }
        }

        foreach (string op in (string[])["saddlp", "uaddlp", "sadalp", "uadalp"])
        {
            foreach (var (of, sums) in ((string, string)[])[("8b", "4h"), ("16b", "8h"), ("4h", "2s"), ("8h", "4s"), ("2s", "1d"), ("4s", "2d")])
            {
                yield return $"{op} v0.{sums}, v1.{of}";
            }
        }
    }

    private static IEnumerable<string> OtherWidths()
    {
        foreach (string of in s_narrow)
        {
            string whole = Wider(of), half = Half(of);
            foreach (string op in (string[])["saddl", "uaddl", "ssubl", "usubl", "sabdl", "uabdl", "sabal", "uabal", "smull", "umull", "smlal", "umlal", "smlsl", "umlsl"])
            {
                yield return $"{op}{half} v0.{whole}, v1.{of}, v2.{of}";
            }

            foreach (string op in (string[])["saddw", "uaddw", "ssubw", "usubw"])
            {
                yield return $"{op}{half} v0.{whole}, v1.{whole}, v2.{of}";
            }

            foreach (string op in (string[])["addhn", "subhn", "raddhn", "rsubhn"])
            {
                yield return $"{op}{half} v0.{of}, v1.{whole}, v2.{whole}";
            }

            foreach (string op in (string[])["xtn", "sqxtn", "uqxtn", "sqxtun"])
            {
                yield return $"{op}{half} v0.{of}, v1.{whole}";
            }

            yield return $"shll{half} v0.{whole}, v1.{of}, #{BitsOf(of)}";
            yield return $"smlal{half} v0.{whole}, v0.{of}, v0.{of}";
        }

        foreach (string op in (string[])["sqdmull", "sqdmlal", "sqdmlsl"])
        {
            foreach (string of in (string[])[.. s_halfwords, .. s_words])
            {
                yield return $"{op}{Half(of)} v0.{Wider(of)}, v1.{of}, v2.{of}";
            }

            yield return $"{op} s0, h1, h2";
            yield return $"{op} d0, s1, s2";
        }

        yield return "pmull v0.8h, v1.8b, v2.8b";
        yield return "pmull2 v0.8h, v1.16b, v2.16b";
        foreach (string op in (string[])["sqxtn", "uqxtn", "sqxtun"])
        {
            foreach (char number in "bhs")
            {
                yield return $"{op} {number}0, {WiderNumber(number)}1";
            }
        }
    }

    /// <summary>One element of the second register for all of the first.</summary>
    private static IEnumerable<string> WithElement()
    {
        foreach (string of in (string[])[.. s_halfwords, .. s_words])
        {
            char element = of[^1];
            string[] indices = element == 'h' ? ["v2.h[0]", "v2.h[3]", "v2.h[4]", "v2.h[7]"] : ["v2.s[0]", "v2.s[1]", "v2.s[3]"];
            foreach (string op in (string[])["mul", "mla", "mls", "sqdmulh", "sqrdmulh"])
            {
                foreach (string index in indices)
                {
                    yield return $"{op} v0.{of}, v1.{of}, {index}";
                }
            }

            foreach (string op in (string[])["smull", "umull", "smlal", "umlal", "smlsl", "umlsl", "sqdmull", "sqdmlal", "sqdmlsl"])
            {
                yield return $"{op}{Half(of)} v0.{Wider(of)}, v1.{of}, {indices[1]}";
                yield return $"{op}{Half(of)} v0.{Wider(of)}, v1.{of}, {indices[^1]}";
            }
        }

        // (a register whose number has the bit that is the index's in the other size)
        yield return "mov v18.16b, v3.16b; mul v0.4s, v1.4s, v18.s[2]; smull v3.2d, v1.2s, v18.s[3]";
        // (whoever calls a function finds the lower half of v15 as it was)
        yield return "fmov x9, d15; mov v15.16b, v2.16b; mov v31.16b, v3.16b; mul v0.8h, v1.8h, v15.h[5]; mla v0.4s, v1.4s, v31.s[1]; fmov d15, x9";
        foreach (string op in (string[])["sqdmulh", "sqrdmulh"])
        {
            yield return $"{op} h0, h1, v2.h[6]";
            yield return $"{op} s0, s1, v2.s[2]";
        }

        foreach (string op in (string[])["sqdmull", "sqdmlal", "sqdmlsl"])
        {
            yield return $"{op} s0, h1, v2.h[6]";
            yield return $"{op} d0, s1, v2.s[2]";
        }
    }

    private static IEnumerable<string> Shifts()
    {
        foreach (string of in s_all)
        {
            int bits = BitsOf(of);
            foreach (string op in (string[])["sshr", "ushr", "ssra", "usra", "srshr", "urshr", "srsra", "ursra", "sri"])
            {
                foreach (int by in (int[])[1, (bits / 2) - 1, bits - 1, bits])
                {
                    yield return $"{op} v0.{of}, v1.{of}, #{by}";
                }
            }

            foreach (string op in (string[])["shl", "sli", "sqshl", "uqshl", "sqshlu"])
            {
                foreach (int by in (int[])[0, 1, (bits / 2) + 1, bits - 1])
                {
                    yield return $"{op} v0.{of}, v1.{of}, #{by}";
                }
            }
        }

        foreach (string op in (string[])["sshr", "ushr", "ssra", "usra", "srshr", "urshr", "srsra", "ursra", "sri"])
        {
            yield return $"{op} d0, d1, #1";
            yield return $"{op} d0, d1, #37";
            yield return $"{op} d0, d1, #64";
        }

        foreach (string op in (string[])["shl", "sli"])
        {
            yield return $"{op} d0, d1, #0";
            yield return $"{op} d0, d1, #37";
        }

        foreach (string op in (string[])["sqshl", "uqshl", "sqshlu"])
        {
            foreach (char number in "bhsd")
            {
                yield return $"{op} {number}0, {number}1, #1";
                yield return $"{op} {number}0, {number}1, #7";
            }
        }
    }

    private static IEnumerable<string> ShiftsToOtherWidths()
    {
        foreach (string of in s_narrow)
        {
            int bits = BitsOf(of);
            string whole = Wider(of), half = Half(of);
            foreach (string op in (string[])["shrn", "rshrn", "sqshrn", "uqshrn", "sqshrun", "sqrshrn", "uqrshrn", "sqrshrun"])
            {
                foreach (int by in (int[])[1, bits - 1, bits])
                {
                    yield return $"{op}{half} v0.{of}, v1.{whole}, #{by}";
                }
            }

            foreach (string op in (string[])["sshll", "ushll"])
            {
                foreach (int by in (int[])[0, 1, bits - 1])
                {
                    yield return $"{op}{half} v0.{whole}, v1.{of}, #{by}";
                }
            }
        }

        foreach (string op in (string[])["sqshrn", "uqshrn", "sqshrun", "sqrshrn", "uqrshrn", "sqrshrun"])
        {
            foreach (char number in "bhs")
            {
                yield return $"{op} {number}0, {WiderNumber(number)}1, #1";
                yield return $"{op} {number}0, {WiderNumber(number)}1, #8";
            }
        }
    }

    /// <summary>What came after Armv8.0: products with a sum that is rounded once, and sums of products of bytes.</summary>
    private static IEnumerable<string> SumsOfProducts()
    {
        foreach (string op in (string[])["sqrdmlah", "sqrdmlsh"])
        {
            foreach (string of in (string[])[.. s_halfwords, .. s_words])
            {
                char element = of[^1];
                yield return $"{op} v0.{of}, v1.{of}, v2.{of}";
                yield return $"{op} v0.{of}, v0.{of}, v0.{of}";
                yield return $"{op} v0.{of}, v1.{of}, v2.{element}[1]";
                yield return $"{op} v0.{of}, v1.{of}, v2.{element}[{(element == 'h' ? 6 : 2)}]";
            }

            yield return $"{op} h0, h1, h2";
            yield return $"{op} s0, s1, s2";
            yield return $"{op} h0, h1, v2.h[7]";
            yield return $"{op} s0, s1, v2.s[3]";
        }

        foreach (string op in (string[])["sdot", "udot", "usdot", "sudot"])
        {
            foreach (var (sums, of) in ((string, string)[])[("2s", "8b"), ("4s", "16b")])
            {
                if (op != "sudot")
                {
                    yield return $"{op} v0.{sums}, v1.{of}, v2.{of}";
                }

                yield return $"{op} v0.{sums}, v1.{of}, v2.4b[0]";
                yield return $"{op} v0.{sums}, v1.{of}, v2.4b[3]";
            }

            yield return $"mov v18.16b, v2.16b; {op} v0.4s, v1.16b, v18.4b[1]; {op} v0.4s, v3.16b, v18.4b[2]";
        }

        foreach (string op in (string[])["smmla", "ummla", "usmmla"])
        {
            yield return $"{op} v0.4s, v1.16b, v2.16b";
            yield return $"{op} v0.4s, v0.16b, v0.16b";
        }

        // A filter as dav1d has one
        yield return "ext v16.16b, v0.16b, v1.16b, #1; movi v17.4s, #0; usdot v17.4s, v16.16b, v2.4b[0]; ext v16.16b, v0.16b, v1.16b, #5; usdot v17.4s, v16.16b, v2.4b[1]; sqrshrn v17.4h, v17.4s, #6; sqxtun v0.8b, v17.8h";
    }

    private static IEnumerable<string> OfAllElements()
    {
        foreach (string of in (string[])[.. s_bytes, .. s_halfwords, "4s"])
        {
            char number = of[^1];
            foreach (string op in (string[])["addv", "smaxv", "sminv", "umaxv", "uminv"])
            {
                yield return $"{op} {number}0, v1.{of}";
            }

            yield return $"saddlv {WiderNumber(number)}0, v1.{of}";
            yield return $"uaddlv {WiderNumber(number)}0, v1.{of}";
        }

        yield return "addp d0, v1.2d";
        yield return "uaddlv h0, v1.16b; umov w0, v0.h[0]; umov w1, v0.s[0]";
    }

    private static IEnumerable<string> Tables()
    {
        foreach (string op in (string[])["tbl", "tbx"])
        {
            foreach (string of in s_bytes)
            {
                foreach (string registers in (string[])["v1.16b", "v1.16b, v2.16b", "v1.16b, v2.16b, v3.16b", "v1.16b, v2.16b, v3.16b, v4.16b"])
                {
                    // (most random bytes are numbers of no byte there)
                    yield return $"{op} v0.{of}, {{{registers}}}, v5.{of}";
                    yield return $"movi v16.16b, #0x47; and v5.16b, v5.16b, v16.16b; {op} v0.{of}, {{{registers}}}, v5.{of}";
                }
            }

            yield return $"mov v31.16b, v7.16b; movi v16.16b, #0x1f; and v5.16b, v5.16b, v16.16b; {op} v0.16b, {{v31.16b, v0.16b}}, v5.16b";
            yield return $"movi v0.8b, #5; {op} v0.8b, {{v1.16b}}, v0.8b";
        }

        yield return "movi v16.16b, #0x0f; and v5.16b, v5.16b, v16.16b; tbl v1.16b, {v1.16b}, v5.16b; tbl v1.16b, {v1.16b}, v5.16b";
    }

    /// <summary>Some that are together in libraries.</summary>
    private static IEnumerable<string> Together()
    {
        // A filter with rounding, and one with elements of a register
        yield return "uaddl v16.8h, v0.8b, v3.8b; uaddl v17.8h, v1.8b, v2.8b; movi v18.8h, #20; mul v17.8h, v17.8h, v18.8h; sub v16.8h, v16.8h, v17.8h; sqrshrun v0.8b, v16.8h, #5";
        yield return "smull v16.4s, v1.4h, v0.h[0]; smlal v16.4s, v2.4h, v0.h[1]; smlal v16.4s, v3.4h, v0.h[2]; smlal v16.4s, v4.4h, v0.h[3]; sqrshrn v1.4h, v16.4s, #7; "
            + "smull2 v17.4s, v1.8h, v0.h[4]; smlal2 v17.4s, v2.8h, v0.h[5]; sqrshrn2 v1.8h, v17.4s, #7";
        // The sum of absolute differences
        yield return "uabdl v16.8h, v0.8b, v1.8b; uabal2 v16.8h, v0.16b, v1.16b; uabal v16.8h, v2.8b, v3.8b; uaddlv s0, v16.8h; fmov w0, s0";
        yield return "uabd v16.16b, v0.16b, v1.16b; uaddlp v16.8h, v16.16b; uadalp v16.8h, v2.16b; addv h0, v16.8h; umov w0, v0.h[0]";
        // A carry between halves, and a product of 64 bits by parts
        yield return "xtn v16.2s, v1.2d; shrn v17.2s, v1.2d, #32; xtn v18.2s, v2.2d; umull v0.2d, v16.2s, v18.2s; umlal v0.2d, v17.2s, v18.2s; usra v3.2d, v0.2d, #26; shl v4.2d, v0.2d, #38";
        // Rotations
        yield return "shl v16.4s, v1.4s, #7; sri v16.4s, v1.4s, #25; eor v0.16b, v0.16b, v16.16b; ushr v17.2d, v2.2d, #63; sli v17.2d, v2.2d, #1";
        // Which byte is the first that is the same
        yield return "cmeq v16.16b, v1.16b, v2.16b; shrn v16.8b, v16.8h, #4; fmov x0, d16; rbit x0, x0; clz x0, x0; lsr x0, x0, #2";
        // Each half of a vector by itself
        yield return "sqxtn v0.4h, v1.4s; sqxtn2 v0.8h, v2.4s; sqxtun v0.8b, v0.8h; uqxtn2 v0.16b, v3.8h";
        yield return "ushll v16.8h, v1.8b, #0; ushll2 v17.8h, v1.16b, #0; mla v16.8h, v17.8h, v2.h[2]; uqshrn v0.8b, v16.8h, #6";
    }
}
