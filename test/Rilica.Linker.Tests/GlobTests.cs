using Rilica.Linker.Script;

namespace Rilica.Linker.Tests;

public class GlobTests
{
    [Theory]
    [InlineData("*", ".data.anything", true)]
    [InlineData(".data", ".data", true)]
    [InlineData(".data", ".data.x", false)]
    [InlineData(".data.*", ".data.x.y", true)]
    [InlineData(".data.*", ".data", false)]
    [InlineData(".data.[0-9a-zA-Z_]*", ".data.counter", true)]
    [InlineData(".data.[0-9a-zA-Z_]*", ".data..percpu", false)]
    [InlineData(".data..L*", ".data..L.str", true)]
    [InlineData(".text.s[_0-9A-Za-su-z]*", ".text.sx", true)]
    [InlineData(".text.s[_0-9A-Za-su-z]*", ".text.st", false)]
    [InlineData("___kentry+*", "___kentry+foo", true)]
    [InlineData(".gnu.version*", ".gnu.version_r", true)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "ac", false)]
    [InlineData("[!a]*", "abc", false)]
    [InlineData("[!a]*", "xbc", true)]
    [InlineData("*.o", "dir/file.o", true)]
    [InlineData("*a*b", "xxaxxbxxb", true)]
    [InlineData("*a*b", "xxaxxbxx", false)]
    public void MatchesAsALinkerScriptDoes(string pattern, string name, bool expected) =>
        Assert.Equal(expected, Glob.IsMatch(pattern, name));
}
