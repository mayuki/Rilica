using Microsoft.Extensions.Logging.Abstractions;
using Rilica.AArch64.Lifting;
using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.AArch64.Tests;

/// <summary>
/// What IR is made of machine code. What it computes is for the other tests to say; here it is that it is the IR which
/// the compiler makes good code of, as it does of what clang gives.
/// </summary>
public sealed class LiftedCodeTests
{
    private static Function Lift(string body, string declaration) => FunctionsOf(body, declaration).Single(static f => f is { Name: "f", IsDeclaration: false });

    /// <param name="head">What the declaration needs before it.</param>
    private static IEnumerable<Function> FunctionsOf(string body, string declaration, string head = "")
    {
        var linker = new Linker.Linker(new Linker.LinkOptions { ExportAllFunctions = true, MachineCode = new MachineCodeBinder(MissingMachineCode.Error) }, NullLogger.Instance);
        linker.Add(Clang.CompileToModule($"{head} extern {declaration}; void *used = (void *)f;", Clang.TripleAArch64, []));
        linker.Add(MachineCodeObject.Read(Clang.Run($".globl f\nf:\n{body}\n.data\ntable: .quad 1, 2, 3", "input.S", [], Clang.TripleAArch64), "test.o"));
        return linker.Link().Modules.SelectMany(static m => m.Functions);
    }

    /// <summary>The instructions of a function, without the branches that only go on.</summary>
    private static IEnumerable<Instruction> InstructionsOf(Function function) =>
        function.Blocks.SelectMany(static b => b.Instructions).Where(static i => i is not BranchInst { IsConditional: false });

    private static string[] Opcodes(Function function) =>
        [.. InstructionsOf(function).Select(static i => i is ICmpInst compare ? $"ICmp {compare.Predicate}" : i.Op.ToString())];

    [Theory]
    [InlineData("eq", "Eq")]
    [InlineData("hs", "Uge")]
    [InlineData("lo", "Ult")]
    [InlineData("hi", "Ugt")]
    [InlineData("ls", "Ule")]
    [InlineData("ge", "Sge")]
    [InlineData("lt", "Slt")]
    [InlineData("gt", "Sgt")]
    [InlineData("le", "Sle")]
    public void AComparisonAndItsConditionAreOneInstruction(string condition, string predicate) =>
        Assert.Equal([$"ICmp {predicate}", "ZExt", "Ret"], Opcodes(Lift($"cmp x0, x1\ncset w0, {condition}\nret", "unsigned f(long, long)")));

    [Fact]
    public void NothingIsLeftOfFlagsThatNothingAsksFor() =>
        Assert.Equal(["Add", "Ret"], Opcodes(Lift("adds x0, x0, x1\nret", "long f(long, long)")));

    [Fact]
    public void AnAddressInTwoStepsIsOneConstant()
    {
        var function = Lift("adrp x1, table\nadd x1, x1, :lo12:table\nldr x0, [x1, #8]\nret", "long f(void)");

        Assert.Equal(["Load", "Ret"], Opcodes(function));
        Assert.IsAssignableFrom<Constant>(InstructionsOf(function).First().Operands[0]);
    }

    [Fact]
    public void WhatIsKnownBeforeALoopIsKnownInIt()
    {
        // The start of a page is no address of its own: only with the rest of it, which is in the loop, is it one
        var function = Lift(
            """
                adrp x2, table
                cmp x0, x1
            0:  ldr x3, [x2, :lo12:table]
                sub x0, x0, #1
                cbnz x3, 1f
                cbnz x0, 0b
            1:  cset w0, lo
                ret
            """,
            "unsigned f(long, long)");

        var instructions = InstructionsOf(function).ToList();
        Assert.IsAssignableFrom<Constant>(instructions.OfType<LoadInst>().Single().Operands[0]);
        Assert.Single(instructions.OfType<ICmpInst>(), static compare => compare.Predicate == IntPredicate.Ult);
        Assert.Single(instructions, static i => i is PhiInst);
    }

    /// <summary>
    /// A hint that data is read or written soon is C's <c>__builtin_prefetch</c>: of the cache that it names, whether or not the data
    /// is said to be used once, for which a processor of another kind has no word that means the same.
    /// </summary>
    [Theory]
    [InlineData("prfm pldl1keep, [x0]", 0, 3)]
    [InlineData("prfm pldl2keep, [x0, #64]", 0, 2)]
    [InlineData("prfm pldl3keep, [x0, x1]", 0, 1)]
    [InlineData("prfm pstl1keep, [x0, x1, lsl #3]", 1, 3)]
    [InlineData("prfm pldl1strm, [x0, w1, sxtw]", 0, 3)]
    [InlineData("prfm pstl2strm, [x0]", 1, 2)]
    [InlineData("prfum pldl1keep, [x0, #-1]", 0, 3)]
    [InlineData("prfm pldl1keep, table", 0, 3)]
    public void AHintAtDataThatIsUsedSoonIsKept(string hint, int write, int locality)
    {
        var function = Lift($"{hint}\nret", "void f(char *, long)");

        var call = Assert.IsType<CallInst>(Assert.Single(InstructionsOf(function), static i => i.Op == Opcode.Call));
        Assert.Equal("llvm.prefetch.p0", Assert.IsAssignableFrom<Function>(call.Callee).Name);
        Assert.Equal([(ulong)write, (ulong)locality, 1UL], call.Operands.Skip(1).Take(3).Select(static operand => Assert.IsType<ConstantInt>(operand).ZExtValue));
    }

    /// <summary>
    /// A hint at instructions that run soon is nothing, since what is translated has its code elsewhere; nor is one at the cache of
    /// the whole system (<c>pldslckeep</c>, by its number for assemblers that do not know the name), nor an operation that Arm has
    /// kept for later.
    /// </summary>
    [Theory]
    [InlineData("prfm plil1keep, [x0]")]
    [InlineData("prfm plil2strm, [x0, x1]")]
    [InlineData("prfm #0x06, [x0]")]
    [InlineData("prfm #0x16, [x0, x1]")]
    [InlineData("prfm #0x18, [x0]")]
    [InlineData("prfm plil1keep, table")]
    public void AHintAtInstructionsIsNothing(string hint) =>
        Assert.Equal(["Ret"], Opcodes(Lift($"{hint}\nret", "void f(char *, long)")));

    [Fact]
    public void ALoopCarriesOnlyWhatItChanges()
    {
        var function = Lift(
            """
                mov x3, #0
            0:  add x3, x3, x2
                subs x0, x0, #1
                b.ne 0b
                add x0, x3, x1
                ret
            """,
            "long f(long, long, long)");

        Assert.Equal(2, InstructionsOf(function).Count(static i => i.Op == Opcode.Phi));
    }

    /// <summary>
    /// The start of a page is that of other places of the variable too, where its alignment says that they are in one page.
    /// </summary>
    [Theory]
    [InlineData(4, 8, 12, true)]
    [InlineData(4, 8, 16, false)]
    [InlineData(4, 4, -4, false)]
    [InlineData(12, 0, 4095, true)]
    [InlineData(13, 0, 4096, false)]
    [InlineData(3, 24, 24, true)]
    public void AnAddressMayBeOfThePageOfAnother(int alignment, int ofPage, int low, bool isKnown)
    {
        var function = Lift($"""
            adrp x9, aligned+{ofPage}
            ldrb w0, [x9, :lo12:aligned+{low}]
            ret
            .section .data.aligned, "aw"
            .p2align {alignment}
        aligned: .zero 8192
        """, "unsigned char f(void)");

        Assert.Equal(isKnown, Assert.Single(InstructionsOf(function), static i => i.Op == Opcode.Load).Operands[0] is not Instruction);
    }

    [Fact]
    public void ACopyOfAnAddressIsTheAddress()
    {
        var function = Lift("""
            adrp x10, table
            add x10, x10, :lo12:table
            tbz w1, #0, 1f
            mov x9, x2
        1:  tbz w1, #0, 2f
            mov x8, x10
            b 3f
        2:  mov x8, x10
        3:  ldr x0, [x8]
            ret
        """, "long f(int, int, long)");

        Assert.IsNotType<Instruction>(Assert.Single(InstructionsOf(function), static i => i.Op == Opcode.Load).Operands[0], exactMatch: false);
        Assert.DoesNotContain(InstructionsOf(function), static i => i.Op is Opcode.Phi or Opcode.Or);
    }

    /// <summary>
    /// What a first translation finds to be the same may be different things in the second, which knows more and writes it in
    /// another way.
    /// </summary>
    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, false)]
    public void WhatIsTakenToBeTheSameIsLookedAtAgain(int one, int other, bool isSame)
    {
        const int register = 5;
        var function = new Function { Type = IRTypes.Pointer, FunctionType = new FunctionType { Return = IRTypes.Void, Params = [] } };
        BasicBlock[] blocks = [.. Enumerable.Range(0, 5).Select(_ => function.AddBlock(new BasicBlock { Type = IRTypes.Label }))];
        var (entry, left, right, together, last) = (blocks[0], blocks[1], blocks[2], blocks[3], blocks[4]);
        var registers = new Registers(
            new() { [entry] = [], [left] = [entry], [right] = [entry], [together] = [left, right], [last] = [together] }, new HashSet<(int, int)> { (together.Index, register) });
        registers.Write(left, register, InstructionBuilder.Constant(IRTypes.I64, one));
        registers.Write(right, register, InstructionBuilder.Constant(IRTypes.I64, other));

        Assert.Equal((UInt128)one, Assert.IsType<ConstantInt>(registers.Read(last, register)).Value);
        registers.Finish([]);
        Assert.Equal(isSame ? [] : [(together.Index, register)], registers.Mistaken);
    }

    // ---- Vectors ----

    private const string Vectors = "typedef unsigned char b16 __attribute__((vector_size(16))); typedef int s4 __attribute__((vector_size(16))); typedef unsigned char b8 __attribute__((vector_size(8)));";

    private static string[] OpcodesOfVectors(string body, string declaration)
    {
        // (what is only another name of the same bits is nothing to compute)
        string[] all = Opcodes(FunctionsOf(body, declaration, Vectors).Single(static f => f is { Name: "f", IsDeclaration: false }));
        return [.. all.Where(static name => name != nameof(Opcode.BitCast))];
    }

    [Fact]
    public void TheHalfThatIsZeroIsNotMadeForWhatTakesTheOther() =>
        Assert.Equal(["Add", "Sub", "Ret"], OpcodesOfVectors("add v0.8b, v0.8b, v1.8b\nsub v0.4h, v0.4h, v1.4h\nret", "b8 f(b8, b8)"));

    [Fact]
    public void ANumberThatGoesThroughAVectorRegisterIsTheNumber() =>
        Assert.Equal(["Add", "Ret"], OpcodesOfVectors("fmov d3, x0\nfmov x4, d3\nadd x0, x4, x1\nret", "long f(long, long)"));

    [Fact]
    public void ANumberIsHalfAVector() =>
        Assert.Equal(["Add", "Ret"], OpcodesOfVectors("fmov d1, x0\nadd v0.8b, v0.8b, v1.8b\nret", "b8 f(b8, long)"));

    [Theory]
    [InlineData("ins v0.d[1], v1.d[0]", 0, 2)]
    [InlineData("ins v0.d[1], v1.d[1]", 0, 3)]
    [InlineData("ins v0.d[0], v1.d[0]", 2, 1)]
    [InlineData("ins v0.d[0], v1.d[1]", 3, 1)]
    public void HalvesArePutTogetherWithoutANumberBetween(string instruction, params int[] mask)
    {
        var function = FunctionsOf($"{instruction}\nret", "b16 f(b16, b16)", Vectors).Single(static f => f is { Name: "f", IsDeclaration: false });

        Assert.Equal(mask, InstructionsOf(function).OfType<ShuffleVectorInst>().Single().Mask);
        Assert.DoesNotContain(InstructionsOf(function), static i => i.Op is Opcode.ExtractElement or Opcode.InsertElement);
    }

    /// <summary>
    /// Where a function has the program find out whether there are instructions for ciphers: where it begins, if it comes to one whatever is
    /// given to it and does nothing before that others see, and else at the instruction.
    /// </summary>
    [Theory]
    [InlineData("aese v0.16b, v1.16b", true)]
    [InlineData("ldr q2, [x0], #16\nsub w1, w1, #2\n0: aese v0.16b, v2.16b\nldp q2, q3, [x0], #32\nsubs w1, w1, #2\nb.gt 0b", true)]
    [InlineData("ld1 {v2.16b}, [x0]\nb 1f\n0: mov w0, #0\nret\n1: pmull v0.1q, v0.1d, v2.1d", true)]
    [InlineData("str q0, [x0]\naese v0.16b, v1.16b", false)]
    [InlineData("cbz w1, 0f\naese v0.16b, v1.16b\n0:", false)]
    [InlineData("ldadd w1, w1, [x0]\naese v0.16b, v1.16b", false)]
    [InlineData("0: ldr w2, [x0]\ncbz w2, 0b\naese v0.16b, v1.16b", false)]
    public void CiphersAreLookedForWhereAFunctionBeginsIfNothingShowsBefore(string body, bool isFirst)
    {
        var function = FunctionsOf($".arch armv8-a+crypto+lse\n{body}\nret", "b16 f(b16, b16, char *, int)", Vectors).Single(static f => f is { Name: "f", IsDeclaration: false });
        static bool IsCheck(Instruction instruction) => instruction is CallInst { Callee: Function { Name: "machine code's check for AES" } };
        var check = Assert.Single(InstructionsOf(function), IsCheck);

        // (what the arguments are in registers may come before)
        Assert.Equal(isFirst, check.Parent == function.Blocks[0] && check.Parent.Instructions.TakeWhile(static i => !IsCheck(i)).All(static i => i.Op is not (Opcode.Load or Opcode.Store)));
    }

    [Theory]
    [InlineData("fmov d0, x0")]
    [InlineData("add v0.8b, v0.8b, v0.8b")]
    public void WhatIsAboveIsSaidToBeZero(string instruction)
    {
        // (nothing said of it would be zero as well, until something else is made of what is not said)
        var function = FunctionsOf($"{instruction}\nret", "b16 f(b16, long)", Vectors).Single(static f => f is { Name: "f", IsDeclaration: false });
        var widened = InstructionsOf(function).Single(static i => i.Op is Opcode.InsertElement or Opcode.ShuffleVector && i.Type.Size == 16);

        Assert.Contains(widened.Operands, static operand => operand is ConstantZero);
    }

    [Fact]
    public void ALoadOfHalfARegisterIsStoredAsItIs() =>
        Assert.Equal(["Load", "Store", "Load", "Store", "Ret"], OpcodesOfVectors("ldr d0, [x1]\nstr d0, [x0]\nldr s0, [x1]\nstr s0, [x0]\nret", "void f(long *, long *)"));

    [Fact]
    public void LogicIsDoneWithTheElementsThatThereAre()
    {
        var function = FunctionsOf("add v0.4s, v0.4s, v1.4s\neor v0.16b, v0.16b, v1.16b\nadd v0.4s, v0.4s, v1.4s\nret", "s4 f(s4, s4)", Vectors)
            .Single(static f => f is { Name: "f", IsDeclaration: false });

        Assert.Equal(["Add", "Xor", "Add", "Ret"], Opcodes(function));

        // (what a load is of nobody has said yet)
        function = FunctionsOf("ldr q1, [x0]\nadd v0.4s, v0.4s, v0.4s\neor v0.16b, v1.16b, v0.16b\nadd v0.4s, v0.4s, v0.4s\nret", "s4 f(s4, s4 *)", Vectors)
            .Single(static f => f is { Name: "f", IsDeclaration: false });
        Assert.Equal(["Load", "Add", "BitCast", "Xor", "Add", "Ret"], Opcodes(function));
    }

    [Fact]
    public void ConstantsAreConstants()
    {
        var function = FunctionsOf("movi v1.8h, #1, lsl #8\nmvni v2.4s, #0\neor v0.16b, v0.16b, v2.16b\nadd v0.8h, v0.8h, v1.8h\nret", "b16 f(b16)", Vectors)
            .Single(static f => f is { Name: "f", IsDeclaration: false });
        var add = InstructionsOf(function).Single(static i => i.Op == Opcode.Add);

        Assert.Equal(Enumerable.Range(0, 16).Select(static i => (byte)(i % 2)), Assert.IsType<ConstantBytes>(add.Operands[1]).Data);
        Assert.Single(InstructionsOf(function), static i => i is { Op: Opcode.Xor, Operands: [_, ConstantBytes] });
    }

    [Theory]
    [InlineData("eor v1.16b, v1.16b, v2.16b", 6)]
    [InlineData("and v1.16b, v1.16b, v2.16b", 1)]
    [InlineData("orr v1.16b, v1.16b, v2.16b", 7)]
    [InlineData("orr v1.8b, v1.8b, v2.8b", 7, 8)]
    public void WhatIsComputedOfConstantsIsAConstant(string instruction, byte expected, int length = 16)
    {
        var function = FunctionsOf($"movi v1.16b, #3\nmovi v2.16b, #5\n{instruction}\nadd v0.16b, v0.16b, v1.16b\nret", "b16 f(b16)", Vectors)
            .Single(static f => f is { Name: "f", IsDeclaration: false });
        var add = Assert.Single(InstructionsOf(function), static i => i.Op != Opcode.Ret);

        Assert.Equal(Enumerable.Range(0, 16).Select(i => i < length ? expected : (byte)0), Assert.IsType<ConstantBytes>(add.Operands[1]).Data);
    }

    [Theory]
    [InlineData("movi v1.16b, #0", "movi v1.4s, #0", 0)]
    [InlineData("movi v1.16b, #3", "movi v1.8h, #3, lsl #8", 1)]
    [InlineData("movi v1.8h, #3", "movi v1.4h, #3", 1)]
    [InlineData("movi v1.16b, #0xff", "mvni v1.4s, #0", 0)]
    public void OneConstantOnBothWaysIsThatConstant(string one, string other, int phis) =>
        Assert.Equal(phis, OpcodesOfVectors($"cbz x0, 0f\n{one}\nb 1f\n0: {other}\n1: add v0.16b, v0.16b, v1.16b\nret", "b16 f(b16, long)").Count(static name => name == nameof(Opcode.Phi)));

    [Fact]
    public void AnArgumentOnTheStackIsAValueInAVectorRegisterToo() =>
        Assert.Equal(["Trunc", "ZExt", "Add", "Ret"], OpcodesOfVectors("ldr d0, [sp, #8]\nldr s1, [sp]\nfmov x0, d0\nfmov w1, s1\nadd x0, x0, x1\nret", "long f(long, long, long, long, long, long, long, long, long, long)"));

    [Fact]
    public void AVectorThatALoopLeavesAloneIsNoneOfItsOwn()
    {
        const string body =
            """
            0:  add v0.4s, v0.4s, v1.4s
                subs x0, x0, #1
                b.ne 0b
                eor v0.16b, v0.16b, v1.16b
                ret
            """;

        Assert.Equal(2, OpcodesOfVectors(body, "s4 f(s4, s4, long)").Count(static name => name == nameof(Opcode.Phi)));
    }

    [Theory]
    [InlineData(0x1200_0000, 1302)]
    [InlineData(0x9200_0000, 5334)]
    public void NumbersOfLogicalInstructionsAreWhatADisassemblerReads(uint and, int count)
    {
        A64Instruction[] instructions =
        [
            .. Enumerable.Range(0, 1 << 13)
                .Select(fields => new A64Instruction(and | (uint)fields << 10))
                .Where(static instruction => instruction.Encoding != A64Encoding.None),
        ];
        ulong[] numbers =
        [
            .. instructions
                .Select(static instruction => (Number: FunctionLifter.RunsOfOnes(instruction.N, instruction.imms, instruction.immr), Wide: instruction.sf != 0))
                .Select(static pair => pair.Wide ? pair.Number : (uint)pair.Number),
        ];

        string?[] texts = LlvmDisassembler.TextsOf([.. instructions.Select(static instruction => instruction.Word)]);

        Assert.Equal(count, numbers.Distinct().Count());
        Assert.All(texts.Zip(numbers), static pair => Assert.EndsWith($"#0x{pair.Second:x}", pair.First, StringComparison.Ordinal));
    }

    [Fact]
    public void WhatOnlyAJumpGoesByIsNoFunction()
    {
        // (an address in data is that of a function else, which the program would have beside this one)
        static int Count(string jump, string end) => FunctionsOf(
            $"""
            mov x15, x30
            adrp x9, places
            add x9, x9, :lo12:places
            ldr x9, [x9, x0, lsl #3]
            {jump}
            1: mov x0, #1
            {end}
            2: mov x0, #2
            {end}
            .section .data.rel.ro, "aw"
            places: .quad 1b, 2b
            """,
            "long f(long)").Count(static f => !f.IsDeclaration && f.Name != null);

        Assert.Equal(1, Count("br x9", "ret"));
        Assert.True(Count("blr x9", "ret x15") > 2);
    }

    [Theory]
    [InlineData("", 2, 1)]
    [InlineData(".data\npointer: .quad helper", 3, 7)]
    public void AFunctionGivesWhatItsCallersReadUnlessAPointerLeadsToIt(string pointer, int passed, int given)
    {
        // (of the two sums and the flags of one, the caller goes on with the first)
        var functions = FunctionsOf(
            $"""
                mov x15, x30
                bl helper
                add x0, x9, #1
                ret x15
            helper:
                add x9, x0, x1
                adds x10, x0, x2
                mov x11, x10
                ret
            {pointer}
            """,
            "long f(long, long, long)").Where(static f => !f.IsDeclaration).ToList();

        Assert.Equal(passed, CountOf(functions.Single(static f => f.Name == "f"), Opcode.Store));
        Assert.Equal(given, CountOf(functions.Single(static f => f.Name != "f" && CountOf(f, Opcode.Add) > 0), Opcode.Store));
    }

    [Fact]
    public void WhatIsReadForNobodyIsNotPassedThroughOthers()
    {
        // (x10 and x11 are added up for nobody, by a function that a function calls)
        var functions = FunctionsOf(
            """
                mov x15, x30
                mov x9, x0
                mov x10, x1
                mov x11, x2
                bl outer
                mov x0, x9
                ret x15
            outer:
                mov x16, x30
                bl inner
                ret x16
            inner:
                add x9, x9, #1
                add x10, x10, x11
                ret
            """,
            "long f(long, long, long)").Where(static f => !f.IsDeclaration).ToList();

        // (x9 to each and back)
        Assert.Equal([1, 1, 2], functions.Select(static f => CountOf(f, Opcode.Store)).Order());
        Assert.Equal(1, functions.Sum(static f => CountOf(f, Opcode.Add)));
    }

    /// <param name="length">The instructions of the function that two others branch to.</param>
    /// <param name="start">What the first of these does before.</param>
    /// <param name="end">What the long one does at its end.</param>
    [Theory]
    [InlineData(100, "nop", "ret", 2)]
    [InlineData(300, "nop", "ret", 1)]
    [InlineData(300, "stp x30, x19, [sp, #-16]!\nldp x30, x19, [sp], #16", "ret", 1)]
    [InlineData(300, "1: ldxr x2, [x0]\nstxr w3, x2, [x0]\ncbnz w3, 1b", "ret", 1)]

    // (it goes on in one that branches here, which is a loop of its own then)
    [InlineData(300, "nop", "cbz x0, f\nret", 1)]

    // It is the rest of one that branches here: the frame of that ends in it, on every way or on some,
    [InlineData(300, "nop", "mov sp, x14\nret", 2)]
    [InlineData(300, "nop", "cbz x0, 1f\nmov sp, x14\n1: ret", 2)]
    [InlineData(300, "sub sp, sp, #16", "ret", 2)]

    // it returns by another register, or has something else in the one for that,
    [InlineData(300, "mov x15, x30", "ret x15", 2)]
    [InlineData(300, "mov x30, #42", "ret", 2)]

    // or stores what the other has loaded
    [InlineData(300, "ldxr x2, [x0]", "ret", 2)]
    [InlineData(300, "ldxr x2, [x0]", "stxr w3, x2, [x0]\nret", 2)]
    public void ALongFunctionIsThereOnceForThoseThatBranchToIt(int length, string start, string end, int copies)
    {
        var functions = FunctionsOf(
            $"""
                mov x14, sp
                sub sp, sp, #32
                add sp, sp, #32
                mov x1, #1
                {start}
                b long
            .size f, . - f
            .type f, %function
            .globl g
            .type g, %function
            g:
                mov x14, sp
                mov x1, #2
                b long
            .size g, . - g
            .type long, %function
            long:
            .rept {length}
                eor x0, x1, x0, ror #7
            .endr
                {end}
            .size long, . - long
            """,
            "long f(long); extern long g(long); void *other = (void *)g");

        Assert.Equal(copies, functions.Count(static f => !f.IsDeclaration && CountOf(f, Opcode.Xor) >= 100));
    }

    [Theory]
    [InlineData("ldr x0, [x0]\nret", true)]
    [InlineData("ldr q0, [x0]\numov x0, v0.d[1]\nret", true)]
    [InlineData("ldr d0, [x0]\nfmov x0, d0\nret", true)]

    // (what the function that it calls gives it back is a load too, of the block of registers)
    [InlineData("mov x15, x30\nbl other\nmov x0, x9\nret x15\nother: mov x9, #3\nret", false)]

    // (one that stores something as well: what it gives back, and not what it computes from it)
    [InlineData("str x1, [x0, #8]\nldr x0, [x0]\nret", true)]
    [InlineData("sub sp, sp, #16\nstr x1, [x0, #8]\nldr x0, [x0]\nstr x0, [sp, #8]\nldr x0, [sp, #8]\nadd sp, sp, #16\nret", true)]
    [InlineData("str x1, [x0, #8]\nldr x0, [x0]\ntst x0, #4\ncset x0, ne\nret", true)]
    [InlineData("ldr x2, [x0]\nstr x2, [x1]\nret", false)]
    [InlineData("str x1, [x0, #8]\nldr x0, [x0]\nadd x0, x0, x1\nret", false)]
    public void ALoadThatALoopOfTheCallerMayWaitWithIsVolatile(string body, bool isVolatile)
    {
        var loads = InstructionsOf(Lift(body, "long f(long *, long *)")).OfType<LoadInst>().ToList();

        Assert.Equal(isVolatile, Assert.Single(loads).IsVolatile);
    }

    // (It stores what it gives back into the block of registers. That is not one of the stores after which the JIT loads again.)
    [Theory]
    [InlineData("ldr x0, [x0]\nret", true)]
    [InlineData("ldr x9, [x0, #8]\nadd x9, x9, #1\nstr x9, [x0, #8]\nldr x0, [x0]\nret", false, true)]
    [InlineData("ldr x1, [x0]\nadd x0, x1, #1\nret", false)]
    public void ALoadThatALoopOfMachineCodeMayWaitWithInAFunctionIsVolatile(string body, params bool[] areVolatile)
    {
        var functions = FunctionsOf($"mov x15, x30\nmov x14, x0\n1: mov x0, x14\nbl other\ncbz x0, 1b\nret x15\nother: {body}", "long f(long *)");
        var other = Assert.Single(functions, static f => f is { IsDeclaration: false, Name: not ("f" or "main") } && f.Name?.Contains("other", StringComparison.Ordinal) == true);

        // (its first loads are those of what it is given, from the block)
        var loads = InstructionsOf(other).OfType<LoadInst>().ToList();
        Assert.Equal(areVolatile, loads[^areVolatile.Length..].Select(static load => load.IsVolatile));
        Assert.DoesNotContain(loads[..^areVolatile.Length], static load => load.IsVolatile);
    }

    // Before a volatile load the program looks for signals. A loop that stores something needs that only of the loads by which
    // it branches, and by nothing else that changes: one that computes loads the number of its rounds each time.
    [Theory]
    [InlineData("1: ldr x3, [x0]\nadd x3, x3, #1\nstr x3, [x0]\nldr x2, [x0, #8]\ncbz x2, 1b\nret", new[] { false, true })]
    [InlineData("b 2f\n1: str x3, [x0]\nadd x3, x3, #1\n2: ldr x2, [x0, #8]\ncmp x2, #0\nb.eq 1b\nret", new[] { true })]
    [InlineData("1: ldr x2, [x0, #8]\ncbnz x2, 2f\nstr x1, [x0]\nb 1b\n2: ret", new[] { true })]
    [InlineData("1: ldr x2, [x0, #8]\nldr x2, [x2]\nstr x2, [x0]\ncbz x2, 1b\nret", new[] { true, true })]

    // (it does something about it and goes on)
    [InlineData("1: ldr x2, [x0, #8]\ncbz x2, 2f\nstr xzr, [x0, #8]\nmov x1, #1\n2: add x1, x1, #1\nstr x1, [x0]\nb 1b", new[] { true })]
    [InlineData("1: ldr x2, [x0, #8]\nadd x1, x1, #1\nstr x1, [x0]\ncbz x2, 2f\nmov x3, #1\n2: cbz x3, 1b\nret", new[] { true })]

    // (another thread or the handler counts up to a number that is in memory too; a bit; what the round before has loaded)
    [InlineData("1: str x1, [x0]\nadd x1, x1, #1\nldr x2, [x0, #8]\nldr x3, [x0, #16]\ncmp x2, x3\nb.lo 1b\nret", new[] { true, true })]
    [InlineData("1: str x1, [x0]\nadd x1, x1, #1\nldr x2, [x0, #8]\ntbz x2, #3, 1b\nret", new[] { true })]
    [InlineData("mov x2, #0\n1: cbnz x2, 2f\nstr x1, [x0]\nadd x1, x1, #1\nldr x2, [x0, #8]\nb 1b\n2: ret", new[] { true })]

    // (it waits for a change of what it saw last)
    [InlineData("mov x3, #0\n1: ldr x2, [x0]\ncmp x2, x3\nb.eq 2f\nsub x4, x4, #1\nmov x3, x2\ncbz x4, 3f\n2: str x1, [x0, #8]\nadd x1, x1, #1\nb 1b\n3: ret", new[] { true })]

    [InlineData("mov w3, #0\n1: ldr w2, [x0]\ncmp w2, w3\nb.ne 2f\nmov w2, w3\nb 3f\n2: cbz x4, 4f\nsub x4, x4, #1\n3: mov w3, w2\nstr x1, [x0, #8]\nadd x1, x1, #1\nb 1b\n4: ret", new[] { true })]

    // (a loop that is entered in two places, and one in another)
    [InlineData("cbz x1, 2f\n1: str x1, [x0, #8]\nadd x1, x1, #1\n2: str x1, [x0, #16]\nldr x2, [x0]\ncbz x2, 1b\nret", new[] { true })]
    [InlineData("1: mov x3, #9\n2: str x1, [x0, #8]\nldr x2, [x0]\ncbnz x2, 3f\nsubs x3, x3, #1\nb.ne 2b\nldr x4, [x0, x1]\nadd x1, x1, x4\nb 1b\n3: ret", new[] { true, false })]

    // (it waits, but not longer than some rounds, or until an element says so)
    [InlineData("1: str x1, [x0]\nldr x2, [x0, #8]\ncbnz x2, 2f\nsubs x1, x1, #1\nb.ne 1b\n2: ret", new[] { true })]
    [InlineData("1: str x1, [x0]\nldr x2, [x0, #8]\ncmp x2, #0\nccmp x1, #9, #4, eq\nadd x1, x1, #1\nb.ne 1b\nret", new[] { true })]
    [InlineData("1: ldr x2, [x0], #8\nstr xzr, [x1, #8]\nldr x3, [x1]\ncbnz x3, 2f\ncbnz x2, 1b\n2: ret", new[] { false, true })]

    // (one that computes: the number of its rounds)
    [InlineData("mov x2, #0\n1: str x2, [x1, x2, lsl #3]\nadd x2, x2, #1\nldr x3, [x0]\ncmp x2, x3\nb.lo 1b\nret", new[] { false })]
    [InlineData("1: ldr x2, [x1], #8\nstr x2, [x0, #8]\nldr x3, [x0]\ncmp x2, x3\nb.ne 1b\nret", new[] { false, false })]

    // (another thread, or the handler, adds to what is to be done, and the loop takes from it: a number, and a queue)
    [InlineData("1: str x1, [x0, #8]\nadd x1, x1, #1\nldr x2, [x0]\ncbz x2, 1b\nsub x2, x2, #1\nstr x2, [x0]\nb 1b", new[] { true })]
    [InlineData("1: str x1, [x0, #16]\nadd x1, x1, #1\nldp x2, x3, [x0]\ncmp x2, x3\nb.eq 1b\nadd x3, x3, #1\nstr x3, [x0, #8]\nb 1b", new[] { true, true })]

    // (one that computes, and has where it is in memory: what comes from there, and what decides whether there is room)
    [InlineData("1: ldp x2, x3, [x0]\ncmp x2, x3\nb.hs 2f\nstr xzr, [x1, x2, lsl #3]\nadd x2, x2, #1\nstr x2, [x0]\nb 1b\n2: ret", new[] { false, false })]
    [InlineData("1: ldr x2, [x0]\nldrb w3, [x1, x2]\nadd x2, x2, #1\nstr x2, [x0]\ncbnz w3, 1b\nret", new[] { false, false })]
    [InlineData("1: ldr x2, [x1], #8\ncbz x2, 1b\nldp x3, x4, [x0]\ncmp x3, x4\nb.hs 2f\nadd x3, x3, #1\nstr x3, [x0]\nb 1b\n2: ret", new[] { false, false, false })]

    [InlineData("1: ldr x2, [x1], #8\ncbz x2, 1b\nldp x3, x4, [x0]\ncmp x3, x4\nb.hs 2f\nstr x2, [x1, x2]\nldr x3, [x0]\nadd x3, x3, #1\nstr x3, [x0]\nb 1b\n2: ret", new[] { false, false, false, false })]

    // (without optimization the values are in the frame: one waits, one computes, and one stores nowhere else, so that the JIT
    // could do the load that is neither before the loop)
    [InlineData("sub sp, sp, #16\nstr xzr, [sp, #8]\n1: str x1, [x0]\nadd x1, x1, #1\nldr x2, [x0, #8]\nstr x2, [sp, #8]\nldr x2, [sp, #8]\ncbz x2, 1b\nadd sp, sp, #16\nret", new[] { true, false })]
    [InlineData("sub sp, sp, #16\nstr xzr, [sp, #8]\n1: ldr x2, [sp, #8]\nldr x3, [x0]\ncmp x2, x3\nb.hs 2f\nstr x2, [x1, x2, lsl #3]\nldr x2, [sp, #8]\nadd x2, x2, #1\nstr x2, [sp, #8]\nb 1b\n2: add sp, sp, #16\nret", new[] { false, false, false })]
    [InlineData("sub sp, sp, #16\nstr xzr, [sp, #8]\n1: ldr x2, [sp, #8]\nldr x2, [x1, x2, lsl #3]\nldr x3, [x0]\ncmp x2, x3\nb.eq 2f\nldr x2, [sp, #8]\nadd x2, x2, #1\nand x2, x2, #3\nstr x2, [sp, #8]\nb 1b\n2: add sp, sp, #16\nret", new[] { false, false, true, false })]

    // (a number that stays the same, and the elements, which are at another place each time)
    [InlineData("1: ldr x2, [x0]\nadd x2, x2, x1\nstr x2, [x0, x1, lsl #3]\nsubs x1, x1, #1\nb.ne 1b\nret", new[] { false })]
    [InlineData("1: ldr x2, [x0], #8\nstr x2, [x1], #8\ncbnz x2, 1b\nret", new[] { false })]

    // (the loop outside goes on by the load, and the one inside, which stores, does not)
    [InlineData("1: mov x3, #9\n2: str x3, [x0, x3, lsl #3]\nsubs x3, x3, #1\nb.ne 2b\nldr x2, [x0]\nldr x4, [x1]\nstr x2, [x0, #8]\ncbz x4, 1b\nret", new[] { false, true })]
    public void ALoadByWhichALoopWithAStoreBranchesIsVolatile(string body, bool[] areVolatile)
    {
        var loads = InstructionsOf(Lift(body, "void f(long *, long *)")).OfType<LoadInst>();

        Assert.Equal(areVolatile, loads.Select(static load => load.IsVolatile));
    }

    private static int CountOf(Function function, Opcode op) => InstructionsOf(function).Count(i => i.Op == op);
}
