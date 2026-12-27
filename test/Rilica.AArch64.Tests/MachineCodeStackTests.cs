using System.Reflection;
using Rilica.Linker;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>The stack of functions in assembly: what C puts there for them, and what they do with it.</summary>
public sealed class MachineCodeStackTests
{
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void ArgumentsThatHaveNoRegisterAreOnTheStack(AddressModel model) => Check(
        """
            .globl narrow, wide, whole, reals, both, written, popped, pieces, counted, after_a_call
        narrow:
            // Each has eight bytes, whatever its type is
            ldrsb w9, [sp]
            ldrh w10, [sp, #8]
            ldr w11, [sp, #16]
            ldr x12, [sp, #24]
            ldrb w13, [sp, #32]
            add x0, x7, w9, sxtw
            add x0, x0, x10
            add x0, x0, w11, sxtw
            ldr w12, [x12]
            add x0, x0, x12
            add x0, x0, x13
            ret
        wide:
            // (from a multiple of 16 bytes on)
            ldr x9, [sp]
            ldp x10, x11, [sp, #16]
            ldr x12, [sp, #32]
            sub x0, x11, x10
            add x0, x0, x9
            add x0, x0, x12
            ret
        whole:
            // A structure is on the stack as a whole, though a register is left, and nothing follows it into that one
            ldp x9, x10, [sp]
            ldr x11, [sp, #16]
            add x0, x9, x10, lsl #1
            add x0, x0, x11, lsl #2
            ret
        reals:
            ldr x0, [sp]
            ldr w1, [sp, #8]
            ldr w2, [sp, #16]
            ldr w3, [sp, #20]
            add x1, x1, x2
            add x1, x1, x3
            ret
        both:
            // (what the function itself has there is below)
            stp x7, x6, [sp, #-32]!
            str x5, [sp, #16]
            ldp x9, x10, [sp, #32]
            ldp x11, x12, [sp], #16
            ldr x13, [sp], #16
            ldr x14, [sp, #8]
            cmp x14, x10
            cset x0, eq
            add x0, x0, x9
            add x0, x0, x11
            add x0, x0, x12
            add x0, x0, x13
            ret
        written:
            // The place is the function's own to write
            ldr x9, [sp]
            add x9, x9, #1
            str x9, [sp]
            ldr x0, [sp]
            ret
        popped:
            mov x9, #0
            ldr x0, [sp, x9]
            ldr x10, [sp, x9, lsl #3]
            add x0, x0, x10
            ret
        pieces:
            ldrb w9, [sp, #1]
            ldrsh x10, [sp, #14]
            ldr w11, [sp, #4]
            add x0, x9, x10
            add x0, x0, x11
            ret
        counted:
            // (what it finds there it wrote itself, but for the first time)
            mov x0, #0
        1:  ldr x9, [sp]
            cbz x9, 2f
            add x0, x0, x9
            sub x9, x9, #1
            str x9, [sp]
            b 1b
        2:  ret
        after_a_call:
            stp x29, x30, [sp, #-16]!
            bl other_registers
            ldp x9, x10, [sp, #16]
            add x0, x9, x10
            ldp x29, x30, [sp], #16
            ret
        other_registers:
            mov x0, #1
            mov x1, #2
            mov x2, #3
            mov x9, #4
            ret
        """,
        """
        long pieces(int, int, int, int, int, int, int, int, u64, u64);
        long counted(int, int, int, int, int, int, int, int, long);
        long after_a_call(long, long, long, long, long, long, long, long, long, long);
        long narrow(int, int, int, int, int, int, int, long, signed char, unsigned short, int, const int *, _Bool);
        long wide(int, int, int, int, int, int, int, int, long, __int128, long);
        struct two { long a, b; };
        long whole(int, int, int, int, int, int, int, struct two, long);
        struct few { float a, b; };
        struct two reals(double, double, double, double, double, double, double, double, double, float, struct few);
        long both(long, long, long, long, long, long, long, long, long, long);
        long written(int, int, int, int, int, int, int, int, long);
        long popped(int, int, int, int, int, int, int, int, long);

        int check(void)
        {
            int number = 7000;
            CHECK(narrow(0, 0, 0, 0, 0, 0, 0, 1, -2, 65535, -300, &number, 1) == 1 - 2 + 65535 - 300 + 7000 + 1);
            CHECK(wide(1, 2, 3, 4, 5, 6, 7, 8, 100, ((__int128)5000 << 64) + 2000, 9) == 3109);
            CHECK(whole(1, 2, 3, 4, 5, 6, 7, (struct two){ 10, 20 }, 30) == 170);
            union { double d; u64 u; } wide = { .d = 0.1 };
            union { float f; u32 u; } one = { .f = 0.2f }, two = { .f = 0.3f }, three = { .f = 0.4f };
            struct two result = reals(1, 2, 3, 4, 5, 6, 7, 8, wide.d, one.f, (struct few){ two.f, three.f });
            CHECK(result.a == wide.u && result.b == (long)one.u + two.u + three.u);
            CHECK(both(1, 2, 3, 4, 5, 60, 700, 8000, 90000, 5) == 1 + 60 + 700 + 8000 + 90000);
            CHECK(written(1, 2, 3, 4, 5, 6, 7, 8, 41) == 42);
            CHECK(popped(1, 2, 3, 4, 5, 6, 7, 8, 21) == 42);
            CHECK(pieces(1, 2, 3, 4, 5, 6, 7, 8, 0x0000100000000200, 0xfffb000000000000) == 2 - 5 + 0x1000);
            CHECK(counted(1, 2, 3, 4, 5, 6, 7, 8, 10) == 55);
            CHECK(after_a_call(1, 2, 3, 4, 5, 6, 7, 8, 9000, 100) == 9100);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void WhatIsOnTheStackIsInOneMemoryWithTheRest(AddressModel model) => Check(
        """
            .globl sum_of_squares, aligned, filled, deep, position_on_stack, position_kept
        sum_of_squares:
            // void *room[n]
            stp x29, x30, [sp, #-32]!
            stp x19, x20, [sp, #16]
            mov x29, sp
            sub sp, sp, x0, lsl #4
            mov x19, x0
            mov x1, sp
        1:  cbz x0, 2f
            mul x9, x0, x0
            stp x9, xzr, [x1], #16
            sub x0, x0, #1
            b 1b
        2:  cbz x19, 3f
            ldr x9, [sp], #16
            add x0, x0, x9
            sub x19, x19, #1
            b 2b
        3:  mov sp, x29
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        aligned:
            stp x29, x30, [sp, #-16]!
            mov x29, sp
            sub x9, sp, #256
            and sp, x9, #0xffffffffffffff00
            mov x9, sp
            and x0, x9, #0xff
            mov sp, x29
            ldp x29, x30, [sp], #16
            ret
        filled:
            // C writes and reads what is on this stack
            stp x29, x30, [sp, #-16]!
            sub sp, sp, #64
            mov x0, sp
            mov x1, #64
            bl fill
            mov x0, sp
            mov x1, #64
            bl total
            add sp, sp, #64
            ldp x29, x30, [sp], #16
            ret
        deep:
            cbz x0, 1f
            stp x0, x30, [sp, #-16]!
            sub x0, x0, #1
            bl deep
            ldp x9, x30, [sp], #16
            add x0, x0, x9
        1:  ret
        position_on_stack:
            // Where the stack was, found on the stack itself
            mov x9, sp
            sub sp, sp, x0, lsl #4
            stp x9, x30, [sp, #-16]!
            mov x0, #3
            bl deep
            ldp x9, x30, [sp], #16
            mov sp, x9
            ret
        position_kept:
            // In a register that the function called may change, for all that is known of it
            mov x15, x30
            sub sp, sp, #64
            add x5, sp, #32
            adr x6, leaves_it
            cbnz x0, 1f
            adr x6, deep
        1:  blr x6
            add sp, x5, #32
            ret x15
        leaves_it:
            add x0, x0, #1
            ret
        """,
        """
        long sum_of_squares(long), aligned(void), filled(void), deep(long), position_on_stack(long), position_kept(long);
        void fill(unsigned char *at, long n) { for (long i = 0; i < n; i++) at[i] = (unsigned char)(i * 3); }
        long total(const unsigned char *at, long n) { volatile long sum = 0; for (long i = 0; i < n; i++) sum += at[i]; return sum; }

        int check(void)
        {
            CHECK(sum_of_squares(0) == 0 && sum_of_squares(100) == 338350);
            CHECK(aligned() == 0);
            CHECK(filled() == 64 * 63 / 2 * 3);
            CHECK(deep(1000) == 500500);
            for (int i = 0; i < 100000; i++) CHECK(sum_of_squares(3) == 14 && deep(5) == 15 && position_on_stack(100) == 6 && position_kept(4) == 5);
            return 0;
        }
        """,
        model);

    [Fact]
    public void FunctionsHaveAStackOfTheirOwnOnEachThread()
    {
        using var program = Build(
            """
                .globl kept
            kept:
                stp x29, x30, [sp, #-16]!
                str x0, [sp, #-16]!
                bl wait
                ldr x0, [sp], #16
                ldp x29, x30, [sp], #16
                ret
            """,
            ["""
            _Atomic int waiting;
            long kept(long);
            void wait(void) { waiting++; while (waiting < 4) __asm__ volatile("yield"); }
            long run(long x) { return kept(x); }
            """],
            AddressModel.Host);
        var results = new long[4];
        Thread[] threads = [.. Enumerable.Range(0, 4).Select(i => new Thread(() => results[i] = program.Call<long>("run", (i + 1) * 1000L)))];
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Assert.Equal([1000, 2000, 3000, 4000], results);
    }

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionThatIsLeftByAJumpOfCsLeavesTheStackAsItWas(AddressModel model) => Check(
        """
            .globl leaves, leaves_by, depth
        leaves_by:
            // (which does nothing with the stack itself)
            mov x15, x30
            bl leaves
            ret x15
        leaves:
            // (how much a function takes that has it from others is a matter of the machine's stack)
            stp x29, x30, [sp, #-32]!
            str x19, [sp, #16]
            mov x19, x0
            sub sp, sp, x19
            bl jump
            add sp, sp, x19
            ldr x19, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        depth:
            sub sp, sp, x1
            mov x9, sp
            add sp, sp, x1
            str x9, [x0]
            ret
        """,
        """
        typedef u64 jmp_buf[32];
        int setjmp(jmp_buf);
        _Noreturn void longjmp(jmp_buf, int);
        void leaves(long), leaves_by(long), depth(u64 *, long);
        static jmp_buf back;
        void jump(void) { longjmp(back, 1); }

        int check(void)
        {
            u64 before, after;
            depth(&before, 0);
            for (volatile int i = 0; i < 1000; i++) { if (setjmp(back)) continue; if (i % 2) leaves(4080); else leaves_by(4080); }
            depth(&after, 0);
            CHECK(before == after);
            depth(&after, 16);
            CHECK(before == after + 16);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionWithoutUseForTheStackLeavesItAsItIs(AddressModel model) => Check(
        """
            .globl calls, by_c, twice, many_times
        calls:
            // By a pointer to a function that C has a type of, and by C itself
            stp x29, x30, [sp, #-16]!
            stp x0, x1, [sp, #-16]!
            ldr x0, [sp, #8]
            blr x2
            bl keeps
            str x0, [sp, #8]
            bl by_c
            bl keeps
            ldp x1, x2, [sp], #16
            ldp x29, x30, [sp], #16
            str x2, [x1]
            ret
        keeps:
            str x0, [sp, #-16]!
            ldr x0, [sp], #16
            ret
        twice:
            mov x4, x30
            bl once
            bl once
            ret x4
        once:
            add x0, x0, x0
            ret
        many_times:
            // (with a call on some ways only, and an argument that is on the stack)
            mov x15, x30
            ldr x9, [sp]
        1:  cmp x1, #2
            b.lt 2f
            bl once
        2:  subs x1, x1, #1
            b.gt 1b
            sub x9, x9, #1
            mov x1, #3
            cbnz x9, 1b
            ret x15
        """,
        """
        long calls(long *, long, long (*)(long)), twice(long), many_times(long, long, long, long, long, long, long, long, long);
        long by_c(long x) { return many_times(x, 1, 0, 0, 0, 0, 0, 0, 2) + 1; }
        int check(void)
        {
            long kept = 0;
            CHECK(calls(&kept, 3, twice) == 49 && kept == 12);
            return 0;
        }
        """,
        model);

    /// <summary>A short function that only goes on to one of C, which has variables on the stack.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionThatGoesOnToCLeavesTheStackAsItIs(AddressModel model) => Check(
        """
            .globl via
        via:
            add x1, x1, #1
            b apply
        """,
        """
        long via(long *, long);
        static void __attribute__((noinline)) fill(long *a, long n) { for (long i = 0; i < 16; i++) a[i] = n + i; }
        long apply(long *sum, long n) { long a[16]; fill(a, n); for (int i = 0; i < 16; i++) *sum += a[i]; return n; }
        int check(void)
        {
            long sum = 0, after[16];
            CHECK(via(&sum, 4) == 5 && sum == 16 * 5 + 120);
            fill(after, 7);
            CHECK(after[0] == 7 && after[15] == 22 && sum == 200);
            return 0;
        }
        """,
        model);

    /// <summary>
    /// A function that is more than the JIT optimizes becomes several methods, also one that begins with the machine's stack: its
    /// parts go on with that stack, return for it, and leave it by a jump of C's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionOfSeveralMethodsHasOneStack(AddressModel model)
    {
        // (each way has a loop of its own, long enough to be a method)
        static string Way(int number, string end) =>
            $"""
            {number}:
                ldp x9, x10, [x19], #16
                ldr d1, [sp, #40]
            {string.Join('\n', Enumerable.Range(1, 12).Select(i => $"    eor x9, x10, x9, ror #{i + number}\n    add x10, x10, x9, lsl #{i % 4}"))}
                scvtf d0, w9
                fadd d1, d1, d0
                str d1, [sp, #40]
                str x10, [sp, #-16]!
                mov x0, x9
                bl step
                ldr x10, [sp], #16
                add x21, x21, x0
                add x21, x21, x10
                subs x20, x20, #1
                b.ne {number}b
            {end}

            """;
        const string returns = "    b 9f";
        string assembly =
            $"""
                .globl whole, real
            whole:
            real:
                // (numbers, how many pairs, which way)
                stp x29, x30, [sp, #-64]!
                stp x19, x20, [sp, #16]
                str x21, [sp, #32]
                str xzr, [sp, #40]
                stp d8, d9, [sp, #48]
                mov x29, sp

                // (0, which only the caller knows: else it would be no matter of the machine's stack)
                and x9, x2, #16
                sub sp, sp, x9
                mov x19, x0
                mov x20, x1
                mov x21, #0
                cmp x2, #2
                b.eq 2f
                b.gt 3f
            {Way(1, returns)}
            {Way(2, "    mov x0, x21\n    mov sp, x29\n    ldr d0, [sp, #40]\n    ldp d8, d9, [sp, #48]\n    ldr x21, [sp, #32]\n    ldp x19, x20, [sp, #16]\n    ldp x29, x30, [sp], #64\n    ret")}
            {Way(3, returns)}
            9:  mov x0, x21
                mov sp, x29
                ldr d0, [sp, #40]
                ldp d8, d9, [sp, #48]
                ldr x21, [sp, #32]
                ldp x19, x20, [sp, #16]
                ldp x29, x30, [sp], #64
                ret
            """;
        const string source =
            """
            typedef u64 jmp_buf[32];
            int setjmp(jmp_buf);
            _Noreturn void longjmp(jmp_buf, int);
            static jmp_buf back;
            static u64 numbers[16];
            static int steps, last = -1;
            u64 step(u64 x) { if (++steps == last) longjmp(back, 1); return x >> 3; }
            u64 whole(u64 *, long, long);
            double real(u64 *, long, long);
            void fill(void) { for (int i = 0; i < 16; i++) numbers[i] = 0x9E3779B97F4A7C15 * (i + 1); }
            u64 number(long way) { fill(); return whole(numbers, 8, way); }
            double point(long way) { fill(); return real(numbers, 8, way); }
            int left(void)
            {
                fill();
                int times = 0;
                for (volatile int i = 0; i < 2000; i++) { steps = 0; last = 5; if (setjmp(back)) times++; else whole(numbers, 8, 1 + i % 3); }
                last = -1;
                return times;
            }
            """;
        var parts = new List<int>();
        string Run(int limit)
        {
            using var program = Build(assembly, [source], model, compile: options =>
            {
                options.MethodLimits.Instructions = limit;
                options.MethodLimits.SmallestPart = 12;
            });
            parts.Add(program.Assembly.GetTypes().SelectMany(static type => type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)).Count(static method => method.Name.StartsWith("whole$", StringComparison.Ordinal)));
            string before = Results();
            Assert.Equal(2000, program.Call<int>("left"));
            Assert.Equal(before, Results());
            return before;

            string Results() => string.Join(' ', Enumerable.Range(1, 3).Select(way => $"{program.Call<long>("number", (long)way):x} {program.Call<double>("point", (long)way):r}"));
        }

        Assert.Equal(Run(20_000), Run(500));
        Assert.Equal([0, 3], parts);
    }
}
