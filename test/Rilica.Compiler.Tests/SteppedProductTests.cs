using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// What an innermost loop computes as a product of its counter with a constant is stepped by an addition at each turn, with
/// addresses of the host. What a shift or an access does itself stays, and so do products that not every turn computes.
/// </summary>
public class SteppedProductTests
{
    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "steps.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>The products after the first jump back, or in all of the function: what is before the loop is computed once.</summary>
    private static int Products(CompiledProgram program, string function) => MethodCode.Of(program, function).CountOf(OpCodes.Mul);

    /// <summary>A loop of n turns with a counter %i from %start by %by that adds up %v of each turn.</summary>
    private static string Loop(string turn, string start = "0", int by = 1) => $$"""
        define i64 @run(ptr %p, i64 %n, i64 %k) {
        entry:
          br label %loop
        loop:
          %i = phi i64 [ {{start}}, %entry ], [ %j, %loop ]
          %t = phi i64 [ 0, %entry ], [ %u, %loop ]
          %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
          {{turn.ReplaceLineEndings("\n  ")}}
          %more = add i64 %sum, %v
          %j = add i64 %i, {{by}}
          %u = add i64 %t, 1
          %again = icmp ult i64 %u, %n
          br i1 %again, label %loop, label %done
        done:
          ret i64 %more
        }
        """;

    /// <summary>What a turn computes, how many products are left (all of them before the loop), and the value of a turn.</summary>
    public static TheoryData<string, int, Func<long, long, long>> Turns => new()
    {
        // The products of the start are constants, or are not there: the loop starts at 0
        { "%v = mul i64 %i, 3", 0, static (i, _) => i * 3 },
        { "%a = mul i64 %i, 3\n%v = add i64 %a, %k", 0, static (i, k) => (i * 3) + k },
        { "%a = mul i64 %i, 960\n%b = sub i64 %a, %k\n%v = mul i64 %b, 3", 1, static (i, k) => ((i * 960) - k) * 3 },
        { "%a = sub i64 %k, %i\n%v = mul i64 %a, 7", 1, static (i, k) => (k - i) * 7 },
        { "%a = shl i64 %i, 2\n%b = add i64 %a, %i\n%c = mul i64 %b, 100\n%v = add i64 %c, 11", 0, static (i, _) => (i * 500) + 11 },
        { "%a = mul i64 %i, -5\n%v = xor i64 %a, %k", 0, static (i, k) => (i * -5) ^ k },

        // Two with a step each, and one that is used in two ways
        { "%a = mul i64 %i, 3\n%b = mul i64 %i, 11\n%v = xor i64 %a, %b", 0, static (i, _) => (i * 3) ^ (i * 11) },
        { "%a = mul i64 %i, 3\n%b = add i64 %a, 9\n%v = xor i64 %a, %b", 0, static (i, _) => (i * 3) ^ ((i * 3) + 9) },

        // In 32 bits, which go around by themselves
        { "%c = trunc i64 %i to i32\n%a = mul i32 %c, 715827883\n%v = zext i32 %a to i64", 1, static (i, _) => (uint)((int)i * 715827883) },

        // A shift is one, whatever it is written as; a square is not a step; nor are more than a few
        { "%v = mul i64 %i, 8", 1, static (i, _) => i * 8 },
        { "%a = mul i64 %i, %i\n%v = mul i64 %a, 3", 2, static (i, _) => i * i * 3 },
        {
            string.Join('\n', Enumerable.Range(1, 5).Select(static f => $"%a{f} = mul i64 %i, {(2 * f) + 1}\n%b{f} = xor i64 {(f == 1 ? "%k" : $"%b{f - 1}")}, %a{f}")) + "\n%v = add i64 %b5, 0",
            5, static (i, k) => k ^ (i * 3) ^ (i * 5) ^ (i * 7) ^ (i * 9) ^ (i * 11)
        },
    };

    [Theory]
    [MemberData(nameof(Turns))]
    public void AProductOfTheCounterIsSteppedAtEachTurn(string turn, int products, Func<long, long, long> value)
    {
        using var program = Build(Loop(turn));
        Assert.Equal(products, Products(program, "run"));
        foreach (long k in (long[])[0, 5, -1234567890123])
        {
            foreach (int n in (int[])[1, 2, 50])
            {
                Assert.Equal(Enumerable.Range(0, n).Sum(i => value(i, k)), program.Call<long>("run", (nint)0, (long)n, k));
            }
        }
    }

    [Theory]
    [InlineData("0", 1, 0)]
    [InlineData("0", -2, 0)]
    [InlineData("%k", 3, 1)]
    [InlineData("41", 1, 0)]
    public void TheStartIsComputedBeforeTheLoop(string start, int by, int products)
    {
        using var program = Build(Loop("%a = mul i64 %i, 13\n%v = add i64 %a, 1", start, by));
        Assert.Equal(products, Products(program, "run"));
        long first = start == "%k" ? -77 : long.Parse(start);
        Assert.Equal(Enumerable.Range(0, 20).Sum(turn => ((first + (turn * by)) * 13) + 1), program.Call<long>("run", (nint)0, 20L, -77L));
    }

    [Fact]
    public unsafe void ThePlacesOfAnImageThatIsTurnedAreStepped()
    {
        // Three bytes a point: the source goes by 3, and what is written by 3 rows
        const string Turn = """
            define void @turn(ptr %to, ptr %from) {
              br label %row
            row:
              %y = phi i64 [ 0, %0 ], [ %y1, %end ]
              %first = mul i64 %y, 5
              br label %point
            point:
              %x = phi i64 [ 0, %row ], [ %x1, %point ]
              %a = add i64 %x, %first
              %b = mul i64 %a, 3
              %p = getelementptr i8, ptr %from, i64 %b
              %c = mul i64 %x, 4
              %d = sub i64 %c, %y
              %e = mul i64 %d, 3
              %f = getelementptr i8, ptr %to, i64 %e
              %q = getelementptr i8, ptr %f, i64 9
              %v = load i8, ptr %p, align 1
              store i8 %v, ptr %q, align 1
              %p2 = getelementptr i8, ptr %p, i64 2
              %q2 = getelementptr i8, ptr %f, i64 11
              %w = load i8, ptr %p2, align 1
              store i8 %w, ptr %q2, align 1
              %x1 = add i64 %x, 1
              %isEnd = icmp eq i64 %x1, 5
              br i1 %isEnd, label %end, label %point
            end:
              %y1 = add i64 %y, 1
              %isLast = icmp eq i64 %y1, 4
              br i1 %isLast, label %last, label %row
            last:
              ret void
            }
            """;
        byte[] from = [.. Enumerable.Range(1, 60).Select(static i => (byte)(i * 4))], to = new byte[60], expected = new byte[60];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 5; x++)
            {
                foreach (int c in (int[])[0, 2])
                {
                    expected[(((x * 4) + 3 - y) * 3) + c] = from[(((y * 5) + x) * 3) + c];
                }
            }
        }

        using var program = Build(Turn);
        fixed (byte* p = to, q = from)
        {
            program.Call("turn", (nint)p, (nint)q);
        }

        Assert.Equal(expected, to);

        // (y * 5 and its thirds, and y times 3, once for each row)
        Assert.Equal(3, Products(program, "turn"));
    }

    [Fact]
    public unsafe void ElementsOfAnArrayOfStructuresAreStepped()
    {
        using var program = Build("""
            %element = type { i64, i32, i32, i64 }
            define i64 @run(ptr %p, i64 %n, i64 %k) {
            entry:
              %none = icmp eq i64 %n, 0
              br i1 %none, label %done, label %loop
            loop:
              %i = phi i64 [ %n, %entry ], [ %j, %next ]
              %sum = phi i64 [ 0, %entry ], [ %more, %next ]
              %j = add i64 %i, -1
              %at = getelementptr %element, ptr %p, i64 %j, i32 2
              %v = load i32, ptr %at, align 4
              %is = icmp eq i32 %v, 7
              br i1 %is, label %found, label %next
            found:
              %far = getelementptr [24 x i8], ptr %p, i64 %i
              %w = load i64, ptr %far, align 8
              br label %next
            next:
              %add = phi i64 [ 0, %loop ], [ %w, %found ]
              %more = add i64 %sum, %add
              %again = icmp ne i64 %j, 0
              br i1 %again, label %loop, label %done
            done:
              %r = phi i64 [ -1, %entry ], [ %more, %next ]
              ret i64 %r
            }
            """);
        long[] elements = new long[3 * 7];
        for (int i = 0; i < 7; i++)
        {
            elements[3 * i] = 100 + i;
            elements[(3 * i) + 1] = (long)(i % 2 == 0 ? 7 : 8) << 32;
        }

        fixed (long* p = elements)
        {
            Assert.Equal(101 + 103 + 105, program.Call<long>("run", (nint)p, 6L, 0L));
            Assert.Equal(-1, program.Call<long>("run", (nint)p, 0L, 0L));
        }

        // One is computed at the start; the other is for turns that find something, and is computed there
        Assert.Equal(2, Products(program, "run"));
    }

    /// <summary>Not where the loop calls a function, which takes the registers, nor in a memory of the program's own.</summary>
    [Fact]
    public void OtherLoopsKeepTheirProducts()
    {
        const string Called = "\ndefine i64 @other(i64 %x) noinline {\n  %r = xor i64 %x, 5\n  ret i64 %r\n}\n";
        string loop = Loop("%a = mul i64 %i, 3\n%b = call i64 @other(i64 %a)\n%v = add i64 %a, %b");
        long expected = Enumerable.Range(0, 9).Sum(static i => (i * 3L) + ((i * 3L) ^ 5));
        using var program = Build(loop + Called);
        Assert.Equal(1, Products(program, "run"));
        Assert.Equal(expected, program.Call<long>("run", (nint)0, 9L, 0L));

        using var isolated = Build(Loop("%v = mul i64 %i, 3"), AddressModel.Isolated);
        Assert.Equal(1, Products(isolated, "run"));
        Assert.Equal(108, isolated.Call<long>("run", 0L, 9L, 0L));
    }

    /// <summary>What a loop leaves of its counter's product when it ends.</summary>
    [Fact]
    public void AProductIsReadAfterTheLoop()
    {
        using var program = Build("""
            define i64 @run(i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %before = phi i64 [ 5, %entry ], [ %a, %loop ]
              %a = mul i64 %i, 3
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              %high = mul i64 %before, %n
              %r = add i64 %high, %a
              ret i64 %r
            }
            """);
        Assert.Equal(5 * 1, program.Call<long>("run", 1L));
        Assert.Equal((24 * 10) + 27, program.Call<long>("run", 10L));
    }

    /// <summary>What several parts of a value take is computed before the loop once, and not again for each of them, which doubles at every step.</summary>
    [Theory]
    [InlineData(7, 0)]
    [InlineData(60, 1)]
    public void WhatPartsShareIsComputedOnce(int steps, int products)
    {
        string turn = "%a0 = mul i64 %i, 3\n" + string.Join('\n', Enumerable.Range(0, steps).Select(static n => $"%b{n} = add i64 %a{n}, %k\n%a{n + 1} = add i64 %b{n}, %a{n}"));
        using var program = Build(Loop($"{turn}\n%v = add i64 %a{steps}, 1"));
        long expected = 0;
        for (long i = 0; i < 5; i++)
        {
            long value = i * 3;
            for (int n = 0; n < steps; n++)
            {
                value = unchecked(value + 7 + value);
            }

            expected = unchecked(expected + value + 1);
        }

        Assert.Equal(expected, program.Call<long>("run", (nint)0, 5L, 7L));

        // (the product of each turn stays where there would be too much before the loop)
        Assert.Equal(products, Products(program, "run"));
        Assert.InRange(MethodCode.Of(program, "run").CountOf(OpCodes.Add), 2 * steps, (2 * steps) + 8);
    }

    [Fact]
    public void AProductThatIsOnlyCalledIsAUse()
    {
        // (the last turn is the one that has the function's own address)
        using var program = Build("""
            define i32 @seven() {
              ret i32 7
            }
            define i32 @run(i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ %n, %entry ], [ %j, %loop ]
              %a = mul i64 %i, 3
              %f = getelementptr i8, ptr @seven, i64 %a
              %j = add i64 %i, -1
              %again = icmp ne i64 %i, 0
              br i1 %again, label %loop, label %done
            done:
              %r = call i32 %f()
              ret i32 %r
            }
            """);
        Assert.Equal((7, 7), (program.Call<int>("run", 0L), program.Call<int>("run", 9L)));
    }

    [Theory]
    [InlineData(0x7FFF_FFFE, 1)]
    [InlineData(-3, 1)]
    [InlineData(unchecked((int)0x8000_0002), -1)]
    [InlineData(5, 0x4000_0001)]
    public void ACounterOf32BitsGoesAroundWithItsProduct(int first, int by)
    {
        using var program = Build($$"""
            define i64 @run(i32 %n, i32 %first) {
            entry:
              br label %loop
            loop:
              %i = phi i32 [ %first, %entry ], [ %j, %loop ]
              %t = phi i32 [ 0, %entry ], [ %u, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
              %a = mul i32 %i, 24
              %b = add i32 %a, %n
              %v = zext i32 %b to i64
              %w = sext i32 %a to i64
              %x = sub i64 %v, %w
              %more = add i64 %sum, %x
              %j = add i32 %i, {{by}}
              %u = add i32 %t, 1
              %again = icmp ult i32 %u, %n
              br i1 %again, label %loop, label %done
            done:
              ret i64 %more
            }
            """);
        Assert.InRange(Products(program, "run"), 1, 2);
        long expected = 0;
        for (int t = 0, i = first; t < 9; t++, i = unchecked(i + by))
        {
            expected += unchecked((uint)((i * 24) + 9)) - (long)unchecked(i * 24);
        }

        Assert.Equal(expected, program.Call<long>("run", 9, first));
    }
}
