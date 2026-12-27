using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// Other processes: how one is started, waited for and sent a signal. Numbers and structures are Linux's.
internal static unsafe partial class HostKernel
{
    /// <summary>Whether another program can be started (<see cref="NewProgram"/>).</summary>
    public static bool HasProcesses => s_isLinux || s_isMacOS;

    /// <summary>The number of the process that has started this one.</summary>
    public static int ParentProcess => getppid();

    /// <summary>Whether whatever program this process starts would have one of its descriptors, unless it is told not to.</summary>
    public static bool IsInherited(int descriptor)
    {
        const int CloseOnExecute = 1;
        return GetDescriptorFlags(descriptor) is >= 0 and var flags && (flags & CloseOnExecute) == 0;
    }

    /// <summary>The flags of a descriptor of this process, or -1 for a number that is none.</summary>
    private static int GetDescriptorFlags(int descriptor)
    {
        const int GetFlags = 1;
        using var handle = new SafeFileHandle(descriptor, ownsHandle: false);
        return fcntl(handle, GetFlags, 0);
    }

    /// <summary>Has no program that is started have a descriptor, or every one again.</summary>
    private static void CloseOnStart(SafeHandle descriptor, bool closes = true)
    {
        const int SetDescriptorFlags = 2, CloseOnExecute = 1;
        int flags = closes ? CloseOnExecute : 0;
        _ = s_isMacOS ? MacOS.Control(descriptor, SetDescriptorFlags, flags) : fcntl(descriptor, SetDescriptorFlags, flags);
    }

    /// <summary>Held where a program is started, and where a descriptor is made that it is not to have and has at first.</summary>
    internal static readonly Lock Starting = new();

    /// <summary>
    /// Sets what new files are not given of their mode, for the whole process and what it starts, and answers what it was.
    /// </summary>
    public static int SetCreationMask(int mask) => umask(mask);

    // ---- Waiting ----

    /// <summary>Waits for a process that this one has started (<c>wait4</c>): its number, 0 where nothing is new, or an error.</summary>
    /// <param name="process">The process, or whichever (-1), or whichever of a group (0, or the group's number less than that).</param>
    /// <param name="status">What became of it, as <c>wait4</c> tells it.</param>
    /// <param name="usage">Where to put what it has used (<c>struct rusage</c>), or null.</param>
    public static long Wait(int process, int options, out int status, void* usage)
    {
        int result, found = 0;
        do
        {
            result = wait4(process, &found, s_isMacOS ? MacOS.WaitOptionsOf(options) : options, usage);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        long answer = Answer(result);
        if (s_isMacOS && answer > 0)
        {
            found = MacOS.StatusOf(found);
            if (usage is not null)
            {
                MacOS.ConvertUsage((long*)usage);
            }
        }

        status = found;
        return answer;
    }

    /// <summary>The same by <c>waitid</c>: 0, or an error.</summary>
    /// <param name="kind">Whether <paramref name="number"/> is a process (1), a group (2), or nothing, for whichever process (0).</param>
    /// <param name="news">What became of which process, whose number is 0 where nothing is new.</param>
    public static long Wait(int kind, int number, int options, out ProcessNews news)
    {
        int result;
        ProcessNews found = default;
        do
        {
            result = waitid(kind, (uint)number, &found, s_isMacOS ? MacOS.NewsOptionsOf(options) : options);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        news = s_isMacOS && result == 0 ? MacOS.Convert(in found) : found;
        return Answer(result);
    }

    /// <summary>What <c>waitid</c> tells (<c>siginfo_t</c>).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 128)]
    public struct ProcessNews
    {
        public int Signal, Error, Code, Padding, Process;
        public uint User;
        public int Status;
    }

    /// <summary>The group of a process, or an error.</summary>
    public static long GetGroup(int process) => Answer(getpgid(process));

    /// <summary>The session of a process, or an error.</summary>
    public static long GetSession(int process) => Answer(getsid(process));

    // ---- Signals ----

    /// <summary>Sends a process a signal, or all of a group (<c>kill</c>).</summary>
    public static long SendSignal(int process, int signal)
    {
        if (!s_isMacOS)
        {
            return Answer(kill(process, signal));
        }

        // (Linux looks for the process before it looks at the signal, macOS after)
        int number = MacOS.SignalOf(signal);
        long answer = Answer(kill(process, number));
        return answer == 0 && number == 0 && signal != 0 ? -(long)LinuxErrno.Invalid : answer;
    }

    /// <summary>What was done with a signal of the process's before it was ignored, by the signal.</summary>
    private static readonly Dictionary<int, byte[]> s_ignored = [];

    /// <summary>
    /// What the process ignores since it was started, a bit for each signal. .NET leaves these as they are but for the
    /// ones that it needs itself, and has the process ignore <c>SIGPIPE</c>, which is not told of here.
    /// </summary>
    public static ulong FindIgnored()
    {
        ulong found = 0;
        byte* action = stackalloc byte[SizeOfAction];
        for (int signal = 1; signal < FirstOfRealTime; signal++)
        {
            int number = NumberOfOwn(signal);
            if (signal == SignalSet.Pipe || number == 0 || sigaction(number, null, action) != 0 || *(nint*)action != Ignores)
            {
                continue;
            }

            found |= SignalSet.Of(signal);
            lock (s_ignored)
            {
                // (nothing but zeros is the default)
                s_ignored.TryAdd(signal, new byte[SizeOfAction]);
            }
        }

        return found;
    }

    /// <summary>
    /// What the calling thread blocks, a bit for each signal. A thread has that from the one that started it, and the first
    /// from whoever started the process.
    /// </summary>
    public static ulong FindBlocked()
    {
        // (sigset_t, which glibc has the most of)
        ulong* set = stackalloc ulong[16];
        if (!HasProcesses || pthread_sigmask(0, null, set) != 0)
        {
            return 0;
        }

        if (!s_isMacOS)
        {
            return *set;
        }

        ulong found = 0;
        for (int signal = 1; signal < FirstOfRealTime; signal++)
        {
            if (MacOS.SignalOf(signal) is > 0 and var number && (*(uint*)set >> (number - 1) & 1) != 0)
            {
                found |= SignalSet.Of(signal);
            }
        }

        return found;
    }

    /// <summary>
    /// Has the process ignore a signal, and with it whatever program it starts, or do again what it did before. The
    /// signals that the runtime needs for itself stay as they are.
    /// </summary>
    public static void Ignore(int signal, bool ignores)
    {
        int number = NumberOfOwn(signal);
        if (number == 0)
        {
            return;
        }

        lock (s_ignored)
        {
            if (ignores == s_ignored.ContainsKey(signal))
            {
                return;
            }

            byte[] before = new byte[SizeOfAction], action = new byte[SizeOfAction];
            action[0] = Ignores;
            if (!ignores)
            {
                s_ignored.Remove(signal, out action!);
            }

            fixed (byte* newOne = action, oldOne = before)
            {
                if (sigaction(number, newOne, oldOne) == 0 && ignores)
                {
                    s_ignored[signal] = before;
                }
            }
        }
    }

    // (struct sigaction begins with the handler everywhere, and has nothing that must not be zero)
    private const int FirstOfRealTime = 32, SizeOfAction = 256, Ignores = 1;

    /// <summary>The system's number of a signal, or 0 where there is none or the runtime needs the signal for itself.</summary>
    private static int NumberOfOwn(int signal)
    {
        // (faults, abort, what goes on after a stop, those that stop its threads, and what this library wakes one by:
        // SIGSTKFLT, see Interruption)
        const long OfTheRuntime = 1L << 4 | 1L << 5 | 1L << 6 | 1L << 7 | 1L << 8 | 1L << 11 | 1L << 16 | 1L << 18;

        // (macOS has none of real time, and .NET stops threads by SIGUSR1 there: with that ignored a garbage collection
        // would wait for a thread that computes until it is done)
        const int StopsThreadsOnMacOS = 10;
        return !HasProcesses || signal >= FirstOfRealTime || (OfTheRuntime >> signal & 1) != 0 ? 0
            : !s_isMacOS ? signal
            : signal != StopsThreadsOnMacOS ? MacOS.SignalOf(signal)
            : 0;
    }

    // ---- Starting ----

    /// <summary>
    /// What another program begins with, besides its arguments. It has the descriptors of this process that are not to be
    /// closed for it, and what is said here.
    /// </summary>
    public sealed partial class NewProgram
    {
        /// <summary>The flags of <c>posix_spawnattr_t</c>.</summary>
        public const int ResetsUser = 1, HasGroup = 2, HasDefaults = 4, HasMask = 8, HasSession = 0x80;

        private readonly List<(int Descriptor, int Number)> _given = [];
        private readonly List<int> _closed = [];
        private string? _directory;
        private int _flags, _group;
        private ulong _mask, _defaults;

        /// <summary>Whether a program can be started in another directory than this process is in.</summary>
        public static bool HasDirectory { get; } =
            HasProcesses && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "posix_spawn_file_actions_addchdir_np", out _);

        public void BeginIn(string directory) => _directory = directory;

        /// <summary>
        /// Gives the program what a descriptor of this process is of, at a number, which another one may have here. The
        /// descriptor is not to be closed before the program has started.
        /// </summary>
        public void Give(int descriptor, int number) => _given.Add((descriptor, number));

        public void Close(int number) => _closed.Add(number);

        /// <param name="group">The group of processes that it is in, or 0 for one of its own (<see cref="HasGroup"/>).</param>
        /// <param name="mask">The signals that it does not take yet (<see cref="HasMask"/>), a bit for each.</param>
        /// <param name="defaults">Those that it is not to ignore (<see cref="HasDefaults"/>), whatever this process does.</param>
        public void Set(int flags, int group, ulong mask, ulong defaults) => (_flags, _group, _mask, _defaults) = (flags, group, mask, defaults);

        /// <summary>
        /// What is done to the numbers of the descriptors, one after the other: each is given what another is of, or is closed
        /// (null). None is written over that is needed later: what has a number that may be the program's goes to one behind
        /// all of the program's first.
        /// </summary>
        /// <remarks>
        /// The other process does all of it, with its own list of descriptors. If this one made copies and closed them after
        /// that, it would lose its locks on the files (<c>fcntl</c>): one descriptor of a file that is closed ends them all.
        /// </remarks>
        private List<(int Number, int? Source)> GetMoves()
        {
            int behind = 1 + _given.Select(static one => one.Number).Concat(_closed).DefaultIfEmpty(0).Max();
            var (first, then, last) = (new List<(int, int?)>(), new List<(int, int?)>(), new List<(int, int?)>());
            int free = behind;
            foreach (var (descriptor, number) in _given)
            {
                int source = descriptor;
                if (source < behind)
                {
                    // (one that is nothing here: the system's libraries may guard what they have open against being written over)
                    while (GetDescriptorFlags(free) >= 0)
                    {
                        free++;
                    }

                    source = free++;
                    first.Add((source, descriptor));
                    last.Add((source, null));
                }

                then.Add((number, source));
            }

            return [.. first, .. then, .. last, .. _closed.Select(static number => (number, (int?)null))];
        }

        /// <summary>Starts the program beside this one: the number of its process, or an error, after which there is none.</summary>
        /// <param name="path">The program, by a path from the directory that it begins in.</param>
        /// <param name="arguments">Its arguments, the last of which is null.</param>
        /// <param name="variables">Its environment variables, in the same way.</param>
        public long Start(byte* path, byte** arguments, byte** variables) => Start(path, arguments, variables, 0, []);

        /// <param name="flags">What the system does besides what is said here.</param>
        /// <param name="closed">More descriptors that are closed for the program, after it was given others.</param>
        private long Start(byte* path, byte** arguments, byte** variables, int flags, IEnumerable<int> closed)
        {
            // (each is a pointer on macOS, and with the C libraries of Linux a structure, of 80 and of 336 bytes at most)
            const int Enough = 512, SessionOnMacOS = 0x400;
            byte* actions = stackalloc byte[Enough], attributes = stackalloc byte[Enough];
            new Span<byte>(actions, Enough).Clear();
            new Span<byte>(attributes, Enough).Clear();
            Check(posix_spawn_file_actions_init(actions));
            Check(posix_spawnattr_init(attributes));
            try
            {
                if (_directory is not null)
                {
                    Check(posix_spawn_file_actions_addchdir_np(actions, _directory));
                }

                foreach (var (number, source) in GetMoves())
                {
                    int refusal = source is { } descriptor
                        ? posix_spawn_file_actions_adddup2(actions, descriptor, number)
                        : posix_spawn_file_actions_addclose(actions, number);
                    if (refusal != 0)
                    {
                        // (there is no number so high)
                        return -(long)LinuxErrno.TooManyOpenFiles;
                    }
                }

                foreach (int number in closed)
                {
                    Check(posix_spawn_file_actions_addclose(actions, number));
                }

                Check(posix_spawnattr_setflags(attributes, (short)(flags | (s_isMacOS && (_flags & HasSession) != 0 ? (_flags & ~HasSession) | SessionOnMacOS : _flags))));
                Check(posix_spawnattr_setpgroup(attributes, _group));

                // (sigset_t has 128 bytes at most, of which the first have the signals)
                const int WordsOfSet = 16;
                ulong* signals = stackalloc ulong[WordsOfSet];
                new Span<ulong>(signals, WordsOfSet).Clear();
                *signals = s_isMacOS ? MacOS.SignalsOf(_mask) : _mask;
                Check(posix_spawnattr_setsigmask(attributes, signals));
                *signals = s_isMacOS ? MacOS.SignalsOf(_defaults) : _defaults;
                Check(posix_spawnattr_setsigdefault(attributes, signals));

                int process, error;
                lock (Starting)
                {
                    error = posix_spawn(&process, path, actions, attributes, arguments, variables);
                }

                return error == 0 ? process : -(long)(ErrnoOf(error) ?? LinuxErrno.IO);
            }
            finally
            {
                _ = posix_spawn_file_actions_destroy(actions);
                _ = posix_spawnattr_destroy(attributes);
            }
        }

        private static void Check(int error)
        {
            if (error != 0)
            {
                throw new OutOfMemoryException();
            }
        }
    }

    private static partial class MacOS
    {
        /// <summary>macOS's number for each of Linux's signals, or 0 for one that it does not have.</summary>
        private static ReadOnlySpan<byte> Signals =>
            [0, 1, 2, 3, 4, 5, 6, 10, 8, 9, 30, 11, 31, 13, 14, 15, 0, 20, 19, 17, 18, 21, 22, 16, 24, 25, 26, 27, 28, 23, 0, 12];

        public static int SignalOf(int signal) => signal >= 0 && signal < Signals.Length ? Signals[signal] : 0;

        private static int LinuxSignalOf(int signal) => Math.Max(Signals.IndexOf((byte)signal), 0);

        /// <summary>The signals of a set, a bit for each from the first on.</summary>
        public static ulong SignalsOf(ulong set)
        {
            ulong result = 0;
            for (int signal = 1; signal < Signals.Length; signal++)
            {
                if ((set >> (signal - 1) & 1) != 0 && Signals[signal] != 0)
                {
                    result |= 1UL << (Signals[signal] - 1);
                }
            }

            return result;
        }

        private const int NoHang = 1, Stopped = 2, Ended = 4, Continued = 8, LeavesIt = 0x1000000;

        /// <summary>The options of <c>wait4</c>.</summary>
        public static int WaitOptionsOf(int options) => (options & (NoHang | Stopped)) | ((options & Continued) != 0 ? 0x10 : 0);

        /// <summary>The options of <c>waitid</c>.</summary>
        public static int NewsOptionsOf(int options) => (options & (NoHang | Ended))
            | ((options & Stopped) != 0 ? 8 : 0) | ((options & Continued) != 0 ? 0x10 : 0) | ((options & LeavesIt) != 0 ? 0x20 : 0);

        /// <summary>What <c>wait4</c> tells of a process, with Linux's number of the signal.</summary>
        public static int StatusOf(int status)
        {
            const int StoppedHere = 0x7f, GoesOn = 0x13, GoesOnForLinux = 0xffff;
            int signal = status & 0x7f, code = status >> 8 & 0xff;
            return signal == 0 ? status
                : signal != StoppedHere ? (status & ~0x7f) | LinuxSignalOf(signal)
                : code == GoesOn ? GoesOnForLinux
                : LinuxSignalOf(code) << 8 | StoppedHere;
        }

        public static ProcessNews Convert(in ProcessNews found)
        {
            // (siginfo_t has no room between its third number and the process's here, and the user is always 0: a child has
            // that of its parent, unless it was root's and has given that up)
            const int Exited = 1, Child = 17;
            var here = MemoryMarshal.Cast<ProcessNews, int>(new ReadOnlySpan<ProcessNews>(in found));
            return here[3] == 0 ? default : new()
            {
                Signal = Child,
                Code = here[2],
                Process = here[3],
                User = getuid(),
                Status = here[2] == Exited ? here[5] : LinuxSignalOf(here[5]),
            };
        }

        /// <summary>Makes what a process has used what Linux tells of it: microseconds of 64 bits, and memory in KiB.</summary>
        public static void ConvertUsage(long* usage)
        {
            usage[1] = (int)usage[1];
            usage[3] = (int)usage[3];
            usage[4] /= 1024;
        }

        public static int Control(SafeHandle descriptor, int command, int argument) => fcntl(descriptor, command, 0, 0, 0, 0, 0, 0, argument);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int fcntl(SafeHandle file, int command, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, nint argument);
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeHandle descriptor, int command, nint argument);

    [LibraryImport("libc")]
    private static partial int getppid();

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getpgid(int process);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getsid(int process);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int process, int signal);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int sigaction(int signal, void* action, void* before);

    [LibraryImport("libc")]
    private static partial int pthread_sigmask(int how, void* set, void* before);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int wait4(int process, int* status, int options, void* usage);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int waitid(int kind, uint number, void* news, int options);

    // (these answer the error itself)
    [LibraryImport("libc")]
    private static partial int posix_spawn(int* process, byte* path, void* actions, void* attributes, byte** arguments, byte** variables);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_init(void* actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_destroy(void* actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_adddup2(void* actions, int descriptor, int number);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_addclose(void* actions, int number);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int posix_spawn_file_actions_addchdir_np(void* actions, string directory);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_init(void* attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_destroy(void* attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setflags(void* attributes, short flags);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setpgroup(void* attributes, int group);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigmask(void* attributes, void* signals);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigdefault(void* attributes, void* signals);
#pragma warning restore IDE1006
}
