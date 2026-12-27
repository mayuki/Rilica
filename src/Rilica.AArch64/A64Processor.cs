namespace Rilica.AArch64;

/// <summary>The processor that a program in machine code is to find: Armv8.0 and the features that are listed here.</summary>
internal static class A64Processor
{
    /// <summary>
    /// The features. Libraries have code for others too (SVE, SM4) and ask the processor before they run it, so an
    /// instruction of a feature that is not here is an illegal one when the program comes to it, and no error before. Those
    /// for ciphers are here, but whether there are any the program finds out (<see cref="Lifting.CipherInstructions"/>).
    /// </summary>
    public static IReadOnlySet<A64Feature> Features { get; } = new HashSet<A64Feature>
    {
        A64Feature.FP, A64Feature.AdvSIMD, A64Feature.CRC32, A64Feature.LSE, A64Feature.RDM, A64Feature.DotProd,
        A64Feature.I8MM, A64Feature.FP16, A64Feature.AES, A64Feature.PMULL, A64Feature.SHA1, A64Feature.SHA256,
    };

    /// <summary>
    /// The registers of the system, and the operations on it, that are there with a feature only which this processor lacks.
    /// The instructions that ask for them are for all registers, so what these need does not say it.
    /// </summary>
    private static readonly Dictionary<string, string> s_lackingRegisters = new()
    {
        ["S3_3_C2_C4_0"] = "RNG", // rndr
        ["S3_3_C2_C4_1"] = "RNG", // rndrrs
        ["S3_3_C2_C5_1"] = "GCS", // gcspr_el0
        ["S3_3_C4_C2_2"] = "SME", // svcr
        ["S3_3_C4_C2_5"] = "DIT", // dit
        ["S3_3_C4_C2_6"] = "SSBS", // ssbs
        ["S3_3_C4_C2_7"] = "MTE", // tco
        ["S3_3_C4_C4_2"] = "FPMR", // fpmr
        ["S3_3_C13_C0_5"] = "SME", // tpidr2_el0
        ["S3_3_C13_C0_7"] = "CSV2_2", // scxtnum_el0
        ["S3_3_C14_C0_5"] = "ECV", // cntpctss_el0
        ["S3_3_C14_C0_6"] = "ECV", // cntvctss_el0

        // (a counter of cycles, which Linux keeps from programs unless it is told otherwise)
        ["S3_3_C9_C13_0"] = "PMU", // pmccntr_el0
        ["S1_3_C7_C12_1"] = "DPB", // dc cvap
        ["S1_3_C7_C13_1"] = "DPB2", // dc cvadp
        ["S1_3_C7_C4_3"] = "MTE", // dc gva
        ["S1_3_C7_C4_4"] = "MTE", // dc gzva
    };

    /// <summary>
    /// What <c>dczid_el0</c> has: <c>dc zva</c> makes 2 to the power of this many words zero, which are 64 bytes, and may be
    /// used.
    /// </summary>
    public const int BlockOfZeros = 4;

    /// <summary>
    /// What <c>ctr_el0</c> has: lines of 64 bytes in all caches, and nothing that a program has to do for instructions that
    /// it wrote to be found (<c>IDC</c>, <c>DIC</c>). There are none that it could write.
    /// </summary>
    public const long CacheType = 0xB444_C004;

    /// <summary>Whether the word is an instruction, and one that the processor has.</summary>
    public static bool Has(A64Instruction instruction) =>
        instruction.Encoding is not (A64Encoding.None or A64Encoding.UDF_only_perm_undef) && instruction.Requirement.IsMetBy(Features) && FeatureOfRegister(instruction) is null;

    /// <summary>The features that an instruction needs, for messages.</summary>
    public static string RequirementOf(A64Instruction instruction) => FeatureOfRegister(instruction) ?? instruction.Requirement.ToString()!;

    /// <summary>
    /// The register of the system that an instruction moves, or the operation on it that it does, as assembly has those
    /// without a name: by its numbers.
    /// </summary>
    public static string RegisterOf(A64Instruction instruction) =>
        $"S{(instruction.Group == A64Group.systemmove ? 2 + instruction.o0 : 1)}_{instruction.op1}_C{instruction.CRn}_C{instruction.CRm}_{instruction.op2}";

    private static string? FeatureOfRegister(A64Instruction instruction) =>
        instruction.Group is A64Group.systemmove or A64Group.systeminstrs ? s_lackingRegisters.GetValueOrDefault(RegisterOf(instruction)) : null;
}
