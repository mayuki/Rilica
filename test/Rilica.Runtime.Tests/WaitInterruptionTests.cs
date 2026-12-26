using System.Diagnostics;

namespace Rilica.Runtime.Tests;

/// <summary>What ends a wait from another thread, on a word of memory and for a time: that none is missed, and none ends another's.</summary>
public unsafe class WaitInterruptionTests
{
    private static readonly TimeSpan s_long = TimeSpan.FromSeconds(30);

    /// <summary>Has a thread wait, and gives it a moment to begin with it.</summary>
    private static (Thread Thread, Func<T> Result) Start<T>(Func<T> wait)
    {
        var result = default(T)!;
        var thread = new Thread(() => result = wait()) { IsBackground = true };
        thread.Start();
        while ((thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
        {
            Thread.Yield();
        }

        return (thread, () => thread.Join(s_long) ? result : throw new TimeoutException("the wait does not end"));
    }

    [Fact]
    public void EndsAWaitOnAWord()
    {
        int word = 1;
        int* address = &word;
        var interruption = new WaitInterruption();
        var other = new WaitInterruption();
        var interrupted = Start(() => AtomicWaiters.Wait32(address, 1, -1, interruption));
        var waiting = Start(() => AtomicWaiters.Wait32(address, 1, -1, other));

        interruption.Request();
        Assert.Equal(AtomicWaiters.Interrupted, interrupted.Result());
        Assert.False(waiting.Thread.Join(20));

        // The one that was interrupted is no waiter any more, whom a notification would be lost on
        Assert.Equal(1, AtomicWaiters.Notify(address, 1));
        Assert.Equal(AtomicWaiters.Woken, waiting.Result());
        Assert.Equal(AtomicWaiters.TimedOut, AtomicWaiters.Wait32(address, 1, 1, interruption));
    }

    [Fact]
    public void EndsASleep()
    {
        var interruption = new WaitInterruption();
        long started = Stopwatch.GetTimestamp();
        var sleep = Start(() => interruption.Sleep(s_long * 2));
        interruption.Request();
        Assert.False(sleep.Result());
        Assert.True(Stopwatch.GetElapsedTime(started) < s_long);

        started = Stopwatch.GetTimestamp();
        Assert.True(interruption.Sleep(TimeSpan.FromMilliseconds(5)));
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(5));
    }

    [Fact]
    public void ARequestBeforeTheWaitEndsItAtOnceAndNoOther()
    {
        int word = 1;
        var interruption = new WaitInterruption();
        interruption.Request();
        interruption.Request();
        Assert.Equal(AtomicWaiters.Interrupted, AtomicWaiters.Wait32(&word, 1, -1, interruption));
        Assert.Equal(AtomicWaiters.TimedOut, AtomicWaiters.Wait32(&word, 1, 1, interruption));

        interruption.Request();
        Assert.False(interruption.Sleep(s_long));
        Assert.True(interruption.Sleep(TimeSpan.Zero));

        // A word that has changed already is no wait: the request is there for the next one
        interruption.Request();
        Assert.Equal(AtomicWaiters.NotEqual, AtomicWaiters.Wait32(&word, 2, -1, interruption));
        Assert.False(interruption.Sleep(s_long));
    }

    /// <summary>A request at any moment of a wait's beginning is seen: one that is missed would wait for ever.</summary>
    [Fact]
    public void NoRequestIsMissed()
    {
        int word = 1;
        int* address = &word;
        var interruption = new WaitInterruption();
        int waits = 0;
        var waiting = Start(() =>
        {
            for (int i = 0; i < 20_000; i++)
            {
                bool isEnded = (i & 1) == 0
                    ? AtomicWaiters.Wait32(address, 1, 30_000_000_000, interruption) == AtomicWaiters.Interrupted
                    : !interruption.Sleep(s_long);
                if (!isEnded)
                {
                    return false;
                }

                Volatile.Write(ref waits, i + 1);
            }

            return true;
        });

        for (int i = 0; i < 20_000; i++)
        {
            interruption.Request();
            var spin = new SpinWait();
            while (Volatile.Read(ref waits) == i && waiting.Thread.IsAlive)
            {
                spin.SpinOnce(-1);
            }
        }

        Assert.True(waiting.Result());
    }
}
