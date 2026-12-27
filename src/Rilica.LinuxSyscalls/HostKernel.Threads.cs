using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// What the system knows of the process and of the thread that asks
internal static unsafe partial class HostKernel
{
    /// <summary>
    /// How far apart two of the times are, in nanoseconds, that <see cref="GetProcessorTime"/> tells. Windows counts the
    /// ticks of its clock at which a thread is running, 64 in a second.
    /// </summary>
    public static long ProcessorTimeResolution => s_isWindows ? 15_625_000 : s_isMacOS ? 1000 : 1;

    /// <summary>For how many nanoseconds processors have worked for the process, or for the thread that asks.</summary>
    public static long GetProcessorTime(bool ofThread)
    {
        if (s_isLinux || s_isMacOS)
        {
            int clock = (s_isLinux, ofThread) switch
            {
                (true, false) => 2,
                (true, true) => 3,
                (false, false) => 12,
                (false, true) => 16,
            };
            if (clock_gettime(clock, out var time) == 0)
            {
                return time.Seconds * 1_000_000_000L + time.Nanoseconds;
            }
        }

        return ofThread && s_isWindows ? Windows.GetProcessorTimeOfThread() : Environment.CpuUsage.TotalTime.Ticks * 100;
    }

    /// <summary>What <see cref="GetUsage"/> is asked about, by Linux's numbers, and how many it tells.</summary>
    public const int UsageOfChildren = -1, UsageOfProcess = 0, UsageOfThread = 1, UsageFields = 18;

    /// <summary>
    /// What the process, the thread that asks or the children of the process have used, as <c>struct rusage</c> has it: the
    /// time of their own code and the system's in seconds and microseconds, the most memory that they had in KiB, how
    /// often a page was not there, and more. What a system does not count stays as it is.
    /// </summary>
    public static void GetUsage(int of, Span<long> usage)
    {
        if (s_isLinux || (s_isMacOS && of != UsageOfThread))
        {
            // (musl's structure has 16 numbers more than are used)
            long* told = stackalloc long[UsageFields + 16];
            if (getrusage(of, told) == 0)
            {
                new ReadOnlySpan<long>(told, UsageFields).CopyTo(usage);
                if (s_isMacOS)
                {
                    // Its microseconds are an int, and its most memory is in bytes
                    (usage[1], usage[3], usage[4]) = ((int)told[1], (int)told[3], told[4] / 1024);
                }
            }
        }
        else if (of != UsageOfChildren)
        {
            var (own, system) = of == UsageOfProcess ? (Environment.CpuUsage.UserTime.Ticks, Environment.CpuUsage.PrivilegedTime.Ticks)
                : s_isWindows ? Windows.GetTimesOfThread()
                : (GetProcessorTime(ofThread: true) / 100, 0);
            (usage[0], usage[1]) = (own / TimeSpan.TicksPerSecond, own % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond);
            (usage[2], usage[3]) = (system / TimeSpan.TicksPerSecond, system % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond);
            if (s_isWindows)
            {
                (usage[4], usage[8]) = Windows.GetMemory();
            }
        }
    }

    /// <summary>
    /// From where to where the stack of the thread that asks is, all that it may grow to, or null where the system does
    /// not say.
    /// </summary>
    public static (long Low, long High)? GetStackBounds()
    {
        if (s_isWindows)
        {
            Windows.GetCurrentThreadStackLimits(out nuint low, out nuint high);
            return ((long)low, (long)high);
        }

        if (OperatingSystem.IsMacOS())
        {
            nint self = MacOS.pthread_self();
            long high = MacOS.pthread_get_stackaddr_np(self);
            return (high - (long)MacOS.pthread_get_stacksize_np(self), high);
        }

        return OperatingSystem.IsLinux() ? LinuxThreads.GetStackBounds() : null;
    }

    /// <summary>
    /// Whether the process may have only so many addresses (<c>ulimit -v</c>). A limit that comes later is not seen.
    /// macOS does not hold a process to one, and Windows has none of a process's own.
    /// </summary>
    public static bool HasLimitOfAddresses { get; } = OperatingSystem.IsLinux() && getrlimit(9, out var addresses) == 0 && addresses.Current != ulong.MaxValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit
    {
        public ulong Current;
        public ulong Highest;
    }

    [LibraryImport("libc")]
    private static partial int getrlimit(int resource, out ResourceLimit limit);

    /// <summary>
    /// The functions of Linux's C library for its threads. They are looked up in the process and not imported from
    /// "libc": glibc has them in a library of their own before 2.34.
    /// </summary>
    private static class LinuxThreads
    {
        private static readonly delegate* unmanaged<nint> s_self = (delegate* unmanaged<nint>)Find("pthread_self");
        private static readonly delegate* unmanaged<nint, void*, int> s_getAttributes = (delegate* unmanaged<nint, void*, int>)Find("pthread_getattr_np");
        private static readonly delegate* unmanaged<void*, nint*, nuint*, int> s_getStack = (delegate* unmanaged<void*, nint*, nuint*, int>)Find("pthread_attr_getstack");
        private static readonly delegate* unmanaged<void*, int> s_destroy = (delegate* unmanaged<void*, int>)Find("pthread_attr_destroy");

        private static nint Find(string name) =>
            NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), name, out nint found) ? found : 0;

        public static (long Low, long High)? GetStackBounds()
        {
            // (pthread_attr_t has 56 bytes with glibc on x64, 64 on Arm64, and fewer with musl)
            const int SizeOfAttributes = 256;
            if (s_self is null || s_getAttributes is null || s_getStack is null || s_destroy is null)
            {
                return null;
            }

            long* attributes = stackalloc long[SizeOfAttributes / sizeof(long)];
            if (s_getAttributes(s_self(), attributes) != 0)
            {
                return null;
            }

            nint low;
            nuint size;
            int error = s_getStack(attributes, &low, &size);
            _ = s_destroy(attributes);
            return error == 0 ? (low, low + (long)size) : null;
        }
    }

    private static partial class MacOS
    {
        [LibraryImport("libc")]
        public static partial nint pthread_self();

        [LibraryImport("libc")]
        public static partial nint pthread_get_stackaddr_np(nint thread);

        [LibraryImport("libc")]
        public static partial nuint pthread_get_stacksize_np(nint thread);
    }

    private static partial class Windows
    {
        public static long GetProcessorTimeOfThread()
        {
            var (own, system) = GetTimesOfThread();
            return (own + system) * 100;
        }

        /// <summary>For how long a processor has worked for the thread that asks, in units of 100 ns.</summary>
        public static (long Own, long System) GetTimesOfThread() =>
            GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user) ? (user, kernel) : default;

        /// <summary>The most memory that the process had, in KiB, and how often a page was not there.</summary>
        public static (long Most, long Faults) GetMemory()
        {
            MemoryCounters counters = default;
            return K32GetProcessMemoryInfo(GetCurrentProcess(), ref counters, sizeof(MemoryCounters)) ? ((long)counters.PeakWorkingSet / 1024, counters.PageFaults) : default;
        }

        /// <summary><c>PROCESS_MEMORY_COUNTERS</c>, of which the last seven are not used here.</summary>
        private struct MemoryCounters
        {
            public uint Size, PageFaults;
            public nuint PeakWorkingSet;
            public Others Rest;

            [InlineArray(7)]
            public struct Others
            {
                private nuint _first;
            }
        }

        [LibraryImport("kernel32")]
        public static partial void GetCurrentThreadStackLimits(out nuint low, out nuint high);

        [LibraryImport("kernel32")]
        private static partial nint GetCurrentThread();

        [LibraryImport("kernel32")]
        private static partial nint GetCurrentProcess();

        [LibraryImport("kernel32")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool K32GetProcessMemoryInfo(nint process, ref MemoryCounters counters, int size);

        [LibraryImport("kernel32")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetThreadTimes(nint thread, out long created, out long ended, out long kernel, out long user);
    }

    [LibraryImport("libc")]
    private static partial int clock_gettime(int clock, out NewTime time);

    [LibraryImport("libc")]
    private static partial int getrusage(int of, long* usage);
}
