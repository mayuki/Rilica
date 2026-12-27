using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Intrinsics.X86;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using Arm = System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

/// <summary>
/// The processor of AArch64 that programs of Linux find in this process. What was machine code asks here before it uses an
/// instruction that not every processor has, and <c>getauxval(AT_HWCAP)</c> says the same: a library that finds out what
/// there is by trying it and one that asks come to one answer.
/// </summary>
/// <remarks>
/// <para>What is computed well everywhere is always there (checksums, dot products). The instructions of ciphers are there where
/// the host's processor has some for the same: a library that finds none has a faster way of its own than theirs would be
/// step by step.</para>
/// <para>The setting <see cref="SettingName"/> of the process adds and takes away: <c>+sha2</c>, <c>-aes</c>, several with
/// commas between them. (In <c>runtimeconfig.json</c> it is one of <c>configProperties</c>.) It counts from the first use on.</para>
/// </remarks>
public static class MachineCpu
{
    /// <summary>The name of the setting, as <see cref="AppContext"/> has it.</summary>
    public const string SettingName = "Rilica.MachineCpu";

    /// <summary>The names in the setting, which are those of clang's <c>-march</c>: of all ciphers together, and of each kind.</summary>
    private const string Crypto = "crypto", Aes = "aes", Sha2 = "sha2";

    // The bits of AT_HWCAP and AT_HWCAP2 (asm/hwcap.h of Linux)
    private const long
        FloatingPoint = 1 << 0, Vectors = 1 << 1, AesRounds = 1 << 3, LongPolynomials = 1 << 4, Sha1Rounds = 1 << 5, Sha256Rounds = 1 << 6,
        Checksums = 1 << 7, Atomics = 1 << 8, RoundedProducts = 1 << 12, DotProducts = 1 << 20,
        Matrices = 1 << 13;

    // (the JIT takes such a field for the constant that it is once the class is there)
    private static readonly bool
        s_hasAes = Has(Aes, X86Aes.IsSupported && Pclmulqdq.IsSupported || Arm.Aes.IsSupported),
        s_hasSha2 = Has(Sha2, Arm.Sha1.IsSupported && Arm.Sha256.IsSupported);

    /// <summary>The rounds of AES, and products of polynomials of 64 bits (<c>aese</c>, <c>pmull</c>).</summary>
    public static bool HasAes => s_hasAes;

    /// <summary>The rounds of SHA-1 and SHA-256.</summary>
    public static bool HasSha2 => s_hasSha2;

    /// <summary>What <c>AT_HWCAP</c> says.</summary>
    public static long Capabilities =>
        FloatingPoint | Vectors | Checksums | Atomics | RoundedProducts | DotProducts |
        (HasAes ? AesRounds | LongPolynomials : 0) | (HasSha2 ? Sha1Rounds | Sha256Rounds : 0);

    /// <summary>What <c>AT_HWCAP2</c> says.</summary>
    public static long MoreCapabilities => Matrices;

    /// <summary>
    /// What <c>cntvct_el0</c> has: the time since some moment, by a clock that nobody sets. Programs measure with it, and take
    /// it for something that is never the same twice.
    /// </summary>
    public static long Clock => Stopwatch.GetTimestamp();

    /// <summary>What <c>cntfrq_el0</c> has: by how much that grows in a second.</summary>
    public static long ClockFrequency => Stopwatch.Frequency;

    /// <summary>
    /// Ends a program at an instruction that this processor does not have, or at what is none. The program could have asked
    /// for the signal and has not.
    /// </summary>
    [DoesNotReturn]
    public static void Refuse() => throw new TrapException(
        $"machine code came to an instruction that is none, or that the processor which the program finds does not have. For those for ciphers the setting {SettingName} says so ('+{Crypto}' has them all); of others there was a warning when the program was compiled");

    /// <summary>
    /// What a register has by which a processor says what it is and has, as Linux answers a program that reads it: of those
    /// with <c>op0</c> 3, <c>op1</c> 0 and <c>CRn</c> 0 the one with <c>CRm</c> and <c>op2</c> in the bits of the number. It is
    /// what <see cref="Capabilities"/> says, and zero for all that is not there or not told.
    /// </summary>
    public static long Identity(int number)
    {
        // The fields are of 4 bits each, by the names that Arm's descriptions of the registers have for them
        const int mainId = 0b0000_000, multiprocessor = 0b0000_101, features = 0b0100_000, instructions = 0b0110_000, moreInstructions = 0b0110_001;
        return number switch
        {
            // midr_el1. An implementer of zero is one for software, and an architecture of 15 means that the other registers say it
            mainId => 0xF << 16,

            // mpidr_el1: which of the processors it is. It says nothing of that, and has the one bit that is always set
            multiprocessor => 1L << 31,

            // id_aa64pfr0_el1: programs (EL0) and the system (EL1) are of 64 bits only. Zero says that there are numbers of floating
            // point and vectors, and no halves, as AT_HWCAP does
            features => 1 | 1 << 4,

            // id_aa64isar0_el1: AES (2: with the products of polynomials), SHA1, SHA2, CRC32, Atomic, RDM, DP
            instructions =>
                (HasAes ? 2L << 4 : 0) | (HasSha2 ? 1L << 8 | 1L << 12 : 0) | 1L << 16 | 2L << 20 | 1L << 28 | 1L << 44,

            // id_aa64isar1_el1: I8MM
            moreInstructions => 1L << 52,
            _ => 0,
        };
    }

    /// <summary>
    /// Sets the register that says how numbers of floating point are rounded (<c>fpcr</c>). There is one way only, for which it
    /// has zero, so a program can put back what it read there and nothing else.
    /// </summary>
    public static void SetPointControl(long value)
    {
        if (value != 0)
        {
            RefusePointControl(value);
        }
    }

    [DoesNotReturn]
    private static void RefusePointControl(long value) => throw new TrapException(
        $"machine code changes how numbers of floating point are rounded (fpcr = 0x{value:x}), which can only be the usual way");

    private static bool Has(string name, bool isOfHost)
    {
        if (AppContext.GetData(SettingName) is not string setting)
        {
            return isOfHost;
        }

        string[] parts = setting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (Array.Find(parts, static part => part is not ['+' or '-', .. Crypto or Aes or Sha2]) is { } other)
        {
            throw new InvalidOperationException($"The setting {SettingName} is +{Crypto}, +{Aes}, +{Sha2} and the same with a '-', and not '{other}'.");
        }

        // (the last one counts)
        return Array.FindLast(parts, part => part[1..] == name || part[1..] == Crypto) is { } last ? last[0] == '+' : isOfHost;
    }
}
