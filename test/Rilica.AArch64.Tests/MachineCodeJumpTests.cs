using Rilica.Linker;
using Rilica.TestSupport;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>Where the jumps of functions in assembly go that have an address in a register.</summary>
public sealed class MachineCodeJumpTests
{
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AJumpGoesByATable(AddressModel model) => Check(
        """
            .globl by_words, by_addresses, by_bytes, by_halves, backwards, by_offsets, to_function, in_steps, one_table_for_two, chosen, inner, further, chosen_in_a_loop
        by_words:
            // Distances from the table, in the section of constants
            cmp w0, #3
            b.hi 9f
            adrp x9, words
            add x9, x9, :lo12:words
            ldrsw x10, [x9, w0, uxtw #2]
            add x9, x9, x10
            br x9
        1:  mov w0, #10
            ret
        2:  mov w0, #20
            ret
        3:  mov w0, #30
            ret
        9:  mov w0, #-1
            ret
            .section .rodata.words, "a"
            .p2align 2
        words:
            .word 1b - words, 2b - words, 3b - words, 1b - words
            .text

        by_addresses:
            adrp x9, addresses
            add x9, x9, :lo12:addresses
            and x0, x0, #3
            ldr x9, [x9, x0, lsl #3]
            br x9
        4:  add x0, x0, #100
            ret
        5:  add x0, x0, #200
            ret
            .section .data.rel.ro.addresses, "aw"
            .p2align 3
        addresses:
            .quad 4b, 5b, 5b, 4b
            .size addresses, . - addresses
            .text

        by_bytes:
            // As clang has it for a switch: a quarter of the distance from the first place, in one byte
            adr x9, bytes
            ldrb w10, [x9, x0]
            adr x11, 6f
            add x11, x11, x10, lsl #2
            br x11
        6:  mov w0, #1
            ret
        7:  mov w0, #2
            ret
        8:  mov w0, #3
            ret
        bytes:
            .byte 0, (7b - 6b) / 4, (8b - 6b) / 4, (7b - 6b) / 4
            .p2align 2

        by_halves:
            // Back from the table to each place, for the number of elements that are left
            adr x9, halves
            clz w10, w0
            sub w10, w10, #28
            ldrh w10, [x9, x10, lsl #1]
            sub x9, x9, w10, uxtw
            br x9
        1:  add x1, x1, #1000
        2:  add x1, x1, #100
        3:  add x1, x1, #10
        4:  mov x0, x1
            ret
        halves:
            .hword halves - 1b, halves - 2b, halves - 3b, halves - 4b
            .p2align 2

        backwards:
            // Into a loop, more than once
            mov x9, #0
            adrp x10, loops
            add x10, x10, :lo12:loops
        5:  cbz x0, 8f
            sub x0, x0, #1
            and x11, x0, #1
            ldr w11, [x10, x11, lsl #2]
            add x11, x10, w11, sxtw
            br x11
        6:  add x9, x9, #1
            b 5b
        7:  add x9, x9, #100
            b 5b
        8:  mov x0, x9
            ret
            .section .rodata.loops, "a"
            .p2align 2
        loops:
            .word 6b - loops, 7b - loops
            .text

        by_offsets:
            // The number is one of bytes
            and w9, w0, #12
            adr x10, 9f
            ldrsw x9, [x10, x9]
            add x10, x10, x9
            br x10
        9:  .word 1f - 9b, 2f - 9b, 1f - 9b, 3f - 9b
        1:  mov x0, #1
            ret
        2:  mov x0, #2
            ret
        3:  mov x0, #3
            ret

        to_function:
            // A way back that is a place of the function itself, and a jump to another by its address
            mov x15, x30
            adr x30, 1f
            add x0, x0, #1
            ret
        1:  mov x30, x15
            adrp x9, elsewhere
            add x9, x9, :lo12:elsewhere
            br x9

        in_steps:
            // Two tables, the second of which only the first shows
            adr x9, 1f
            and x10, x0, #1
            ldrsw x10, [x9, x10, lsl #2]
            add x9, x9, x10
            br x9
        1:  .word 2f - 1b, 3f - 1b
        2:  mov x0, #7
            ret
        3:  adr x9, 4f
            and x10, x1, #1
            ldrsw x10, [x9, x10, lsl #2]
            add x9, x9, x10
            br x9
        4:  .word 5f - 4b, 6f - 4b
        5:  mov x0, #8
            ret
        6:  mov x0, #9
            ret

        one_table_for_two:
            // Two jumps by one table, one after the other: it does not say which places are the second's
            adr x9, 9f
            and x10, x0, #1
            and x11, x1, #1
            add x11, x11, #2
            ldrsw x10, [x9, x10, lsl #2]
            ldrsw x11, [x9, x11, lsl #2]
            add x10, x9, x10
            add x11, x9, x11
            mov x0, #0
            br x10
        1:  add x0, x0, #1
            br x11
        2:  add x0, x0, #2
            br x11
        3:  add x0, x0, #10
            mov w11, #1
            ret
        4:  add x0, x0, #20
            // (and here the register is another number by then)
            ldrsw x11, [x9]
            cbz x1, 1b
            ret
        9:  .word 1b - 9b, 2b - 9b, 3b - 9b, 4b - 9b

        chosen:
            // One of two places, and then one of two tables or a place
            cmp x0, #1
            adr x9, 1f
            adr x10, 2f
            csel x9, x9, x10, eq
            and x10, x1, #1
            br x9
        1:  adr x9, 8f
            ldrsw x10, [x9, x10, lsl #2]
            add x10, x10, x9
            b 5f
        2:  cbz x1, 4f
            adr x9, 9f
            ldrsw x10, [x9, x10, lsl #2]
            add x10, x10, x9
            b 5f
        4:  adr x10, 6f
        5:  br x10
        6:  mov x0, #6
            ret
        7:  mov x0, #7
            ret
        8:  .word 6b - 8b, 7b - 8b
        9:  .word 7b - 9b, 6b - 9b

        inner:
            // A part that several places of the function call, each in its way
            mov x15, x30
            adr x30, 1f
            b 3f
        1:  adr x30, 2f
            b 3f
        2:  ret x15
        3:  add x0, x0, x0, lsl #1
            ret

        further:
            // A place that is computed of an address to which two ways lead
            adr x10, 1f
            cbz x0, 2f
            mov x9, x0
        2:  add x10, x10, #8
            br x10
        1:  mov x0, #1
            ret
            mov x0, #2
            ret

        chosen_in_a_loop:
            // The choice is made again and again, and may leave it at what it was
            adr x9, 1f
            adr x10, 2f
        3:  cmp x0, x1
            csel x9, x10, x9, eq
            subs x0, x0, #1
            b.gt 3b
            br x9
        1:  mov x0, #1
            ret
        2:  mov x0, #2
            ret
        """,
        """
        long one_table_for_two(long, long), chosen(long, long), inner(long), further(long), chosen_in_a_loop(long, long);
        int by_words(int), by_bytes(long);
        long by_addresses(long), by_halves(int, long), backwards(long), by_offsets(long), to_function(long), in_steps(long, long);
        long elsewhere(long x) { return x * 3; }

        int check(void)
        {
            CHECK(by_words(0) == 10 && by_words(1) == 20 && by_words(2) == 30 && by_words(3) == 10 && by_words(4) == -1);
            CHECK(by_addresses(0) == 100 && by_addresses(1) == 201 && by_addresses(2) == 202 && by_addresses(7) == 103);
            CHECK(by_bytes(0) == 1 && by_bytes(1) == 2 && by_bytes(2) == 3 && by_bytes(3) == 2);
            CHECK(by_halves(8, 1) == 1111 && by_halves(4, 1) == 111 && by_halves(3, 1) == 11 && by_halves(1, 1) == 1);
            CHECK(backwards(5) == 203);
            CHECK(by_offsets(0) == 1 && by_offsets(4) == 2 && by_offsets(9) == 1 && by_offsets(12) == 3);
            CHECK(to_function(4) == 15);
            CHECK(in_steps(0, 0) == 7 && in_steps(1, 0) == 8 && in_steps(1, 1) == 9);
            CHECK(one_table_for_two(0, 0) == 11 && one_table_for_two(1, 0) == 12 && one_table_for_two(0, 1) == 21 && one_table_for_two(1, 1) == 22);
            CHECK(chosen(1, 0) == 6 && chosen(1, 1) == 7 && chosen(1, 2) == 6 && chosen(2, 0) == 6 && chosen(2, 1) == 6 && chosen(2, 2) == 7);
            CHECK(inner(2) == 18);
            CHECK(further(0) == 2 && further(1) == 2);
            CHECK(chosen_in_a_loop(5, 3) == 2 && chosen_in_a_loop(5, 1) == 2 && chosen_in_a_loop(5, 7) == 1);
            return 0;
        }
        """,
        model);

    /// <summary>A branch to a function that only the program knows is a call and a return, with the arguments as they are.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AJumpGoesToAFunctionByItsAddress(AddressModel model) => Check(
        """
            .globl by_argument, by_table, by_variable, by_choice, with_a_frame, hook, triple
        by_argument:
            mov x16, x0
            mov x0, x1
            br x16
        by_table:
            // (with the ninth argument on the stack, where it stays)
            ldr x16, [x0, #8]
            br x16
        by_variable:
            adrp x16, hook
            ldr x16, [x16, :lo12:hook]
            cbz x16, 1f
            br x16
        1:  mov x0, #-1
            ret
        by_choice:
            cmp x2, #0
            csel x9, x0, x1, eq
            mov x0, x2
            br x9
        with_a_frame:
            stp x29, x30, [sp, #-32]!
            str x1, [sp, #16]
            bl triple
            ldr x9, [sp, #16]
            ldp x29, x30, [sp], #32
            br x9
        triple:
            add x0, x0, x0, lsl #1
            ret
            .data
            .p2align 3
        hook: .quad 0
        """,
        """
        typedef long function(long);
        long by_argument(function *, long), by_variable(long), by_choice(function *, function *, long), with_a_frame(long, function *), triple(long);
        extern function *hook;
        struct object { long value; long (*sum)(struct object *, long, long, long, long, long, long, long, long); };
        long by_table(struct object *, long, long, long, long, long, long, long, long);
        static long sum(struct object *o, long a, long b, long c, long d, long e, long f, long g, long h)
        {
            return o->value + a + b + c + d + e + f + g * h;
        }

        static long negative(long x) { return -x; }
        static long goes_on(long x) { return x > 0 ? by_argument(goes_on, x - 1) + 1 : 0; }

        int check(void)
        {
            struct object object = { 100, sum };
            CHECK(by_argument(negative, 5) == -5 && by_argument(triple, 5) == 15);
            CHECK(by_table(&object, 1, 2, 3, 4, 5, 6, 7, 8) == 177);
            CHECK(by_variable(4) == -1);
            hook = triple;
            CHECK(by_variable(4) == 12);
            CHECK(by_choice(negative, triple, 0) == 0 && by_choice(negative, triple, 7) == 21);
            CHECK(with_a_frame(4, negative) == -12 && with_a_frame(4, triple) == 36);
            CHECK(goes_on(50) == 50);
            return 0;
        }
        """,
        model);

    [Fact]
    public void AJumpToNoneOfSeveralPlacesEndsTheProgram()
    {
        using var program = Build(
            """
                .globl f
            f:
                adr x9, 8f
                ldrsw x10, [x9, x1, lsl #2]
                add x9, x9, x10
                cmp x0, #1
                b.eq 1f
                b.hi 2f
                adr x9, 9f
                ldrsw x10, [x9, x1, lsl #2]
                add x9, x9, x10
                b 2f
            1:  mov w9, w1
            2:  br x9
            3:  mov x0, #3
                ret
            4:  mov x0, #4
                ret
            5:  mov x0, #5
                ret
            8:  .word 3b - 8b, 4b - 8b
            9:  .word 5b - 9b, 3b - 9b
            """,
            ["long f(long, long); long run(long x, long y) { return f(x, y); }"]);
        foreach (var (table, number, place) in ((long, long, long)[])[(0, 0, 5), (0, 1, 3), (2, 0, 3), (2, 1, 4)])
        {
            Assert.Equal(place, program.Call<long>("run", table, number));
        }

        foreach (var (table, number) in ((long, long)[])[(0, 2), (0, 3), (0, -1), (0, -2), (2, -1), (1, 0), (1, 1), (1, 3)])
        {
            Assert.ThrowsAny<Exception>(() => program.Call<long>("run", table, number));
        }
    }

    [Fact]
    public void AnElementThatATableDoesNotHaveEndsTheProgram()
    {
        using var program = Build(
            """
                .globl f
            f:
                adr x9, 1f
                ldrsw x10, [x9, x0, lsl #2]
                add x9, x9, x10
                br x9
            1:  .word 2f - 1b, 3f - 1b
            2:  mov x0, #7
                ret
            3:  mov x0, #8
                ret
            """,
            ["long f(long); long run(long x) { return f(x); }"]);
        Assert.Equal(7L, program.Call<long>("run", 0L));
        Assert.Equal(8L, program.Call<long>("run", 1L));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", 2L));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", -1L));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", 1L << 32));
    }

    [Fact]
    public void OnlyTheDistancesToCodeThatNoJumpGoesByAreToldOf()
    {
        const string assembly =
            """
                .globl f
            f:
                adrp x9, table
                add x9, x9, :lo12:table
                ldrsw x10, [x9, w0, uxtw #2]
                add x9, x9, x10
                br x9
            2:  mov w0, #7
                ret
            3:  mov w0, #8
                ret
                .section .rodata
                .p2align 2
            table: .word 2b - table, 3b - table
            """;
        const string source = "int f(int); int run(int x) { return f(x); }";
        var log = new WarningLog();
        using (var program = Build(assembly, [source], log: log))
        {
            Assert.Equal(8, program.Call<int>("run", 1));
        }

        Assert.Empty(log.Messages);

        using var other = Build(assembly + "\nend: .word 2b - .", [source], log: log);
        Assert.Contains("1 distance(s) in its data are to code", Assert.Single(log.Messages));
        Assert.EndsWith("(.rodata+0x8)", log.Messages[0]);
    }

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ACallGoesByATable(AddressModel model)
    {
        var log = new WarningLog();
        using var program = Build(
            """
                .globl in_a_loop, one_of_two, by_addresses, by_two_tables, of_others, itself, one_element_or_another
            in_a_loop:
                // The parts take and leave registers as they like, and the table stays in one
                mov x15, x30
                mov x9, #0
                adrp x8, parts
                add x8, x8, :lo12:parts
            1:  ldrb w10, [x0], #1
                sub w1, w1, #1
                add x12, x8, x10, lsl #3
                ldr w13, [x12]
                ldrsw x11, [x12, #4]
                add x11, x8, x11
                blr x11
                cbnz w1, 1b
                mov x0, x9
                ret x15
            10: add x9, x9, x13
                ret
            20: add x9, x9, x9, lsl #1
                ret
            30: movi v7.16b, #1
                addv b7, v7.16b
                umov w14, v7.b[0]
                add x9, x9, x14
                ret

            one_of_two:
                stp x29, x30, [sp, #-16]!
                adr x13, 40f
                adr x14, 50f
                tst x1, #1
                csel x15, x13, x14, ne
                blr x15
                add x0, x0, #1
                blr x15
                ldp x29, x30, [sp], #16
                ret
            40: add x0, x0, x0
                ret
            50: neg x0, x0
                ret

            by_addresses:
                // One of the functions has another table
                stp x29, x30, [sp, #-32]!
                str x19, [sp, #16]
                mov x19, x1
                adrp x9, functions
                add x9, x9, :lo12:functions
            1:  and x10, x19, #3
                ldr x10, [x9, x10, lsl #3]
                blr x10
                lsr x19, x19, #2
                cbnz x19, 1b
                ldr x19, [sp, #16]
                ldp x29, x30, [sp], #32
                ret
            60: add x0, x0, #1
                ret
            70: lsl x0, x0, #4
                ret
            80: adrp x9, others
                add x9, x9, :lo12:others
                ret
            90: sub x0, x0, #1
                ret

            by_two_tables:
                stp x29, x30, [sp, #-16]!
                and x11, x2, #1
                adr x9, 8f
                ldrsw x10, [x9, x11, lsl #2]
                cbz x1, 1f
                adr x9, 9f
                ldrsw x10, [x9, x11, lsl #2]
                add x9, x9, x10
                b 2f
            1:  add x9, x9, x10
            2:  blr x9
                ldp x29, x30, [sp], #16
                ret
            8:  .word 40b - 8b, 50b - 8b
            9:  .word 60b - 9b, 40b - 9b

            one_element_or_another:
                // Where the element is, is one of several places: the start of the table, one by a number, a certain one
                stp x29, x30, [sp, #-16]!
                adrp x8, parts
                add x8, x8, :lo12:parts
                add x9, x8, w2, uxtw #3
                add x10, x8, #24
                cmp x1, #1
                csel x9, x9, x10, lo
                b.ne 1f
                mov x9, x8
            1:  ldrsw x11, [x9, #4]
                ldr w13, [x9]
                add x11, x8, x11
                mov x9, #1
                blr x11
                mov x0, x9
                ldp x29, x30, [sp], #16
                ret

            of_others:
                // One is a function of C
                adrp x9, some
                add x9, x9, :lo12:some
                ldr x9, [x9, x1, lsl #3]
                stp x29, x30, [sp, #-16]!
                blr x9
                ldp x29, x30, [sp], #16
                ret

            itself:
                // One is the function itself
                cbz x0, 2f
                str x30, [sp, #-16]!
                adr x9, 9f
                and x10, x0, #1
                ldrsw x10, [x9, x10, lsl #2]
                add x9, x9, x10
                sub x0, x0, #1
                stp x19, x20, [sp, #-16]!
                mov x19, x0
                blr x9
                add x0, x0, x19
                ldp x19, x20, [sp], #16
                ldr x30, [sp], #16
            2:  ret
            9:  .word 40b - 9b, itself - 9b

                .section .rodata
                .p2align 3
            parts:
                .word 5, 10b - parts, 0, 20b - parts, 7, 10b - parts, 0, 30b - parts
            functions: .quad 60b, 70b, 80b, 90b
            others: .quad 90b, 60b, 80b, 70b
            some: .quad 70b, thrice
            """,
            [
                """
                long in_a_loop(const unsigned char *, int), one_of_two(long, long), by_addresses(long, long), by_two_tables(long, long, long);
                long of_others(long, long), itself(long), one_element_or_another(long, long, int);
                long thrice(long x) { return x * 3; }
                int check(void)
                {
                    CHECK(in_a_loop((unsigned char[]){ 0, 1, 2, 3, 1 }, 5) == ((5 * 3 + 7) + 16) * 3);
                    CHECK(one_of_two(5, 1) == 22 && one_of_two(5, 0) == 4);
                    CHECK(by_addresses(3, 0) == 4 && by_addresses(3, 1) == 48 && by_addresses(3, 1 + 4 * 3) == 47);
                    CHECK(by_addresses(3, 2 + 4 * 3) == 48 && by_addresses(3, 1 + 4 * (2 + 4 * (1 + 4 * 3))) == 49 * 16);
                    CHECK(by_two_tables(3, 0, 0) == 6 && by_two_tables(3, 0, 1) == -3 && by_two_tables(3, 1, 0) == 4 && by_two_tables(3, 1, 1) == 6);
                    CHECK(of_others(2, 0) == 32 && of_others(2, 1) == 6);
                    CHECK(one_element_or_another(0, 1, 9) == 6 && one_element_or_another(0, 2, 9) == 17);
                    CHECK(one_element_or_another(0, 0, 0) == 6 && one_element_or_another(0, 0, 1) == 3 && one_element_or_another(0, 0, 2) == 8 && one_element_or_another(0, 0, 3) == 17);
                    CHECK(itself(0) == 0 && itself(1) == 0 && itself(2) == 3 && itself(5) == 13);
                    return 0;
                }
                """,
            ],
            model,
            log: log);
        Assert.Equal(0, program.Call<int>("check"));
        Assert.Empty(log.Messages);
    }

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ATableOfFunctionsMayBeAnywhereAndHaveHoles(AddressModel model)
    {
        var log = new WarningLog();
        using var program = Build(
            """
                .globl by_distance, by_distance_back, by_address, address, with_holes, with_a_number, distances_with_holes
                .macro call_and_return
                stp x29, x30, [sp, #-16]!
                blr x9
                ldp x29, x30, [sp], #16
                ret
                .endm
            first:
                // (at the start of the section, so that less than its place is before the section)
                add x0, x0, #100
                ret
            by_distance:
                adrp x9, distances
                add x9, x9, :lo12:distances
                ldrsw x10, [x9, x1, lsl #2]
                add x9, x9, x10
                call_and_return
            by_distance_back:
                // (from an address after the table)
                adrp x9, distances_back
                add x9, x9, :lo12:distances_back
                ldrsw x10, [x9, x1, lsl #2]
                add x9, x9, #64
                add x9, x9, x10
                call_and_return
            by_address:
                adrp x9, addresses
                add x9, x9, :lo12:addresses
                ldr x9, [x9, x1, lsl #3]
                call_and_return
            address:
                adrp x9, addresses
                add x9, x9, :lo12:addresses
                ldr x0, [x9, x0, lsl #3]
                ret
            with_holes:
                adrp x9, holes
                add x9, x9, :lo12:holes
                ldr x9, [x9, x1, lsl #3]
                call_and_return
            with_a_number:
                adrp x9, number
                add x9, x9, :lo12:number
                ldr x9, [x9, x1, lsl #3]
                call_and_return
            distances_with_holes:
                adrp x9, distances_and_holes
                add x9, x9, :lo12:distances_and_holes
                ldrsw x10, [x9, x1, lsl #2]
                add x9, x9, x10
                call_and_return

                // At the end of the section, so that more than a place is after it
                .irp n, 0, 1, 2, 3, 4, 5, 6, 7
            f\n:
                add x0, x0, #\n
                lsl x0, x0, #1
                ret
                .endr

                .section .rodata
                .p2align 3
                .zero 40
            distances:
                .irp n, 0, 1, 2, 3, 4, 5, 6, 7
                .word f\n - distances
                .endr
            distances_back:
                .word first - distances_back - 64, f7 - distances_back - 64
                .zero 56
            holes: .quad f1, 0, f2, 0, 0, f3
            number: .quad f1, 7, f2
            distances_and_holes: .word f1 - distances_and_holes, 0, f2 - distances_and_holes
                .section .data.rel.ro, "aw"
                .p2align 3
            addresses: .quad f1, f2, f3
                .size addresses, . - addresses
            """,
            [
                """
                typedef long function(long);
                long by_distance(long, long), by_distance_back(long, long), by_address(long, long), with_holes(long, long), with_a_number(long, long);
                long distances_with_holes(long, long);
                function *address(long);
                int check(void)
                {
                    for (int i = 0; i < 8; i++)
                        CHECK(by_distance(5, i) == (5 + i) * 2);
                    CHECK(by_distance_back(5, 0) == 105 && by_distance_back(5, 1) == 24);
                    for (int i = 0; i < 3; i++)
                        CHECK(by_address(5, i) == (6 + i) * 2 && address(i)(5) == (6 + i) * 2);
                    CHECK(with_holes(5, 0) == 12 && with_holes(5, 2) == 14 && with_holes(5, 5) == 16);
                    CHECK(with_a_number(5, 0) == 12 && with_a_number(5, 2) == 14);
                    CHECK(distances_with_holes(5, 0) == 12 && distances_with_holes(5, 2) == 14);
                    return 0;
                }
                void run(int i) { i == 0 ? with_holes(5, 1) : distances_with_holes(5, 1); }
                """,
            ],
            model,
            log: log);
        Assert.Equal(0, program.Call<int>("check"));
        Assert.Empty(log.Messages);
        Assert.ThrowsAny<Exception>(() => program.Call("run", 0));
        Assert.ThrowsAny<Exception>(() => program.Call("run", 1));
    }

    // Where a table without a name ends does not show: the addresses of functions after it are the program's
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void WhatComesAfterATableOfJumpsKeepsItsAddresses(AddressModel model)
    {
        var log = new WarningLog();
        using var program = Build(
            """
                .globl jumps, with_hole, callbacks, others
                .macro jump_by table
                adrp x9, \table
                add x9, x9, :lo12:\table
                ldr x9, [x9, x1, lsl #3]
                br x9
                .endm
            jumps:
                jump_by .Ltable
            1:  add x0, x0, #1
                ret
            2:  add x0, x0, #2
                ret
            with_hole:
                jump_by .Ltable_with_hole
            1:  add x0, x0, #3
                ret
            2:  add x0, x0, #4
                ret
            callbacks:
                adrp x9, .Lcallbacks
                add x9, x9, :lo12:.Lcallbacks
                ldr x0, [x9, x0, lsl #3]
                ret
            others:
                adrp x9, .Lothers
                add x9, x9, :lo12:.Lothers
                ldr x0, [x9, x0, lsl #3]
                ret
            twice:
                lsl x0, x0, #1
                ret
            thrice:
                add x0, x0, x0, lsl #1
                ret

                .section .data.rel.ro, "aw"
                .p2align 3
            .Ltable: .quad jumps + 16, jumps + 24
            .Lothers: .quad thrice, twice
            .Ltable_with_hole: .quad with_hole + 16, 0, with_hole + 24
                .quad 0
            .Lcallbacks: .quad twice, thrice
            """,
            [
                """
                typedef long function(long);
                long jumps(long, long), with_hole(long, long);
                function *callbacks(long), *others(long);
                int check(void)
                {
                    CHECK(jumps(5, 0) == 6 && jumps(5, 1) == 7);
                    CHECK(with_hole(5, 0) == 8 && with_hole(5, 2) == 9);
                    CHECK(callbacks(0) && callbacks(1) && others(0) && others(1));
                    CHECK(callbacks(0)(5) == 10 && callbacks(1)(5) == 15);
                    CHECK(others(0)(5) == 15 && others(1)(5) == 10);
                    return 0;
                }
                """,
            ],
            model,
            log: log);
        Assert.Equal(0, program.Call<int>("check"));
        Assert.Empty(log.Messages);
    }

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ATableOfSeveralMayBeginWithAHole(AddressModel model) => Check(
        """
            .globl one_of_two_tables, one_of_two_elements
        one_of_two_tables:
            stp x29, x30, [sp, #-16]!
            adrp x9, .Lone
            add x9, x9, :lo12:.Lone
            adrp x10, .Lother
            add x10, x10, :lo12:.Lother
            cmp x1, #0
            csel x9, x9, x10, eq
            ldr x9, [x9, x2, lsl #3]
            blr x9
            ldp x29, x30, [sp], #16
            ret
        one_of_two_elements:
            stp x29, x30, [sp, #-16]!
            adrp x9, .Lone
            add x9, x9, :lo12:.Lone
            ldr x9, [x9, x2, lsl #3]
            adrp x10, .Lother
            add x10, x10, :lo12:.Lother
            ldr x10, [x10, x2, lsl #3]
            cmp x1, #0
            csel x9, x9, x10, eq
            blr x9
            ldp x29, x30, [sp], #16
            ret
        twice:
            lsl x0, x0, #1
            ret
        thrice:
            add x0, x0, x0, lsl #1
            ret

            .section .data.rel.ro, "aw"
            .p2align 3
        .Lone: .quad 0, twice, thrice
        .Lother: .quad thrice, twice
        """,
        """
        long one_of_two_tables(long, long, long), one_of_two_elements(long, long, long);
        int check(void)
        {
            CHECK(one_of_two_tables(5, 0, 1) == 10 && one_of_two_tables(5, 0, 2) == 15);
            CHECK(one_of_two_tables(5, 1, 0) == 15 && one_of_two_tables(5, 1, 1) == 10);
            CHECK(one_of_two_elements(5, 0, 1) == 10 && one_of_two_elements(5, 0, 2) == 15);
            CHECK(one_of_two_elements(5, 1, 0) == 15 && one_of_two_elements(5, 1, 1) == 10);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ATableMayHaveMoreFunctionsThanAreLookedThrough(AddressModel model) => Check(
        """
            .globl by_table
        by_table:
            adrp x9, table
            add x9, x9, :lo12:table
            ldr x16, [x9, x1, lsl #3]
            stp x29, x30, [sp, #-16]!
            blr x16
            ldp x29, x30, [sp], #16
            ret
        one: add x0, x0, #1
            ret
        two: add x0, x0, #2
            ret
            .section .data.rel.ro, "aw"
            .p2align 3
        table:
            .rept 20000
            .quad one
            .endr
            .quad two
        """,
        """
        long by_table(long, long);
        int check(void)
        {
            CHECK(by_table(5, 0) == 6 && by_table(5, 16384) == 6 && by_table(5, 19999) == 6 && by_table(5, 20000) == 7);
            return 0;
        }
        """,
        model);

    /// <summary>What is loaded from the stack may be the address of a function, or where the caller goes on.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AJumpThroughAnyRegisterMayBeAReturn(AddressModel model) => Check(
        """
            .globl returns, returns_or_goes_on, by_result
        returns:
            str x30, [sp, #-16]!
            bl help
            ldr x16, [sp], #16
            br x16
        returns_or_goes_on:
            stp x30, x1, [sp, #-16]!
            str x2, [sp, #-16]!
            bl help
            ldr x2, [sp], #16
            ldp x16, x17, [sp], #16
            cmp x2, #0
            csel x16, x16, x17, eq
            br x16
        by_result:
            stp x29, x30, [sp, #-32]!
            str x0, [sp, #16]
            bl find
            mov x16, x0
            ldr x0, [sp, #16]
            ldp x29, x30, [sp], #32
            br x16
        help:
            add x0, x0, #3
            ret
        """,
        """
        typedef long function(long);
        long returns(long), returns_or_goes_on(long, function *, long), by_result(long);
        static long twice(long x) { return x * 2; }
        static long negative(long x) { return -x; }
        function *find(long x) { return x > 10 ? twice : negative; }
        static long both(long x) { return returns(x) * 2 + returns(x + 1); }
        int check(void)
        {
            CHECK(returns(4) == 7 && both(4) == 22);
            CHECK(returns_or_goes_on(4, twice, 0) == 7 && returns_or_goes_on(4, twice, 1) == 14);
            CHECK(by_result(20) == 40 && by_result(5) == -5);
            return 0;
        }
        """,
        model);
}
