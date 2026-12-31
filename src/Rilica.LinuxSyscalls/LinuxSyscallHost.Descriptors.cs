using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// What a program has that is no file, a socket, a pipe, a counter (eventfd), an epoll or a terminal, and the calls
// that wait for descriptors (poll, select, epoll_wait). The calls of sockets alone are in LinuxSyscallHost.Sockets.cs.
public sealed partial class LinuxSyscallHost
{
    private const long OpenNonBlocking = 0x800;

    /// <summary>
    /// Makes those of a program, and waits for them: they are the operating system's own where it is Linux, and are made
    /// here elsewhere.
    /// </summary>
    internal HostDescriptors SystemDescriptors
    {
        get;
        set
        {
            // (those of a program that has started this one have them already)
            value.StandardInput ??= field.StandardInput;
            value.Console ??= field.Console;
            field = value;
        }
    } = HostKernel.HasDescriptors ? new KernelDescriptors() : new EmulatedDescriptors(SystemSockets.OfThisSystem);

    /// <summary>
    /// A descriptor of what is no file. Each of the program's numbers has one of its own, also where several are of one
    /// thing (<c>dup</c>).
    /// </summary>
    /// <remarks>The host's lock is not held while one is used: such a call may wait for what another thread does.</remarks>
    /// <param name="name">What the program called a socket, which is one for all descriptors of it.</param>
    /// <param name="signals">What signals it is for, where the program reads those from it (<c>signalfd</c>).</param>
    private sealed class SystemDescriptor(HostDescriptor underlying, SocketName? name = null, SignalQueue? signals = null) : Descriptor
    {
        public HostDescriptor Underlying { get; } = underlying;
        public SystemKind Kind => Underlying.Kind;
        public SocketName Name { get; } = name ?? new();
        public SignalQueue? Signals => signals;

        public override void Dispose()
        {
            // (the queue has a descriptor of the same, and an epoll is told of the last one's end by the one that it watches)
            Signals?.Remove();
            Underlying.Close();
        }
    }

    private SystemDescriptor? GetSystemDescriptor(long descriptor)
    {
        lock (_lock)
        {
            return Get(descriptor) as SystemDescriptor;
        }
    }

    /// <summary>What a descriptor is of, for a call that then keeps no other thread from the host, or null where it is of nothing.</summary>
    private Descriptor? Find(long descriptor)
    {
        lock (_lock)
        {
            return Get(descriptor);
        }
    }

    /// <summary>Gives the program a number for what has been made for it.</summary>
    /// <param name="flags">Those that all calls have which make a descriptor (<c>O_CLOEXEC</c>).</param>
    private long Allocate(HostDescriptor made, long flags, SocketName? name = null)
    {
        lock (_lock)
        {
            return Allocate(new SystemDescriptor(made, name), (flags & OpenCloseOnExecute) != 0);
        }
    }

    /// <summary>Gives the program two numbers, and writes them where it says.</summary>
    private long AllocatePair(HostDescriptor first, HostDescriptor second, long flags, long numbers)
    {
        // (the program's pointer comes first, so that nothing is left where it is a wrong one)
        var written = _memory.GetWritableSpan(numbers, 2 * sizeof(int));
        lock (_lock)
        {
            bool closeOnExecute = (flags & OpenCloseOnExecute) != 0;
            long one = Allocate(new SystemDescriptor(first), closeOnExecute), other = Allocate(new SystemDescriptor(second), closeOnExecute);
            if (other < 0)
            {
                if (one >= 0)
                {
                    Close(one);
                }

                return other;
            }

            BinaryPrimitives.WriteInt32LittleEndian(written, (int)one);
            BinaryPrimitives.WriteInt32LittleEndian(written[sizeof(int)..], (int)other);
        }

        return 0;
    }

    private long MakeCounter(long value, long flags)
    {
        const long Semaphore = 1;
        if ((flags & ~(Semaphore | OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long result = SystemDescriptors.CreateCounter((uint)value, (int)(flags & ~OpenCloseOnExecute), out var counter);
        return result < 0 ? result : Allocate(counter!, flags);
    }

    private long MakePipe(long ends, long flags)
    {
        if ((flags & ~(OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        _ = _memory.GetWritableSpan(ends, 2 * sizeof(int));
        long result = SystemDescriptors.CreatePipe((flags & OpenNonBlocking) != 0, out var read, out var write);
        return result < 0 ? result : AllocatePair(read!, write!, flags, ends);
    }

    // ---- Reading and writing ----

    /// <summary>
    /// Reads from a standard stream, which may wait for whoever types it: only other threads that read the same stream do
    /// so meanwhile, and are told to come again (<c>EAGAIN</c>) if the program asked not to wait. What has come is given at
    /// once: no buffer is waited for when one before it has something.
    /// </summary>
    private unsafe long Read(StreamDescriptor standard, ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        if (!standard.CanRead)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (standard.Channel is { } channel)
        {
            return channel.Read(buffers, mayWait: !standard.IsNonBlocking);
        }

        if (standard.IsConsole)
        {
            // (the others that are of it wait or not, each as the program has said)
            var console = SystemDescriptors.FindConsole(standard.Number);
            console.SetNonBlocking(standard.IsNonBlocking);
            return ReadConsole(console, buffers);
        }

        var impatient = standard.Impatient;
        bool mayWait = !standard.IsOfTheSystem || !standard.IsNonBlocking || impatient is not null;
        long total = 0;

        // (threads that wait for the system's own descriptor do so there, each for itself)
        bool isAlone = !mayWait || standard.Handle is null;
        if (isAlone && mayWait)
        {
            Monitor.Enter(standard);
        }
        else if (isAlone && !Monitor.TryEnter(standard))
        {
            return Error(LinuxErrno.Again);
        }

        var thread = CurrentSignals;
        var wait = thread.Enter();
        TerminalUse? use = null;
        try
        {
            // (it looks for a signal of the terminal's only after a call that was ended by one)
            SystemWait.LookBeforeCall();
            use = TerminalOf(standard) is { } terminal ? new TerminalUse(this, thread, terminal, SignalSet.ReadsInBackground) : null;
            if (standard.Handle is { } handle)
            {
                // One call for all buffers: a second one might take what comes after the line, which may be the end of the input
                return EmulatedDescriptors.SizeOf(buffers) == 0 ? 0
                    : !mayWait && !IsReadable(standard.Number) ? Error(LinuxErrno.Again)
                    : HostKernel.Read(impatient ?? handle, buffers);
            }

            foreach (var buffer in buffers)
            {
                if (buffer.Length == 0)
                {
                    continue;
                }

                if (!mayWait && !IsReadable(standard.Number))
                {
                    return total == 0 ? Error(LinuxErrno.Again) : total;
                }

                long done = Read(standard, buffer);
                if (done < 0)
                {
                    return total == 0 ? done : total;
                }

                total += done;
                if (done < (int)buffer.Length)
                {
                    break;
                }

                // (of a stream that the caller has set nothing tells whether it has more)
                mayWait = !standard.IsOfTheSystem;
            }

            return total;
        }
        finally
        {
            use?.Dispose();
            wait.Dispose();
            if (isAlone)
            {
                Monitor.Exit(standard);
            }

            if (standard.IsOfTheSystem)
            {
                SystemDescriptors.HasReadStandardInput();
            }
        }
    }

    private unsafe long Read(StreamDescriptor standard, HostKernel.Buffer buffer)
    {
        // Nothing brings a thread back that reads a stream. One that has handlers to call reads when there is something
        if (standard.IsOfTheSystem && _hasHandlers)
        {
            var entry = new HostKernel.PollEntry { Descriptor = standard.Number, Asked = HostKernel.PollInput };
            long result = SystemDescriptors.Poll(new Span<HostKernel.PollEntry>(ref entry), [null], null);
            if (result < 0)
            {
                return result;
            }
        }

        // (a signal that comes now, or has just been left to this thread, is for the others)
        var thread = CurrentSignals;
        thread.IsOutOfReach = true;
        try
        {
            LeaveToOthers(thread, ~thread.Mask);
            return standard.Stream.Read(new Span<byte>(buffer.Start, (int)buffer.Length));
        }
        finally
        {
            thread.IsOutOfReach = false;
        }
    }

    /// <summary>
    /// Reads from the console of Windows. That reads a line by itself where it may, since it has more keys to correct one; but nothing
    /// brings a thread back from there, so one that has handlers to call does without that.
    /// </summary>
    private long ReadConsole(HostDescriptor console, ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        var thread = CurrentSignals;
        using var wait = thread.Enter();
        SystemWait.LookBeforeCall();
        if (!_hasHandlers)
        {
            thread.IsOutOfReach = true;
            try
            {
                LeaveToOthers(thread, ~thread.Mask);
                if (console.ReadLine(buffers) is { } done)
                {
                    return done;
                }
            }
            finally
            {
                thread.IsOutOfReach = false;
            }
        }

        return console.Read(buffers);
    }

    /// <summary>Reads or writes what may wait for another thread or for the other end.</summary>
    private long Transfer(SystemDescriptor open, ReadOnlySpan<HostKernel.Buffer> buffers, bool write)
    {
        if (!write && ConsoleOf(open) is { } console)
        {
            return ReadConsole(console, buffers);
        }

        var thread = CurrentSignals;
        using var wait = thread.Enter();
        SystemWait.LookBeforeCall();
        using var use = TerminalOf(open) is { } terminal
            ? new TerminalUse(this, thread, terminal, write ? SignalSet.WritesInBackground : SignalSet.ReadsInBackground) : null;
        return write ? open.Underlying.Write(buffers) : open.Underlying.Read(buffers);
    }

    /// <summary>The most buffers that one call takes (<c>IOV_MAX</c>).</summary>
    private const int MaximumBuffers = 1024;

    /// <summary>Reads a list of buffers (<c>struct iovec</c>): where they are for the system.</summary>
    /// <param name="areWritten">Whether what a descriptor has is written there.</param>
    /// <param name="mayBeCut">
    /// Whether they may end before the first place that the program may not access. What goes out of them as one message does
    /// so as a whole or not at all.
    /// </param>
    private unsafe void ReadBuffers(long vectors, Span<HostKernel.Buffer> buffers, bool areWritten, bool mayBeCut)
    {
        long left = MaximumTransfer;
        for (int i = 0; i < buffers.Length; i++)
        {
            long address = _memory.ReadInt64(vectors + i * 16L), length = _memory.ReadInt64(vectors + i * 16L + 8);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            int size = (int)Math.Min(length, left);
            int accessible = mayBeCut ? _memory.CountAccessible(address, size, areWritten, mayBeNone: left < MaximumTransfer) : size;
            buffers[i] = new(_memory.PointerTo(address, accessible, areWritten), (nuint)accessible);
            left = accessible < size ? 0 : left - size;
        }
    }

    // ---- What one is ----

    /// <summary>The requests (<c>ioctl</c>) that a descriptor of the system's own is asked, with the size of what each points at.</summary>
    private unsafe long Control(SystemDescriptor open, long request, long argument)
    {
        switch ((uint)request)
        {
            // FIONBIO, FIONREAD, TIOCOUTQ and SIOCATMARK
            // (the first is told whether to wait, and the others answer)
            case 0x5421 or 0x541b or 0x5411 or 0x8905:
                return open.Underlying.Control((uint)request, _memory.PointerTo(argument, sizeof(int), writes: (uint)request != 0x5421));

            // Those of an interface of the network (struct ifreq), which any socket can be asked for: its name, flags,
            // addresses, MTU and number
            case 0x8910 or 0x8913 or 0x8915 or 0x8919 or 0x891b or 0x8921 or 0x8927 or 0x8933:
                return HasNetwork ? open.Underlying.Control((uint)request, _memory.PointerTo(argument, 40, writes: true)) : RefuseNetwork();

            default:
                return Error(LinuxErrno.NotTerminal);
        }
    }

    private long StatSystemDescriptor(SystemDescriptor open, long buffer)
    {
        long result = open.Underlying.GetStatus(out var status);
        if (result == 0)
        {
            WriteStat(buffer, in status);
        }

        return result;
    }

    // ---- Waiting ----

    /// <summary>What a file answers that is asked whether it can be read or written: it never has to wait.</summary>
    private const short AlwaysReady =
        HostKernel.PollInput | HostKernel.PollNormalInput | HostKernel.PollOutput | HostKernel.PollNormalOutput;

    /// <summary>The longest that the system is asked to wait: a time that is longer has no end.</summary>
    private static readonly Int128 s_longestWait = (Int128)int.MaxValue * NanosecondsPerSecond;

    private long Poll(long entries, long count, long time, long mask, long maskSize)
    {
        if (count is < 0 or > MaximumDescriptors)
        {
            return Error(LinuxErrno.Invalid);
        }

        Int128? wait = null;
        if (time != 0 && (wait = ReadTime(time)) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        var asked = MemoryMarshal.Cast<byte, HostKernel.PollEntry>(_memory.GetWritableSpan(entries, (int)count * Unsafe.SizeOf<HostKernel.PollEntry>()));
        return WaitForDescriptors(asked, wait, mask, maskSize);
    }

    /// <summary>
    /// The three sets of <c>select</c>, a bit for each descriptor, as entries of <c>poll</c>: what each stands for is as
    /// Linux has it.
    /// </summary>
    private long Select(long count, long readable, long writable, long exceptional, long time, long signals)
    {
        const short Input = HostKernel.PollInput | HostKernel.PollNormalInput | HostKernel.PollBandInput;
        const short Output = HostKernel.PollOutput | HostKernel.PollNormalOutput | HostKernel.PollBandOutput;
        if (count < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        Int128? wait = null;
        if (time != 0 && (wait = ReadTime(time)) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        // (Linux looks at no number that its table of descriptors has no place for, and that has 64 at least)
        const int Word = 64;
        lock (_lock)
        {
            count = Math.Min(count, Math.Max(_descriptors.Count + Word - 1, Word) / Word * Word);
        }

        int size = (int)((count + Word - 1) / Word * sizeof(long));
        Span<byte> read = SetAt(readable), write = SetAt(writable), other = SetAt(exceptional);
        var entries = new List<HostKernel.PollEntry>();
        for (int i = 0; i < count; i++)
        {
            int asked = (Has(read, i) ? Input : 0) | (Has(write, i) ? Output : 0) | (Has(other, i) ? HostKernel.PollPriority : 0);
            if (asked != 0)
            {
                entries.Add(new() { Descriptor = i, Asked = (short)asked });
            }
        }

        var found = CollectionsMarshal.AsSpan(entries);
        var (mask, maskSize) = signals == 0 ? (0, 0) : (_memory.ReadInt64(signals), _memory.ReadInt64(signals + 8));
        long result = WaitForDescriptors(found, wait, mask, maskSize);
        if (result < 0)
        {
            return result;
        }

        foreach (ref readonly var entry in found)
        {
            if ((entry.Found & HostKernel.PollInvalid) != 0)
            {
                return Error(LinuxErrno.BadDescriptor);
            }
        }

        read.Clear();
        write.Clear();
        other.Clear();
        long bits = 0;
        foreach (ref readonly var entry in found)
        {
            bits += Mark(read, entry, Input, HostKernel.PollHangUp | HostKernel.PollError)
                + Mark(write, entry, Output, HostKernel.PollError)
                + Mark(other, entry, HostKernel.PollPriority, 0);
        }

        return bits;

        Span<byte> SetAt(long address) => address == 0 ? default : _memory.GetWritableSpan(address, size);

        static bool Has(ReadOnlySpan<byte> set, int number) => !set.IsEmpty && (set[number >> 3] & (1 << (number & 7))) != 0;

        static int Mark(Span<byte> set, in HostKernel.PollEntry entry, int asked, int besides)
        {
            if (set.IsEmpty || (entry.Asked & asked) == 0 || (entry.Found & (asked | besides)) == 0)
            {
                return 0;
            }

            set[entry.Descriptor >> 3] |= (byte)(1 << (entry.Descriptor & 7));
            return 1;
        }
    }

    /// <summary>
    /// Waits until one of the program's descriptors has what it is asked for, and says how many have it. A file or a
    /// directory never has to wait.
    /// </summary>
    /// <param name="time">How many nanoseconds, or null for a wait without an end.</param>
    /// <param name="mask">Where the signals are that the thread blocks meanwhile, or 0.</param>
    private long WaitForDescriptors(Span<HostKernel.PollEntry> entries, Int128? time, long mask, long maskSize)
    {
        var thread = CurrentSignals;
        if (!TryBlockForCall(thread, mask, maskSize))
        {
            return Error(LinuxErrno.Invalid);
        }

        try
        {
            // (a C library's pause is one for nothing and without an end)
            return !entries.IsEmpty ? WaitForDescriptors(thread, entries, time)
                : time is not { } pause ? WaitForSignal(thread)
                : (HasSignals && TakeHandler(thread, endsWait: true)) || !WaitFor(pause, out _) ? Error(LinuxErrno.Interrupted)
                : 0;
        }
        finally
        {
            EndCall(thread);
        }
    }

    private long WaitForDescriptors(ThreadSignals thread, Span<HostKernel.PollEntry> entries, Int128? time)
    {
        // Those that there is something to wait for of, and where each is among the program's
        var asked = new HostKernel.PollEntry[entries.Length];
        var places = new int[entries.Length];
        var used = new HostDescriptor?[entries.Length];
        int count = 0;
        long ready = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            entry.Found = 0;
            if (entry.Descriptor < 0)
            {
                continue;
            }

            var open = Find(entry.Descriptor);
            if (CanBeWaitedFor(open))
            {
                // (without the host's lock: the stream of an application may do anything as it is asked)
                if (IsAskedForInput((uint)entry.Asked))
                {
                    (open as StreamDescriptor)?.Channel?.Look();
                }

                long error = UnderlyingOf(open, out used[count], out int number);
                if (error == Error(LinuxErrno.BadDescriptor))
                {
                    // (closed by another thread by now)
                    entry.Found = HostKernel.PollInvalid;
                    ready++;
                    continue;
                }

                if (error < 0)
                {
                    return error;
                }

                asked[count] = new() { Descriptor = number, Asked = (short)EventsOf(open, (uint)entry.Asked) };
                places[count++] = i;
                continue;
            }

            entry.Found = open is null ? HostKernel.PollInvalid : (short)(entry.Asked & AlwaysReady);
            ready += entry.Found != 0 ? 1 : 0;
        }

        if (count == 0 && ready > 0)
        {
            return ready;
        }

        long result = WaitInSystem(
            thread,
            ready > 0 ? TimeSpan.Zero : TimeOf(time),
            (Descriptors: SystemDescriptors, Asked: asked, Used: used, Count: count),
            static (state, time) => state.Descriptors.Poll(state.Asked.AsSpan(0, state.Count), state.Used.AsSpan(0, state.Count), time));
        for (int i = 0; result >= 0 && i < count; i++)
        {
            entries[places[i]].Found = asked[i].Found;
        }

        return result < 0 ? result : result + ready;

        static TimeSpan? TimeOf(Int128? nanoseconds) =>
            nanoseconds is { } wait && wait < s_longestWait ? TimeSpan.FromTicks((long)((wait + 99) / 100)) : null;
    }

    /// <summary>
    /// Has the system wait for one of several things. No handler has such a wait go on. One that is to be called before
    /// it begins ends it too, but what is there already is told all the same.
    /// </summary>
    private long WaitInSystem<T>(ThreadSignals thread, TimeSpan? time, T state, Func<T, TimeSpan?, long> wait)
    {
        using var scope = thread.Enter();
        if (time != TimeSpan.Zero && (HasSignals || thread.Waits.IsRequested))
        {
            if (wait(state, TimeSpan.Zero) is var result and not 0)
            {
                return result;
            }

            if (TakeHandler(thread, endsWait: true) || !SystemWait.GoesOn)
            {
                return Error(LinuxErrno.Interrupted);
            }
        }

        return wait(state, time);
    }

    /// <summary>Whether something can be read of a standard stream of the process's.</summary>
    private bool IsReadable(int number)
    {
        var entry = new HostKernel.PollEntry { Descriptor = number, Asked = HostKernel.PollInput };
        return SystemDescriptors.Poll(new Span<HostKernel.PollEntry>(ref entry), [null], TimeSpan.Zero) != 0;
    }

    // ---- epoll ----

    private long MakeEpoll(long flags)
    {
        if ((flags & ~OpenCloseOnExecute) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long result = SystemDescriptors.CreateEpoll(out var epoll);
        return result < 0 ? result : Allocate(epoll!, flags);
    }

    private long ChangeEpoll(long epoll, long operation, long descriptor, long change)
    {
        const long Remove = 2;
        uint events = 0;
        long data = 0;
        if (operation != Remove)
        {
            events = (uint)_memory.ReadInt32(change);
            data = _memory.ReadInt64(change + 8);
        }

        // (with the lock, so that no other thread closes the descriptor meanwhile, whose number may be another's then)
        Descriptor? watched;
        HostDescriptor watching;
        lock (_lock)
        {
            watched = Get(descriptor);
            if (Get(epoll) is not { } open || watched is null)
            {
                return Error(LinuxErrno.BadDescriptor);
            }

            // (a file has nothing to wait for)
            long result = !CanBeWaitedFor(watched) ? Error(LinuxErrno.NotPermitted)
                : open is not SystemDescriptor { Kind: SystemKind.Epoll } system ? Error(LinuxErrno.Invalid)
                : UnderlyingOf(watched, out var underlying, out int number) is < 0 and var error ? error
                : system.Underlying.ChangeWatched((int)operation, watched, underlying, number, EventsOf(watched, events), data);
            if (result < 0)
            {
                return result;
            }

            watching = ((SystemDescriptor)open).Underlying;
        }

        if (watched is StreamDescriptor { Channel: { } channel } standard)
        {
            // (without the lock, as the stream may do anything)
            channel.Watch(watching, standard, operation != Remove && IsAskedForInput(events));
        }

        return 0;
    }

    /// <summary>Whether there is ever something to wait for: a file is always ready, and so is a stream that tells nothing of itself.</summary>
    private static bool CanBeWaitedFor([NotNullWhen(true)] Descriptor? open) =>
        open is SystemDescriptor or StreamDescriptor { IsOfTheSystem: true } or StreamDescriptor { Channel: not null };

    /// <summary>What the system waits for in a descriptor's place: a descriptor of its own, or a number that it knows by itself (and else -1).</summary>
    private static long UnderlyingOf(Descriptor? open, out HostDescriptor? underlying, out int number)
    {
        underlying = (open as SystemDescriptor)?.Underlying;
        var standard = open as StreamDescriptor;
        number = standard is { Channel: null } ? standard.Number : -1;
        return standard?.Channel?.GetCounter(standard, out underlying) ?? 0;
    }

    private static bool IsAskedForInput(uint events) => (events & (HostKernel.PollInput | HostKernel.PollNormalInput)) != 0;

    /// <summary>What can be waited for of what is asked: signals are only read, though the counter behind them takes more.</summary>
    private static uint EventsOf(Descriptor open, uint asked) =>
        open is SystemDescriptor { Signals: not null } ? asked & ~(uint)HostKernel.PollOutput : asked;

    private unsafe long WaitForEpoll(long epoll, long events, long maximum, long milliseconds, long mask, long maskSize)
    {
        const int EventSize = 16;
        if (GetSystemDescriptor(epoll) is not { Kind: SystemKind.Epoll } open)
        {
            lock (_lock)
            {
                return Error(Get(epoll) is null ? LinuxErrno.BadDescriptor : LinuxErrno.Invalid);
            }
        }

        if (maximum is <= 0 or > int.MaxValue / EventSize)
        {
            return Error(LinuxErrno.Invalid);
        }

        var thread = CurrentSignals;
        nint found = (nint)_memory.PointerTo(events, (int)maximum * EventSize, writes: true);
        if (!TryBlockForCall(thread, mask, maskSize))
        {
            return Error(LinuxErrno.Invalid);
        }

        try
        {
            return WaitInSystem(
                thread,
                (int)milliseconds < 0 ? null : TimeSpan.FromMilliseconds((int)milliseconds),
                (Epoll: open.Underlying, Found: found, Maximum: (int)maximum),
                static (state, time) => state.Epoll.WaitForEvents((byte*)state.Found, state.Maximum, time is { } limit ? (int)limit.TotalMilliseconds : -1));
        }
        finally
        {
            EndCall(thread);
        }
    }
}
