using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Vectors whose length is the processor's (<c>&lt;vscale x 4 x i32&gt;</c>, of AArch64's SVE). None is compiled; what
/// is asked here is that each function that has one is named, in every place where a function can have one. LLVM has no
/// size of such a type and ends the process when it is asked for one, so that nothing would be reported at all.
/// </summary>
public class ScalableVectorTests
{
    private const string Header =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"

        declare <vscale x 16 x i1> @llvm.aarch64.sve.ptrue.nxv16i1(i32)
        declare i64 @llvm.aarch64.sve.cntp.nxv16i1(<vscale x 16 x i1>, <vscale x 16 x i1>)
        declare i64 @llvm.vscale.i64()

        """;

    // (the constants are written as LLVM did before it had `splat`, which it reads as one)
    private const string Sevens = "<vscale x 16 x i8> shufflevector (<vscale x 16 x i8> insertelement (<vscale x 16 x i8> poison, i8 7, i64 0), <vscale x 16 x i8> poison, <vscale x 16 x i32> zeroinitializer)";
    private const string Halves = "<vscale x 4 x float> shufflevector (<vscale x 4 x float> insertelement (<vscale x 4 x float> poison, float 2.5, i64 0), <vscale x 4 x float> poison, <vscale x 4 x i32> zeroinitializer)";

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void AFunctionThatHasOneIsNamed(AddressModel model)
    {
        (string Name, string Type, string Ir)[] functions =
        [
            ("loaded", "<vscale x 16 x i8>", $"define void @loaded(ptr %p) {{ %v = load <vscale x 16 x i8>, ptr %p\n %s = add <vscale x 16 x i8> %v, {Sevens[19..]}\n store <vscale x 16 x i8> %s, ptr %p\n ret void }}"),
            ("written", "<vscale x 4 x float>", $"define void @written(ptr %p) {{ store {Halves}, ptr %p\n ret void }}"),
            ("zeroed", "<vscale x 2 x i64>", "define void @zeroed(ptr %p) { store <vscale x 2 x i64> zeroinitializer, ptr %p\n ret void }"),
            ("taken", "<vscale x 4 x i32>", "define i32 @taken(<vscale x 4 x i32> %v) { ret i32 1 }"),
            ("given", "<vscale x 4 x i32>", "define <vscale x 4 x i32> @given() { ret <vscale x 4 x i32> zeroinitializer }"),
            ("passed", "<vscale x 4 x i32>", "define i32 @passed() { %n = call i32 @taken(<vscale x 4 x i32> poison)\n ret i32 %n }"),
            ("local", "<vscale x 4 x i32>", "define void @local() { %v = alloca <vscale x 4 x i32>, align 16\n store i32 1, ptr %v\n ret void }"),
            ("pair", "<vscale x 4 x float>", "define void @pair() { %v = alloca { <vscale x 4 x float>, <vscale x 4 x float> }, align 16\n store i32 1, ptr %v\n ret void }"),
            ("indexed", "<vscale x 4 x i32>", "define ptr @indexed(ptr %p) { %v = getelementptr <vscale x 4 x i32>, ptr %p, i64 1\n ret ptr %v }"),
            ("asked", "<vscale x 16 x i1>", "define i64 @asked() { %t = call <vscale x 16 x i1> @llvm.aarch64.sve.ptrue.nxv16i1(i32 31)\n %n = call i64 @llvm.aarch64.sve.cntp.nxv16i1(<vscale x 16 x i1> %t, <vscale x 16 x i1> %t)\n ret i64 %n }"),
            ("length", "llvm.vscale", "define i64 @length() { %n = call i64 @llvm.vscale.i64()\n ret i64 %n }"),
        ];
        var module = ModuleLoader.Load(
            Encoding.UTF8.GetBytes(Header + string.Join('\n', functions.Select(static f => f.Ir)) + "\ndefine i32 @plain(i32 %n) { ret i32 %n }\n"), "scalable.ll");

        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build([module], new CompiledProgram.Options { Link = options => options.AddressModel = model }));

        Assert.Equal(functions.Select(static f => f.Name).Order(), error.Problems.Select(static p => p.Function).Distinct().Order());
        Assert.All(functions, function =>
        {
            string messages = string.Join('\n', error.Problems.Where(p => p.Function == function.Name).Select(static p => p.Message));
            Assert.Contains(function.Type, messages);
            Assert.Contains(function.Name == "length" ? "intrinsic" : "SVE", messages);
        });
    }
}
