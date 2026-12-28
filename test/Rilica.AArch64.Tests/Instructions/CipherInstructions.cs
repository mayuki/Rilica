namespace Rilica.AArch64.Tests.Instructions;

/// <summary>Pieces of assembly with the instructions for ciphers (<see cref="InstructionProgram"/>, in a group with vectors).</summary>
internal static class CipherInstructions
{
    public static IReadOnlyList<string> All { get; } = [.. Alone(), .. Together()];

    private static IEnumerable<string> Alone()
    {
        foreach (string op in (string[])["aese", "aesd", "aesmc", "aesimc"])
        {
            yield return $"{op} v0.16b, v1.16b";
            yield return $"{op} v0.16b, v0.16b";
        }

        foreach (string op in (string[])["sha1c", "sha1p", "sha1m"])
        {
            yield return $"{op} q0, s1, v2.4s";
            yield return $"{op} q0, s0, v0.4s";
        }

        foreach (string op in (string[])["sha256h", "sha256h2"])
        {
            yield return $"{op} q0, q1, v2.4s";
            yield return $"{op} q0, q0, v0.4s";
        }

        foreach (string op in (string[])["sha1su0", "sha256su1"])
        {
            yield return $"{op} v0.4s, v1.4s, v2.4s";
            yield return $"{op} v0.4s, v0.4s, v0.4s";
        }

        foreach (string op in (string[])["sha1su1", "sha256su0"])
        {
            yield return $"{op} v0.4s, v1.4s";
            yield return $"{op} v0.4s, v0.4s";
        }

        // (one number, and the rest of the register is zero)
        yield return "sha1h s0, s1";
        yield return "sha1h s0, s0";

        yield return "pmull v0.1q, v1.1d, v2.1d";
        yield return "pmull v0.1q, v0.1d, v0.1d";
        yield return "pmull2 v0.1q, v1.2d, v2.2d";
        yield return "pmull2 v0.1q, v0.2d, v0.2d";
    }

    private static IEnumerable<string> Together()
    {
        // Whole rounds, one after the other, and what looks like one
        yield return "aese v0.16b, v1.16b; aesmc v0.16b, v0.16b; aese v0.16b, v2.16b; aesmc v0.16b, v0.16b; aese v0.16b, v3.16b; eor v0.16b, v0.16b, v1.16b";
        yield return "aesd v0.16b, v1.16b; aesimc v0.16b, v0.16b; aesd v0.16b, v2.16b; aesimc v0.16b, v0.16b; aesd v0.16b, v3.16b; eor v0.16b, v0.16b, v1.16b";
        yield return "aese v0.16b, v1.16b; aesmc v2.16b, v0.16b";
        yield return "aese v0.16b, v1.16b; aesimc v0.16b, v0.16b; aesd v0.16b, v2.16b; aesmc v0.16b, v0.16b";
        yield return "aese v0.16b, v1.16b; aesmc v0.16b, v0.16b; aese v1.16b, v0.16b; aesmc v1.16b, v1.16b";

        // Halves that are moved to where an instruction takes them
        yield return "ext v3.16b, v2.16b, v2.16b, #8; pmull v0.1q, v1.1d, v3.1d; pmull2 v3.1q, v1.2d, v3.2d; eor v0.16b, v0.16b, v3.16b";
        yield return "dup v3.2d, v1.d[1]; pmull v0.1q, v3.1d, v2.1d; mov d4, v2.d[1]; pmull v1.1q, v4.1d, v1.1d";
        yield return "movi v3.16b, #0xe1; shl v3.2d, v3.2d, #57; pmull2 v0.1q, v0.2d, v3.2d; pmull v1.1q, v1.1d, v3.1d";

        // Rounds of the hashes, as they follow each other
        yield return "sha1h s3, s0; sha1c q0, s1, v2.4s; sha1h s1, s0; sha1p q0, s3, v2.4s; sha1h s3, s0; sha1m q0, s1, v2.4s; add v3.4s, v3.4s, v1.4s";
        yield return "sha1su0 v0.4s, v1.4s, v2.4s; sha1su1 v0.4s, v3.4s; sha1su0 v1.4s, v2.4s, v3.4s; sha1su1 v1.4s, v0.4s";
        yield return "mov v3.16b, v0.16b; sha256h q0, q1, v2.4s; sha256h2 q1, q3, v2.4s; mov v3.16b, v0.16b; sha256h q0, q1, v2.4s; sha256h2 q1, q3, v2.4s";
        yield return "sha256su0 v0.4s, v1.4s; sha256su1 v0.4s, v2.4s, v3.4s; sha256su0 v1.4s, v2.4s; sha256su1 v1.4s, v3.4s, v0.4s";

        // After a branch, in a loop, and where only one of two ways has been by one
        yield return "cbz x1, 1f; aese v0.16b, v1.16b; 1: aesmc v0.16b, v0.16b; pmull v2.1q, v0.1d, v1.1d";
        yield return "mov w9, #5; 1: sha256su0 v0.4s, v1.4s; aese v1.16b, v0.16b; subs w9, w9, #1; b.ne 1b";

        // Halves that are computed before they are multiplied: of one vector or of two, of three, with what is no half of a vector, for a
        // whole register whose upper half is zero then, and before a loop
        yield return "mov d3, v1.d[1]; eor v3.8b, v3.8b, v1.8b; mov d4, v2.d[1]; eor v4.8b, v2.8b, v4.8b; pmull v0.1q, v3.1d, v4.1d; eor v1.16b, v0.16b, v3.16b";
        yield return "eor v3.8b, v1.8b, v2.8b; dup d4, v0.d[1]; eor v3.8b, v4.8b, v3.8b; pmull v5.1q, v3.1d, v2.1d; pmull v6.1q, v4.1d, v3.1d";
        yield return "ext v3.16b, v1.16b, v1.16b, #8; ext v4.16b, v0.16b, v2.16b, #8; eor v5.8b, v3.8b, v4.8b; pmull v5.1q, v5.1d, v1.1d; pmull2 v6.1q, v3.2d, v4.2d";
        yield return "ext v3.8b, v1.8b, v2.8b, #3; eor v3.8b, v3.8b, v1.8b; pmull v0.1q, v3.1d, v2.1d";
        yield return "fmov d3, x1; eor v3.8b, v3.8b, v1.8b; ldr d4, [x8, #8]; eor v4.8b, v4.8b, v1.8b; pmull v0.1q, v3.1d, v4.1d";
        yield return "eor v3.8b, v1.8b, v2.8b; and v4.8b, v1.8b, v2.8b; eor v4.8b, v4.8b, v3.8b; pmull v0.1q, v3.1d, v4.1d; pmull2 v1.1q, v3.2d, v1.2d";
        yield return "mov d3, v1.d[1]; eor v3.8b, v3.8b, v1.8b; mov w9, #3; 1: pmull v0.1q, v0.1d, v3.1d; eor v3.8b, v3.8b, v0.8b; subs w9, w9, #1; b.ne 1b";
        yield return "mov w9, #4; 1: mov d3, v0.d[1]; eor v3.8b, v3.8b, v0.8b; pmull v3.1q, v3.1d, v1.1d; ext v0.16b, v3.16b, v0.16b, #8; ins v0.d[1], v3.d[0]; subs w9, w9, #1; b.ne 1b";

        // A loop before which nothing shows
        yield return "ldr q3, [x8]; and w9, w1, #7; 1: aese v0.16b, v3.16b; aesmc v0.16b, v0.16b; ldr q3, [x8, #16]; subs w9, w9, #1; b.gt 1b; str q0, [x8]";
    }
}
