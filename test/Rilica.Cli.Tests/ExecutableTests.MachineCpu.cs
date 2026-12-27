using System.Runtime.Intrinsics.X86;
using Rilica.TestSupport;
using Arm = System.Runtime.Intrinsics.Arm;

namespace Rilica.Cli.Tests;

/// <remarks>
/// What a program finds of the processor's instructions for ciphers: a setting of its process, so each is a program that
/// runs by itself.
/// </remarks>
public sealed partial class ExecutableTests
{
    private const string CiphersInAssembly =
        """
            .arch armv8-a+crypto
            .globl try_aes, try_pmull, try_sha1, try_sha256, deep, join, perhaps, loop
        try_aes:
            aese v0.16b, v0.16b
            ret
        try_pmull:
            pmull v0.1q, v0.1d, v0.1d
            ret
        try_sha1:
            sha1h s0, s0
            ret
        try_sha256:
            sha256su0 v0.4s, v0.4s
            ret
        // (what handles the signal calls machine code that uses the stack, below what this has there)
        deep:
            stp x29, x30, [sp, #-32]!
            str x0, [sp, #16]
            sha1h s0, s0
            ldr x0, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        perhaps:
            cbz w0, 1f
            aese v0.16b, v0.16b
            mov w0, #2
        1:  add w0, w0, #1
            ret
        // (one of the ways to the last instruction has had one before)
        join:
            cbz w0, 1f
            aese v0.16b, v0.16b
        1:  aese v1.16b, v1.16b
            ret
        loop:
            movi v0.16b, #0
            dup v1.4s, w0
        1:  aese v0.16b, v1.16b
            aesmc v0.16b, v0.16b
            subs w0, w0, #1
            b.ne 1b
            umov w0, v0.s[0]
            ret
        """;

    // As OpenSSL looks where getauxval says nothing, and where it does
    private const string Probes =
        """
        #include <setjmp.h>
        #include <signal.h>
        #include <stdio.h>
        #include <sys/auxv.h>
        void try_aes(void), try_pmull(void), try_sha1(void), try_sha256(void), deep(long), join(int);
        int perhaps(int), loop(int);
        static sigjmp_buf back;
        static volatile int code;
        static void handle(int number, siginfo_t *info, void *context) { code = info->si_code; siglongjmp(back, number); }
        static int has(void (*instruction)(void)) { if (sigsetjmp(back, 1)) return 0; instruction(); return 1; }
        int main(void)
        {
            struct sigaction action = { .sa_sigaction = handle, .sa_flags = SA_SIGINFO };
            unsigned long is = getauxval(AT_HWCAP);
            sigaction(SIGILL, &action, 0);
            printf("hwcap %d%d%d%d", is >> 3 & 1, is >> 4 & 1, is >> 5 & 1, is >> 6 & 1);
            printf(" found %d%d%d%d", has(try_aes), has(try_pmull), has(try_sha1), has(try_sha256));
            printf(" code %d", code);
            printf(" others %d%d%d %d", is & 1, is >> 1 & 1, is >> 7 & 1, getauxval(AT_HWCAP2) == 1 << 13);
            printf(" without %d", perhaps(0));
            if (!sigsetjmp(back, 1)) { deep(3); printf(" deep"); }
            if (!sigsetjmp(back, 1)) { join(0); printf(" join"); }
            if (!sigsetjmp(back, 1)) printf(" loop %08x", loop(3));
        }
        """;

    [Theory]
    [InlineData("+crypto", "hwcap 1111 found 1111 code 0 others 111 1 without 1 deep join loop 3062c2b7")]
    [InlineData("-crypto", "hwcap 0000 found 0000 code 1 others 111 1 without 1")]
    [InlineData("-crypto", "hwcap 0000 found 0000 code 1 others 111 1 without 1", "--address-model", "isolated")]
    [InlineData("-crypto,+aes", "hwcap 1100 found 1100 code 1 others 111 1 without 1 join loop 3062c2b7")]
    [InlineData("+sha2,-aes", "hwcap 0011 found 0011 code 1 others 111 1 without 1 deep", "--address-model", "isolated")]
    public void AProgramFindsTheInstructionsForCiphersThatItIsToFind(string setting, string expected, params string[] options)
    {
        Assert.Equal(0, CompileWithAssembly(["--executable", $"--machine-cpu={setting}", .. options]));
        Assert.Equal((0, expected, ""), Run());
    }

    [Fact]
    public void WithoutASettingAProgramFindsWhatThisProcessorHas()
    {
        string aes = (Aes.IsSupported && Pclmulqdq.IsSupported) || Arm.Aes.IsSupported ? "11" : "00", sha2 = Arm.Sha1.IsSupported && Arm.Sha256.IsSupported ? "11" : "00";
        Assert.Equal(0, CompileWithAssembly(["--executable"]));
        Assert.StartsWith($"hwcap {aes}{sha2} found {aes}{sha2} ", Run().Output, StringComparison.Ordinal);
    }

    // (one that has asked for some signal has musl look for a handler of this one)
    [Theory]
    [InlineData("")]
    [InlineData("signal(SIGUSR1, SIG_IGN);")]
    public void AProgramThatDoesNotAskIsToldWhatItWouldNeed(string before)
    {
        string source = "#include <signal.h>\n#include <stdio.h>\nvoid try_sha1(void); int main(void) { " + before + " puts(\"before\"); fflush(stdout); try_sha1(); puts(\"after\"); }";
        Assert.Equal(0, CompileWithAssembly(["--executable", "--machine-cpu=-sha2"], source));
        var (code, output, error) = Run();
        Assert.NotEqual(0, code);
        Assert.Equal("before", output.Trim());
        Assert.Contains("Rilica.MachineCpu", error);
    }

    [Theory]
    [InlineData("--executable", "--machine-cpu=aes")]
    [InlineData("--executable", "--machine-cpu=+aes,+sm4")]
    [InlineData("--machine-cpu=+aes")]
    public void OtherSettingsAreRefused(params string[] options) => Assert.Equal(2, CompileWithAssembly(options));

    private int CompileWithAssembly(string[] options, string source = Probes, string assembly = CiphersInAssembly)
    {
        File.WriteAllBytes(At("assembly.o"), Clang.Assemble(assembly, Clang.TripleAArch64));
        return Compile(Library.Musl, source, [At("assembly.o"), "--machine-code", "lift", .. options]);
    }
}
