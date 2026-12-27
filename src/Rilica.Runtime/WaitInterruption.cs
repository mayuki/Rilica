using System.Diagnostics;

namespace Rilica.Runtime;

/// <summary>
/// What a thread's waits can be ended by from another thread, as a signal ends them on Linux: a wait on a word of memory
/// (<see cref="AtomicWaiters"/>), one for a time to pass, and whatever else the thread waits in. A request that comes
/// while the thread does not wait ends its next wait at once.
/// </summary>
/// <param name="wake">Ends what the thread waits in that is none of the two, if it does.</param>
internal sealed unsafe class WaitInterruption(Action? wake = null)
{
    private bool _isRequested, _isAsleep;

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

        wake?.Invoke();
    }

    /// <summary>Has the thread's next wait end, by the thread itself, which is in none.</summary>
    internal void Note() => Volatile.Write(ref _isRequested, true);

    /// <summary>Whether a request was made that the thread has not seen yet.</summary>
    internal bool IsRequested => Volatile.Read(ref _isRequested);

    /// <summary>Whether the thread waits just now, for a word or for a time to pass.</summary>
    internal bool IsWaiting => Volatile.Read(ref _isAsleep) || Volatile.Read(ref _address) != 0;

    /// <summary>Whether a request was made, which is done with then.</summary>
    internal bool Take() => IsRequested && Interlocked.Exchange(ref _isRequested, false);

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

                Volatile.Write(ref _isAsleep, true);
                Monitor.Wait(this, (int)Math.Min(Math.Ceiling(left.TotalMilliseconds), int.MaxValue));
                Volatile.Write(ref _isAsleep, false);
            }

            return false;
        }
    }
}
