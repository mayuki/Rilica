using System.Diagnostics;

namespace Rilica.Runtime;

/// <summary>
/// Waiting for a word of memory to change, and waking who waits: what a futex is to a kernel. Waiters of an address
/// are kept in one of a fixed number of buckets, each a lock and a list.
/// </summary>
public static unsafe class AtomicWaiters
{
    public const int Woken = 0, NotEqual = 1, TimedOut = 2;

    /// <summary>Another thread ended the wait (<see cref="WaitInterruption"/>).</summary>
    internal const int Interrupted = 3;

    private sealed class Waiter
    {
        public nint Address;
        public uint Bits;
        public bool IsWoken;
    }

    private sealed class Bucket
    {
        public readonly List<Waiter> Waiters = [];
    }

    private static readonly Bucket[] s_buckets = CreateBuckets();

    private static Bucket[] CreateBuckets()
    {
        var buckets = new Bucket[256];
        for (int i = 0; i < buckets.Length; i++)
        {
            buckets[i] = new Bucket();
        }

        return buckets;
    }

    private static Bucket BucketOf(void* address) => s_buckets[(int)(((nuint)address >> 2) * 0x9E3779B1u >> 24) & 255];

    /// <summary>Waits while the word at an address holds the expected value. A negative timeout waits forever.</summary>
    public static int Wait32(int* address, int expected, long timeoutNanoseconds) => Wait32(address, expected, timeoutNanoseconds, null);

    /// <inheritdoc cref="Wait32(int*, int, long)"/>
    /// <param name="interruption">What ends the wait but a notification and the time, or null.</param>
    /// <param name="bits">What the wait is for: only a notification for one of these ends it.</param>
    internal static int Wait32(int* address, int expected, long timeoutNanoseconds, WaitInterruption? interruption, uint bits = uint.MaxValue)
    {
        interruption?.WaitAt(address);
        int result = WaitUntilWoken(address, expected, timeoutNanoseconds, interruption, bits);
        interruption?.WaitAt(null);
        return result;
    }

    private static int WaitUntilWoken(int* address, int expected, long timeoutNanoseconds, WaitInterruption? interruption, uint bits)
    {
        var bucket = BucketOf(address);
        var waiter = new Waiter { Address = (nint)address, Bits = bits };
        lock (bucket)
        {
            // The word is read under the bucket's lock, which a notification takes too: none is lost in between
            if (Volatile.Read(ref *address) != expected)
            {
                return NotEqual;
            }

            bucket.Waiters.Add(waiter);
            long started = Stopwatch.GetTimestamp();
            while (!waiter.IsWoken)
            {
                if (interruption?.Take() == true)
                {
                    bucket.Waiters.Remove(waiter);
                    return Interrupted;
                }

                int milliseconds = Timeout.Infinite;
                if (timeoutNanoseconds >= 0)
                {
                    // (The time is up when a clock says so, and not when the system ends the wait: Windows counts it in
                    // ticks of 15.6 ms, and may end it by a part of one too early)
                    double remaining = timeoutNanoseconds / 1e6 - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (remaining <= 0)
                    {
                        bucket.Waiters.Remove(waiter);
                        return TimedOut;
                    }

                    milliseconds = (int)Math.Min(Math.Ceiling(remaining), int.MaxValue);
                }

                Monitor.Wait(bucket, milliseconds);
            }

            return Woken;
        }
    }

    /// <summary>Has all that wait at an address look whether they still are to.</summary>
    internal static void LookAgain(void* address)
    {
        var bucket = BucketOf(address);
        lock (bucket)
        {
            Monitor.PulseAll(bucket);
        }
    }

    /// <summary>Wakes up to a number of the waiters of an address.</summary>
    public static int Notify(void* address, int count) => Notify(address, count, uint.MaxValue);

    /// <inheritdoc cref="Notify(void*, int)"/>
    /// <param name="bits">What it is for: it wakes those that wait for one of these.</param>
    internal static int Notify(void* address, int count, uint bits)
    {
        var bucket = BucketOf(address);
        int woken = 0;
        lock (bucket)
        {
            for (int i = 0; i < bucket.Waiters.Count && (uint)woken < (uint)count; i++)
            {
                if (bucket.Waiters[i].Address == (nint)address && (bucket.Waiters[i].Bits & bits) != 0)
                {
                    bucket.Waiters[i].IsWoken = true;
                    bucket.Waiters.RemoveAt(i--);
                    woken++;
                }
            }

            if (woken > 0)
            {
                Monitor.PulseAll(bucket);
            }
        }

        return woken;
    }
}
