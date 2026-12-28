using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// What the system says of itself, how it gives processors to a process and its threads, and what limits it holds one to
internal static unsafe partial class HostKernel
{
    /// <summary><c>struct sysinfo</c>, the same on AArch64 and x64.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 112)]
    public struct SystemStatus
    {
        /// <summary>What a load of one is.</summary>
        public const int LoadOfOne = 1 << 16;

        /// <summary>For how many seconds the system runs, and how many threads had something to do in the last 1, 5 and 15 minutes.</summary>
        public long Uptime;
        public ulong Load, LoadOf5, LoadOf15;

        /// <summary>Memory, all that is there and what is free, in units of <see cref="Unit"/> bytes.</summary>
        public ulong Total, Free, Shared, Buffers, TotalSwap, FreeSwap;
        public ushort Processes;
        public ulong TotalHigh, FreeHigh;
        public uint Unit;
    }

    public static SystemStatus GetSystemStatus()
    {
        if (s_isLinux && sysinfo(out var status) == 0)
        {
            return status;
        }

        return s_isMacOS ? MacOS.GetSystemStatus()
            : s_isWindows ? Windows.GetSystemStatus()
            : new() { Uptime = UptimeByRuntime, Total = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, Processes = 1, Unit = 1 };
    }

    private static long UptimeByRuntime => Environment.TickCount64 / 1000;

    /// <summary>
    /// The number that the system has for the thread that asks, where each has a priority of its own by it, which is on Linux
    /// alone. Elsewhere it is 0.
    /// </summary>
    public static int NumberOfThread => s_isLinux ? (int)syscall(ProcessorIsArm ? 178 : 186, 0, 0, null) : 0;

    /// <summary>Whether a priority is that of one thread, and not of the whole process.</summary>
    public static bool HasPrioritiesOfThreads => s_isLinux;

    /// <summary>Whether the system has priorities as Linux has them, from -20 to 19, for processes, their groups and their users.</summary>
    public static bool HasPriorities => s_isLinux || s_isMacOS;

    /// <summary>Asks for the priority of a process (0), a group of them (1) or all of a user (2): 0, or an error.</summary>
    /// <param name="who">Which one, or 0 for that of who asks.</param>
    public static long GetPriority(int kind, int who, out int priority)
    {
        // (which may be -1 and no error)
        priority = getpriority(kind, (uint)who);
        if (priority == -1 && Marshal.GetLastPInvokeError() != 0)
        {
            return Answer(-1);
        }

        priority = Math.Min(priority, LowestPriority);
        return 0;
    }

    /// <inheritdoc cref="GetPriority"/>
    public static long SetPriority(int kind, int who, int priority)
    {
        // (a process that has macOS' lowest may not go to 19, which is more)
        const int LowestOfMacOS = 20;
        return Answer(setpriority(kind, (uint)who, s_isMacOS && priority == LowestPriority ? LowestOfMacOS : priority));
    }

    /// <summary>The lowest priority of Linux.</summary>
    public const int LowestPriority = 19;

    /// <summary>
    /// The priority of the process where it has one of few, as on Windows, by the numbers of Linux. Any program there may raise its
    /// own. There is one more, for what must not wait for anything (<c>REALTIME_PRIORITY_CLASS</c>), which would keep the user
    /// from the machine, as no number of Linux's does.
    /// </summary>
    public static int PriorityOfProcess
    {
        get
        {
            using var process = Process.GetCurrentProcess();
            return process.PriorityClass switch
            {
                ProcessPriorityClass.RealTime or ProcessPriorityClass.High => -14,
                ProcessPriorityClass.AboveNormal => -7,
                ProcessPriorityClass.BelowNormal => 10,
                ProcessPriorityClass.Idle => 19,
                _ => 0,
            };
        }
        set
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = value switch
            {
                < -7 => ProcessPriorityClass.High,
                < 0 => ProcessPriorityClass.AboveNormal,
                < 10 => ProcessPriorityClass.Normal,
                < 19 => ProcessPriorityClass.BelowNormal,
                _ => ProcessPriorityClass.Idle,
            };
        }
    }

    /// <summary>The calls on how a thread is scheduled, by their numbers on AArch64.</summary>
    public const int SetScheduledPriority = 118, SetScheduler = 119, GetScheduler = 120, GetScheduledPriority = 121, GetScheduledInterval = 127;

    /// <summary>
    /// Asks Linux how it schedules a thread, or has it be scheduled otherwise: 0 or what is asked for, or an error. The functions of
    /// musl's C library for that, which .NET may run with, say that there is no such call.
    /// </summary>
    /// <param name="thread">Its number, or 0 for the thread that asks.</param>
    /// <param name="policy">For <see cref="SetScheduler"/> alone.</param>
    /// <param name="value">The priority, or the interval, in seconds and nanoseconds.</param>
    public static long Schedule(int call, int thread, int policy, void* value)
    {
        int number = ProcessorIsArm ? call : call switch
        {
            SetScheduledPriority => 142,
            GetScheduledPriority => 143,
            SetScheduler => 144,
            GetScheduler => 145,
            _ => 148,
        };
        return Answer((int)(call == SetScheduler ? syscall(number, thread, policy, value) : syscall(number, thread, (nint)value, null)));
    }

    private static bool ProcessorIsArm => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>Whether the system holds the process to limits, and hands them on to what it starts.</summary>
    public static bool HasLimits => s_isLinux || s_isMacOS;

    /// <summary>The limit of how much is written of a process that a signal ends (<c>RLIMIT_CORE</c>), which has one number everywhere.</summary>
    private const int LimitOfCore = 4;

    /// <summary>That limit, and how far the process may raise it.</summary>
    public static (ulong Current, ulong Highest) GetLimitOfCore() =>
        getrlimit(LimitOfCore, out var limit) == 0 ? (ToLinux(limit.Current), ToLinux(limit.Highest)) : (ulong.MaxValue, ulong.MaxValue);

    public static long SetLimitOfCore(ulong current, ulong highest)
    {
        var limit = new ResourceLimit { Current = FromLinux(current), Highest = FromLinux(highest) };
        return Answer(setrlimit(LimitOfCore, in limit));
    }

    // (none at all is another number on macOS)
    private static ulong ToLinux(ulong limit) => s_isMacOS && limit == long.MaxValue ? ulong.MaxValue : limit;

    private static ulong FromLinux(ulong limit) => s_isMacOS ? Math.Min(limit, long.MaxValue) : limit;

    private static partial class MacOS
    {
        public static SystemStatus GetSystemStatus()
        {
            ulong page = (ulong)Environment.SystemPageSize;
            _ = TryAsk("hw.memsize", out ulong total);
            _ = TryAsk("vm.page_free_count", out uint free);
            _ = TryAsk("vm.swapusage", out Swap swap);
            var status = new SystemStatus
            {
                Uptime = UptimeByRuntime,
                Total = total,
                Free = free * page,
                TotalSwap = swap.Total,
                FreeSwap = swap.Free,
                Processes = (ushort)Math.Clamp(CountProcesses(), 1, ushort.MaxValue),
                Unit = 1,
            };
            if (TryAsk("vm.loadavg", out Loads loads) && loads.One > 0)
            {
                status.Load = loads.Last * (ulong)SystemStatus.LoadOfOne / (ulong)loads.One;
                status.LoadOf5 = loads.Of5 * (ulong)SystemStatus.LoadOfOne / (ulong)loads.One;
                status.LoadOf15 = loads.Of15 * (ulong)SystemStatus.LoadOfOne / (ulong)loads.One;
            }

            return status;
        }

        private static int CountProcesses()
        {
            // (without room for them it tells more than there are, for those that begin meanwhile)
            int[] processes = new int[Math.Max(proc_listallpids(null, 0), 1)];
            fixed (int* start = processes)
            {
                return proc_listallpids(start, processes.Length * sizeof(int));
            }
        }

        private static bool TryAsk<T>(string name, out T value) where T : unmanaged
        {
            nuint size = (nuint)sizeof(T);
            fixed (T* start = &value)
            {
                return sysctlbyname(name, start, &size, null, 0) == 0 && size == (nuint)sizeof(T);
            }
        }

        /// <summary><c>struct loadavg</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Loads
        {
            public uint Last, Of5, Of15;
            public long One;
        }

        /// <summary><c>struct xsw_usage</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Swap
        {
            public ulong Total, Free, Used;
            public uint PageSize, IsEncrypted;
        }

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int sysctlbyname(string name, void* value, nuint* size, void* newValue, nuint newSize);

        [LibraryImport("libc")]
        private static partial int proc_listallpids(int* processes, int size);
    }

    private static partial class Windows
    {
        public static SystemStatus GetSystemStatus()
        {
            Performance performance = default;
            if (!K32GetPerformanceInfo(ref performance, sizeof(Performance)))
            {
                return new() { Uptime = UptimeByRuntime, Processes = 1, Unit = 1 };
            }

            // (what can be promised beyond the memory is what the files have room for that pages go to)
            ulong page = performance.PageSize, swap = Beyond(performance.CommitLimit, performance.PhysicalTotal);
            return new()
            {
                Uptime = UptimeByRuntime,
                Total = performance.PhysicalTotal * page,
                Free = performance.PhysicalAvailable * page,
                TotalSwap = swap * page,
                FreeSwap = Math.Min(swap, Beyond(performance.CommitLimit, performance.CommitTotal)) * page,
                Processes = (ushort)Math.Min(performance.Processes, ushort.MaxValue),
                Unit = 1,
            };

            static ulong Beyond(nuint all, nuint part) => all > part ? all - part : 0;
        }

        /// <summary><c>PERFORMANCE_INFORMATION</c>, whose numbers of memory are those of pages.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Performance
        {
            public uint Size;
            public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
            public uint Handles, Processes, Threads;
        }

        [LibraryImport("kernel32")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool K32GetPerformanceInfo(ref Performance performance, int size);
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc")]
    private static partial int sysinfo(out SystemStatus status);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getpriority(int kind, uint who);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setpriority(int kind, uint who, int priority);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint syscall(nint number, nint first, nint second, void* third);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setrlimit(int resource, in ResourceLimit limit);
#pragma warning restore IDE1006
}
