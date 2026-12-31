using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A number of 8 or 16 bits that a loop hands on, and that is widened with its sign each time it is used, is held with 64 bits: a load widens it.
/// </summary>
public class NumbersHeldWideTests
{
    // The way through a list of indices, some of which are negative. From each the way goes to the entry of its lower bits
    private static readonly short[] s_next = [5, -9, 0, -3, 12, -5, 1, 100, -128, -14, 3, 127, -1, 8, -8, 6];

    private static CompiledProgram Build(string body, int bits = 16) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            @next = internal constant [16 x iN] [{{string.Join(", ", s_next.Select(static next => $"iN {next}"))}}]
            @kept = internal global [16 x iN] zeroinitializer

            declare i32 @__gxx_personality_v0(...)

            define iN @given(iN %x) noinline {
              %r = xor iN %x, 1
              ret iN %r
            }

            {{body}}
            """.Replace("iN", $"i{bits}")), "wide.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>A loop that goes from number to number, with something done with each. <c>%i</c> is the number with 64 bits.</summary>
    private static string Loop(string each, string start = "%first", string before = "") => $$"""
        define i64 @run(iN signext %first, iN signext %limit, i64 %steps) {
        entry:
          {{before}}
          br label %loop
        loop:
          %x = phi iN [ {{start}}, %entry ], [ %n, %loop ]
          %sum = phi i64 [ 0, %entry ], [ %added, %loop ]
          %step = phi i64 [ 0, %entry ], [ %counted, %loop ]
          %i = sext iN %x to i64
          %lower = and i64 %i, 15
          %place = getelementptr inbounds iN, ptr @next, i64 %lower
          %n = load iN, ptr %place
          %shifted = mul i64 %sum, 3
          {{each}}
          %added = add i64 %shifted, %more
          %counted = add i64 %step, 1
          %ends = icmp eq i64 %counted, %steps
          br i1 %ends, label %done, label %loop
        done:
          ret i64 %added
        }
        """;

    /// <summary>What such a loop gives.</summary>
    private static long Sum(int first, int steps, Func<int, int, long> each)
    {
        long sum = 0;
        for (int x = first; steps > 0; steps--)
        {
            int next = s_next[x & 15];
            sum = (sum * 3) + each(x, next);
            x = next;
        }

        return sum;
    }

    /// <summary>How many times a number is widened with its sign that has not just been loaded.</summary>
    private static int WidenedAfterwards(CompiledProgram program)
    {
        var code = MethodCode.Of(program, "run");
        return code.Index().Count(at => (at.Item == OpCodes.Conv_I1 || at.Item == OpCodes.Conv_I2) &&
            code[at.Index - 1] != OpCodes.Ldind_U1 && code[at.Index - 1] != OpCodes.Ldind_U2);
    }

    private static void Check(CompiledProgram program, Func<int, int, int, long> each, int? start = null)
    {
        foreach (int first in (int[])[0, 1, -1, 7, -128, 127])
        {
            foreach (int limit in (int[])[0, -4, 100, -128])
            {
                foreach (long steps in (long[])[1, 2, 40])
                {
                    long expected = Sum(start ?? first, (int)steps, (x, next) => each(x, next, limit));
                    Assert.Equal(expected, program.Call<long>("run", first, limit, steps));
                }
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void ALoadWidensWhatTheLoopHandsOn(int bits)
    {
        using var program = Build(Loop("%more = add i64 %i, 5"), bits);
        Check(program, static (x, _, _) => x + 5);

        Assert.Equal(0, WidenedAfterwards(program));
    }

    [Theory]
    [InlineData("slt")]
    [InlineData("sge")]
    [InlineData("eq")]
    [InlineData("ne")]
    [InlineData("ult")]
    [InlineData("ugt")]
    public void ComparisonsTakeTheWideNumbersIfTheyCan(string predicate)
    {
        foreach (int bits in (int[])[8, 16])
        {
            using var program = Build(Loop($"%c = icmp {predicate} iN %n, %limit\n%one = zext i1 %c to i64\n%more = add i64 %i, %one"), bits);
            uint mask = (1u << bits) - 1;
            Check(program, (x, next, limit) => x + (predicate switch
            {
                "slt" => next < limit,
                "sge" => next >= limit,
                "eq" => next == limit,
                "ne" => next != limit,
                "ult" => ((uint)next & mask) < ((uint)limit & mask),
                _ => ((uint)next & mask) > ((uint)limit & mask),
            } ? 1 : 0));

            Assert.Equal(0, WidenedAfterwards(program));
        }
    }

    [Theory]
    [InlineData("%u = zext iN %x to i64\n%more = add i64 %i, %u")]
    [InlineData("%u = zext iN %n to i64\n%more = add i64 %i, %u")]
    [InlineData("%to = getelementptr inbounds iN, ptr @kept, i64 %lower\nstore iN %x, ptr %to\n%back = load volatile iN, ptr %to\n%u = zext iN %back to i64\n%more = add i64 %i, %u")]
    [InlineData("%v = call iN @given(iN %x)\n%w = xor iN %v, 1\n%u = zext iN %w to i64\n%more = add i64 %i, %u")]
    public void WhatElseTakesTheNumberHasItsLowerBits(string each)
    {
        foreach (int bits in (int[])[8, 16])
        {
            using var program = Build(Loop(each), bits);
            uint mask = (1u << bits) - 1;
            Check(program, (x, next, _) => x + ((uint)(each.StartsWith("%u = zext iN %n", StringComparison.Ordinal) ? next : x) & mask));
        }
    }

    [Theory]
    [InlineData("-3", -3)]
    [InlineData("undef", 0)]
    [InlineData("%loaded", 12)]
    public void AConstantIsWidenedToo(string start, int number)
    {
        using var program = Build(Loop("%more = add i64 %i, 5", start, "%from = getelementptr inbounds iN, ptr @next, i64 4\n%loaded = load iN, ptr %from"));
        Check(program, static (x, _, _) => x + 5, number);
        Assert.Equal(0, WidenedAfterwards(program));
    }

    /// <summary>A sum would have to be widened each time that it is computed, for what seldom takes it wide.</summary>
    [Fact]
    public void WhatWouldBeWidenedMoreOftenStaysAsItIs()
    {
        using var program = Build("""
            define i64 @run(i16 %first, i64 %steps) {
            entry:
              br label %loop
            loop:
              %x = phi i16 [ %first, %entry ], [ %n, %loop ]
              %step = phi i64 [ 0, %entry ], [ %counted, %loop ]
              %n = mul i16 %x, 77
              %counted = add i64 %step, 1
              %ends = icmp eq i64 %counted, %steps
              br i1 %ends, label %done, label %loop
            done:
              %last = sext i16 %x to i64
              ret i64 %last
            }
            """);
        Assert.Equal(1, MethodCode.Of(program, "run").CountOf(OpCodes.Conv_I2));
        short number = -5;
        for (int steps = 1; steps < 20; steps++)
        {
            Assert.Equal(number, program.Call<long>("run", (int)unchecked((ushort)-5), (long)steps));
            number *= 77;
        }
    }

    /// <summary>Two loops in each other, whose phis take each other's numbers, and a way on which the number stays.</summary>
    [Fact]
    public void AllPhisThatHandANumberOnHoldItWide()
    {
        using var program = Build("""
            define i64 @run(i16 signext %first, i64 %steps) {
            entry:
              br label %outer
            outer:
              %a = phi i16 [ %first, %entry ], [ %c, %ending ]
              %sum = phi i64 [ 0, %entry ], [ %added, %ending ]
              %round = phi i64 [ 0, %entry ], [ %rounds, %ending ]
              br label %inner
            inner:
              %b = phi i16 [ %a, %outer ], [ %c, %joined ]
              %s = phi i64 [ %sum, %outer ], [ %added, %joined ]
              %step = phi i64 [ 0, %outer ], [ %counted, %joined ]
              %i = sext i16 %b to i64
              %odd = and i64 %i, 1
              %is = icmp eq i64 %odd, 0
              br i1 %is, label %take, label %joined
            take:
              %lower = and i64 %i, 15
              %place = getelementptr inbounds i16, ptr @next, i64 %lower
              %n = load i16, ptr %place
              br label %joined
            joined:
              %c = phi i16 [ %n, %take ], [ -8, %inner ]
              %three = mul i64 %s, 3
              %added = add i64 %three, %i
              %counted = add i64 %step, 1
              %ends = icmp eq i64 %counted, 5
              br i1 %ends, label %ending, label %inner
            ending:
              %rounds = add i64 %round, 1
              %all = icmp eq i64 %rounds, %steps
              br i1 %all, label %done, label %outer
            done:
              ret i64 %added
            }
            """);
        Assert.Equal(0, WidenedAfterwards(program));
        for (int first = -20; first < 20; first++)
        {
            long sum = 0, x = first;
            for (int step = 0; step < 15; step++)
            {
                sum = (sum * 3) + x;
                x = (x & 1) == 0 ? s_next[x & 15] : -8;
            }

            Assert.Equal(sum, program.Call<long>("run", first, 3L));
        }
    }

    /// <summary>Without LLVM's optimizer there are phis that nothing takes, and phis that only take each other's numbers.</summary>
    [Fact]
    public void PhisThatNothingTakesDoNoHarm()
    {
        using var program = Build("""
            define i64 @run(i16 signext %first, i64 %steps) {
            entry:
              br label %loop
            loop:
              %x = phi i16 [ %first, %entry ], [ %n, %loop ]
              %unused = phi i16 [ 3, %entry ], [ %x, %loop ]
              %step = phi i64 [ 0, %entry ], [ %counted, %loop ]
              %i = sext i16 %x to i64
              %lower = and i64 %i, 15
              %place = getelementptr inbounds i16, ptr @next, i64 %lower
              %n = load i16, ptr %place
              %counted = add i64 %step, 1
              %ends = icmp eq i64 %counted, %steps
              br i1 %ends, label %done, label %loop
            done:
              %dead = phi i16 [ %x, %loop ]
              %deader = phi i16 [ %n, %loop ]
              ret i64 %i
            }
            """);
        Assert.Equal(0, WidenedAfterwards(program));
        Assert.Equal(-9L, program.Call<long>("run", -9, 1L));
        Assert.Equal(s_next[7], program.Call<long>("run", -9, 2L));
        Assert.Equal(s_next[s_next[7] & 15], program.Call<long>("run", -9, 3L));
    }

    /// <summary>The result of a call that may leave by an exception is there on one of its ways only, and a landing pad stands before all but phis.</summary>
    [Fact]
    public void WhatACallThatMayUnwindGivesStaysAsItIs()
    {
        using var program = Build("""
            define i64 @run(i16 %first, i64 %steps) personality ptr @__gxx_personality_v0 {
            entry:
              br label %loop
            loop:
              %x = phi i16 [ %first, %entry ], [ %n, %next ]
              %sum = phi i64 [ 0, %entry ], [ %added, %next ]
              %step = phi i64 [ 0, %entry ], [ %counted, %next ]
              %i = sext i16 %x to i64
              %lower = and i64 %i, 15
              %place = getelementptr inbounds i16, ptr @next, i64 %lower
              %m = load i16, ptr %place
              %n = invoke i16 @given(i16 %m) to label %next unwind label %pad
            next:
              %three = mul i64 %sum, 3
              %added = add i64 %three, %i
              %counted = add i64 %step, 1
              %ends = icmp eq i64 %counted, %steps
              br i1 %ends, label %done, label %loop
            done:
              ret i64 %added
            pad:
              %at = phi i16 [ %m, %loop ]
              %caught = landingpad { ptr, i32 } cleanup
              %w = sext i16 %at to i64
              ret i64 %w
            }
            """);
        for (int first = -20; first < 20; first++)
        {
            long sum = 0, x = first;
            for (int step = 0; step < 15; step++)
            {
                sum = (sum * 3) + x;
                x = (short)(s_next[x & 15] ^ 1);
            }

            Assert.Equal(sum, program.Call<long>("run", (int)(ushort)first, 15L));
        }
    }
}
