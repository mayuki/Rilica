using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>The functions by which a C library defines those for strings (<c>rilica.string.…</c> and <c>rilica.memory.find</c>): calls of the runtime's.</summary>
public class MemoryFunctionTests
{
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AreTheRuntimes(AddressModel model)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"
                @text = internal global [32 x i8] c"a text to look for a letter in\00\00"
                @other = internal global [32 x i8] c"a text to look for a place in\00\00\00"
                @place = internal global [32 x i8] zeroinitializer

                declare i64 @rilica.string.length(ptr)
                declare i64 @rilica.string.find(ptr, i32)
                declare i32 @rilica.string.compare(ptr, ptr, i64)
                declare i64 @rilica.string.copy(ptr, ptr)
                declare i64 @rilica.memory.find(ptr, i32, i64)
                declare i64 @rilica.memory.find.last(ptr, i32, i64)

                define i64 @length() {
                  %r = call i64 @rilica.string.length(ptr @text)
                  ret i64 %r
                }

                define i64 @find(i32 %c) {
                  %r = call i64 @rilica.string.find(ptr @text, i32 %c)
                  ret i64 %r
                }

                define i32 @compare(i64 %most) {
                  %r = call i32 @rilica.string.compare(ptr @text, ptr @other, i64 %most)
                  ret i32 %r
                }

                define i64 @first(i32 %c, i64 %n) {
                  %r = call i64 @rilica.memory.find(ptr @text, i32 %c, i64 %n)
                  ret i64 %r
                }

                define i64 @last(i32 %c, i64 %n) {
                  %r = call i64 @rilica.memory.find.last(ptr @text, i32 %c, i64 %n)
                  ret i64 %r
                }

                ; What was there before the copy, which is made though no one asks how long the string is, and what is there after it
                define i64 @copy() {
                  %before = call i64 @rilica.string.length(ptr @place)
                  call i64 @rilica.string.copy(ptr @place, ptr @text)
                  %after = call i64 @rilica.string.length(ptr @place)
                  store i8 0, ptr @place, align 1
                  %wide = mul i64 %after, 100
                  %r = add i64 %wide, %before
                  ret i64 %r
                }
                """), "strings.ll")],
            new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });
        foreach (var (function, method) in ((string, string)[])[("length", "StringLength"), ("find", "StringFind"), ("compare", "StringCompare"), ("first", "MemoryFind"), ("last", "MemoryFindLast"), ("copy", "StringCopy")])
        {
            Assert.Contains(method, MethodCode.CallsOf(program, function));
        }

        Assert.Equal(30, program.Call<long>("length"));
        Assert.Equal(2, program.Call<long>("find", (int)'t'));
        Assert.Equal(30, program.Call<long>("find", (int)'z'));
        Assert.Equal('l' - 'p', program.Call<int>("compare", -1L));
        Assert.Equal(0, program.Call<int>("compare", 21L));
        Assert.Equal(2, program.Call<long>("first", (int)'t', 30L));
        Assert.Equal(-1, program.Call<long>("first", (int)'t', 2L));
        Assert.Equal(24, program.Call<long>("last", (int)'t', 30L));
        Assert.Equal(-1, program.Call<long>("last", (int)'z', 30L));
        Assert.Equal(3000, program.Call<long>("copy"));
        Assert.Equal(3000, program.Call<long>("copy"));
    }
}
