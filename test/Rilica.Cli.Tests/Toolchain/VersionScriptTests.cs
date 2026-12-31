using Rilica.Cli.Toolchain;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Which functions the scripts of <c>--version-script</c> hide.</summary>
public sealed class VersionScriptTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    private VersionScript Read(params string[] scripts)
    {
        for (int i = 0; i < scripts.Length; i++)
        {
            File.WriteAllText(_commandLine.At($"{i}.map"), scripts[i]);
        }

        return VersionScript.Read(Enumerable.Range(0, scripts.Length).Select(i => _commandLine.At($"{i}.map")));
    }

    /// <summary>What <c>ld.lld</c> 18.1.3 shows of a library with the four functions.</summary>
    [Theory]
    [InlineData("V { global: foo; local: *; };", "foo")]
    [InlineData("V { local: f*; global: foo; };", "foo bar baz")]
    [InlineData("V { global: f*; local: foo; *; };", "fob")]
    [InlineData("V1 { global: b*; local: f*; }; V2 { local: ba*; } V1;", "")]
    [InlineData("V1 { local: ba*; }; V2 { global: b*; } V1;", "foo fob bar baz")]
    [InlineData("{ local: bar; };", "foo fob baz")]
    [InlineData("V { foo; };", "foo fob bar baz")]
    [InlineData("Z1 { global: fob; local: bar; _*; }; Z2 { baz; } Z1;", "foo fob baz")]
    [InlineData("V { local: ba*; global: b*; };", "foo fob bar baz")]
    [InlineData("V1 { local: foo; }; V2 { global: foo; } V1;", "fob bar baz")]
    [InlineData("V1 { global: foo; }; V2 { local: foo; } V1;", "foo fob bar baz")]
    [InlineData("V { local: foo; global: foo; };", "foo fob bar baz")]
    [InlineData("V1 { global: *; }; V2 { local: *; } V1;", "")]
    [InlineData("V1 { local: *; }; V2 { global: *; } V1;", "foo fob bar baz")]
    [InlineData("V { local: *; global: *; };", "foo fob bar baz")]
    [InlineData("{ local: \"f*\"; };", "bar baz")]
    [InlineData("V { extern \"C\" { foo; bar }; local: *; };", "foo bar")]
    [InlineData("# a comment\nV { global: foo; # one more\n local: *; };", "foo")]
    [InlineData("V { global: f[a-o]o; local: *; };", "foo")]
    [InlineData("V { local: **; global: f*; };", "foo fob")]
    [InlineData("V { global: foo; global: bar; local: *; };", "foo bar")]
    [InlineData("V { };", "foo fob bar baz")]
    [InlineData("", "foo fob bar baz")]
    public void HidesWhatLldHides(string script, string shown)
    {
        var read = Read(script);
        Assert.Equal(shown, string.Join(' ', ((string[])["foo", "fob", "bar", "baz"]).Where(name => !read.Hides(name))));
    }

    [Fact]
    public void ReadsWhatScriptsHaveInThem()
    {
        // (as GNU ld does, also without spaces)
        var script = Read("/* global: a;\n */V_1.0{global:first;local:*;};\n\"V 2\"\n{\n\t\"second\"; third*;\n} V_1.0;", "{ local: first; third_not; };");
        Assert.Equal(["first", "second"], script.PublicNames);
        Assert.Equal(["fourth", "third_not"], ((string[])["first", "second", "third", "third_not", "fourth"]).Where(script.Hides).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("V {\n global: extern \"C++\" { a::*; };\n};", "0.map:2: extern \"C++\" is not supported: only names of C are known here")]
    [InlineData("V {\n\n a b; };", "0.map:3: ';' is expected in the version script, not 'b'")]
    [InlineData("/*\n*/ V; ", "0.map:2: '{' is expected in the version script, not ';'")]
    [InlineData("V { global: foo };", "0.map:1: ';' is expected in the version script, not '}'")]
    [InlineData("V { extern \"C\" { foo; } };", "0.map:1: ';' is expected in the version script, not '}'")]
    [InlineData("{ local: foo; }; V { bar; };", "0.map:1: a version without a name is the only one of its version script")]
    [InlineData("V { bar; };\n{ local: foo; };", "0.map:2: a version without a name is the only one of its version script")]
    [InlineData("V { : };", "0.map:1: a name is expected in the version script, not ':'")]
    [InlineData("V { a[b; };", "0.map:1: the pattern 'a[b' has a [ without its ]")]
    [InlineData("V { a; }", "0.map: the version script ends in the middle of a version")]
    [InlineData("V { a; /* };", "0.map:1: a comment has no end")]
    [InlineData("V { \"a; };", "0.map:1: a \" has no other")]
    public void SaysWhereItCannotRead(string script, string problem) =>
        Assert.EndsWith(problem, Assert.Throws<ToolchainException>(() => Read(script)).Message);

    [Fact]
    public void SaysThatThereIsNoScript() =>
        Assert.Equal("cannot open none/a.map: No such file or directory", Assert.Throws<ToolchainException>(() => VersionScript.Read(["none/a.map"])).Message);
}
