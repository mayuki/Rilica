using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Where a <c>switch</c> goes: by a jump table where it has many cases near each other, and by comparisons that halve them where it
/// has few. Whatever the cases are, each value goes where the IR says.
/// </summary>
public class SwitchTests
{
    private const string Target =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + functions), "switches.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>A function that gives a number for each case, 0 for none, of a value that it takes as 64 bits.</summary>
    /// <param name="places">The cases, and the number of each: those with the same one go to one block.</param>
    /// <param name="isWhole">There are no other values than those of the cases.</param>
    private static string Function(string name, int bits, IReadOnlyList<(ulong Value, int Place)> places, bool isWhole)
    {
        string cases = string.Join(' ', places.Select(at => $"i{bits} {at.Value}, label %p{at.Place}"));
        string blocks = string.Concat(places.Select(static at => at.Place).Distinct().Select(place =>
            place % 3 == 0 ? $"p{place}:\n  ret i64 {place}\n" : $"p{place}:\n  br label %end\n"));
        string ways = string.Concat(places.Select(static at => at.Place).Distinct().Where(static place => place % 3 != 0).Select(static place => $"[ {place}, %p{place} ], "));
        bool isEnded = ways.Length > 0 || !isWhole;
        return $"""
            define i64 @{name}(i64 %a) noinline {"{"}
              {(bits == 64 ? "%x = add i64 %a, 0" : $"%x = trunc i64 %a to i{bits}")}
              switch i{bits} %x, label %none [ {cases} ]
            {blocks}
            none:
              {(isWhole ? "unreachable" : "br label %end")}
            {(isEnded ? $"end:\n  %r = phi i64 {(isWhole ? ways.TrimEnd(' ', ',') : ways + "[ 0, %none ]")}\n  ret i64 %r" : "")}
            {"}"}

            """;
    }

    /// <summary>Cases that lie together or apart, at the ends of the type's range or anywhere, alone and in runs that go to one place.</summary>
    [Theory]
    [InlineData(8, 1)]
    [InlineData(16, 2)]
    [InlineData(32, 3)]
    [InlineData(37, 4)]
    [InlineData(64, 5)]
    public void EachValueGoesWhereItsCaseSays(int bits, int seed)
    {
        const int Functions = 60;
        var random = new Random(seed);
        ulong all = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        var text = new StringBuilder();
        var expected = new List<Dictionary<ulong, int>>();
        for (int f = 0; f < Functions; f++)
        {
            int count = random.Next(1, f % 3 == 0 ? 40 : 12);
            ulong at = (f % 4) switch { 0 => 0, 1 => all - (ulong)random.Next(30), 2 => all / 2, _ => (ulong)random.NextInt64() } & all;
            var places = new Dictionary<ulong, int>();
            int place = 1;
            while (places.Count < count)
            {
                places.TryAdd(at, place);
                (at, place) = random.Next(6) switch
                {
                    0 => (at + (ulong)random.Next(2, 9), place + 1),
                    1 => ((ulong)random.NextInt64() & all, place + 1),
                    2 => (at + 1, random.Next(1, place + 2)),
                    3 or 4 => (at + 1, place),
                    _ => (at + 1, place + 1),
                };
                at &= all;
            }

            expected.Add(places);
            text.Append(Function($"f{f}", bits, [.. places.Select(static at => (at.Key, at.Value))], isWhole: false));
            text.Append(Function($"w{f}", bits, [.. places.Select(static at => (at.Key, at.Value))], isWhole: true));
        }

        using var program = Build(text.ToString());
        for (int f = 0; f < Functions; f++)
        {
            var places = expected[f];
            foreach (ulong value in places.Keys.SelectMany(at => new[] { at - 1, at, at + 1, at ^ (1UL << (bits / 2)) }).Append(all / 2).Append(0UL).Append(all).Select(at => at & all).Distinct())
            {
                // (what is above the type's bits is not looked at)
                long given = unchecked((long)(value | (bits == 64 ? 0 : 0xA5A5_A5A5_A5A5_A5A5UL << bits)));
                Assert.Equal((f, value, (long)places.GetValueOrDefault(value)), (f, value, program.Call<long>($"f{f}", given)));
                if (places.TryGetValue(value, out int place))
                {
                    Assert.Equal((f, value, (long)place), (f, value, program.Call<long>($"w{f}", given)));
                }
            }
        }
    }

    /// <summary>A jump table from ten runs of values on, long ones as well. Two comparisons find one of four cases, and the last one is not asked for if there is no other value.</summary>
    [Fact]
    public void FewCasesAreComparisons()
    {
        static (ulong, int)[] Cases(int count, int each) => [.. Enumerable.Range(0, count * each).Select(i => ((ulong)i + 5, 1 + (i / each)))];
        using var program = Build(
            Function("four", 32, Cases(4, 1), isWhole: true) + Function("nine", 32, Cases(9, 1), isWhole: false) + Function("runs", 32, Cases(9, 8), isWhole: false) +
            Function("ten", 32, Cases(10, 1), isWhole: false) + Function("long", 32, Cases(12, 20), isWhole: false));
        OpCode[] Jumps(string name) => [.. MethodCode.Of(program, name).Where(static code => code.FlowControl is FlowControl.Cond_Branch)];

        Assert.Equal(3, Jumps("four").Length);
        Assert.DoesNotContain(OpCodes.Switch, Jumps("four").Concat(Jumps("nine")).Concat(Jumps("runs")));
        Assert.Equal([OpCodes.Switch], Jumps("ten"));

        // (few of the table's places are none's, however long the runs are)
        Assert.Equal([OpCodes.Switch], Jumps("long"));
        Assert.InRange(Jumps("nine").Length, 9, 12);
        Assert.InRange(Jumps("runs").Length, 9, 12);
    }

    /// <summary>Of more than 64 bits: cases that differ in what is above them, below, or both, and values that share one half with a case.</summary>
    [Theory]
    [InlineData(65)]
    [InlineData(100)]
    [InlineData(128)]
    public void IntegersOfTwoWordsGoByBothWords(int bits)
    {
        var all = UInt128.MaxValue >> (128 - bits);
        UInt128 high = UInt128.One << 64;
        (UInt128 Value, int Place)[] cases =
        [
            (0, 1), (1, 1), (2, 2), (ulong.MaxValue, 3), (high, 4), (high + 2, 2), (high + ulong.MaxValue, 1), (all, 5), (all - 1, 5), (all - 2, 6), (all >> 1, 7),
            .. Enumerable.Range(100, 20).Select(i => (high + (UInt128)i, i)),
        ];
        cases = [.. cases.DistinctBy(static at => at.Value)];
        string blocks = string.Concat(cases.Select(static at => at.Place).Distinct().Select(static place => $"p{place}:\n  br label %end\n"));
        string ways = string.Join(", ", cases.Select(static at => at.Place).Distinct().Select(static place => $"[ {place}, %p{place} ]"));
        using var program = Build($$"""
            define i64 @f(i64 %low, i64 %high) noinline {
              %l = zext i64 %low to i128
              %h = zext i64 %high to i128
              %s = shl i128 %h, 64
              %a = or i128 %s, %l
              {{(bits == 128 ? "%x = add i128 %a, 0" : $"%x = trunc i128 %a to i{bits}")}}
              switch i{{bits}} %x, label %none [ {{string.Join(' ', cases.Select(at => $"i{bits} {at.Value}, label %p{at.Place}"))}} ]
            {{blocks}}
            none:
              br label %end
            end:
              %r = phi i64 {{ways}}, [ 0, %none ]
              ret i64 %r
            }
            """);

        var places = cases.ToDictionary(static at => at.Value, static at => at.Place);
        var above = bits == 128 ? UInt128.Zero : ~all;
        foreach (var value in places.Keys.SelectMany(at => new[] { at - 1, at, at + 1, at ^ high, at ^ 1, at << 64, at >> 64 }).Select(at => at & all).Distinct())
        {
            // (what is above the type's bits is not looked at)
            var given = value | above;
            Assert.Equal((value, (long)places.GetValueOrDefault(value)), (value, program.Call<long>("f", (long)(ulong)given, (long)(ulong)(given >> 64))));
        }
    }
}
