namespace Rilica.Runtime.Tests;

/// <summary>The memory of a thread for variables whose size is known only when a function runs (<see cref="VariableStack"/>).</summary>
public sealed unsafe class VariableStackTests
{
    /// <summary>Runs a test on a thread that has nothing yet.</summary>
    private static void OnNewThread(Action test)
    {
        Exception? thrown = null;
        var thread = new Thread(() =>
        {
            try
            {
                test();
            }
            catch (Exception e)
            {
                thrown = e;
            }
        });
        thread.Start();
        thread.Join();
        Assert.Null(thrown);
    }

    [Fact]
    public void PiecesAreApartAndGivenBackInOrder() => OnNewThread(static () =>
    {
        // The frames of functions that call each other are one below the other. (Each takes two pieces)
        const int Functions = 200;
        var pieces = new List<(long Begin, long Size)>();
        for (int i = 0; i < Functions; i++)
        {
            long frame = 1_000_000 - (i * 100), size = 1 + (i * 397 % 5000), first = VariableStack.Take(frame, frame, size);
            pieces.Add((first, size));
            pieces.Add((VariableStack.Take(frame, first, 3 * size), 3 * size));
        }

        Assert.Equal(2 * Functions, VariableStack.Pieces);
        for (int i = 0; i < pieces.Count; i++)
        {
            Assert.Equal(0, pieces[i].Begin % 64);
            new Span<byte>((void*)pieces[i].Begin, (int)pieces[i].Size).Fill((byte)i);
        }

        for (int i = 0; i < pieces.Count; i++)
        {
            Assert.Equal(-1, new Span<byte>((void*)pieces[i].Begin, (int)pieces[i].Size).IndexOfAnyExcept((byte)i));
        }

        for (int i = Functions - 1; i >= 0; i--)
        {
            VariableStack.GiveBack(1_000_000 - (i * 100));
            Assert.Equal(2 * i, VariableStack.Pieces);
        }
    });

    [Fact]
    public void AFunctionThatIsCalledAgainHasTheSameMemory() => OnNewThread(static () =>
    {
        // (the first area is replaced by one that is large enough, which stays)
        long outer = VariableStack.Take(2000, 2000, 60_000), first = 0;
        for (int i = 0; i < 1000; i++)
        {
            long inner = VariableStack.Take(1000, 1000, 200_000);
            first = i == 0 ? inner : first;
            Assert.Equal(first, inner);
            VariableStack.GiveBack(1000);
        }

        VariableStack.GiveBack(2000);
        Assert.NotEqual(outer, first);
        Assert.Equal(0, VariableStack.Pieces);
    });

    [Fact]
    public void WhatEndedFunctionsHadIsFoundLater() => OnNewThread(static () =>
    {
        long outer = VariableStack.Take(5000, 5000, 100);
        for (int i = 0; i < 100; i++)
        {
            // An exception leaves the function at 1000 each time, and what it called
            long first = VariableStack.Take(1000, 1000, 300);
            VariableStack.Take(1000, first, 900);
            VariableStack.Take(500, 500, 300);
            Assert.Equal(4, VariableStack.Pieces);
        }

        // One that is called at another place goes on, whose frame is above theirs, and then one that is below
        long other = VariableStack.Take(1200, 1200, 100);
        Assert.Equal(2, VariableStack.Pieces);
        VariableStack.Take(400, 400, 100);
        Assert.Equal(3, VariableStack.Pieces);
        VariableStack.Take(1200, other, 100);
        Assert.Equal(3, VariableStack.Pieces);
        VariableStack.GiveBack(5000);
        Assert.Equal(0, VariableStack.Pieces);
        Assert.NotEqual(0, outer);
    });

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    [InlineData(int.MaxValue + 1L)]
    public void MoreThanThereCanBeIsRefused(long size) => OnNewThread(() =>
    {
        Assert.Throws<InsufficientExecutionStackException>(() => VariableStack.Take(1000, 1000, size));
        Assert.Equal(0, VariableStack.Pieces);
        VariableStack.Take(1000, 1000, 100);
        VariableStack.GiveBack(1000);
        Assert.Equal(0, VariableStack.Pieces);
    });

    [Fact]
    public void EachThreadHasItsOwn()
    {
        OnNewThread(static () => VariableStack.Take(1000, 1000, 100));
        OnNewThread(static () => Assert.Equal(0, VariableStack.Pieces));
    }
}
