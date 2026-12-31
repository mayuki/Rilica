using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What a program reads events from: a timer, which needs no system, and a watcher of files, which is the system's.
internal sealed unsafe partial class EmulatedDescriptors
{
    /// <summary>
    /// A timer (<c>timerfd</c>). As Linux's it does not go off again and again for nobody: once it has, it only counts until somebody
    /// reads from it.
    /// </summary>
    private sealed class TimerFile(EmulatedDescriptors owner, bool isOfTheDay) : OpenFile(owner, SystemKind.Timer)
    {
        // By Now, 0 for one that is not set
        private long _due, _interval;

        /// <summary>How often it has gone off since somebody read from it.</summary>
        private long _count;

        public override bool IsOfTheDay => isOfTheDay;

        public override short Look()
        {
            // (its time may have come while the thread that has it go off is still on its way)
            if (_count == 0)
            {
                Advance();
            }

            return _count > 0 ? HostKernel.PollInput : (short)0;
        }

        /// <summary>A clock in nanoseconds that nobody sets.</summary>
        private static long Now => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);

        private static TimeSpan TimeOf(long nanoseconds) => TimeSpan.FromTicks((nanoseconds + 99) / 100);

        /// <summary>Counts how often it has gone off by now, with the lock.</summary>
        private void Advance()
        {
            long past = Now - _due;
            if (_due == 0 || past < 0)
            {
                return;
            }

            long count = _interval == 0 ? 1 : past / _interval + 1;
            _count += count;
            _due = _interval == 0 ? 0 : _due + count * _interval;
            Changed(HostKernel.PollInput);
        }

        /// <summary>Has it go off when its time comes, with the lock, unless it has and nobody has read of that yet.</summary>
        private void Start()
        {
            if (_due != 0 && _count == 0)
            {
                DueWork.Shared.Set(this, TimeOf(Math.Max(_due - Now, 0)), GoOff);
            }
        }

        private TimeSpan? GoOff()
        {
            lock (Lock)
            {
                // (or it has been seen to go off already)
                if (_due == 0 || _count > 0)
                {
                    return null;
                }

                // (it was set anew while this was on its way)
                long left = _due - Now;
                if (left > 0)
                {
                    return TimeOf(left);
                }

                Advance();
                return null;
            }
        }

        protected override void End()
        {
            _due = 0;
            DueWork.Shared.Cancel(this);
        }

        public override long SetTimer(HostTimerSetting setting, out HostTimerSetting before)
        {
            lock (Lock)
            {
                before = Setting;
                DueWork.Shared.Cancel(this);
                (_count, _due, _interval) = (0, 0, setting.Interval);
                if (setting.IsSet)
                {
                    // (if the clock of the day is set meanwhile, that is not noticed)
                    long first = setting.IsTimeOfTheDay ? setting.First - (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100 : setting.First;
                    _due = Now + first;
                    Advance();
                    Start();
                }

                return 0;
            }
        }

        public override long GetTimer(out HostTimerSetting setting)
        {
            lock (Lock)
            {
                setting = Setting;
                return 0;
            }
        }

        private HostTimerSetting Setting
        {
            get
            {
                // (one that is about to go off is set, which a time of 0 would deny)
                Advance();
                return new() { IsSet = _due != 0, First = _due == 0 ? 0 : Math.Max(_due - Now, 1), Interval = _interval };
            }
        }

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            if (SizeOf(buffers) < sizeof(long))
            {
                return -(long)LinuxErrno.Invalid;
            }

            while (true)
            {
                lock (Lock)
                {
                    Advance();
                    if (_count > 0)
                    {
                        var bytes = new ByteQueue(sizeof(long));
                        bytes.Write(BitConverter.GetBytes(_count));
                        bytes.Peek(buffers, sizeof(long));
                        _count = 0;
                        Start();
                        return sizeof(long);
                    }

                    if (IsNonBlocking)
                    {
                        return -(long)LinuxErrno.Again;
                    }
                }

                var errno = Owner.WaitFor(this, HostKernel.PollInput, null);
                if (errno != LinuxErrno.None)
                {
                    return -(long)errno;
                }
            }
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) => -(long)LinuxErrno.Invalid;
    }

    /// <summary>A watcher of files (<c>inotify</c>), which is Linux's, among descriptors that are not.</summary>
    private sealed class SystemFileWatcher(EmulatedDescriptors owner, SafeFileHandle handle) : OpenFile(owner, SystemKind.FileWatcher)
    {
        protected override int AccessMode => 0;
        public override int SystemNumber => (int)handle.DangerousGetHandle();
        public override SafeHandle SystemHandle => handle;

        // (a program that was started may read from it as well)
        public override bool IsUsedHereAlone => false;

        public override short Look() => 0;

        public override short Find(short found) => (short)(found & HostKernel.PollInput);

        protected override void Release() => handle.Dispose();

        public override long GetFlags() => HostKernel.GetFlags(handle);

        public override long SetNonBlocking(bool nonBlocking) => HostKernel.SetNonBlocking(handle, nonBlocking);

        public override long Control(uint request, void* argument) => HostKernel.Control(handle, request, argument);

        public override long Read(ReadOnlySpan<HostKernel.Buffer> buffers)
        {
            long result = HostKernel.Read(handle, buffers);
            lock (Lock)
            {
                HasUsed(HostKernel.PollInput);
            }

            return result;
        }

        public override long Write(ReadOnlySpan<HostKernel.Buffer> buffers) => -(long)LinuxErrno.BadDescriptor;

        public override long WatchFile(string path, uint events) => HostKernel.WatchFile(handle, path, events);

        public override long NoLongerWatchFile(int watch) => HostKernel.NoLongerWatchFile(handle, watch);
    }
}
