using System.Buffers.Binary;
using System.Collections;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>Fills a buffer with bytes that cannot be foreseen.</summary>
public delegate void LinuxRandomSource(Span<byte> buffer);

/// <summary>
/// What a program built for Linux on AArch64 asks of its kernel, as a process that starts no others needs it: its arguments
/// and environment, memory, files under one directory of the host, sockets, the standard streams, clocks and random bytes. The
/// program is one that <c>rilica compile</c> made of its bitcode and musl's (<c>eng/musl</c>), with the imports of the
/// module <c>env</c> bound to <see cref="SyscallImports"/>.
/// </summary>
/// <remarks>
/// <para>
/// The program calls a static method, which finds its host by the thread: the one that <see cref="Run"/> or
/// <see cref="Enter"/> made the thread's, or <see cref="Default"/> for a thread that has none.
/// </para>
/// <para>
/// A program starts no process, and there are no signals: a handler is taken and never called. A system call that is not
/// here answers <c>ENOSYS</c> and is told to <see cref="Log"/>.
/// </para>
/// <para>
/// A program whose pointers are addresses of the host may start threads, each of which is one of .NET's. Those of a
/// program that is run (<see cref="Run"/>) end with it, and those of a library when the host is disposed.
/// </para>
/// <para>
/// Other processes may have the files open that the program has. On Linux (x64 and Arm64) its locks on them
/// (<c>fcntl</c>, <c>flock</c>) are the operating system's, and so are the pages of a file that a program with addresses of the host
/// maps (<c>mmap</c>). Elsewhere a program gets every lock that it asks for, and is safe only with files that no other
/// process writes; and no file is mapped.
/// </para>
/// <para>
/// Several threads may make system calls of one host, as libraries that share <see cref="Default"/> do, and one library
/// that several threads call or that starts some (one whose pointers are addresses of the host). The host answers one at
/// a time, so that a read of a file keeps the others waiting; but a sleep, a wait for another thread (a futex, which a
/// mutex of the C library waits on), one for a lock on a file, a read of the standard input, the clocks, and what is
/// done with sockets and pipes do not.
/// </para>
/// <para>
/// Sockets, pipes, counters (<c>eventfd</c>), and what waits for them (<c>poll</c>, <c>select</c>, <c>epoll</c>) are the
/// operating system's on Linux (x64 and Arm64). On Windows and on macOS (Arm64) the host makes them of the system's
/// sockets, with some limits (docs/design.md). The network is a program's where <see cref="HasNetwork"/> says so.
/// </para>
/// <para>
/// A path is kept under <see cref="RootDirectory"/> by its text alone (<c>..</c> does not leave it). A symbolic link
/// of the host's file system is followed wherever it leads: the directory given to a program should hold none that
/// leave it. The program itself can make none that would.
/// </para>
/// </remarks>
public sealed partial class LinuxSyscallHost : IDisposable
{
    /// <summary>
    /// The program's process, and its user and group, where it is not to know which process it is in: it is the only one,
    /// and its user not the one that may do anything.
    /// </summary>
    private const int OnlyProcess = 1, OnlyUser = 1000;

    [ThreadStatic]
    private static LinuxSyscallHost? t_current;

    private readonly ProgramMemory _memory;
    private readonly Lock _lock = new();
    private readonly HashSet<long> _unknown = [];
    private TimeProvider _time = TimeProvider.System;
    private long _started;

    /// <summary>
    /// A host for a program in a memory. What the program asks for is in the memory after
    /// <paramref name="programEnd"/>, where the linker's layout of it ends (<c>Module.MemoryMinimum</c>), or after
    /// the size the memory has now; the memory grows for it up to <see cref="LinearMemory.Maximum"/>.
    /// </summary>
    public LinuxSyscallHost(LinearMemory memory, long? programEnd = null)
        : this(MemoryOf(memory, programEnd))
    {
    }

    /// <summary>
    /// A host for programs whose pointers are addresses of the host (<c>rilica compile --address-model host</c>): they
    /// have no memory of their own, and what they ask for is from the operating system. Several libraries may share it.
    /// <see cref="Dispose"/> gives the memory back, and none of them is to run after that.
    /// </summary>
    /// <remarks>
    /// Of a wrong pointer a program gives to a system call only one near null is told (<c>EFAULT</c>): with any other
    /// the call reads or writes memory of the process that is not the program's, or ends the process, as the program's
    /// own access by it would.
    /// </remarks>
    public LinuxSyscallHost()
        : this(new HostProgramMemory())
    {
    }

    private static LinearProgramMemory MemoryOf(LinearMemory memory, long? programEnd)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(programEnd ?? 1);
        return new LinearProgramMemory(memory, programEnd ?? memory.Size);
    }

    private LinuxSyscallHost(ProgramMemory memory)
    {
        _memory = memory;
        _threadsOfLibraries = new ThreadGroup(this);
        _started = _time.GetTimestamp();
        _descriptors =
        [
            null,
            new StreamDescriptor(1, StandardStreams.OpenOutput(1), !Console.IsOutputRedirected, isOfTheSystem: true),
            new StreamDescriptor(2, StandardStreams.OpenOutput(2), !Console.IsErrorRedirected, isOfTheSystem: true),
        ];
        SetProcessInput(OpenStandardInput(), !Console.IsInputRedirected);
        if (HostProcess.ClosedStreams != 0)
        {
            CloseStreams(HostProcess.ClosedStreams);
        }
    }

    private void CloseStreams(int streams)
    {
        for (int i = 0; i <= 2; i++)
        {
            if ((streams & (1 << i)) != 0)
            {
                _descriptors[i] = null;
            }
        }

        if (_descriptors[2] is null)
        {
            Log = static _ => { };
        }
    }

    /// <summary>Has the program read a stream as the process's own standard input, which is waited for where it has nothing.</summary>
    internal void SetProcessInput(Stream stream, bool isTerminal)
    {
        _descriptors[0] = new StreamDescriptor(0, stream, isTerminal, isOfTheSystem: true);
        SystemDescriptors.StandardInput = stream;
    }

    /// <summary>
    /// The process's standard input. Of a terminal .NET reads a line and keeps what it was not asked for: a program that
    /// reads one character and waits for the next (<c>poll</c>) would not be told of it.
    /// </summary>
    private static Stream OpenStandardInput() => HostKernel.HasTerminals && !Console.IsInputRedirected
        ? new FileStream(new SafeFileHandle(0, ownsHandle: false), FileAccess.Read, bufferSize: 0)
        : StandardStreams.OpenInput();

    /// <summary>The host of the threads that entered none: a program that is called from any thread has its host here.</summary>
    public static LinuxSyscallHost? Default { get; set; }

    /// <summary>What the program has for its memory.</summary>
    internal ProgramMemory Memory => _memory;

    /// <summary>Whether the host is for programs whose pointers are addresses of the host.</summary>
    internal bool TakesHostAddresses => _memory is HostProgramMemory;

    /// <summary>The host of the program that this thread runs.</summary>
    internal static LinuxSyscallHost Current =>
        t_current ?? Default ?? throw new InvalidOperationException(
            "A program made a system call on a thread that has no host: call it inside LinuxSyscallHost.Run or LinuxSyscallHost.Enter, or set LinuxSyscallHost.Default.");

    /// <summary>The program's arguments, its name first.</summary>
    public List<string> Arguments { get; } = [];

    /// <summary>The program's environment.</summary>
    public Dictionary<string, string> EnvironmentVariables { get; } = new(StringComparer.Ordinal);

    /// <summary>What the program reads as its standard input: the process's, until it is set.</summary>
    public Stream StandardInput
    {
        get => StandardStream(0);
        set => _descriptors[0] = new StreamDescriptor(0, value, isTerminal: false);
    }

    /// <summary>What the program writes as its standard output: the process's, until it is set.</summary>
    public Stream StandardOutput
    {
        get => StandardStream(1);
        set => _descriptors[1] = new StreamDescriptor(1, value, isTerminal: false);
    }

    /// <summary>What the program writes as its standard error: the process's, until it is set.</summary>
    public Stream StandardError
    {
        get => StandardStream(2);
        set => _descriptors[2] = new StreamDescriptor(2, value, isTerminal: false);
    }

    /// <summary>
    /// The clocks the program reads: the system's, until it is set. One that is set tells the time that processors work for
    /// the program too (<c>CLOCK_PROCESS_CPUTIME_ID</c>), as if they did nothing else: a run by such a clock can be
    /// repeated exactly.
    /// </summary>
    public TimeProvider TimeProvider
    {
        get => _time;
        set
        {
            _time = value;
            _started = value.GetTimestamp();
        }
    }

    /// <summary>Where the program's random bytes come from: the system's generator, until it is set.</summary>
    public LinuxRandomSource Random { get; set; } = RandomNumberGenerator.Fill;

    /// <summary>
    /// How the program waits for a time to pass: the thread sleeps, until it is set. Threads that wait at the same time
    /// call it at the same time.
    /// </summary>
    /// <remarks>(A thread sleeps for whole milliseconds and leaves a fraction out, where a program is not to go on before its time.)</remarks>
    public Action<TimeSpan> Sleep { get; set; } = s_sleep;

    private static readonly Action<TimeSpan> s_sleep = static time => Thread.Sleep(TimeSpan.FromMilliseconds(Math.Ceiling(time.TotalMilliseconds)));

    /// <summary>What is told of the system calls that are not here, once for each: a line of the process's standard error, until it is set.</summary>
    public Action<string> Log { get; set; } = Console.Error.WriteLine;

    /// <summary>
    /// Whether the program knows whose a file is. One that is a part of the process that it is in, or all of it
    /// (<see cref="TakeSurroundings"/>), has the numbers of this process and of its user. To any other all that there is
    /// belongs to its only user.
    /// </summary>
    private bool HasOwners { get; set; }

    /// <summary>Whether the program has what is around the process that it is in (<see cref="TakeSurroundings"/>).</summary>
    private bool HasSurroundings { get; set; }

    /// <summary>The numbers of the user and the group by whose rights the program runs, and of its process.</summary>
    internal (uint User, uint Group, int Process) Identity => (_user.EffectiveUser, _user.EffectiveGroup, _processId);

    /// <summary>The numbers of the program's process, its user and its group, the two with those by whose rights it runs.</summary>
    private int _processId = OnlyProcess;
    private (uint User, uint EffectiveUser, uint Group, uint EffectiveGroup) _user = (OnlyUser, OnlyUser, OnlyUser, OnlyUser);

    /// <summary>
    /// Gives the program what is around the process that it is in: the environment variables, the network, the files, by
    /// the process's own paths, and the current directory as it is now.
    /// </summary>
    internal void TakeSurroundings()
    {
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
        }

        _processId = Environment.ProcessId;
        if (HostKernel.HasUsers)
        {
            (HasOwners, _user) = (true, HostKernel.GetUser());
        }

        HasNetwork = HasSurroundings = true;
        RootDirectory = FileSystemRoot;
        try
        {
            CurrentDirectory = Environment.CurrentDirectory;
        }
        catch (IOException)
        {
            // The process's directory was removed: the program is at the root
        }
    }

    private Stream StandardStream(int descriptor) =>
        (_descriptors[descriptor] as StreamDescriptor)?.Stream ?? throw new InvalidOperationException("The stream is closed.");

    /// <summary>
    /// Runs the program's start (the exported <c>_start_c</c> of <c>crt1.o</c>) with this host as the thread's, and
    /// returns the code the program ended with: what its <c>main</c> returned or it passed to <c>exit</c>, or 128 and
    /// the number of the signal it ended itself by (134 for <c>abort</c>).
    /// </summary>
    /// <remarks>
    /// The calling thread is the program's first one. Threads that the program starts end with it, whichever thread ends it:
    /// one that waits for another or for a time to pass at once, any other at its next system call, which may be after this
    /// has returned. So this returns no sooner than the calling thread comes to a system call, or back from one (a read of
    /// the standard input, a wait for a connection). What goes wrong in a thread is an exception of this one here.
    /// </remarks>
    /// <param name="start">The start, which takes the address of the arguments, the environment and the auxiliary vector.</param>
    public int Run(Action<long> start)
    {
        using var scope = Enter();
        var previous = t_thread;
        var first = new ProgramThread(new ThreadGroup(this), IsTheProcess ? _processId : NumberOf(Environment.CurrentManagedThreadId));
        first.Group.Add(first);
        t_thread = first;
        try
        {
            start(WriteInitialBlock());
            first.Group.End(0);
        }
        catch (ThreadExitException exit)
        {
            // (the others go on, unless it is their end that has ended this one)
            return first.Group.WaitForEnd(exit.ExitCode);
        }
        catch (LinuxExitException exit)
        {
            first.Group.End(exit.ExitCode);
        }
        finally
        {
            first.Group.End(0);
            t_thread = previous;
            FlushStandardStreams();
        }

        return first.Group.WaitForEnd(0);
    }

    /// <summary>
    /// Has the streams that the caller set write what they keep. The system's own keep nothing, and a thread of the program
    /// may be stuck in a write to one of them for as long as nobody reads.
    /// </summary>
    private void FlushStandardStreams()
    {
        for (int i = 0; i < _descriptors.Count; i++)
        {
            if (_descriptors[i] is StreamDescriptor { IsOfTheSystem: false, Stream: { CanWrite: true } stream })
            {
                // (another thread may be in its last write yet)
                lock (_lock)
                {
                    stream.Flush();
                }
            }
        }
    }

    /// <summary>
    /// Whether the program is all of the process that it is in, which ends with it. It is no library, and no other program
    /// runs it inside of itself.
    /// </summary>
    internal bool IsTheProcess { get; set; }

    /// <summary>
    /// Starts a library, a program without <c>main</c>: calls the exported <c>_initialize</c> of <c>crt1-reactor.o</c>
    /// with this host as the thread's, which makes the C library ready and runs the constructors. After it the
    /// library's functions are called inside <see cref="Enter"/>, as often as the caller likes.
    /// </summary>
    /// <remarks>
    /// Nothing ends a library, so nothing writes what is still in the buffers of its <c>stdout</c> and its files:
    /// it calls <c>fflush</c> itself, or its caller ends it by <c>host.Run(_ =&gt; Exports.exit(0))</c>, which runs
    /// what it registered with <c>atexit</c> as well. A function that calls <c>exit</c> or <c>abort</c> throws a
    /// <see cref="LinuxExitException"/> to its caller.
    /// </remarks>
    /// <param name="initialize">The start, which takes the address of the arguments, the environment and the auxiliary vector.</param>
    public void Initialize(Action<long> initialize)
    {
        using var scope = Enter();
        initialize(WriteInitialBlock());
    }

    /// <summary>
    /// Makes this host the thread's until what is returned is disposed: for a library, whose functions are called one
    /// by one (<see cref="Initialize"/>).
    /// </summary>
    public Scope Enter()
    {
        var previous = t_current;
        t_current = this;
        return new Scope(previous);
    }

    /// <summary>The time for which a host is its thread's.</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly LinuxSyscallHost? _previous;

        internal Scope(LinuxSyscallHost? previous) => _previous = previous;

        public void Dispose() => t_current = _previous;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, true))
        {
            return;
        }

        _threadsOfLibraries.End(0);
        foreach (var descriptor in _descriptors.Where(static descriptor => descriptor is not StreamDescriptor).Distinct())
        {
            descriptor?.Dispose();
        }

        // (the standard streams are the caller's to go on with)
        for (int i = 0; i < _descriptors.Count; i++)
        {
            _descriptors[i] = _descriptors[i] as StreamDescriptor;
        }

        SystemDescriptors.Dispose();

        // (the memory is there for as long as a thread is that has not come to its end yet)
        EndUse();
    }

    private bool _isDisposed;

    private static long Error(LinuxErrno errno) => -(long)errno;

    /// <summary>What an exception of the host's own work is to the program, or null for one that is not the program's to see.</summary>
    internal static LinuxErrno? ErrnoOf(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => LinuxErrno.NoEntry,

        // (.NET has this one for EPERM and EBADF too: a standard input that is open for writing only)
        UnauthorizedAccessException { InnerException: IOException error } => HostKernel.ErrnoOf(error.HResult) ?? LinuxErrno.Access,
        UnauthorizedAccessException => LinuxErrno.Access,
        PathTooLongException => LinuxErrno.NameTooLong,

        // A pointer of the program's that is outside its memory
        TrapException => LinuxErrno.Fault,
        NotSupportedException => LinuxErrno.NotSupported,
        ObjectDisposedException => LinuxErrno.BadDescriptor,
        ArgumentException => LinuxErrno.Invalid,

        // (an error that .NET has no exception of its own for carries the system's number: a full disk, a pipe that is closed)
        IOException => HostKernel.ErrnoOf(exception.HResult) ?? LinuxErrno.IO,
        _ => null,
    };

    // ---- The start ----

    /// <summary>
    /// Writes what Linux leaves on a new process's stack, in pages of its own: the number of arguments, the pointers
    /// to them and to the environment, each list ended by a null, and the auxiliary vector.
    /// </summary>
    private long WriteInitialBlock()
    {
        const long PageSizeEntry = 6, UserEntry = 11, EffectiveUserEntry = 12, GroupEntry = 13, EffectiveGroupEntry = 14, RandomEntry = 25;

        // (musl's RILICA_AT_THREADS, which is none of Linux's: any thread may call a library, and has a thread pointer)
        const long ThreadsEntry = 0x10000;
        const int RandomSize = 16;

        byte[][] arguments = [.. Arguments.Select(HostProcess.BytesOf)];
        byte[][] environment = [.. EnvironmentVariables.Select(static v => Encoding.UTF8.GetBytes($"{v.Key}={v.Value}\0"))];
        (long Type, long Value)[] auxiliary =
        [
            (PageSizeEntry, PageSize), (UserEntry, _user.User), (EffectiveUserEntry, _user.EffectiveUser),
            (GroupEntry, _user.Group), (EffectiveGroupEntry, _user.EffectiveGroup),
            (RandomEntry, 0), .. TakesHostAddresses ? [(ThreadsEntry, 1L)] : ReadOnlySpan<(long, long)>.Empty, (0, 0),
        ];

        long words = 1 + arguments.Length + 1 + environment.Length + 1 + auxiliary.Length * 2;
        long size = words * 8 + RandomSize + arguments.Sum(static a => (long)a.Length) + environment.Sum(static e => (long)e.Length);
        long block;
        lock (_lock)
        {
            block = Map(size, ProtectionReadWrite, MapPrivate | MapAnonymous, descriptor: -1, offset: 0);
        }

        if (block < 0)
        {
            throw new InvalidOperationException("There is no memory for the program's arguments and environment (LinearMemory.Maximum says how far that of a program grows that has one of its own).");
        }

        long word = block, text = block + words * 8;
        void Word(long value)
        {
            _memory.WriteInt64(word, value);
            word += 8;
        }

        void Strings(byte[][] strings)
        {
            foreach (byte[] bytes in strings)
            {
                Word(text);
                _memory.Write(text, bytes);
                text += bytes.Length;
            }

            Word(0);
        }

        long random = text;
        Random(_memory.GetSpan(random, RandomSize));
        text += RandomSize;

        Word(arguments.Length);
        Strings(arguments);
        Strings(environment);
        foreach (var (type, value) in auxiliary)
        {
            Word(type);
            Word(type == RandomEntry ? random : value);
        }

        return block;
    }

    // ---- Clocks, random bytes, waiting ----

    private const long NanosecondsPerSecond = 1_000_000_000;

    /// <summary>
    /// The clock that a number names. The time that processors have worked for a process or a thread has a number made of
    /// theirs too (<c>clock_getcpuclockid</c>, <c>pthread_getcpuclockid</c>); there is one here for who asks.
    /// </summary>
    private int ClockOf(long number)
    {
        const int OfProcess = 2, OfThread = 6;
        int clock = (int)number, owner = ~(clock >> 3);
        return (clock & 7) switch
        {
            OfProcess when owner == 0 || owner == _processId => 2,
            OfThread when owner == 0 || owner == ThreadId => 3,
            _ => clock,
        };
    }

    /// <summary>A clock's time in nanoseconds, or null for a clock there is none of.</summary>
    private long? Now(int clock) => clock switch
    {
        // CLOCK_REALTIME and its coarse one
        0 or 5 => (_time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100,

        // CLOCK_PROCESS_CPUTIME_ID and CLOCK_THREAD_CPUTIME_ID
        2 or 3 when _time == TimeProvider.System => HostKernel.GetProcessorTime(ofThread: clock == 3),

        // The monotonic ones and the time since the start
        1 or 2 or 3 or 4 or 6 or 7 => (long)((Int128)(_time.GetTimestamp() - _started) * NanosecondsPerSecond / _time.TimestampFrequency),
        _ => null,
    };

    private long GetClock(long clock, long time)
    {
        if (Now(ClockOf(clock)) is not { } now)
        {
            return Error(LinuxErrno.Invalid);
        }

        var span = _memory.GetSpan(time, 16);
        BinaryPrimitives.WriteInt64LittleEndian(span, now / NanosecondsPerSecond);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], now % NanosecondsPerSecond);
        return 0;
    }

    /// <summary>
    /// What the process, the thread that asks or the children of the process have used (<c>struct rusage</c>). With a clock
    /// of the host's own that is the clock's time and nothing else: all the rest differs from one run to the next.
    /// </summary>
    private void ReadUsage(int of, Span<long> usage)
    {
        usage.Clear();
        if (_time == TimeProvider.System)
        {
            HostKernel.GetUsage(of, usage);
        }
        else if (of != HostKernel.UsageOfChildren && Now(2) is { } now)
        {
            (usage[0], usage[1]) = (now / NanosecondsPerSecond, now % NanosecondsPerSecond / 1000);
        }
    }

    private long GetUsage(long of, long usage)
    {
        if (of is < HostKernel.UsageOfChildren or > HostKernel.UsageOfThread)
        {
            return Error(LinuxErrno.Invalid);
        }

        Span<long> values = stackalloc long[HostKernel.UsageFields];
        ReadUsage((int)of, values);
        for (int i = 0; i < values.Length; i++)
        {
            _memory.WriteInt64(usage + i * sizeof(long), values[i]);
        }

        return 0;
    }

    /// <summary>
    /// For how long processors have worked for the process and for its children, by code of their own and by the system's
    /// (<c>struct tms</c>), and what a clock says that goes on by itself: all in hundredths of a second.
    /// </summary>
    private long GetTimes(long times)
    {
        Span<long> usage = stackalloc long[HostKernel.UsageFields];
        for (int i = 0; times != 0 && i < 4; i += 2)
        {
            ReadUsage(i == 0 ? HostKernel.UsageOfProcess : HostKernel.UsageOfChildren, usage);
            _memory.WriteInt64(times + i * sizeof(long), usage[0] * 100 + usage[1] / 10_000);
            _memory.WriteInt64(times + (i + 1) * sizeof(long), usage[2] * 100 + usage[3] / 10_000);
        }

        return Now(1)!.Value / (NanosecondsPerSecond / 100);
    }

    private long GetClockResolution(long clock, long resolution)
    {
        if (Now(ClockOf(clock)) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (resolution != 0)
        {
            var span = _memory.GetSpan(resolution, 16);
            span.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(span[8..], ClockOf(clock) switch
            {
                0 or 5 => 100,
                2 or 3 when _time == TimeProvider.System => HostKernel.ProcessorTimeResolution,
                _ => Math.Clamp(NanosecondsPerSecond / _time.TimestampFrequency, 1, NanosecondsPerSecond - 1),
            });
        }

        return 0;
    }

    /// <summary>Reads a <c>struct timespec</c>, or null for one that is no time to wait for.</summary>
    private Int128? ReadTime(long time)
    {
        long seconds = _memory.ReadInt64(time), nanoseconds = _memory.ReadInt64(time + 8);
        return seconds < 0 || nanoseconds is < 0 or >= NanosecondsPerSecond ? null : (Int128)seconds * NanosecondsPerSecond + nanoseconds;
    }

    /// <summary>Has the thread wait for a time to pass: false when another thread ended the wait.</summary>
    private bool WaitFor(Int128 nanoseconds)
    {
        var waits = Sleep == s_sleep ? CurrentThread?.Waits : null;

        // (in parts of no more than a thread can sleep for)
        while (nanoseconds > 0)
        {
            var part = Int128.Min(nanoseconds, (Int128)int.MaxValue * 1_000_000);
            var time = TimeSpan.FromTicks((long)((part + 99) / 100));
            if (waits is null)
            {
                Sleep(time);
            }
            else if (!waits.Sleep(time))
            {
                return false;
            }

            nanoseconds -= part;
        }

        return true;
    }

    private long SleepFor(long clock, long flags, long request)
    {
        const long Absolute = 1;
        if (Now(ClockOf(clock)) is not { } now || ReadTime(request) is not { } time)
        {
            return Error(LinuxErrno.Invalid);
        }

        return WaitFor((flags & Absolute) != 0 ? time - now : time) ? 0 : Error(LinuxErrno.Interrupted);
    }

    private long GetRandom(long buffer, long length)
    {
        var bytes = _memory.GetSpan(buffer, (int)Math.Clamp(length, 0, MaximumTransfer));
        Random(bytes);
        return bytes.Length;
    }

    // ---- Signals ----

    private const int SignalCount = 64;
    private const int SignalActionSize = 32;

    /// <summary>What the program set for each signal (<c>struct sigaction</c> as the kernel has it), to tell it again.</summary>
    private readonly byte[]?[] _signalActions = new byte[]?[SignalCount + 1];

    /// <summary>The signals that the thread says it does not take. (Those that call a library have them in common.)</summary>
    private long SignalMask
    {
        get => CurrentThread?.SignalMask ?? _signalMaskOfCallers;
        set
        {
            if (CurrentThread is { } thread)
            {
                thread.SignalMask = value;
            }
            else
            {
                _signalMaskOfCallers = value;
            }
        }
    }

    private long _signalMaskOfCallers;

    private long SetSignalAction(long signal, long action, long previous, long maskSize)
    {
        const int Kill = 9, Stop = 19;
        if (signal is < 1 or > SignalCount || maskSize != 8 || (action != 0 && signal is Kill or Stop))
        {
            return Error(LinuxErrno.Invalid);
        }

        byte[]? changed = action != 0 ? _memory.GetSpan(action, SignalActionSize).ToArray() : null;
        if (previous != 0)
        {
            _memory.Write(previous, _signalActions[signal] ?? new byte[SignalActionSize]);
        }

        if (changed is not null)
        {
            _signalActions[signal] = changed;
        }

        return 0;
    }

    private long SetSignalMask(long how, long mask, long previous, long maskSize)
    {
        const long Block = 0, Unblock = 1, Set = 2;
        if (maskSize != 8)
        {
            return Error(LinuxErrno.Invalid);
        }

        long before = SignalMask;
        if (mask != 0)
        {
            long value = _memory.ReadInt64(mask);
            switch (how)
            {
                case Block:
                    SignalMask |= value;
                    break;
                case Unblock:
                    SignalMask &= ~value;
                    break;
                case Set:
                    SignalMask = value;
                    break;
                default:
                    return Error(LinuxErrno.Invalid);
            }
        }

        if (previous != 0)
        {
            _memory.WriteInt64(previous, before);
        }

        return 0;
    }

    /// <summary>
    /// A signal the program sends itself. One that ends a process ends the program, as Linux does where no handler is
    /// set; one that has a handler cannot be sent, since the host does not call it.
    /// </summary>
    private long Kill(long signal)
    {
        const long Ignore = 1;
        const long Child = 17, Continue = 18, Urgent = 23, WindowChange = 28;
        const long Stop = 19, TerminalStop = 20, TerminalInput = 21, TerminalOutput = 22;
        if (signal is < 0 or > SignalCount)
        {
            return Error(LinuxErrno.Invalid);
        }

        long handler = signal != 0 && _signalActions[signal] is { } action ? BinaryPrimitives.ReadInt64LittleEndian(action) : 0;
        if (signal == 0 || handler == Ignore)
        {
            return 0;
        }

        if (handler != 0 || signal is Stop or TerminalStop or TerminalInput or TerminalOutput)
        {
            Log($"Rilica.LinuxSyscalls: the signal {signal} is not sent: a program has no signals here");
            return Error(LinuxErrno.NotImplemented);
        }

        return signal is Child or Continue or Urgent or WindowChange ? 0 : throw new LinuxExitException(128 + (int)signal);
    }

    /// <summary>
    /// What a call answers that found the other end of a pipe or of a socket closed: the error, or nothing any more where
    /// the program is a process, which the signal for it (<c>SIGPIPE</c>) ends (<c>yes | head</c>), and has not said that
    /// this is to be ignored, or kept from it. (It is told the error where it has a handler, which the host does not call.)
    /// </summary>
    internal long AnswerClosedPipe(long number, long c, long d)
    {
        const int Pipe = 13;
        const long NoSignal = 0x4000;
        bool isSent = number switch
        {
            64 or 66 or 71 => true, // write, writev, sendfile
            206 => (d & NoSignal) == 0, // sendto
            211 => (c & NoSignal) == 0, // sendmsg
            _ => false,
        };
        bool isDefault = _signalActions[Pipe] is not { } action || BinaryPrimitives.ReadInt64LittleEndian(action) == 0;
        return IsTheProcess && isSent && isDefault && (SignalMask & (1L << (Pipe - 1))) == 0
            ? throw new LinuxExitException(128 + Pipe)
            : Error(LinuxErrno.BrokenPipe);
    }

    // ---- The system ----

    /// <summary>The further groups of the program's user (<c>getgroups</c>).</summary>
    private long GetGroups(long count, long groups)
    {
        const int Maximum = 65536;
        if (count is < 0 or > int.MaxValue)
        {
            return Error(LinuxErrno.Invalid);
        }

        return !HasOwners ? 0
            : HostKernel.GetGroups(MemoryMarshal.Cast<byte, uint>(count == 0 ? [] : _memory.GetSpan(groups, (int)Math.Min(count, Maximum) * 4)));
    }

    private long GetSystemName(long buffer)
    {
        const int FieldSize = 65;
        string[] fields = ["Linux", "rilica", "6.6.0", "#1 Rilica", "aarch64", "(none)"];
        var name = _memory.GetSpan(buffer, FieldSize * fields.Length);
        name.Clear();
        for (int i = 0; i < fields.Length; i++)
        {
            Encoding.UTF8.GetBytes(fields[i], name[(i * FieldSize)..]);
        }

        return 0;
    }

    /// <summary>The limits of the process: none, and none can be set but that on descriptors.</summary>
    private long Limits(long process, long resource, long changed, long previous)
    {
        if (process != 0 && process != _processId)
        {
            return Error(LinuxErrno.NoProcess);
        }

        if (resource is < 0 or > 15)
        {
            return Error(LinuxErrno.Invalid);
        }

        const long Descriptors = 7;
        var (limit, highest) = resource == Descriptors ? (_descriptorLimit, _highestDescriptorLimit) : (ulong.MaxValue, ulong.MaxValue);
        if (changed != 0)
        {
            ulong newLimit = (ulong)_memory.ReadInt64(changed), newHighest = (ulong)_memory.ReadInt64(changed + 8);
            if (newLimit > newHighest)
            {
                return Error(LinuxErrno.Invalid);
            }

            if (resource != Descriptors || newHighest > highest)
            {
                return Error(LinuxErrno.NotPermitted);
            }

            (_descriptorLimit, _highestDescriptorLimit) = (newLimit, newHighest);
        }

        if (previous != 0)
        {
            _memory.WriteInt64(previous, (long)limit);
            _memory.WriteInt64(previous + 8, (long)highest);
        }

        return 0;
    }
}
