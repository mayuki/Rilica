using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Many values that are each used once, by the next: computed within each other without end, they took all of the compiler's
/// stack (<c>FunctionCompiler.PlaceOnStack</c>).
/// </summary>
public class LongChainTests
{
    private const int Length = 20000;

    private static CompiledProgram Build(string type, string first, Func<int, string> next, AddressModel model)
    {
        var code = new StringBuilder($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            @self = global ptr @self
            define ptr @start() {
              ret ptr @self
            }
            define {{type}} @chain(i64 %a, ptr %p, double %d) {
              %v0 = {{first}}

            """);
        for (int i = 1; i < Length; i++)
        {
            code.AppendLine(next(i).Replace("$new", $"%v{i}").Replace("$last", $"%v{i - 1}").Replace("$between", $"%t{i}"));
        }

        code.AppendLine($"  ret {type} %v{Length - 1}\n}}");
        return CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(code.ToString()), "chain.ll")],
            new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void ASumOfManyNumbersIsComputed(AddressModel model)
    {
        using var program = Build("i64", "add i64 %a, 1", static i => i % 2 == 0 ? "$new = add i64 $last, %a" : "$new = xor i64 $last, 5", model);
        long expected = 8;
        for (int i = 1; i < Length; i++)
        {
            expected = i % 2 == 0 ? expected + 7 : expected ^ 5;
        }

        Assert.Equal(expected, program.Call<long>("chain", 7L, program.Call("start")!, 0.0));
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void OtherChainsAreComputed(AddressModel model)
    {
        using var doubles = Build("double", "fadd double %d, 1.0", static _ => "$new = fadd double $last, %d", model);
        Assert.Equal((0.5 * Length) + 1, doubles.Call<double>("chain", 0L, doubles.Call("start")!, 0.5));

        using var narrow = Build("i32", "trunc i64 %a to i32", static _ => "$between = trunc i32 $last to i8\n$new = zext i8 $between to i32", model);
        Assert.Equal(0x34, narrow.Call<int>("chain", 0x1234L, narrow.Call("start")!, 0.0));

        // Each load is of where the one before it says, which is always the same place
        using var loads = Build("ptr", "load ptr, ptr %p", static _ => "$new = load ptr, ptr $last", model);
        object start = loads.Call("start")!;
        Assert.Equal(start, loads.Call("chain", 0L, start, 0.0));
    }
}
