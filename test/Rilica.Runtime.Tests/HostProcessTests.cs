namespace Rilica.Runtime.Tests;

/// <summary>What the hosts of programs take from the process that they are in.</summary>
public sealed class HostProcessTests
{
    [Fact]
    public void ATextIsUtf8AndAZero()
    {
        Assert.Equal([0], HostProcess.BytesOf(""));
        Assert.Equal("text あ 😀\0"u8.ToArray(), HostProcess.BytesOf("text あ 😀"));
    }

    [Fact]
    public void AByteThatWasNoTextIsThatByteAgain()
    {
        // (half of a pair that is no such byte is what .NET makes of it)
        Assert.Equal([(byte)'a', 0xff, .. "😀"u8, 0x80, .. "\uFFFD"u8, (byte)'b', 0], HostProcess.BytesOf("a\udcff😀\udc80\ud800b"));
    }

    [Fact]
    public void ArgumentsThatAreTextStayAsTheyAre()
    {
        string[] arguments = ["a", "あ", "\uFFFD"];

        // (the last is none of this process's, whatever .NET had for it)
        Assert.Equal(arguments, HostProcess.ArgumentsOf(arguments));
    }
}
