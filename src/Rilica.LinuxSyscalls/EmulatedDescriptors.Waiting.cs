using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// What waits: an epoll, poll, and a call that has to wait for one socket or pipe.
internal sealed unsafe partial class EmulatedDescriptors
{
    private const short Always = HostKernel.PollError | HostKernel.PollHangUp;

    /// <summary>One descriptor that an epoll watches.</summary>
    /// <param name="key">What the program knows it by.</param>
    private sealed class Watch(Epoll epoll, OpenFile file, object key)
    {
        private const uint OneShot = 1u << 30, EdgeTriggered = 1u << 31;

        public Epoll Epoll { get; } = epoll;
        public OpenFile File { get; } = file;
        public object Key { get; } = key;

        /// <summary>What the program asks for, and how.</summary>
        public uint Events { get; set; }
        public long Data { get; set; }

        /// <summary>
        /// Whether what the file has is enough for the one who waits, who may need more than what makes it ready, or null
        /// where that is so whenever it is.
        /// </summary>
        public Func<bool>? IsEnough { get; init; }

        /// <summary>What there is to be told of: an error and an end are always.</summary>
        public short Asked => (short)(Events | (ushort)Always);
        public bool TellsOnce => (Events & OneShot) != 0;

        /// <summary>Whether it is told of when something comes, and not as long as it is there.</summary>
        public bool TellsOfChanges => (Events & EdgeTriggered) != 0;

        /// <summary>What was told of, where that is not to be told again.</summary>
        public short Told { get; set; }

        /// <summary>Whether it was told of, and is not watched until the program says so.</summary>
        public bool IsIdle { get; set; }

        /// <summary>Whether it is not watched any more.</summary>
        public bool IsOver { get; set; }

        /// <summary>
        /// Whether the system says that it has something, and that is nothing that the program asks for or has not been told:
        /// that the other side sends no more, as a rule. It would end each wait at once, and is looked at now and then.
        /// </summary>
        public bool IsNoisy { get; set; }

        /// <summary>What is to be told of when a file has <paramref name="found"/>: 0 for nothing.</summary>
        public short NewsOf(short found)
        {
            int news = File.Expand(found) & Asked;
            return (short)((TellsOfChanges && (news & ~Told) == 0) || ((news & Always) == 0 && IsEnough?.Invoke() == false) ? 0 : news);
        }
    }

    private sealed class Epoll(EmulatedDescriptors owner) : OpenFile(owner, SystemKind.Epoll)
    {
        private readonly Dictionary<object, Watch> _watchesByKey = new(ReferenceEqualityComparer.Instance);

        /// <summary>The threads that wait in it.</summary>
        public List<Waiter> Waiters { get; } = [];

        public List<Watch> Watched { get; } = [];

        /// <summary>Which of them is looked at first, so that each is told of where there is no room for all.</summary>
        public int First { get; set; }

        /// <summary>Has all look again who wait in it, or in one that watches it.</summary>
        public void Wake()
        {
            foreach (var waiter in Waiters)
            {
                Owner.Wake(waiter);
            }

            Changed(HostKernel.PollInput);
        }

        public Watch Add(OpenFile file, object key, uint events, long data, Func<bool>? isEnough = null)
        {
            var watch = new Watch(this, file, key) { Events = events, Data = data, IsOver = file.IsClosed, IsEnough = isEnough };
            Watched.Add(watch);
            _watchesByKey.Add(key, watch);
            if (!watch.IsOver)
            {
                file.Watches.Add(watch);
            }

            return watch;
        }

        /// <summary>Watches one no more, whose file knows.</summary>
        public void Forget(Watch watch)
        {
            // (who waits for it alone is to see that it is over)
            _watchesByKey.Remove(watch.Key);
            if (!IsOfOneWait)
            {
                Watched.Remove(watch);
            }

            Wake();
        }

        /// <summary>Whether it is there for one wait only, and is none of the program's.</summary>
        public bool IsOfOneWait { get; init; }

        /// <summary>How many epolls there are one in another, from this one on, or a large number if one is <paramref name="other"/>.</summary>
        private int DepthWith(Epoll other)
        {
            const int TooDeep = 100;
            int depth = 0;
            foreach (var watch in Watched)
            {
                if (watch.File is Epoll inner)
                {
                    depth = Math.Max(depth, inner == other ? TooDeep : inner.DepthWith(other));
                }
            }

            return depth + 1;
        }

        private int Height()
        {
            int height = 0;
            foreach (var watch in Watches)
            {
                height = Math.Max(height, watch.Epoll.Height());
            }

            return height + 1;
        }

        public override long ChangeWatched(int operation, object key, HostDescriptor? watched, int standard, uint events, long data)
        {
            const int Add = 1, Remove = 2, Modify = 3, Deepest = 5;
            lock (Lock)
            {
                var file = Owner.FileOf(watched, standard);
                if (file == this)
                {
                    return -(long)LinuxErrno.Invalid;
                }

                _watchesByKey.TryGetValue(key, out var watch);
                switch (operation)
                {
                    case Add when watch is not null:
                        return -(long)LinuxErrno.Exists;
                    case Add when file is Epoll inner && inner.DepthWith(this) + Height() > Deepest:
                        return -(long)LinuxErrno.TooManyLinks;
                    case Add:
                        this.Add(file, key, events, data);
                        break;

                    case Remove or Modify when watch is null:
                        return -(long)LinuxErrno.NoEntry;
                    case Remove:
                        watch.IsOver = true;
                        file.Watches.Remove(watch);
                        Forget(watch);
                        break;
                    case Modify:
                        (watch.Events, watch.Data, watch.Told, watch.IsIdle) = (events, data, 0, false);
                        break;

                    default:
                        return -(long)LinuxErrno.Invalid;
                }

                Wake();
                return 0;
            }
        }

        public override long WaitForEvents(byte* events, int maximum, int milliseconds)
        {
            const int DataAt = 8, Size = 16;
            var found = new List<(Watch Watch, short Found)>();
            long result = Owner.Wait(this, found, maximum, milliseconds < 0 ? null : TimeSpan.FromMilliseconds(milliseconds));
            foreach (var (watch, news) in found)
            {
                *(uint*)events = (ushort)news;
                *(long*)(events + DataAt) = watch.Data;
                events += Size;
            }

            return result;
        }

        protected override void End()
        {
            foreach (var watch in Watched)
            {
                watch.IsOver = true;
                watch.File.Watches.Remove(watch);
            }

            Watched.Clear();
            _watchesByKey.Clear();
        }

        // (what those have that it watches is looked at for all at once: Gather and Take)
        public override short Look() => 0;

        public override short Expand(short found) => (short)((ushort)found | ((found & HostKernel.PollInput) != 0 ? HostKernel.PollNormalInput : 0));

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers) => -(long)LinuxErrno.Invalid;

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) => -(long)LinuxErrno.Invalid;
    }

    // ---- One wait ----

    /// <summary>What one thread waits with.</summary>
    private sealed class Waiter
    {
        /// <summary>That another thread has changed something, for a wait that asks the system nothing.</summary>
        public ManualResetEventSlim Event { get; } = new();

        /// <summary>The same for one that does: a byte that is sent to the one ends a wait for the other.</summary>
        public SafeHandle? Waits { get; set; }
        public SafeHandle? Wakes { get; set; }

        public void Close()
        {
            Waits?.Dispose();
            Wakes?.Dispose();
        }

        public bool IsWoken { get; set; }

        /// <summary>Wakes the thread from outside of the descriptors.</summary>
        public Action? WakeUp { get; set; }

        /// <summary>Whether the thread is in the system's call, or is about to be.</summary>
        public bool IsInSystem { get; set; }

        /// <summary>Whether it waits for something of which nobody says when it has changed (<see cref="OpenFile.TellsWhenAsked"/>).</summary>
        public bool LooksAgain { get; set; }

        /// <summary>The number of this look at what is watched, which no other has.</summary>
        public long Look { get; set; }

        /// <summary>All that is watched, with what the epolls among them watch after each.</summary>
        public List<Probe> Probes { get; } = [];

        /// <summary>What the system is asked.</summary>
        public List<HostKernel.PollEntry> Quiet { get; } = [];

        /// <summary>The same for those that are noisy (<see cref="Watch.IsNoisy"/>).</summary>
        public List<HostKernel.PollEntry> Noisy { get; } = [];
    }

    /// <summary>One look at what an epoll watches.</summary>
    /// <param name="Outer">Where the epoll is among the others whose watch this is, or -1 for the one that is waited in.</param>
    /// <param name="Entry">Where it is among what the system is asked, or -1 where it is not.</param>
    /// <param name="Asked">What the system is asked for this one, and maybe more for others in the same entry.</param>
    private record struct Probe(Watch Watch, int Outer, int Entry, bool IsNoisy, short Asked)
    {
        /// <summary>What is found that is to be told.</summary>
        public short News { get; set; }

        /// <summary>Whether something that this epoll watches is.</summary>
        public bool HasInner { get; set; }
    }

    /// <summary>How long nobody looks at what is noisy, or tells only when it is asked.</summary>
    private static readonly TimeSpan s_noisePause = TimeSpan.FromMilliseconds(10);

    /// <summary>Those that no thread uses now.</summary>
    private readonly Stack<Waiter> _waiters = [];

    private long _lastLook;

    private bool _isDisposed;

    public override void Dispose()
    {
        lock (_lock)
        {
            // (a thread that still waits closes its own when it is done)
            _isDisposed = true;
            while (_waiters.TryPop(out var waiter))
            {
                waiter.Close();
            }
        }
    }

    private void Wake(Waiter waiter)
    {
        if (waiter.IsWoken)
        {
            return;
        }

        waiter.IsWoken = true;
        waiter.Event.Set();
        if (waiter is { IsInSystem: true, Wakes: { } wakes })
        {
            byte any = 0;
            var buffer = new HostKernel.Buffer(&any, 1);
            var message = new HostKernel.Message { Buffers = &buffer, BufferCount = 1 };
            sockets!.Send(wakes, ref message, 0);
        }
    }

    /// <summary>
    /// Waits until something that an epoll watches has what the program asks for, and tells of it: how many there are, or 0
    /// when the time is over.
    /// </summary>
    /// <param name="maximum">The most that are told of.</param>
    /// <param name="time">How long, or null for a wait without an end.</param>
    private long Wait(Epoll epoll, List<(Watch Watch, short Found)> found, int maximum, TimeSpan? time)
    {
        var deadline = new Deadline(time);
        Waiter? waiter;
        lock (_lock)
        {
            if (!_waiters.TryPop(out waiter))
            {
                waiter = new();
            }

            epoll.Waiters.Add(waiter);
        }

        // (a signal for the thread ends the wait as something else does that another thread has done)
        waiter.WakeUp ??= () =>
        {
            lock (_lock)
            {
                Wake(waiter);
            }
        };
        SystemWait.WokenBy(waiter.WakeUp);
        try
        {
            while (true)
            {
                var left = deadline.Left;
                bool isLast = left == TimeSpan.Zero;
                lock (_lock)
                {
                    waiter.IsWoken = false;
                    waiter.Event.Reset();
                    waiter.Probes.Clear();
                    waiter.Quiet.Clear();
                    waiter.Noisy.Clear();
                    waiter.LooksAgain = false;
                    waiter.Look = ++_lastLook;
                    if (Gather(waiter, epoll, -1))
                    {
                        left = TimeSpan.Zero;
                    }
                    else if (waiter.LooksAgain && (left is null || left > s_noisePause))
                    {
                        left = s_noisePause;
                    }

                    waiter.IsInSystem = left != TimeSpan.Zero && waiter.Quiet.Count + waiter.Noisy.Count > 0;
                }

                // (asked after the waiter is as one that nobody has woken, so that no signal is missed)
                bool isInterrupted = !isLast && !SystemWait.GoesOn;
                left = isInterrupted ? TimeSpan.Zero : left;
                if (waiter.Quiet.Count + waiter.Noisy.Count > 0)
                {
                    AskSystem(waiter, left);
                }
                else if (left != TimeSpan.Zero)
                {
                    waiter.Event.Wait(left ?? Timeout.InfiniteTimeSpan);
                }

                lock (_lock)
                {
                    waiter.IsInSystem = false;
                    Take(waiter, epoll, found, maximum);
                    if (found.Count > 0 || isLast)
                    {
                        SystemWait.EndsWithNextWait |= isInterrupted;
                        return found.Count;
                    }

                    if (isInterrupted)
                    {
                        return -(long)LinuxErrno.Interrupted;
                    }
                }
            }
        }
        finally
        {
            SystemWait.WokenBy(null);
            lock (_lock)
            {
                epoll.Waiters.Remove(waiter);
                waiter.Probes.Clear();
                if (_isDisposed)
                {
                    waiter.Close();
                }
                else
                {
                    _waiters.Push(waiter);
                }
            }
        }
    }

    /// <summary>Lists all that is to be looked at, and says whether some of it has something, as far as that is known here.</summary>
    private static bool Gather(Waiter waiter, Epoll epoll, int outer)
    {
        bool hasNews = false;
        int count = epoll.Watched.Count;
        for (int i = 0, at = epoll.First; i < count; i++)
        {
            at = at < count ? at : 0;
            var watch = epoll.Watched[at++];
            if (watch.IsIdle)
            {
                continue;
            }

            int number = watch.IsOver ? -1 : watch.File.SystemNumber, entry = -1;
            bool isNoisy = number >= 0 && watch.IsNoisy;
            short asked = 0;
            if (number >= 0 && AskedOf(watch) is { } wanted)
            {
                asked = wanted;
                entry = Ask(waiter, watch.File, number, asked, isNoisy);
            }

            int place = waiter.Probes.Count;
            waiter.Probes.Add(new(watch, outer, entry, isNoisy, asked));
            if (watch.File is Epoll inner)
            {
                hasNews |= Gather(waiter, inner, place);
            }
            else if (number < 0)
            {
                hasNews |= watch.IsOver || watch.NewsOf(watch.File.Look()) != 0;
                waiter.LooksAgain |= !watch.IsOver && watch.File.TellsWhenAsked;
            }
        }

        return hasNews;
    }

    /// <summary>Adds to what the system is asked, and says where: the one entry of a file that several watch.</summary>
    private static int Ask(Waiter waiter, OpenFile file, int number, short asked, bool isNoisy)
    {
        var entries = isNoisy ? waiter.Noisy : waiter.Quiet;
        var (look, entry) = isNoisy ? file.Noisy : file.Quiet;
        if (look == waiter.Look)
        {
            CollectionsMarshal.AsSpan(entries)[entry].Asked |= asked;
            return entry;
        }

        entry = entries.Count;
        entries.Add(new() { Descriptor = number, Asked = asked });
        if (isNoisy)
        {
            file.Noisy = (waiter.Look, entry);
        }
        else
        {
            file.Quiet = (waiter.Look, entry);
        }

        return entry;
    }

    /// <summary>What the system is asked for one, or null where nothing can come any more that would be told.</summary>
    private static short? AskedOf(Watch watch)
    {
        const int Input = HostKernel.PollInput | HostKernel.PollNormalInput;
        const int Output = HostKernel.PollOutput | HostKernel.PollNormalOutput | HostKernel.PollBandOutput;
        int told = watch.TellsOfChanges && watch.File.IsUsedHereAlone ? watch.Told : 0, asked = watch.Asked & ~told;
        return (told & Always) != 0 ? null
            : (short)(((asked & Input) != 0 ? HostKernel.PollInput : 0) | ((asked & Output) != 0 ? HostKernel.PollOutput : 0)
                | (asked & (HostKernel.PollPriority | SystemSockets.PollEnd)));
    }

    /// <summary>Has the system look at its sockets, and wait for them if there is time.</summary>
    private void AskSystem(Waiter waiter, TimeSpan? time)
    {
        var deadline = new Deadline(time);
        int count = waiter.Quiet.Count;
        bool waits = time != TimeSpan.Zero, isShort = false;
        if (waits)
        {
            if (waiter.Waits is null && sockets!.OpenWakeUp(out var end, out var other) >= 0)
            {
                (waiter.Waits, waiter.Wakes) = (end, other);
                lock (_lock)
                {
                    // (who has changed something meanwhile could not say so)
                    time = waiter.IsWoken ? TimeSpan.Zero : time;
                }
            }

            isShort = (waiter.Noisy.Count > 0 || waiter.Waits is null) && (time is null || time > s_noisePause);
            time = isShort ? s_noisePause : time;
            if (waiter.Waits is not null)
            {
                waiter.Quiet.Add(new() { Descriptor = (int)waiter.Waits.DangerousGetHandle(), Asked = HostKernel.PollInput });
            }
        }

        var quiet = CollectionsMarshal.AsSpan(waiter.Quiet);
        long result = quiet.IsEmpty ? 0 : sockets!.Poll(quiet, time);
        if (result < 0)
        {
            // One was closed as it was asked for, say: the next look does not ask for it
            foreach (ref var entry in quiet)
            {
                entry.Found = 0;
            }

            if (waits)
            {
                waiter.Event.Wait(isShort || time is null || time > s_noisePause ? s_noisePause : time.Value);
            }
        }
        else if (waits)
        {
            if (quiet.Length > count && quiet[^1].Found != 0)
            {
                byte* any = stackalloc byte[64];
                var buffer = new HostKernel.Buffer(any, 64);
                var message = new HostKernel.Message { Buffers = &buffer, BufferCount = 1 };
                sockets!.Receive(waiter.Waits!, ref message, 0);
            }
            else if (result == 0 && !isShort && deadline.Left is not { TotalMilliseconds: < 1 })
            {
                // It was ended by one, and none has anything: by one that is asked only for its end, and has something else
                lock (_lock)
                {
                    foreach (ref readonly var probe in CollectionsMarshal.AsSpan(waiter.Probes))
                    {
                        probe.Watch.IsNoisy |= probe is { Entry: >= 0, IsNoisy: false } && (quiet[probe.Entry].Asked & HostKernel.PollInput) == 0;
                    }
                }
            }
        }

        if (waiter.Noisy.Count > 0)
        {
            sockets!.Poll(CollectionsMarshal.AsSpan(waiter.Noisy), TimeSpan.Zero);
        }
    }

    /// <summary>Looks at all that was gathered, and takes what the program is told of.</summary>
    private void Take(Waiter waiter, Epoll epoll, List<(Watch Watch, short Found)> taken, int maximum)
    {
        // (from the last on: what an epoll has is known when all that it watches is)
        var probes = CollectionsMarshal.AsSpan(waiter.Probes);
        for (int i = probes.Length - 1; i >= 0; i--)
        {
            ref var probe = ref probes[i];
            var watch = probe.Watch;
            if (watch.IsOver)
            {
                probe.News = watch.Epoll.IsOfOneWait ? HostKernel.PollInvalid : (short)0;
                continue;
            }

            if (watch.IsIdle)
            {
                continue;
            }

            // (without what was asked for another, which would make this one noisy)
            short seen = probe.Entry < 0 ? (short)0
                : (short)(CollectionsMarshal.AsSpan(probe.IsNoisy ? waiter.Noisy : waiter.Quiet)[probe.Entry].Found
                    & (probe.Asked | Always | HostKernel.PollInvalid));
            short found = probe.Entry >= 0 ? watch.File.Find(seen)
                : watch.File is Epoll ? probe.HasInner ? HostKernel.PollInput : (short)0
                : watch.File.SystemNumber < 0 ? watch.File.Look() : (short)0;
            if (watch.TellsOfChanges && (probe.Entry < 0 || !watch.File.IsUsedHereAlone))
            {
                watch.Told &= watch.File.Expand(found);
            }

            probe.News = watch.NewsOf(found);
            if (probe.News != 0 && probe.Entry >= 0 && watch.TellsOfChanges && watch.Told != 0)
            {
                // It is told of with all that it has, some of which the system was not asked
                watch.Told = 0;
                var whole = new HostKernel.PollEntry { Descriptor = watch.File.SystemNumber, Asked = AskedOf(watch)!.Value };
                if (whole.Descriptor >= 0 && sockets!.Poll(new Span<HostKernel.PollEntry>(ref whole), TimeSpan.Zero) > 0)
                {
                    probe.News = watch.NewsOf(watch.File.Find((short)(whole.Found | seen)));
                }
            }

            if (probe.News != 0 && probe.Outer >= 0)
            {
                probes[probe.Outer].HasInner = true;
            }

            if (probe.Entry >= 0)
            {
                watch.IsNoisy = seen != 0 ? probe.News == 0 : watch.IsNoisy && !probe.IsNoisy;
            }
        }

        foreach (ref readonly var probe in probes)
        {
            if (probe.Outer >= 0 || probe.News == 0)
            {
                continue;
            }

            if (taken.Count == maximum)
            {
                // The next time begins with the first that there was no room for
                epoll.First = Math.Max(epoll.Watched.IndexOf(probe.Watch), 0);
                break;
            }

            var watch = probe.Watch;
            taken.Add((watch, probe.News));
            watch.Told = probe.News;
            watch.IsIdle = watch.TellsOnce;
        }
    }

    // ---- What a call waits for ----

    public override long Poll(Span<HostKernel.PollEntry> entries, ReadOnlySpan<HostDescriptor?> descriptors, TimeSpan? time)
    {
        var epoll = new Epoll(this) { IsOfOneWait = true };
        lock (_lock)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i].Found = 0;
                if (descriptors[i] is not null || entries[i].Descriptor >= 0)
                {
                    epoll.Add(FileOf(descriptors[i], entries[i].Descriptor), new object(), (ushort)entries[i].Asked, i);
                }
            }
        }

        var found = new List<(Watch Watch, short Found)>();
        long result;
        try
        {
            result = Wait(epoll, found, int.MaxValue, time);
        }
        finally
        {
            epoll.Close();
        }

        foreach (var (watch, news) in found)
        {
            entries[(int)watch.Data].Found = news;
        }

        return result;
    }

    /// <summary>Waits until a file has some of what is asked, or an error: <see cref="LinuxErrno.Again"/> when the time is over.</summary>
    /// <param name="isEnough">Whether that is enough for the one who asks, with the lock, where a file that has some may have too little.</param>
    private LinuxErrno WaitFor(OpenFile file, short asked, TimeSpan? time, Func<bool>? isEnough = null)
    {
        if (SystemWait.EndsWithNextWait)
        {
            return LinuxErrno.Interrupted;
        }

        var epoll = new Epoll(this) { IsOfOneWait = true };
        lock (_lock)
        {
            epoll.Add(file, epoll, (ushort)asked, 0, isEnough);
        }

        var found = new List<(Watch Watch, short Found)>();
        try
        {
            long result = Wait(epoll, found, 1, time);
            return result < 0 ? (LinuxErrno)(-result)
                : result == 0 ? LinuxErrno.Again
                : (found[0].Found & HostKernel.PollInvalid) != 0 ? LinuxErrno.BadDescriptor : LinuxErrno.None;
        }
        finally
        {
            epoll.Close();
        }
    }
}
