using Rilica.AArch64.Lifting;

namespace Rilica.AArch64.Tests;

public sealed class CyclesTests
{
    // (each letter comes from those behind it)
    [Theory]
    [InlineData("a:b b:c c:", "c b a")]
    [InlineData("a:a b:a", "a b")]
    [InlineData("a:b b:c c:a", "abc")]
    [InlineData("a:b b:a c:bd d:e e:cf f:", "ab f cde")]
    [InlineData("a:bc b:d c:d d:a", "abcd")]
    [InlineData("a:x b:a", "x a b")]
    public void AGroupIsWhatComesFromEachOtherAndIsAfterWhatItComesFrom(string sources, string groups)
    {
        var parts = sources.Split(' ').Select(static part => part.Split(':')).ToDictionary(static part => string.Intern(part[0]), static part => part[1]);

        var found = Cycles.Of(parts.Keys, item => parts.GetValueOrDefault(item, "").Select(static c => string.Intern(c.ToString())));

        Assert.Equal(groups.Split(' '), found.Select(static group => string.Concat(group.Order())));
    }

    [Fact]
    public void ALongWayIsNoDeepCall()
    {
        object[] items = [.. Enumerable.Range(0, 200_000).Select(static i => (object)i)];

        Assert.Single(Cycles.Of(items, item => [items[((int)item + 1) % items.Length]]));
        Assert.Equal(items.Length, Cycles.Of(items, item => (int)item + 1 < items.Length ? [items[(int)item + 1]] : []).Count);
    }
}
