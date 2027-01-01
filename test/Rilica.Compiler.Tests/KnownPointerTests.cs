using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Calls through variables that hold one function in the whole program (<c>KnownPointers</c>), which are calls of that
/// function by its name, and those through what may hold another, which stay calls through the function table.
/// </summary>
public class KnownPointerTests
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>The functions that the variables may hold.</summary>
    private const string Functions = """
        define i32 @twice(i32 %x) noinline {
          %r = shl i32 %x, 1
          ret i32 %r
        }
        define i32 @square(i32 %x) noinline {
          %r = mul i32 %x, %x
          ret i32 %r
        }
        """;

    /// <summary>A call through the variable <c>@pointer</c>.</summary>
    private const string Call = """
        define i32 @run(i32 %x) {
          %f = load ptr, ptr @pointer, align 8
          %r = call i32 %f(i32 %x)
          ret i32 %r
        }
        """;

    /// <summary>Links files of a program, each a module of its own.</summary>
    private static CompiledProgram Build(AddressModel model, params string[] files) => CompiledProgram.Build(
        [.. files.Select(static (file, i) => ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + file), $"file{i}.ll"))],
        new CompiledProgram.Options { Link = options => options.AddressModel = model });

    /// <summary>The functions that <c>run</c> calls by their names. Every other call of the tests is one through the table.</summary>
    private static string[] CalledByName(CompiledProgram program)
    {
        string[] called = [.. MethodCode.CallsOf(program, "run").Where(static name => name is "twice" or "square" or "print")];
        Assert.Equal(called.Length == 0, MethodCode.Of(program, "run").Contains(OpCodes.Calli));
        return called;
    }

    /// <summary>As a library sets its pointers: the variable is in one file, what sets it in another, the call in a third.</summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void OneThatOneFunctionIsStoredTo(AddressModel model)
    {
        using var program = Build(
            model, "@pointer = global ptr null, align 8", $"@pointer = external global ptr\n{Functions}\ndefine void @start() {{\n  store ptr @twice, ptr @pointer, align 8\n  ret void\n}}",
            $"@pointer = external global ptr\n{Call}");
        Assert.Equal(["twice"], CalledByName(program));
        program.Call("start");
        Assert.Equal(42, program.Call<int>("run", 21));
    }

    [Fact]
    public void OneThatIsInitializedWithTheFunction()
    {
        using var program = Build(
            AddressModel.Host, $"@pointer = internal global ptr @square, align 8\n{Functions}\n{Call}\ndefine void @start() {{\n  store atomic ptr @square, ptr @pointer release, align 8\n  ret void\n}}");
        Assert.Equal(["square"], CalledByName(program));
        Assert.Equal(49, program.Call<int>("run", 7));
    }

    /// <summary>The words of a structure are known one by one, as are those of a constant in another file.</summary>
    [Theory]
    [InlineData("global", "define void @start() {\n  store <2 x ptr> <ptr @twice, ptr @square>, ptr getelementptr inbounds (i8, ptr @table, i64 8), align 8\n  ret void\n}")]
    [InlineData("global", "define void @start() {\n  store <2 x ptr> zeroinitializer, ptr getelementptr inbounds (i8, ptr @table, i64 8), align 8\n  ret void\n}")]
    [InlineData("constant", "define ptr @start() {\n  ret ptr @table\n}")]
    public void AWordOfAStructure(string kind, string other)
    {
        using var program = Build(
            AddressModel.Host, $"@table = {kind} {{ i64, ptr, ptr }} {{ i64 5, ptr @twice, ptr @square }}, align 8\n{Functions}\n{other}",
            $$"""
            @table = external {{kind}} { i64, ptr, ptr }
            define i32 @run(i32 %x) {
              %f = load ptr, ptr getelementptr inbounds ({ i64, ptr, ptr }, ptr @table, i64 0, i32 1), align 8
              %y = call i32 %f(i32 %x)
              %g = load ptr, ptr getelementptr inbounds (i8, ptr @table, i64 16), align 8
              %r = call i32 %g(i32 %y)
              %n = load i64, ptr @table, align 8
              %m = trunc i64 %n to i32
              %s = add i32 %r, %m
              ret i32 %s
            }
            """);
        Assert.Equal(["twice", "square"], CalledByName(program));
        Assert.Equal(41, program.Call<int>("run", 3));
    }

    /// <summary>Of a structure one word may hold anything, by a store that is of no pointer, and the other is known.</summary>
    [Fact]
    public void AWordBesideOneThatIsNotKnown()
    {
        using var program = Build(
            AddressModel.Host, $$"""
            @table = global { ptr, ptr } { ptr @twice, ptr @square }, align 8
            {{Functions}}
            define void @start(i32 %x) {
              store i32 %x, ptr getelementptr inbounds (i8, ptr @table, i64 4), align 4
              ret void
            }
            define i32 @run(i32 %x) {
              %g = load ptr, ptr getelementptr inbounds (i8, ptr @table, i64 8), align 8
              %r = call i32 %g(i32 %x)
              ret i32 %r
            }
            define i32 @other(i32 %x) {
              %f = load ptr, ptr @table, align 8
              %r = call i32 %f(i32 %x)
              ret i32 %r
            }
            """);
        Assert.Equal(["square"], CalledByName(program));
        Assert.Contains(OpCodes.Calli, MethodCode.Of(program, "other"));
        Assert.Equal(10, program.Call<int>("other", 5));
    }

    /// <summary>The pointer is loaded on two ways that lead to the call, or chosen from two variables that hold the same.</summary>
    [Fact]
    public void AChoiceOfTheSame()
    {
        using var program = Build(
            AddressModel.Host, $$"""
            @pointer = global ptr @twice, align 8
            @other = global ptr @twice, align 8
            {{Functions}}
            define i32 @run(i32 %x) {
              %c = icmp sgt i32 %x, 10
              %p = load ptr, ptr @pointer, align 8
              br i1 %c, label %more, label %call
            more:
              %q = load ptr, ptr @other, align 8
              br label %call
            call:
              %f = phi ptr [ %p, %0 ], [ %q, %more ], [ %f, %call ]
              %n = phi i32 [ %x, %0 ], [ %x, %more ], [ %r, %call ]
              %r = call i32 %f(i32 %n)
              %again = icmp slt i32 %r, 100
              br i1 %again, label %call, label %end
            end:
              %d = icmp eq i32 %r, 128
              %g = select i1 %d, ptr %p, ptr @twice
              %s = call i32 %g(i32 %r)
              ret i32 %s
            }
            """);
        Assert.Equal(["twice", "twice"], CalledByName(program));
        Assert.Equal(256, program.Call<int>("run", 1));
    }

    [Fact]
    public void AFunctionOfAsManyArgumentsAsItIsGiven()
    {
        using var program = Build(
            AddressModel.Host, """
            @pointer = global ptr @print, align 8
            define i32 @print(i32 %n, ...) noinline {
              %r = add i32 %n, 100
              ret i32 %r
            }
            define i32 @run(i32 %x) {
              %f = load ptr, ptr @pointer, align 8
              %r = call i32 (i32, ...) %f(i32 %x, i32 100)
              ret i32 %r
            }
            """);
        Assert.Equal(["print"], CalledByName(program));
        Assert.Equal(107, program.Call<int>("run", 7));
    }

    /// <summary>One that is set to a function in C, and then to that of the processor if it can: the call asks which it is.</summary>
    [Theory]
    [InlineData(AddressModel.Host, StateMode.Static)]
    [InlineData(AddressModel.Host, StateMode.Instance)]
    [InlineData(AddressModel.Isolated, StateMode.Static)]
    public void OneThatTwoFunctionsAreStoredTo(AddressModel model, StateMode state)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + $$"""
            @pointer = global ptr null, align 8
            @done = global ptr @nothing, align 8
            @count = global i32 0, align 4
            {{Functions}}
            {{Call}}
            define void @nothing() {
              ret void
            }
            define void @something() {
              store i32 5, ptr @count, align 4
              ret void
            }
            define i32 @call_done() {
              %f = load ptr, ptr @done, align 8
              call void %f()
              %r = load i32, ptr @count, align 4
              ret i32 %r
            }
            define void @start(i32 %has) {
              store ptr @twice, ptr @pointer, align 8
              %c = icmp ne i32 %has, 0
              br i1 %c, label %other, label %end
            other:
              store ptr @square, ptr @pointer, align 8
              store ptr @something, ptr @done, align 8
              ret void
            end:
              ret void
            }
            """), "two.ll")],
            new CompiledProgram.Options { Link = options => options.AddressModel = model, Compile = options => options.StateMode = state });
        Assert.Equal(["square", "twice"], CalledByName(program).Order());
        Assert.DoesNotContain(OpCodes.Calli, MethodCode.Of(program, "call_done"));
        Assert.Empty(MethodCode.ObjectsAtJumps(program));
        program.Call("start", 0);
        Assert.Equal(18, program.Call<int>("run", 9));
        Assert.Equal(0, program.Call<int>("call_done"));
        program.Call("start", 1);
        Assert.Equal(81, program.Call<int>("run", 9));
        Assert.Equal(5, program.Call<int>("call_done"));
    }

    // ---- What is left ----

    [Theory]
    [InlineData("define void @start(i32 %x) {\n  store ptr @square, ptr @pointer, align 8\n  store ptr @negative, ptr @pointer, align 8\n  ret void\n}\ndefine i32 @negative(i32 %x) {\n  %r = sub i32 0, %x\n  ret i32 %r\n}")]
    [InlineData("define void @start(i32 %x, ptr %f) {\n  store ptr %f, ptr @pointer, align 8\n  ret void\n}")]
    [InlineData("define void @start(i32 %x) {\n  store volatile ptr @twice, ptr @pointer, align 8\n  ret void\n}")]
    [InlineData("define void @start(i32 %x) {\n  store i32 %x, ptr getelementptr inbounds (i8, ptr @pointer, i64 4), align 4\n  ret void\n}")]
    [InlineData("define void @start(i32 %x) {\n  store <2 x ptr> zeroinitializer, ptr getelementptr (i8, ptr @pointer, i64 -4), align 4\n  store i64 0, ptr getelementptr (i8, ptr @pointer, i64 -4), align 4\n  ret void\n}")]
    [InlineData("define void @start(i32 %x) {\n  %a = getelementptr i8, ptr @pointer, i32 %x\n  store ptr @twice, ptr %a, align 8\n  ret void\n}")]
    [InlineData("define void @start(i32 %x) {\n  %a = atomicrmw xchg ptr @pointer, ptr @twice seq_cst, align 8\n  ret void\n}")]
    [InlineData("define void @start(i32 %x) {\n  call void @llvm.memset.p0.i64(ptr @pointer, i8 0, i64 8, i1 false)\n  ret void\n}\ndeclare void @llvm.memset.p0.i64(ptr, i8, i64, i1)")]
    [InlineData("define ptr @start(i32 %x) {\n  ret ptr @pointer\n}")]
    [InlineData("define i64 @start(i32 %x) {\n  ret i64 ptrtoint (ptr @pointer to i64)\n}")]
    [InlineData("@where = global ptr @pointer, align 8\ndefine void @start(i32 %x) {\n  ret void\n}")]
    [InlineData("@where = global { i32, [2 x ptr] } { i32 1, [2 x ptr] [ptr null, ptr getelementptr (i8, ptr @pointer, i64 0)] }, align 8\ndefine void @start(i32 %x) {\n  ret void\n}")]
    [InlineData("@name = alias ptr, ptr @pointer\ndefine void @start(i32 %x) {\n  ret void\n}")]
    public void OneThatMayHoldSomethingElse(string other)
    {
        using var program = Build(AddressModel.Host, $"@pointer = global ptr @twice, align 8\n{Functions}\n{Call}\n{other}");
        Assert.Empty(CalledByName(program));
        Assert.Equal(42, program.Call<int>("run", 21));
    }

    /// <summary>A section's variables may be found by its bounds.</summary>
    [Fact]
    public void OneInASectionOfItsOwn()
    {
        using var program = Build(AddressModel.Host, $"@pointer = global ptr @twice, section \"hooks\", align 8\n{Functions}\n{Call}");
        Assert.Empty(CalledByName(program));
        Assert.Equal(42, program.Call<int>("run", 21));
    }

    /// <summary>A variable that nothing is stored to has no function, and one of another type is no function that can be called.</summary>
    [Fact]
    public void WhatCannotBeCalled()
    {
        using var none = Build(AddressModel.Host, $"@pointer = global ptr null, align 8\n{Functions}\n{Call}");
        Assert.Empty(CalledByName(none));
        Assert.Throws<NullReferenceException>(() => none.Call("run", 1));

        using var other = Build(AddressModel.Host, $"@pointer = global ptr @wide, align 8\n{Functions}\n{Call}\ndefine i32 @wide(i64 %x) {{\n  ret i32 1\n}}");
        Assert.Empty(CalledByName(other));
        Assert.Throws<TrapException>(() => other.Call("run", 1));
    }
}
