using System.Diagnostics;

namespace Rilica.Runtime.Tests;

public unsafe class AtomicWaitersTests
{
    /// <summary>
    /// A wait that nothing ends is no shorter than its time, by a clock finer than the ticks that a system ends its
    /// waits at (on Windows, of 15.6 ms).
    /// </summary>
    [Fact]
    public void AWaitIsNoShorterThanItsTime()
    {
        int word = 1;
        foreach (long nanoseconds in (long[])[0, 1, 900_000, 1_500_000, 7_000_001, 16_000_000, 31_999_999, 40_000_000])
        {
            for (int i = 0; i < 5; i++)
            {
                // (the wait begins at another part of a tick each time, and not where the last one ended)
                long before = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(before) < TimeSpan.FromMilliseconds(i * 3))
                {
                    Thread.SpinWait(50);
                }

                long started = Stopwatch.GetTimestamp();
                Assert.Equal(AtomicWaiters.TimedOut, AtomicWaiters.Wait32(&word, 1, nanoseconds));
                Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromTicks(nanoseconds / 100), $"{nanoseconds} ns: {Stopwatch.GetElapsedTime(started)}");
            }
        }
    }

    [Fact]
    public void AWaitForAnotherValueIsNone()
    {
        int word = 1;
        Assert.Equal(AtomicWaiters.NotEqual, AtomicWaiters.Wait32(&word, 2, -1));
    }
}
