using System.Diagnostics;

namespace Rilica.Runtime;

/// <summary>
/// What a thread's waits can be ended by from another thread, as a signal ends them on Linux: a wait on a word of memory
/// (<see cref="AtomicWaiters"/>), and one for a time to pass. A request that comes while the thread does not wait ends
/// its next wait at once.
/// </summary>
internal sealed unsafe class WaitInterruption
{
    private bool _isRequested;

    // The word that the thread waits on, or 0
    private nint _address;

    /// <summary>Ends the thread's wait, or its next one.</summary>
    public void Request()
    {
        Volatile.Write(ref _isRequested, true);

        // The thread says where it waits, and then looks whether it is to. Here it is the other way round, so that one
        // of the two sees the other; and it looks under the lock that the pulse takes, so that it is not missed
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _address) is var address and not 0)
        {
            AtomicWaiters.LookAgain((void*)address);
        }

        lock (this)
        {
            Monitor.PulseAll(this);
        }
    }

    /// <summary>Whether a request was made, which is done with then.</summary>
    internal bool Take() => Volatile.Read(ref _isRequested) && Interlocked.Exchange(ref _isRequested, false);

    /// <summary>Says which word the thread is going to wait on, or that it does no longer (null).</summary>
    internal void WaitAt(void* address)
    {
        Volatile.Write(ref _address, (nint)address);
        Interlocked.MemoryBarrier();
    }

    /// <summary>Has the thread wait for a time to pass: false when it was interrupted.</summary>
    public bool Sleep(TimeSpan time)
    {
        long started = Stopwatch.GetTimestamp();
        lock (this)
        {
            while (!Take())
            {
                // (as with a word: the system may end a wait too early)
                var left = time - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero)
                {
                    return true;
                }

                Monitor.Wait(this, (int)Math.Min(Math.Ceiling(left.TotalMilliseconds), int.MaxValue));
            }

            return false;
        }
    }
}
