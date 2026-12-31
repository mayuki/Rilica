using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// Sockets, pipes, counters (eventfd), and what waits for them (poll, epoll).
internal static unsafe partial class HostKernel
{
    private const int CloseOnExecute = 0x80000, NonBlocking = 0x800;

    /// <summary>
    /// Whether the system has the sockets, the pipes, the counters and the epolls of Linux, for a program to have them as
    /// they are.
    /// </summary>
    public static bool HasDescriptors => s_isLinux;

    /// <summary>
    /// Whether a terminal is a descriptor of the system's like any other, which is read and waited for by its number: a
    /// console of Windows is not.
    /// </summary>
    public static bool HasTerminals => s_isLinux || s_isMacOS;

    /// <summary><c>struct iovec</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Buffer(void* start, nuint length)
    {
        public readonly void* Start = start;
        public readonly nuint Length = length;
    }

    /// <summary><c>struct msghdr</c>, as the kernel has it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Message
    {
        public byte* Name;
        public int NameLength;
        public Buffer* Buffers;
        public nuint BufferCount;
        public byte* Control;
        public nuint ControlLength;
        public int Flags;
    }

    /// <summary><c>struct pollfd</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PollEntry
    {
        public int Descriptor;
        public short Asked, Found;
    }

    /// <summary>
    /// Where an event of an epoll has the program's number (<c>struct epoll_event</c>), and how large it is: the processors
    /// do not have that in common.
    /// </summary>
    private static readonly int s_eventDataAt = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 4 : 8;

    private static bool IsInterrupted(nint result) => result == -1 && Marshal.GetLastPInvokeError() == Interrupted;

    private static long AnswerOf(nint result) => result == -1 ? Answer(-1) : result;

    /// <summary>What a call that makes a descriptor answers: 0 and the descriptor, or an error.</summary>
    private static long Take(int result, out SafeFileHandle made)
    {
        long answer = Answer(result);
        made = new SafeFileHandle(result, ownsHandle: true);
        return Math.Min(answer, 0);
    }

    // ---- Any of them ----

    public static long Read(SafeFileHandle from, ReadOnlySpan<Buffer> buffers)
    {
        fixed (Buffer* first = buffers)
        {
            nint result;
            do
            {
                result = readv(from, first, buffers.Length);
            }
            while (IsInterrupted(result) && SystemWait.GoesOn);

            return AnswerOf(result);
        }
    }

    /// <summary>Writes to what is no socket: to one, <see cref="Send"/> does without a signal.</summary>
    public static long Write(SafeFileHandle to, ReadOnlySpan<Buffer> buffers)
    {
        fixed (Buffer* first = buffers)
        {
            nint result;
            do
            {
                result = writev(to, first, buffers.Length);
            }
            while (IsInterrupted(result) && SystemWait.GoesOn);

            return AnswerOf(result);
        }
    }

    /// <summary>One more descriptor of what one is of.</summary>
    public static long Duplicate(SafeFileHandle descriptor, out SafeFileHandle made)
    {
        const int DuplicateCloseOnExecute = 1030;
        return Take(fcntl(descriptor, DuplicateCloseOnExecute, 0), out made);
    }

    /// <summary>Which way it can be used (<c>O_ACCMODE</c>), whether it waits (<c>O_NONBLOCK</c>), and whether it was opened to be added to (<c>O_APPEND</c>).</summary>
    public static long GetFlags(SafeFileHandle descriptor)
    {
        const int GetStatusFlags = 3, AccessMode = 3, Append = 0x400;

        // (the numbers of other flags are not the same on every processor, and are none that these have)
        long flags = Answer(fcntl(descriptor, GetStatusFlags, 0));
        return flags < 0 ? flags : flags & (AccessMode | NonBlocking | Append);
    }

    /// <summary>Has all descriptors of what this one is of wait, or not.</summary>
    public static long SetNonBlocking(SafeFileHandle descriptor, bool nonBlocking)
    {
        int argument = nonBlocking ? 1 : 0;
        return Control(descriptor, FileNonBlocking, &argument);
    }

    private const uint FileNonBlocking = 0x5421;

    /// <param name="argument">What the request's pointer points at.</param>
    public static long Control(SafeFileHandle descriptor, uint request, void* argument) => Answer(ioctl(descriptor, request, argument));

    public static long CreateCounter(uint value, int flags, out SafeFileHandle counter) => Take(eventfd(value, flags | CloseOnExecute), out counter);

    // ---- Timers and watchers of files, which only Linux has ----

    /// <summary><c>struct itimerspec</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TimerTime
    {
        public long IntervalSeconds, IntervalNanoseconds, Seconds, Nanoseconds;

        public readonly HostTimerSetting Setting
        {
            get
            {
                long first = NanosecondsOf(Seconds, Nanoseconds);
                return new() { IsSet = first != 0, First = first, Interval = NanosecondsOf(IntervalSeconds, IntervalNanoseconds) };
            }
        }

        private static long NanosecondsOf(long seconds, long nanoseconds) => (long)Int128.Min((Int128)seconds * NanosecondsPerSecond + nanoseconds, long.MaxValue);
    }

    private const long NanosecondsPerSecond = 1_000_000_000;

    public static long CreateTimer(bool isOfTheDay, bool nonBlocking, out SafeFileHandle timer) =>
        Take(timerfd_create(isOfTheDay ? 0 : 1, CloseOnExecute | (nonBlocking ? NonBlocking : 0)), out timer);

    public static long SetTimer(SafeFileHandle timer, bool isOfTheDay, HostTimerSetting setting, out HostTimerSetting before)
    {
        const int AtTime = 1, EndsWhenClockIsSet = 2;
        int flags = 0;
        long first = setting.First;
        if (!setting.IsSet)
        {
            first = 0;
        }
        else if (setting.IsTimeOfTheDay)
        {
            // (a time of 0 or less is over, and not that of a timer that is not set)
            (flags, first) = (AtTime | (setting.EndsWhenClockIsSet ? EndsWhenClockIsSet : 0), Math.Max(first, 1));
        }
        else if (isOfTheDay)
        {
            first = Math.Max(first, 1);
        }
        else
        {
            // By the clock, so that one whose time is over has gone off as often as it should have. (.NET's clock is the same one.)
            (flags, first) = (AtTime, Math.Max(Stopwatch.GetTimestamp() + first, 1));
        }

        TimerTime time = new()
        {
            IntervalSeconds = setting.Interval / NanosecondsPerSecond,
            IntervalNanoseconds = setting.Interval % NanosecondsPerSecond,
            Seconds = first / NanosecondsPerSecond,
            Nanoseconds = first % NanosecondsPerSecond,
        };
        long result = Answer(timerfd_settime(timer, flags, in time, out var earlier));
        before = earlier.Setting;
        return result;
    }

    public static long GetTimer(SafeFileHandle timer, out HostTimerSetting setting)
    {
        long result = Answer(timerfd_gettime(timer, out var time));
        setting = time.Setting;
        return result;
    }

    /// <summary>Whether the system tells what is done with files as a program for Linux asks for it.</summary>
    public static bool HasFileWatchers => s_isLinux;

    public static long CreateFileWatcher(bool nonBlocking, out SafeFileHandle watcher) =>
        Take(inotify_init1(CloseOnExecute | (nonBlocking ? NonBlocking : 0)), out watcher);

    public static long WatchFile(SafeFileHandle watcher, string path, uint events) => Answer(inotify_add_watch(watcher, path, events));

    public static long NoLongerWatchFile(SafeFileHandle watcher, int watch) => Answer(inotify_rm_watch(watcher, watch));

    public static long CreatePipe(bool nonBlocking, out SafeFileHandle read, out SafeFileHandle write)
    {
        int* ends = stackalloc int[2];
        if (!s_isMacOS)
        {
            return TakePair(Answer(pipe2(ends, CloseOnExecute | (nonBlocking ? NonBlocking : 0))), ends, out read, out write);
        }

        // (a program that is started before the ends are marked would have them, and the other end not see them closed)
        long answer;
        lock (Starting)
        {
            answer = TakePair(Answer(pipe(ends)), ends, out read, out write);
            if (answer >= 0)
            {
                CloseOnStart(read);
                CloseOnStart(write);
            }
        }

        if (answer >= 0 && nonBlocking)
        {
            SetFileFlags(read, append: false, nonBlocking);
            SetFileFlags(write, append: false, nonBlocking);
        }

        return answer;
    }

    /// <summary>How many bytes there are to read in a pipe or from a terminal: 0, or an error.</summary>
    public static long CountOf(SafeFileHandle pipe, out int count)
    {
        const uint OnLinux = 0x541b, OnMacOS = 0x4004667f;
        int found = 0;
        long answer = Answer(s_isMacOS ? ioctl(pipe, OnMacOS, 0, 0, 0, 0, 0, 0, &found) : ioctl(pipe, OnLinux, &found));
        count = found;
        return answer;
    }

    private static long TakePair(long answer, int* made, out SafeFileHandle first, out SafeFileHandle second)
    {
        (first, second) = answer < 0
            ? (new SafeFileHandle(), new SafeFileHandle())
            : (new SafeFileHandle(made[0], ownsHandle: true), new SafeFileHandle(made[1], ownsHandle: true));
        return answer;
    }

    // ---- Sockets ----

    /// <summary>The longest path that an address of a socket has room for, with the zero that ends it (<c>struct sockaddr_un</c>).</summary>
    public static int MaximumSocketPath => OperatingSystem.IsMacOS() ? 104 : 108;

    /// <summary>
    /// Has what is in a directory have a short name for this thread, for a socket whose path would be too long: the
    /// name of the file after <paramref name="prefix"/>, until <paramref name="directory"/> is disposed.
    /// </summary>
    public static long EnterDirectory(string path, out string prefix, out IDisposable? directory)
    {
        (prefix, directory) = ("", null);
        if (s_isMacOS)
        {
            return MacOS.EnterDirectory(path, out directory);
        }

        if (!s_isLinux)
        {
            return -(long)LinuxErrno.NameTooLong;
        }

        // (opened to name what is in it, and for nothing else)
        const int PathOnly = 0x200000;
        long result = Take(open(path, PathOnly | CloseOnExecute, 0), out var opened);
        if (result >= 0)
        {
            (prefix, directory) = ($"/proc/self/fd/{opened.DangerousGetHandle()}/", opened);
        }

        return result;
    }

    /// <param name="type">The kind of socket, and whether it is one that does not wait.</param>
    public static long OpenSocket(int family, int type, int protocol, out SafeFileHandle socket) =>
        Take(HostKernel.socket(family, type | CloseOnExecute, protocol), out socket);

    public static long OpenSocketPair(int family, int type, int protocol, out SafeFileHandle first, out SafeFileHandle second)
    {
        int* ends = stackalloc int[2];
        return TakePair(Answer(socketpair(family, type | CloseOnExecute, protocol, ends)), ends, out first, out second);
    }

    public static long Bind(SafeFileHandle socket, ReadOnlySpan<byte> address)
    {
        fixed (byte* start = address)
        {
            return Answer(bind(socket, start, address.Length));
        }
    }

    public static long Listen(SafeFileHandle socket, int backlog) => Answer(listen(socket, backlog));

    /// <summary>Waits for a connection, unless the socket is one that does not wait.</summary>
    /// <param name="length">How long the address of the other side is, which may be more than there is room for.</param>
    public static long Accept(SafeFileHandle socket, Span<byte> address, out int length, bool nonBlocking, out SafeFileHandle accepted)
    {
        fixed (byte* start = address)
        {
            int result;
            do
            {
                length = address.Length;
                result = accept4(socket, start, ref length, CloseOnExecute | (nonBlocking ? NonBlocking : 0));
            }
            while (IsInterrupted(result) && SystemWait.GoesOn);

            return Take(result, out accepted);
        }
    }

    /// <summary>Connects, and waits until that is done, unless the socket is one that does not wait.</summary>
    /// <remarks>
    /// Where the wait was interrupted, only one more call goes on with it, as Linux itself does after a handler with
    /// <c>SA_RESTART</c>. An attempt over a network is still under way, and the next call waits for that one. One to a socket of
    /// this machine waits for room in the queue of the other side, and is none before that: <c>poll</c> would say at once that it is over.
    /// </remarks>
    public static long Connect(SafeFileHandle socket, ReadOnlySpan<byte> address)
    {
        fixed (byte* start = address)
        {
            int result = connect(socket, start, address.Length);
            bool isAnother = IsInterrupted(result);
            while (IsInterrupted(result) && SystemWait.GoesOn)
            {
                result = connect(socket, start, address.Length);
            }

            // (where the time is over that the socket waits, a call that has found an attempt has another word for it)
            long answer = Answer(result);
            return isAnother && answer == -(long)LinuxErrno.Already ? -(long)LinuxErrno.InProgress : answer;
        }
    }

    public static long Shutdown(SafeFileHandle socket, int how) => Answer(shutdown(socket, how));

    /// <summary>The address of a socket, or of the one that it is connected to.</summary>
    /// <inheritdoc cref="Accept" path="/param[@name='length']"/>
    public static long GetName(SafeFileHandle socket, bool ofPeer, Span<byte> address, out int length)
    {
        length = address.Length;
        fixed (byte* start = address)
        {
            return Answer(ofPeer ? getpeername(socket, start, ref length) : getsockname(socket, start, ref length));
        }
    }

    /// <summary>Sends, and has a connection that the other side has closed be an error and no signal.</summary>
    public static long Send(SafeFileHandle socket, ref Message message, int flags)
    {
        const int NoSignal = 0x4000;
        nint result;
        do
        {
            result = sendmsg(socket, ref message, flags | NoSignal);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        return AnswerOf(result);
    }

    public static long Receive(SafeFileHandle socket, ref Message message, int flags)
    {
        nint result;
        do
        {
            result = recvmsg(socket, ref message, flags);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        return AnswerOf(result);
    }

    public static long GetOption(SafeFileHandle socket, int level, int name, void* value, ref int length) =>
        Answer(getsockopt(socket, level, name, value, ref length));

    public static long SetOption(SafeFileHandle socket, int level, int name, void* value, int length) =>
        Answer(setsockopt(socket, level, name, value, length));

    // ---- Waiting ----

    /// <summary>What there is to wait for with <see cref="Poll"/>, and what is found besides (<c>POLLIN</c> and so on).</summary>
    public const short PollInput = 1, PollPriority = 2, PollOutput = 4, PollError = 8, PollHangUp = 0x10, PollInvalid = 0x20,
        PollNormalInput = 0x40, PollBandInput = 0x80, PollNormalOutput = 0x100, PollBandOutput = 0x200;

    /// <summary>Waits until something is so that one of the descriptors is asked for: how many have it, 0 when the time is over.</summary>
    /// <param name="time">How long, or null for a wait without an end.</param>
    public static long Poll(Span<PollEntry> entries, TimeSpan? time)
    {
        var deadline = new Deadline(time);
        fixed (PollEntry* first = entries)
        {
            int result;
            do
            {
                NewTime left = default;
                if (deadline.Left is { } span)
                {
                    var (seconds, ticks) = Math.DivRem(span.Ticks, TimeSpan.TicksPerSecond);
                    left = new() { Seconds = (nint)seconds, Nanoseconds = (nint)(ticks * TimeSpan.NanosecondsPerTick) };
                }

                result = ppoll(first, (nuint)entries.Length, time is null ? null : &left, null);
            }
            while (IsInterrupted(result) && SystemWait.GoesOn);

            return Answer(result);
        }
    }

    public static long CreateEpoll(out SafeFileHandle epoll) => Take(epoll_create1(CloseOnExecute), out epoll);

    /// <summary>Has an epoll watch a descriptor, or watch it otherwise, or no more (<c>epoll_ctl</c>).</summary>
    /// <param name="data">What the epoll tells of the descriptor.</param>
    public static long ChangeEpoll(SafeFileHandle epoll, int operation, int descriptor, uint events, long data)
    {
        byte* change = stackalloc byte[16];
        *(uint*)change = events;
        *(long*)(change + s_eventDataAt) = data;
        return Answer(epoll_ctl(epoll, operation, descriptor, change));
    }

    /// <summary>
    /// Waits for what an epoll watches, and writes it as AArch64 has it: 16 bytes for each event, with the data at 8.
    /// </summary>
    /// <param name="milliseconds">How long, or less than 0 for a wait without an end.</param>
    public static long WaitForEpoll(SafeFileHandle epoll, byte* events, int maximum, int milliseconds)
    {
        const int DataAt = 8, Size = 16;
        var deadline = new Deadline(milliseconds < 0 ? null : TimeSpan.FromMilliseconds(milliseconds));
        int count;
        do
        {
            count = epoll_wait(epoll, events, maximum, deadline.Left is { } left ? (int)Math.Ceiling(left.TotalMilliseconds) : -1);
        }
        while (IsInterrupted(count) && SystemWait.GoesOn);

        // (from the last on, since those of the system are no larger and begin at the same place)
        int size = s_eventDataAt + sizeof(long);
        for (int i = count - 1; i >= 0 && size != Size; i--)
        {
            byte* from = events + (long)i * size, to = events + (long)i * Size;
            uint found = *(uint*)from;
            long data = *(long*)(from + s_eventDataAt);
            *(long*)to = found;
            *(long*)(to + DataAt) = data;
        }

        return Answer(count);
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint readv(SafeFileHandle descriptor, Buffer* buffers, int count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint writev(SafeFileHandle descriptor, Buffer* buffers, int count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeFileHandle descriptor, int command, nint argument);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(SafeFileHandle descriptor, nuint request, void* argument);

    // (what a function takes without naming it is on the stack on Apple's Arm64, behind the registers for what it names)
    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(SafeFileHandle descriptor, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, void* argument);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int eventfd(uint value, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int timerfd_create(int clock, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int timerfd_settime(SafeFileHandle timer, int flags, in TimerTime time, out TimerTime before);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int timerfd_gettime(SafeFileHandle timer, out TimerTime time);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int inotify_init1(int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int inotify_add_watch(SafeFileHandle watcher, string path, uint events);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int inotify_rm_watch(SafeFileHandle watcher, int watch);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int pipe(int* ends);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int pipe2(int* ends, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socket(int family, int type, int protocol);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socketpair(int family, int type, int protocol, int* ends);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int bind(SafeFileHandle socket, byte* address, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int listen(SafeFileHandle socket, int backlog);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int accept4(SafeFileHandle socket, byte* address, ref int length, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int connect(SafeFileHandle socket, byte* address, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shutdown(SafeFileHandle socket, int how);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getsockname(SafeFileHandle socket, byte* address, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getpeername(SafeFileHandle socket, byte* address, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint sendmsg(SafeFileHandle socket, ref Message message, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint recvmsg(SafeFileHandle socket, ref Message message, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getsockopt(SafeFileHandle socket, int level, int name, void* value, ref int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsockopt(SafeFileHandle socket, int level, int name, void* value, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ppoll(PollEntry* entries, nuint count, NewTime* time, void* signals);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int epoll_create1(int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int epoll_ctl(SafeFileHandle epoll, int operation, int descriptor, byte* change);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int epoll_wait(SafeFileHandle epoll, byte* events, int maximum, int milliseconds);
}
