using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A way through a loop that always gets to its end has an end of its own (<see cref="EndsOfLoops"/>), where that saves jumps: the
/// loop computes what it did before, and only loops are changed for which it is worth it.
/// </summary>
public class EndsOfLoopsTests
{
    private const string Target = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static Function Divide(string text)
    {
        var function = ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + text), "loop.ll").Functions.Single(static function => function.Blocks.Count > 0);
        EndsOfLoops.Run(function);
        IsInOrder(function);
        return function;
    }

    private static CompiledProgram Build(string text) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + text), "loop.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>Each phi has a value for each way to its block, and each value is computed on all ways to where it is used.</summary>
    internal static void IsInOrder(Function function)
    {
        var dominators = new Dominators(function);
        foreach (var block in function.Blocks)
        {
            Assert.Same(block, function.Blocks[block.Index]);
            var from = function.Blocks.SelectMany(other => Dominators.SuccessorsOf(other.Terminator).Where(to => to == block).Select(_ => other)).ToList();
            bool isBehindPhis = false;
            foreach (var instruction in block.Instructions)
            {
                Assert.Same(block, instruction.Parent);
                Assert.Equal(instruction.IsTerminator, instruction == block.Instructions[^1]);
                if (instruction is PhiInst phi)
                {
                    Assert.False(isBehindPhis);
                    Assert.Equal(phi.Operands.Length, phi.IncomingBlocks.Length);
                    Assert.Equal(from, phi.IncomingBlocks.OrderBy(static other => other.Index));
                }

                isBehindPhis |= instruction is not PhiInst;
                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (instruction.Operands[i] is Instruction value)
                    {
                        Assert.Contains(value, value.Parent.Instructions);
                        if (instruction is PhiInst user)
                        {
                            Assert.True(dominators.IsDominatedBy(user.IncomingBlocks[i].Index, value.Parent.Index));
                        }
                        else
                        {
                            Assert.True(value.Parent == block ? block.Instructions.IndexOf(value) < block.Instructions.IndexOf(instruction) : dominators.IsDominatedBy(block.Index, value.Parent.Index));
                        }
                    }
                }
            }
        }
    }

    /// <summary>The blocks that jump back to the start of the only loop, whether they do if their condition is true.</summary>
    private static bool[] JumpsBack(Function function)
    {
        var loop = Assert.Single(new Dominators(function).Loops());
        return [.. loop.Latches.Select(latch => ((BranchInst)function.Blocks[latch].Terminator).TrueTarget.Index == loop.Header)];
    }

    /// <summary>A loop over numbers that adds up what <paramref name="ways"/> makes of each of them, at <c>%end</c> with a phi of <paramref name="sum"/>.</summary>
    private static string Loop(
        string ways, string sum, string end = "%again = icmp ult i64 %j, %n\nbr i1 %again, label %loop, label %done", string done = "%r = phi i64 [ %t, %end ]", string arguments = "") => $$"""
        declare void @call()
        define i64 @run(ptr %p, i64 %n, i64 %k{{arguments}}) {
        entry:
          br label %loop
        loop:
          %i = phi i64 [ 0, %entry ], [ %j, %end ]
          %s = phi i64 [ 0, %entry ], [ %t, %end ]
          %place = getelementptr i64, ptr %p, i64 %i
          %v = load i64, ptr %place
          %c = icmp eq i64 %v, 0
          {{ways}}
        end:
          %t = phi i64 {{sum}}
          %j = add i64 %i, 1
          {{end}}
        done:
          {{done}}
          ret i64 %r
        }
        !0 = !{!"branch_weights", i32 1, i32 100}
        !1 = !{!"branch_weights", i32 100, i32 1}
        """;

    private const string Continue = "br i1 %c, label %end, label %other\nother:\n%u = add i64 %s, %v\nbr label %end", Sum = "[ %s, %loop ], [ %u, %other ]";

    [Theory]
    [InlineData("icmp ult i64 %j, %n\nbr i1 %again, label %loop, label %done")]
    [InlineData("icmp uge i64 %j, %n\nbr i1 %again, label %done, label %loop")]
    [InlineData("icmp eq i64 %j, %n\nbr i1 %again, label %done, label %loop")]
    public void AWayThatAlwaysGetsToTheEndHasItsOwn(string end)
    {
        var function = Divide(Loop(Continue, Sum, "%again = " + end));

        // Both jump back if the condition is true, whatever the program says
        Assert.Equal([true, true], JumpsBack(function));
        // (the start, the loop, the other way, and then its end)
        Assert.Equal([Opcode.Phi, Opcode.Add, Opcode.ICmp, Opcode.Br], function.Blocks[3].Instructions.Select(static instruction => instruction.Op));
    }

    [Fact]
    public void WaysWithoutAConditionHaveOneEachButForTheLast()
    {
        var function = Divide(Loop(
            "br i1 %c, label %a, label %b\na:\n%x = mul i64 %s, 3\nbr label %end\nb:\n%d = icmp slt i64 %v, 5\nbr i1 %d, label %b1, label %b2\nb1:\n%y = add i64 %s, %v\nbr label %end\nb2:\n%z = xor i64 %s, %v\nbr label %end",
            "[ %x, %a ], [ %y, %b1 ], [ %z, %b2 ]"));
        Assert.Equal([true, true, true], JumpsBack(function));
        Assert.Equal(8 + 2, function.Blocks.Count);
    }

    public static TheoryData<string, string> Unchanged => new()
    {
        // Every way has a condition, or there is one way
        { "br i1 %c, label %end, label %other\nother:\n%u = add i64 %s, %v\n%d = icmp slt i64 %v, 5\nbr i1 %d, label %end, label %more\nmore:\nbr i1 %d, label %end, label %out\nout:\nret i64 7", "[ %s, %loop ], [ %u, %other ], [ 5, %more ]" },
        { "%u = add i64 %s, %v\nbr label %end", "[ %u, %loop ]" },
        // The condition is mostly true, by the program or by what follows it
        { Continue.Replace("label %other\n", "label %other, !prof !1\n", StringComparison.Ordinal), Sum },
        { "br i1 %c, label %end, label %other\nother:\n%u = add i64 %s, %v\n%d = icmp slt i64 %v, 5\nbr i1 %d, label %out, label %more\nout:\nret i64 7\nmore:\n%e = icmp slt i64 %v, 9\nbr i1 %e, label %more1, label %out\nmore1:\nbr label %end", "[ %s, %loop ], [ %u, %more1 ]" },
        // A way that is no branch
        { "switch i64 %v, label %other [ i64 0, label %end i64 1, label %end ]\nother:\n%u = add i64 %s, %v\nbr label %end", "[ %s, %loop ], [ %s, %loop ], [ %u, %other ]" },
    };

    [Theory]
    [MemberData(nameof(Unchanged))]
    public void OtherLoopsStay(string ways, string sum)
    {
        string text = Loop(ways, sum);
        int count = ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + text), "loop.ll").Functions.Single(static function => function.Blocks.Count > 0).Blocks.Count;
        var function = Divide(text);
        Assert.Single(JumpsBack(function));
        Assert.Equal(count, function.Blocks.Count);
    }

    [Theory]
    [InlineData("%o = load i64, ptr %p", 2)]
    [InlineData("%o = load volatile i64, ptr %p", 1)]
    [InlineData("%o = load atomic i64, ptr %p monotonic, align 8", 1)]
    [InlineData("store i64 %j, ptr %p", 1)]
    [InlineData("call void @call()", 1)]
    [InlineData("%o = xor i64 %j, 1\n%o1 = xor i64 %o, 2", 2)]
    [InlineData("%o = xor i64 %j, 1\n%o1 = xor i64 %o, 2\n%o2 = xor i64 %o1, 2", 1)]
    public void AnEndIsSmallAndDoesNothingElse(string code, int ends)
    {
        var function = Divide(Loop(Continue, Sum, code + "\n%again = icmp ult i64 %j, %n\nbr i1 %again, label %loop, label %done"));
        Assert.Equal(ends, JumpsBack(function).Length);
    }

    [Fact]
    public void ASeldomConditionLeavesTheEndToTheOtherWay()
    {
        var function = Divide(Loop(Continue.Replace("label %other\n", "label %other, !prof !0\n", StringComparison.Ordinal), Sum));
        Assert.Equal(2, JumpsBack(function).Length);
    }

    /// <summary>
    /// With many conditions the way that always gets to the end may be taken seldom: what the others gain counts where the loop's
    /// values are all in registers.
    /// </summary>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(30, 1)]
    public void ManyConditionsGainWhereThereAreRegisters(int values, int ends)
    {
        const string Ways = "br i1 %c, label %end, label %b\nb:\n%u = add i64 %s, %v\n%d = icmp slt i64 %v, 5\nbr i1 %d, label %end, label %a\na:\n%w = xor i64 %u, %held\nbr label %end";
        string arguments = string.Concat(Enumerable.Range(0, values).Select(static k => $", i64 %a{k}")),
            held = string.Concat(Enumerable.Range(0, values).Select(static k => $"%h{k} = add i64 {(k == 0 ? "%v" : $"%h{k - 1}")}, %a{k}\n"));
        var function = Divide(Loop(held + Ways.Replace("%held", $"%h{values - 1}", StringComparison.Ordinal), "[ %s, %loop ], [ %u, %b ], [ %w, %a ]", arguments: arguments));
        Assert.Equal(ends, JumpsBack(function).Length);
    }

    [Theory]
    [InlineData(28, 2)]
    [InlineData(40, 1)]
    public void ALoopWithManyValuesStays(int values, int ends)
    {
        string arguments = string.Concat(Enumerable.Range(0, values).Select(static k => $", i64 %a{k}")),
            held = string.Concat(Enumerable.Range(0, values).Select(static k => $"%h{k} = add i64 {(k == 0 ? "%v" : $"%h{k - 1}")}, %a{k}\n"));
        var function = Divide(Loop(held + Continue.Replace("%v", $"%h{values - 1}", StringComparison.Ordinal), Sum, arguments: arguments));
        Assert.Equal(ends, JumpsBack(function).Length);
    }

    /// <summary>
    /// The block that ends a loop may be the start of one within it: <c>for (;;) { a; while (++i &lt; n) b; }</c>. What it computes comes back
    /// to it there, and a copy would make a second way into that loop.
    /// </summary>
    [Fact]
    public unsafe void AnEndThatIsTheStartOfAnotherLoopStays()
    {
        const string Text = """
            define i64 @run(ptr %p, i64 %n, i64 %rounds) {
            entry:
              br label %start
            start:
              %r = phi i64 [ 0, %entry ], [ %r1, %end ]
              %h = phi i64 [ 1, %entry ], [ %hh, %end ]
              %i0 = phi i64 [ 0, %entry ], [ %v, %end ]
              %r1 = add i64 %r, 1
              %stop = icmp ugt i64 %r1, %rounds
              br i1 %stop, label %out, label %a
            a:
              %h1 = mul i64 %h, 31
              %i1 = lshr i64 %i0, 1
              br label %end
            end:
              %i = phi i64 [ %i1, %a ], [ %v, %b ]
              %hh = phi i64 [ %h1, %a ], [ %h2, %b ]
              %v = add i64 %i, 1
              %c = icmp ult i64 %v, %n
              br i1 %c, label %b, label %start
            b:
              %q = getelementptr i64, ptr %p, i64 %i
              %x = load i64, ptr %q
              %h2 = add i64 %hh, %x
              br label %end
            out:
              ret i64 %h
            }
            """;
        Assert.Equal(6, Divide(Text).Blocks.Count);
        using var program = Build(Text);
        long[] numbers = [.. Enumerable.Range(0, 40).Select(static i => (i * 7L) + 3)];
        fixed (long* p = numbers)
        {
            for (int n = 1; n <= numbers.Length; n += 3)
            {
                long sum = 1;
                for (long rounds = 0, i = 0; rounds < 6; rounds++)
                {
                    Assert.Equal(sum, program.Call<long>("run", (nint)p, (long)n, rounds));
                    sum *= 31;
                    for (i >>= 1; ++i < n;)
                    {
                        sum += numbers[i - 1];
                    }
                }
            }
        }
    }

    [Fact]
    public void WhatTheEndComputesIsKnownAfterTheLoop()
    {
        const string Done = "%x = xor i64 %t, %j\n%q = select i1 %again, i64 %j, i64 %k\n%r = add i64 %x, %q";
        var function = Divide(Loop(Continue, Sum, done: Done));
        Assert.Equal(2, JumpsBack(function).Length);
        Assert.Equal(3, function.Blocks[^1].Instructions.TakeWhile(static instruction => instruction is PhiInst).Count());

        // But not where something else leads there too: a phi of the program would be needed
        string other = Loop(Continue, Sum, "%again = icmp ult i64 %j, %n\nbr i1 %again, label %loop, label %out", "%r = phi i64 [ %q, %out ], [ 3, %entry ]")
            .Replace("  br label %loop\nloop:", "  %none = icmp eq i64 %n, 0\n  br i1 %none, label %done, label %loop\nloop:", StringComparison.Ordinal)
            .Replace("done:", "out:\n  %q = add i64 %j, %t\n  br label %done\ndone:", StringComparison.Ordinal);
        Assert.Equal(2, JumpsBack(Divide(other)).Length);
        string shared = Loop(Continue, Sum, done: "%r = phi i64 [ %t, %end ], [ 3, %entry ]")
            .Replace("  br label %loop\nloop:", "  %none = icmp eq i64 %n, 0\n  br i1 %none, label %done, label %loop\nloop:", StringComparison.Ordinal);
        Assert.Equal(2, JumpsBack(Divide(shared)).Length);
    }

    /// <summary>
    /// Loops with some steps, each of which goes on to the end, leaves the loop, or gets to the end by a block of its own, if a number that is made of
    /// all the turns before says so.
    /// </summary>
    private sealed class RandomLoop
    {
        private enum Way { Continue, Always, Break, Return }

        private readonly (Way Way, long Factor, int Mask)[] _steps;
        private readonly bool _isLoaded, _isTurned, _hasBreak;

        public RandomLoop(int seed)
        {
            var random = new Random(seed);
            _steps = [.. Enumerable.Range(0, random.Next(1, 7)).Select(_ => ((Way)new[] { 0, 0, 1, 1, 1, 2, 3 }[random.Next(7)], (random.Next(1, 50) * 2L) + 1, (1 << random.Next(1, 4)) - 1))];
            (_isLoaded, _isTurned) = (random.Next(3) == 0, random.Next(2) == 0);
            _hasBreak = Array.Exists(_steps, static step => step.Way == Way.Break);
        }

        public string Text()
        {
            var text = new StringBuilder("""
                define i64 @run(ptr %p, i64 %n, i64 %k) {
                entry:
                  %limit = getelementptr i64, ptr %p, i64 -1
                  br label %loop
                loop:
                  %i = phi i64 [ 0, %entry ], [ %j, %end ]
                  %x = phi i64 [ %k, %entry ], [ %xe, %end ]
                  %s = phi i64 [ 7, %entry ], [ %se, %end ]
                  %place = getelementptr i64, ptr %p, i64 %i
                  %v = load i64, ptr %place
                  %y0 = add i64 %x, %v
                  br label %step0

                """.ReplaceLineEndings("\n"));
            List<(string X, string S, string From)> ways = [], breaks = [];
            for (int i = 0; i < _steps.Length; i++)
            {
                var (way, factor, mask) = _steps[i];
                string target = way switch { Way.Continue => "end", Way.Break => "done", _ => $"own{i}" };
                text.Append($"""
                    step{i}:
                      %m{i} = mul i64 %y{i}, {factor}
                      %y{i + 1} = xor i64 %m{i}, %v
                      %c{i} = and i64 %y{i + 1}, {mask}
                      %is{i} = icmp eq i64 %c{i}, 0
                      br i1 %is{i}, label %{target}, label %step{i + 1}

                    """.ReplaceLineEndings("\n"));
                switch (way)
                {
                    case Way.Continue:
                        ways.Add(($"%y{i + 1}", "%s", $"step{i}"));
                        break;
                    case Way.Break:
                        breaks.Add(($"%y{i}", "%s", $"step{i}"));
                        break;
                    case Way.Return:
                        text.Append($"own{i}:\n  %r{i} = sub i64 %y{i + 1}, %s\n  ret i64 %r{i}\n");
                        break;
                    case Way.Always:
                        text.Append($"own{i}:\n  %u{i} = add i64 %s, %y{i + 1}\n  br label %end\n");
                        ways.Add(($"%y{i}", $"%u{i}", $"own{i}"));
                        break;
                }
            }

            string last = $"%y{_steps.Length}";
            ways.Add((last, "%u", $"step{_steps.Length}"));
            string bound = _isLoaded ? "%now" : "%n", condition = _isTurned ? $"uge i64 %j, {bound}\n  br i1 %again, label %done, label %loop" : $"ult i64 %j, {bound}\n  br i1 %again, label %loop, label %done";
            text.Append($"""
                step{_steps.Length}:
                  %u = xor i64 {last}, %s
                  br label %end
                end:
                  %xe = phi i64 {Phi(ways, static way => way.X)}
                  %se = phi i64 {Phi(ways, static way => way.S)}
                  %j = add i64 %i, 1
                  {(_isLoaded ? "%now = load i64, ptr %limit" : "")}
                  %again = icmp {condition}
                done:

                """.ReplaceLineEndings("\n"));
            var (x, s, j) = ("%xe", "%se", "%j");
            if (_hasBreak)
            {
                breaks.Add(("%xe", "%se", "end"));
                (x, s, j) = ("%xd", "%sd", "%jd");
                text.Append($"  %xd = phi i64 {Phi(breaks, static way => way.X)}\n  %sd = phi i64 {Phi(breaks, static way => way.S)}\n");
                text.Append($"  %jd = phi i64 {Phi(breaks, static way => way.From == "end" ? "%j" : "%i")}\n");
            }

            text.Append($"  %a = mul i64 {x}, 31\n  %b = add i64 %a, {s}\n  %c = mul i64 %b, 31\n  %d = add i64 %c, {j}\n  ret i64 %d\n}}\n");
            return text.ToString();

            static string Phi(List<(string X, string S, string From)> ways, Func<(string X, string S, string From), string> value) =>
                string.Join(", ", ways.Select(way => $"[ {value(way)}, %{way.From} ]"));
        }

        public long Run(ReadOnlySpan<long> numbers, long k)
        {
            long x = k, s = 7;
            for (long i = 0; ; )
            {
                long v = numbers[(int)i], y = x + v;
                bool isAtEnd = false;
                foreach (var (way, factor, mask) in _steps)
                {
                    long before = y;
                    y = (y * factor) ^ v;
                    if ((y & mask) == 0)
                    {
                        switch (way)
                        {
                            case Way.Continue:
                                (x, isAtEnd) = (y, true);
                                break;
                            case Way.Always:
                                (x, s, isAtEnd) = (before, s + y, true);
                                break;
                            case Way.Break:
                                return (((before * 31) + s) * 31) + i;
                            default:
                                return y - s;
                        }

                        break;
                    }
                }

                if (!isAtEnd)
                {
                    (x, s) = (y, y ^ s);
                }

                if (++i >= numbers.Length)
                {
                    return (((x * 31) + s) * 31) + i;
                }
            }
        }
    }

    [Fact]
    public unsafe void RandomLoopsComputeTheSame()
    {
        int divided = 0;
        for (int seed = 0; seed < 150; seed++)
        {
            var loop = new RandomLoop(seed);
            string text = loop.Text();
            divided += JumpsBack(Divide(text)).Length > 1 ? 1 : 0;
            using var program = Build(text);
            var random = new Random(seed);
            foreach (int count in (int[])[1, 2, 3, 20, 100])
            {
                // (the number before them is how many they are)
                long[] numbers = [count, .. Enumerable.Range(0, count).Select(_ => random.NextInt64())];
                fixed (long* p = numbers)
                {
                    Assert.Equal(loop.Run(numbers.AsSpan(1), seed * 7), program.Call<long>("run", (nint)(p + 1), (long)count, seed * 7L));
                }
            }
        }

        Assert.InRange(divided, 60, 149);
    }
}
