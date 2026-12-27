using System.Text;

namespace Rilica.Runtime.Tests;

/// <summary>A console of Windows, which has text of UTF-16, as the stream of bytes that a terminal is to a program.</summary>
public sealed class ConsoleStreamTests
{
    private readonly StringBuilder _shown = new();

    [Fact]
    public void ShowsWhatIsWrittenAsText()
    {
        Output().Write("あ 😀\r\n\u001b[1mb"u8);
        Assert.Equal("あ 😀\r\n\u001b[1mb", _shown.ToString());
    }

    [Fact]
    public void ACharacterMayComeInPieces()
    {
        // (a C library writes when its buffer is full, wherever in a character that is)
        var output = Output();
        foreach (byte b in "aあ😀b"u8.ToArray())
        {
            output.Write([b]);
        }

        Assert.Equal("aあ😀b", _shown.ToString());
    }

    [Fact]
    public void ShowsWhatIsNoTextAsThat()
    {
        Output().Write([(byte)'a', 0xff, (byte)'b']);
        Assert.Equal("a\uFFFDb", _shown.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100_000)]
    public void ShowsAllOfALongText(int atOnce)
    {
        string text = string.Concat(Enumerable.Range(0, 5000).Select(static i => $"{i}あ😀"));
        Output(atOnce).Write(Encoding.UTF8.GetBytes(text));
        Assert.Equal(text, _shown.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1000)]
    public void ReadsLinesAsATerminalGivesThem(int atOnce) =>
        Assert.Equal("あ😀\nb\n\nc\n", Read(Input("あ😀\r\n", "b\r\n", "\r\n", "c\r\n"), atOnce));

    [Fact]
    public void ALineMayComeInPieces()
    {
        // The console gives no more than there is room for, and parts a line anywhere
        Assert.Equal("あ😀\nb\nc", Read(Input("あ\ud83d", "\ude00\r", "\nb\r", "\nc"), 1000));
    }

    [Fact]
    public void GivesALineBeforeItAsksForTheNext()
    {
        int asked = 0;
        var input = new ConsoleStream(characters =>
        {
            asked++;
            "ab\r\n".CopyTo(characters);
            return 4;
        }, null);
        Assert.Equal(2, input.Read(new byte[2]));
        Assert.Equal(1, input.Read(new byte[2]));
        Assert.Equal(1, asked);
        Assert.Equal(2, input.Read(new byte[2]));
        Assert.Equal(2, asked);
    }

    [Fact]
    public void ControlZAtTheBeginningOfALineIsTheEnd()
    {
        var input = Input("a\u001a\r\n", "\u001a\r\n", "b\r\n");
        Assert.Equal("a\u001a\n", Read(input, 1000));

        // (as with a terminal's Ctrl+D, what is typed after it is there for whoever asks again)
        Assert.Equal("b\n", Read(input, 1000));
    }

    [Fact]
    public void KnowsWhatIsLeftOfALine()
    {
        // What was typed is there without the console, and the end of a line that was too long for one read is with it
        var input = Input("ab", "c\r\n");
        Assert.Equal((false, false), (input.HasTyped, input.IsInLine));
        Assert.Equal(1, input.Read(new byte[1]));
        Assert.Equal((true, true), (input.HasTyped, input.IsInLine));
        Assert.Equal(1, input.Read(new byte[1]));
        Assert.Equal((false, true), (input.HasTyped, input.IsInLine));
        Assert.Equal(2, input.Read(new byte[2]));
        Assert.Equal((false, false), (input.HasTyped, input.IsInLine));
    }

    private ConsoleStream Output(int atOnce = 1000) => new(null, characters =>
    {
        int count = Math.Min(atOnce, characters.Length);
        _shown.Append(characters[..count]);
        return count;
    });

    private static ConsoleStream Input(params string[] typed)
    {
        var left = new Queue<string>(typed);
        return new(characters =>
        {
            if (!left.TryDequeue(out string? next))
            {
                return 0;
            }

            next.CopyTo(characters);
            return next.Length;
        }, null);
    }

    private static string Read(ConsoleStream input, int atOnce)
    {
        var bytes = new List<byte>();
        byte[] buffer = new byte[atOnce];
        for (int count; (count = input.Read(buffer)) > 0;)
        {
            bytes.AddRange(buffer.AsSpan(0, count));
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }
}
