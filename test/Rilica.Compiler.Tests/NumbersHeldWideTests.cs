using System.Reflection.Emit;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A number of 8 or 16 bits that a loop hands on, and that is widened with its sign each time it is used, is held with 64 bits, or with 32 if
/// it is loaded from an element of an array: a load widens it.
/// </summary>
public unsafe class NumbersHeldWideTests
{
    private static readonly (int Bits, bool IsElement)[] s_forms = [(8, true), (16, true), (8, false), (16, false)];

    // The way through a list of indices, some of which are negative. From each the way goes to the entry of its lower bits
    private static readonly short[] s_next = [5, -9, 0, -3, 12, -5, 1, 100, -128, -14, 3, 127, -1, 8, -8, 6];

    /// <param name="isElement">
    /// Whether the numbers are loaded from an element of an array, and not from a pointer to it: a number has 32 or 64 bits by that.
    /// </param>
    private static CompiledProgram Build(string body, bool isElement, int bits = 16, params Module[] others) => CompiledProgram.Build(
        [.. others, ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            @next = internal constant [16 x iN] [{{string.Join(", ", s_next.Select(static next => $"iN {next}"))}}]
            @kept = internal global [16 x iN] zeroinitializer

            define iN @given(iN %x) noinline {
              %r = xor iN %x, 1
              ret iN %r
            }

            {{(isElement ? body : body.Replace("%place = ", "%element = ", StringComparison.Ordinal).Replace(", ptr %place", ", ptr %pointer", StringComparison.Ordinal).Replace(
                "ptr @next, i64 %lower\n", "ptr @next, i64 %lower\n%pointer = getelementptr inbounds i8, ptr %element, i64 0\n", StringComparison.Ordinal))}}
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
    [InlineData(8, true)]
    [InlineData(16, true)]
    [InlineData(8, false)]
    [InlineData(16, false)]
    public void ALoadWidensWhatTheLoopHandsOn(int bits, bool isElement)
    {
        using var program = Build(Loop("%more = add i64 %i, 5"), isElement, bits);
        Check(program, static (x, _, _) => x + 5);

        Assert.Equal(0, WidenedAfterwards(program));
    }

    /// <summary>The JIT widens the number of an element to 32 bits as it loads it. The place of the next is known then, before it is widened to 64.</summary>
    [Fact]
    public void TheNextElementWaitsForNoWidening()
    {
        using var program = Build(Loop("%more = add i64 %i, 5"), isElement: true);
        var code = MethodCode.Of(program, "run");
        int mask = Array.IndexOf(code, OpCodes.And);
        Assert.Equal(1, code.CountOf(OpCodes.And));
        Assert.Equal([OpCodes.Ldc_I4_S, OpCodes.And, OpCodes.Conv_U8], code[(mask - 1)..(mask + 2)]);
        Assert.NotEqual(OpCodes.Conv_I8, code[mask - 2]);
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
        foreach (var (bits, isElement) in s_forms)
        {
            using var program = Build(Loop($"%c = icmp {predicate} iN %n, %limit\n%one = zext i1 %c to i64\n%more = add i64 %i, %one"), isElement, bits);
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
        foreach (var (bits, isElement) in s_forms)
        {
            using var program = Build(Loop(each), isElement, bits);
            uint mask = (1u << bits) - 1;
            Check(program, (x, next, _) => x + ((uint)(each.StartsWith("%u = zext iN %n", StringComparison.Ordinal) ? next : x) & mask));
        }
    }

    [Theory]
    [InlineData("-3", -3, true)]
    [InlineData("-3", -3, false)]
    [InlineData("undef", 0, true)]
    [InlineData("undef", 0, false)]
    [InlineData("%loaded", 12, true)]
    [InlineData("%loaded", 12, false)]
    public void AConstantIsWidenedToo(string start, int number, bool isElement)
    {
        using var program = Build(Loop("%more = add i64 %i, 5", start, "%from = getelementptr inbounds iN, ptr @next, i64 4\n%loaded = load iN, ptr %from"), isElement);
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
            """, isElement: true);
        Assert.Equal(1, MethodCode.Of(program, "run").CountOf(OpCodes.Conv_I2));
        short number = -5;
        for (int steps = 1; steps < 20; steps++)
        {
            Assert.Equal(number, program.Call<long>("run", (int)unchecked((ushort)-5), (long)steps));
            number *= 77;
        }
    }

    /// <summary>Two loops in each other, whose phis take each other's numbers, and a way on which the number stays.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AllPhisThatHandANumberOnHoldItWide(bool isElement)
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
            """, isElement);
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

    /// <summary>
    /// A loop through the elements of an array, whose numbers have 32 bits, and one by a pointer, whose numbers have 64. Both begin with one number,
    /// and the second compares its own with the first's.
    /// </summary>
    [Fact]
    public void EachLoopHoldsItsNumbersAsItLoadsThem()
    {
        using var program = Build("""
            define i64 @run(ptr %start, i64 %steps) {
            entry:
              %first = load i16, ptr %start
              br label %elements
            elements:
              %x = phi i16 [ %first, %entry ], [ %n, %elements ]
              %sum = phi i64 [ 0, %entry ], [ %added, %elements ]
              %step = phi i64 [ 0, %entry ], [ %counted, %elements ]
              %i = sext i16 %x to i64
              %lower = and i64 %i, 15
              %at = getelementptr inbounds i16, ptr @next, i64 %lower
              %n = load i16, ptr %at
              %three = mul i64 %sum, 3
              %added = add i64 %three, %i
              %counted = add i64 %step, 1
              %ends = icmp eq i64 %counted, %steps
              br i1 %ends, label %pointers, label %elements
            pointers:
              %y = phi i16 [ %first, %elements ], [ %m, %pointers ]
              %total = phi i64 [ %added, %elements ], [ %more, %pointers ]
              %turn = phi i64 [ 0, %elements ], [ %turned, %pointers ]
              %j = sext i16 %y to i64
              %bits = and i64 %j, 15
              %entries = getelementptr inbounds i16, ptr @next, i64 %bits
              %pointer = getelementptr inbounds i8, ptr %entries, i64 0
              %m = load i16, ptr %pointer
              %less = icmp slt i16 %y, %x
              %one = zext i1 %less to i64
              %five = mul i64 %total, 5
              %with = add i64 %five, %j
              %more = add i64 %with, %one
              %turned = add i64 %turn, 1
              %last = icmp eq i64 %turned, %steps
              br i1 %last, label %done, label %pointers
            done:
              ret i64 %more
            }
            """,
            isElement: true);
        foreach (short first in (short[])[0, 1, -1, 7, -128, 127])
        {
            foreach (int steps in (int[])[1, 2, 40])
            {
                (long sum, short x, short last) = (0, first, first);
                for (int i = 0; i < steps; i++)
                {
                    (sum, last, x) = ((sum * 3) + x, x, s_next[x & 15]);
                }

                x = first;
                for (int i = 0; i < steps; i++)
                {
                    (sum, x) = ((sum * 5) + x + (x < last ? 1 : 0), s_next[x & 15]);
                }

                Assert.Equal(sum, program.Call<long>("run", (nint)(&first), (long)steps));
            }
        }

        Assert.Equal(0, WidenedAfterwards(program));

        // The first loop's number has 32 bits when its lower bits are taken, and the second's has 64
        var code = MethodCode.Of(program, "run");
        Assert.Equal([true, false], code.Index().Where(static at => at.Item == OpCodes.And).Select(at => code[at.Index + 1] == OpCodes.Conv_U8));
    }

    /// <summary>Without LLVM's optimizer there are phis that nothing takes, and phis that only take each other's numbers.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PhisThatNothingTakesDoNoHarm(bool isElement)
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
            """, isElement);
        Assert.Equal(0, WidenedAfterwards(program));
        Assert.Equal(-9L, program.Call<long>("run", -9, 1L));
        Assert.Equal(s_next[7], program.Call<long>("run", -9, 2L));
        Assert.Equal(s_next[s_next[7] & 15], program.Call<long>("run", -9, 3L));
    }

    /// <summary>The result of a call that may leave by an exception, and what a landing pad takes from before it, are held with 64 bits as well.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALoopGoesOnBehindAnException(bool isElement)
    {
        using var program = Build("""
            declare i16 @raises(i16)
            declare i32 @__gxx_personality_v0(...)
            declare ptr @__cxa_begin_catch(ptr)
            declare void @__cxa_end_catch()

            define i64 @run(i16 signext %first, i64 %steps) personality ptr @__gxx_personality_v0 {
            entry:
              br label %loop
            loop:
              %x = phi i16 [ %first, %entry ], [ %n, %given ], [ %at, %pad ]
              %sum = phi i64 [ 0, %entry ], [ %added, %given ], [ %counted, %pad ]
              %step = phi i64 [ %steps, %entry ], [ %left, %given ], [ %left, %pad ]
              %i = sext i16 %x to i64
              %lower = and i64 %i, 15
              %place = getelementptr inbounds i16, ptr @next, i64 %lower
              %m = load i16, ptr %place
              %three = mul i64 %sum, 3
              %added = add i64 %three, %i
              %left = add i64 %step, -1
              %ends = icmp eq i64 %left, 0
              br i1 %ends, label %done, label %ask
            ask:
              %n = invoke i16 @raises(i16 %m) to label %given unwind label %pad
            given:
              %wide = sext i16 %n to i64
              store volatile i64 %wide, ptr @kept
              br label %loop
            pad:
              %at = phi i16 [ %m, %ask ]
              %caught = landingpad { ptr, i32 } catch ptr null
              %exception = extractvalue { ptr, i32 } %caught, 0
              %thrown = call ptr @__cxa_begin_catch(ptr %exception)
              call void @__cxa_end_catch()
              %w = sext i16 %at to i64
              %counted = add i64 %added, %w
              br label %loop
            done:
              ret i64 %added
            }
            """,
            isElement, others: ExceptionRuntime.Modules("extern \"C\" __attribute__((noinline)) short raises(short x) { if (x & 1) throw 1; return x ^ -2; }"));
        for (int first = -20; first < 20; first++)
        {
            Assert.Equal(SumOf(first, 40), program.Call<long>("run", first, 40L));
        }

        // The call's result is widened once, where it is given
        Assert.Equal(1, WidenedAfterwards(program));

        static long SumOf(int first, int steps)
        {
            long sum = 0, x = first;
            while (true)
            {
                sum = (sum * 3) + x;
                if (--steps == 0)
                {
                    return sum;
                }

                x = s_next[x & 15];
                (sum, x) = (x & 1) != 0 ? (sum + x, x) : (sum, x ^ -2);
            }
        }
    }
}
