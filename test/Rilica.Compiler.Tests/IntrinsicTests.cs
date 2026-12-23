using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Intrinsics that only some versions of clang write, given as IR: the library that reads it is of one version
/// whatever the host's clang is, so these run the same everywhere. (What a C compiler makes of C is in
/// <c>Programs/builtins.c</c>.)
/// </summary>
public class IntrinsicTests
{
    private const string Prologue =
        """
        target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-i128:128-n32:64-S128-ni:1:10:20"
        target triple = "wasm64-unknown-unknown"

        """;

    private static CompiledProgram Build(string ir) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Prologue + ir), "intrinsics.ll")]);

    /// <summary>
    /// <c>llvm.ucmp</c> and <c>llvm.scmp</c> (LLVM 19): -1, 0 or 1 as the first value is below, equal to or above the
    /// second. clang 22 makes them of a kernel's comparison functions.
    /// </summary>
    [Fact]
    public void OrdersTwoValuesAsMinusOneZeroOrOne()
    {
        using var program = Build(
            """
            define i32 @ucmp64(i64 %a, i64 %b) {
              %r = call i32 @llvm.ucmp.i32.i64(i64 %a, i64 %b)
              ret i32 %r
            }
            define i32 @scmp64(i64 %a, i64 %b) {
              %r = call i32 @llvm.scmp.i32.i64(i64 %a, i64 %b)
              ret i32 %r
            }
            define i32 @ucmp32(i32 %a, i32 %b) {
              %r = call i32 @llvm.ucmp.i32.i32(i32 %a, i32 %b)
              ret i32 %r
            }
            define i32 @scmp32(i32 %a, i32 %b) {
              %r = call i32 @llvm.scmp.i32.i32(i32 %a, i32 %b)
              ret i32 %r
            }
            ; Operands narrower than a register: what is above their width is not theirs
            define i64 @ucmp8(i8 %a, i8 %b) {
              %r = call i64 @llvm.ucmp.i64.i8(i8 %a, i8 %b)
              ret i64 %r
            }
            define i64 @scmp16(i16 %a, i16 %b) {
              %r = call i64 @llvm.scmp.i64.i16(i16 %a, i16 %b)
              ret i64 %r
            }
            ; A result narrower than a register
            define i32 @scmp_narrow(i64 %a, i64 %b) {
              %r = call i2 @llvm.scmp.i2.i64(i64 %a, i64 %b)
              %wide = sext i2 %r to i32
              ret i32 %wide
            }
            define i32 @ucmp_narrow(i32 %a, i32 %b) {
              %r = call i8 @llvm.ucmp.i8.i32(i32 %a, i32 %b)
              %wide = sext i8 %r to i32
              ret i32 %wide
            }
            declare i32 @llvm.ucmp.i32.i64(i64, i64)
            declare i32 @llvm.scmp.i32.i64(i64, i64)
            declare i32 @llvm.ucmp.i32.i32(i32, i32)
            declare i32 @llvm.scmp.i32.i32(i32, i32)
            declare i64 @llvm.ucmp.i64.i8(i8, i8)
            declare i64 @llvm.scmp.i64.i16(i16, i16)
            declare i2 @llvm.scmp.i2.i64(i64, i64)
            declare i8 @llvm.ucmp.i8.i32(i32, i32)
            """);

        Assert.Equal(-1, program.Call<int>("ucmp64", 1L, -1L));
        Assert.Equal(1, program.Call<int>("ucmp64", -1L, 1L));
        Assert.Equal(0, program.Call<int>("ucmp64", long.MinValue, long.MinValue));
        Assert.Equal(1, program.Call<int>("scmp64", 1L, -1L));
        Assert.Equal(-1, program.Call<int>("scmp64", long.MinValue, long.MaxValue));
        Assert.Equal(0, program.Call<int>("scmp64", -7L, -7L));

        Assert.Equal(-1, program.Call<int>("ucmp32", 1, -1));
        Assert.Equal(1, program.Call<int>("ucmp32", int.MinValue, int.MaxValue));
        Assert.Equal(0, program.Call<int>("ucmp32", 5, 5));
        Assert.Equal(1, program.Call<int>("scmp32", 1, -1));
        Assert.Equal(-1, program.Call<int>("scmp32", int.MinValue, int.MaxValue));
        Assert.Equal(0, program.Call<int>("scmp32", -5, -5));

        // 0x180 and 0x7F as bytes are 0x80 and 0x7F; 0x18000 and 0x7FFF as 16 bits are -32768 and 32767
        Assert.Equal(1L, program.Call<long>("ucmp8", 0x180, 0x7F));
        Assert.Equal(-1L, program.Call<long>("ucmp8", 0x100, 0x01));
        Assert.Equal(0L, program.Call<long>("ucmp8", 0x1FF, 0xFF));
        Assert.Equal(-1L, program.Call<long>("scmp16", 0x18000, 0x7FFF));
        Assert.Equal(1L, program.Call<long>("scmp16", 0x10001, 0xFFFF));
        Assert.Equal(0L, program.Call<long>("scmp16", 0x1FFFF, -1));

        Assert.Equal(-1, program.Call<int>("scmp_narrow", -2L, 3L));
        Assert.Equal(1, program.Call<int>("scmp_narrow", 3L, -2L));
        Assert.Equal(0, program.Call<int>("scmp_narrow", 3L, 3L));
        Assert.Equal(-1, program.Call<int>("ucmp_narrow", 3, -2));
        Assert.Equal(1, program.Call<int>("ucmp_narrow", -2, 3));
    }
}
