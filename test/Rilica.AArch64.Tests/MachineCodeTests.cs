using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.TestSupport;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>Programs of C and of assembly: what the one gives the other.</summary>
public sealed class MachineCodeTests
{
    // ---- Arguments and results ----

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ArgumentsAndResultsAreInTheRegistersThatCPutsThemIn(AddressModel model) => Check(
        """
            .text
            .globl none, eighth, narrow, truth, pair, after_odd, after_even, low, high, swapped, packed_pair, large, moved, among_reals, set
        none:
            mov x0, #7
            ret
        eighth:
            sub x0, x7, x6
            ret
        narrow:
            // What is above a narrow number is not the caller's to say
            sxtb x0, w0
            add x0, x0, w1, uxth
            add x0, x0, w2, sxth
            ret
        truth:
            tst w0, #1
            cset w0, eq
            // (nothing above the lowest byte is looked at)
            orr w0, w0, #0xff00
            ret
        pair:
            mov x1, x0
            mov x0, #1
            ret
        after_odd:
            // One in x0, so the pair is in x2 and x3 and what follows in x4
            eor x0, x2, x3
            add x0, x0, x4
            ret
        after_even:
            eor x0, x2, x3
            ret
        low:
            ret
        high:
            mov x0, x1
            ret
        swapped:
            mov x9, x0
            mov x0, x1
            mov x1, x9
            ret
        packed_pair:
            lsr x1, x0, #32
            add w0, w0, w1
            ret
        large:
            // The caller says in x8 where the result goes
            stp x0, x1, [x8]
            add x9, x0, x1
            str x9, [x8, #16]
            ret
        moved:
            add x0, x0, w1, sxtw #2
            ret
        among_reals:
            mov x0, x1
            ret
        set:
            str w1, [x0]
            ret
        """,
        """
        int none(void);
        long eighth(long, long, long, long, long, long, long, long);
        long narrow(signed char, unsigned short, short);
        _Bool truth(_Bool);
        __int128 pair(long);
        u64 after_odd(int, unsigned __int128, long);
        u64 after_even(int, int, unsigned __int128);
        u64 low(unsigned __int128);
        u64 high(unsigned __int128);
        struct two { u64 a, b; };
        struct two swapped(struct two);
        struct halves { int a, b; };
        int packed_pair(struct halves);
        struct three { u64 a, b, c; };
        struct three large(u64, u64);
        const int *moved(const int *, int);
        long among_reals(double, long, float, long);
        void set(int *, int);

        int check(void)
        {
            CHECK(none() == 7);
            CHECK(eighth(1, 2, 3, 4, 5, 6, 70, 800) == 730);
            CHECK(narrow(-5, 65535, -300) == -5 + 65535 - 300);
            CHECK(!truth(1) && truth(0));
            CHECK(pair(5) == ((__int128)5 << 64) + 1);
            unsigned __int128 wide = ((unsigned __int128)0xF0F0 << 64) | 0x1111;
            CHECK(after_odd(1, wide, 3) == (0xF0F0 ^ 0x1111) + 3);
            CHECK(after_even(1, 2, wide) == (0xF0F0 ^ 0x1111));
            CHECK(low(wide) == 0x1111 && high(wide) == 0xF0F0);
            struct two two = swapped((struct two){ 1, 2 });
            CHECK(two.a == 2 && two.b == 1);
            CHECK(packed_pair((struct halves){ -3, 5 }) == 2);
            struct three three = large(10, 20);
            CHECK(three.a == 10 && three.b == 20 && three.c == 30);
            int numbers[4] = { 1, 2, 3, 4 };
            CHECK(*moved(numbers + 3, -2) == 2);
            CHECK(among_reals(1.5, 8, 2.5f, 9) == 9);
            set(&numbers[1], 77);
            CHECK(numbers[0] == 1 && numbers[1] == 77 && numbers[2] == 3);
            return 0;
        }
        """,
        model);

    [Fact]
    public void AFunctionIsTranslatedForEachTypeThatCHasForIt()
    {
        // In one file it is a number that is returned, in another a structure of two
        using var program = Build(
            """
                .globl both
            both:
                mov x1, #3
                add x0, x0, #1
                ret
            """,
            [
                "long both(long); long one(long x) { return both(x); } long (*of_one(void))(long) { return both; }",
                "struct two { long a, b; }; struct two both(char *); long two(long x) { struct two t = both((char *)x); return t.a * 10 + t.b; }",
                "long (*of_one(void))(long); long through(long x) { return of_one()(x); }",
            ]);
        Assert.Equal(6L, program.Call<long>("one", 5L));
        Assert.Equal(63L, program.Call<long>("two", 5L));
        Assert.Equal(6L, program.Call<long>("through", 5L));
    }

    [Fact]
    public void AStructureThatIsReturnedInMemoryIsNoFirstArgument()
    {
        // (the IR has the address of either as the first of two pointers, but that of the structure is in x8)
        using var program = Build(
            """
                .globl put
            put:
                mov x9, #7
                str x9, [x0]
                ret
            """,
            [
                "struct large { long a, b, c; }; struct large put(long *); long returned(void) { long v = 0; put(&v); return v; }",
                "void put(long *, long *); long taken(void) { long a = 0, b = 0; put(&a, &b); return a * 10 + b; }",
            ]);
        Assert.Equal(7L, program.Call<long>("returned"));
        Assert.Equal(70L, program.Call<long>("taken"));
    }

    [Fact]
    public void ADeclarationWithoutAPrototypeIsOfTheTypesOfItsCalls()
    {
        using var program = Build(
            """
                .globl add_first, unused
            add_first:
                add x0, x0, x1
                ret
            unused:
                ret
            """,
            [
                "long add_first(); long two(long x) { return add_first(x, 2L); } long three(long x) { return add_first(x, 5L, 6L) + add_first(x, 7L, 8L); }",
            ]);
        Assert.Equal(12L, program.Call<long>("two", 10L));
        Assert.Equal(32L, program.Call<long>("three", 10L));
    }

    /// <summary>Its variable arguments are where others are, so it is a function of the types of each call.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionThatIsDeclaredWithAnyNumberOfArgumentsIsOfTheTypesOfItsCalls(AddressModel model) => Check(
        """
            .globl sum, never
        sum:
            // (the number of those after the first: whole numbers, with the ninth and the tenth on the stack)
            cbz w0, 9f
            stp x1, x2, [sp, #-64]!
            stp x3, x4, [sp, #16]
            stp x5, x6, [sp, #32]
            str x7, [sp, #48]
            ldr x8, [sp, #64]
            str x8, [sp, #56]
            mov x9, sp
            mov x10, #0
        1:  ldr x11, [x9], #8
            add x10, x10, x11
            subs w0, w0, #1
            b.ne 1b
            add sp, sp, #64
            mov x0, x10
            ret
        9:  mov x0, #-1
            ret
        never:
            ret
        """,
        """
        long sum(int n, ...);
        void never(void *, ...);
        static __attribute__((noinline)) long by_type(int n, long a, long b)
        {
            long (*sums)(int, long, long, int, int) = (long (*)(int, long, long, int, int))(void *)sum;
            return sums(n, a, b, 5, 6);
        }

        int check(void)
        {
            CHECK(sum(0) == -1 && sum(1, 7L) == 7 && sum(3, 1L, 2L, 3L) == 6);
            CHECK(sum(8, 1L, 2L, 3L, 4L, 5L, 6L, 7L, 100L) == 128);
            CHECK(sum(2, 1L, 2L, 0.5) == 3);
            CHECK(by_type(2, 30, 12) == 42);
            return 0;
        }
        """,
        model);

    // ---- Code ----

    [Fact]
    public void EntriesShareCodeAndReturnByAnyRegister() => Check(
        """
            .globl by_two, by_three, elsewhere, weak_one
        by_two:
            mov w9, #2
            b 1f
        by_three:
            mov w9, #3
        1:  mul w0, w0, w9
            mov x15, x30
            ret x15
        elsewhere:
            cbz w0, 2f
            ret
            .section .text.other, "ax", %progbits
        2:  mov w0, #42
            ret
            .text
            .weak weak_one
        weak_one:
            mov w0, #1
            ret
        """,
        """
        int by_two(int), by_three(int), elsewhere(int), weak_one(void);
        int check(void)
        {
            CHECK(by_two(21) == 42 && by_three(21) == 63);
            CHECK(elsewhere(5) == 5 && elsewhere(0) == 42);
            CHECK(weak_one() == 1);
            return 0;
        }
        """);

    [Fact]
    public void AWeakFunctionGivesWayToAnother()
    {
        const string assembly =
            """
                .weak ours, theirs
            ours:
                mov w0, #1
                ret
            theirs:
                mov w0, #1
                ret
                .globl also_ours, strong
            also_ours:
                mov w0, #3
                ret
            strong:
                mov w0, #4
                ret
            """;
        using var program = Build(
            assembly,
            [
                "int ours(void); int theirs(void) { return 2; } __attribute__((weak)) int strong(void) { return 5; }",
                "int ours(void), theirs(void), also_ours(void), strong(void); int run(void) { return ours() * 1000 + theirs() * 100 + also_ours() * 10 + strong(); }",
            ]);
        Assert.Equal(1234, program.Call<int>("run"));
    }

    // ---- Data and addresses ----

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AnAddressIsTheSameByEveryWayThatItIsCopiedOn(AddressModel model) => Check(
        """
            .globl moved, turned, masked, summed, in_a_loop, different
            // The address is one that a block above has, to which two ways lead: that it is the same by both is known only
            // when all of the function has been looked at
            .macro by_two_ways name, first, second
        \name:
            adrp x10, of_c
            add x10, x10, :lo12:of_c
            mov x11, #-1
            tbz w1, #0, 1f
            mov x9, x2
        1:  tbz w1, #0, 2f
            \first
            b 3f
        2:  \second
        3:  mov x0, x8
            ret
            .endm

            by_two_ways moved, "mov x8, x10", "mov x8, x10"
            by_two_ways turned, "eor x8, xzr, x10", "eor x8, x10, xzr"
            by_two_ways masked, "and x8, x11, x10", "and x8, x10, x11"
            by_two_ways summed, "add x8, xzr, x10", "sub x8, x10, xzr"
            by_two_ways different, "mov x8, x10", "add x8, x10, #4"
        in_a_loop:
            adrp x10, of_c
            add x10, x10, :lo12:of_c
            mov x8, x10
        1:  tbz w1, #0, 2f
            mov x8, x10
        2:  subs w1, w1, #1
            b.gt 1b
            mov x0, x8
            ret
        """,
        """
        int of_c[4];
        void *moved(int, int, long), *turned(int, int, long), *masked(int, int, long), *summed(int, int, long), *in_a_loop(int, int), *different(int, int, long);
        int check(void)
        {
            for (int i = 0; i < 4; i++)
            {
                CHECK(moved(0, i, 5) == of_c);
                CHECK(turned(0, i, 5) == of_c);
                CHECK(masked(0, i, 5) == of_c);
                CHECK(summed(0, i, 5) == of_c);
                CHECK(in_a_loop(0, i) == of_c);
                CHECK(different(0, i, 5) == of_c + 1 - i % 2);
            }

            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void CodeFindsTheVariablesOfTheProgram(AddressModel model) => Check(
        """
            .globl by_page, with_distance, a_page_on, loaded_a_page_on, by_literal, by_table, by_quarters, own, own_count, written, missing_address, near, constant, absolute
        by_page:
            adrp x9, of_c
            add x9, x9, :lo12:of_c
            ldr w0, [x9, w0, uxtw #2]
            ret
        with_distance:
            // The place itself is in the load, and another one of the same page is made of it
            adrp x9, of_c+8
            ldr w0, [x9, :lo12:of_c+8]
            add x10, x9, :lo12:of_c+4
            ldr w1, [x10]
            add w0, w0, w1
            ret
        a_page_on:
            // (the bits below the page are those of the variable itself)
            adrp x0, of_c
            add x0, x0, :lo12:of_c+4096
            ret
        loaded_a_page_on:
            adrp x9, of_c
            ldr w0, [x9, :lo12:of_c+4100]
            ret
        by_literal:
            ldr x9, =of_c
            ldr w0, [x9, #4]
            ret
        by_table:
            adrp x9, :got:of_c
            ldr x9, [x9, :got_lo12:of_c]
            ldr w0, [x9]
            ret
        by_quarters:
            movz x9, #:abs_g3:of_c
            movk x9, #:abs_g2_nc:of_c
            movk x9, #:abs_g1_nc:of_c
            movk x9, #:abs_g0_nc:of_c
            ldr w0, [x9, #8]
            ret
        own:
            adrp x9, numbers
            add x9, x9, :lo12:numbers
            ldrsh w0, [x9, w0, sxtw #1]
            ret
        written:
            adrp x9, own_count
            ldr w10, [x9, :lo12:own_count]
            add w0, w10, w0
            str w0, [x9, :lo12:own_count]
            ret
        missing_address:
            adrp x0, :got:nowhere
            ldr x0, [x0, :got_lo12:nowhere]
            ret
            .weak nowhere
        near:
            adr x9, 1f
            ldrb w0, [x9, x0]
            ret
        1:  .ascii "abcd"
            .p2align 2
        constant:
            ldr x0, 2f
            ret
            .p2align 3
        2:  .quad 0x123456789abcdef0
        absolute:
            movz x0, #:abs_g1:somewhere
            movk x0, #:abs_g0_nc:somewhere
            ret
            .set somewhere, 0x12345678

            .section .rodata
            .p2align 1
        numbers:
            .hword 1, -2, 300, -400
            .data
            .p2align 2
        own_count:
            .word 100
        """,
        """
        int of_c[] = { 11, 22, 33, 44 };
        extern int own_count;
        int by_page(int), with_distance(void), *a_page_on(void), loaded_a_page_on(void), by_literal(void), by_table(void), by_quarters(void), own(int), written(int), near(long);
        void *missing_address(void);
        u64 constant(void), absolute(void);
        int check(void)
        {
            CHECK(by_page(3) == 44);
            CHECK(with_distance() == 33 + 22);
            CHECK(a_page_on() == of_c && loaded_a_page_on() == 22);
            CHECK(by_literal() == 22);
            CHECK(by_table() == 11);
            CHECK(by_quarters() == 33);
            of_c[2] = 34;
            CHECK(by_quarters() == 34);
            CHECK(own(1) == -2 && own(3) == -400);
            CHECK(own_count == 100);
            CHECK(written(5) == 105 && written(6) == 111 && own_count == 111);
            CHECK(missing_address() == 0);
            CHECK(near(2) == 'c');
            CHECK(constant() == 0x123456789abcdef0);
            CHECK(absolute() == 0x12345678);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void DataOfAnObjectHasAddressesAndDistances(AddressModel model) => Check(
        """
            .globl plus_one, pointers, functions, distances, room, common_room, table_of_c, middle
        plus_one:
            add w0, w0, #1
            ret
            .data
            // (a pointer need not be aligned)
            .byte 1
        pointers:
            .quad pointers, inside, of_c+4
        middle:
            .quad 5
            .section .rodata
        table_of_c:
            .quad from_c, plus_one
        functions:
            .xword plus_one
        distances:
            .word inside - distances
            .word of_c - .
            .xword room - .
        inside:
            .hword 0x55
            .bss
            .p2align 6
        room:
            .zero 256
            .comm common_room, 100, 32
        """,
        """
        int of_c[] = { 11, 22 };
        int from_c(int x) { return x * 2; }
        int plus_one(int);
        extern char pointers[], room[256], common_room[100], middle[];
        extern int (*const functions[])(int), (*const table_of_c[])(int);
        extern const int distances[4];
        static void *at(const char *p, int i) { void *q; __builtin_memcpy(&q, p + 8 * i, 8); return q; }
        int check(void)
        {
            CHECK(at(pointers, 0) == pointers);
            CHECK(*(short *)at(pointers, 1) == 0x55);
            CHECK(*(int *)at(pointers, 2) == 22);
            CHECK(functions[0](4) == 5 && functions[0] == plus_one);
            CHECK(table_of_c[0](4) == 8 && table_of_c[1](4) == 5);
            CHECK((char *)distances + distances[0] == at(pointers, 1));
            CHECK((char *)&distances[1] + distances[1] == (char *)of_c);
            u64 far;
            __builtin_memcpy(&far, &distances[2], 8);
            CHECK((char *)&distances[2] + far == room);
            for (int i = 0; i < 256; i++) CHECK(room[i] == 0);
            CHECK(((u64)room & 63) == 0 && ((u64)common_room & 31) == 0);
            room[255] = common_room[99] = 3;
            CHECK(room[255] + common_room[99] == 6);
            return 0;
        }
        """,
        model);

    /// <summary>A hint at data that is used soon is no access: where nothing is, nothing happens.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AHintAtDataIsNoAccess(AddressModel model) => Check(
        """
            .globl hint
        hint:
            prfm pldl1keep, [x0]
            prfm pstl2strm, [x0, x1]
            prfm pldl1strm, [x0, w1, sxtw #3]
            prfum pldl3keep, [x0, #-9]
            prfm pstl1keep, [x0, #32760]
            prfm pldl1keep, numbers
            add x0, x0, x1
            ret
            .data
        numbers: .quad 1, 2
        """,
        """
        u64 hint(u64, u64);
        int check(void)
        {
            static char here[16];
            CHECK(hint(0, 1) == 1);
            CHECK(hint(-1ull, 2) == 1);
            CHECK(hint(1ull << 60, 1ull << 62) == 5ull << 60);
            CHECK(hint((u64)here, 3) == (u64)here + 3);
            return 0;
        }
        """,
        model,
        further: static program => Assert.Equal(6, MethodCode.CallsOf(program, "hint").Count(static name => name == nameof(Runtime.Ops.Prefetch))));

    // ---- What is not translated ----

    [Fact]
    public void WhatIsNotTranslatedIsToldAtOnceWithItsPlaces()
    {
        var error = Problems(
            """
                .globl real, switches, calls, leaves, jumps, on_stack, unused
            real:
                nop
                mrs x0, currentel
                mrs x1, currentel
                ret
            switches:
                mov x9, sp
                mov sp, x0
                mov sp, x9
                ret
            calls:
                stp x29, x30, [sp, #-16]!
                bl elsewhere
                bl elsewhere
                ldp x29, x30, [sp], #16
                ret
            leaves:
                b elsewhere
            jumps:
                adr x9, 1f
                add x9, x9, x0
                br x9
            1:  ret
            unused:
                mrs x0, daif
                ret
            """,
            """
            double real(double, double);
            void switches(void *), calls(void), leaves(void), jumps(void *);
            void run(void) { real(1, 2); switches(0); calls(); leaves(); jumps(0); }
            """);
        Assert.Contains("machine code that is not translated yet: mrs of the register S3_0_C4_C2_2\n      in real (test.o, real+0x4)", error.Message);
        Assert.Contains("a switch of machine code to another stack\n      in switches (test.o, switches+0x4)", error.Message);
        Assert.Contains("a call from machine code of a function that nothing defines, and of which no C of the program says what it takes\n      in calls (test.o, calls+0x4: of elsewhere), leaves (test.o, leaves: of elsewhere)", error.Message);
        Assert.Contains("a jump of machine code through a register that no table explains\n      in jumps (test.o, jumps+0x8: x9 is computed)", error.Message);
        Assert.DoesNotContain("S3_3_C4_C2_1", error.Message);

        // (a function has a thing once, though it is there twice)
        Assert.Equal(5, error.Problems.Count);
        Assert.Contains(error.Problems, static problem => problem is { Module: "test.o", Function: "calls", Line: 0, Place: "calls+0x4", Note: "of elsewhere" });
    }

    [Fact]
    public void NumbersAreRoundedInNoOtherWay()
    {
        // (one that puts back what it has read, as code does that has set it in between, changes nothing)
        const string assembly =
            """
                .globl upward, same
            upward:
                mov w9, #0x400000
                msr fpcr, x9
                ret
            same:
                mrs x9, fpcr
                fadd d0, d0, d1
                msr fpcr, x9
                mrs x0, fpsr
                scvtf d1, x0
                fadd d0, d0, d1
                ret
            """;
        Assert.Contains(
            "machine code that changes how numbers of floating point are rounded (msr fpcr)\n      in upward (test.o, upward+0x4)",
            Problems(assembly, "void upward(void); void run(void) { upward(); }").Message);
        using var program = Build(assembly, ["double same(double, double); double run(double a, double b) { return same(a, b); }"]);
        Assert.Equal(0.1 + 0.2, program.Call<double>("run", 0.1, 0.2));
    }

    [Theory]
    [InlineData("void untyped();")]
    [InlineData("extern char untyped[];")]
    public void AnAddressOfWhichNoCSaysHowItIsCalledIsThatOfAFunction(string declaration)
    {
        const string assembly = ".globl untyped\nuntyped: add w0, w0, #7\nret";
        string source = declaration + " void *where(void) { return (void *)untyped; } int run(int x) { void *volatile at = where(); return ((int (*)(int))at)(x); }";
        using var program = Build(assembly, [source]);
        Assert.NotEqual(0L, program.Call<long>("where"));
        Assert.Equal(12, program.Call<int>("run", 5));
    }

    [Fact]
    public void WhatIsNotTranslatedCanEndTheProgramInstead()
    {
        using var program = Build(
            """
                .globl guarded
            guarded:
                cbz x0, 1f
                mrs x0, currentel
            1:  ret
            """,
            ["long guarded(long); long run(long x) { return guarded(x); }"],
            missing: MissingMachineCode.Trap);
        Assert.Equal(0L, program.Call<long>("run", 0L));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", 1L));
    }

    // (Arm leaves open what a processor does where it is to another place)
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AnExclusiveStoreIsDoneWhereTheLoadWasFrom(AddressModel model) => Check(
        """
            .globl store_at
        // (three numbers, one that is stored at the second of them, and where it is loaded from)
        store_at:
            add x4, x0, #4
            add x5, x0, x2, lsl #2
            ldxr w3, [x5]
            stxr w0, w1, [x4]
            ret
        """,
        """
        int store_at(u32 *numbers, u32 value, u64 from);
        int check(void)
        {
            u32 numbers[] = { 1, 1, 1 };
            CHECK(store_at(numbers, 7, 0) == 1 && numbers[1] == 1);
            CHECK(store_at(numbers, 7, 2) == 1 && numbers[1] == 1);
            CHECK(store_at(numbers, 7, 1) == 0 && numbers[1] == 7);
            CHECK(numbers[0] == 1 && numbers[2] == 1);
            return 0;
        }
        """,
        model);

    private const string PairOf16Bytes = "machine code that changes 16 bytes of memory in one step, for which .NET has nothing";

    [Theory]
    [InlineData("stxr w2, w1, [x0]", "an exclusive store of machine code with no exclusive load before it in the same function", ": stxr")]
    [InlineData("ldxp x0, x1, [x0]", PairOf16Bytes, ": ldxp")]
    [InlineData("caspal x0, x1, x2, x3, [x4]", PairOf16Bytes, ": caspal")]
    [InlineData("msr tpidr_el0, x0", "machine code that sets the thread pointer (msr tpidr_el0)", "")]
    public void WhatCannotBeDoneOfAtomicInstructionsAndOfTheSystemIsTold(string instruction, string expected, string note) =>
        Assert.Contains($"{expected}\n      in one (test.o, one{note})", Problems($".arch armv8.1-a\n.globl one\none: {instruction}\nret", "void one(void *, long); void run(void) { one(0, 1); }").Message);

    [Fact]
    public void AnInstructionThatTheProcessorLacksEndsTheProgramWhenItRuns()
    {
        var log = new WarningLog();
        const string assembly =
            """
                .globl guarded, broken
            guarded:
                cbz x0, 1f
                cntb x0
            1:  ret
            broken:
                udf #1
            """;
        using var program = Build(
            assembly, ["long guarded(long); void broken(void); long run(long x) { return guarded(x); } void end(void) { broken(); }"], log: log);
        Assert.Equal(0L, program.Call<long>("run", 0L));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", 1L));
        Assert.ThrowsAny<Exception>(() => program.Call("end"));
        Assert.StartsWith("1 function(s) in machine code need SVE or SME, which a program does not find here. One that asks for it first, as most do, ", Assert.Single(log.Messages));
        Assert.EndsWith("(guarded)", log.Messages[0]);
    }

    // (no processor comes to what is after it, so it is no matter that it is not translated)
    [Theory]
    [InlineData("mrs x0, S3_3_C2_C4_0", "RNG")]
    [InlineData("mrs x0, S3_3_C2_C4_1", "RNG")]
    [InlineData("mrs x0, S3_3_C4_C2_5", "DIT")]
    [InlineData("msr S3_3_C4_C2_6, x0", "SSBS")]
    [InlineData("mrs x0, pmccntr_el0", "PMU")]
    [InlineData("sys #3, c7, c12, #1, x0", "DPB")]
    [InlineData("cntb x0", "SVE or SME")]
    public void WhatFollowsAnInstructionThatTheProcessorLacksIsNoPartOfTheProgram(string instruction, string feature)
    {
        var log = new WarningLog();
        using var program = Build($".globl first\nfirst: {instruction}\nmrs x1, currentel\nadd x0, x0, x1\nret", ["long first(void); long run(void) { return first(); }"], log: log);
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run"));
        Assert.StartsWith($"1 function(s) in machine code need {feature}, which", Assert.Single(log.Messages));
    }

    [Theory]
    [InlineData(".section .init_array, \"aw\"\n.quad f", "the section .init_array: functions that run at the start or the end of the program")]
    [InlineData(".section .tdata, \"awT\", %progbits\n.word 1", "the section .tdata: variables of each thread")]
    [InlineData(".data\n.word f@PLT - .", "a relocation of a kind that is not supported in data (R_AARCH64_PLT32) (at .data+0x0)")]
    [InlineData(".data\n.word from_c - .", "the distance to the function from_c, which has no place in memory (at .data+0x0)")]
    [InlineData(".type f, %gnu_indirect_function", "f: a function that is chosen when the program is loaded (IFUNC)")]
    public void AnObjectWithWhatIsNotSupportedIsNoPartOfAProgram(string text, string expected)
    {
        string assembly = $".text\n.globl f\nf: ret\n{text}\n";
        const string source = "void f(void); void from_c(void) { } void run(void) { f(); }";
        var error = Assert.Throws<LinkException>(() => Build(assembly, [source]));
        Assert.Contains("test.o: " + expected, error.Message);
    }

    [Fact]
    public void ADistanceToCodeInDataIsToldToBeNone()
    {
        var log = new WarningLog();
        using var program = Build(
            "f: ret\n.data\n.globl d, e\nd: .word f - ., 5\ne: .xword f - .",
            ["extern int d[2]; extern long e; int check(void) { CHECK(d[0] == 0 && d[1] == 5 && e == 0); return 0; }"],
            log: log);
        Assert.Equal(0, program.Call<int>("check"));
        Assert.Equal("test.o: 2 distance(s) in its data are to code, which has no place in memory: the program finds zero there (.data+0x0, .data+0x8)", Assert.Single(log.Messages));
    }

    [Fact]
    public void AFunctionThatOnlyTheHostIsToCallNeedsATypeOfC()
    {
        const string assembly = ".globl f\nf: ret\n";
        var error = Assert.Throws<LinkException>(() => Build(assembly, ["int run(void) { return 1; }"], link: static options => options.Exports.Add("f")));
        Assert.Contains("test.o: f is to be made known to the host, and no C of the program says what it takes", error.Message);

        // Of one that C declares and uses it is known
        using var program = Build(assembly, ["long f(long); long (*const used)(long) = f;"], link: static options => options.Exports.Add("f"));
        Assert.Equal(5L, program.Call<long>("f", 5L));
    }

    [Theory]
    [InlineData("long g(long); long (*const used)(long) = g;")]
    [InlineData("long g(long); extern char f[]; long (*const used)(long) = g; char *address = f;")]
    public void AFunctionThatOnlyTheHostIsToCallCanHaveItsTypeByAnotherName(string source)
    {
        using var program = Build(".globl f, g\nf:\ng: add x0, x0, #1\n ret\n", [source], link: static options => options.Exports.Add("f"));
        Assert.Equal(6L, program.Call<long>("f", 5L));
    }

    [Fact]
    public void AMemberOfAnArchiveIsTakenForAFunctionOfMachineCode()
    {
        // The second member is not asked for, and what it has that is not supported does not matter
        var needed = Object(".globl f\nf: adrp x9, value\n ldr w0, [x9, :lo12:value]\n ret\n", "libx.a(f.o)");
        var other = Object(".globl g\ng: ret\n.section .init_array, \"aw\"\n.quad g\n", "libx.a(g.o)");
        var data = Object(".globl value\n.data\n.p2align 2\nvalue: .word 9\n", "libx.a(value.o)");
        var options = new CompiledProgram.Options { Link = static link => link.MachineCode = new MachineCodeBinder() };
        options.Archives.Add([other, data, needed]);
        using var program = CompiledProgram.Build([Clang.CompileToModule("int f(void); int run(void) { return f(); }", Clang.TripleAArch64, [])], options);
        Assert.Equal(9, program.Call<int>("run"));
        Assert.Equal(3, program.Linked.Modules.Count);
    }
}
