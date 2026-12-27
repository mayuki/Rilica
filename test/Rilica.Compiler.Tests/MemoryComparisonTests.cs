using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary><c>rilica.memory.compare</c>, by which a C library defines <c>memcmp</c>: a call of the runtime's comparison.</summary>
public class MemoryComparisonTests
{
    [Theory]
    [InlineData(AddressModel.Host, "CompareBlocks")]
    [InlineData(AddressModel.Isolated, "MemoryCompare")]
    public void IsAComparisonOfTheRuntimes(AddressModel model, string method)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"
                @a = internal global [16 x i8] c"0123456789abcdef"
                @b = internal global [16 x i8] c"0123456789abcxef"

                declare i32 @rilica.memory.compare(ptr, ptr, i64)

                define i32 @compare(i64 %n) {
                  %r = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  ret i32 %r
                }

                ; What is compared is what was there before the store, though the result is used after it
                define i32 @before(i64 %n) {
                  %r = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  store i8 57, ptr @a, align 1
                  %s = call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  store i8 48, ptr @a, align 1
                  %c = icmp sgt i32 %s, 0
                  %t = select i1 %c, i32 100, i32 0
                  %x = add i32 %t, %r
                  ret i32 %x
                }

                ; No one asks for the result
                define void @nothing(i64 %n) {
                  call i32 @rilica.memory.compare(ptr @a, ptr @b, i64 %n)
                  ret void
                }
                """), "compare.ll")],
            new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });
        Assert.Contains(method, MethodCode.CallsOf(program, "compare"));
        Assert.Equal(0, program.Call<int>("compare", 0L));
        Assert.Equal(0, program.Call<int>("compare", 13L));
        Assert.InRange(program.Call<int>("compare", 14L), int.MinValue, -1);
        Assert.Equal(100, program.Call<int>("before", 5L));
        program.Call("nothing", 5L);
    }
}
