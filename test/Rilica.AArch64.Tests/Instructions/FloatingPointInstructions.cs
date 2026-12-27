namespace Rilica.AArch64.Tests.Instructions;

/// <summary>
/// Pieces of assembly that compute with floating point (<see cref="InstructionProgram"/>, in a group whose vectors are filled
/// with such numbers).
/// </summary>
internal static class FloatingPointInstructions
{
    private static readonly string[] s_vectors = ["4h", "8h", "2s", "4s", "2d"];

    private static readonly string[] s_conditions = ["eq", "ne", "hs", "lo", "mi", "pl", "vs", "vc", "hi", "ls", "ge", "lt", "gt", "le"];

    private static readonly (string Text, PointsOfPiece Points)[] s_pieces =
    [
        .. OfOne(), .. OfTwo(), .. OfThree(), .. Constants(), .. Comparisons(), .. OtherWidths(), .. WithIntegers(), .. WithElement(), .. OfAllElements(), .. Together(),
    ];

    public static IReadOnlyList<string> All { get; } = [.. s_pieces.Select(static piece => piece.Text)];

    public static IReadOnlyList<PointsOfPiece> Points { get; } = [.. s_pieces.Select(static piece => piece.Points)];

    private static int SizeOf(char element) => element switch { 'h' => 2, 's' => 4, _ => 8 };

    /// <summary>A piece whose numbers all are of one size.</summary>
    private static (string, PointsOfPiece) Of(char element, string text) => (text, new(SizeOf(element), SizeOf(element), text.Contains("nm", StringComparison.Ordinal)));

    /// <summary>A piece of whose result every bit counts.</summary>
    private static (string, PointsOfPiece) Exactly(char element, string text) => (text, new(SizeOf(element), 0));

    /// <summary>The operands of an instruction for one number and for each vector, as <c>d0, d1, d2</c>.</summary>
    private static IEnumerable<(char Element, string Text)> Operands(string op, int count, bool hasVectors = true)
    {
        foreach (char number in "hsd")
        {
            yield return (number, $"{op} {string.Join(", ", Enumerable.Range(0, count).Select(i => $"{number}{i}"))}");
        }

        foreach (string of in hasVectors ? s_vectors : [])
        {
            yield return (of[^1], $"{op} {string.Join(", ", Enumerable.Range(0, count).Select(i => $"v{i}.{of}"))}");
        }
    }

    private static IEnumerable<(string, PointsOfPiece)> OfOne()
    {
        foreach (string op in (string[])["fabs", "fneg"])
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                yield return Exactly(element, text);
            }
        }

        foreach (var (element, text) in Operands("fmov", 2, hasVectors: false))
        {
            yield return Exactly(element, text);
        }

        foreach (string op in (string[])["fsqrt", "frintn", "frinta", "frintm", "frintp", "frintz", "frintx", "frinti", "frecpe", "frsqrte"])
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                yield return Of(element, text);
            }
        }

        foreach (var (element, text) in Operands("frecpx", 2, hasVectors: false))
        {
            yield return Of(element, text);
        }

        yield return Of('d', "fsqrt d0, d0");
        yield return Of('s', "frintz v0.4s, v0.4s");
        yield return Exactly('d', "fneg v0.2d, v0.2d");
    }

    private static IEnumerable<(string, PointsOfPiece)> OfTwo()
    {
        foreach (string op in (string[])["fadd", "fsub", "fmul", "fdiv", "fmax", "fmin", "fmaxnm", "fminnm", "fmulx", "fabd", "frecps", "frsqrts"])
        {
            foreach (var (element, text) in Operands(op, 3))
            {
                yield return Of(element, text);
            }

            yield return Of('d', $"{op} d0, d0, d0");
            yield return Of('s', $"{op} v0.4s, v1.4s, v0.4s");
        }

        foreach (var (element, text) in Operands("fnmul", 3, hasVectors: false))
        {
            yield return Of(element, text);
        }

        foreach (string op in (string[])["faddp", "fmaxp", "fminp", "fmaxnmp", "fminnmp"])
        {
            foreach (string of in s_vectors)
            {
                yield return Of(of[^1], $"{op} v0.{of}, v1.{of}, v2.{of}");
            }

            yield return Of('s', $"{op} v0.4s, v0.4s, v0.4s");
        }
    }

    private static IEnumerable<(string, PointsOfPiece)> OfThree()
    {
        foreach (string op in (string[])["fmadd", "fmsub", "fnmadd", "fnmsub"])
        {
            foreach (var (element, text) in Operands(op, 4, hasVectors: false))
            {
                yield return Of(element, text);
            }

            yield return Of('d', $"{op} d0, d0, d1, d0");
        }

        foreach (string op in (string[])["fmla", "fmls"])
        {
            foreach (string of in s_vectors)
            {
                yield return Of(of[^1], $"{op} v0.{of}, v1.{of}, v2.{of}");
            }

            yield return Of('s', $"{op} v0.4s, v0.4s, v0.4s");
        }
    }

    private static IEnumerable<(string, PointsOfPiece)> Constants()
    {
        foreach (string number in (string[])["1.0", "-1.0", "2.0", "31.0", "0.125", "-0.1328125", "1.9375", "-19.0"])
        {
            foreach (char element in "hsd")
            {
                yield return Exactly(element, $"fmov {element}0, #{number}");
            }

            yield return Exactly('s', $"fmov v0.4s, #{number}; fmov v1.2d, #{number}; fmov v2.8h, #{number}");
        }

        // What is computed of numbers that are known
        yield return Of('d', "fmov d2, #0.5; fmul d0, d1, d2");
        yield return Of('s', "movi v2.4s, #0; fsub v0.4s, v2.4s, v1.4s");
        yield return Of('s', "fmov v2.4s, #1.0; fdiv v0.4s, v2.4s, v1.4s");
        yield return Of('d', "fmov d2, xzr; fadd d0, d1, d2; fsub d3, d2, d1");
        yield return Of('s', "movz w9, #0x4049, lsl #16; movk w9, #0x0fdb; fmov s2, w9; fmul s0, s1, s2");
        yield return Exactly('s', "movi d0, #0; fmov s1, #-2.0; fneg s2, s1; fabs s3, s1; fmov w0, s2");

        // (a constant that is no number)
        yield return Exactly('s', "mvni v2.4s, #0x80, lsl #24; fmov s0, s2; fneg s1, s2");
    }

    private static IEnumerable<(string, PointsOfPiece)> Comparisons()
    {
        foreach (string op in (string[])["fcmeq", "fcmge", "fcmgt", "facge", "facgt"])
        {
            foreach (var (element, text) in Operands(op, 3))
            {
                yield return Exactly(element, text);
            }
        }

        foreach (string op in (string[])["fcmeq", "fcmge", "fcmgt", "fcmle", "fcmlt"])
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                yield return Exactly(element, $"{text}, #0.0");
            }
        }

        foreach (char of in "hsd")
        {
            foreach (string op in (string[])["fcmp", "fcmpe"])
            {
                yield return Exactly(of, $"{op} {of}1, {of}2");
                yield return Exactly(of, $"{op} {of}1, #0.0");
            }

            // Every condition: as a number, for a choice and for a branch
            yield return Exactly(of, $"fcmp {of}1, {of}2; {string.Join("; ", s_conditions[..7].Select(static (condition, i) => $"cset x{i}, {condition}"))}");
            yield return Exactly(of, $"fcmp {of}1, {of}2; {string.Join("; ", s_conditions[7..].Select(static (condition, i) => $"cset x{i}, {condition}"))}");
            foreach (string condition in s_conditions)
            {
                yield return Exactly(of, $"fcsel {of}0, {of}1, {of}2, {condition}");
                yield return Exactly(of, $"fcmp {of}1, {of}2; fcsel {of}0, {of}1, {of}2, {condition}");
                yield return Exactly(of, $"fcmpe {of}1, #0.0; b.{condition} 1f; mov x0, #1; 1:");
                yield return Exactly(of, $"fccmp {of}1, {of}2, #5, {condition}");
                yield return Exactly(of, $"fcmp {of}1, {of}2; fccmp {of}2, {of}3, #0, {condition}; cset x0, gt; cset x1, ls");
                yield return Exactly(of, $"cmp x1, x2; fccmpe {of}1, {of}2, #10, {condition}; csel x0, x1, x2, lt");
            }
        }

        // Flags that are asked for one by one, and after a function of integers has them
        yield return Exactly('d', "fcmp d1, d2; mrs x0, nzcv; adc x1, x1, x2");
        yield return Exactly('d', "fcmp d1, d2; ccmp x1, x2, #4, mi; cset x0, le");
        yield return Exactly('d', "fcmp d1, d2; b.mi 1f; fcmp d2, d3; 1: cset x0, vs; cset x1, hi");
    }

    private static IEnumerable<(string, PointsOfPiece)> OtherWidths()
    {
        foreach (char from in "hsd")
        {
            foreach (char to in "hsd".Where(to => to != from))
            {
                yield return ($"fcvt {to}0, {from}1", new(SizeOf(from), SizeOf(to)));
            }
        }

        foreach (var (narrow, half, wide) in ((string, string, string)[])[("4h", "8h", "4s"), ("2s", "4s", "2d")])
        {
            int from = SizeOf(narrow[^1]), to = SizeOf(wide[^1]);
            yield return ($"fcvtl v0.{wide}, v1.{narrow}", new(from, to));
            yield return ($"fcvtl2 v0.{wide}, v1.{half}", new(from, to));
            yield return ($"fcvtl2 v0.{wide}, v0.{half}", new(from, to));
            yield return ($"fcvtn v0.{narrow}, v1.{wide}", new(to, from));
            yield return ($"fcvtn2 v0.{half}, v1.{wide}", new(to, from));
        }

        yield return ("fcvtxn s0, d1", new(8, 4));
        yield return ("fcvtxn v0.2s, v1.2d", new(8, 4));
        yield return ("fcvtxn2 v0.4s, v1.2d", new(8, 4));
        yield return ("fcvtn v0.2s, v1.2d; fcvtn2 v0.4s, v2.2d", new(8, 4));
    }

    private static IEnumerable<(string, PointsOfPiece)> WithIntegers()
    {
        string[] toIntegers = [.. "nampz".SelectMany(static way => (string[])[$"fcvt{way}s", $"fcvt{way}u"])];
        foreach (string op in toIntegers)
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                yield return Exactly(element, text);
            }

            foreach (char of in "hsd")
            {
                yield return Exactly(of, $"{op} w0, {of}1; {op} x1, {of}2");
            }
        }

        foreach (string op in (string[])["scvtf", "ucvtf"])
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                yield return Exactly(element, text);
            }

            foreach (char of in "hsd")
            {
                yield return Exactly(of, $"{op} {of}0, w1; {op} {of}1, x2");
            }
        }

        // With digits behind the point
        foreach (string op in (string[])["scvtf", "ucvtf", "fcvtzs", "fcvtzu"])
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                int bits = SizeOf(element) * 8;
                foreach (int digits in (int[])[1, bits / 2, bits])
                {
                    // (qemu 8.2 leaves the sign of the negative ones above the 16 bits of a half, which a processor does not)
                    yield return Exactly(element, op == "fcvtzs" && text.Contains(" h", StringComparison.Ordinal) ? $"{text}, #{digits}; fmov h0, h0" : $"{text}, #{digits}");
                }
            }

            foreach (char of in "hsd")
            {
                foreach (var (register, bits) in ((char, int)[])[('w', 32), ('x', 64)])
                {
                    foreach (int digits in (int[])[1, 12, bits])
                    {
                        yield return Exactly(of, op[0] == 'f' ? $"{op} {register}0, {of}1, #{digits}" : $"{op} {of}0, {register}1, #{digits}");
                    }
                }
            }
        }

        // There and back
        yield return Exactly('d', "fcvtzs x0, d1; scvtf d0, x0; fcvtzs v1.2d, v1.2d; scvtf v1.2d, v1.2d");
        yield return Exactly('s', "fcvtzs v0.4s, v1.4s; scvtf v0.4s, v0.4s; fcvtzu s2, s2; ucvtf s2, s2");
        yield return Exactly('d', "fmov x0, d1; fmov d0, x1; fmov w1, s2; fmov s1, w2");
    }

    private static IEnumerable<(string, PointsOfPiece)> WithElement()
    {
        foreach (string op in (string[])["fmul", "fmla", "fmls", "fmulx"])
        {
            foreach (var (element, text) in Operands(op, 2))
            {
                foreach (int index in (int[])[0, (16 / SizeOf(element)) - 1])
                {
                    yield return Of(element, $"{text}, v2.{element}[{index}]");
                }
            }

            yield return Of('h', $"{op} v0.8h, v1.8h, v2.h[1]; {op} v3.8h, v1.8h, v2.h[2]; {op} v4.8h, v1.8h, v2.h[4]");
            yield return Of('s', $"{op} v0.4s, v1.4s, v2.s[1]; {op} v3.4s, v1.4s, v2.s[2]");
            yield return Of('s', $"mov v18.16b, v2.16b; {op} v0.4s, v1.4s, v18.s[1]");
        }
    }

    private static IEnumerable<(string, PointsOfPiece)> OfAllElements()
    {
        foreach (string op in (string[])["fmaxv", "fminv", "fmaxnmv", "fminnmv"])
        {
            yield return Of('h', $"{op} h0, v1.4h");
            yield return Of('h', $"{op} h0, v1.8h");
            yield return Of('s', $"{op} s0, v1.4s");
        }

        foreach (string op in (string[])["faddp", "fmaxp", "fminp", "fmaxnmp", "fminnmp"])
        {
            foreach (char of in "hsd")
            {
                yield return Of(of, $"{op} {of}0, v1.2{of}");
            }
        }
    }

    private static IEnumerable<(string, PointsOfPiece)> Together()
    {
        // From memory and back
        yield return Of('d', "stp d1, d2, [x8]; ldr d3, [x8]; ldp d4, d5, [x8]; fadd d0, d3, d5; str d0, [x8, #16]");
        yield return Of('s', "stp s1, s2, [x8]; ldr s3, [x8, #4]; ldr s4, [x8]; fmul s0, s3, s4; str s0, [x8, #8]");
        yield return Of('h', "str h1, [x8]; ldr h3, [x8]; fadd h0, h3, h2; str h0, [x8, #8]");
        yield return Of('s', "stp q1, q2, [x8]; ld1 {v16.4s, v17.4s}, [x8]; fmla v0.4s, v16.4s, v17.4s; st1 {v0.4s}, [x8]");
        yield return Of('s', "str q1, [x8]; ld1r {v16.4s}, [x8]; fmul v0.4s, v2.4s, v16.4s");

        // In loops: a number, a vector, and one of the two that a branch chooses
        yield return Of('d', "mov x9, #3; fmov d0, xzr; 1: fmadd d0, d1, d2, d0; fadd d1, d1, d2; subs x9, x9, #1; b.ne 1b");
        yield return Of('s', "mov x9, #3; movi v0.4s, #0; 1: fmla v0.4s, v1.4s, v2.4s; ext v2.16b, v2.16b, v2.16b, #4; subs x9, x9, #1; b.ne 1b; faddp v0.4s, v0.4s, v0.4s; faddp s0, v0.2s");
        yield return Of('d', "fcmp d1, d2; b.gt 1f; fmov d1, d2; 1: fmul d0, d1, d3");
        yield return Of('s', "tbz x1, #0, 1f; fadd s1, s1, s2; b 2f; 1: scvtf s1, w2; 2: fsub s0, s1, s3");

        // Numbers as integers, and the other way
        yield return Exactly('s', "fcmgt v3.4s, v1.4s, v2.4s; bsl v3.16b, v1.16b, v2.16b; and v0.16b, v3.16b, v2.16b");
        yield return Exactly('d', "fmov x9, d1; and x9, x9, #0x7fffffffffffffff; fmov d0, x9; lsr x0, x9, #52");
        yield return Of('s', "fcvtzs v3.4s, v1.4s; scvtf v4.4s, v3.4s; fsub v0.4s, v1.4s, v4.4s; shl v3.4s, v3.4s, #23; add v2.4s, v2.4s, v3.4s; fmul v0.4s, v0.4s, v2.4s");
        yield return Of('d', "ins v1.d[1], v2.d[0]; mov d3, v1.d[1]; fadd d0, d3, d1; dup v4.2d, v0.d[0]");
        yield return Of('s', "zip1 v3.4s, v1.4s, v2.4s; trn2 v4.4s, v1.4s, v2.4s; fadd v0.4s, v3.4s, v4.4s; rev64 v5.4s, v0.4s; fsub v0.4s, v0.4s, v5.4s");

        // How it is rounded can be asked for, and set to what it is
        yield return Of('d', "mrs x0, fpcr; msr fpcr, x0; msr fpsr, xzr; fadd d0, d1, d2");

        // Just above the middle of two numbers, by a bit that a double has no place for
        yield return Exactly('h', "mov x1, #1; movk x1, #0x8010, lsl #48; ucvtf h0, x1, #63; scvtf h1, x1, #63");
        yield return Exactly('s', "mov x1, #1; movk x1, #0x80, lsl #32; movk x1, #0x8000, lsl #48; ucvtf s0, x1, #63; scvtf s1, x1");
    }
}
