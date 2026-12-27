namespace Rilica.AArch64.Tests.Instructions;

/// <summary>
/// Pieces of assembly that use the stack, call, and jump (<see cref="InstructionProgram"/>). The functions that they call
/// are in <see cref="Assembly"/> and <see cref="C"/>; those of C may change <c>x17</c>, by which a piece finds its way back.
/// </summary>
internal static class CallInstructions
{
    public static IReadOnlyList<string> All { get; } = [.. Stack(), .. Calls(), .. CallsOfC(), .. ThroughRegisters(), .. Jumps()];

    /// <summary>
    /// The functions of assembly that the pieces call. (The names begin with <c>L</c>, so that on macOS all are parts of one
    /// piece of code, whose branches the assembler knows.)
    /// </summary>
    public const string Assembly =
        """
            .p2align 2
        Ladd:
            add x0, x0, x1
            ret
        Ladd_with_carry:
            adcs x0, x0, x1
            ret
        Lcompare:
            cmp x1, x2
            ret
        Lchoose:
            csel x0, x1, x2, hi
            ret
        Lkeeps:
            // (keeps two registers for its caller, as C would)
            stp x4, x5, [sp, #-32]!
            stp x29, x30, [sp, #16]
            eor x4, x0, x1
            mov x5, x4
            bl Ladd
            eor x0, x0, x5, ror #7
            ldp x29, x30, [sp, #16]
            ldp x4, x5, [sp], #32
            ret
        Lbinomial:
            // As often as the numbers are large, by calls of itself
            cmp x0, #1
            b.ls 1f
            stp x30, x0, [sp, #-32]!
            sub x0, x0, #1
            bl Lbinomial
            ldr x9, [sp, #8]
            str x0, [sp, #16]
            sub x0, x9, #2
            bl Lbinomial
            ldr x9, [sp, #16]
            ldr x30, [sp], #32
            add x0, x0, x9
            ret
        1:  mov x0, #1
            ret
        Lis_even:
            cbz x0, 1f
            sub x0, x0, #1
            str x30, [sp, #-16]!
            bl Lis_odd
            ldr x30, [sp], #16
            ret
        1:  mov x0, #1
            ret
        Lis_odd:
            cbz x0, 1f
            sub x0, x0, #1
            b Lis_even
        1:  ret
        Lpush:
            stp x1, x2, [sp, #-16]!
            ret
        Lpop:
            ldp x3, x0, [sp], #16
            ret
        Labsolute:
            tbz x0, #63, 1f
            b Lnegate
        1:  ret
        Lnegate:
            negs x0, x0
            ret
        Lby_condition:
            cmp x0, x1
            b.lo Ladd
            b.eq Lnegate
            cbz x2, Lchoose
            tbnz w3, #0, Lmiddle
            ret
        Lto_middle:
            add x0, x0, #1
        Lmiddle:
            add x0, x0, #2
            ret
        Lback_by_another:
            mov x9, x30
            bl Ladd
            ret x9
        Lmany:
            // Writes all that a caller may not count on
            mov x9, #9
            mov x10, #10
            mov x11, #11
            mov x12, #12
            mov x13, #13
            mov x14, #14
            mov x15, #15
            cmp xzr, xzr
            ret

        """;

    /// <summary>The functions of C that the pieces call, with their names in assembly.</summary>
    public const string C =
        """
        u64 c_sum(u64 a, u64 b, u64 c, u64 d, u64 e, u64 f, u64 g, u64 h) __asm__("c_sum");
        __attribute__((noinline)) u64 c_sum(u64 a, u64 b, u64 c, u64 d, u64 e, u64 f, u64 g, u64 h) { return a + 3 * b + 5 * c + 7 * d + 11 * e + 13 * f + 17 * g + 19 * h; }
        u64 c_nine(u64 a, u64 b, u64 c, u64 d, u64 e, u64 f, u64 g, u64 h, u64 i, u64 j) __asm__("c_nine");
        __attribute__((noinline)) u64 c_nine(u64 a, u64 b, u64 c, u64 d, u64 e, u64 f, u64 g, u64 h, u64 i, u64 j) { return (a ^ i) + (h ^ j) * 3; }
        #ifdef __APPLE__
        /* (there the caller widens such arguments, which the assembly does not: it is written for the convention of Linux) */
        int c_narrow(int a, int b, int c, int d) __asm__("c_narrow");
        __attribute__((noinline)) int c_narrow(int a, int b, int c, int d) { return (int)((unsigned)(signed char)a + (unsigned short)b + (unsigned)c * 3u + (unsigned char)d); }
        #else
        int c_narrow(signed char a, unsigned short b, int c, unsigned char d) __asm__("c_narrow");
        __attribute__((noinline)) int c_narrow(signed char a, unsigned short b, int c, unsigned char d) { return (int)((unsigned)a + b + (unsigned)c * 3u + d); }
        #endif
        unsigned __int128 c_product(unsigned __int128 a, u64 b) __asm__("c_product");
        __attribute__((noinline)) unsigned __int128 c_product(unsigned __int128 a, u64 b) { return a * b + 1; }
        struct five { u64 of[5]; };
        struct five c_five(u64 a, u64 b) __asm__("c_five");
        __attribute__((noinline)) struct five c_five(u64 a, u64 b) { return (struct five){ { a, b, a + b, a - b, a ^ b } }; }
        void c_store(u64 *at, u64 a) __asm__("c_store");
        __attribute__((noinline)) void c_store(u64 *at, u64 a) { at[0] = a; at[1] = ~a; }

        """;

    private static IEnumerable<string> Stack()
    {
        yield return "str x1, [sp, #-16]!; ldr x0, [sp], #16";
        yield return "stp x1, x2, [sp, #-16]!; ldp x3, x4, [sp], #16";
        yield return "stp x1, x2, [sp, #-32]!; str x3, [sp, #16]; ldrb w0, [sp, #9]; ldursw x4, [sp, #6]; ldrsh x5, [sp, #22]; add sp, sp, #32";
        yield return "sub sp, sp, #64; stp x1, x2, [sp, #16]; stp w3, w4, [sp, #8]; ldp x5, x6, [sp, #8]; ldr x7, [sp, #24]; add sp, sp, #64";
        yield return "sub sp, sp, #4080; str x1, [sp, #4072]; str x2, [sp]; ldr x3, [sp, #4072]; ldr x4, [sp]; add sp, sp, #4080";
        yield return "sub sp, sp, #1, lsl #12; str x1, [sp, #2048]; ldr x3, [sp, #2048]; add sp, sp, #1, lsl #12";

        // As much as a register says, and aligned to more than calls need
        yield return "mov x9, sp; and x10, x1, #0xff0; sub sp, sp, x10; stp x2, x3, [sp, #-16]!; ldp x4, x5, [sp]; mov x11, sp; mov sp, x9; sub x0, x9, x11";
        yield return "mov x9, sp; sub x10, sp, #112; and sp, x10, #0xffffffffffffffc0; str x1, [sp, #8]; ldr x3, [sp, #8]; mov x11, sp; and x4, x11, #63; mov sp, x9; mov x0, x4";
        yield return "mov x9, sp; and w10, w1, #7; sub sp, sp, w10, uxtw #4; add x11, sp, w10, uxtw #4; cmp x9, x11; cset x3, eq; add sp, sp, w10, uxtw #4; mov x12, sp; cmp sp, x9; cset x4, eq";
        yield return "add x9, sp, #16; mov x10, sp; sub x0, x9, x10; sub x3, x10, x9";

        // A frame, and loops that put on the stack what others take off
        yield return "stp x29, x30, [sp, #-48]!; mov x29, sp; str x1, [x29, #24]; add x9, x29, #32; str x2, [x9]; ldp x3, x4, [sp, #24]; mov sp, x29; ldp x29, x30, [sp], #48";
        yield return "and x9, x1, #15; mov x10, x9; mov x0, #0; 1:; stp x10, x2, [sp, #-16]!; subs x10, x10, #1; b.ge 1b; 2:; ldp x10, x11, [sp], #16; madd x0, x0, x10, x11; subs x9, x9, #1; b.ge 2b";
        yield return "cbz x1, 1f; stp x1, x2, [sp, #-32]!; b 2f; 1:; stp x2, x3, [sp, #-32]!; 2:; ldp x4, x5, [sp], #32";
    }

    private static IEnumerable<string> Calls()
    {
        const string enter = "stp x29, x30, [sp, #-16]!; ", leave = "; ldp x29, x30, [sp], #16";
        yield return enter + "bl Ladd" + leave;
        yield return enter + "bl Ladd; bl Ladd; mov x1, x0; bl Ladd" + leave;

        // Flags go in and out, and stay where the called function does not change them
        yield return enter + "bl Ladd_with_carry" + leave;
        yield return enter + "bl Lcompare; cset x0, lo; bl Lchoose" + leave;
        yield return enter + "cmp x3, x4; bl Ladd; cinc x5, x5, lt" + leave;
        yield return enter + "adds x0, x1, x2; bl Lmany; cset x3, cs; add x4, x9, x15" + leave;

        yield return enter + "bl Lkeeps; bl Lkeeps" + leave;
        yield return enter + "and x0, x1, #15; bl Lbinomial" + leave;
        yield return enter + "and x0, x1, #63; bl Lis_even; mov x3, x0; and x0, x2, #63; bl Lis_odd" + leave;
        yield return enter + "bl Lpush; bl Lpop; mov x1, x3; bl Lpush; ldp x5, x6, [sp], #16" + leave;
        yield return enter + "mov x9, sp; bl Lpush; mov x10, sp; sub x5, x9, x10; bl Lpop; mov x10, sp; sub x6, x9, x10" + leave;
        yield return enter + "mov x0, x1; bl Labsolute" + leave;
        yield return enter + "mov x0, x2; bl Lby_condition" + leave;
        yield return enter + "mov x2, xzr; bl Lby_condition" + leave;
        yield return enter + "bl Lto_middle; bl Lmiddle" + leave;
        yield return "mov x15, x30; bl Lback_by_another; mov x30, x15";
        yield return "mov x15, x30; bl Ladd; mov x30, x15";
        yield return enter + "and x9, x1, #7; 1:; bl Ladd; eor x1, x1, x0, ror #3; subs x9, x9, #1; b.ge 1b" + leave;
        yield return enter + "cbz x1, 1f; bl Ladd; b 2f; 1:; bl Lnegate; 2:; cset x3, eq" + leave;

        // A function among the code of another
        yield return enter + "bl 7f; mov x3, x0; bl 7f; b 8f; 7:; eor x0, x0, x1; add x0, x0, #1; ret; 8:; nop" + leave;
    }

    private static IEnumerable<string> CallsOfC()
    {
        const string enter = "stp x29, x30, [sp, #-32]!; stp x17, x8, [sp, #16]; ", leave = "; ldp x17, x8, [sp, #16]; ldp x29, x30, [sp], #32";

        // (what a function of C may leave in the registers is not what a processor does)
        const string clear = "; mov x1, #0; mov x2, #0; mov x3, #0; mov x4, #0; mov x5, #0; mov x6, #0; mov x7, #0; cmp xzr, xzr";
        yield return enter + "bl c_sum" + clear + leave;
        yield return enter + "stp x2, x3, [sp, #-16]!; bl c_nine; add sp, sp, #16" + clear + leave;
        yield return enter + "bl c_narrow; mov w0, w0" + clear + leave;
        yield return enter + "bl c_product; eor x0, x0, x1, ror #1" + clear + leave;
        yield return enter + "sub sp, sp, #48; mov x8, sp; bl c_five; ldp x0, x1, [sp]; ldp x9, x10, [sp, #16]; ldr x11, [sp, #32]; add x0, x0, x1, lsl #1; eor x0, x0, x9; add x0, x0, x10, lsr #9; eor x0, x0, x11, ror #11; add sp, sp, #48" + clear + leave;
        yield return enter + "mov x0, x8; bl c_store; mov x0, #0" + clear + leave;
        yield return enter + "stp x19, x20, [sp, #-16]!; mov x19, x1; mov x20, x2; bl c_sum; mov x1, x20; mov x2, x0; mov x3, #3; mov x4, #4; mov x5, #5; mov x6, #6; mov x7, x19; bl c_sum; add x0, x0, x19; eor x0, x0, x20; ldp x19, x20, [sp], #16" + clear + leave;
    }

    private static IEnumerable<string> ThroughRegisters()
    {
        const string enter = "stp x29, x30, [sp, #-16]!; ", leave = "; ldp x29, x30, [sp], #16";
        yield return enter + "adr x9, 7f; blr x9; b 8f; 7:; sub x0, x0, x1; ret; 8:; nop" + leave;
        yield return enter + "adr x9, 6f; adr x10, 7f; cmp x1, x2; csel x9, x9, x10, lo; blr x9; b 8f; 6:; sub x0, x0, x1; ret; 7:; add x0, x0, x2; adds x3, x3, x1; ret; 8:; cset x4, cs" + leave;
        yield return "mov x15, x30; adr x30, 7f; eor x0, x0, x1; ret; 6:; mov x0, #0; 7:; mov x30, x15";
    }

    private static IEnumerable<string> Jumps()
    {
        // Distances of one, two and four bytes, in the code
        yield return "and x9, x1, #3; adr x10, 9f; ldrb w9, [x10, x9]; adr x10, 1f; add x10, x10, x9, lsl #2; br x10; 9:; .byte 0, (2f - 1f) / 4, (3f - 1f) / 4, (2f - 1f) / 4; 1:; add x0, x0, #1; b 4f; 2:; add x0, x0, #2; 3:; add x0, x0, #3; 4:; nop";
        yield return "and x9, x1, #3; adr x10, 9f; ldrh w9, [x10, x9, lsl #1]; sub x10, x10, w9, uxtw; br x10; 1:; add x0, x0, #1; 2:; add x0, x0, #2; b 4f; 3:; eor x0, x0, x2; 4:; b 5f; 9:; .hword 9b - 1b, 9b - 2b, 9b - 3b, 9b - 4b; 5:; nop";
        yield return "and w9, w1, #3; adr x10, 9f; ldrsw x9, [x10, w9, uxtw #2]; add x10, x10, x9; br x10; .p2align 2; 9:; .word 1f - 9b, 2f - 9b, 3f - 9b, 1f - 9b; 1:; add x0, x0, #1; b 4f; 2:; add x0, x0, #2; 3:; cmp x0, x2; 4:; cset x3, hi";

        // Into a loop, by what each round computes
        yield return "and x9, x1, #31; mov x10, x2; adr x11, 9f; 0:; and x12, x10, #1; ldrsw x12, [x11, x12, lsl #2]; add x12, x11, x12; br x12; .p2align 2; 9:; .word 1f - 9b, 2f - 9b; 1:; add x0, x0, x10; b 3f; 2:; eor x0, x0, x10, ror #5; 3:; ror x10, x10, #1; subs x9, x9, #1; b.ge 0b";
    }
}
