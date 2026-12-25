using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>Fills a buffer with bytes that cannot be foreseen.</summary>
public delegate void LinuxRandomSource(Span<byte> buffer);

/// <summary>
/// What a program built for Linux on AArch64 asks of its kernel, as one process with one thread needs it: its
/// arguments and environment, memory, files under one directory of the host, the standard streams, clocks and random
/// bytes. The program is one that <c>rilica compile</c> made of its bitcode and musl's (<c>eng/musl</c>), with the
/// imports of the module <c>env</c> bound to <see cref="SyscallImports"/>.
/// </summary>
/// <remarks>
/// <para>
/// The program calls a static method, which finds its host by the thread: the one that <see cref="Run"/> or
/// <see cref="Enter"/> made the thread's, or <see cref="Default"/> for a thread that has none.
/// </para>
/// <para>
/// There are no other threads and processes, and no signals: a handler is taken and never called. A system call that
/// is not here answers <c>ENOSYS</c> and is told to <see cref="Log"/>.
/// </para>
/// <para>
/// Several threads may make system calls of one host, as libraries that share <see cref="Default"/> do on threads of
/// their own: the host answers one at a time, and one that waits (a sleep, a read of the standard input) keeps the
/// others waiting.
/// </para>
/// <para>
/// A path is kept under <see cref="RootDirectory"/> by its text alone (<c>..</c> does not leave it). A symbolic link
/// of the host's file system is followed wherever it leads: the directory given to a program should hold none that
/// leave it.
/// </para>
/// </remarks>
public sealed partial class LinuxSyscallHost : IDisposable
{
    /// <summary>The program's process and its one thread, and its user and group, which is not the one that may do anything.</summary>
    private const int ProcessId = 1, UserId = 1000;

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
        _started = _time.GetTimestamp();
        _descriptors =
        [
            new StreamDescriptor(Console.OpenStandardInput(), !Console.IsInputRedirected),
            new StreamDescriptor(Console.OpenStandardOutput(), !Console.IsOutputRedirected),
            new StreamDescriptor(Console.OpenStandardError(), !Console.IsErrorRedirected),
        ];
    }

    /// <summary>The host of the threads that entered none: a program that is called from any thread has its host here.</summary>
    public static LinuxSyscallHost? Default { get; set; }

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
        set => _descriptors[0] = new StreamDescriptor(value, isTerminal: false);
    }

    /// <summary>What the program writes as its standard output: the process's, until it is set.</summary>
    public Stream StandardOutput
    {
        get => StandardStream(1);
        set => _descriptors[1] = new StreamDescriptor(value, isTerminal: false);
    }

    /// <summary>What the program writes as its standard error: the process's, until it is set.</summary>
    public Stream StandardError
    {
        get => StandardStream(2);
        set => _descriptors[2] = new StreamDescriptor(value, isTerminal: false);
    }

    /// <summary>The clocks the program reads: the system's, until it is set.</summary>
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

    /// <summary>How the program waits for a time to pass: the thread sleeps, until it is set.</summary>
    public Action<TimeSpan> Sleep { get; set; } = Thread.Sleep;

    /// <summary>What is told of the system calls that are not here, once for each: a line of the process's standard error, until it is set.</summary>
    public Action<string> Log { get; set; } = Console.Error.WriteLine;

    private Stream StandardStream(int descriptor) =>
        (_descriptors[descriptor] as StreamDescriptor)?.Stream ?? throw new InvalidOperationException("The program closed the stream.");

    /// <summary>
    /// Runs the program's start (the exported <c>_start_c</c> of <c>crt1.o</c>) with this host as the thread's, and
    /// returns the code the program ended with: what its <c>main</c> returned or it passed to <c>exit</c>, or 128 and
    /// the number of the signal it ended itself by (134 for <c>abort</c>).
    /// </summary>
    /// <param name="start">The start, which takes the address of the arguments, the environment and the auxiliary vector.</param>
    public int Run(Action<long> start)
    {
        using var scope = Enter();
        try
        {
            start(WriteInitialBlock());
            return 0;
        }
        catch (LinuxExitException exit)
        {
            return exit.ExitCode;
        }
        finally
        {
            foreach (var descriptor in _descriptors)
            {
                if (descriptor is StreamDescriptor { Stream: { CanWrite: true } stream })
                {
                    stream.Flush();
                }
            }
        }
    }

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
        for (int i = 0; i < _descriptors.Count; i++)
        {
            if (_descriptors[i] is not StreamDescriptor)
            {
                _descriptors[i]?.Dispose();
                _descriptors[i] = null;
            }
        }

        _memory.Dispose();
    }

    private static long Error(LinuxErrno errno) => -(long)errno;

    /// <summary>What an exception of the host's own work is to the program, or null for one that is not the program's to see.</summary>
    internal static LinuxErrno? ErrnoOf(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => LinuxErrno.NoEntry,
        UnauthorizedAccessException => LinuxErrno.Access,
        PathTooLongException => LinuxErrno.NameTooLong,

        // A pointer of the program's that is outside its memory
        TrapException => LinuxErrno.Fault,
        NotSupportedException => LinuxErrno.NotSupported,
        ObjectDisposedException => LinuxErrno.BadDescriptor,
        ArgumentException => LinuxErrno.Invalid,

        // (an error that .NET has no exception of its own for carries the system's number: a full disk, a pipe that is closed)
        IOException { HResult: > 0 and < 134 } when OperatingSystem.IsLinux() => (LinuxErrno)exception.HResult,
        IOException => LinuxErrno.IO,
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
        const int RandomSize = 16;

        byte[][] arguments = [.. Arguments.Select(static a => Encoding.UTF8.GetBytes(a + "\0"))];
        byte[][] environment = [.. EnvironmentVariables.Select(static v => Encoding.UTF8.GetBytes($"{v.Key}={v.Value}\0"))];
        (long Type, long Value)[] auxiliary =
        [
            (PageSizeEntry, PageSize), (UserEntry, UserId), (EffectiveUserEntry, UserId), (GroupEntry, UserId), (EffectiveGroupEntry, UserId),
            (RandomEntry, 0), (0, 0),
        ];

        long words = 1 + arguments.Length + 1 + environment.Length + 1 + auxiliary.Length * 2;
        long size = words * 8 + RandomSize + arguments.Sum(static a => (long)a.Length) + environment.Sum(static e => (long)e.Length);
        long block;
        lock (_lock)
        {
            block = Map(size, MapPrivate | MapAnonymous);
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

    private static void WriteTime(Span<byte> time, long ticks)
    {
        var (seconds, rest) = Math.DivRem(ticks, TimeSpan.TicksPerSecond);
        if (rest < 0)
        {
            (seconds, rest) = (seconds - 1, rest + TimeSpan.TicksPerSecond);
        }

        BinaryPrimitives.WriteInt64LittleEndian(time, seconds);
        BinaryPrimitives.WriteInt64LittleEndian(time[8..], rest * 100);
    }

    /// <summary>A clock's time in nanoseconds, or null for a clock there is none of.</summary>
    private long? Now(long clock) => clock switch
    {
        // CLOCK_REALTIME and its coarse one
        0 or 5 => (_time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100,

        // The monotonic ones and the time since the start. (The time the program has run for stands for the time its
        // processor has worked for it.)
        1 or 2 or 3 or 4 or 6 or 7 => (long)((Int128)(_time.GetTimestamp() - _started) * NanosecondsPerSecond / _time.TimestampFrequency),
        _ => null,
    };

    private long GetClock(long clock, long time)
    {
        if (Now((int)clock) is not { } now)
        {
            return Error(LinuxErrno.Invalid);
        }

        var span = _memory.GetSpan(time, 16);
        BinaryPrimitives.WriteInt64LittleEndian(span, now / NanosecondsPerSecond);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], now % NanosecondsPerSecond);
        return 0;
    }

    private long GetClockResolution(long clock, long resolution)
    {
        if (Now((int)clock) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (resolution != 0)
        {
            var span = _memory.GetSpan(resolution, 16);
            span.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(
                span[8..], (int)clock is 0 or 5 ? 100 : Math.Clamp(NanosecondsPerSecond / _time.TimestampFrequency, 1, NanosecondsPerSecond - 1));
        }

        return 0;
    }

    /// <summary>Reads a <c>struct timespec</c>, or null for one that is no time to wait for.</summary>
    private Int128? ReadTime(long time)
    {
        long seconds = _memory.ReadInt64(time), nanoseconds = _memory.ReadInt64(time + 8);
        return seconds < 0 || nanoseconds is < 0 or >= NanosecondsPerSecond ? null : (Int128)seconds * NanosecondsPerSecond + nanoseconds;
    }

    private void WaitFor(Int128 nanoseconds)
    {
        // (in parts of no more than a thread can sleep for)
        while (nanoseconds > 0)
        {
            var part = Int128.Min(nanoseconds, (Int128)int.MaxValue * 1_000_000);
            Sleep(TimeSpan.FromTicks((long)((part + 99) / 100)));
            nanoseconds -= part;
        }
    }

    private long SleepFor(long clock, long flags, long request)
    {
        const long Absolute = 1;
        if (Now((int)clock) is not { } now || ReadTime(request) is not { } time)
        {
            return Error(LinuxErrno.Invalid);
        }

        WaitFor((flags & Absolute) != 0 ? time - now : time);
        return 0;
    }

    private long GetRandom(long buffer, long length)
    {
        var bytes = _memory.GetSpan(buffer, (int)Math.Clamp(length, 0, MaximumTransfer));
        Random(bytes);
        return bytes.Length;
    }

    /// <summary>
    /// A wait on a word of memory, and the wake of those that wait. With one thread nobody waits when there is a
    /// wake, and nobody will end a wait but the time it is given.
    /// </summary>
    private long Futex(long address, long operation, long value, long timeout)
    {
        const long OperationMask = 0x7f, Wait = 0, Wake = 1;
        switch (operation & OperationMask)
        {
            case Wake:
                return 0;

            case Wait:
                if (_memory.ReadInt32(address) != (int)value)
                {
                    return Error(LinuxErrno.Again);
                }

                if (timeout == 0)
                {
                    throw new InvalidOperationException($"The program waits at 0x{address:x} for another thread, and there is none: it would wait forever.");
                }

                if (ReadTime(timeout) is not { } time)
                {
                    return Error(LinuxErrno.Invalid);
                }

                WaitFor(time);
                return Error(LinuxErrno.TimedOut);

            default:
                return Error(LinuxErrno.NotImplemented);
        }
    }

    // ---- Signals ----

    private const int SignalCount = 64;
    private const int SignalActionSize = 32;

    /// <summary>What the program set for each signal (<c>struct sigaction</c> as the kernel has it), to tell it again.</summary>
    private readonly byte[]?[] _signalActions = new byte[]?[SignalCount + 1];
    private long _signalMask;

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

        long before = _signalMask;
        if (mask != 0)
        {
            long value = _memory.ReadInt64(mask);
            switch (how)
            {
                case Block:
                    _signalMask |= value;
                    break;
                case Unblock:
                    _signalMask &= ~value;
                    break;
                case Set:
                    _signalMask = value;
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

    // ---- The system ----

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

    /// <summary>The limits of the process: none, and none can be set.</summary>
    private long Limits(long process, long resource, long changed, long previous)
    {
        if (process is not (0 or ProcessId))
        {
            return Error(LinuxErrno.NoProcess);
        }

        if (resource is < 0 or > 15)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (changed != 0)
        {
            return Error(LinuxErrno.NotPermitted);
        }

        if (previous != 0)
        {
            _memory.GetSpan(previous, 16).Fill(0xff);
        }

        return 0;
    }
}
