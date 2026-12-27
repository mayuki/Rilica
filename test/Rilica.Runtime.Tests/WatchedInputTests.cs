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
