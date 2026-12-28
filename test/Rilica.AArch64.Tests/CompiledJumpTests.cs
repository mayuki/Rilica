using System.Reflection;
using Rilica.IR;
using Rilica.Linker;
using Rilica.TestSupport;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>The jumps by tables as compilers of C write them, for functions that call others and need all registers.</summary>
public sealed class CompiledJumpTests
{
    /// <summary>An instruction that is not translated: a function that has it as a part is an error.</summary>
    private const string NotTranslated = "mrs x0, currentel";

    /// <summary>The functions that were made of a function in machine code besides itself: of places within it.</summary>
    private static IEnumerable<string> PartsOf(CompiledProgram program, string function) =>
        from type in program.Assembly.GetTypes()
        from method in type.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        where method.Name.StartsWith($"{function}+", StringComparison.Ordinal) && method.GetMethodBody()!.GetILAsByteArray()!.Length > 100
        select method.Name;

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void TheAddressOfATableIsKeptOverCalls(AddressModel model) => Check(
        """
            .globl in_a_register, in_the_frame, page_in_a_register, saves
        // long f(const unsigned char *numbers, long count, long (*function)(long))
            .macro begin
            stp x29, x30, [sp, #-96]!
            mov x29, sp
            stp x19, x20, [sp, #16]
            stp x21, x22, [sp, #32]
            stp x23, x24, [sp, #48]
            mov x19, x0
            add x20, x0, x1
            mov x21, x2
            mov x22, #0
            .endm
            .macro cases
        5:  add x22, x22, #1
            b 1b
        6:  add x22, x22, x22, lsl #1
            b 1b
        7:  add x22, x22, #100
            b 1b
        8:  mov x0, x22
            ldp x23, x24, [sp, #48]
            ldp x21, x22, [sp, #32]
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #96
            ret
            .endm

        in_a_register:
            begin
            adrp x23, .Lin_a_register
            add x23, x23, :lo12:.Lin_a_register
        1:  cmp x19, x20
            b.eq 8f
            mov x0, x22
            blr x21
            mov x22, x0
            bl saves
            ldrb w9, [x19], #1
            cmp w9, #2
            b.hi 1b
            ldrh w9, [x23, w9, uxtw #1]
            adr x10, 5f
            add x9, x10, w9, sxth #2
            br x9
            cases
            .section .rodata, "a"
            .p2align 1
        .Lin_a_register: .hword (5b - 5b) / 4, (6b - 5b) / 4, (7b - 5b) / 4
            .text

        in_the_frame:
            begin
            // (another value is there before the table)
            str x1, [sp, #72]
            add x0, sp, #80
            bl changes
            ldr x9, [sp, #72]
            add x22, x22, x9
            adrp x9, .Lin_the_frame
            add x9, x9, :lo12:.Lin_the_frame
            str x9, [sp, #72]
        1:  cmp x19, x20
            b.eq 8f
            mov x0, x22
            blr x21
            mov x22, x0
            add x0, sp, #80
            bl changes
            ldrb w9, [x19], #1
            cmp w9, #2
            b.hi 1b
            ldr x11, [sp, #72]
            ldrb w9, [x11, w9, uxtw]
            adr x10, 5f
            add x9, x10, w9, sxtb #2
            br x9
            cases
            .section .rodata, "a"
        .Lin_the_frame: .byte (5b - 5b) / 4, (6b - 5b) / 4, (7b - 5b) / 4
            .text

        page_in_a_register:
            begin
            adrp x23, .Lpage_in_a_register
            mov x0, x22
            blr x21
            add x23, x23, :lo12:.Lpage_in_a_register
        1:  cmp x19, x20
            b.eq 8f
            ldrb w9, [x19], #1
            cmp w9, #2
            b.hi 1b
            ldrsw x9, [x23, w9, uxtw #2]
            add x9, x9, x23
            br x9
            cases
            .section .rodata, "a"
            .p2align 2
        .Lpage_in_a_register: .word 5b - .Lpage_in_a_register, 6b - .Lpage_in_a_register, 7b - .Lpage_in_a_register
            .text

        saves:
            // (it has the register again from a place that others have the address of)
            stp x29, x30, [sp, #-32]!
            str x23, [sp, #16]
            adrp x23, saves
            add x0, sp, #24
            bl changes
            ldr x23, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        """,
        """
        typedef long function(long);
        long in_a_register(const unsigned char *, long, function *), in_the_frame(const unsigned char *, long, function *);
        long page_in_a_register(const unsigned char *, long, function *);
        void changes(long *place) { *place = 5; }
        long plus_one(long x) { return x + 1; }
        int check(void)
        {
            static const unsigned char numbers[] = { 0, 1, 2, 9, 1, 0 };
            CHECK(in_a_register(numbers, 6, plus_one) == ((((0 + 1 + 1 + 1) * 3 + 1 + 100) + 1 + 1) * 3) + 1 + 1);
            CHECK(in_the_frame(numbers, 6, plus_one) == ((((6 + 1 + 1 + 1) * 3 + 1 + 100) + 1 + 1) * 3) + 1 + 1);
            CHECK(page_in_a_register(numbers, 6, plus_one) == ((1 * 3 + 100) * 3) + 1);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ACallThatChangesTheAddressOfATableEndsTheProgram(AddressModel model)
    {
        using var program = Build(
            """
                .globl by_table, leaves, changes
            by_table:
                stp x29, x30, [sp, #-32]!
                str x19, [sp, #16]
                adrp x19, .Ltable
                add x19, x19, :lo12:.Ltable
                and x0, x0, #1
                str x0, [sp, #24]
                blr x1
                ldr x9, [sp, #24]
                ldrsw x9, [x19, x9, lsl #2]
                add x9, x9, x19
                ldr x19, [sp, #16]
                ldp x29, x30, [sp], #32
                br x9
            1:  mov x0, #10
                ret
            2:  mov x0, #20
                ret
            leaves:
                ret
            changes:
                add x19, x19, #4
                ret
                .section .rodata, "a"
                .p2align 2
            .Ltable: .word 1b - .Ltable, 2b - .Ltable
            """,
            [
                """
                typedef void function(void);
                long by_table(long, function *);
                void leaves(void), changes(void);
                long run(long i, int is_changed) { return by_table(i, is_changed ? changes : leaves); }
                """,
            ],
            model);
        Assert.Equal(10, program.Call<long>("run", 0L, 0));
        Assert.Equal(20, program.Call<long>("run", 1L, 0));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", 0L, 1));
    }

    // A table without a name is followed by others, whose elements are places of this function's section as well
    [Theory]
    [InlineData("cmp w0, #1\nb.hi 9f", "w0, uxtw #1")]
    [InlineData("cmp w0, #2\nb.hs 9f", "w0, uxtw #1")]
    [InlineData("cmp w0, #1\nb.ls 8f\nb 9f\n8:", "w0, uxtw #1")]
    [InlineData("cmp x0, #1\nb.hi 9f\ncbz x1, 9f", "x0, lsl #1")]
    [InlineData("add w0, w0, #1\nsub w0, w0, #1\ncmp w0, #1\nb.gt 9f", "w0, uxtw #1")]
    [InlineData("and w0, w0, #1", "w0, uxtw #1")]
    public void ATableEndsWhereTheComparisonBeforeItSays(string comparison, string element) => Check(
        $"""
            .globl by_table
        by_table:
            {comparison}
            adrp x9, .Ltable
            add x9, x9, :lo12:.Ltable
            ldrh w9, [x9, {element}]
            adr x10, 1f
            add x9, x10, w9, sxth #2
            br x9
        1:  mov w0, #10
            ret
        2:  mov w0, #20
            ret
        9:  mov w0, #-1
            ret
        3:  {NotTranslated}
            ret
            .section .rodata, "a"
            .p2align 1
        .Ltable: .hword (1b - 1b) / 4, (2b - 1b) / 4
            .hword (3b - 1b) / 4, (3b - 1b) / 4
        """,
        """
        int by_table(long, long);
        int check(void)
        {
            CHECK(by_table(0, 1) == 10 && by_table(1, 1) == 20);
            return 0;
        }
        """);

    // A compiler has one jump for what it compares in several places, also with what it was a round before, and puts the number
    // into the frame if it does not optimize
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void WhatIsComparedMayBeSomewhereElse(AddressModel model) => Check(
        $"""
            .globl from_several_places, through_the_frame
        from_several_places:
            // (for each number: x += 1 for 0, x *= 3 for 1, and the comparison of the next at the end of each)
            mov x3, x0
            mov x0, #1
            cbz x1, 9f
            ldrb w4, [x3], #1
            cmp w4, #1
            b.ls 1f
        8:  subs x1, x1, #1
            b.eq 9f
            ldrb w5, [x3], #1
            mov w4, w5
            cmp w5, #2
            b.hs 8b
        1:  adrp x9, .Lfirst
            add x9, x9, :lo12:.Lfirst
            ldrb w9, [x9, w4, uxtw]
            adr x10, .Ladds
            add x9, x10, w9, sxtb #2
            br x9
        .Ladds:
            add x0, x0, #1
            b 8b
        .Lmultiplies:
            add x0, x0, x0, lsl #1
            subs x1, x1, #1
            b.eq 9f
            ldrb w4, [x3], #1
            cmp w4, #1
            b.hi 8b
            b 1b
        9:  ret
        through_the_frame:
            sub sp, sp, #32
            str w0, [sp, #12]
            ldr w8, [sp, #12]
            mov w8, w8
            str x8, [sp, #16]
            subs x8, x8, #1
            b.hi 4f
            ldr x11, [sp, #16]
            adrp x10, .Lsecond
            add x10, x10, :lo12:.Lsecond
            adr x8, 2f
            ldrsw x9, [x10, x11, lsl #2]
            add x8, x8, x9
            br x8
        2:  mov w0, #10
            b 5f
        3:  mov w0, #20
            b 5f
        4:  mov w0, #-1
        5:  add sp, sp, #32
            ret
        6:  {NotTranslated}
            ret
            .section .rodata, "a"
        .Lfirst: .byte (.Ladds - .Ladds) / 4, (.Lmultiplies - .Ladds) / 4, (6b - .Ladds) / 4, (6b - .Ladds) / 4
            .p2align 2
        .Lsecond: .word 2b - 2b, 3b - 2b, 6b - 2b, 6b - 2b
        """,
        """
        long from_several_places(const unsigned char *, long);
        int through_the_frame(int);
        int check(void)
        {
            static const unsigned char numbers[] = { 0, 1, 2, 1, 0, 9, 0 };
            CHECK(from_several_places(numbers, 7) == (1 + 1) * 3 * 3 + 1 + 1);
            CHECK(from_several_places(numbers + 2, 2) == 3 && from_several_places(numbers, 0) == 1);
            CHECK(through_the_frame(0) == 10 && through_the_frame(1) == 20 && through_the_frame(2) == -1);
            return 0;
        }
        """,
        model);

    // What comes after such a call is no part of the function: another one, or the cases of a switch, for which the registers
    // do not have what the code there goes by
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void NothingRunsAfterACallThatDoesNotComeBack(AddressModel model)
    {
        using var program = Build(
            $"""
                .globl checked, checked_by_another, checked_by_c
            checked:
                cbz x0, 1f
                add x0, x0, #1
                ret
            1:  stp x29, x30, [sp, #-16]!
                bl abort
                {NotTranslated}

            checked_by_another:
                cbz x0, 1f
                add x0, x0, #2
                ret
            1:  stp x29, x30, [sp, #-16]!
                bl fails
                {NotTranslated}
            fails:
                mov x0, #1
                bl abort
                {NotTranslated}

            checked_by_c:
                cbz x0, 1f
                add x0, x0, #3
                ret
            1:  stp x29, x30, [sp, #-16]!
                bl ends
                {NotTranslated}
            """,
            [
                """
                long checked(long), checked_by_another(long), checked_by_c(long);
                static volatile int zero;
                _Noreturn void abort(void) { for (;;) if (!zero) __builtin_trap(); }
                __attribute__((noinline)) _Noreturn void ends(void) { abort(); }
                long run(int which, long x) { return which == 0 ? checked(x) : which == 1 ? checked_by_another(x) : checked_by_c(x); }
                """,
            ],
            model);
        for (int which = 0; which < 3; which++)
        {
            Assert.Equal(6 + which, program.Call<long>("run", which, 5L));
            Assert.ThrowsAny<Exception>(() => program.Call<long>("run", which, 0L));
        }
    }

    // A program may have a function of its own by the name of one that never comes back
    [Fact]
    public void AFunctionByTheNameOfAnotherComesBack() => Check(
        """
            .globl calls, calls_its_own
        calls:
            stp x29, x30, [sp, #-16]!
            bl abort
            add x0, x0, #1
            ldp x29, x30, [sp], #16
            ret
        calls_its_own:
            stp x29, x30, [sp, #-16]!
            bl quick_exit
            add x0, x0, #2
            ldp x29, x30, [sp], #16
            ret
        quick_exit:
            lsl x0, x0, #1
            ret
        """,
        """
        long calls(long), calls_its_own(long);
        __attribute__((noinline)) long abort(long x) { return x * 3; }
        int check(void)
        {
            CHECK(calls(10) == 31 && calls_its_own(10) == 22);
            return 0;
        }
        """);

    // The register with the place that a table has the distances from is handed on with all others at a call of a pointer. What
    // is there makes no sense as a function
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void APlaceThatOnlyDistancesAreFromIsNoFunction(AddressModel model) => Check(
        """
            .globl by_table
        by_table:
            stp x29, x30, [sp, #-32]!
            stp x19, x20, [sp, #16]
            mov x19, x1
            mov x20, x2
        1:  adrp x9, .Ltable
            add x9, x9, :lo12:.Ltable
            and x0, x0, #3
            ldrb w9, [x9, x0]
            adr x10, 2f
            add x9, x10, w9, sxtb #2
            br x9
        2:  mov x0, x19
            blr x20
            mov x19, x0
            mov x9, #3
            mov x0, x9
            b 1b
        3:  add x19, x19, #100
        4:  mov x0, x19
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
            .section .rodata, "a"
        .Ltable: .byte (2b - 2b) / 4, (3b - 2b) / 4, (4b - 2b) / 4, (4b - 2b) / 4
        """,
        """
        long by_table(long, long, long (*)(long));
        static long twice(long x) { return x * 2; }
        int check(void)
        {
            CHECK(by_table(0, 7, twice) == 14 && by_table(1, 7, twice) == 107 && by_table(2, 7, twice) == 7);
            return 0;
        }
        """,
        model,
        further: static program => Assert.Empty(PartsOf(program, "by_table")));

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionIsFoundInConstantsAndGoneTo(AddressModel model) => Check(
        """
            .globl by_number, or_nothing
        by_number:
            // for (i = 0; functions[i].number >= 0; i++) if (functions[i].number == number) return functions[i].function(x);
            adrp x9, .Lfunctions
            add x9, x9, :lo12:.Lfunctions
        1:  ldr w10, [x9]
            tbnz w10, #31, 2f
            cmp w10, w1
            b.eq 3f
            add x9, x9, #16
            b 1b
        2:  mov x0, #-1
            ret
        3:  ldr x16, [x9, #8]
            br x16
        or_nothing:
            // (it is zero on a way that does not lead to the jump)
            mov x16, #0
            cbz x1, 4f
            mov x16, x1
        4:  add x0, x0, #1
            cbz x1, 5f
            br x16
        5:  ret
            .type twice, %function
        twice:
            lsl x0, x0, #1
            ret
            .section .data.rel.ro, "aw"
            .p2align 3
        .Lfunctions:
            .quad 5, twice, 7, of_c, -1, 0
        """,
        """
        long by_number(long, int), or_nothing(long, long (*)(long));
        long of_c(long x) { return x * 3; }
        int check(void)
        {
            CHECK(by_number(10, 5) == 20 && by_number(10, 7) == 30 && by_number(10, 6) == -1);
            CHECK(or_nothing(10, of_c) == 33 && or_nothing(10, 0) == 11);
            return 0;
        }
        """,
        model);

    // A comparison says of the number of an element what the bits say that both have
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AComparisonOfOtherBitsIsNotTheEndOfATable(AddressModel model) => Check(
        """
            .globl signed_byte, byte_of_byte, negative, lower_half, other_half
            .macro choose table, number
            adrp x9, \table
            add x9, x9, :lo12:\table
            ldrb w10, [x9, \number]
            adr x11, 5f
            add x10, x11, w10, uxtb #3
            br x10
        5:  mov w0, #10
            ret
            mov w0, #11
            ret
            mov w0, #12
            ret
            mov w0, #13
            ret
        1:  mov w0, #-1
            ret
            .endm

        signed_byte:
            // if ((signed char)x > 1 || x > 259) return -1; switch (x)
            sxtb w8, w0
            cmp w8, #1
            b.gt 1f
            cmp w0, #259
            b.hi 1f
            mov w8, w0
            choose .Lwide, x8
        byte_of_byte:
            // if ((signed char)x > 1) return -1; switch ((unsigned char)x)
            sxtb w8, w0
            cmp w8, #1
            b.gt 1f
            and x8, x0, #0xff
            choose .Lbytes, x8
        negative:
            // if (x > 1) return -1; switch ((unsigned)x)
            cmp x0, #1
            b.gt 1f
            mov w8, w0
            choose .Lfew, x8
        lower_half:
            // (the number is all of the register, but no table has so many elements)
            cmp w0, #1
            b.hi 1f
            choose .Lfew, x0
        other_half:
            and x8, x0, #0xffffffff
            cmp w0, #1
            b.hi 1f
            choose .Lfew, x8
            .section .rodata, "a"
        .Lwide:
            .byte 1, 2
            .fill 254, 1, 0
            .byte 3, 2, 1, 3
        .Lbytes:
            .byte 1, 2
            .fill 253, 1, 0
            .byte 3
        .Lfew: .byte 1, 2, 0, 3
        """,
        """
        long signed_byte(long), byte_of_byte(long), negative(long), lower_half(long), other_half(long);
        int check(void)
        {
            CHECK((int)signed_byte(0) == 11 && (int)signed_byte(1) == 12 && (int)signed_byte(2) == -1 && (int)signed_byte(130) == 10);
            CHECK((int)signed_byte(256) == 13 && (int)signed_byte(257) == 12 && (int)signed_byte(258) == -1);
            CHECK((int)byte_of_byte(0) == 11 && (int)byte_of_byte(1) == 12 && (int)byte_of_byte(5) == -1 && (int)byte_of_byte(200) == 10 && (int)byte_of_byte(255) == 13);
            CHECK((int)negative(0) == 11 && (int)negative(2) == -1 && (int)negative((-1L << 32) + 3) == 13);
            CHECK((int)lower_half(0) == 11 && (int)lower_half(1) == 12 && (int)lower_half(2) == -1);
            CHECK((int)other_half(0) == 11 && (int)other_half((5L << 32) + 1) == 12 && (int)other_half(3) == -1);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ATableMayGoByASum(AddressModel model) => Check(
        """
            .globl of_two, never, near_highest, by_lower_half
            .macro choose
            cmp x8, #1
            b.hi 9f
            adrp x9, .Ltable
            add x9, x9, :lo12:.Ltable
            ldrb w10, [x9, x8]
            adr x11, 1f
            add x10, x11, w10, uxtb #2
            br x10
        1:  mov x0, #10
            ret
        2:  mov x0, #11
            ret
        9:  mov x0, #-1
            ret
            .endm
            .macro four
            adrp x9, .Lfour
            add x9, x9, :lo12:.Lfour
            ldrb w10, [x9, x8]
            adr x11, 1f
            add x10, x11, w10, uxtb #2
            br x10
        1:  mov x0, #10
            ret
        2:  mov x0, #11
            ret
        3:  mov x0, #12
            ret
        4:  mov x0, #13
            ret
            .endm

        of_two:
            // x += y & 1 ? 2 : -1; switch (x), of which 3 is the first case
            mov x9, #2
            tst x1, #1
            csinv x9, x9, xzr, ne
            add x8, x9, x0
            sub x8, x8, #3
            choose
        never:
            // if ((unsigned char)x > 200) return -2; switch ((unsigned char)x - 221)
            and x8, x0, #0xff
            cmp x8, #200
            b.hi 8f
            sub x8, x8, #221
            choose
        8:  mov x0, #-2
            ret
        near_highest:
            // if ((int)x > 0x7fffffff - 1) return -2; switch ((unsigned)x - 0x7ffffffe), where 0x80000000 is a case too
            mov w9, #0x7ffffffe
            cmp w0, w9
            b.gt 8b
            sub w8, w0, w9
            four
        by_lower_half:
            // if (x > 4) return -2; switch ((unsigned)x - 3)
            cmp x0, #4
            b.gt 8b
            sub x8, x0, #3
            mov w8, w8
            four
            .section .rodata, "a"
        .Ltable: .byte 0, 2
            .section .rodata.four, "a"
        .Lfour: .byte 0, 2, 4, 6
        """,
        """
        long of_two(long, long), never(long), near_highest(int), by_lower_half(long);
        int check(void)
        {
            CHECK(of_two(4, 0) == 10 && of_two(5, 0) == 11 && of_two(1, 1) == 10 && of_two(2, 1) == 11 && of_two(1, 0) == -1 && of_two(3, 1) == -1);
            CHECK(never(5) == -1 && never(200) == -1 && never(222) == -2);
            CHECK(near_highest(0x7ffffffe) == 10 && near_highest(0x7fffffff) == -2 && near_highest(0x80000000) == 12 && near_highest(0x80000001) == 13);
            CHECK(by_lower_half(3) == 10 && by_lower_half(4) == 11 && by_lower_half(5) == -2 && by_lower_half(5 - (1L << 32)) == 12);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void TheNumberMayBeWrittenAfterItWasKnown(AddressModel model) => Check(
        """
            .globl by_call, by_pointer, by_what_was_there
            .macro choose
            cmp x8, #3
            b.hi 9f
            adrp x9, .Ltable
            add x9, x9, :lo12:.Ltable
            ldrb w10, [x9, x8]
            adr x11, 1f
            add x10, x11, w10, uxtb #2
            br x10
        1:  mov x0, #10
            ret
        2:  mov x0, #11
            ret
        3:  mov x0, #12
            ret
        4:  mov x0, #13
            ret
        9:  mov x0, #-1
            ret
            .endm

        by_call:
            // int k = x & 1; change(&k); switch (k)
            stp x29, x30, [sp, #-32]!
            and w8, w0, #1
            str w8, [sp, #28]
            add x0, sp, #28
            bl change
            ldr w8, [sp, #28]
            ldp x29, x30, [sp], #32
            choose
        by_pointer:
            // int k = x & 1; *(p ? p : &k) = y; switch (k)
            sub sp, sp, #16
            and w8, w0, #1
            str w8, [sp, #12]
            add x9, sp, #12
            cmp x1, #0
            csel x9, x9, x1, eq
            str w2, [x9]
            ldr w8, [sp, #12]
            add sp, sp, #16
            choose
        by_what_was_there:
            stp x29, x30, [sp, #-32]!
            str x0, [sp, #16]
            add sp, sp, #16
            bl 6f
            sub sp, sp, #16
            ldp x29, x30, [sp], #32
            ret
        6:  // What came on the stack is put back where it was
            mov x10, #3
        5:  ldr x8, [sp]
            str x8, [sp]
            subs x10, x10, #1
            b.ne 5b
            ldr x8, [sp]
            choose
            .section .rodata, "a"
        .Ltable: .byte 0, (2b - 1b) / 4, (3b - 1b) / 4, (4b - 1b) / 4
        """,
        """
        void change(int *k) { *k += 2; }
        long by_call(long), by_pointer(long, int *, int), by_what_was_there(long);
        int check(void)
        {
            int other = 0;
            CHECK(by_call(0) == 12 && by_call(1) == 13);
            CHECK(by_pointer(0, 0, 3) == 13 && by_pointer(1, 0, 2) == 12 && by_pointer(1, &other, 7) == 11 && other == 7);
            CHECK(by_what_was_there(3) == 13 && by_what_was_there(4) == -1);
            return 0;
        }
        """,
        model);

    [Fact]
    public void AnotherThreadMayWriteTheNumberBeforeItIsLoaded()
    {
        using var program = Build(
            """
                .globl shared
            shared:
                // atomic_int k = x & 1; switch (atomic_load(&k))
                sub sp, sp, #16
                add x9, sp, #12
                and w8, w0, #1
                stlr w8, [x9]
                ldar w8, [x9]
                add sp, sp, #16
                cmp w8, #3
                b.hi 9f
                adrp x9, .Ltable
                add x9, x9, :lo12:.Ltable
                ldrb w10, [x9, x8]
                adr x11, 1f
                add x10, x11, w10, uxtb #2
                br x10
            1:  mov x0, #10
                ret
            2:  mov x0, #11
                ret
            3:  mov x0, #12
                ret
            4:  mov x0, #13
                ret
            9:  mov x0, #-1
                ret
                .section .rodata, "a"
            .Ltable: .byte 0, 2, 4, 6, 2, 4
            """,
            ["long shared(long); long run(long x) { return shared(x); }"]);
        Assert.Equal(11, program.Call<long>("run", 1L));
        var jumps = program.Linked.Modules.SelectMany(static module => module.Functions).SelectMany(static function => function.Blocks).SelectMany(static block => block.Instructions).OfType<SwitchInst>();
        Assert.Equal(4, jumps.Max(static jump => jump.Cases.Length));
    }

    // Each step has two ways to the one before, or two parts, which are not to be gone one by one
    [Theory]
    [InlineData("csel x10, x8, x9, eq\ncsel x9, x9, x8, eq\nmov x8, x10")]
    [InlineData("add x8, x8, x9\nadd x9, x9, x8")]
    public void ANumberMayComeFromALongChain(string step) => Check(
        $"""
            .globl chosen
        chosen:
            cmp x0, x1
            mov x8, x0
            mov x9, x1
            .rept 40
        {step}
            .endr
            add x8, x8, x9
            cmp x8, #1
            b.hi 9f
            adrp x9, .Ltable
            add x9, x9, :lo12:.Ltable
            ldrb w10, [x9, x8]
            adr x11, 1f
            add x10, x11, w10, uxtb #2
            br x10
        1:  mov x0, #10
            ret
        2:  mov x0, #11
            ret
        9:  mov x0, #-1
            ret
            .section .rodata, "a"
        .Ltable: .byte 0, 2
        """,
        """
        long chosen(long, long);
        int check(void)
        {
            CHECK(chosen(0, 0) == 10 && chosen(2, 3) == -1);
            return 0;
        }
        """);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AnElementForWhatNeverComesMayLeadAnywhere(AddressModel model) => Check(
        """
            .section .text.last, "ax"
            .globl masked, not_compared
        masked:
            // switch (x & 9)
            mov w8, #9
            and w8, w0, w8
            adrp x9, .Lmasked
            add x9, x9, :lo12:.Lmasked
            ldrb w10, [x9, x8]
            adr x11, 1f
            add x10, x11, w10, uxtb #2
            br x10
        1:  mov w0, #10
            ret
        2:  mov w0, #11
            ret
        3:  mov w0, #18
            ret
        4:  mov w0, #19
            ret
        5:
            .section .text.last_too, "ax"
        not_compared:
            // switch (x), which is one of the cases
            adrp x9, .Lnot_compared
            add x9, x9, :lo12:.Lnot_compared
            ldrb w10, [x9, w0, uxtw]
            adr x11, 1f
            add x10, x11, w10, uxtb #2
            br x10
        1:  mov w0, #20
            ret
        2:  mov w0, #23
            ret
        3:
            .section .rodata.not_compared, "a"
        .Lnot_compared: .byte 0, (3b - 1b) / 4, (3b - 1b) / 4, (2b - 1b) / 4
            .section .rodata, "a"
        .Lmasked: .byte 0, (2b - 1b) / 4
            .fill 6, 1, 8
            .byte 4, 6
        """,
        """
        int masked(int), not_compared(int);
        int check(void)
        {
            CHECK(masked(0) == 10 && masked(1) == 11 && masked(8) == 18 && masked(9) == 19 && masked(6) == 10 && masked(-1) == 19);
            CHECK(not_compared(0) == 20 && not_compared(3) == 23);
            return 0;
        }
        """,
        model);

    // Only the code behind the first table shows that there is another one in the same place
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AnotherTableMayTakeThePlaceOfTheFirst(AddressModel model) => Check(
        """
            .globl two_tables, one_from_c, by_distances_too
        // long f(const unsigned char *codes, long x, const void *(*choose)(const void *, const void *))
            .macro table name
            adrp x9, \name
            add x9, x9, :lo12:\name
            str x9, [sp, #40]
            .endm
            .macro next
            ldrb w9, [x19], #1
            ldr x10, [sp, #40]
            ldr x9, [x10, x9, lsl #3]
            br x9
            .endm
            .macro begin
            stp x29, x30, [sp, #-48]!
            stp x19, x20, [sp, #16]
            str x21, [sp, #32]
            mov x19, x0
            mov x20, x1
            mov x21, x2
            .endm
            .macro cases one
        1:  add x20, x20, #1
            next
        2:  lsl x20, x20, #1
            next
        4:  sub x20, x20, #3
            next
        5:  add x20, x20, x20, lsl #1
            next
        6:  table \one
            next
        7:  mov x0, x20
            ldr x21, [sp, #32]
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #48
            ret
            .endm

        two_tables:
            begin
            table .Lone
            next
        3:  table .Ltwo
            next
            cases .Lone
            .section .data.rel.ro, "aw"
            .p2align 3
        .Lone: .quad 1b, 2b, 3b, 7b
        .Ltwo: .quad 4b, 5b, 6b, 7b
            .text

        one_from_c:
            begin
            table .Lthree
            next
        3:  adrp x0, .Lthree
            add x0, x0, :lo12:.Lthree
            adrp x1, .Lfour
            add x1, x1, :lo12:.Lfour
            blr x21
            str x0, [sp, #40]
            next
            cases .Lthree
            .section .data.rel.ro, "aw"
        .Lthree: .quad 1b, 2b, 3b, 7b
        .Lfour: .quad 4b, 5b, 6b, 7b
            .text

        by_distances_too:
            // (the place that the first jump goes by the distances from is one of the elements of the others as well)
            begin
            table .Lfive
            cmp x2, #1
            b.hi 1f
            adrp x9, .Ldistances
            add x9, x9, :lo12:.Ldistances
            ldrb w9, [x9, x2]
            adr x10, 1f
            add x9, x10, w9, uxtb #2
            br x9
        3:  table .Lsix
            next
            cases .Lfive
            .section .data.rel.ro, "aw"
        .Lfive: .quad 1b, 2b, 3b, 7b
        .Lsix: .quad 4b, 5b, 6b, 7b
            .section .rodata, "a"
        .Ldistances: .byte 0, (2b - 1b) / 4
        """,
        """
        long two_tables(const unsigned char *, long, const void *(*)(const void *, const void *)), one_from_c(const unsigned char *, long, const void *(*)(const void *, const void *));
        long by_distances_too(const unsigned char *, long, long);
        static const void *second(const void *one, const void *other) { return other; }
        int check(void)
        {
            static const unsigned char codes[] = { 0, 1, 2, 1, 0, 2, 0, 1, 2, 0, 3 }, first[] = { 0, 1, 0, 3 };
            long x = ((((5 + 1) * 2) * 3 - 3) + 1) * 2 - 3;
            CHECK(two_tables(codes, 5, second) == x && one_from_c(codes, 5, second) == x);
            CHECK(two_tables(first, 5, second) == 13 && one_from_c(first, 5, second) == 13);
            CHECK(by_distances_too(codes, 4, 0) == x && by_distances_too(first, 4, 0) == 13 && by_distances_too(first, 3, 1) == 15);
            return 0;
        }
        """,
        model);

    // The addresses in a table are those of places in a function, which shows only once that function is translated
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void TheTableOfAFunctionThatOnlyDataNamesHasNoFunctions(AddressModel model)
    {
        var log = new WarningLog();
        using var program = Build(
            """
                .globl functions
                .type by_table, %function
            by_table:
                mov x11, x1
                adrp x10, .Ltable
                add x10, x10, :lo12:.Ltable
            1:  cbz x11, 4f
                and x9, x11, #1
                lsr x11, x11, #1
                ldr x9, [x10, x9, lsl #3]
                br x9
            2:  add x0, x0, #1
                b 1b
            3:  lsl x0, x0, #1
                b 1b
            4:  ret
                .size by_table, . - by_table
                .section .data.rel.ro, "aw"
                .p2align 3
            .Ltable: .quad 2b, 3b
            functions: .quad by_table
            """,
            [
                """
                extern long (*const functions[])(long, long);
                int check(void)
                {
                    CHECK(functions[0](3, 5) == (3 * 2 + 1) * 2);
                    return 0;
                }
                """,
            ],
            model,
            log: log);
        Assert.Equal(0, program.Call<int>("check"));
        Assert.Empty(log.Messages);
        Assert.Empty(PartsOf(program, "by_table"));
    }
}
