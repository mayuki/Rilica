using Microsoft.Extensions.Logging.Abstractions;
using Rilica.AArch64.Lifting;
using Rilica.IR;
using Rilica.Linker;
using Rilica.TestSupport;
using static Rilica.AArch64.Tests.MachineCodeProgram;

namespace Rilica.AArch64.Tests;

/// <summary>
/// What functions in assembly take of the stack for nobody but themselves: it is no matter of the machine's stack then. What
/// that one is for is in <see cref="MachineCodeStackTests"/>.
/// </summary>
public sealed class MachineCodeFrameTests
{
    /// <summary>What there is of a frame in the IR of a function: whether it is on the machine's stack, its bytes, and what is done with it.</summary>
    private sealed record Frame(bool IsOnStack, long Size, int Loads, int Stores);

    /// <param name="others">Whose loads and stores count as well: what the function calls.</param>
    private static Frame FrameOf(string body, AddressModel model, string declaration = "long f(long, long)", params ReadOnlySpan<string> others)
    {
        var linker = new Linker.Linker(
            new LinkOptions { ExportAllFunctions = true, MachineCode = new MachineCodeBinder(MissingMachineCode.Error), AddressModel = model }, NullLogger.Instance);
        linker.Add(Clang.CompileToModule($"extern {declaration}; void *used = (void *)f; long c(long x) {{ return x + 1; }} long sum(long *x) {{ return x[0] + x[1]; }}", Clang.TripleAArch64, []));
        linker.Add(Object($".globl f\n.type f, %function\nf:\n{body}\n"));
        List<string> names = ["f", .. others];
        var instructions = linker.Link().Modules
            .SelectMany(static module => module.Functions)
            .Where(function => !function.IsDeclaration && names.Exists(name => function.Name!.StartsWith(name, StringComparison.Ordinal)))
            .SelectMany(static function => function.Blocks)
            .SelectMany(static block => block.Instructions).ToList();
        return new Frame(
            instructions.Exists(static i => i is CallInst { Callee: Function { Name: MachineCodeFunctions.EnterStack or MachineCodeFunctions.Stack or MachineCodeFunctions.SetStack } }),
            instructions.OfType<AllocaInst>().Where(static alloca => alloca.AllocatedType != RegisterBlock.Type).Sum(static alloca => alloca.AllocatedType.Size),
            instructions.Count(static i => i is LoadInst),
            instructions.Count(static i => i is StoreInst));
    }

    /// <summary>Registers that are kept, and what is put away until it is needed again, need no memory.</summary>
    [Theory]
    [InlineData(
        """
            stp x29, x30, [sp, #-48]!
            mov x29, sp
            stp x19, x20, [sp, #16]
            stp d8, d9, [sp, #32]
            mov x19, x0
            fmov d8, x1
            mov x0, x1
            bl c
            add x0, x0, x19
            fmov x1, d8
            add x0, x0, x1
            ldp d8, d9, [sp, #32]
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #48
            ret
        """)]
    [InlineData(
        """
            sub sp, sp, #32
            str x1, [sp, #8]
            str x30, [sp, #16]
        1:  bl c
            subs x1, x0, #100
            b.lt 1b
            ldr x1, [sp, #8]
            ldr x30, [sp, #16]
            add x0, x0, x1
            add sp, sp, #32
            ret
        """)]
    [InlineData(
        """
            // (two of 32 bits, which a function that is called by registers alone takes as well)
            stp w0, w1, [sp, #-16]!
            mov x15, x30
            bl g
            ldp w1, w2, [sp], #16
            add w0, w1, w2
            ret x15
        g:  str x15, [sp, #-16]!
            mov x15, #3
            mov x0, x15
            ldr x15, [sp], #16
            ret
        """)]
    public void WhatIsKeptThereIsNoMemory(string body)
    {
        foreach (var model in (AddressModel[])[AddressModel.Isolated, AddressModel.Host])
        {
            Assert.Equal(new Frame(IsOnStack: false, 0, 0, 0), FrameOf(body, model));
        }
    }

    /// <summary>With host addresses, a function has a variable for what it needs in memory. A program with a memory of its own has its stack in that.</summary>
    [Theory]

    // What is stored in one size and loaded in another (only what the code names is there then),
    [InlineData("sub sp, sp, #512\nstr x0, [sp, #256]\nldr w0, [sp, #260]\nadd sp, sp, #512\nret", 8, 1, 1)]

    // or stored in two places of the code
    [InlineData("str x0, [sp, #-16]!\ncbz x1, 1f\nstr x1, [sp]\n1: ldr x0, [sp], #16\nret", 8, 1, 2)]
    public void WhatIsMemoryIsAVariable(string body, long size, int loads, int stores)
    {
        Assert.Equal(new Frame(IsOnStack: false, size, loads, stores), FrameOf(body, AddressModel.Host));
        Assert.True(FrameOf(body, AddressModel.Isolated) is { IsOnStack: true, Size: 0 });
    }

    /// <summary>What others look for on the stack, or what no number says the size of, is on the machine's.</summary>
    [Theory]
    [InlineData("mov x15, x30\nstp x0, x1, [sp, #-16]!\nbl g\nadd sp, sp, #16\nret x15\ng: ldr x0, [sp, #8]\nret")]
    [InlineData("mov x15, x30\nbl g\nldr x0, [sp], #16\nret x15\ng: str x1, [sp, #-16]!\nret")]
    [InlineData("mov x15, x30\nstp x0, x1, [sp, #-16]!\nblr x1\nldr x0, [sp], #16\nret x15")]
    [InlineData("mov x9, sp\nsub sp, sp, x1\nstr x0, [sp]\nldr x0, [sp]\nmov sp, x9\nret")]

    // (an address says how deep the calls are, whoever has it: a function, the caller, memory, or the code itself)
    [InlineData("stp x0, x1, [sp, #-32]!\nstr x30, [sp, #16]\nmov x0, sp\nbl sum\nldr x30, [sp, #16]\nadd sp, sp, #32\nret")]
    [InlineData("sub sp, sp, #16\nmov x0, sp\nadd sp, sp, #16\nret")]
    [InlineData("mov x15, x30\nbl g\nret x15\ng: sub sp, sp, #16\nmov x0, sp\nadd sp, sp, #16\nret")]
    [InlineData("sub sp, sp, #16\nmov x9, sp\nstr x9, [x0]\nadd sp, sp, #16\nret")]
    [InlineData("sub sp, sp, #16\ncmp sp, x1\ncset x0, lo\nadd sp, sp, #16\nret")]
    [InlineData("sub sp, sp, #16\nmov x9, sp\nsub x0, x9, x0\nadd sp, sp, #16\nret")]

    // (what the caller has there may be meant)
    [InlineData("sub sp, sp, #16\nldr x0, [sp, x1]\nadd sp, sp, #16\nret")]
    [InlineData("mov x9, sp\nsub x10, x9, #64\nand sp, x10, #-64\nstr x0, [sp]\nldr x0, [sp]\nmov sp, x9\nret")]
    public void WhatIsSharedIsOnTheMachinesStack(string body)
    {
        foreach (var model in (AddressModel[])[AddressModel.Isolated, AddressModel.Host])
        {
            Assert.True(FrameOf(body, model).IsOnStack);
        }
    }

    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void WhatAFunctionTakesForItselfIsWhatItWas(AddressModel model) => Check(
        """
            .globl kept, table, sizes, ways, sometimes, rounds, pushed, above, unset
        kept:
            // (what is loaded again is what was stored, though the register had others in between)
            stp x29, x30, [sp, #-64]!
            stp x19, x20, [sp, #16]
            stp d8, d9, [sp, #32]
            str q0, [sp, #48]
            mov x19, x0
            mov x20, x1
            fmov d8, x0
            movi v9.16b, #7
            bl change
            fmov x2, d8
            fmov x3, d9
            add x0, x0, x19
            add x0, x0, x20
            add x0, x0, x2
            add x0, x0, x3, lsr #56
            ldr q0, [sp, #48]
            mov x4, v0.d[1]
            add x0, x0, x4
            ldp d8, d9, [sp, #32]
            ldp x19, x20, [sp, #16]
            ldp x29, x30, [sp], #64
            ret
        table:
            // (a buffer that another function fills, and that is looked up by numbers from outside)
            stp x29, x30, [sp, #-16]!
            sub sp, sp, #256
            str x1, [sp, #-16]!
            add x0, sp, #16
            mov x1, #32
            bl fill
            ldr x1, [sp], #16
            and x1, x1, #31
            ldr x0, [sp, x1, lsl #3]
            add x2, sp, #248
            ldr x2, [x2]
            add x0, x0, x2
            add sp, sp, #256
            ldp x29, x30, [sp], #16
            ret
        sizes:
            str x0, [sp, #-16]!
            strb w1, [sp, #3]
            strh w1, [sp, #6]
            str w1, [sp, #12]
            ldr x0, [sp]
            ldurh w2, [sp, #5]
            ldrsb x3, [sp, #12]
            add x0, x0, x2
            add x0, x0, x3
            add sp, sp, #16
            ret
        ways:
            sub sp, sp, #16
            str x0, [sp]
            cbz x1, 1f
            str x1, [sp]
            tbz x1, #0, 1f
            str x0, [sp, #8]
            b 2f
        1:  str xzr, [sp, #8]
        2:  ldp x0, x1, [sp], #16
            sub x0, x0, x1
            ret
        sometimes:
            // (computed in each round, and stored in one of them)
            sub sp, sp, #16
        1:  mul x2, x0, x0
            cmp x0, x1
            b.ne 2f
            str x2, [sp, #8]
        2:  subs x0, x0, #1
            b.ne 1b
            ldr x0, [sp, #8]
            add sp, sp, #16
            ret
        rounds:
            // (stored in each round, and loaded in the one after it: that is not what the round has stored)
            stp xzr, xzr, [sp, #-32]!
            mov x2, #0
        1:  ldr x3, [sp]
            add x2, x2, x3
            mul x4, x0, x0
            str x4, [sp]
            str x0, [sp, #16]
            subs x0, x0, #1
            ldr x5, [sp, #16]
            add x2, x2, x5
            b.ne 1b
            mov x0, x2
            add sp, sp, #32
            ret
        pushed:
            // (arguments for C, more than there are registers)
            stp x29, x30, [sp, #-16]!
            stp x0, x1, [sp, #-32]!
            str x0, [sp, #16]
            mov x2, #3
            mov x3, #4
            mov x4, #5
            mov x5, #6
            mov x6, #7
            mov x7, #8
            bl many
            add sp, sp, #32
            ldp x29, x30, [sp], #16
            ret
        above:
            // (arguments of C's, below which the function has something itself)
            stp x7, x6, [sp, #-32]!
            str x5, [sp, #16]
            ldr x0, [sp, #32]
            ldr x1, [sp, #40]
            ldr x2, [sp, #16]
            ldp x3, x4, [sp], #32
            sub x0, x0, x1
            sub x3, x3, x4
            madd x0, x0, x3, x2
            ret
        unset:
            // (nothing is there yet: it is no number of its own, and no fault either)
            sub sp, sp, #32
            ldr x1, [sp, #8]
            str x1, [sp, #16]
            ldr x2, [sp, #16]
            eor x1, x1, x2
            add x0, x0, x1
            add sp, sp, #32
            ret
        """,
        """
        typedef __attribute__((neon_vector_type(2))) u64 pair;
        long kept(long, long, pair), table(long, long), sizes(u64, u32), ways(long, long), sometimes(long, long), rounds(long), pushed(long, long), unset(long);
        long above(long, long, long, long, long, long, long, long, long, long), many(long, long, long, long, long, long, long, long, long, long, long);
        long change(long x) { __asm__ volatile("" ::: "x19", "x20", "v8", "v9"); return x * 3; }
        void fill(long *to, long n) { for (long i = 0; i < n; i++) to[i] = i * i + 1; }
        long many(long a, long b, long c, long d, long e, long f, long g, long h, long i, long j, long k)
        { return a + 2 * b + 3 * c + 5 * d + 7 * e + 11 * f + 13 * g + 17 * h + 19 * i + 23 * j + 29 * k; }
        int check(void)
        {
            CHECK(kept(5, 11, (pair){ 1, 100 }) == 15 + 5 + 11 + 5 + 7 + 100);
            for (long i = 0; i < 64; i++) CHECK(table(0, i) == (i & 31) * (i & 31) + 1 + 31 * 31 + 1);
            CHECK(sizes(0x1122334455667788, 0xBA98DCFE) == 0xDCFE3344FE667788 + 0xFE33 - 2);
            CHECK(ways(7, 0) == 7 && ways(7, 4) == 4 && ways(7, 5) == -2);
            CHECK(sometimes(5, 3) == 9);
            CHECK(rounds(4) == (16 + 9 + 4) + (4 + 3 + 2 + 1));
            CHECK(pushed(1, 2) == many(1, 2, 3, 4, 5, 6, 7, 8, 1, 2, 1));
            CHECK(above(0, 0, 0, 0, 0, 6, 7, 8, 20, 9) == 11 * 1 + 6);
            CHECK(unset(42) == 42);
            return 0;
        }
        """,
        model);

    /// <summary>
    /// Interpreters see so how deep the calls are: one function notes where the stack was, and another one, which takes as much
    /// as it needs, compares where it is with that.
    /// </summary>
    [Theory]
    [MemberData(nameof(Models), MemberType = typeof(MachineCodeProgram))]
    public void HowDeepCallsAreShowsByTheAddressesOfFrames(AddressModel model) => Check(
        """
            .globl begins, deeper
        begins:
            stp x29, x30, [sp, #-32]!
            mov x29, sp
            sub x9, x29, #16, lsl #12
            str x9, [x0]
            bl next
            ldp x29, x30, [sp], #32
            ret
        deeper:
            // (where the limit is, how many calls are to come, and how much each takes: those that are not made any more)
            stp x29, x30, [sp, #-32]!
            mov x29, sp
            ldr x9, [x0]
            sub x10, x29, x2
            cmp x10, x9
            b.lo 1f
            cbz x1, 1f
            sub sp, sp, x2
            sub x1, x1, #1
            bl deeper
            mov sp, x29
            ldp x29, x30, [sp], #32
            ret
        1:  mov x0, x1
            ldp x29, x30, [sp], #32
            ret
        """,
        """
        long begins(u64 *, long, long), deeper(u64 *, long, long);
        long next(u64 *limit, long calls, long size) { return deeper(limit, calls, size); }
        int check(void)
        {
            u64 limit;
            CHECK(begins(&limit, 10, 992) == 0);

            // (64 calls of 1 KB each)
            long left = begins(&limit, 1000, 992);
            CHECK(left > 1000 - 70 && left < 1000 - 58);
            return 0;
        }
        """,
        model);
}
