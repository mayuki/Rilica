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

    private static IEnumerable<Function> FunctionsOf(string body, string declaration)
    {
        var linker = new Linker.Linker(new Linker.LinkOptions { ExportAllFunctions = true, MachineCode = new MachineCodeBinder(MissingMachineCode.Error) }, NullLogger.Instance);
        linker.Add(Clang.CompileToModule($"extern {declaration}; void *used = (void *)f;", Clang.TripleAArch64, []));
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
}
