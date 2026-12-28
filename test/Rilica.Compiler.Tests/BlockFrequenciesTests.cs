using System.Text;
using Rilica.Llvm;

namespace Rilica.Compiler.Tests;

/// <summary>How often blocks are taken to run (<see cref="BlockFrequencies"/>).</summary>
public class BlockFrequenciesTests
{
    private const double Half = 1.0 / 2, Leaving = 1.0 / 9, CountedDown = 1.0 / 6;

    /// <summary>A count that goes down in a loop is seldom 0, but where that or its opposite ends the loop the rule is that of a way out.</summary>
    [Theory]
    [InlineData("eq", -1, "%n", "label %full, label %latch", CountedDown)]
    [InlineData("ne", -1, "%n", "label %latch, label %full", CountedDown)]
    [InlineData("ne", -1, "%n", "label %full, label %latch", 1 - CountedDown)]
    [InlineData("eq", -2, "%n", "label %full, label %latch", Half)]
    [InlineData("eq", 1, "%n", "label %full, label %latch", Half)]
    [InlineData("eq", -1, "7", "label %full, label %latch", CountedDown)]
    [InlineData("eq", -1, "6", "label %full, label %latch", Half)]
    [InlineData("eq", -1, "%n", "label %out, label %full", 1 - Leaving)]
    [InlineData("ne", -1, "%n", "label %full, label %out", 1 - Leaving)]
    [InlineData("eq", -1, "%n", "label %full, label %out", 1 - Leaving)]
    [InlineData("ne", -1, "%n", "label %out, label %full", 1 - Leaving)]
    public void ACountThatGoesDownIsSeldomZeroInALoop(string predicate, int step, string again, string ways, double often)
    {
        var function = ModuleLoader.Load(
            Encoding.UTF8.GetBytes(
                $$"""
                declare void @call()
                define i64 @f(i64 %n) {
                entry:
                  br label %loop
                loop:
                  %left = phi i64 [ %n, %entry ], [ %next, %latch ]
                  %k = phi i64 [ 0, %entry ], [ %further, %latch ]
                  %less = add i64 %left, {{step}}
                  %is = icmp {{predicate}} i64 %less, 0
                  br i1 %is, {{ways}}
                full:
                  call void @call()
                  br label %latch
                latch:
                  %next = phi i64 [ {{again}}, %full ]{{(ways.Contains("%latch", StringComparison.Ordinal) ? ", [ %less, %loop ]" : "")}}
                  %further = add i64 %k, 1
                  %ends = icmp eq i64 %further, %n
                  br i1 %ends, label %out, label %loop
                out:
                  ret i64 %left
                }
                """),
            "input.ll").Functions.Single(static function => function.Blocks.Count > 0);

        var frequencies = BlockFrequencies.Of(function, new Dominators(function));

        // (the blocks are in the order of the text)
        Assert.Equal(often, frequencies[2] / frequencies[1], 1e-9);
    }
}
