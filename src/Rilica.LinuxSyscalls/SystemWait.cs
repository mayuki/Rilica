using System.Diagnostics;
using System.Runtime.InteropServices;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What another thread ends by that a thread waits in a call of the system's, or of the host's own descriptors. The
/// thread says that it goes into one (<see cref="Enter"/>); a call that ends with <c>EINTR</c> then is made again as long
/// as nothing says otherwise (<see cref="GoesOn"/>).
/// </summary>
internal abstract class SystemWait
{
    private const int Outside = 0, Inside = 1, Held = 2;

    [ThreadStatic]
    private static SystemWait? t_current;

    // Whether the thread is in a call. It does not leave while another holds this to have it woken: it could end then, and
    // what wakes it would come later, in a call that has nothing to do with this
    private int _state;
    private bool _wasWoken;
    private bool _endsWithNextWait;

    /// <summary>The thread as the system knows it, and .NET's number of the one that this is of.</summary>
    private nint _thread;
    private int _number;

    /// <summary>What wakes the thread where it does not wait in the system.</summary>
    private Action? _wake;

    protected SystemWait() => Waits = new WaitInterruption(Wake);

    /// <summary>What the thread's other waits are ended by, and where it is asked for that any of them ends.</summary>
    public WaitInterruption Waits { get; }

    /// <summary>Whether the thread waits just now, in the system or elsewhere, and can be woken.</summary>
    public bool IsWaiting => (Volatile.Read(ref _state) != Outside || Waits.IsWaiting) && !IsOutOfReach;

    /// <summary>
    /// Whether the thread is in code of others that may wait, out of which nothing brings it before that returns: a stream that
    /// the caller has set.
    /// </summary>
    public bool IsOutOfReach
    {
        get => Volatile.Read(ref field);
        set
        {
            Volatile.Write(ref field, value);
            Interlocked.MemoryBarrier();
        }
    }

    /// <summary>
    /// Asked on the thread itself when a wait has been interrupted: whether it is to end, or to go on for the rest of its time.
    /// </summary>
    public abstract bool EndsWait();

    /// <summary>
    /// Waits for word of a signal that has interrupted the call without this having been told of it yet, where a call that is made
    /// again before that would only give the signal once more: whether there was one to wait for.
    /// </summary>
    protected virtual bool AwaitSignal() => false;

    /// <summary>Whether the call that this thread is in goes on, which something has interrupted.</summary>
    public static bool GoesOn
    {
        get
        {
            if (t_current is not { } current)
            {
                return true;
            }

            // (who asks this in a loop looks at the error of its call after that, and locks of .NET's have errors of their own)
            int error = Marshal.GetLastPInvokeError();
            bool goesOn = !(current.Waits.Take() || (current.AwaitSignal() && current.Waits.Take())) || !current.EndsWait();
            Marshal.SetLastPInvokeError(error);
            return goesOn;
        }
    }

    /// <summary>
    /// Looks for what the call that this thread makes next is to end for (<see cref="GoesOn"/>). What has come by now ends it
    /// only if it waits, as on Linux: what can be done at once is done, and no program expects that a pipe with room for its
    /// bytes takes none. Whether there is a wait is known when the call is made, so the thread is woken from it a little later.
    /// </summary>
    public static void LookBeforeCall()
    {
        if (GoesOn || t_current is not { } current)
        {
            return;
        }

        current.Waits.Note();
        if (current._thread != 0)
        {
            current.WakeAfter(TimeSpan.FromMilliseconds(1));
        }
    }

    /// <summary>
    /// Whether the call that this thread is in is to end where it has to wait once more: a wait of it was to end
    /// (<see cref="GoesOn"/>) and had come to something just then, which was not enough, or which another thread took.
    /// </summary>
    public static bool EndsWithNextWait
    {
        get => t_current is { _endsWithNextWait: true };
        set => t_current?._endsWithNextWait = value;
    }

    /// <summary>
    /// Says how this thread is woken from now on where it does not wait in the system, or that it is as any other
    /// (null). After that it looks at <see cref="GoesOn"/> before it waits.
    /// </summary>
    public static void WokenBy(Action? wake)
    {
        if (t_current is { } current)
        {
            Interlocked.Exchange(ref current._wake, wake);
        }
    }

    /// <summary>
    /// Says that the thread goes into a call that may wait, and with the end of the scope that it is back. What the call is
    /// to end for is looked at after this. (Where two threads use a program that is for one, the second one's waits are
    /// ended by nothing.)
    /// </summary>
    public Scope Enter()
    {
        // Nobody wakes the thread before it is known which one it is. Most often that is so from the time before
        int number = Environment.CurrentManagedThreadId;
        bool isKnown = _number == number;
        if (Interlocked.CompareExchange(ref _state, isKnown ? Inside : Held, Outside) != Outside)
        {
            return default;
        }

        t_current = this;
        _endsWithNextWait = false;
        if (!isKnown)
        {
            (_thread, _number) = (HostKernel.CurrentThread, number);
            Interlocked.Exchange(ref _state, Inside);
        }

        return new(this);
    }

    /// <summary>The time in which a thread is in a call that may wait.</summary>
    public readonly struct Scope(SystemWait wait) : IDisposable
    {
        public void Dispose() => wait?.Leave();
    }

    private void Leave()
    {
        var spin = new SpinWait();
        while (Interlocked.CompareExchange(ref _state, Outside, Inside) != Inside)
        {
            spin.SpinOnce();
        }

        t_current = null;
        if (_wasWoken)
        {
            _wasWoken = false;
            HostKernel.TakeInterruptions();
        }
    }

    /// <summary>
    /// Brings the thread back from where it waits. What the system does for that ends the call that the thread is in, and
    /// is nothing where it is not in it yet: it is done again until the thread has seen it.
    /// </summary>
    private void Wake()
    {
        if (Volatile.Read(ref _wake) is { } wake)
        {
            wake();
            return;
        }

        // (a thread that asks this for itself has yet to make the call)
        if (t_current != this)
        {
            if (!WakeFromSystem())
            {
                return;
            }

            // (it takes some microseconds, as a rule)
            const int Patience = 100;
            long begun = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (IsAsleep && Stopwatch.GetElapsedTime(begun).TotalMicroseconds < Patience)
            {
                spin.SpinOnce(sleep1Threshold: -1);
            }
        }

        if (IsAsleep)
        {
            WakeAfter(TimeSpan.FromMilliseconds(1));
        }
    }

    /// <summary>Wakes the thread after a time, and then again and again, if it is asleep by then.</summary>
    private void WakeAfter(TimeSpan pause) => DueWork.Shared.Set(this, pause, () =>
    {
        pause = TimeSpan.FromMilliseconds(Math.Min(pause.TotalMilliseconds * 2, 10));
        return WakeFromSystem() ? pause : null;
    });

    /// <summary>Whether the thread is in a call, and has not seen that it is to end.</summary>
    private bool IsAsleep => Volatile.Read(ref _state) != Outside && Waits.IsRequested;

    /// <summary>Has the system wake the thread: false where there is nothing to be done for that.</summary>
    private bool WakeFromSystem()
    {
        if (IsOutOfReach)
        {
            // (it looks when it is back)
            return false;
        }

        if (_thread == 0 || !Waits.IsRequested || Interlocked.CompareExchange(ref _state, Held, Inside) != Inside)
        {
            // (where another thread is at it, it is to be seen whether that has done it)
            return _thread != 0 && IsAsleep;
        }

        bool isSent = HostKernel.TryInterrupt(_thread);
        _wasWoken |= isSent;
        Volatile.Write(ref _state, Inside);
        return isSent;
    }
}
