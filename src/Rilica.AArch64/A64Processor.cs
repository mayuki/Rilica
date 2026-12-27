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

    /// <summary>Whether the word is an instruction, and one that the processor has.</summary>
    public static bool Has(A64Instruction instruction) =>
        instruction.Encoding is not (A64Encoding.None or A64Encoding.UDF_only_perm_undef) && instruction.Requirement.IsMetBy(Features) && !IsRandomNumber(instruction);

    /// <summary>The features that an instruction needs, for messages.</summary>
    public static string RequirementOf(A64Instruction instruction) => IsRandomNumber(instruction) ? "RNG" : instruction.Requirement.ToString()!;

    // Reads a random number (rndr, or rndrrs, which is one of the same quality without others before it): an instruction that
    // every processor has, of a register that is there with a feature only
    private static bool IsRandomNumber(A64Instruction instruction) =>
        instruction.Encoding == A64Encoding.MRS_RS_systemmove && instruction is { o0: 1, op1: 3, CRn: 2, CRm: 4, op2: 0 or 1 };
}
