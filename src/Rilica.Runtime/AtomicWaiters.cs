namespace Rilica.Runtime;

/// <summary>
/// Waiting for a word of memory to change, and waking who waits: what a futex is to a kernel. Waiters of an address
/// are kept in one of a fixed number of buckets, each a lock and a list.
/// </summary>
public static unsafe class AtomicWaiters
{
    public const int Woken = 0, NotEqual = 1, TimedOut = 2;

    private sealed class Waiter
    {
        public nint Address;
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
    public static int Wait32(int* address, int expected, long timeoutNanoseconds)
    {
        var bucket = BucketOf(address);
        var waiter = new Waiter { Address = (nint)address };
        lock (bucket)
        {
            // The word is read under the bucket's lock, which a notification takes too: none is lost in between
            if (Volatile.Read(ref *address) != expected)
            {
                return NotEqual;
            }

            bucket.Waiters.Add(waiter);
            long deadline = timeoutNanoseconds < 0 ? long.MaxValue : Environment.TickCount64 + Math.Max(1, timeoutNanoseconds / 1_000_000);
            while (!waiter.IsWoken)
            {
                long remaining = deadline - Environment.TickCount64;
                if (timeoutNanoseconds >= 0 && remaining <= 0)
                {
                    bucket.Waiters.Remove(waiter);
                    return TimedOut;
                }

                Monitor.Wait(bucket, timeoutNanoseconds < 0 ? Timeout.Infinite : (int)Math.Min(remaining, int.MaxValue));
            }

            return Woken;
        }
    }

    /// <summary>Wakes up to a number of the waiters of an address.</summary>
    public static int Notify(void* address, int count)
    {
        var bucket = BucketOf(address);
        int woken = 0;
        lock (bucket)
        {
            for (int i = 0; i < bucket.Waiters.Count && (uint)woken < (uint)count; i++)
            {
                if (bucket.Waiters[i].Address == (nint)address)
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
