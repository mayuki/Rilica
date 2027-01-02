using System.Text;
using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.Llvm.Tests;

/// <summary>Modules that LLVM links into one and runs its passes over, before the toolkit reads the result.</summary>
public class WholeProgramTests
{
    private static IEnumerable<Instruction> InstructionsOf(Function function) => function.Blocks.SelectMany(static b => b.Instructions);

    [Fact]
    public void WhatAModuleCallsOfAnotherIsInlinedOnceTheyAreOne()
    {
        byte[] program = Clang.CompileToBitcode(
            """
            extern long scale(long);
            long compute(void) { return scale(14); }
            """);
        byte[] library = Clang.CompileToBitcode("long scale(long value) { return value * 3; }");

        // Each alone, the call is a call
        Assert.Contains(InstructionsOf(ModuleLoader.Load(program, "program.o").Functions.Single(f => f.Name == "compute")), i => i is CallInst);

        var module = ModuleLoader.LoadLinked([new("program.o", program), new("library.o", library)], "whole", ModuleLoader.DefaultPasses);

        Assert.Equal("whole", module.Name);
        Assert.Contains("wasm64", module.TargetTriple);
        var compute = Assert.Single(module.Functions, f => f.Name == "compute");
        var result = Assert.Single(InstructionsOf(compute));
        Assert.Equal(Opcode.Ret, result.Op);
        Assert.Equal(42UL, Assert.IsType<ConstantInt>(result.Operands[0]).ZExtValue);

        // The function that was inlined is still the program's, for whoever else calls it
        Assert.False(Assert.Single(module.Functions, f => f.Name == "scale").IsDeclaration);
    }

    [Fact]
    public void WithoutPassesTheModulesAreOnlyLinked()
    {
        byte[] program = Clang.CompileToBitcode(
            """
            extern long scale(long);
            long compute(void) { return scale(14); }
            """);
        byte[] library = Clang.CompileToBitcode("long scale(long value) { return value * 3; }");

        var module = ModuleLoader.LoadLinked([new("program.o", program), new("library.o", library)], "whole", passes: null);

        var compute = Assert.Single(module.Functions, f => f.Name == "compute");
        var call = Assert.IsType<CallInst>(Assert.Single(InstructionsOf(compute), i => i is CallInst));
        Assert.False(Assert.IsType<Function>(call.Callee).IsDeclaration);
    }

    /// <summary>As clang 23 writes it, each file's assembly is for the processor that the file was compiled for.</summary>
    [Fact]
    public void AssemblyForSeveralProcessorsIsJoined()
    {
        static ModuleSource Source(string name, string processor) => new($"{name}.ll", Encoding.UTF8.GetBytes(
            $"""
            target triple = "aarch64-unknown-linux-musl"
            module asm(target_features: "+neon", target_cpu: "{processor}") ".ident \22{name}\22"
            """));

        var module = ModuleLoader.LoadLinked([Source("first", "generic"), Source("second", "cortex-a76"), Source("third", "generic")], "whole", passes: null);
        Assert.Equal(".ident \"first\"\n.ident \"second\"\n.ident \"third\"\n", module.ModuleAsm);
    }

    [Fact]
    public void AVariableOfOneModuleIsTheOneAnotherDeclares()
    {
        byte[] program = Clang.CompileToBitcode(
            """
            extern const long factor;
            long compute(long value) { return value * factor; }
            """);
        byte[] library = Clang.CompileToBitcode("const long factor = 5;");

        var module = ModuleLoader.LoadLinked([new("program.o", program), new("library.o", library)], "whole", ModuleLoader.DefaultPasses);

        // (the constant is known where it is used: there is no load of it any more)
        var factor = Assert.Single(module.Globals, g => g.Name == "factor");
        Assert.False(factor.IsDeclaration);
        Assert.DoesNotContain(InstructionsOf(module.Functions.Single(f => f.Name == "compute")), i => i is LoadInst);
    }

    [Fact]
    public void FunctionsOfTheSameNameThatAreLocalToTheirModulesStayApart()
    {
        byte[] first = Clang.CompileToBitcode(
            """
            __attribute__((noinline)) static long local(long value) { return value + 1; }
            long first(long value) { return local(value); }
            """);
        byte[] second = Clang.CompileToBitcode(
            """
            __attribute__((noinline)) static long local(long value) { return value + 2; }
            long second(long value) { return local(value); }
            """);

        var module = ModuleLoader.LoadLinked([new("first.o", first), new("second.o", second)], "whole", ModuleLoader.DefaultPasses);

        static Function CalleeOf(Function function) =>
            Assert.IsType<Function>(Assert.IsType<CallInst>(Assert.Single(InstructionsOf(function), i => i is CallInst)).Callee);
        var ofFirst = CalleeOf(module.Functions.Single(f => f.Name == "first"));
        var ofSecond = CalleeOf(module.Functions.Single(f => f.Name == "second"));
        Assert.NotSame(ofFirst, ofSecond);
        Assert.Equal(1UL, Assert.IsType<ConstantInt>(Assert.Single(InstructionsOf(ofFirst), i => i.Op == Opcode.Add).Operands[1]).ZExtValue);
        Assert.Equal(2UL, Assert.IsType<ConstantInt>(Assert.Single(InstructionsOf(ofSecond), i => i.Op == Opcode.Add).Operands[1]).ZExtValue);
    }

    [Fact]
    public void WhatLlvmRefusesToLinkIsAnErrorThatSaysWhy()
    {
        byte[] first = Clang.CompileToBitcode("long scale(long value) { return value * 3; }");
        byte[] second = Clang.CompileToBitcode("long scale(long value) { return value * 4; }");

        var error = Assert.Throws<ModuleLoadException>(
            () => ModuleLoader.LoadLinked([new("first.o", first), new("second.o", second)], "whole", ModuleLoader.DefaultPasses));

        Assert.Contains("second.o", error.Message);
        Assert.Contains("scale", error.Message);
    }

    [Fact]
    public void PassesThatLlvmDoesNotKnowAreAnError()
    {
        byte[] program = Clang.CompileToBitcode("long compute(void) { return 1; }");

        var error = Assert.Throws<ModuleLoadException>(() => ModuleLoader.LoadLinked([new("program.o", program)], "whole", "no-such-pass"));

        Assert.Contains("no-such-pass", error.Message);
    }

    [Fact]
    public void AModuleThatCannotBeReadIsAnErrorThatNamesIt()
    {
        byte[] program = Clang.CompileToBitcode("long compute(void) { return 1; }");
        byte[] broken = [(byte)'B', (byte)'C', 0xC0, 0xDE, 1, 2, 3, 4];

        var error = Assert.Throws<ModuleLoadException>(
            () => ModuleLoader.LoadLinked([new("program.o", program), new("broken.o", broken)], "whole", ModuleLoader.DefaultPasses));

        Assert.StartsWith("broken.o: ", error.Message);
    }

    /// <summary>
    /// Up to version 18, clang writes an empty node as the address of a local variable that the optimizer has removed from memory, and LLVM
    /// crashed when it linked the module, or inlined the function. (As text, so that it is the same with any clang.)
    /// </summary>
    [Theory]
    [InlineData("Ubuntu clang version 18.1.3 (1ubuntu1)", "metadata !{}", false)]
    [InlineData("Ubuntu clang version 18.1.3 (1ubuntu1)", "metadata !{}", true)]
    [InlineData("another compiler", "metadata !{}", false)]
    [InlineData("clang version 19.1.7", "metadata ptr undef", false)]
    public void VariablesThatAreNotInMemoryAreNoProblem(string compiler, string address, bool isFirst)
    {
        const string program =
            """
            define i32 @first() { ret i32 1 }
            define i32 @third() {
              %result = call i32 @second()
              ret i32 %result
            }
            declare i32 @second()
            """;
        string library =
            $$"""
            define i32 @second() !dbg !5 {
              call void @llvm.dbg.assign(metadata i1 undef, metadata !7, metadata !DIExpression(), metadata !12, {{address}}, metadata !DIExpression()), !dbg !13
              %result = call i32 @first(), !dbg !14
              ret i32 %result, !dbg !14
            }
            declare i32 @first()
            declare void @llvm.dbg.assign(metadata, metadata, metadata, metadata, metadata, metadata)

            !llvm.dbg.cu = !{!0}
            !llvm.module.flags = !{!2, !3}
            !llvm.ident = !{!4}
            !0 = distinct !DICompileUnit(language: DW_LANG_C11, file: !1, isOptimized: true, runtimeVersion: 0, emissionKind: FullDebug)
            !1 = !DIFile(filename: "second.c", directory: "/")
            !2 = !{i32 2, !"Debug Info Version", i32 3}
            !3 = !{i32 7, !"debug-info-assignment-tracking", i1 true}
            !4 = !{!"{{compiler}}"}
            !5 = distinct !DISubprogram(name: "second", scope: !1, file: !1, line: 5, type: !6, scopeLine: 5, spFlags: DISPFlagDefinition | DISPFlagOptimized, unit: !0, retainedNodes: !8)
            !6 = !DISubroutineType(types: !9)
            !7 = !DILocalVariable(name: "s", scope: !5, file: !1, line: 6, type: !10)
            !8 = !{!7}
            !9 = !{!11}
            !10 = !DICompositeType(tag: DW_TAG_structure_type, name: "s", file: !1, line: 1, size: 192, elements: !15)
            !11 = !DIBasicType(name: "int", size: 32, encoding: DW_ATE_signed)
            !12 = distinct !DIAssignID()
            !13 = !DILocation(line: 6, column: 3, scope: !5)
            !14 = !DILocation(line: 7, column: 3, scope: !5)
            !15 = !{}
            """;

        ModuleSource[] modules = [new("first.ll", System.Text.Encoding.UTF8.GetBytes(program)), new("second.ll", System.Text.Encoding.UTF8.GetBytes(library))];
        if (isFirst)
        {
            Array.Reverse(modules);
        }

        // (what the toolkit uses of the debug information is there: the lines and the types)
        var linked = ModuleLoader.LoadLinked(modules, "whole", passes: null, withRecords: true);
        var call = Assert.Single(InstructionsOf(linked.Functions.Single(f => f.Name == "second")), i => i is CallInst);
        Assert.Equal((7, "second.c"), (call.Location!.Line, call.Location.File!.Name));
        Assert.Equal([("s", 24L)], linked.Records!.Select(static record => (record.Name, record.Size)));

        var optimized = ModuleLoader.LoadLinked(modules, "whole", ModuleLoader.DefaultPasses, withRecords: true);
        Assert.Equal([Opcode.Ret], InstructionsOf(optimized.Functions.Single(f => f.Name == "third")).Select(static i => i.Op));
        Assert.Equal([("s", 24L)], optimized.Records!.Select(static record => (record.Name, record.Size)));
    }

    [Fact]
    public void ModulesOfTextAreLinkedAsThoseOfBitcode()
    {
        const string program =
            """
            declare i64 @scale(i64)
            define i64 @compute() {
              %result = call i64 @scale(i64 14)
              ret i64 %result
            }
            """;
        const string library =
            """
            define i64 @scale(i64 %value) {
              %result = mul i64 %value, 3
              ret i64 %result
            }
            """;

        var module = ModuleLoader.LoadLinked(
            [new("program.ll", System.Text.Encoding.UTF8.GetBytes(program)), new("library.ll", System.Text.Encoding.UTF8.GetBytes(library))],
            "whole",
            ModuleLoader.DefaultPasses);

        var result = Assert.Single(InstructionsOf(module.Functions.Single(f => f.Name == "compute")));
        Assert.Equal(42UL, Assert.IsType<ConstantInt>(result.Operands[0]).ZExtValue);
    }
}
