using System.Collections.Frozen;

namespace Rilica.AArch64.Tests;

/// <summary>The decoder against LLVM's disassembler, which has its table from elsewhere.</summary>
public sealed class DecoderTests
{
    /// <summary>
    /// The features for which the table is to know the values that are reserved (<c>omitted.txt</c>): those of the
    /// processor that Rilica presents to a program, or may present.
    /// </summary>
    private static readonly HashSet<A64Feature> s_presented =
    [
        A64Feature.FP, A64Feature.AdvSIMD, A64Feature.CRC32, A64Feature.LSE, A64Feature.RDM, A64Feature.DotProd,
        A64Feature.I8MM, A64Feature.FP16, A64Feature.AES, A64Feature.PMULL, A64Feature.SHA1, A64Feature.SHA256,
    ];

    /// <summary>The names that LLVM prints in place of an instruction's own, with the instructions that they are of.</summary>
    private static readonly FrozenDictionary<string, string[]> s_aliases = new Dictionary<string, string[]>
    {
        ["cmp"] = ["subs"],
        ["cmn"] = ["adds"],
        ["neg"] = ["sub"],
        ["negs"] = ["subs"],
        ["ngc"] = ["sbc"],
        ["ngcs"] = ["sbcs"],
        ["tst"] = ["ands"],
        ["mov"] = ["add", "orr", "movz", "movn", "dup", "ins", "umov", "and", "cpy", "dupm", "fcpy", "sel", "mova"],
        ["movs"] = ["ands", "orrs"],
        ["fmov"] = ["fdup", "fcpy", "cpy", "dup"],
        ["mvn"] = ["orn", "not"],
        ["not"] = ["eor"],
        ["nots"] = ["eors"],
        ["asr"] = ["asrv", "sbfm"],
        ["lsl"] = ["lslv", "ubfm"],
        ["lsr"] = ["lsrv", "ubfm"],
        ["ror"] = ["rorv", "extr"],
        ["bfc"] = ["bfm"],
        ["bfi"] = ["bfm"],
        ["bfxil"] = ["bfm"],
        ["sbfiz"] = ["sbfm"],
        ["sbfx"] = ["sbfm"],
        ["sxtb"] = ["sbfm"],
        ["sxth"] = ["sbfm"],
        ["sxtw"] = ["sbfm"],
        ["ubfiz"] = ["ubfm"],
        ["ubfx"] = ["ubfm"],
        ["uxtb"] = ["ubfm"],
        ["uxth"] = ["ubfm"],
        ["mul"] = ["madd"],
        ["mneg"] = ["msub"],
        ["smull"] = ["smaddl"],
        ["smnegl"] = ["smsubl"],
        ["umull"] = ["umaddl"],
        ["umnegl"] = ["umsubl"],
        ["cinc"] = ["csinc"],
        ["cset"] = ["csinc"],
        ["cinv"] = ["csinv"],
        ["csetm"] = ["csinv"],
        ["cneg"] = ["csneg"],
        ["dfb"] = ["dsb"],
        ["ssbb"] = ["dsb"],
        ["pssbb"] = ["dsb"],
        ["smstart"] = ["msr"],
        ["smstop"] = ["msr"],
        ["bfmlalb"] = ["bfmlal"],
        ["bfmlalt"] = ["bfmlal"],
    }.ToFrozenDictionary();

    /// <summary>The names that LLVM gives <c>sys</c>, <c>sysl</c> and <c>sysp</c> with certain operands.</summary>
    private static readonly FrozenSet<string> s_systemOperations =
        FrozenSet.Create("at", "cfp", "cosp", "cpp", "dc", "dvp", "gcspopcx", "gcspopm", "gcspopx", "gcspushm", "gcspushx", "gcsss1", "gcsss2", "gic", "gicr", "gsb", "ic", "mlbi", "plbi", "tlbi", "tlbip", "trcit", "brb", "apas");

    private static bool IsNameOf(string llvm, A64Instruction instruction)
    {
        string own = instruction.Mnemonic;
        return llvm == own ||
            // The half of a vector that an instruction works on
            llvm == own + "2" ||
            // A condition
            own is "b" or "bc" && llvm.StartsWith(own + ".", StringComparison.Ordinal) ||
            // An atomic operation whose result goes nowhere
            llvm.StartsWith("st", StringComparison.Ordinal) && own == string.Concat("ld", llvm.AsSpan(2)) ||
            own is "sys" or "sysl" or "sysp" && s_systemOperations.Contains(llvm) ||
            s_aliases.TryGetValue(llvm, out string[]? names) && names.Contains(own);
    }

    /// <summary>
    /// True for loads and stores whose registers are one another. What those do is open ("constrained unpredictable"),
    /// for which LLVM has them as no instruction. The table has them: that is no value of a field.
    /// </summary>
    private static bool HasRepeatedRegisters(A64Instruction instruction)
    {
        uint first = instruction.Word & 31, address = (instruction.Word >> 5) & 31, second = (instruction.Word >> 10) & 31;
        return instruction.Mnemonic switch
        {
            "ldp" or "ldnp" or "ldpsw" or "ldxp" or "ldaxp" or "stp" => first == second || first == address || second == address,
            "ldr" or "ldrb" or "ldrh" or "ldrsb" or "ldrsh" or "ldrsw" or "ldtr" or "ldtrb" or "ldtrh" or "ldtrsb" or "ldtrsh" or "ldtrsw" => first == address,
            _ => false,
        };
    }

    /// <summary>
    /// True for words that LLVM reads as instructions and that are none: it does not look at bits that these have to have
    /// all ones or all zeros, nor at the first of the numbers of a system register, of which 2 and 3 are registers.
    /// </summary>
    private static bool IsLessStrict(string llvm, uint word) => llvm switch
    {
        "stxr" or "stxrb" or "stxrh" or "stlxr" or "stlxrb" or "stlxrh" or "fcmp" or "fcmpe" => true,
        "mrs" or "msr" or "mrrs" or "msrr" => (word & (1 << 20)) == 0,
        _ => false,
    };

    /// <summary>True for the hints, of which new ones get names that LLVM does not have yet.</summary>
    private static bool IsHint(uint word) => (word & 0xFFFFF01F) == 0xD503201F;

    private static void AssertAgreesWithLlvm(uint[] words)
    {
        string?[] expected = LlvmDisassembler.MnemonicsOf(words);
        var differences = new Dictionary<(A64Encoding, string?), (int Count, A64Instruction First)>();
        for (int i = 0; i < words.Length; i++)
        {
            var instruction = new A64Instruction(words[i]);
            string? llvm = expected[i];
            bool agrees = (instruction.Encoding, llvm) switch
            {
                (A64Encoding.None, null) => true,
                (A64Encoding.None or A64Encoding.HINTE_extendedhint, not null) => IsLessStrict(llvm, words[i]),
                (_, null) => !instruction.Requirement.IsMetBy(s_presented) || HasRepeatedRegisters(instruction),
                _ => IsNameOf(llvm, instruction) || IsHint(words[i]),
            };
            if (!agrees)
            {
                var (count, first) = differences.GetValueOrDefault((instruction.Encoding, llvm), (0, instruction));
                differences[(instruction.Encoding, llvm)] = (count + 1, first);
            }
        }

        Assert.True(differences.Count == 0, "LLVM reads otherwise:\n" + string.Join(
            '\n', differences.Select(static d => $"{d.Value.First} is {d.Key.Item2 ?? "no instruction"} for it, and {d.Value.Count - 1} more words")));
    }

    [Fact]
    public void ReadsTheWordsOfEveryEncodingAsLlvmDoes()
    {
        const int wordsOfEach = 1000;
        var random = new Random(1);
        var words = new List<uint>(A64Table.Count * wordsOfEach);
        for (int i = 1; i <= A64Table.Count; i++)
        {
            var (mask, value) = A64Table.FixedBitsOf((A64Encoding)i);
            for (int n = 0; n < wordsOfEach; n++)
            {
                words.Add(value | ((uint)random.NextInt64(1L << 32) & ~mask));
            }
        }

        AssertAgreesWithLlvm([.. words]);
    }

    [Fact]
    public void ReadsAnyWordAsLlvmDoes()
    {
        var random = new Random(2);
        var words = new uint[2_000_000];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = (uint)random.NextInt64(1L << 32);
        }

        AssertAgreesWithLlvm(words);
    }

    [Fact]
    public void GivesTheFieldsOfAnInstruction()
    {
        // add x1, x2, w3, uxtb #4
        var add = new A64Instruction(0x8B231041);
        Assert.Equal(A64Encoding.ADD_64_addsub_ext, add.Encoding);
        Assert.Equal((1u, 2u, 3u, 0u, 4u), (add.Rd, add.Rn, add.Rm, add.option, add.imm3));

        // fmla v0.4s, v1.4s, v31.s[3], where the number of the register has four bits and the fifth is M
        var multiply = new A64Instruction(0x4FBF1820);
        Assert.Equal(A64Encoding.FMLA_asimdelem_R_SD, multiply.Encoding);
        Assert.Equal((0u, 1u, 15u, 1u, 1u, 1u), (multiply.Rd, multiply.Rn, multiply.Rm, multiply.M, multiply.H, multiply.L));

        // A field with a name is there where the encoding leaves no choice of it
        Assert.Equal(1u, add.sf);
    }

    [Fact]
    public void RefusesAFieldThatTheInstructionDoesNotHave()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new A64Instruction(0x8B231041).imm26);
        Assert.Equal("ADD_64_addsub_ext has no field imm26", error.Message);
        Assert.Throws<InvalidOperationException>(() => new A64Instruction(0).Rd);
    }

    [Theory]
    [InlineData(0x8B020020, "")] // add x0, x1, x2
    [InlineData(0x4E284820, "AES")] // aese v0.16b, v1.16b
    [InlineData(0x0E22E020, "AdvSIMD")] // pmull v0.8h, v1.8b, v2.8b
    [InlineData(0x0EE2E020, "AdvSIMD and PMULL")] // pmull v0.1q, v1.1d, v2.1d
    [InlineData(0x4F3FE420, "AdvSIMD")] // scvtf v0.4s, v1.4s, #1
    [InlineData(0x4F1FE420, "AdvSIMD and FP16")] // scvtf v0.8h, v1.8h, #1
    [InlineData(0x04A20020, "SVE or SME")] // add z0.s, z1.s, z2.s
    [InlineData(0xD503233F, "")] // paciasp, a hint: a processor without the feature does nothing for it
    [InlineData(0xF8A24838, "")] // rprfm #0, x2, [x1], one of prfm's
    [InlineData(0xD503477F, "SME")] // smstart
    [InlineData(0xD503467F, "SME")] // smstop
    [InlineData(0xD503415F, "DIT")] // msr dit, #1
    [InlineData(0xD503413F, "SSBS")] // msr ssbs, #1
    [InlineData(0xD503419F, "MTE")] // msr tco, #1
    [InlineData(0xD50341DF, "")] // msr daifset, #1
    public void SaysWhatAProcessorHasToHave(uint word, string expected) =>
        Assert.Equal(expected, new A64Instruction(word).Requirement.ToString());

    /// <summary>LLVM names a hint as the assembly does, so it does not tell one that has a name of its own from "hint".</summary>
    [Theory]
    [InlineData(0xD503201F, A64Encoding.NOP_HI_hints)]
    [InlineData(0xD503203F, A64Encoding.YIELD_HI_hints)]
    [InlineData(0xD503205F, A64Encoding.WFE_HI_hints)]
    [InlineData(0xD503245F, A64Encoding.BTI_HB_hints)] // bti c
    [InlineData(0xD5032FFF, A64Encoding.HINT_HM_hints)] // hint #127
    public void KnowsTheHintsThatHaveNames(uint word, A64Encoding expected) => Assert.Equal(expected, new A64Instruction(word).Encoding);

    [Fact]
    public void ARequirementIsMetByAnyOfItsAlternatives()
    {
        var scalable = new A64Instruction(0x04A20020).Requirement;
        Assert.True(scalable.IsMetBy(new HashSet<A64Feature> { A64Feature.SVE }));
        Assert.True(scalable.IsMetBy(new HashSet<A64Feature> { A64Feature.SME }));
        Assert.False(scalable.IsMetBy(s_presented));

        var wideProduct = new A64Instruction(0x0EE2E020).Requirement;
        Assert.True(wideProduct.IsMetBy(s_presented));
        Assert.False(wideProduct.IsMetBy(new HashSet<A64Feature> { A64Feature.AdvSIMD }));

        Assert.True(A64Requirement.None.IsMetBy(new HashSet<A64Feature>()));
    }
}
