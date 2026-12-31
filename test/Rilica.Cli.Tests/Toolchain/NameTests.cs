using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Patterns of names, names of types, and words of a shell.</summary>
public sealed class NameTests
{
    [Theory]
    [InlineData("foo", "foo", true)]
    [InlineData("foo", "foo2", false)]
    [InlineData("foo*", "foo", true)]
    [InlineData("foo*", "foobar", true)]
    [InlineData("*", "", true)]
    [InlineData("*_end", "a_end_end", true)]
    [InlineData("*_end", "a_end_", false)]
    [InlineData("a*b*c", "a_b_b_c", true)]
    [InlineData("a*b*c", "a_c_b", false)]
    [InlineData("f?o", "foo", true)]
    [InlineData("f?o", "fo", false)]
    [InlineData("lua[_L]*", "lua_close", true)]
    [InlineData("lua[_L]*", "luaV_execute", false)]
    [InlineData("v[0-9a]", "v7", true)]
    [InlineData("v[0-9a]", "va", true)]
    [InlineData("v[0-9a]", "vb", false)]
    [InlineData("v[!0-9]", "vb", true)]
    [InlineData("v[^0-9]", "v7", false)]
    [InlineData("v[]-]", "v]", true)]
    [InlineData("v[]-]", "v-", true)]
    [InlineData("a.b", "a_b", false)]
    public void MatchesNamesAsALinkerDoes(string pattern, string name, bool matches) => Assert.Equal(matches, new Glob(pattern).Matches(name));

    [Theory]
    [InlineData("v[")]
    [InlineData("v[]")]
    [InlineData("v[!")]
    [InlineData("v[0-9")]
    public void RefusesAPatternWithoutItsEnd(string pattern) => Assert.Throws<ToolchainException>(() => new Glob(pattern));

    /// <summary>Not to be changed: programs of C# that use such libraries have these names in their source.</summary>
    [Theory]
    [InlineData("Foo", "Foo")]
    [InlineData("My.Lib", "My.Lib")]
    [InlineData("libz", "libz")]
    [InlineData("lua5.4", "lua5_4")]
    [InlineData("7z", "_7z")]
    [InlineData("my-app", "my_app")]
    [InlineData("My.Lib-2", "My_Lib_2")]
    [InlineData("a..b", "a__b")]
    [InlineData("圧縮", "圧縮")]
    public void MakesANamespaceOfTheNameOfAFile(string assembly, string @namespace) => Assert.Equal(@namespace, AssemblyNames.NamespaceOf(assembly));

    [Theory]
    [InlineData("a-b/c.d", "a-b/c.d")]
    [InlineData("", "''")]
    [InlineData("a b", "'a b'")]
    [InlineData("it's", @"'it'\''s'")]
    [InlineData("$HOME", "'$HOME'")]
    public void WritesOneWordForAShell(string text, string word) => Assert.Equal(word, Shell.Quote(text));
}
