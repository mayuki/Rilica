using System.Buffers.Binary;

namespace Rilica.LinuxSyscalls;

// Descriptors that a program reads events from, and waits for among others: that a time has passed (timerfd), and what is done
// with files (inotify). Those of signals are in LinuxSyscallHost.SignalDescriptors.cs.
public sealed partial class LinuxSyscallHost
{
    // ---- Timers ----

    private const int ClockOfTheDay = 0;

    private long MakeTimer(long clock, long flags)
    {
        const int Monotonic = 1, SinceTheStart = 7, OfTheDayWaking = 8, SinceTheStartWaking = 9;
        if ((flags & ~(OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        switch ((int)clock)
        {
            case ClockOfTheDay or Monotonic or SinceTheStart:
                long result = SystemDescriptors.CreateTimer((int)clock == ClockOfTheDay, (flags & OpenNonBlocking) != 0, out var timer);
                return result < 0 ? result : Allocate(timer!, flags);

            // (these wake the machine, which few users may do)
            case OfTheDayWaking or SinceTheStartWaking:
                return Error(LinuxErrno.NotPermitted);
            default:
                return Error(LinuxErrno.Invalid);
        }
    }

    /// <summary>
    /// Sets a timer (<c>struct itimerspec</c>). The program's clocks are the host's (<see cref="Now"/>), of which the system knows but
    /// that of the day: by any other a time to go off at is told as how far away it is.
    /// </summary>
    private long SetTimerDescriptor(long descriptor, long flags, long time, long previous)
    {
        const long AtTime = 1, EndsWhenClockIsSet = 2;
        var (interval, first) = (ReadTime(time), ReadTime(time + 16));
        if ((flags & ~(AtTime | EndsWhenClockIsSet)) != 0 || interval is null || first is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = FindTimer(descriptor, out var timer);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        // (so late that nobody lives to see it, and early enough to add to)
        const long Never = long.MaxValue / 2;
        var setting = new HostTimerSetting
        {
            IsSet = first != 0,
            First = (long)Int128.Min(first.Value, Never),
            Interval = (long)Int128.Min(interval.Value, Never),
        };
        if (setting.IsSet && (flags & AtTime) != 0)
        {
            if (timer!.IsOfTheDay && _time == TimeProvider.System)
            {
                setting = setting with { IsTimeOfTheDay = true, EndsWhenClockIsSet = (flags & EndsWhenClockIsSet) != 0 };
            }
            else
            {
                setting = setting with { First = setting.First - Now(timer.IsOfTheDay ? ClockOfTheDay : 1)!.Value };
            }
        }

        long result = timer!.SetTimer(setting, out var before);
        if (result >= 0 && previous != 0)
        {
            WriteTimerSetting(previous, before);
        }

        return result;
    }

    private long GetTimerDescriptor(long descriptor, long time)
    {
        var errno = FindTimer(descriptor, out var timer);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        long result = timer!.GetTimer(out var setting);
        if (result >= 0)
        {
            WriteTimerSetting(time, setting);
        }

        return result;
    }

    private void WriteTimerSetting(long time, HostTimerSetting setting)
    {
        var span = _memory.GetWritableSpan(time, 32);
        ReadOnlySpan<long> nanoseconds = [setting.Interval, setting.First];
        for (int i = 0; i < nanoseconds.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[(i * 16)..], nanoseconds[i] / NanosecondsPerSecond);
            BinaryPrimitives.WriteInt64LittleEndian(span[(i * 16 + 8)..], nanoseconds[i] % NanosecondsPerSecond);
        }
    }

    private LinuxErrno FindTimer(long descriptor, out HostDescriptor? timer) => FindOf(SystemKind.Timer, descriptor, out timer);

    /// <summary>What a descriptor is of, for a call that is of one kind alone.</summary>
    private LinuxErrno FindOf(SystemKind kind, long descriptor, out HostDescriptor? found)
    {
        var open = Find(descriptor);
        found = open is SystemDescriptor system && system.Kind == kind ? system.Underlying : null;
        return found is not null ? LinuxErrno.None : open is null ? LinuxErrno.BadDescriptor : LinuxErrno.Invalid;
    }

    // ---- What is done with files ----

    private long MakeFileWatcher(long flags)
    {
        if ((flags & ~(OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long result = SystemDescriptors.CreateFileWatcher((flags & OpenNonBlocking) != 0, out var watcher);
        return result < 0 ? result : Allocate(watcher!, flags);
    }

    private long WatchFile(long descriptor, long path, long events)
    {
        const long DoesNotFollow = 0x02000000;
        var errno = FindOf(SystemKind.FileWatcher, descriptor, out var watcher);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (EndsAsDirectory(path))
        {
            events &= ~DoesNotFollow;
        }

        errno = Resolve(CurrentDirectoryDescriptor, path, out _, out string hostPath, follows: (events & DoesNotFollow) == 0);
        if (errno == LinuxErrno.None && IsElsewhere(hostPath, out var files, out string[] names))
        {
            long result = files.GetStatus(names, out _);
            if (result == 0)
            {
                // As if the user had too many already, at which programs look at the files now and then: after most other errors they give up
                LogOnce("files in memory cannot be watched (inotify_add_watch, ENOSPC)");
                result = Error(LinuxErrno.NoSpace);
            }

            return result;
        }

        return errno != LinuxErrno.None ? Error(errno)
            : IsDevice(hostPath) ? Error(LinuxErrno.NoEntry)
            : watcher!.WatchFile(hostPath, (uint)events);
    }

    private long NoLongerWatchFile(long descriptor, long watch)
    {
        var errno = FindOf(SystemKind.FileWatcher, descriptor, out var watcher);
        return errno != LinuxErrno.None ? Error(errno) : watcher!.NoLongerWatchFile((int)watch);
    }
}
