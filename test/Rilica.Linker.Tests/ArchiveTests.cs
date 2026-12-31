using System.Text;

namespace Rilica.Linker.Tests;

public class ArchiveTests
{
    private static byte[] ArchiveOf(params (string Header, string Content)[] members)
    {
        var archive = new StringBuilder("!<arch>\n");
        foreach (var (name, content) in members)
        {
            archive.Append($"{name,-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{content.Length,-10}`\n").Append(content);
            if (content.Length % 2 != 0)
            {
                archive.Append('\n');
            }
        }

        return Encoding.Latin1.GetBytes(archive.ToString());
    }

    private static (string, string)[] Read(byte[] archive) =>
        [.. Archive.Read(archive, "lib.a").Select(member => (member.Name, Encoding.Latin1.GetString(member.Data.Span)))];

    [Fact]
    public void ReadsWhatLlvmsAndGnusArchiversWrite() => Assert.Equal(
        [("a.o", "abc"), ("a_rather_long_name.o", "defgh")],
        Read(ArchiveOf(("/", "\0\0\0\0"), ("//", "a_rather_long_name.o/\n"), ("a.o/", "abc"), ("/0", "defgh"))));

    /// <summary>The archiver of macOS keeps a name that is long, or has a space, at the beginning of the member.</summary>
    [Fact]
    public void ReadsWhatTheArchiverOfMacOsWrites() => Assert.Equal(
        [("a.o", "abc"), ("a_rather_long_name.o", "defgh"), ("sp ace.o", "x")],
        Read(ArchiveOf(("a.o", "abc"), ("#1/24", "a_rather_long_name.o\0\0\0\0defgh"), ("#1/8", "sp ace.ox"))));

    /// <summary>Its table of symbols is no member, whatever it is sorted by and however wide its offsets are.</summary>
    [Theory]
    [InlineData("__.SYMDEF", "\0\0\0\0")]
    [InlineData("__.SYMDEF SORTED", "\0\0\0\0")]
    [InlineData("#1/12", "__.SYMDEF\0\0\0\0\0\0\0")]
    [InlineData("#1/20", "__.SYMDEF SORTED\0\0\0\0\0\0\0\0")]
    [InlineData("#1/20", "__.SYMDEF_64 SORTED\0\0\0\0\0")]
    public void LeavesOutTheTableOfSymbolsOfMacOs(string name, string content) =>
        Assert.Equal([("a.o", "abc")], Read(ArchiveOf((name, content), ("a.o", "abc"))));

    [Theory]
    [InlineData("#1/9", "abc")]
    [InlineData("#1/x", "abc")]
    public void ANameThatIsNotInItsMemberIsAnError(string name, string content)
    {
        var error = Assert.Throws<LinkException>(() => Read(ArchiveOf((name, content))));
        Assert.Equal("lib.a: a member's name is damaged at offset 8", error.Message);
    }

    [Fact]
    public void AnArchiveThatEndsTooEarlyIsAnError()
    {
        byte[] archive = ArchiveOf(("a.o/", "abc"), ("b.o/", "defgh"));
        Assert.Equal("lib.a: the archive ends within the member at offset 72", Assert.Throws<LinkException>(() => Read(archive[..^3])).Message);

        archive[8 + 48] = (byte)'x';
        Assert.Equal("lib.a: a member's header is damaged at offset 8", Assert.Throws<LinkException>(() => Read(archive)).Message);
    }

    [Theory]
    [InlineData("/9")]
    [InlineData("/0x")]
    public void ANameThatIsNotInTheTableOfNamesIsAnError(string name)
    {
        var error = Assert.Throws<LinkException>(() => Read(ArchiveOf(("//", "long.o/\n"), (name, "abc"))));
        Assert.Equal("lib.a: a member's name is outside the table of names", error.Message);
    }
}
