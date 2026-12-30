using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Sums and other operations of many numbers whose order does not matter (<c>LateNumbersLast</c>): what waits for the loop's own value comes last, and
/// the result stays what it is.
/// </summary>
public unsafe class LateNumbersLastTests
{
    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                    target triple = "aarch64-unknown-linux-musl"

                    {functions}
                    """),
                "late.ll"),
        ],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>A loop that makes <c>%now</c> of <c>%last</c>, which it was in the round before, and of the numbers <c>%a</c> to <c>%d</c> that it loads.</summary>
    private static string Loop(string code) => $$"""
        define i64 @run(ptr %p, i64 %n, i64 %x) {
        entry:
          br label %loop
        loop:
          %last = phi i64 [ %x, %entry ], [ %now, %loop ]
          %i = phi i64 [ 0, %entry ], [ %j, %loop ]
          %pa = getelementptr [4 x i64], ptr %p, i64 %i
          %pb = getelementptr i8, ptr %pa, i64 8
          %pc = getelementptr i8, ptr %pa, i64 16
          %pd = getelementptr i8, ptr %pa, i64 24
          %a = load i64, ptr %pa, align 8
          %b = load i64, ptr %pb, align 8
          %c = load i64, ptr %pc, align 8
          %d = load i64, ptr %pd, align 8
          %product = mul i64 %last, 7046029254386353131
        {{code}}
          %j = add i64 %i, 1
          %again = icmp ult i64 %j, %n
          br i1 %again, label %loop, label %done
        done:
          ret i64 %now
        }
        """;

    private static ulong Run(string code, Func<ulong, ulong[], ulong> expected, out OpCode[] compiled)
    {
        using var program = Build(Loop(code));
        ulong* numbers = stackalloc ulong[4 * 16];
        var random = new Random(1);
        for (int i = 0; i < 4 * 16; i++)
        {
            numbers[i] = (ulong)random.NextInt64(long.MinValue, long.MaxValue);
        }

        ulong last = 12345;
        for (int n = 1; n <= 16; n++)
        {
            last = expected(last, [.. new ReadOnlySpan<ulong>(numbers + (4 * (n - 1)), 4)]);
            Assert.Equal(last, (ulong)(long)program.Call("run", (nint)numbers, (long)n, 12345L)!);
        }

        compiled = [.. MethodCode.Of(program, "run")];
        return last;
    }

    [Theory]
    [InlineData("add")]
    [InlineData("xor")]
    [InlineData("or")]
    [InlineData("and")]
    public void WhatWaitsForTheLastRoundComesLast(string operation)
    {
        Func<ulong, ulong, ulong> compute = operation switch
        {
            "add" => static (a, b) => a + b,
            "xor" => static (a, b) => a ^ b,
            "or" => static (a, b) => a | b,
            _ => static (a, b) => a & b,
        };
        Run(
            $"""
              %s1 = {operation} i64 %product, %a
              %s2 = {operation} i64 %s1, %b
              %s3 = {operation} i64 %s2, %c
              %now = {operation} i64 %d, %s3
            """,
            (last, numbers) => numbers.Aggregate(last * 7046029254386353131, compute),
            out var code);
        var op = operation switch { "add" => OpCodes.Add, "xor" => OpCodes.Xor, "or" => OpCodes.Or, _ => OpCodes.And };
        int loads = Array.LastIndexOf(code, OpCodes.Ldind_I8), product = Array.IndexOf(code, OpCodes.Mul, loads);
        Assert.True(loads < product, "the product is computed after the last load");
        Assert.Equal(op, code[(product + 1)..].First(static next => next == OpCodes.Add || next == OpCodes.Xor || next == OpCodes.Or || next == OpCodes.And));
    }

    [Fact]
    public void AnExpensiveValueFromOutsideTheLoopIsReadyAtTheStart()
    {
        var function = ModuleLoader.Load("""
            define i32 @f(ptr %p, i32 %x, i32 %y) {
            entry:
              %quotient = udiv i32 %x, %y
              br label %loop
            loop:
              %value = load volatile i32, ptr %p
              %first = xor i32 %value, %quotient
              %result = xor i32 %first, %y
              %again = icmp eq i32 %result, 0
              br i1 %again, label %loop, label %done
            done:
              ret i32 %result
            }
            """u8, "regions.ll").Functions.Single();
        var loop = function.Blocks[1].Instructions;
        var load = loop[0];
        var result = loop[2];

        LateNumbersLast.Run(new FunctionControlFlow(function));

        // Only the load is on the loop's critical path. Combine the other two operands first.
        Assert.Same(load, result.Operands[1]);
    }

    [Fact]
    public void AConstantStaysLastAndWhatOthersTakeStaysWhole()
    {
        // (%s2 has two uses: what comes before it is one chain, what comes after it another)
        Run(
            """
              %s1 = add i64 %product, %a
              %s2 = add i64 %s1, %b
              %s3 = add i64 %s2, 77
              %s4 = add i64 %s3, %c
              %s5 = add i64 %s4, %a
              %s6 = add i64 %s5, 5
              %t = xor i64 %s2, %d
              %t1 = xor i64 %t, %s6
              %t2 = xor i64 %t1, %last
              %now = xor i64 %t2, %a
            """,
            static (last, n) =>
            {
                ulong s2 = (last * 7046029254386353131) + n[0] + n[1];
                return s2 ^ n[3] ^ (s2 + 77 + n[2] + n[0] + 5) ^ last ^ n[0];
            },
            out _);
    }

    [Fact]
    public void ANumberTakenTwiceIsTakenTwice()
    {
        Run(
            """
              %s1 = add i64 %last, %a
              %s2 = add i64 %s1, %a
              %s0 = add i64 %b, %b
              %s3 = add i64 %s2, %s0
              %now = add i64 %s3, %c
            """,
            static (last, n) => last + (2 * n[0]) + (2 * n[1]) + n[2],
            out _);
    }

    /// <summary>What comes of phis alone is computed after all of them, and a number of a later place not before it is there.</summary>
    [Fact]
    public void NothingIsComputedBeforeWhatItTakes()
    {
        using var program = Build(
            """
            define i32 @run(ptr %p, i32 %n, i32 %x) {
            entry:
              %o1 = mul i32 %x, 3
              %o2 = mul i32 %x, 5
              br label %loop
            loop:
              %u = phi i32 [ %x, %entry ], [ %w, %loop ]
              %v = phi i32 [ 1, %entry ], [ %u, %loop ]
              %i = phi i32 [ 0, %entry ], [ %j, %loop ]
              %j = add i32 %i, 1
              %m = mul i32 %u, %v
              %s1 = add i32 %m, %o1
              %s2 = add i32 %s1, %o2
              %s3 = add i32 %s2, %v
              %q = getelementptr i32, ptr %p, i32 %i
              store i32 %s3, ptr %q, align 4
              %l = load i32, ptr %q, align 4
              %s4 = add i32 %m, %o1
              %s5 = add i32 %s4, %l
              %s6 = add i32 %s5, %j
              %w = add i32 %s6, %o2
              %again = icmp ult i32 %j, %n
              br i1 %again, label %loop, label %done
            done:
              ret i32 %w
            }
            """);
        int* at = stackalloc int[20];
        (int u, int v) = (9, 1);
        for (int i = 0; i < 20; i++)
        {
            int m = u * v, stored = m + 27 + 45 + v;
            (u, v) = (m + 27 + stored + i + 1 + 45, u);
            Assert.Equal(u, program.Call("run", (nint)at, i + 1, 9));
            Assert.Equal(stored, at[i]);
        }
    }

    /// <summary>
    /// A product that is added is one instruction of Arm64 with the sum: so where all others are products, the number that is none stays first,
    /// though it is the last to be there.
    /// </summary>
    [Fact]
    public void ProductsStayWithTheSumThatTakesThem()
    {
        Run(
            """
              %p1 = mul i64 %a, %b
              %p2 = mul i64 %c, %d
              %s1 = add i64 %last, %p1
              %now = add i64 %s1, %p2
            """,
            static (last, n) => last + (n[0] * n[1]) + (n[2] * n[3]),
            out var code);
        int first = Array.IndexOf(code, OpCodes.Mul), second = Array.IndexOf(code, OpCodes.Mul, first + 1);
        Assert.Contains(OpCodes.Add, code[first..second]);
    }
}
