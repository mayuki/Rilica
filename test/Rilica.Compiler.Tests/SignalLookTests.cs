using System.Reflection.Emit;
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
        @wide = global [2 x i64] zeroinitializer, align 16
        @place = global ptr null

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

    /// <summary>
    /// The library's function as it is does nothing as long as its variable is 0. That is seen where the variable of the program is
    /// read, and only another number is a call.
    /// </summary>
    [Theory]
    [InlineData("eq", "label %done, label %some")]
    [InlineData("ne", "label %some, label %done")]
    public void OnlyWhereASignalHasComeIsItACall(string predicate, string targets)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build(model, $$"""
                @come = internal global i32 0, align 4

                define void @__rilica_look_for_signals() {
                  %n = load volatile i32, ptr @come, align 4
                  %is = icmp {{predicate}} i32 %n, 0
                  br i1 %is, {{targets}}
                some:
                  %l = load i32, ptr @looked, align 4
                  %m = add i32 %l, %n
                  store i32 %m, ptr @looked, align 4
                  br label %done
                done:
                  ret void
                }

                define void @raise(i32 %number) {
                  store i32 %number, ptr @come, align 4
                  ret void
                }

                define i32 @run(i32 %x) {
                  %r = load volatile i32, ptr @stop, align 4
                  %n = load i32, ptr @looked, align 4
                  %s = add i32 %n, %x
                  %t = add i32 %s, %r
                  ret i32 %t
                }
                """);
            Assert.Equal(1, LooksOf(program, "run"));
            var code = MethodCode.Of(program, "run").ToList();
            Assert.Equal(2, code.Count(static op => op == OpCodes.Volatile));
            Assert.True(code.FindIndex(static op => op == OpCodes.Brfalse || op == OpCodes.Brfalse_S) is > 0 and var jump && jump < code.IndexOf(OpCodes.Call));

            Assert.Equal(5, program.Call<int>("run", 5));
            program.Call("raise", 100);
            Assert.Equal(105, program.Call<int>("run", 5));
            Assert.Equal(205, program.Call<int>("run", 5));
            program.Call("raise", 0);
            Assert.Equal(205, program.Call<int>("run", 5));
        }
    }

    /// <summary>A program may have a function of that name itself, with a variable of another type, and calls of its own.</summary>
    [Fact]
    public void WithAFunctionOfTheProgramsOwn()
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            foreach (string type in (string[])["i32", "[4 x i8]", "{ i16, i16 }"])
            {
                using var program = Build(model, $$"""
                    @come = internal global {{type}} zeroinitializer, align 4

                    define void @__rilica_look_for_signals() {
                      %n = load volatile i32, ptr @come, align 4
                      %is = icmp eq i32 %n, 0
                      br i1 %is, label %done, label %some
                    some:
                      store i32 %n, ptr @looked, align 4
                      br label %done
                    done:
                      ret void
                    }

                    define void @last() {
                      store i32 7, ptr @come, align 4
                      musttail call void @__rilica_look_for_signals()
                      ret void
                    }

                    define i32 @run() {
                      call void @last()
                      %n = load i32, ptr @looked, align 4
                      ret i32 %n
                    }
                    """);
                Assert.Equal(7, program.Call<int>("run"));
            }
        }
    }

    /// <summary>C has any type be volatile, and programs have times, counts and pairs of words so.</summary>
    [Theory]
    [InlineData("load volatile i8, ptr @wide, align 16", "i8")]
    [InlineData("load volatile ptr, ptr @wide, align 16", "ptr")]
    [InlineData("load volatile float, ptr @wide, align 16", "float")]
    [InlineData("load volatile double, ptr @wide, align 16", "double")]
    [InlineData("load atomic double, ptr @wide monotonic, align 16", "double")]
    [InlineData("load volatile i128, ptr @wide, align 16", "i128")]
    [InlineData("load atomic i128, ptr @wide acquire, align 16", "i128")]
    [InlineData("load volatile <2 x i64>, ptr @wide, align 16", "<2 x i64>")]
    [InlineData("load i64, ptr @wide\n  call void @llvm.memcpy.p0.p0.i64(ptr @place, ptr @wide, i64 8, i1 true)", "i64")]
    [InlineData("load i64, ptr @wide\n  call void @llvm.memmove.p0.p0.i64(ptr @place, ptr @wide, i64 8, i1 true)", "i64")]
    public void WhateverTypeItHas(string read, string type)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            if (model == AddressModel.Host && read.StartsWith("load atomic i128", StringComparison.Ordinal))
            {
                // Several threads run such a program, for which this is not compiled (WideAtomicTests)
                continue;
            }

            using var program = Build(model, Look + $$"""

                declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)
                declare void @llvm.memmove.p0.p0.i64(ptr, ptr, i64, i1)

                define i32 @run() {
                  %r = {{read}}
                  %copy = alloca [16 x i8], align 16
                  store {{type}} %r, ptr %copy, align 16
                  %n = load i32, ptr @looked, align 4
                  ret i32 %n
                }
                """);
            Assert.Equal(1, LooksOf(program, "run"));
            Assert.Equal(1, program.Call<int>("run"));
        }
    }

    /// <summary>A handler writes to a variable of a function's own where it can have its address from elsewhere.</summary>
    [Theory]
    [InlineData("store ptr %own, ptr @place, align 8", 1)]
    [InlineData("store ptr %inside, ptr @place, align 8", 1)]
    [InlineData("call void @give(ptr %own)", 1)]
    [InlineData("%number = ptrtoint ptr %own to i64\n  store i64 %number, ptr @place, align 8", 1)]
    [InlineData("%one = select i1 %is, ptr %own, ptr @stop\n  store ptr %one, ptr @place, align 8", 1)]
    [InlineData("store ptr %other, ptr @place, align 8", 0)]
    [InlineData("%old = atomicrmw add ptr %own, i32 0 seq_cst, align 4", 0)]
    [InlineData("%same = icmp eq ptr %own, %other\n  store i1 %same, ptr @place, align 1", 0)]
    [InlineData("call void @llvm.lifetime.start.p0(i64 8, ptr %own)\n  store i32 5, ptr %own, align 4", 0)]
    [InlineData("call void @llvm.memcpy.p0.p0.i64(ptr %own, ptr %other, i64 4, i1 false)", 0)]
    public void OfItsOwnThatOthersCanReach(string use, int looks)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build(model, Look + $$"""

                declare void @llvm.lifetime.start.p0(i64, ptr)
                declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)

                define void @give(ptr %address) noinline {
                  store ptr %address, ptr @place, align 8
                  ret void
                }

                define i32 @run(i32 %x) {
                  %own = alloca [2 x i32], align 8
                  %other = alloca i32, align 4
                  %inside = getelementptr i8, ptr %own, i64 4
                  %is = icmp ne i32 %x, 0
                  store i32 %x, ptr %own, align 4
                  store i32 %x, ptr %other, align 4
                  {{use}}
                  %r = load volatile i32, ptr %own, align 4
                  %n = load i32, ptr @looked, align 4
                  %s = add i32 %r, %n
                  ret i32 %s
                }
                """);
            Assert.Equal(looks, LooksOf(program, "run"));
            Assert.Equal(looks + 5, program.Call<int>("run", 5));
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
