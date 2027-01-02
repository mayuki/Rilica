using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.Llvm.Tests;

public class ModuleLoaderTests
{
    [Fact]
    public void ReadsFunctionsGlobalsAndTheirTypes()
    {
        var module = Clang.CompileToModule(
            """
            struct point { char tag; long x; int y; };
            struct point origin = { 1, 2, 3 };
            static const char greeting[] = "hello";
            extern int imported(int);
            const char *greet(void) { return greeting; }
            int add(int a, int b) { return imported(a) + b; }
            """);

        Assert.Contains("wasm64", module.TargetTriple);
        Assert.Equal(64, module.PointerType.Bits);

        var origin = Assert.Single(module.Globals, g => g.Name == "origin");
        var point = Assert.IsType<StructType>(origin.ValueType);
        Assert.Equal(24, point.Size);

        // The members are at 0, 8 and 16. clang 20 and later write the padding between them as elements of the
        // initializer's type ({ i8, [7 x i8], i64, i32, [4 x i8] }), earlier ones leave it to the layout
        // ({ i8, i64, i32 }): the members are looked up by their offsets, which are the same in both
        Assert.Equal([0L, 8L, 16L], point.Offsets.Where(offset => offset is 0 or 8 or 16));
        Assert.All(point.Offsets, offset => Assert.Contains(offset, new[] { 0L, 1L, 8L, 16L, 20L }));
        var initializer = Assert.IsType<ConstantAggregate>(origin.Initializer);
        int x = Array.IndexOf(point.Offsets, 8L);
        Assert.Equal(2UL, Assert.IsType<ConstantInt>(initializer.Elements[x]).ZExtValue);

        var add = Assert.Single(module.Functions, f => f.Name == "add");
        Assert.False(add.IsDeclaration);
        Assert.Equal(2, add.Arguments.Length);
        Assert.Equal(32, add.FunctionType.Return.IntegerBits);
        Assert.Contains(add.Blocks[0].Instructions, i => i is CallInst { Callee: Function { Name: "imported" } });
        Assert.Equal(Opcode.Ret, add.Blocks[0].Terminator.Op);

        var imported = Assert.Single(module.Functions, f => f.Name == "imported");
        Assert.True(imported.IsDeclaration);
    }

    [Fact]
    public void ReadsControlFlowWithItsTargets()
    {
        var module = Clang.CompileToModule(
            """
            extern void then_branch(void);
            extern void else_branch(void);
            void choose(int c) { if (c == 7) then_branch(); else else_branch(); }
            int classify(int c) { switch (c) { case 1: return 10; case 5: return 50; case 9: return 90; case 13: return 7; default: return -1; } }
            """,
            "-fno-jump-tables");

        var choose = Assert.Single(module.Functions, f => f.Name == "choose");
        var branch = Assert.IsType<BranchInst>(choose.Blocks[0].Terminator);
        Assert.True(branch.IsConditional);
        var compare = Assert.IsType<ICmpInst>(branch.Operands[0]);
        Assert.Equal(IntPredicate.Eq, compare.Predicate);

        // The true target is the block that calls then_branch
        Assert.Contains(branch.TrueTarget.Instructions, i => i is CallInst { Callee: Function { Name: "then_branch" } });
        Assert.Contains(branch.FalseTarget!.Instructions, i => i is CallInst { Callee: Function { Name: "else_branch" } });
    }

    [Fact]
    public void ReadsTheWeightsOfBranches()
    {
        var module = Clang.CompileToModule(
            """
            extern void work(void);
            void expected(int c) { if (__builtin_expect(c == 7, 1)) work(); }
            void unexpected(int c) { if (__builtin_expect(c == 7, 0)) work(); }
            void unknown(int c) { if (c == 7) work(); }
            """,
            "-O1");
        (uint To, uint Past) WeightsOf(string name)
        {
            var branch = Assert.IsType<BranchInst>(Assert.Single(module.Functions, f => f.Name == name).Blocks[0].Terminator);
            return branch.TrueTarget.Instructions.Exists(static i => i is CallInst) ? (branch.TrueWeight, branch.FalseWeight) : (branch.FalseWeight, branch.TrueWeight);
        }

        var expected = WeightsOf("expected");
        Assert.True(expected.To > 100 * expected.Past && expected.Past > 0, $"{expected}");
        var unexpected = WeightsOf("unexpected");
        Assert.True(unexpected.Past > 100 * unexpected.To && unexpected.To > 0, $"{unexpected}");
        Assert.Equal((0u, 0u), WeightsOf("unknown"));
    }

    [Fact]
    public void ReadsImportAttributesAndInlineAssembly()
    {
        var module = Clang.CompileToModule(
            """
            __attribute__((import_module("host"), import_name("log"))) extern void host_log(long);
            __attribute__((export_name("entry"))) void run(void) {
                long current;
                __asm__("global.get current \n\t" "local.set %0 \n\t" : "=r"(current));
                host_log(current);
            }
            """);

        var log = Assert.Single(module.Functions, f => f.Name == "host_log");
        Assert.Equal("host", log.GetAttribute("wasm-import-module"));
        Assert.Equal("log", log.GetAttribute("wasm-import-name"));

        var run = Assert.Single(module.Functions, f => f.Name == "run");
        Assert.Equal("entry", run.GetAttribute("wasm-export-name"));
        var asm = Assert.Single(run.Blocks.SelectMany(b => b.Instructions).OfType<CallInst>(), c => c.Callee is InlineAsm);
        Assert.Contains("global.get current", ((InlineAsm)asm.Callee).AsmString);
    }

    [Fact]
    public void ReadsIRAsText()
    {
        var module = ModuleLoader.Load(
            """
            target triple = "wasm64-unknown-unknown"

            define i64 @twice(i64 %value) {
            entry:
              %sum = add i64 %value, %value
              ret i64 %sum
            }
            """u8,
            "twice.ll");

        var twice = Assert.Single(module.Functions, f => f.Name == "twice");
        Assert.Equal([Opcode.Add, Opcode.Ret], twice.Blocks[0].Instructions.Select(i => i.Op));
    }

    [Fact]
    public void ReadsTheBitsOfNumbersOf128Bits()
    {
        // (the last two are a NaN that signals, and one that is negative and has a payload)
        var module = ModuleLoader.Load(
            """
            @numbers = constant [6 x fp128] [
              fp128 1.0, fp128 -0.0, fp128 0xL8469898CC51701B83FFF921FB54442D1, fp128 0xL00000000000000007FFF000000000000,
              fp128 0xL00000000000000017FFF000000000000, fp128 0xL123456789ABCDEF0FFFF800000000000]
            """u8,
            "quads.ll");

        var numbers = Assert.IsType<ConstantAggregate>(Assert.Single(module.Globals).Initializer);
        Assert.Equal(
            [
                new UInt128(0x3FFF000000000000, 0), new UInt128(0x8000000000000000, 0), new UInt128(0x3FFF921FB54442D1, 0x8469898CC51701B8),
                new UInt128(0x7FFF000000000000, 0), new UInt128(0x7FFF000000000000, 1), new UInt128(0xFFFF800000000000, 0x123456789ABCDEF0),
            ],
            numbers.Elements.Select(static element => Assert.IsType<ConstantFloat>(element).QuadBits));
    }

    /// <summary>LLVM has one number (or null) for a vector with the same in every element, which is to be read as any other vector.</summary>
    [Theory]
    [InlineData("<3 x half>", "half 0x3FF8000000000000", "003E003E003E")]
    [InlineData("<2 x float>", "float 1.5", "0000C03F0000C03F")]
    [InlineData("<2 x float>", "float 0x7FF4000000000000", "0000A07F0000A07F")] // (a NaN that signals)
    [InlineData("<2 x double>", "double -0.0", "00000000000000800000000000000080")]
    [InlineData("<4 x i16>", "i16 -2", "FEFFFEFFFEFFFEFF")]
    public void ReadsVectorsOfOneNumber(string type, string element, string bytes)
    {
        var constant = Assert.IsType<ConstantBytes>(ReadConstant($"{type} splat ({element})"));
        Assert.IsType<VectorType>(constant.Type);
        Assert.Equal(bytes, Convert.ToHexString(constant.Data));
    }

    [Fact]
    public void ReadsVectorsOfOneWideNumber()
    {
        var quads = Assert.IsType<ConstantAggregate>(ReadConstant("<3 x fp128> splat (fp128 2.0)"));
        Assert.Equal(3, quads.Elements.Length);
        Assert.All(quads.Elements, static element => Assert.Equal(new UInt128(0x4000000000000000, 0), Assert.IsType<ConstantFloat>(element).QuadBits));

        var bits = Assert.IsType<ConstantAggregate>(ReadConstant("<4 x i1> splat (i1 true)"));
        Assert.Equal(4, bits.Elements.Length);
        Assert.All(bits.Elements, static element => Assert.Equal(1UL, Assert.IsType<ConstantInt>(element).ZExtValue));
    }

    /// <summary>A type that no function can use can still be that of a variable, which has the bits of its number then.</summary>
    [Fact]
    public void ReadsNumbersOfATypeThatIsNotCompiled()
    {
        var number = Assert.IsType<ConstantBytes>(ReadConstant("bfloat 1.0"));
        Assert.IsType<UnsupportedType>(number.Type);
        Assert.Equal("803F", Convert.ToHexString(number.Data));
        var vector = Assert.IsType<ConstantAggregate>(ReadConstant("<4 x bfloat> splat (bfloat 1.0)"));
        Assert.Equal(["803F", "803F", "803F", "803F"], vector.Elements.Select(static element => Convert.ToHexString(Assert.IsType<ConstantBytes>(element).Data)));
    }

    [Theory]
    [InlineData("<2 x ptr> zeroinitializer")]
    [InlineData("<2 x ptr> <ptr null, ptr null>")]
    [InlineData("<4 x i32> zeroinitializer")]
    [InlineData("<4 x float> zeroinitializer")]
    [InlineData("<2 x fp128> zeroinitializer")]
    [InlineData("<4 x float> splat (float 0.0)")]
    public void ReadsVectorsOfNothingButZeros(string constant) => Assert.IsType<VectorType>(Assert.IsType<ConstantZero>(ReadConstant(constant)).Type);

    private static Constant ReadConstant(string constant) => Assert.Single(ModuleLoader.Load(
        System.Text.Encoding.UTF8.GetBytes($"@value = constant {constant}"), "constant.ll").Globals).Initializer!;

    [Fact]
    public void ReadsWhereInTheSourceAnInstructionIsFrom()
    {
        // (clang names the file as it was given it: input.c, in a directory of the test's own, whose path clang for Windows
        // has as Windows writes it)
        var module = Clang.CompileToModule(
            """
            extern void host_log(long);
            static inline long twice(long x) {
                host_log(x);
                return x * 2;
            }
            long run(long x) {
                host_log(1);
                return twice(x) +
                    twice(x + 1);
            }
            """,
            "-g");

        var run = Assert.Single(module.Functions, f => f.Name == "run");
        Assert.NotNull(run.Location);
        Assert.Equal(6, run.Location.Line);
        Assert.Matches(@"[/\\]input\.c$", run.Location.File!.Path);
        Assert.Equal("input.c", System.IO.Path.GetFileName(run.Location.File.Name));

        var calls = run.Blocks.SelectMany(b => b.Instructions).OfType<CallInst>().Where(c => c.Callee is Function { Name: "host_log" }).ToArray();
        Assert.Equal(3, calls.Length);

        // Written in the function itself
        Assert.Equal(7, calls[0].Location!.Line);
        Assert.Equal(7, calls[0].Line);
        Assert.Equal(5, calls[0].Location!.Column);
        Assert.Null(calls[0].Location!.InlinedAt);
        Assert.Same(run.Location.File, calls[0].Location!.File);

        // Of a function that was put into this one: the line it was written at, and the calls it stands in place of
        Assert.Equal(3, calls[1].Location!.Line);
        Assert.Equal(8, calls[1].Location!.InlinedAt!.Line);
        Assert.Equal(8, calls[1].Location!.Outermost.Line);
        Assert.Equal(3, calls[2].Location!.Line);
        Assert.Equal(9, calls[2].Location!.Outermost.Line);
        Assert.Null(calls[2].Location!.Outermost.InlinedAt);
    }

    [Fact]
    public void AnInstructionOfAProgramWithoutDebugInformationIsFromNowhere()
    {
        var module = Clang.CompileToModule("extern void host_log(long); void run(void) { host_log(1); }");

        var run = Assert.Single(module.Functions, f => f.Name == "run");
        Assert.Null(run.Location);
        Assert.All(run.Blocks.SelectMany(b => b.Instructions), i => Assert.Null(i.Location));
        Assert.All(run.Blocks.SelectMany(b => b.Instructions), i => Assert.Equal(0, i.Line));
    }

    [Theory]
    [InlineData("/build", "kernel/fork.c", "/build/kernel/fork.c")]
    [InlineData("/build/out", "../linux/kernel/fork.c", "/build/linux/kernel/fork.c")]
    [InlineData("/build/out", "./init/../kernel/./fork.c", "/build/out/kernel/fork.c")]
    [InlineData("/build/out", "/src/linux/kernel/fork.c", "/src/linux/kernel/fork.c")]
    [InlineData("", "kernel/fork.c", "kernel/fork.c")]
    [InlineData("", "../kernel/fork.c", "../kernel/fork.c")]
    [InlineData("/", "../fork.c", "/../fork.c")]
    [InlineData(@"C:\build\out", @"..\kernel\fork.c", @"C:\build\kernel\fork.c")]
    [InlineData(@"C:\build\out", @"D:\src\fork.c", @"D:\src\fork.c")]
    public void ASourceFilesPathIsItsNameInItsDirectory(string directory, string name, string expected)
    {
        Assert.Equal(expected, new SourceFile { Directory = directory, Name = name }.Path);
    }
}
