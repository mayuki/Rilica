using Rilica.Linker;
using Rilica.Runtime;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>Machine code's calls of C's functions with variable arguments, which are in registers of two kinds and on the stack.</summary>
public sealed class VariableArgumentTests
{
    /// <summary>Functions of C that make a number of arguments of all kinds, one letter for each. C's own calls of them say what is right.</summary>
    private const string Sums =
        """
        typedef __builtin_va_list va_list;
        typedef struct { long first, second; } pair;
        typedef struct { double x, y, z; } point;
        typedef struct { long parts[4]; } large;
        long of_list(const char *kinds, va_list list)
        {
            unsigned long sum = 7;
            for (; *kinds; kinds++)
            {
                unsigned long value = 0;
                switch (*kinds)
                {
                case 'i': value = __builtin_va_arg(list, int); break;
                case 'l': value = __builtin_va_arg(list, long); break;
                case 'd': value = (long)(__builtin_va_arg(list, double) * 8); break;
                case 'w': { __int128 wide = __builtin_va_arg(list, __int128); value = (long)wide + 3 * (long)(wide >> 64); break; }
                case 'p': { pair of = __builtin_va_arg(list, pair); value = of.first + 5 * of.second; break; }
                case 'f': { point of = __builtin_va_arg(list, point); value = (long)(of.x + 2 * of.y + 4 * of.z); break; }
                case 'L': { large of = __builtin_va_arg(list, large); value = of.parts[0] + 9 * of.parts[3]; break; }
                case 'c': value = __builtin_va_arg(list, long (*)(void))(); break;
                }
                sum = sum * 1000003 + value;
            }
            return sum;
        }
        __attribute__((noinline)) long sum(const char *kinds, ...)
        {
            va_list list, again;
            __builtin_va_start(list, kinds);
            __builtin_va_copy(again, list);
            long result = of_list(kinds, list);
            if (of_list(kinds, again) != result)
                result = -1;
            __builtin_va_end(again);
            __builtin_va_end(list);
            return result;
        }

        """;

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void TheArgumentsAreInRegistersAndOnTheStack(AddressModel model) => Check(
        """
            .globl nothing, few, many, wide, structures, points
            .macro begin size
            stp x29, x30, [sp, #-16]!
            sub sp, sp, #\size
            .endm
            .macro end size
            add sp, sp, #\size
            ldp x29, x30, [sp], #16
            ret
            .endm
        nothing:
            begin 16
            bl sum
            end 16
        few:
            // sum(kinds, -5, x, 1.5, y)
            begin 16
            fmov d1, d0
            fmov d0, #1.5
            mov x2, x1
            mov w1, #-5
            bl sum
            end 16
        many:
            // seven numbers in registers and two on the stack, eight of floating point and one, and one more
            begin 32
            mov x9, x1
            mov w1, #1
            mov w2, #2
            mov w3, #3
            mov w4, #4
            mov w5, #5
            mov w6, #6
            mov w7, #-7
            str x9, [sp]
            add x9, x9, #1
            str x9, [sp, #8]
            fmov d0, #1.0
            fmov d1, #2.0
            fmov d2, #3.0
            fmov d3, #4.0
            fmov d4, #5.0
            fmov d5, #6.0
            fmov d6, #7.0
            fmov d7, #8.0
            fmov d16, #9.0
            str d16, [sp, #16]
            add x9, x9, #1
            str x9, [sp, #24]
            bl sum
            end 32
        wide:
            // one of 128 bits is in a register with an even number and the next, or at a multiple of 16
            begin 48
            mov w1, #1
            mov x2, #2
            mov x3, #3
            mov w4, #4
            mov x6, #6
            mov x7, #7
            mov w8, #8
            str w8, [sp]
            mov x8, #9
            mov x9, #10
            stp x8, x9, [sp, #16]
            bl sum
            end 48
        structures:
            // a pair in two registers, one that there is but one left for, three of a kind twice and once more, a large one by its address
            begin 64
            mov x8, #1
            mov x9, #2
            stp x8, x9, [sp, #32]
            mov x8, #4
            stp x9, x8, [sp, #48]
            mov x1, #11
            mov x2, #12
            add x3, sp, #32
            mov x4, #13
            mov x5, #14
            mov x6, #15
            mov x8, #16
            mov x9, #17
            stp x8, x9, [sp]
            fmov d0, #1.0
            fmov d1, #2.0
            fmov d2, #3.0
            fmov d3, #4.0
            fmov d4, #5.0
            fmov d5, #6.0
            mov x7, #18
            bl sum
            end 64
        points:
            // (for the third there are two registers left, which nothing is in then)
            begin 64
            fmov d0, #1.0
            fmov d1, #2.0
            fmov d2, #3.0
            fmov d3, #4.0
            fmov d4, #5.0
            fmov d5, #6.0
            fmov d6, #30.0
            fmov d7, #31.0
            fmov d16, #7.0
            fmov d17, #8.0
            fmov d18, #9.0
            fmov d19, #10.0
            fmov d20, #11.0
            fmov d21, #12.0
            fmov d22, #13.0
            stp d16, d17, [sp]
            stp d18, d19, [sp, #16]
            stp d20, d21, [sp, #32]
            str d22, [sp, #48]
            mov x1, #11
            bl sum
            end 64
        """,
        Sums +
        """
        long nothing(const char *), few(const char *, long, double), many(const char *, long), wide(const char *), structures(const char *), points(const char *);
        int check(void)
        {
            CHECK(nothing("") == sum(""));
            CHECK(few("ildd", 1L << 40, 0.25) == sum("ildd", -5, 1L << 40, 1.5, 0.25));
            CHECK(few("ddil", 1L << 40, 0.25) == sum("ddil", 1.5, 0.25, -5, 1L << 40));
            CHECK(many("iiiiiiilldddddddddl", 1L << 50) == sum("iiiiiiilldddddddddl", 1, 2, 3, 4, 5, 6, -7, 1L << 50, (1L << 50) + 1, 1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0, (1L << 50) + 2));
            CHECK(wide("iwiwiw") == sum("iwiwiw", 1, (__int128)3 << 64 | 2, 4, (__int128)7 << 64 | 6, 8, (__int128)10 << 64 | 9));
            CHECK(structures("pLlllp") == sum("pLlllp", (pair){ 11, 12 }, (large){ { 1, 2, 2, 4 } }, 13L, 14L, 15L, (pair){ 16, 17 }));
            CHECK(structures("fpfL") == sum("fpfL", (point){ 1, 2, 3 }, (pair){ 11, 12 }, (point){ 4, 5, 6 }, (large){ { 1, 2, 2, 4 } }));
            CHECK(points("ffflfd") == sum("ffflfd", (point){ 1, 2, 3 }, (point){ 4, 5, 6 }, (point){ 7, 8, 9 }, 11L, (point){ 10, 11, 12 }, 13.0));
            return 0;
        }
        """,
        model);

    // What the type says is taken as of any other function, and what follows is where that ends
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void TheyFollowTheArgumentsThatTheTypeHas(AddressModel model) => Check(
        """
            .globl after_ten, after_eight, of_a_pair, to_memory
        after_ten:
            stp x29, x30, [sp, #-16]!
            sub sp, sp, #48
            // (the ninth has four bytes, and the stack goes on at a multiple of eight)
            mov w9, #9
            str w9, [sp]
            str x0, [sp, #8]
            mov x9, #21
            mov x10, #22
            stp x9, x10, [sp, #16]
            fmov d0, #2.0
            fmov d1, #3.0
            mov x0, #1
            mov x1, #2
            mov x2, #3
            mov x3, #4
            mov x4, #5
            mov x5, #6
            mov x6, #7
            mov x7, #8
            bl named_ten
            add sp, sp, #48
            ldp x29, x30, [sp], #16
            ret
        after_eight:
            stp x29, x30, [sp, #-16]!
            mov x1, x0
            mov x0, #100
            mov x2, #21
            fmov d0, #2.0
            fmov d1, #3.0
            bl named_two
            ldp x29, x30, [sp], #16
            ret
        of_a_pair:
            // (a structure in two registers)
            stp x29, x30, [sp, #-16]!
            mov x1, #31
            bl pair_of
            sub x0, x0, x1
            ldp x29, x30, [sp], #16
            ret
        to_memory:
            // (one that is returned in memory, whose address is in x8)
            stp x29, x30, [sp, #-48]!
            add x8, sp, #16
            mov x1, #41
            bl large_of
            ldp x0, x1, [sp, #16]
            ldp x2, x3, [sp, #32]
            add x0, x0, x1
            add x0, x0, x2
            add x0, x0, x3
            ldp x29, x30, [sp], #48
            ret
        """,
        Sums +
        """
        long named_ten(long a, long b, long c, long d, long e, long f, long g, long h, int i, const char *kinds, ...)
        {
            va_list list;
            __builtin_va_start(list, kinds);
            long result = of_list(kinds, list) + a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7 * g + 8 * h + 9 * i;
            __builtin_va_end(list);
            return result;
        }
        long named_two(int a, const char *kinds, double x, ...)
        {
            va_list list;
            __builtin_va_start(list, x);
            long result = of_list(kinds, list) + a + (long)(x * 16);
            __builtin_va_end(list);
            return result;
        }
        pair pair_of(const char *kinds, ...)
        {
            va_list list;
            __builtin_va_start(list, kinds);
            pair result = { of_list(kinds, list), 3 };
            __builtin_va_end(list);
            return result;
        }
        large large_of(const char *kinds, ...)
        {
            va_list list;
            __builtin_va_start(list, kinds);
            large result = { { of_list(kinds, list), 3, 4, 5 } };
            __builtin_va_end(list);
            return result;
        }
        long after_ten(const char *), after_eight(const char *), of_a_pair(const char *), to_memory(const char *);
        int check(void)
        {
            CHECK(after_ten("ldld") == named_ten(1, 2, 3, 4, 5, 6, 7, 8, 9, "ldld", 21L, 2.0, 22L, 3.0));
            CHECK(after_eight("ld") == named_two(100, "ld", 2.0, 21L, 3.0));
            CHECK(of_a_pair("l") == pair_of("l", 31L).first - 3);
            CHECK(to_memory("l") == large_of("l", 41L).parts[0] + 12);
            return 0;
        }
        """,
        model);

    // The function is one of any that a pointer may lead to, is branched to with the arguments of the caller, and is called by
    // a function that takes the registers, which has no memory of its own
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void TheyAreHandedOn(AddressModel model) => Check(
        """
            .globl by_pointer, branches, passes_on, calls_back, called_back
        by_pointer:
            // by_pointer(function, kinds, x, y)
            stp x29, x30, [sp, #-16]!
            mov x9, x0
            mov x0, x1
            mov x1, x2
            fmov d1, #4.0
            blr x9
            ldp x29, x30, [sp], #16
            ret
        branches:
            b sum
        passes_on:
            // (what the function in between changes is seen)
            stp x29, x30, [sp, #-32]!
            str x19, [sp, #16]
            mov x19, x1
            bl between
            add x0, x0, x19
            ldr x19, [sp, #16]
            ldp x29, x30, [sp], #32
            ret
        between:
            stp x29, x30, [sp, #-32]!
            mov x2, #5
            mov x3, #6
            mov x4, #7
            mov x5, #8
            mov x6, #9
            mov x7, #10
            mov x9, #11
            str x9, [sp, #-16]!
            fmov d0, #1.0
            bl sum
            add sp, sp, #16
            ldp x29, x30, [sp], #32
            ret
        calls_back:
            // (while the arguments are read, another call of the same function has others)
            stp x29, x30, [sp, #-16]!
            mov x1, #1
            adrp x2, called_back
            add x2, x2, :lo12:called_back
            mov x3, #3
            fmov d0, #4.0
            bl sum
            ldp x29, x30, [sp], #16
            ret
        called_back:
            stp x29, x30, [sp, #-16]!
            adrp x0, kinds
            add x0, x0, :lo12:kinds
            mov x1, #51
            mov x2, #52
            mov x3, #53
            fmov d0, #14.0
            bl sum
            ldp x29, x30, [sp], #16
            ret
            .section .rodata
        kinds: .asciz "llld"
        """,
        Sums +
        """
        long fixed(const char *kinds, long x, double y, double z) { return *kinds + x + (long)(y + z); }
        long by_pointer(void *function, const char *kinds, long x, double y), passes_on(const char *, long), calls_back(const char *), called_back(void);
        long branches(const char *, long, double, long, long, long, long, long, long, long, long, double);
        int check(void)
        {
            CHECK(by_pointer(sum, "ldd", 77, 0.5) == sum("ldd", 77L, 0.5, 4.0));
            CHECK(by_pointer(fixed, "a", 77, 0.5) == 'a' + 77 + 4);
            CHECK(branches("ldllllllld", 1, 2.5, 3, 4, 5, 6, 7, 8, 9, 10, 0.5) == sum("ldllllllld", 1L, 2.5, 3L, 4L, 5L, 6L, 7L, 8L, 9L, 0.5));
            CHECK(branches("ldlllllllld", 1, 2.5, 3, 4, 5, 6, 7, 8, 9, 10, 0.5) == sum("ldlllllllld", 1L, 2.5, 3L, 4L, 5L, 6L, 7L, 8L, 9L, 10L, 0.5));
            CHECK(passes_on("llllllldl", 4) == 4 + sum("llllllldl", 4L, 5L, 6L, 7L, 8L, 9L, 10L, 1.0, 11L));
            CHECK(called_back() == sum("llld", 51L, 52L, 53L, 14.0));
            CHECK(calls_back("lcld") == sum("lcld", 1L, called_back, 3L, 4.0));
            return 0;
        }
        """,
        model);

    /// <summary>A function of the host has its variable arguments one after the other, which machine code cannot give it.</summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void AFunctionOfTheHostIsNotCalledByAPointer(AddressModel model)
    {
        using var program = Build(
            """
                .globl by_pointer
            by_pointer:
                stp x29, x30, [sp, #-16]!
                mov x9, x0
                mov x0, #5
                mov x1, #6
                blr x9
                ldp x29, x30, [sp], #16
                ret
            """,
            [
                """
                long tell(long, ...), by_pointer(void *);
                __attribute__((noinline)) long own(long first, ...)
                {
                    __builtin_va_list list;
                    __builtin_va_start(list, first);
                    return first * 10 + __builtin_va_arg(list, long);
                }
                long (*volatile pointer)(long, ...) = tell;
                long c(void) { return pointer(5, 6L); }
                long machine_code(int is_of_host) { return by_pointer(is_of_host ? (void *)tell : own); }
                """,
            ],
            model);
        program.BindImport("env", "tell", typeof(VariableArgumentTests).GetMethod(nameof(Tell))!);
        Assert.Equal(50, program.Call<long>("c"));
        Assert.Equal(56, program.Call<long>("machine_code", 0));
        Assert.ThrowsAny<TrapException>(() => program.Call<long>("machine_code", 1));
    }

    public static long Tell(long first, long arguments) => first * 10;

    // Only then does a function look for what it was given
    [Theory]
    [InlineData("bl sum", true)]
    [InlineData("nop", false)]
    public void OnlyAProgramWithSuchCallsLooksForThem(string call, bool isThere)
    {
        using var program = Build($".globl calls\ncalls: stp x29, x30, [sp, #-16]!\n{call}\nldp x29, x30, [sp], #16\nret", [Sums + "void calls(const char *); void run(void) { calls(\"\"); sum(\"\"); }"]);
        Assert.Equal(isThere, program.Linked.Modules.SelectMany(static module => module.Functions).Any(static function => function.Name == "rilica.machine.list"));
    }
}
