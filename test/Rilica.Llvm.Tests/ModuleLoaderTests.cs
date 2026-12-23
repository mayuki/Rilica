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
    public void ReadsIrAsText()
    {
        var module = ModuleLoader.Load(
            """
            target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-i128:128-n32:64-S128-ni:1:10:20"
            target triple = "wasm64-unknown-unknown"

            @counter = global i64 40

            define i64 @bump(i64 %by) {
            entry:
              %old = load i64, ptr @counter
              %new = add i64 %old, %by
              store i64 %new, ptr @counter
              ret i64 %new
            }
            """u8,
            "input.ll");

        Assert.Contains("wasm64", module.TargetTriple);
        var counter = Assert.Single(module.Globals, g => g.Name == "counter");
        Assert.Equal(40UL, Assert.IsType<ConstantInt>(counter.Initializer).ZExtValue);
        var bump = Assert.Single(module.Functions, f => f.Name == "bump");
        Assert.Equal([Opcode.Load, Opcode.Add, Opcode.Store, Opcode.Ret], bump.Blocks[0].Instructions.Select(i => i.Op));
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
}
