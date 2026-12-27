using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The calls of a C library's function that looks for signals (<c>SignalLooks</c>): before each read of what a handler may
/// have written, and before nothing else. What it does with a real library is tested with the host's signals.
/// </summary>
public class SignalLookTests
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        @stop = global i32 0
        @looked = global i32 0

        """;

    /// <summary>The library's function. It reads a volatile variable itself.</summary>
    private const string Look = """
        define void @__rilica_look_for_signals() {
          %n = load volatile i32, ptr @looked, align 4
          %m = add i32 %n, 1
          store volatile i32 %m, ptr @looked, align 4
          ret void
        }
        """;

    private static CompiledProgram Build(AddressModel model, string program) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + program), "program.ll")],
        new CompiledProgram.Options { Link = options => options.AddressModel = model });

    private static int LooksOf(CompiledProgram program, string function) =>
        MethodCode.CallsOf(program, function).Count(static name => name == "__rilica_look_for_signals");

    [Theory]
    [InlineData("load volatile i32, ptr @stop, align 4", 1)]
    [InlineData("load atomic i32, ptr @stop monotonic, align 4", 1)]
    [InlineData("load atomic i32, ptr @stop acquire, align 4", 1)]
    [InlineData("load volatile i32, ptr getelementptr (i8, ptr @stop, i64 0), align 4", 1)]
    [InlineData("atomicrmw add ptr @stop, i32 0 seq_cst, align 4", 1)]
    [InlineData("load volatile i32, ptr %own, align 4", 0)]
    [InlineData("load volatile i32, ptr %inside, align 4", 0)]
    [InlineData("load i32, ptr @stop, align 4", 0)]
    public void BeforeAReadThatAHandlerMayHaveWritten(string read, int looks)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build(model, Look + $$"""

                define i32 @run(i32 %x) {
                  %own = alloca [2 x i32], align 4
                  %inside = getelementptr i8, ptr %own, i64 4
                  store volatile i32 %x, ptr %own, align 4
                  store volatile i32 %x, ptr %inside, align 4
                  %r = {{read}}
                  %n = load i32, ptr @looked, align 4
                  %s = add i32 %r, %n
                  ret i32 %s
                }
                """);
            Assert.Equal(looks, LooksOf(program, "run"));
            Assert.Equal(0, LooksOf(program, "__rilica_look_for_signals"));
            Assert.Equal(looks + (read.Contains("@stop") ? 0 : 5), program.Call<int>("run", 5));
        }
    }

    /// <summary>A program without handlers does not have the library's function, and one of that name may be another's.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("define i32 @__rilica_look_for_signals() {\n  ret i32 0\n}")]
    [InlineData("define void @__rilica_look_for_signals(i32 %x) {\n  ret void\n}")]
    public void NotWithoutTheLibrarysFunction(string other)
    {
        using var program = Build(AddressModel.Host, other + """

            define i32 @run() {
              %r = load volatile i32, ptr @stop, align 4
              ret i32 %r
            }
            """);
        Assert.Equal(0, LooksOf(program, "run"));
    }
}
