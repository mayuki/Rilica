namespace Rilica.Compiler.Tests;

/// <summary>Where values are needed (<see cref="Liveness"/>), against what the blocks say of it when they are asked until nothing changes.</summary>
public class LivenessTests
{
    [Fact]
    public void AValueIsCarriedFromItsBlockToItsReaders()
    {
        // 0 goes to a loop of 1 and 2, and that to 3. Value 0 is read behind the loop, value 1 (of block 1) in block 2, value 2 (of 2) by a phi of 1
        var live = new Liveness([[1], [2, 3], [1], []], [0, 1, 2], [[3], [2], null]);

        Assert.Equal([0], live.Into(1));
        Assert.Equal([0, 1], live.Into(2));
        Assert.Equal([0], live.Into(3));
        Assert.Equal([(1, 3)], live.StretchesOf(0).ToArray());
        Assert.Equal([(0, 2), (1, 1), (int.MaxValue, -1)], live.Ends);
        Assert.Equal([null, [0], [1, 0], [0]], live.IntoEach([1, 0]));
        Assert.True(live.IsInto(2, 1) && live.IsOutOf(1, 1));
        Assert.False(live.IsInto(1, 1) || live.IsOutOf(2, 1) || live.IsInto(0, 0) || live.IsOutOf(3, 0));
    }

    [Fact]
    public void AnyGraphHasTheSetsOfTheEquations()
    {
        var random = new Random(1);
        for (int n = 0; n < 300; n++)
        {
            // (in every other one the blocks lead to near ones, so that a value is in few of many)
            int blocks = random.Next(1, n % 2 == 0 ? 30 : 200), values = random.Next(1, 40);
            int[][] successors = [.. Enumerable.Range(0, blocks).Select(b => Enumerable.Range(0, random.Next(4)).Select(i => n % 2 == 0 || i == 2 && random.Next(9) == 0 ? random.Next(blocks) : Math.Min(blocks - 1, b + 1 + i)).Distinct().ToArray())];
            int[] definedIn = [.. Enumerable.Range(0, values).Select(_ => random.Next(blocks))];
            List<int>?[] readIn = [.. definedIn.Select(own => random.Next(4) == 0 ? null : Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(blocks)).Where(b => b != own).ToList())];

            // in = read + (out - defined), out = the in of all successors
            var into = Enumerable.Range(0, blocks).Select(b => Enumerable.Range(0, values).Where(v => readIn[v]?.Contains(b) == true).ToHashSet()).ToArray();
            HashSet<int> OutOf(int b) => [.. successors[b].SelectMany(successor => into[successor])];
            while (Enumerable.Range(0, blocks).Count(b => OutOf(b).Count(v => definedIn[v] != b && into[b].Add(v)) > 0) > 0)
            {
            }

            var live = new Liveness(successors, definedIn, readIn);
            for (int b = 0; b < blocks; b++)
            {
                Assert.Equal(into[b].Order(), live.Into(b));
                Assert.Equal(OutOf(b).Order(), Enumerable.Range(0, values).Where(v => live.IsOutOf(b, v)));
            }

            for (int v = 0; v < values; v++)
            {
                var stretches = live.StretchesOf(v).ToArray();
                Assert.Equal(Enumerable.Range(0, blocks).Where(b => into[b].Contains(v)), stretches.SelectMany(s => Enumerable.Range(s.First, s.Last - s.First + 1)));
                Assert.All(stretches.Zip(stretches.Skip(1)), pair => Assert.True(pair.First.Last + 1 < pair.Second.First));
                int[] from = [.. Enumerable.Range(0, blocks).Where(b => OutOf(b).Contains(v))];
                Assert.Equal(from is [] ? (int.MaxValue, -1) : (from[0], from[^1]), live.Ends[v]);
            }
        }
    }
}
