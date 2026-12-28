using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// What a program asks of the system that it runs on and of its share of that: the memory there is, how it is given processors, and
// its limits.
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// How much the program leaves to others (<c>nice</c>), where the system does not know it: null until it has said so. A part of a
    /// process has one of its own by which nothing is done, since other code has the process's, but on Linux, where it is a thread's.
    /// </summary>
    private int? _priority;

    /// <summary>The limit of what is left of the program when a signal ends it, where that is not the process's.</summary>
    private (ulong Current, ulong Highest) _limitOfCore = (ulong.MaxValue, ulong.MaxValue);

    /// <summary>
    /// How long the system runs, how much memory there is, and more (<c>sysinfo</c>). To a program with a memory of its own that is
    /// all there is; and one that is no part of the process is alone, with the host's clock.
    /// </summary>
    private long GetSystemStatus(long buffer)
    {
        var status = HostKernel.GetSystemStatus();
        if (_memory.Own is var (size, maximum))
        {
            ulong total = Math.Min(status.Total * status.Unit, (ulong)maximum);
            status = status with
            {
                Total = total,
                Free = Math.Min(status.Free * status.Unit, total - Math.Min((ulong)size, total)),
                Shared = 0,
                Buffers = 0,
                TotalSwap = 0,
                FreeSwap = 0,
                TotalHigh = 0,
                FreeHigh = 0,
                Unit = 1,
            };
        }

        if (!HasSurroundings || _time != TimeProvider.System)
        {
            const int SinceStart = 7;
            status = status with { Uptime = Now(SinceStart)!.Value / NanosecondsPerSecond, Load = 0, LoadOf5 = 0, LoadOf15 = 0, Processes = 1 };
        }

        MemoryMarshal.Write(_memory.GetWritableSpan(buffer, Marshal.SizeOf<HostKernel.SystemStatus>()), in status);
        return 0;
    }

    /// <summary>Writes the numbers of the program's user or group, with those by whose rights it runs and that it may go back to.</summary>
    private long WriteIdentity(long real, long effective, long saved, uint number, uint effectiveNumber)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_memory.GetWritableSpan(real, sizeof(uint)), number);
        BinaryPrimitives.WriteUInt32LittleEndian(_memory.GetWritableSpan(effective, sizeof(uint)), effectiveNumber);

        // (as a process has them that has just begun, and none is changed here)
        BinaryPrimitives.WriteUInt32LittleEndian(_memory.GetWritableSpan(saved, sizeof(uint)), effectiveNumber);
        return 0;
    }

    /// <summary>
    /// What the system knows a thread by, or a process, that the program names: 0 for who asks, or null for one that there is not or
    /// that the program is not to know of.
    /// </summary>
    private int? NumberInTheSystem(int number)
    {
        if (number == 0 || number == ThreadId)
        {
            return 0;
        }

        var threads = CurrentThread?.Group ?? _threadsOfLibraries;
        if (threads.Find(number) is { } thread)
        {
            return HostKernel.HasPrioritiesOfThreads ? thread.SystemNumber : 0;
        }

        if (number == _processId)
        {
            return 0;
        }

        // (by the number of a thread that is over the system may know one of .NET's, or another process)
        return HostKernel.HasProcesses && (IsChild(number) || (IsTheProcess && !threads.HasHad(number))) ? number : null;
    }

    private const long OfProcess = 0, OfUser = 2;

    /// <summary>Whether the priorities are the system's that the program asks for and sets.</summary>
    private bool HasPriorityOfTheSystem => HasSurroundings && HostKernel.HasPriorities && (HostKernel.HasPrioritiesOfThreads || IsTheProcess);

    private long GetPriority(long kind, long who)
    {
        if (kind is < OfProcess or > OfUser)
        {
            return Error(LinuxErrno.Invalid);
        }

        int priority = 0;
        long error = !HasPriorityOfTheSystem ? IsOwn(kind, (int)who) ? 0 : Error(LinuxErrno.NoProcess)
            : kind != OfProcess ? HostKernel.GetPriority((int)kind, (int)who, out priority)
            : NumberInTheSystem((int)who) is { } number ? HostKernel.GetPriority((int)kind, number, out priority)
            : Error(LinuxErrno.NoProcess);
        if (error != 0)
        {
            return error;
        }

        priority = HasPriorityOfTheSystem ? priority : OwnPriority;

        // (the call itself has numbers from 1 to 40, so that none is an error, which the C library turns round)
        return 20 - priority;
    }

    private long SetPriority(long kind, long who, long priority)
    {
        const int First = -20;
        if (kind is < OfProcess or > OfUser)
        {
            return Error(LinuxErrno.Invalid);
        }

        int number = (int)who, given = Math.Clamp((int)priority, First, HostKernel.LowestPriority);
        if (HasPriorityOfTheSystem)
        {
            // (a part of a process says nothing of what others than itself have)
            return kind != OfProcess ? IsTheProcess ? HostKernel.SetPriority((int)kind, number, given) : Error(LinuxErrno.NotPermitted)
                : NumberInTheSystem(number) is { } found ? HostKernel.SetPriority((int)kind, found, given)
                : Error(LinuxErrno.NoProcess);
        }

        if (!IsOwn(kind, number))
        {
            return Error(LinuxErrno.NoProcess);
        }

        if (IsTheProcess && OperatingSystem.IsWindows())
        {
            HostKernel.PriorityOfProcess = given;
        }
        else if (given < OwnPriority)
        {
            return Error(LinuxErrno.Access);
        }

        // (Windows has fewer than the program knows, which finds what it has said)
        _priority = given;
        return 0;
    }

    private int OwnPriority => _priority ?? (IsTheProcess && OperatingSystem.IsWindows() ? HostKernel.PriorityOfProcess : 0);

    /// <summary>
    /// Whether the program names itself, where it is the only process: by its number or that of one of its threads, by its group's or by
    /// its user's.
    /// </summary>
    private bool IsOwn(long kind, int number) => number == 0 || kind switch
    {
        OfProcess => number == _processId || number == ThreadId || (CurrentThread?.Group ?? _threadsOfLibraries).Find(number) is not null,
        OfUser => number == (int)_user.User,
        _ => number == _processId,
    };

    /// <summary>
    /// How a thread is given processors (<c>sched_setscheduler</c> and the like), which on Linux is what the system does for a part of
    /// a process as well. Any other is one like all (<c>SCHED_OTHER</c>), and may not be more.
    /// </summary>
    /// <param name="call">One of the calls of <see cref="HostKernel.Schedule"/>.</param>
    /// <param name="value">Where the priority is, or goes to.</param>
    private unsafe long Schedule(int call, long who, long policy, long value)
    {
        const int Other = 0, FirstInFirstOut = 1, RoundRobin = 2, Batch = 3, Idle = 5, HighestPriority = 99, IntervalOfOwn = 100_000_000;
        bool writes = call is HostKernel.GetScheduledPriority or HostKernel.GetScheduledInterval;
        if ((int)who < 0 || (value == 0 && call != HostKernel.GetScheduler))
        {
            return Error(LinuxErrno.Invalid);
        }

        // (an interval is two numbers of 64 bits, and a priority is one of 32)
        long* own = stackalloc long[2] { 0, call == HostKernel.GetScheduledInterval ? IntervalOfOwn : 0 };
        int size = call switch { HostKernel.GetScheduledInterval => 2 * sizeof(long), HostKernel.GetScheduler => 0, _ => sizeof(int) };
        if (!writes)
        {
            _memory.GetSpan(value, size).CopyTo(new Span<byte>(own, size));
        }

        if (NumberInTheSystem((int)who) is not { } number)
        {
            return Error(LinuxErrno.NoProcess);
        }

        long result = 0;
        if (HasSurroundings && HostKernel.HasPrioritiesOfThreads)
        {
            result = HostKernel.Schedule(call, number, (int)policy, own);
        }
        else if (call is HostKernel.SetScheduler or HostKernel.SetScheduledPriority)
        {
            int asked = call == HostKernel.SetScheduler ? (int)policy : Other;
            return (asked, *(int*)own) switch
            {
                (Other, 0) => 0,
                (Batch or Idle, 0) or (FirstInFirstOut or RoundRobin, >= 1 and <= HighestPriority) => Error(LinuxErrno.NotPermitted),
                _ => Error(LinuxErrno.Invalid),
            };
        }

        if (writes && result == 0)
        {
            new ReadOnlySpan<byte>(own, size).CopyTo(_memory.GetWritableSpan(value, size));
        }

        return result;
    }

    /// <summary>The highest priority, or the lowest, that a way to be scheduled has: only what is in real time has any.</summary>
    private static long PriorityOfPolicy(long policy, int ofRealTime) => (int)policy switch
    {
        1 or 2 => ofRealTime,
        0 or 3 or 5 or 6 => 0,
        _ => Error(LinuxErrno.Invalid),
    };

    /// <summary>Which processor the thread is on (<c>getcpu</c>), of those that <see cref="GetProcessors"/> tells.</summary>
    private long GetProcessor(long processor, long node)
    {
        if (processor != 0)
        {
            int number = TakesHostAddresses ? Thread.GetCurrentProcessorId() % Environment.ProcessorCount : 0;
            BinaryPrimitives.WriteInt32LittleEndian(_memory.GetWritableSpan(processor, sizeof(int)), number);
        }

        if (node != 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_memory.GetWritableSpan(node, sizeof(int)), 0);
        }

        return 0;
    }
}
