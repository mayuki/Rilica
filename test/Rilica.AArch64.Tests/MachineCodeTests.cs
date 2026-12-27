using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.AArch64.Tests;

/// <summary>Programs of C and of assembly: what the one gives the other.</summary>
public sealed class MachineCodeTests
{
    /// <summary>
    /// C whose function <c>check</c> gives the line of the first <c>CHECK</c> that does not hold, or 0.
    /// </summary>
    private const string Head =
        """
        typedef unsigned long long u64;
        typedef unsigned int u32;
        #define CHECK(x) do { if (!(x)) return __LINE__; } while (0)
        #line 1

        """;

    public static TheoryData<AddressModel> Models() => [AddressModel.Isolated, AddressModel.Host];

    private static Module Object(string assembly, string name = "test.o") =>
        MachineCodeObject.Read(Clang.Run(assembly, "input.S", ["-march=armv8.2-a+crc+sve"], Clang.TripleAArch64), name);

    private static CompiledProgram Build(
        string assembly, string[] sources, AddressModel model = AddressModel.Isolated, MissingMachineCode missing = MissingMachineCode.Error, WarningLog? log = null, Action<LinkOptions>? link = null) =>
        Build([Object(assembly), .. sources.Select(static source => Clang.CompileToModule(Head + source, Clang.TripleAArch64, []))], model, missing, log, link);

    private static CompiledProgram Build(
        IEnumerable<Module> modules, AddressModel model = AddressModel.Isolated, MissingMachineCode missing = MissingMachineCode.Error, WarningLog? log = null, Action<LinkOptions>? link = null) =>
        CompiledProgram.Build(modules, new CompiledProgram.Options
        {
            Log = log,
            Link = options =>
            {
                options.AddressModel = model;
                options.MachineCode = new MachineCodeBinder(missing);
                link?.Invoke(options);
            },
        });

    private static void Check(string assembly, string source, AddressModel model = AddressModel.Isolated)
    {
        using var program = Build(assembly, [source], model);
        Assert.Equal(0, program.Call<int>("check"));
    }

    // ---- Arguments and results ----

    [Theory]
    [MemberData(nameof(Models))]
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
    [MemberData(nameof(Models))]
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
    [MemberData(nameof(Models))]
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
    [MemberData(nameof(Models))]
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

    // ---- What is not translated ----

    private static CompileException Problems(string assembly, string source) => Assert.Throws<CompileException>(() => Build(assembly, [source]));

    [Fact]
    public void WhatIsNotTranslatedIsToldAtOnceWithItsPlaces()
    {
        var error = Problems(
            """
                .globl real, saves, calls, leaves, may_leave, jumps, chooses, on_stack, unused
            real:
                nop
                fadd d0, d0, d1
                fadd d0, d0, d1
                ret
            saves:
                stp x29, x30, [sp, #-16]!
                ldp x29, x30, [sp], #16
                ret
            calls:
                bl elsewhere
                ret
            leaves:
                b elsewhere
            may_leave:
                cbz w0, elsewhere
                b 1f
            1:  ret
            jumps:
                br x0
            chooses:
                adr x9, 1f
                cmp x0, #0
                csel x30, x9, x30, eq
                ret
            1:  ret
            on_stack:
                ret
            unused:
                fsub d0, d0, d1
                ret
            """,
            """
            double real(double, double);
            void saves(void), calls(void), leaves(void), may_leave(int), jumps(void *), chooses(void *);
            long on_stack(long, long, long, long, long, long, long, long, long);
            void run(void) { real(1, 2); saves(); calls(); leaves(); may_leave(1); jumps(0); chooses(0); on_stack(1, 2, 3, 4, 5, 6, 7, 8, 9); }
            """);
        Assert.Contains("machine code that is not translated yet: fadd (FADD_D_floatdp2)\n      in real (test.o, real+0x4)", error.Message);
        Assert.Contains("a result of type double from machine code\n      in real (test.o, real)", error.Message);
        Assert.Contains("machine code that uses the stack, which is not translated yet\n      in saves (test.o, saves)", error.Message);
        Assert.Contains("a call from machine code, which is not translated yet\n      in calls (test.o, calls: to elsewhere)", error.Message);
        Assert.Contains("a branch from machine code to another function, which is not translated yet\n      in leaves (test.o, leaves: to elsewhere), may_leave (test.o, may_leave: to elsewhere)", error.Message);
        Assert.Contains("a branch to an address that machine code computed, which is not translated yet\n      in chooses (test.o, chooses+0xc)", error.Message);
        Assert.Contains("machine code that is not translated yet: br (BR_64_branch_reg)\n      in jumps (test.o, jumps)", error.Message);
        Assert.Contains("arguments of machine code on the stack\n      in on_stack (test.o, on_stack)", error.Message);
        Assert.DoesNotContain("fsub", error.Message);

        // (a function has a thing once, though it is there twice)
        Assert.Equal(9, error.Problems.Count);
        Assert.Contains(new CompileProblem("test.o", "calls", "a call from machine code, which is not translated yet", 0, "calls", "to elsewhere"), error.Problems);
    }

    [Theory]
    [InlineData("void untyped();")]
    [InlineData("extern char untyped[];")]
    public void AnAddressOfWhichNoCSaysHowItIsCalledIsNoneThatWorks(string declaration)
    {
        const string assembly = ".globl untyped\nuntyped: ret";
        string source = declaration + " void *where(void) { return (void *)untyped; } void run(void) { void *volatile at = where(); ((void (*)(void))at)(); }";

        Assert.Contains("the address of machine code that no C declares, which is not supported yet\n      in untyped (test.o, untyped)", Problems(assembly, source).Message);

        // It is an address all the same, for a program that only compares it
        using var program = Build(assembly, [source], missing: MissingMachineCode.Trap);
        Assert.NotEqual(0L, program.Call<long>("where"));
        Assert.ThrowsAny<Exception>(() => program.Call("run"));
    }

    [Fact]
    public void WhatIsNotTranslatedCanEndTheProgramInstead()
    {
        using var program = Build(
            """
                .globl guarded
            guarded:
                cbz x0, 1f
                fmov d0, x0
                fmov x0, d0
            1:  ret
            """,
            ["long guarded(long); long run(long x) { return guarded(x); }"],
            missing: MissingMachineCode.Trap);
        Assert.Equal(0L, program.Call<long>("run", 0L));
        Assert.ThrowsAny<Exception>(() => program.Call<long>("run", 1L));
    }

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
        Assert.StartsWith("1 function(s) in machine code need SVE or SME, which the processor that the program finds does not have", Assert.Single(log.Messages));
        Assert.EndsWith("(guarded)", log.Messages[0]);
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
