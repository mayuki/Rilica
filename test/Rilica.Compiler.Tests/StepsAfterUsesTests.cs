using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The next value of a counter is computed behind the last use of the present one (<c>StepsAfterUses</c>), so that both have one local, whichever order the IR has.
/// </summary>
public unsafe class StepsAfterUsesTests
{
    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{functions}}
            """), "steps.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>How many locals a function has, and its instructions in no order.</summary>
    private static (int Locals, string Instructions) CodeOf(CompiledProgram program, string function) =>
        (program.Type("F0").GetMethod(function)!.GetMethodBody()!.LocalVariables.Count, string.Join(' ', MethodCode.Of(program, function).Select(static op => op.Name).Order()));

    /// <summary>The places of the numbers that are less than another, one after the other: <c>if (from[i] &lt; limit) to[n++] = i;</c></summary>
    private static string Places(string name, bool isStepFirst)
    {
        const string step = "%more = add i64 %n, 1", pointerStep = "%further = getelementptr i8, ptr %q, i64 8";
        return $$"""
            define i64 @{{name}}(ptr %from, i64 %count, i32 %limit, ptr %to) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %end ]
              %n = phi i64 [ 0, %entry ], [ %now, %end ]
              %q = phi ptr [ %to, %entry ], [ %next, %end ]
              %p = getelementptr i32, ptr %from, i64 %i
              %number = load i32, ptr %p, align 4
              %less = icmp slt i32 %number, %limit
              br i1 %less, label %put, label %end
            put:
              {{(isStepFirst ? step : "")}}
              {{(isStepFirst ? pointerStep : "")}}
              %sum = add i64 %i, %n
              store i64 %sum, ptr %q, align 8
              {{(isStepFirst ? "" : step)}}
              {{(isStepFirst ? "" : pointerStep)}}
              br label %end
            end:
              %now = phi i64 [ %n, %loop ], [ %more, %put ]
              %next = phi ptr [ %q, %loop ], [ %further, %put ]
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %count
              br i1 %again, label %loop, label %done
            done:
              ret i64 %now
            }
            """;
    }

    [Fact]
    public void AStepInFrontOfAUseIsAsOneBehindIt()
    {
        using var program = Build(Places("first", true) + "\n" + Places("last", false));
        Assert.Equal(CodeOf(program, "last"), CodeOf(program, "first"));

        int[] numbers = [5, 1, 7, 2, 2, 9, 0];
        long* places = stackalloc long[7];
        fixed (int* from = numbers)
        {
            foreach (string function in (string[])["first", "last"])
            {
                Assert.Equal(4, program.Call<long>(function, (nint)from, 7L, 3, (nint)places));
                Assert.Equal([1, 4, 6, 9], new ReadOnlySpan<long>(places, 4).ToArray());
            }
        }
    }

    /// <summary>What is used in the block itself stays in front of that, and so does what the block's jump needs the former value behind.</summary>
    [Fact]
    public void AStepThatIsUsedStays()
    {
        using var program = Build(
            """
            define i64 @run(i64 %count, ptr %to) {
            entry:
              br label %loop
            loop:
              %n = phi i64 [ 0, %entry ], [ %more, %loop ]
              %other = phi i64 [ 10, %entry ], [ %before, %loop ]
              %before = add i64 %other, -1
              %more = add i64 %n, 1
              store i64 %more, ptr %to, align 8
              %sum = add i64 %n, %other
              %p = getelementptr i64, ptr %to, i64 1
              store i64 %sum, ptr %p, align 8
              switch i64 %other, label %loop [
                i64 7, label %done
                i64 2, label %done
              ]
            done:
              %r = phi i64 [ %before, %loop ], [ %before, %loop ]
              ret i64 %r
            }
            """);
        long* to = stackalloc long[2];
        Assert.Equal(6, program.Call<long>("run", 5L, (nint)to));
        Assert.Equal((4, 10), (to[0], to[1]));
    }

    /// <summary>Nothing is won where the present value is needed up to the block's jump, or behind it: both have a local then.</summary>
    [Theory]
    [InlineData("%after", "%other", true)]
    [InlineData("%n", "%other", false)]
    [InlineData("%after", "%n", false)]
    public void AStepIsLeftWhereThePresentValueIsNeededUpToTheEnd(string compared, string returned, bool isMoved)
    {
        using var program = Build(
            $$"""
            define i64 @run(i64 %count, ptr %to) {
            entry:
              br label %loop
            loop:
              %n = phi i64 [ 0, %entry ], [ %more, %loop ]
              %other = phi i64 [ 1, %entry ], [ %after, %loop ]
              %more = add i64 %n, 1
              store i64 %n, ptr %to, align 8
              %after = mul i64 %other, 3
              %again = icmp ult i64 {{compared}}, %count
              br i1 %again, label %loop, label %done
            done:
              ret i64 {{returned}}
            }
            """);
        var code = MethodCode.Of(program, "run").ToList();
        Assert.Equal(isMoved, code.IndexOf(OpCodes.Add) > code.IndexOf(OpCodes.Stind_I8));
        long to;
        program.Call<long>("run", 9L, (nint)(&to));
        Assert.Equal(compared == "%n" ? 9 : 1, to);
    }
}
