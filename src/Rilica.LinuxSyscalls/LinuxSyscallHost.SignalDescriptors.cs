using System.Numerics;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// Descriptors that a program reads its signals from, and waits for among others (signalfd).
//
// The signals stay where they are until somebody takes them. What the program has a number of is a counter (eventfd), which
// every wait for descriptors knows, the system's own too: it has something for as long as a signal has come that the
// descriptor is for.
public sealed partial class LinuxSyscallHost
{
    /// <summary>What is read from such a descriptor, which all that are of the same have in common (<c>dup</c>).</summary>
    /// <param name="counter">A descriptor of the counter that is none of the program's.</param>
    /// <param name="group">The threads whose signals they are, until another program takes their place.</param>
    /// <param name="signals">Those that it is for.</param>
    private sealed class SignalQueue(LinuxSyscallHost host, HostDescriptor counter, ThreadGroup group, ulong signals)
    {
        /// <summary>Held while the counter is made to be as the signals are. That of the signals is taken within it.</summary>
        private readonly Lock _lock = new();

        private ulong _signals = signals;
        private int _descriptors = 1;
        private bool _hasSome;

        public ulong Signals
        {
            get => Volatile.Read(ref _signals);
            set => Volatile.Write(ref _signals, value);
        }

        /// <summary>One more descriptor is of it.</summary>
        public void Add() => Interlocked.Increment(ref _descriptors);

        /// <summary>One of its descriptors was closed.</summary>
        public void Remove()
        {
            lock (_lock)
            {
                if (Interlocked.Decrement(ref _descriptors) == 0)
                {
                    host.ChangeSignalQueues(this, isThere: false);
                    counter.Close();
                }
            }
        }

        /// <summary>Has the counter have something just where one of the signals has come.</summary>
        /// <param name="come">The signal that came just now: whoever was told of others is told once more (<c>EPOLLET</c>).</param>
        public unsafe void Tell(ulong come)
        {
            lock (_lock)
            {
                if (_descriptors == 0)
                {
                    return;
                }

                // (looked at anew, since another thread may have taken it by now)
                bool hasSome;
                lock (host._signalLock)
                {
                    hasSome = (group = group.Latest).HasCome(Signals);
                }

                ulong value = 1;
                HostKernel.Buffer buffer = new(&value, sizeof(ulong));
                if (hasSome && (!_hasSome || (come & Signals) != 0))
                {
                    counter.Write([buffer]);
                }
                else if (!hasSome && _hasSome)
                {
                    counter.Read([buffer]);
                }

                _hasSome = hasSome;
            }
        }
    }

    /// <summary>Those that there are. What is in the array never changes: another one takes its place (<see cref="ChangeSignalQueues"/>).</summary>
    private volatile SignalQueue[] _signalQueues = [];
    private readonly Lock _signalQueuesLock = new();

    private void ChangeSignalQueues(SignalQueue queue, bool isThere)
    {
        lock (_signalQueuesLock)
        {
            _signalQueues = isThere ? [.. _signalQueues, queue] : Array.FindAll(_signalQueues, other => other != queue);
        }
    }

    /// <summary>
    /// Tells those who wait for descriptors that signals have come, or were taken. Not to be called with the lock of the
    /// signals, for the counters have locks of their own.
    /// </summary>
    /// <param name="come">The signal that came, or 0.</param>
    private void TellSignalQueues(ulong come = 0)
    {
        foreach (var queue in _signalQueues)
        {
            queue.Tell(come);
        }
    }

    /// <summary>Makes a descriptor for some signals, or has one be for others.</summary>
    private long MakeSignalDescriptor(long descriptor, long signals, long size, long flags)
    {
        if (size != sizeof(ulong))
        {
            return Error(LinuxErrno.Invalid);
        }

        ulong asked = (ulong)_memory.ReadInt64(signals) & ~SignalSet.Unblockable;
        if ((flags & ~(OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if ((int)descriptor != -1)
        {
            lock (_lock)
            {
                switch (Get(descriptor))
                {
                    case null:
                        return Error(LinuxErrno.BadDescriptor);
                    case SystemDescriptor { Signals: { } queue }:
                        Keep(asked);
                        queue.Signals = asked;
                        queue.Tell(0);
                        return descriptor;
                    default:
                        return Error(LinuxErrno.Invalid);
                }
            }
        }

        long result = SystemDescriptors.CreateCounter(0, (int)(flags & OpenNonBlocking), out var counter);
        if (result < 0)
        {
            return result;
        }

        result = counter!.Duplicate(out var own);
        if (result < 0)
        {
            counter.Close();
            return result;
        }

        Keep(asked);
        var made = new SignalQueue(this, own, CurrentSignals.Group, asked);
        ChangeSignalQueues(made, isThere: true);
        made.Tell(0);
        lock (_lock)
        {
            return Allocate(new SystemDescriptor(counter, signals: made), (flags & OpenCloseOnExecute) != 0);
        }
    }

    /// <summary>
    /// Reads what signals have come that a descriptor is for: as many as there is room for, of 128 bytes each
    /// (<c>struct signalfd_siginfo</c>). Of those for one thread it is that thread that reads them.
    /// </summary>
    private long ReadSignals(SystemDescriptor open, SignalQueue queue, ReadOnlySpan<(long Address, long Length)> buffers)
    {
        long room = 0;
        foreach (var (_, length) in buffers)
        {
            if (length < 0)
            {
                return Error(LinuxErrno.Invalid);
            }

            room = Math.Min(room + Math.Min(length, MaximumTransfer), MaximumTransfer);
        }

        if (room < SignalInfo.Size)
        {
            return Error(LinuxErrno.Invalid);
        }

        var thread = CurrentSignals;
        Span<byte> bytes = stackalloc byte[SignalInfo.Size];
        for (bool isTold = false; ;)
        {
            bool hasSenders = thread.Group.HasSenders;
            long done = 0;
            try
            {
                while (room - done >= bytes.Length && Take(queue.Signals) is { } signal)
                {
                    signal.WriteForDescriptor(bytes);
                    WriteTo(buffers, done, bytes);
                    done += bytes.Length;
                }
            }
            catch (TrapException) when (done > 0)
            {
                // (as on Linux, the one that there is no place for is lost)
            }
            finally
            {
                TellSignalQueues();
            }

            if (done > 0)
            {
                return done;
            }

            if ((open.Underlying.GetFlags() & OpenNonBlocking) != 0)
            {
                return Error(LinuxErrno.Again);
            }

            if (!hasSenders)
            {
                // Nothing would ever end it but a handler for what is there: the program is told that this does not work
                return Error(HasSignals && TakeHandler(thread, endsWait: true) ? LinuxErrno.Interrupted : LinuxErrno.NotImplemented);
            }

            // What has come may be for another thread alone, which has not taken it yet: the counter has something then, and
            // the wait for that looks for no handler
            if (isTold && !thread.Waits.Sleep(TimeSpan.FromMilliseconds(1)) && thread.EndsWait())
            {
                return Error(LinuxErrno.Interrupted);
            }

            long result = WaitInSystem(thread, null, (Descriptors: SystemDescriptors, open.Underlying), static (state, time) =>
            {
                var entry = new HostKernel.PollEntry { Descriptor = -1, Asked = HostKernel.PollInput };
                return state.Descriptors.Poll(new Span<HostKernel.PollEntry>(ref entry), [state.Underlying], time);
            });
            if (result < 0)
            {
                return result;
            }

            isTold = true;
        }

        SignalInfo? Take(ulong asked)
        {
            lock (_signalLock)
            {
                return TakePending(thread, asked);
            }
        }
    }

    /// <summary>Writes bytes into some buffers that are taken as one, from a place in that on.</summary>
    private void WriteTo(ReadOnlySpan<(long Address, long Length)> buffers, long place, ReadOnlySpan<byte> bytes)
    {
        foreach (var (address, length) in buffers)
        {
            if (place < length && !bytes.IsEmpty)
            {
                int size = (int)Math.Min(length - place, bytes.Length);
                _memory.Write(address + place, bytes[..size]);
                bytes = bytes[size..];
                place += size;
            }

            place -= Math.Min(place, length);
        }
    }
}
