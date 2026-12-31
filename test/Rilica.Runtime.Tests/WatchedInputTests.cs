using System.Runtime.InteropServices;

namespace Rilica.Runtime.Tests;

/// <summary>Whether a standard input has something, where only Windows can be asked for it.</summary>
public sealed class WatchedInputTests
{
    private static ConsoleInput.Event Key(char character, bool isDown = true) =>
        new() { Kind = ConsoleInput.Event.Key, IsDown = isDown ? 1 : 0, Character = character };

    [Fact]
    public void AConsoleHasALineWhenEnterHasEndedIt()
    {
        const ushort Focus = 16;
        ConsoleInput.Event[] typed = [new() { Kind = Focus, IsDown = 1, Character = '\r' }, Key('q'), Key('q', isDown: false), Key('\r', isDown: false)];
        Assert.False(ConsoleInput.IsEnough([], givesLines: true));
        Assert.False(ConsoleInput.IsEnough(typed, givesLines: true));
        Assert.True(ConsoleInput.IsEnough([.. typed, Key('\r')], givesLines: true));
    }

    [Fact]
    public void AConsoleThatDoesNotGiveLinesHasEachCharacter()
    {
        // (a key such as Shift has none)
        Assert.False(ConsoleInput.IsEnough([Key('\0'), Key('q', isDown: false)], givesLines: false));
        Assert.True(ConsoleInput.IsEnough([Key('\0'), Key('q')], givesLines: false));
    }

    /// <summary>A key types what it does on a terminal.</summary>
    [Theory]
    [InlineData(0x41, 'a', 0, "61")]
    [InlineData(0x43, '\x3', 8, "3")]
    [InlineData(0x10, '\0', 0x10, null)]       // Shift
    [InlineData(0x26, '\0', 0, null)]          // an arrow, by which a console that was not told to type sequences types nothing
    [InlineData(8, '\b', 0, "7f")]             // Backspace
    [InlineData(8, '\x7f', 8, "8")]            // and with Ctrl
    [InlineData(0x48, '\b', 8, "8")]           // Ctrl+H
    [InlineData(0x20, '\0', 8, "0")]           // Ctrl+Space
    [InlineData(0x32, '\0', 8, "0")]           // Ctrl+2
    [InlineData(0x32, '\0', 9, null)]          // AltGr+2, where that has no character
    [InlineData(0, '\x1b', 0, "1b")]           // one of a sequence
    public void AKeyTypesWhatItDoesOnATerminal(int key, char character, int state, string? typed)
    {
        var down = Key(character) with { VirtualKey = (ushort)key, State = (uint)state };
        Assert.Equal(typed, ConsoleInput.CharacterOf(down, out int count) is { } one ? $"{(int)one:x}" : null);
        Assert.Equal(1, count);
        Assert.Null(ConsoleInput.CharacterOf(down with { IsDown = 0 }, out _));

        ConsoleInput.CharacterOf(down with { Count = 3 }, out count);
        Assert.Equal(3, count);
    }

    [Fact]
    public void ACharacterThatNoKeyHasIsThereOnceAltGoesUp()
    {
        const ushort Alt = 0x12;
        Assert.Null(ConsoleInput.CharacterOf(Key('\0') with { VirtualKey = Alt }, out _));
        Assert.Equal('\ud83d', ConsoleInput.CharacterOf(Key('\ud83d', isDown: false) with { VirtualKey = Alt }, out _));
        Assert.Null(ConsoleInput.CharacterOf(new() { Kind = 16, IsDown = 1, Character = 'x' }, out _));
    }

    [Fact]
    public void AnEventIsAsWindowsHasIt()
    {
        Assert.Equal(20, Marshal.SizeOf<ConsoleInput.Event>());
        var key = MemoryMarshal.Read<ConsoleInput.Event>([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0x0d, 0, 0x1c, 0, 0x0d, 0, 0, 0, 0, 0]);
        Assert.Equal((ConsoleInput.Event.Key, 1, '\r'), (key.Kind, key.IsDown, key.Character));
    }

    [Fact]
    public async Task HasNothingWhileAnotherThreadReadsIt()
    {
        // (Windows would not answer until the read is over)
        using SemaphoreSlim isReading = new(0), comes = new(0);
        int asked = 0;
        var input = new WatchedInputStream(new Waiting(isReading, comes), () => ++asked > 0 ? InputState.Something : InputState.End);
        Assert.Equal(InputState.Something, input.State);

        var read = Task.Factory.StartNew(
            () => input.Read(new byte[1]), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await isReading.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(InputState.Nothing, input.State);
        Assert.Equal(1, asked);

        comes.Release();
        Assert.Equal(1, await read);
        Assert.Equal(InputState.Something, input.State);
    }

    private sealed class Waiting(SemaphoreSlim isReading, SemaphoreSlim comes) : MemoryStream
    {
        public override int Read(Span<byte> buffer)
        {
            isReading.Release();
            comes.Wait();
            return 1;
        }
    }
}
