using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>What functions in assembly call: each other, and functions of C.</summary>
public sealed class MachineCodeCallTests
{
    // ---- Calls ----

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void FunctionsInAssemblyCallEachOtherByTheirRegisters(AddressModel model) => Check(
        """
            .globl run, both_ways, by_jump, even, by_name, near, ends, gcd
        // What they give each other is as they agree: here x9 and x10, the flags, and two registers that C would keep
        run:
            stp x29, x30, [sp, #-32]!
            stp x19, x20, [sp, #16]
            mov x19, x0
            mov x9, x1
            bl twice
            cmp x9, #100
            bl more_if_less
            bl swap_kept
            add x0, x19, x20
            add x0, x0, x9
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        twice:
            lsl x9, x9, #1
            ret
        more_if_less:
            cinc x9, x9, lo
            ret
        swap_kept:
            mov x20, x19
            mov x19, #5
            ret

        // Two that need one another, called from C as well
        even:
            cbz x0, 1f
            sub x0, x0, #1
            stp x30, xzr, [sp, #-16]!
            bl odd
            ldp x30, xzr, [sp], #16
            ret
        1:  mov w0, #1
            ret
        odd:
            cbz x0, 1f
            sub x0, x0, #1
            stp x30, xzr, [sp, #-16]!
            bl even
            ldp x30, xzr, [sp], #16
            ret
        1:  mov w0, #0
            ret

        both_ways:
            // The way back in another register
            mov x15, x30
            bl twice_here
            mov x9, x0
            bl twice
            mov x0, x9
            ret x15
        twice_here:
            mov x16, x30
            add x0, x0, x0
            ret x16

        by_jump:
            mov x9, x30
            add x0, x0, #3
            br x9

        by_name:
            mov x15, x30
            bl alias_of_near
            bl near + 4
            ret x15
        near:
            add x0, x0, #1
            add x0, x0, #10
            ret
            .set alias_of_near, near

        ends:
            // To another function instead of a return, always or under a condition
            tbnz x0, #63, negated
            cmp x0, #10
            b.lo near
            cbz x1, gcd
            b other_file
        negated:
            neg x0, x0
            ret
        gcd:
            cbz x1, 1f
            udiv x9, x0, x1
            msub x9, x9, x1, x0
            mov x0, x1
            mov x1, x9
            b gcd
        1:  ret
        """,
        """
        long run(long, long), both_ways(long), by_jump(long), by_name(long), near(long), ends(long, long), gcd(long, long);
        int even(long);
        long other_file(long a, long b) { return a * b; }

        int check(void)
        {
            CHECK(run(3, 20) == 5 + 3 + 41);
            CHECK(run(3, 60) == 5 + 3 + 120);
            CHECK(even(10) == 1 && even(7) == 0);
            CHECK(both_ways(5) == 20 && by_jump(5) == 8);
            CHECK(by_name(100) == 121 && near(1) == 12);
            CHECK(ends(-9, 0) == 9 && ends(5, 0) == 16 && ends(12, 0) == 12 && ends(12, 3) == 36);
            CHECK(gcd(48, 36) == 12);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionMayLeaveTheStackWhereItsCallerGoesOn(AddressModel model) => Check(
        """
            .globl run, kept
        run:
            // The two that save registers for others, as code that is to be small has them
            mov x15, x30
            bl save
            mov x19, x0
            mov x20, x1
            bl kept
            add x0, x19, x20
            bl restore
            ret x15
        save:
            stp x19, x20, [sp, #-16]!
            ret
        restore:
            ldp x19, x20, [sp], #16
            ret
        kept:
            stp x15, x30, [sp, #-16]!
            bl save
            mov x19, #1000
            mov x20, #1000
            bl restore
            ldp x15, x30, [sp], #16
            ret
        """,
        "long run(long, long); void kept(void); int check(void) { kept(); CHECK(run(3, 4) == 7); CHECK(run(5, 6) == 11); return 0; }",
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ALongFunctionGoesOnForThoseThatBranchToIt(AddressModel model) => Check(
        """
            .macro function name
                .globl \name
                .type \name, %function
            \name:
            .endm
            .macro end name
                .size \name, . - \name
            .endm
            .macro long_part
                .rept 300
                    eor x0, x9, x0, ror #7
                .endr
            .endm

        // With more than eight arguments, the last of which is on the stack, and registers that the two agree on
        function by_branch
            mov x9, #1
            b long
        end by_branch
        function by_condition
            mov x9, #2
            cbnz x0, long
            mov x0, #5
            ret
        end by_condition
        function long
            ldr x10, [sp]
            long_part
            add x0, x0, x10
            ret
        end long

        // What a function keeps for its callers, and puts back before it goes on
        function with_frame
            stp x19, x20, [sp, #-32]!
            str x30, [sp, #16]
            mov x19, x0
            bl by_condition_too
            add x0, x0, x19
            ldr x30, [sp, #16]
            ldp x19, x20, [sp], #32
            mov x9, #3
            b long_and_out
        end with_frame
        function by_condition_too
            add x0, x0, #7
            ret
        end by_condition_too
        function long_and_out
            stp x30, x19, [sp, #-16]!
            mov x19, x0
            long_part
            bl of_c
            add x0, x0, x19
            ldp x30, x19, [sp], #16
            ret
        end long_and_out

        // The frame of the one ends in the other
        function begins
            mov x14, sp
            sub sp, sp, x0, lsl #4
            str x0, [sp]
            mov x9, #4
            b ends
        end begins
        function ends
            ldr x0, [sp]
            long_part
            mov sp, x14
            ret
        end ends

        // Each goes on in the other, more often than a stack has room for
        function there
            subs x1, x1, #1
            b.eq 1f
            add x0, x0, #1
            b back
        1:  .rept 300
                nop
            .endr
            ret
        end there
        function back
            add x0, x0, #2
            b there
            .rept 300
                nop
            .endr
        end back

        // The same by way of a jump
        function around
            b jumping
        1:  add x0, x0, #3
            b jumping
        end around
        function jumping
            subs x1, x1, #1
            b.eq 1f
            adr x9, around + 4
            br x9
        1:  mov x9, #8
            long_part
            ret
        end jumping

        // Where a function goes on in the same of the stack and of the registers with something else in them
        function other_way_back
            mov x15, x30
            mov x30, #42
            mov x9, #5
            b uses_all
        end other_way_back
        function uses_all
            long_part
            add x0, x0, x30
            ret x15
        end uses_all
        function some_stack
            mov x14, sp
            mov x9, #6
            b stack_on_some_ways
        end some_stack
        function stack_on_some_ways
            long_part
            tbz x0, #0, 1f
            str x0, [sp, #-32]!
            ldr x0, [sp]
            mov sp, x14
        1:  ret
        end stack_on_some_ways
        function takes
            ldxr x10, [x1]
            mov x9, #7
            cbz x10, 1f
            b stores
        1:  clrex
            mov x0, #0
            ret
        end takes
        function stores
            add x10, x10, x0
            stxr w11, x10, [x1]
            cbnz w11, takes
            long_part
            ret
        end stores
        """,
        """
        u64 by_branch(u64, u64, u64, u64, u64, u64, u64, u64, u64);
        u64 by_condition(u64, u64, u64, u64, u64, u64, u64, u64, u64);
        u64 with_frame(u64);
        u64 begins(u64);
        u64 there(u64, u64), around(u64, u64), other_way_back(u64), some_stack(u64), takes(u64, u64 *);
        u64 of_c(u64 x) { return x * 3; }
        static u64 mixed(u64 x, u64 by) { for (int i = 0; i < 300; i++) x = by ^ (x >> 7 | x << 57); return x; }
        int check(void)
        {
            CHECK(by_branch(10, 0, 0, 0, 0, 0, 0, 0, 9) == mixed(10, 1) + 9);
            CHECK(by_condition(10, 0, 0, 0, 0, 0, 0, 0, 9) == mixed(10, 2) + 9);
            CHECK(by_condition(0, 0, 0, 0, 0, 0, 0, 0, 9) == 5);
            CHECK(with_frame(100) == mixed(207, 3) * 3 + 207);
            CHECK(begins(6) == mixed(6, 4));
            CHECK(begins(6) == mixed(6, 4));
            CHECK(there(1, 3000001) == 9000001);
            CHECK(around(1, 3000001) == mixed(9000001, 8));
            CHECK(other_way_back(8) == mixed(8, 5) + 42);
            for (int i = 0; i < 1000; i++) CHECK(some_stack(i) == mixed(i, 6));
            u64 place = 30;
            CHECK(takes(12, &place) == mixed(12, 7) && place == 42);
            place = 0;
            CHECK(takes(12, &place) == 0 && place == 0);
            return 0;
        }
        """,
        model);

    [Fact]
    public void FunctionsOfOtherFilesAreCalledByName()
    {
        // A name that is weak and defined, one that is strong elsewhere, and one that nothing defines
        var first = Object(
            """
                .globl run, common
                .weak missing, common_weak
            run:
                stp x29, x30, [sp, #-16]!
                bl one_more
                bl one_more + 4
                bl common_weak
                adrp x9, :got:missing
                ldr x9, [x9, :got_lo12:missing]
                cbz x9, 1f
                bl missing
            1:  ldp x29, x30, [sp], #16
                b in_c
            common_weak:
                mov x0, #0
                ret
            """, "first.o");
        var second = Object(".globl one_more, common_weak\none_more: add x0, x0, #1\nadd x0, x0, #100\nret\ncommon_weak: lsl x0, x0, #1\nret", "second.o");
        var c = Clang.CompileToModule("long run(long); long in_c(long x) { return x + 1000; } long start(long x) { return run(x); }", Clang.TripleAArch64, []);
        using var program = Build([first, second, c]);
        Assert.Equal(1412L, program.Call<long>("start", 5L));
    }

    [Fact]
    public void ACallOfAWeakNameThatNothingDefinesEndsTheProgram()
    {
        using var program = Build(
            ".globl run\n.weak missing\nrun: stp x29, x30, [sp, #-16]!\ncbz x0, 1f\nbl missing\n1: ldp x29, x30, [sp], #16\nret",
            ["void run(long); void start(long x) { run(x); }"]);
        program.Call("start", 0L);
        Assert.ThrowsAny<Exception>(() => program.Call("start", 1L));
    }

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionOfCGetsWhatItsTypeSays(AddressModel model) => Check(
        """
            .globl run, of_machine_code
        run:
            stp x29, x30, [sp, #-48]!
            stp x19, x20, [sp, #16]
            str x21, [sp, #32]
            mov x19, x0
            bl of_machine_code
            ldr x21, [sp, #32]
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #48
            ret
        of_machine_code:
            // (the same, for one that machine code calls: such a function has no variables of its own)
            stp x29, x30, [sp, #-16]!
            // Narrow numbers, and what C gives back of them
            mov x0, #-1
            mov x1, #0x1ff
            bl narrow
            str x0, [x19]
            // Two on the stack, one of 128 bits after another
            sub sp, sp, #48
            mov x9, #9
            str x9, [sp]
            mov x9, #10
            mov x10, #11
            stp x9, x10, [sp, #16]
            mov w9, #-12
            str w9, [sp, #32]
            mov x0, #1
            mov x1, #2
            mov x2, #3
            mov x3, #4
            mov x4, #5
            mov x5, #6
            mov x6, #7
            mov x7, #8
            bl many
            add sp, sp, #48
            stp x0, x1, [x19, #8]
            // Results: a pair, one of 128 bits, one in memory that this function gives
            mov x0, #21
            bl pair
            stp x0, x1, [x19, #24]
            mov x0, #22
            bl wide
            stp x0, x1, [x19, #40]
            add x8, x19, #56
            mov x0, #23
            bl large
            // A name that is only another for a function
            mov x0, #24
            bl other_name
            str x0, [x19, #80]
            // A structure that is all of small ones
            mov x0, #25
            bl packed
            stp x0, x1, [x19, #88]
            ldp x29, x30, [sp], #16
            ret
        """,
        """
        void run(u64 *), of_machine_code(void);
        signed char narrow(signed char a, unsigned char b) { return (signed char)(a + b); }
        struct two { u64 a, b; };
        struct two pair(u64 x) { return (struct two){ x, x + 1 }; }
        unsigned __int128 wide(u64 x) { return ((unsigned __int128)x << 64) | (x + 1); }
        struct three { u64 a, b, c; };
        struct three large(u64 x) { return (struct three){ x, x + 1, x + 2 }; }
        struct small { short a; int b; unsigned char c; };
        struct small packed(int x) { return (struct small){ (short)x, x + 1, (unsigned char)(x + 2) }; }
        struct two many(int a, int b, int c, int d, int e, int f, int g, long h, long i, __int128 j, int k)
        {
            return (struct two){ a + b * 10 + c * 100 + d * 1000 + e * 10000 + f * 100000 + g * 1000000 + h * 10000000 + i * 100000000, (u64)j * 100 + (u64)(j >> 64) + k };
        }
        long named(long x) { return x * 2; }
        extern __typeof(named) other_name __attribute__((alias("named")));

        int check(void)
        {
            u64 r[13] = { 0 };
            run(r);
            CHECK((signed char)r[0] == -2);
            CHECK(r[1] == 987654321 && r[2] == 1000 + 11 - 12);
            CHECK(r[3] == 21 && r[4] == 22);
            CHECK(r[5] == 23 && r[6] == 22);
            CHECK(r[7] == 23 && r[8] == 24 && r[9] == 25);
            CHECK(r[10] == 48);
            struct small small;
            __builtin_memcpy(&small, &r[11], sizeof small);
            CHECK(small.a == 25 && small.b == 26 && small.c == 27);
            return 0;
        }
        """,
        model);

    // ---- Calls through pointers ----

    /// <summary>
    /// A function that puts a register back after a call has the caller find it, though what it called wrote there. (The
    /// caller does not know which function it is, and takes all registers from it.)
    /// </summary>
    [Fact]
    public void WhatAFunctionPutsBackIsThereForWhoeverCallsItByAPointer() => Check(
        """
            .globl through, keeps, keeps_vector
        through:
            stp x29, x30, [sp, #-16]!
            mov x9, x0
            mov x0, x1
            fmov d0, x2
            blr x9
            fmov x1, d0
            add x0, x0, x1
            ldp x29, x30, [sp], #16
            ret
        keeps:
            stp x19, x30, [sp, #-16]!
            mov x19, x0
            bl two_numbers
            mov x0, x19
            ldp x19, x30, [sp], #16
            fmov d0, xzr
            ret
        keeps_vector:
            stp d8, d9, [sp, #-32]!
            str x30, [sp, #16]
            mov v8.16b, v0.16b
            bl two_reals
            mov v0.16b, v8.16b
            ldr x30, [sp, #16]
            ldp d8, d9, [sp], #32
            mov x0, #0
            ret
        """,
        """
        struct { long a, b; } typedef numbers;
        struct { double a, b; } typedef reals;
        numbers two_numbers(void) { return (numbers){ 77, 78 }; }
        reals two_reals(void) { return (reals){ 7, 8 }; }
        long through(void *, long, long);
        extern char keeps[], keeps_vector[];
        int check(void)
        {
            CHECK(through(keeps, 5, 6) == 5);
            CHECK(through(keeps_vector, 5, 6) == 6);
            return 0;
        }
        """);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void APointerMayBeOfAFunctionOfEither(AddressModel model) => Check(
        """
            .globl call_1, call_9, call_large, call_twice, call_and_count, add_five, address_of_own, by_constant, each
        call_1:
            // call_1(function, argument)
            mov x9, x0
            mov x0, x1
            br_with_frame:
            stp x29, x30, [sp, #-16]!
            blr x9
            ldp x29, x30, [sp], #16
            ret
        call_9:
            stp x29, x30, [sp, #-32]!
            mov x9, x0
            mov x10, #9
            str x10, [sp, #-16]!
            mov x0, #1
            mov x1, #2
            mov x2, #3
            mov x3, #4
            mov x4, #5
            mov x5, #6
            mov x6, #7
            mov x7, #8
            blr x9
            add sp, sp, #16
            ldp x29, x30, [sp], #32
            ret
        call_large:
            // call_large(result, function)
            stp x29, x30, [sp, #-16]!
            mov x8, x0
            mov x9, x1
            mov x0, #40
            blr x9
            ldp x29, x30, [sp], #16
            ret
        call_twice:
            stp x29, x30, [sp, #-32]!
            stp x19, x20, [sp, #16]
            mov x19, x0
            mov x0, x1
            blr x19
            blr x19
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        call_and_count:
            // What is called has x4 and x0 as they were at its end, though others that it calls have not
            stp x29, x30, [sp, #-16]!
            mov x4, #100
            adr x9, keeps_4
            adr x10, keeps_0
            cmp x1, #0
            csel x9, x9, x10, eq
            blr x9
            add x0, x0, x4
            ldp x29, x30, [sp], #16
            ret
        keeps_4:
            mov x15, x30
            mov x12, x4
            bl writes_4
            mov x4, x12
            ret x15
        writes_4:
            mov x4, #7
            ret
        keeps_0:
            mov x15, x30
            mov x12, x0
            mov x0, #5
            bl reads_0
            mov x0, x12
            ret x15
        reads_0:
            add x13, x0, #1
            ret
        add_five:
            add x0, x0, #5
            ret
        hidden:
            // (of a function that no C knows)
            add x0, x0, #7
            ret
        address_of_own:
            adr x0, hidden
            ret
        by_constant:
            mov x15, x30
            adr x9, hidden
            blr x9
            ret x15
        each:
            // Through a table, as an interpreter does
            stp x29, x30, [sp, #-32]!
            stp x19, x20, [sp, #16]
            adrp x19, table
            add x19, x19, :lo12:table
            mov x20, #4
        1:  ldr x9, [x19], #8
            blr x9
            subs x20, x20, #1
            b.ne 1b
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #32
            ret

            .section .data.rel.ro, "aw"
            .p2align 3
        table:
            .quad hidden, add_five, twice, never_named
        """,
        """
        struct three { u64 a, b, c; };
        long call_1(void *, long), call_9(void *), call_twice(void *, long), call_and_count(long, long), add_five(long), by_constant(long), each(long);
        void call_large(struct three *, void *);
        void *address_of_own(void);
        long twice(long x) { return x * 2; }
        long never_named(long x) { return x + 1000; }
        static int narrow(int x) { return x - 1; }
        static void nothing(void) { }
        static long nine(int a, int b, int c, int d, int e, int f, int g, int h, long i) { return a + b + c + d + e + f + g + h * 10 + i * 100; }
        static struct three large(u64 x) { return (struct three){ x, x + 1, x + 2 }; }
        struct two { u64 a, b; };
        struct two pair(u64 x) { return (struct two){ x + 1, x }; }

        int check(void)
        {
            CHECK(call_1(twice, 21) == 42);
            CHECK(call_1(narrow, 21) == 20);
            CHECK(call_1(pair, 21) == 22);
            call_1(nothing, 0);
            CHECK(call_1(add_five, 1) == 6);
            CHECK(call_1(address_of_own(), 1) == 8);
            CHECK(call_9(nine) == 28 + 80 + 900);
            struct three three;
            call_large(&three, large);
            CHECK(three.a == 40 && three.b == 41 && three.c == 42);
            CHECK(call_twice(twice, 3) == 12 && call_twice(add_five, 3) == 13);
            CHECK(by_constant(1) == 8);
            CHECK(call_and_count(20, 0) == 120 && call_and_count(20, 1) == 120);
            CHECK(each(1) == (1 + 7 + 5) * 2 + 1000);
            // (what machine code has the address of is a function of C to C)
            long (*volatile five)(long) = add_five;
            CHECK(five(1) == 6);
            return 0;
        }
        """,
        model);

    /// <summary>
    /// C calls what a pointer is that machine code has given it, as its type says, also where the function has no name in C. (So
    /// OpenSSL chooses the function for a processor.)
    /// </summary>
    [Theory]
    [MemberData(nameof(ModelsAndModes), MemberType = typeof(MachineCodeProgram))]
    public void CCallsFunctionsThatItDoesNotDeclare(AddressModel model, StateMode mode) => Check(
        """
            .globl choose, declared_with_nothing
        declared_with_nothing:
            sub x0, x0, x1
            ret
        choose:
            // choose(number, place): the place has the address of one of the functions then
            adr x9, sum
            adr x10, last
            adr x11, large
            adr x12, two
            cmp x0, #1
            csel x9, x9, x10, lt
            csel x9, x9, x11, le
            cmp x0, #2
            csel x9, x9, x12, lt
            b.lt 1f
            adrp x10, places
            add x10, x10, :lo12:places
            ldr x9, [x10, x0, lsl #3]
        1:  str x9, [x1]
            ret
        sum:
            add x0, x0, x1
            ret
        last:
            // The ninth and the tenth argument, with registers that have to be kept, and a call of a function of C
            stp x29, x30, [sp, #-32]!
            stp x19, x20, [sp, #16]
            ldr x19, [sp, #32]
            ldrb w20, [sp, #40]
            mov x0, x19
            bl twice
            add x0, x0, x20
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        large:
            stp x0, x1, [x8]
            str x2, [x8, #16]
            ret
        two:
            // (a pair, a pointer, a number of 128 bits, one that is extended with its sign)
            add x0, x0, x1
            ldr x9, [x2]
            add x0, x0, x9
            adds x1, x4, x5
            sxtw x6, w6
            add x1, x1, x6
            ret
        leaves:
            sub sp, sp, #4080
            bl jump
            ret
        nothing:
            mov x9, #77
            str x9, [x0]
            ret
        stores:
            stp x1, x2, [x0]
            str x3, [x0, #16]
            ret
            .section .rodata
            .p2align 3
        places:
            .quad sum, last, large, two, leaves, nothing, stores
        """,
        """
        typedef u64 jmp_buf[32];
        int setjmp(jmp_buf);
        _Noreturn void longjmp(jmp_buf, int);
        struct three { u64 a, b, c; };
        struct two { u64 a, b; };
        void choose(long, void *), declared_with_nothing(void);
        static jmp_buf back;
        void jump(void) { longjmp(back, 1); }
        u64 twice(u64 x) { return x * 2; }
        static long of_c(long a, long b) { return a - b; }
        static int narrow(int a, int b) { return a - b; }

        typedef long sums(long, long);
        static sums *volatile passed;
        __attribute__((noinline)) static long passes_on(long a, long b)
        {
            volatile char room[1000];
            room[a & 7] = 1;
            __attribute__((musttail)) return passed(a, b);
        }
        __attribute__((noinline)) static u64 place(void) { volatile char here = 0; return (u64)&here; }
        static long passes(sums *function, long a, long b) { return function(a, b) + 1; }

        int check(void)
        {
            sums *sum;
            choose(0, &sum);
            CHECK(sum(20, 22) == 42);
            CHECK(passes(sum, 1, 2) == 4 && passes(of_c, 1, 2) == 0);
            CHECK(passes((sums *)declared_with_nothing, 5, 2) == 4);
            u64 (*last)(int, int, int, int, int, int, int, int, u64, unsigned char);
            choose(1, &last);
            CHECK(last(1, 2, 3, 4, 5, 6, 7, 8, 1000, 9) == 2009);
            struct three (*large)(u64, u64, u64);
            choose(2, &large);
            struct three three = large(4, 5, 6);
            CHECK(three.a == 4 && three.b == 5 && three.c == 6);
            struct two (*two)(struct two, u64 *, unsigned __int128, int);
            choose(3, &two);
            u64 number = 100;
            struct two pair = two((struct two){ 1, 2 }, &number, ((unsigned __int128)30 << 64) | 20, -7);
            CHECK(pair.a == 103 && pair.b == 43);
            void (*leaves)(void);
            choose(4, &leaves);
            for (volatile int i = 0; i < 1000; i++) if (!setjmp(back)) leaves();
            void (*nothing)(u64 *);
            choose(5, &nothing);
            nothing(&number);
            CHECK(number == 77);
            // (its first argument is an address as that of the result of the other is, and in another register)
            void (*stores)(struct three *, u64, u64, u64);
            choose(6, &stores);
            stores(&three, 7, 8, 9);
            CHECK(three.a == 7 && three.b == 8 && three.c == 9);
            return 0;
        }

        long wrong(int i) { static u64 numbers[8]; passed = i == 0 ? (sums *)narrow : (sums *)numbers; return passed(1, 2); }
        long tail(void)
        {
            choose(0, (void *)&passed);
            long sum = passes_on(1, 2);
            passed = of_c;
            return sum + passes_on(30, 10);
        }
        long left_on_stack(void)
        {
            choose(0, (void *)&passed);
            u64 before = place();
            for (int i = 0; i < 10; i++) passes_on(i, 1);
            return before - place();
        }
        """,
        model,
        mode,
        static program =>
        {
            Assert.Equal(23, program.Call<long>("tail"));
            Assert.Equal(0, program.Call<long>("left_on_stack"));
            Assert.Empty(MethodCode.ObjectsAtJumps(program));
            // (these are of no machine code)
            Assert.ThrowsAny<TrapException>(() => program.Call<long>("wrong", 0));
            Assert.ThrowsAny<TrapException>(() => program.Call<long>("wrong", 1));
        });

    [Theory]
    [InlineData("", false)]
    [InlineData("void *there = hidden;", true)]
    [InlineData("void of_any_type(void); void *there = of_any_type;", true)]
    public void OnlyAProgramWithAPointerToMachineCodeLooksForIt(string variable, bool isThere)
    {
        using var program = Build(
            ".globl shown, hidden, of_any_type\nshown: b hidden\nhidden: ret\nof_any_type: ret",
            [$"void shown(long); void hidden(); void *known = shown; {variable} void run(void (*function)(long)) {{ function(1); }}"]);
        var call = Assert.Single(program.Linked.Modules.SelectMany(static module => module.Functions).Where(static function => function.Name == "run")
            .SelectMany(static function => function.Blocks).SelectMany(static block => block.Instructions).OfType<CallInst>());
        Assert.Equal(isThere, call.ForMachineCode is not null);
    }

    /// <summary>Each file of C has its own pointer to a function that it declares as another file does not.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void FilesOfCMayDeclareAFunctionWithDifferentTypes(AddressModel model)
    {
        using var program = Build(
            """
            .globl call, sum
            call:
                mov x9, x0
                mov x0, x1
                mov x1, x2
                stp x29, x30, [sp, #-16]!
                blr x9
                ldp x29, x30, [sp], #16
                ret
            sum:
                add x0, x0, x1
                ret
            """,
            [
                "long call(long (*)(long, long), long, long), sum(long, long); long of_numbers(long x) { return call(sum, x, 2); }",
                "char *call(char *(*)(char *, long), char *, long), *sum(char *, long); long of_a_pointer(long x) { return (long)call(sum, (char *)x, 3); }",
                "int call(int (*)(void), long, long), sum(void); int of_nothing(void) { return call(sum, 4, 5); }",
            ],
            model);
        Assert.Equal(12, program.Call<long>("of_numbers", 10L));
        Assert.Equal(13, program.Call<long>("of_a_pointer", 10L));
    }

    [Fact]
    public void APointerThatIsOfNoFunctionEndsTheProgram()
    {
        using var program = Build(
            ".globl call\ncall: stp x29, x30, [sp, #-16]!\nblr x0\nldp x29, x30, [sp], #16\nret",
            ["void call(void *); static int number; void run(int i) { call(i == 0 ? (void *)0 : i == 1 ? (void *)&number : (void *)12345); }"]);
        for (int i = 0; i < 3; i++)
        {
            Assert.ThrowsAny<Exception>(() => program.Call("run", i));
        }
    }

    // ---- What there is not ----

    [Fact]
    public void WhatOfCallsIsNotTranslatedIsTold()
    {
        var error = Problems(
            """
                .globl variadic, twice, data, inside, nowhere, table, coroutine, own, by_table, around, either, kept, others
                .macro framed target
                stp x29, x30, [sp, #-16]!
                bl \target
                ldp x29, x30, [sp], #16
                ret
                .endm
            variadic: framed printf
            twice: framed setjmp
            data: framed number
            inside: framed sine+4
            nowhere: framed after_the_end
            coroutine:
                ldr x9, [x0]
                mov sp, x9
                ret
            own:
                ldr x30, [x0]
                cbz x30, 1f
                br x30
            1:  ret
            by_table:
                // (of numbers, and not of places)
                adrp x9, numbers
                add x9, x9, :lo12:numbers
                ldr x9, [x9, x0, lsl #3]
                br x9
            around:
                // (the other function would go on here, and not where this one was called)
                mov x15, x30
                adr x30, 1f
                b by_itself
            1:  ret x15
            either:
                adr x9, 1f
                cmp x0, #0
                csel x30, x9, x30, eq
                ret
            1:  ret x15
            kept:
                // (what is in memory of others is not looked up)
                adr x9, 1f
                str x9, [x0]
                ldr x9, [x0]
                ret x9
            1:  ret
            others:
                ret x15
            by_itself:
                cbz x0, by_itself
                b nothing
                .section .rodata
            numbers: .quad 1, 2, 3
                .text
            after_the_end:
            """,
            """
            int printf(const char *, ...);
            double sine(double x) { return x; }
            int setjmp(u64 *);
            int number;
            void nothing(void) { }
            void variadic(void), twice(void), data(void), nowhere(void), coroutine(void *), own(void *), by_table(long), inside(void), around(void), either(void *), kept(void *), others(void);
            void run(u64 *b) { printf("%d", number); setjmp(b); variadic(); twice(); data(); nowhere(); coroutine(b); own(b); by_table(1); inside(); around(); either(b); kept(b); others(); }
            """);
        Assert.Contains("a call from machine code of a function of the host that takes any number of arguments\n      in variadic (test.o, variadic+0x4: of printf)", error.Message);
        Assert.Contains("a call from machine code of a function that returns twice\n      in twice (test.o, twice+0x4: of setjmp)", error.Message);
        Assert.Contains("a call from machine code of what is no function\n      in data (test.o, data+0x4: of number), nowhere (test.o, nowhere+0x4: at after_the_end), inside (test.o, inside+0x4: of sine)", error.Message);
        Assert.Contains("a switch of machine code to another stack\n      in coroutine (test.o, coroutine+0x4)", error.Message);
        Assert.Contains("a jump of machine code through a register that no table explains\n      in own (test.o, own+0x8: x30 is loaded from memory), by_table (test.o, by_table+0xc: x9 is loaded from memory)", error.Message);
        Assert.Contains("a return of machine code to a place that is one of the function's own, or its caller's\n      in either (test.o, either+0xc), around (test.o, by_itself+0x4)", error.Message);
        Assert.Contains("a return of machine code by a register of which it is not known that it has the way back\n      in either (test.o, either+0x10), kept (test.o, kept+0xc), others (test.o, others)", error.Message);
        Assert.Equal(13, error.Problems.Count);
    }

    // ---- Signals ----

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AnInstructionThatTheProcessorLacksTellsAProgramThatHandlesIt(AddressModel model) => Check(
        """
            .globl probe, probe_deep, present
        probe:
            cntb x0
            ret
        probe_deep:
            stp x29, x30, [sp, #-16]!
            str x0, [sp, #-16]!
            bl probe
            add sp, sp, #16
            ldp x29, x30, [sp], #16
            ret
        present:
            crc32b w0, w0, w0
            ret
        """,
        """
        typedef u64 jmp_buf[32];
        int setjmp(jmp_buf);
        _Noreturn void longjmp(jmp_buf, int);
        long probe(void), probe_deep(long), present(int);
        static jmp_buf back;
        static int signals, codes;
        // (musl's calls the handler of the program)
        void __rilica_fault(int signal, int code) { signals += signal; codes += code; longjmp(back, 1); }
        static int has(long (*f)(void)) { if (setjmp(back)) return 0; f(); return 1; }

        int check(void)
        {
            CHECK(!has(probe) && signals == 4 && codes == 1);
            if (!setjmp(back)) { probe_deep(3); return __LINE__; }
            CHECK(signals == 8);
            present(1);
            CHECK(signals == 8);
            return 0;
        }
        """,
        model);
}
