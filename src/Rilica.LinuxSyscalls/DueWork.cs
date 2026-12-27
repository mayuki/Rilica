using System.Diagnostics;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Does things when their time has come, on a thread of its own, which begins with the first of them and then waits for
/// others. (A timer of .NET's runs what is due on the threads of its pool, where a program that computes on all of them
/// would keep it waiting.)
/// </summary>
internal sealed class DueWork
{
    /// <summary>That of all hosts.</summary>
    public static DueWork Shared { get; } = new();

    private sealed record Item(object Key, long Due, Func<TimeSpan?> Do);

    private readonly List<Item> _items = [];
    private bool _hasThread;

    /// <summary>Has something done after a time, in place of what was to be done for the same key.</summary>
    /// <param name="work">What is to be done: it says after what time it is to be done again, or null.</param>
    public void Set(object key, TimeSpan after, Func<TimeSpan?> work)
    {
        lock (_items)
        {
            _items.RemoveAll(item => item.Key == key);
            _items.Add(new(key, DueAfter(after), work));
            if (!_hasThread)
            {
                new Thread(Run) { IsBackground = true, Name = "Rilica signals" }.UnsafeStart();
                _hasThread = true;
            }

            Monitor.Pulse(_items);
        }
    }

    public void Cancel(object key)
    {
        lock (_items)
        {
            _items.RemoveAll(item => item.Key == key);
        }
    }

    private static long DueAfter(TimeSpan time) => Stopwatch.GetTimestamp() + (long)Math.Min(time.TotalSeconds * Stopwatch.Frequency, long.MaxValue / 2);

    private void Run()
    {
        while (true)
        {
            DoNext();
        }
    }

    // (methods of their own, so that nothing of what was done last is held while the thread waits)
    private void DoNext()
    {
        var item = WaitForNext();
        if (item.Do() is not { } again)
        {
            return;
        }

        lock (_items)
        {
            // (unless something else was set for the key meanwhile)
            if (!_items.Exists(other => other.Key == item.Key))
            {
                _items.Add(item with { Due = DueAfter(again) });
            }
        }
    }

    private Item WaitForNext()
    {
        lock (_items)
        {
            while (true)
            {
                // (whole milliseconds, and no less than are left: nothing is done before its time)
                var next = _items.MinBy(static item => item.Due);
                double left = next is null ? int.MaxValue : Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next.Due).TotalMilliseconds;
                if (next is not null && left <= 0)
                {
                    _items.Remove(next);
                    return next;
                }

                Monitor.Wait(_items, (int)Math.Min(Math.Ceiling(left), int.MaxValue));
            }
        }
    }
}

/// <summary>A timer of a program that measures the time as it passes (<c>ITIMER_REAL</c>): it goes off once, or again and again.</summary>
/// <param name="goOff">What it does then, on another thread than the program's.</param>
internal sealed class IntervalTimer(Action goOff)
{
    // By the system's own clock, 0 for a timer that is not set
    private long _due, _interval;

    public bool IsSet
    {
        get
        {
            lock (this)
            {
                return _due != 0;
            }
        }
    }

    /// <summary>How long it is until it goes off, and then from each time to the next.</summary>
    public (TimeSpan Left, TimeSpan Interval) Time
    {
        get
        {
            lock (this)
            {
                // (one that is about to go off is set, which a time of 0 would deny)
                return _due == 0
                    ? default
                    : (TimeSpan.FromTicks(Math.Max(Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), _due).Ticks, TimeSpan.TicksPerMicrosecond)),
                        Stopwatch.GetElapsedTime(0, _interval));
            }
        }
    }

    /// <summary>Sets it: once this is done it does not go off by what was set before.</summary>
    /// <param name="first">After how long, or zero for a timer that does nothing any more.</param>
    /// <returns>What it was set to before, as <see cref="Time"/>.</returns>
    public (TimeSpan Left, TimeSpan Interval) Set(TimeSpan first, TimeSpan interval)
    {
        lock (this)
        {
            var before = Time;
            _interval = TicksOf(interval);
            _due = first == TimeSpan.Zero ? 0 : Stopwatch.GetTimestamp() + TicksOf(first);
            if (_due == 0)
            {
                DueWork.Shared.Cancel(this);
            }
            else
            {
                DueWork.Shared.Set(this, first, GoOff);
            }

            return before;
        }
    }

    private static long TicksOf(TimeSpan time) => (long)Math.Min(Math.Ceiling(time.TotalSeconds * Stopwatch.Frequency), long.MaxValue / 4);

    private TimeSpan? GoOff()
    {
        lock (this)
        {
            long now = Stopwatch.GetTimestamp();
            if (_due == 0 || now < _due)
            {
                // It was set anew while this was on its way
                return _due == 0 ? null : Stopwatch.GetElapsedTime(now, _due);
            }

            // (the times that have passed meanwhile are one with this one, as the signals of a kind are that wait)
            _due = _interval == 0 ? 0 : _due + ((now - _due) / _interval + 1) * _interval;
            goOff();
            return _due == 0 ? null : TimeSpan.FromTicks(Math.Max(Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), _due).Ticks, 0));
        }
    }
}
