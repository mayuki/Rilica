using Rilica.Compiler;
using Rilica.Linker;
using Rilica.TestSupport;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>What functions in machine code and functions of C give each other in vector registers.</summary>
public sealed class MachineCodeVectorTests
{
    /// <summary>The types of the C of these tests.</summary>
    private const string Types =
        """
        typedef unsigned char bytes __attribute__((vector_size(16)));
        typedef u64 words __attribute__((vector_size(16)));
        typedef u32 half __attribute__((vector_size(8)));
        struct of_float { float x, y, z; };
        struct of_double { double x, y; };
        struct of_bytes { bytes of[4]; };
        struct mixed { double x; long n; };
        static bytes from(int first) { bytes b; for (int i = 0; i < 16; i++) b[i] = (unsigned char)(first + i); return b; }
        static int same(bytes a, bytes b) { words d = (words)(a ^ b); return (d[0] | d[1]) == 0; }

        """;

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ArgumentsAndResultsAreInVectorRegisters(AddressModel model) => Check(
        """
            .globl bits_of_float, bits_of_double, bits_of_short, bits_of_long, upper, joined, sums, swap_float, turn, sum_of_four, both_kinds, in_memory, none
        bits_of_float:
            fmov w0, s1
            ret
        bits_of_double:
            fmov x0, d1
            ret
        bits_of_short:
            umov w0, v1.h[0]
            ret
        bits_of_long:
            umov x0, v0.d[0]
            umov x1, v0.d[1]
            ret
        upper:
            dup d0, v0.d[1]
            ret
        joined:
            ins v0.d[1], v1.d[0]
            ret
        sums:
            // Of integers as a vector, which C has for one of 64 bits
            add v0.2s, v0.2s, v1.2s
            ret
        swap_float:
            // { x, y, z } in s0 to s2
            mov v3.16b, v0.16b
            mov v0.16b, v2.16b
            mov v2.16b, v3.16b
            ret
        turn:
            // { x, y } in d0 and d1, and a number after them
            fmov x9, d2
            fmov x10, d0
            eor x9, x9, x10
            mov v0.8b, v1.8b
            fmov d1, x9
            ret
        sum_of_four:
            add v0.16b, v0.16b, v1.16b
            add v2.16b, v2.16b, v3.16b
            add v1.16b, v0.16b, v2.16b
            ret
        both_kinds:
            // (x0, d0, x1, q1, w2)
            fmov x9, d0
            add x0, x0, x9
            add x0, x0, x1
            umov x10, v1.d[1]
            add x0, x0, x10
            add x0, x0, w2, uxtw
            ret
        in_memory:
            // A structure of both kinds is in general registers
            fmov d0, x0
            fmov d1, x1
            stp d1, d0, [x2]
            ret
        none:
            ret
        """,
        Types +
        """
        u32 bits_of_float(float, float);
        u64 bits_of_double(double, double);
        u32 bits_of_short(_Float16, _Float16);
        unsigned __int128 bits_of_long(long double);
        half upper(bytes), sums(half, half);
        bytes joined(half, half);
        struct of_float swap_float(struct of_float);
        struct of_double turn(struct of_double, double);
        struct of_bytes sum_of_four(struct of_bytes);
        long both_kinds(long, double, long, bytes, int);
        void in_memory(struct mixed, u64 *);
        float none(float);

        int check(void)
        {
            CHECK(bits_of_float(1, -2.5f) == 0xC0200000);
            CHECK(bits_of_double(1, -2.5) == 0xC004000000000000);
            CHECK(bits_of_short(1, (_Float16)-2.5f) == 0xC100);
            CHECK(bits_of_long(-2.0L) == (unsigned __int128)0xC000 << 112);
            half h = upper(from(1));
            CHECK(h[0] == 0x0C0B0A09 && h[1] == 0x100F0E0D);
            h = sums((half){ 1, 2 }, (half){ 30, 40 });
            CHECK(h[0] == 31 && h[1] == 42);
            words w = (words)joined((half){ 1, 2 }, (half){ 3, 4 });
            CHECK(w[0] == 0x200000001 && w[1] == 0x400000003);
            struct of_float f = swap_float((struct of_float){ 1.5f, 2.5f, 3.5f });
            CHECK(f.x == 3.5f && f.y == 2.5f && f.z == 1.5f);
            struct of_double d = turn((struct of_double){ 1.5, 2.5 }, 0.0);
            CHECK(d.x == 2.5 && d.y == 1.5);
            struct of_bytes b = sum_of_four((struct of_bytes){ { from(0), from(1), from(2), from(3) } });
            CHECK(same(b.of[0], from(0) + from(1)) && same(b.of[1], from(0) + from(1) + from(2) + from(3)));
            CHECK(same(b.of[2], from(2) + from(3)) && same(b.of[3], from(3)));
            words n = { 7, 100 };
            CHECK(both_kinds(1, 0.0, 10, (bytes)n, -1) == 111 + 0xFFFFFFFFL);
            u64 stored[2];
            in_memory((struct mixed){ 1.0, 5 }, stored);
            CHECK(stored[0] == 5 && stored[1] == 0x3FF0000000000000);
            CHECK(none(1.25f) == 1.25f);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ArgumentsForWhichNoVectorRegisterIsLeftAreOnTheStack(AddressModel model) => Check(
        """
            .globl after_eight, after_nine, pairs, from_memory
        after_eight:
            // A float, a double, a vector of 64 bits and one of 128, whose place is a multiple of its size
            ldr s0, [sp]
            ldr d1, [sp, #8]
            ldr d2, [sp, #16]
            ldr q3, [sp, #32]
            fmov w9, s0
            fmov x10, d1
            fmov x11, d2
            umov x12, v3.d[1]
            stp x9, x10, [x0]
            stp x11, x12, [x0, #16]
            ret
        after_nine:
            // The same, and the stack is used for more
            stp q0, q3, [sp, #-32]!
            ldr s0, [sp, #32]
            ldr q3, [sp, #64]
            fmov w9, s0
            umov x12, v3.d[1]
            stp x9, x12, [x0]
            ldp q0, q3, [sp], #32
            ret
        pairs:
            // Nothing else is done with the stack
            ldp d0, d1, [sp, #8]
            ldp s2, s3, [sp]
            stp d0, d1, [x0]
            stp s2, s3, [x0, #16]
            ret
        from_memory:
            // { x, y, z } does not fit into what is left, and none of it is in a register
            ldr s0, [sp]
            ldp s1, s2, [sp, #4]
            stp s2, s1, [x0]
            str s0, [x0, #8]
            ret
        """,
        Types +
        """
        void after_eight(u64 *, float, float, float, float, float, float, float, float, float, double, half, bytes);
        void after_nine(u64 *, float, float, float, float, float, float, float, float, float, double, half, bytes);
        void pairs(double *, long, long, long, long, long, long, long, long, double, double, double, double, double, double, double, double, double, double);
        void from_memory(float *, float, float, float, float, float, float, float, struct of_float);

        int check(void)
        {
            u64 r[4];
            after_eight(r, 1, 2, 3, 4, 5, 6, 7, 8, 1.5f, -2.5, (half){ 5, 6 }, from(0));
            CHECK((u32)r[0] == 0x3FC00000 && r[1] == 0xC004000000000000 && r[2] == 0x600000005 && r[3] == 0x0F0E0D0C0B0A0908);
            after_nine(r, 1, 2, 3, 4, 5, 6, 7, 8, 1.5f, -2.5, (half){ 5, 6 }, from(0));
            CHECK((u32)r[0] == 0x3FC00000 && r[1] == 0x0F0E0D0C0B0A0908);
            double pair[3];
            pairs(pair, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0, 0, 0, 0, 0, 9.5, 10.5);
            CHECK(pair[0] == 9.5 && pair[1] == 10.5 && ((u64 *)pair)[2] == 8);
            float f[3];
            from_memory(f, 1, 2, 3, 4, 5, 6, 7, (struct of_float){ 8, 9, 10 });
            CHECK(f[0] == 10 && f[1] == 9 && f[2] == 8);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void FunctionsInAssemblyCallEachOtherAndCByTheirVectors(AddressModel model) => Check(
        """
            .globl run, call_c, of_machine_code, kept, above_anything, high
        run:
            // run(memory): what the called ones do not change stays, and what they change comes back
            stp x29, x30, [sp, #-16]!
            ldp q0, q1, [x0]
            ldr q2, [x0, #32]
            mov v20.16b, v1.16b
            bl adds_one
            bl adds_one
            add v0.16b, v0.16b, v20.16b
            add v0.16b, v0.16b, v2.16b
            str q0, [x0, #48]
            cbz x1, 1f
            bl changes_two
        1:  str q2, [x0, #64]
            ldp x29, x30, [sp], #16
            ret
        adds_one:
            movi v3.16b, #1
            add v0.16b, v0.16b, v3.16b
            ret
        changes_two:
            cmp x1, #1
            b.eq 1f
            mov v2.d[1], x1
        1:  ret
        call_c:
            stp x29, x30, [sp, #-32]!
            str x19, [sp, #16]
            mov x19, x0
            bl of_machine_code
            ldr x19, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        of_machine_code:
            stp x29, x30, [sp, #-16]!
            // Numbers and vectors, and a result of each
            fmov v0.2s, #1.5
            fmov v1.2d, #2.5
            movi v2.16b, #3
            movi v3.8b, #4
            bl mixes
            str d0, [x19]
            // Results in several registers, for which C needs memory
            fmov v0.2s, #1.0
            bl three
            stp s0, s1, [x19, #8]
            str s2, [x19, #16]
            movi v0.16b, #7
            bl four
            stp q0, q3, [x19, #32]
            // Arguments on the stack
            sub sp, sp, #48
            fmov v0.2s, #8.0
            str s0, [sp]
            movi v1.16b, #9
            str q1, [sp, #16]
            fmov v0.2s, #1.0
            fmov v1.2s, #2.0
            fmov v2.2s, #3.0
            fmov v3.2s, #4.0
            fmov v4.2s, #5.0
            fmov v5.2s, #6.0
            fmov v6.2s, #7.0
            fmov v7.2s, #-1.0
            bl nine
            add sp, sp, #48
            str s0, [x19, #20]
            // A pointer that is of a function of C
            movi v0.16b, #20
            adrp x9, :got:four
            ldr x9, [x9, :got_lo12:four]
            blr x9
            str q2, [x19, #64]
            ldp x29, x30, [sp], #16
            ret
        kept:
            // A function of C keeps the lower halves of these
            stp x29, x30, [sp, #-48]!
            stp d8, d9, [sp, #16]
            str d15, [sp, #32]
            fmov d8, x0
            fmov d15, x1
            movi v0.16b, #7
            bl four
            fmov x0, d8
            fmov x1, d15
            sub x0, x0, x1
            ldr d15, [sp, #32]
            ldp d8, d9, [sp, #16]
            ldp x29, x30, [sp], #48
            ret
        above_anything:
            // Above whatever the caller has left in x9 there is zero, and not what was there before
            stp x29, x30, [sp, #-16]!
            movi v0.16b, #0xff
            bl upper
            fmov d0, x9
            bl upper
            ldp x29, x30, [sp], #16
            ret
        upper:
            umov x0, v0.d[1]
            ret
        high:
            // The last registers
            stp x29, x30, [sp, #-16]!
            dup v27.2d, x0
            dup v29.2d, x1
            movi v31.2d, #0
            bl changes_high
            add v0.2d, v27.2d, v29.2d
            add v0.2d, v0.2d, v31.2d
            umov x0, v0.d[1]
            ldp x29, x30, [sp], #16
            ret
        changes_high:
            add v31.2d, v31.2d, v27.2d
            add v29.2d, v29.2d, v29.2d
            ret
        """,
        Types +
        """
        void run(bytes *, long), call_c(void *), of_machine_code(void);
        long kept(long, long), above_anything(void), high(long, long);
        double mixes(float a, double b, bytes c, half d) { return a + b + c[15] + (d[1] >> 24); }
        struct of_float three(float x) { return (struct of_float){ x, x + 1, x + 2 }; }
        struct of_bytes four(bytes b) { return (struct of_bytes){ { b, b + 1, b + 2, b + 3 } }; }
        float nine(float a, float b, float c, float d, float e, float f, float g, float h, float i, bytes j) { return a + b + c + d + e + f + g + h + i * 10 + j[3] * 100; }

        int check(void)
        {
            bytes m[5] = { from(0), from(10), from(20) };
            run(m, 0);
            CHECK(same(m[3], from(0) + 2 + from(10) + from(20)) && same(m[4], from(20)));
            run(m, 1);
            CHECK(same(m[4], from(20)));
            run(m, 2);
            CHECK(((words)m[4])[0] == ((words)from(20))[0] && ((words)m[4])[1] == 2);
            union { double d[10]; float f[20]; bytes b[5]; } r;
            call_c(&r);
            CHECK(r.d[0] == 1.5 + 2.5 + 3 + 4);
            CHECK(r.f[2] == 1 && r.f[3] == 2 && r.f[4] == 3);
            CHECK(r.b[2][5] == 7 && r.b[3][5] == 10);
            CHECK(r.f[5] == 28 - 1 + 80 + 900);
            CHECK(r.b[4][15] == 22);
            CHECK(kept(50, 8) == 42);
            CHECK(above_anything() == 0);
            CHECK(high(5, 100) == 210);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(ModelsAndModes), MemberType = typeof(MachineCodeProgram))]
    public void PointersToFunctionsTakeVectorsBothWays(AddressModel model, StateMode mode) => Check(
        """
            .globl address_of_own, call_double, call_vector
        address_of_own:
            adr x0, own
            ret
        own:
            // (of which no C says what it is: d0, q1 and x0)
            fmov x9, d0
            add x9, x9, x0
            fmov d0, x9
            add v0.16b, v0.16b, v1.16b
            ret
        call_double:
            // call_double(function, number)
            stp x29, x30, [sp, #-16]!
            blr x0
            ldp x29, x30, [sp], #16
            ret
        call_vector:
            stp x29, x30, [sp, #-16]!
            blr x0
            add v0.4s, v0.4s, v1.4s
            ldp x29, x30, [sp], #16
            ret
        """,
        Types +
        """
        void *address_of_own(void);
        double call_double(void *, double);
        bytes call_vector(void *, bytes, half);
        double twice(double x) { return x * 2; }
        struct of_bytes two(bytes a, half b) { return (struct of_bytes){ { a, (bytes)(words){ ((words)a)[1], b[0] } } }; }

        int check(void)
        {
            words (*own)(double, bytes, long) = address_of_own();
            words w = own(1.0, (bytes)(words){ 0x100, 7 }, 5);
            CHECK(w[0] == 0x3FF0000000000105 && w[1] == 7);
            // (with another type, which has another function)
            half (*half_of)(double, bytes, long) = address_of_own();
            half h = half_of(1.0, (bytes)(words){ 0x100, 7 }, 5);
            CHECK(h[0] == 0x105 && h[1] == 0x3FF00000);
            CHECK(call_double(twice, 1.25) == 2.5);
            CHECK((call_double(address_of_own(), 0.0), 1));
            w = (words)call_vector(two, (bytes)(words){ 1, 20 }, (half){ 300, 4 });
            CHECK(w[0] == 21 && w[1] == 320);
            return 0;
        }
        """,
        model,
        mode);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ConstantsOfTheObjectAreLoadedIntoVectors(AddressModel model) => Check(
        """
            .globl literal, above, by_page, tables, with_address
        literal:
            ldr q1, constant
            ldr d2, constant + 8
            ldr s3, constant + 4
            add v0.16b, v0.16b, v1.16b
            add v0.16b, v0.16b, v2.16b
            add v0.16b, v0.16b, v3.16b
            ret
            .p2align 4
        constant:
            .byte 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16
        above:
            ldr s0, constant + 4
            umov x0, v0.d[1]
            umov x1, v0.d[0]
            orr x0, x1, x0, ror #8
            ret
        by_page:
            adrp x9, table
            ldr q1, [x9, :lo12:table]
            adrp x9, table + 20
            ldr s2, [x9, :lo12:table + 20]
            adrp x9, table + 24
            ldr d3, [x9, :lo12:table + 24]
            add v0.16b, v1.16b, v2.16b
            add v0.16b, v0.16b, v3.16b
            ret
        tables:
            adrp x9, table
            add x9, x9, :lo12:table
            ld1 {v0.16b, v1.16b}, [x9]
            add v0.16b, v0.16b, v1.16b
            ret
        with_address:
            // (the address of a variable is among the bytes)
            ldr q0, place
            umov x0, v0.d[1]
            ret
            .p2align 4
        place:
            .quad 5, variable

            .section .rodata
            .p2align 4
        table:
            .byte 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
            .byte 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31
        """,
        Types +
        """
        bytes literal(bytes), by_page(void), tables(void);
        long above(void);
        int *with_address(void);
        int variable = 77;

        int check(void)
        {
            bytes b = literal(from(100));
            CHECK(b[0] == 100 + 1 + 9 + 5 && b[3] == 103 + 4 + 12 + 8 && b[7] == 107 + 8 + 16 && b[8] == 108 + 9);
            CHECK(above() == 0x08070605);
            b = by_page();
            CHECK(b[0] == 0 + 20 + 24 && b[3] == 3 + 23 + 27 && b[7] == 7 + 31 && b[15] == 15);
            b = tables();
            CHECK(same(b, from(0) + from(16)));
            CHECK(*with_address() == 77);
            return 0;
        }
        """,
        model);

    /// <summary>
    /// What the kernels of AES-GCM multiply, the sum of both halves of a vector, is computed in lower halves of registers. It stays in the registers
    /// for vectors, however it is computed (<c>Instructions/CipherInstructions.cs</c> has what comes out).
    /// </summary>
    [Theory]
    [InlineData("mov d2, v0.d[1]\neor v2.8b, v2.8b, v0.8b\nmov d3, v1.d[1]\neor v3.8b, v1.8b, v3.8b\npmull v0.1q, v2.1d, v3.1d")]
    [InlineData("ext v2.16b, v0.16b, v0.16b, #8\neor v2.8b, v2.8b, v0.8b\neor v2.8b, v2.8b, v1.8b\npmull v0.1q, v1.1d, v2.1d")]
    [InlineData("eor v0.8b, v0.8b, v1.8b\npmull v2.1q, v0.1d, v1.1d\nmov v0.d[1], v2.d[1]\nmov v0.d[0], v2.d[0]")]
    public void HalvesAreMultipliedInVectorRegisters(string body)
    {
        using var program = MachineCodeProgram.Build(
            [
                MachineCodeObject.Read(Clang.Run($".arch armv8-a+crypto\n.globl product\nproduct:\n{body}\nret", "input.S", [], Clang.TripleAArch64), "test.o"),
                Clang.CompileToModule(MachineCodeProgram.Head + Types + "bytes product(bytes, bytes); bytes use(bytes a, bytes b) { return product(a, b); }", Clang.TripleAArch64, []),
            ],
            link: static options => options.ExportAllFunctions = true);
        string[] calls = MethodCode.CallsOf(program, "product");

        Assert.Single(calls, static name => name.StartsWith("MultiplyWithoutCarry", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, static name => name is "GetElement" or "WithElement" or "ToScalar" or "VectorFirst" || name.StartsWith("CreateScalar", StringComparison.Ordinal));
    }
}
