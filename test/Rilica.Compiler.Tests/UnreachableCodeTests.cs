using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Native AOT's compiler writes a method's code anew where nothing leads to a part of it (<c>SubstitutedILProvider</c>), and what a profile counted
/// at the old places is lost for the whole method. So the code has no such part, and none that is one only for the processor that is compiled for.
/// </summary>
public class UnreachableCodeTests
{
    private static CompiledProgram Build(string functions) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes($"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {functions}
            """), "unreachable.ll")], new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host });

    private static void CheckAllIsReached(CompiledProgram program)
    {
        foreach (var method in program.Type("F0").GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
        {
            Assert.True(MethodCode.LedToByNothing(method) is [], $"{method.Name} has code that nothing leads to: {string.Join("; ", MethodCode.InstructionsOf(method).Select(static i => i.Op))}");
        }
    }

    /// <summary>
    /// A switch whose value is always one of its cases: none of its comparisons leads to the place for other values. The cases are found by halves, and
    /// behind the jumps of the one half is that around the other.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(40)]
    public void ASwitchThatHasNoOtherValue(int cases)
    {
        int[] numbers = [.. Enumerable.Range(0, cases).Select(static i => i * i * 7)];
        using var program = Build($$"""
            define i32 @run(i32 %x) {
              switch i32 %x, label %other [
                {{string.Join("\n    ", numbers.Select(static (number, i) => $"i32 {number}, label %case{i}"))}}
              ]
            {{string.Concat(numbers.Select(static (_, i) => $"case{i}:\n  ret i32 {(i * 31) + 5}\n"))}}other:
              unreachable
            }
            """);
        CheckAllIsReached(program);
        Assert.All(numbers.Index(), number => Assert.Equal((number.Index * 31) + 5, program.Call<int>("run", number.Item)));
    }

    /// <summary>A switch of a number of two bits with all its four cases.</summary>
    [Fact]
    public void ASwitchThatHasEveryValue()
    {
        using var program = Build("""
            define i32 @run(i32 %x) {
              %two = trunc i32 %x to i2
              switch i2 %two, label %other [ i2 0, label %a  i2 1, label %b  i2 2, label %c  i2 3, label %a ]
            a:
              ret i32 10
            b:
              ret i32 20
            c:
              ret i32 30
            other:
              ret i32 40
            }
            """);
        CheckAllIsReached(program);
        Assert.Equal([10, 20, 30, 10, 10], Enumerable.Range(4, 5).Select(x => program.Call<int>("run", x)));
    }

    /// <summary>Blocks of the program that nothing leads to, which LLVM leaves where it does not optimize.</summary>
    [Fact]
    public void BlocksThatNothingLeadsTo()
    {
        using var program = Build("""
            define i32 @run(i32 %x) {
              br label %goes
            never:
              %n = phi i32 [ 1, %never ], [ 2, %nor ]
              %is = icmp sgt i32 %x, %n
              br i1 %is, label %never, label %nor
            nor:
              %other = icmp slt i32 %x, 5
              br i1 %other, label %never, label %goes
            goes:
              %r = phi i32 [ 7, %0 ], [ 9, %nor ]
              ret i32 %r
            }
            """);
        CheckAllIsReached(program);
        Assert.Equal(7, program.Call<int>("run", 3));
    }

    /// <summary>A loop without an end has no return behind it.</summary>
    [Fact]
    public void ALoopThatIsNotLeft()
    {
        using var program = Build("""
            define i32 @run(i32 %x, ptr %p) {
              br label %loop
            loop:
              %n = phi i32 [ %x, %0 ], [ %next, %loop ]
              %next = add i32 %n, 1
              store volatile i32 %next, ptr %p, align 4
              br label %loop
            }
            """);
        CheckAllIsReached(program);
    }

    /// <summary>
    /// That compiler knows the value of <c>AdvSimd.IsSupported</c>, and that of a comparison for equality, but takes both ways of a jump for an order as
    /// possible. The JIT knows that one too.
    /// </summary>
    [Fact]
    public void AQuestionForTheProcessorHasTwoAnswers()
    {
        using var program = Build("""
            define <4 x i32> @run(<4 x i32> %a, <4 x i32> %b, <4 x i32> %c) {
              %s = shufflevector <4 x i32> %b, <4 x i32> poison, <4 x i32> <i32 1, i32 1, i32 1, i32 1>
              %p = mul <4 x i32> %a, %s
              %r = add <4 x i32> %p, %c
              ret <4 x i32> %r
            }
            """);
        var run = program.Type("F0").GetMethod("run")!;
        Assert.Contains("get_IsSupported", MethodCode.CallsOf(program, "run"));
        var jumps = MethodCode.Of(run).Where(static op => op.FlowControl == FlowControl.Cond_Branch).ToArray();
        Assert.NotEmpty(jumps);
        Assert.All(jumps, static op => Assert.DoesNotMatch("^(brtrue|brfalse|beq|bne)", op.Name));
    }
}
