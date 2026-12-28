using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A value that several ways choose before a loop has a local that is written at one place (<see cref="ValuesWrittenOnce"/>), where the
/// loop uses it: the code computes what it did before, and all that comes after the phi uses its copy.
/// </summary>
public class ValuesWrittenOnceTests
{
    private const string Target = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    // %a is used in the loop, %b behind it alone, and both by a phi of it
    private const string TwoLoops = """
        define i64 @run(ptr %p, i64 %n, i1 %c) {
        entry:
          br i1 %c, label %one, label %two
        one:
          %x = load i64, ptr %p
          br label %start
        two:
          %y = mul i64 %n, 3
          br label %start
        start:
          %a = phi i64 [ %x, %one ], [ %y, %two ]
          %b = phi i64 [ 1, %one ], [ %n, %two ]
          br label %loop
        loop:
          %i = phi i64 [ 0, %start ], [ %j, %loop ]
          %s = phi i64 [ %a, %start ], [ %t, %loop ]
          %place = getelementptr i64, ptr %p, i64 %i
          %v = load i64, ptr %place
          %w = xor i64 %v, %a
          %t = add i64 %s, %w
          %j = add i64 %i, 1
          %again = icmp ult i64 %j, %n
          br i1 %again, label %loop, label %between
        between:
          %m = phi i64 [ %t, %loop ]
          br label %second
        second:
          %k = phi i64 [ 0, %between ], [ %l, %second ]
          %q = phi i64 [ %a, %between ], [ %r, %second ]
          %r = mul i64 %q, %m
          %l = add i64 %k, 1
          %more = icmp ult i64 %l, 3
          br i1 %more, label %second, label %done
        done:
          %e = add i64 %r, %b
          %f = sub i64 %e, %a
          ret i64 %f
        }
        """;

    private static Function Load(string text) =>
        ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + text), "loop.ll").Functions.Single(static function => function.Blocks.Count > 0);

    private static string[] Operands(Function function) =>
        [.. function.Blocks.SelectMany(static block => block.Instructions).Select(static instruction => instruction.Op + " " + string.Join(' ', instruction.Operands.Select(static operand => operand is Instruction { Op: var op, Parent.Index: var block } ? $"{op}@{block}" : operand.ToString())))];

    [Fact]
    public void EverythingUsesTheCopyOfWhatALoopUses()
    {
        var function = Load(TwoLoops);
        Assert.NotNull(ValuesWrittenOnce.Run(function));

        // Behind the phis of its block, for %a and for %m, that the second loop uses
        var copies = function.Blocks.SelectMany(static block => block.Instructions).Where(static instruction => instruction.Op == Opcode.Freeze).ToList();
        Assert.Equal([(3, 2), (5, 1)], copies.Select(static copy => (copy.Parent.Index, copy.Parent.Instructions.IndexOf(copy))));
        foreach (var copy in copies)
        {
            Assert.Equal([copy], function.Blocks.SelectMany(static block => block.Instructions).Where(instruction => Array.IndexOf(instruction.Operands, copy.Operands[0]) >= 0));
        }
    }

    [Fact]
    public void TheCopiesCanBeTakenBack()
    {
        var function = Load(TwoLoops);
        string[] before = Operands(function);
        var copies = ValuesWrittenOnce.Run(function);
        Assert.NotEqual(before, Operands(function));
        copies!.TakeBack();
        Assert.Equal(before, Operands(function));
    }

    [Theory]
    // Only phis of a loop, one within another among them
    [InlineData("""
        define i64 @run(ptr %p, i64 %n) {
        entry:
          br label %outer
        outer:
          %a = phi i64 [ 0, %entry ], [ %s, %next ]
          br label %loop
        loop:
          %i = phi i64 [ 0, %outer ], [ %j, %loop ]
          %s = xor i64 %a, %i
          %j = add i64 %i, 1
          %again = icmp ult i64 %j, %n
          br i1 %again, label %loop, label %next
        next:
          %most = icmp ult i64 %s, %n
          br i1 %most, label %outer, label %done
        done:
          ret i64 %s
        }
        """)]
    // One that no loop uses but as what it begins with, and a byte
    [InlineData("""
        define i64 @run(ptr %p, i64 %n, i1 %c) {
        entry:
          br i1 %c, label %one, label %start
        one:
          br label %start
        start:
          %a = phi i64 [ 1, %one ], [ %n, %entry ]
          %b = phi i8 [ 1, %one ], [ 2, %entry ]
          br label %loop
        loop:
          %i = phi i64 [ 0, %start ], [ %j, %loop ]
          %s = phi i64 [ %a, %start ], [ %t, %loop ]
          %place = getelementptr i8, ptr %p, i64 %i
          store i8 %b, ptr %place
          %t = mul i64 %s, 3
          %j = add i64 %i, 1
          %again = icmp ult i64 %j, %n
          br i1 %again, label %loop, label %done
        done:
          ret i64 %t
        }
        """)]
    // No loop
    [InlineData("""
        define i64 @run(i64 %n, i1 %c) {
        entry:
          br i1 %c, label %one, label %start
        one:
          br label %start
        start:
          %a = phi i64 [ 1, %one ], [ %n, %entry ]
          ret i64 %a
        }
        """)]
    public void OthersStay(string text)
    {
        var function = Load(text);
        string[] before = Operands(function);
        Assert.Null(ValuesWrittenOnce.Run(function));
        Assert.Equal(before, Operands(function));
    }

    [Fact]
    public unsafe void TheCodeComputesTheSame()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + TwoLoops), "loop.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        long[] numbers = [5, -7, 11, 13, 17];
        fixed (long* p = numbers)
        {
            foreach (bool c in (bool[])[false, true])
            {
                long a = c ? p[0] : numbers.Length * 3, sum = a, product = a;
                foreach (long number in numbers)
                {
                    sum += number ^ a;
                }

                for (int i = 0; i < 3; i++)
                {
                    product *= sum;
                }

                Assert.Equal(product + (c ? 1 : numbers.Length) - a, program.Call<long>("run", (nint)p, (long)numbers.Length, c ? 1 : 0));
            }
        }
    }
}
