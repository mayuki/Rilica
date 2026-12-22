namespace Rulidot.Runtime.Execution;

/// <summary>A trap of compiled code.</summary>
public sealed class WasmTrapException : Exception
{
    public WasmTrapException(string message)
        : base(message)
    {
    }

    public WasmTrapException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The helpers of Rulidot's runtime that code compiled for its host calls: the traps and the waits, which are the host's to see.</summary>
public static unsafe class WasmOps
{
    public static Exception Unreachable() => new WasmTrapException("unreachable executed");

    public static Exception IndirectCallTrap64(long index, nint table, int size)
    {
        if ((ulong)index >= (ulong)size)
        {
            return new WasmTrapException($"undefined element (table index {(ulong)index} out of bounds)");
        }

        return *(nint*)(table + (index << FunctionTable.EntryShift)) == 0
            ? new WasmTrapException($"uninitialized element {index}")
            : new WasmTrapException("indirect call type mismatch");
    }

    private static readonly Lock s_lock = new();
    private static readonly Dictionary<nint, List<ManualResetEventSlim>> s_waiters = [];

    /// <summary>Waits while a word is what is expected: 0 woken, 1 the word was something else, 2 timed out (nanoseconds; negative: none).</summary>
    public static int AtomicWait32(byte* p, int expected, long timeout)
    {
        var woken = new ManualResetEventSlim();
        lock (s_lock)
        {
            if (Volatile.Read(ref *(int*)p) != expected)
            {
                return 1;
            }

            if (!s_waiters.TryGetValue((nint)p, out var waiters))
            {
                s_waiters[(nint)p] = waiters = [];
            }

            waiters.Add(woken);
        }

        if (woken.Wait(timeout < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromTicks(timeout / 100)))
        {
            return 0;
        }

        lock (s_lock)
        {
            // (woken between the timeout and here: woken)
            return s_waiters.TryGetValue((nint)p, out var waiters) && waiters.Remove(woken) ? 2 : 0;
        }
    }

    /// <summary>Wakes up to <paramref name="count"/> of those that wait on a word, and returns how many.</summary>
    public static int AtomicNotify(byte* p, int count)
    {
        int woken = 0;
        lock (s_lock)
        {
            if (s_waiters.TryGetValue((nint)p, out var waiters))
            {
                while (waiters.Count > 0 && (uint)woken < (uint)count)
                {
                    waiters[0].Set();
                    waiters.RemoveAt(0);
                    woken++;
                }
            }
        }

        return woken;
    }
}
