using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>Fills a buffer with bytes that cannot be foreseen.</summary>
public delegate void LinuxRandomSource(Span<byte> buffer);

/// <summary>
/// What a program built for Linux on AArch64 asks of its kernel, as a process that does not fork needs it: its arguments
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
/// A program can start others where <see cref="StartsProcesses"/> says so, but not a copy of itself (<c>fork</c>). It gets
/// the signals that it sends itself, those of its timer and those that tell of the processes that it has started. What
/// other processes send to this one (and Ctrl+C) it gets only where it is all of the process, which <c>rilica compile
/// --executable</c> and <c>--main</c> make it: a host that a caller makes leaves these to the application. A handler is
/// called at the end of a system call, where one waits, or before a read of a volatile variable. A system call that is not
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
/// sockets, with some limits (docs/design.md). The network is a program's where <see cref="HasNetwork"/> says so, and with
/// it the names of machines: those that the system finds, unless the program's own files name the servers to ask
/// (<c>/etc/resolv.conf</c>).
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
    private const int OnlyProcess = 1;

    /// <summary>The number of the program's user and of its group, where the system has none.</summary>
    internal const int OnlyUser = 1000;

    [ThreadStatic]
    private static LinuxSyscallHost? t_current;

    private readonly ProgramMemory _memory;
    private readonly Lock _lock = new();
    private HashSet<long> _unknown = [];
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

    /// <param name="readsProcessInput">Whether the program has the standard input of the process, which is opened for that.</param>
    /// <param name="hasProcessOutput">Whether it writes where the process does.</param>
    private LinuxSyscallHost(ProgramMemory memory, bool readsProcessInput = true, bool hasProcessOutput = true)
    {
        RuntimeBuild.Check(RuntimeBuild.Version);
        _memory = memory;
        _threadsOfLibraries = new ThreadGroup(this);
        _signalsOfOnlyThread = new ThreadSignals(this, null);
        _signalsOfCallers = new ThreadLocal<ThreadSignals>(MakeSignalsOfCaller);
        _started = _time.GetTimestamp();
        _descriptors = [null, null, null];
        if (!hasProcessOutput)
        {
            return;
        }

        _descriptors[1] = OpenProcessFile(1) ?? ProcessOutput(1, !Console.IsOutputRedirected);
        _descriptors[2] = OpenProcessFile(2) ?? ProcessOutput(2, !Console.IsErrorRedirected);
        _descriptors[0] = readsProcessInput ? OpenProcessFile(0) : null;
        if (_descriptors[0] is null && readsProcessInput)
        {
            SetProcessInput(OpenStandardInput(), !Console.IsInputRedirected, HostKernel.HasTerminals ? new SafeFileHandle(0, ownsHandle: false) : null);
        }

        if (OperatingSystem.IsWindows())
        {
            FindProcessConsole();
        }

        if (HostProcess.ClosedStreams != 0)
        {
            CloseStreams(HostProcess.ClosedStreams);
        }
    }

    /// <summary>Has those of the process's streams be of its console that are.</summary>
    private void FindProcessConsole()
    {
        if (HostProcess.IsTheProgram)
        {
            StandardStreams.WatchEnd();
        }

        var streams = _descriptors.ConvertAll(static open => (open as StreamDescriptor is { IsTerminal: true, Stream: var stream }) ? stream : null);
        if (streams.Exists(static stream => stream is not null) && ConsoleTerminal.OfProcess is { } console)
        {
            SetProcessConsole(console, CollectionsMarshal.AsSpan(streams));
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

    /// <summary>
    /// A standard stream of the process's that is a file, which the program can then go to any place in, or null for one that
    /// is anything else.
    /// </summary>
    private Descriptor? OpenProcessFile(int number) => HostKernel.OpenStandardFile(number) is not { } file ? null
        : ProcessFile(file, number == 0 ? StandardStreams.OpenInput() : StandardStreams.OpenOutput(number));

    /// <summary>What the program writes to where the process does: by the system's descriptor where that is a terminal, which can be read as well.</summary>
    private static StreamDescriptor ProcessOutput(int number, bool isTerminal) => new(number, StandardStreams.OpenOutput(number), isTerminal, isOfTheSystem: true)
    {
        Handle = isTerminal && HostKernel.HasTerminals ? new SafeFileHandle(number, ownsHandle: false) : null,
    };

    /// <summary>
    /// What the program has for a file of the process's. Two descriptors of one open file (<c>&gt; out 2&gt;&amp;1</c>) are one
    /// thing where the host keeps for the system what they have in common, as if the program had made one of the other.
    /// </summary>
    private SystemFile ProcessFile(SafeFileHandle file, Stream stream)
    {
        var made = new SystemFile(file, HostKernel.GetAccess(file), hostPath: "", stream);
        foreach (var open in _descriptors)
        {
            if (open is SystemFile other && (other.CanRead, other.CanWrite) == (made.CanRead, made.CanWrite) && HostKernel.AreOfOneOpenFile(other.Handle, file))
            {
                return other;
            }
        }

        return made;
    }

    /// <summary>Has the program read or write a file as a standard stream of the process's own.</summary>
    /// <param name="stream">What the host's caller finds in its place (<see cref="StandardInput"/> and the like).</param>
    internal void SetProcessFile(int number, SafeFileHandle file, Stream stream) => _descriptors[number] = ProcessFile(file, stream);

    /// <summary>Has the program read a stream as the process's own standard input, which is waited for where it has nothing.</summary>
    /// <param name="handle">The system's descriptor of it, which the program reads then in place of the stream.</param>
    internal void SetProcessInput(Stream stream, bool isTerminal, SafeFileHandle? handle = null)
    {
        _descriptors[0] = new StreamDescriptor(0, stream, isTerminal, isOfTheSystem: true) { Handle = handle };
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

    /// <summary>
    /// Where the program's random bytes come from: the system's generator, until it is set. This is what <c>getrandom</c> gives, and on
    /// Windows also <c>/dev/random</c> and <c>/dev/urandom</c>. Elsewhere these are the system's own devices. One thread of the program calls it at a time.
    /// </summary>
    public LinuxRandomSource Random { get; set; } = HostKernel.FillWithRandom;

    /// <summary>Held while <see cref="Random"/> is called, and not the host's own lock: it may take long, for many bytes or by an application's source.</summary>
    private Lock _randomLock = new();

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
        foreach (var (variable, value) in ProgramOptions.VariablesOfProcess())
        {
            EnvironmentVariables[variable] = value;
        }

        if (_descriptors[1] is StreamDescriptor { IsConsole: true })
        {
            // (Windows does not say what its consoles are. They know the sequences of this one)
            EnvironmentVariables.TryAdd("TERM", "xterm-256color");
        }

        _processId = Environment.ProcessId;
        if (HostKernel.HasUsers)
        {
            (HasOwners, _user) = (true, HostKernel.GetUser());
        }

        HasNetwork = HasSurroundings = StartsProcesses = true;
        RootDirectory = FileSystemRoot;
        try
        {
            string directory = Environment.CurrentDirectory;
            if (HasDrives)
            {
                CurrentDirectory = directory;
            }
            else
            {
                // (the system has just told where it is, without links: there is nothing to follow or to look for)
                _currentDirectory = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
            }
        }
        catch (IOException)
        {
            // The process's directory was removed: the program is at the root
        }
    }

    private Stream StandardStream(int descriptor) =>
        _descriptors[descriptor] switch
        {
            StreamDescriptor standard => standard.Stream,
            SystemFile { StandardStream: { } stream } => stream,
            _ => throw new InvalidOperationException("The stream is closed."),
        };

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
        var first = new ProgramThread(_hosted ?? new ThreadGroup(this), IsTheProcess || _hosted is not null ? _processId : NumberOf(Environment.CurrentManagedThreadId));
        first.Signals.Mask = _blockedAtStart;
        first.Group.Add(first);
        t_thread = first;
        first.SystemNumber = HostKernel.NumberOfThread;
        if (first.Group.Program is not null)
        {
            TakeSignalsOver(first);
        }

        if (IsTheProcess)
        {
            // (the program's memory is there until the process ends, as its threads are)
            _program = first.Group;
            _ = TryUse();
            if (HostKernel.LeavesBlockedToFirstThread)
            {
                Keep(_blockedAtStart);
            }
        }

        try
        {
            start(WriteInitialBlock(HasParent ? null : TakeUser()));
            first.Group.End(0);
        }
        catch (Exception exception) when (LeavesTogether(first, exception))
        {
            throw new UnreachableException();
        }
        catch (ThreadExitException exit)
        {
            // (the others go on, unless it is their end that has ended this one)
            return first.Group.WaitForEnd(first, exit.ExitCode);
        }
        catch (LinuxExitException exit)
        {
            first.Group.End(exit.ExitCode, signal: exit.Signal);
        }
        finally
        {
            first.Group.End(0);
            t_thread = previous;
            FlushStandardStreams();
        }

        return first.Group.WaitForEnd(first, 0);
    }

    /// <summary>
    /// Has the streams that the caller set write what they keep. The system's own keep nothing, and a thread of the program
    /// may be stuck in a write to one of them for as long as nobody reads.
    /// </summary>
    private void FlushStandardStreams()
    {
        for (int i = 0; i < _descriptors.Count; i++)
        {
            if (_descriptors[i] is StreamDescriptor { IsOfTheSystem: false, Channel: null, Stream: { CanWrite: true } stream })
            {
                // (another thread may be in its last write yet)
                lock (stream)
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

    /// <summary>Whether a library has this host, whose paths C# code writes, and not a program.</summary>
    private bool _isLibrary;

    /// <summary>What a program with all files of Windows can know for a path as its user writes them, and otherwise null.</summary>
    private WindowsUser? _windowsUser;

    private WindowsUser? TakeUser() => _windowsUser = !HasDrives || _isLibrary ? null : new WindowsUser(_currentDirectory, parts =>
        parts is [[var letter, ':']] ? Environment.GetLogicalDrives().Any(drive => drive[0] == letter) ? true : null
        : HostPathOf(parts) is var path && IsElsewhere(path) ? DirectoryAt(path) switch { LinuxErrno.None => true, LinuxErrno.NotDirectory => false, _ => null }
        : !IsOfTheProgramAlone(path) && Path.Exists(path) ? Directory.Exists(path)
        : null, WithLongNames, EnvironmentVariables.ContainsKey("GATEWAY_INTERFACE"));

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
        _isLibrary = true;
        initialize(WriteInitialBlock(null));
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
        lock (_signalLock)
        {
            _childListener?.Dispose();
        }

        ForgetChildren();
        using var end = LeaveTerminals();

        // (a thread of the program may be opening a file yet)
        lock (_lock)
        {
            // (the standard streams are the caller's to go on with, who is no program that has started this one)
            foreach (var descriptor in _descriptors.Where(descriptor => descriptor is not null && (!descriptor.StaysOpen || HasParent)).Distinct())
            {
                CloseUnasked(() => descriptor!.Leave(this));
            }

            for (int i = 0; i < _descriptors.Count; i++)
            {
                _descriptors[i] = _descriptors[i] is { StaysOpen: true } standard && !HasParent ? standard : null;
            }

            if (IsHosted)
            {
                HostKernel.EndLocks(LockingProgram);
            }
        }

        EndStreams(TimeSpan.Zero);
        if (!HasParent)
        {
            SystemDescriptors.Dispose();
        }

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

    /// <summary>The auxiliary vector that the program was started with, as it has it in its memory.</summary>
    private byte[] _auxiliaryVector = [];

    /// <summary>
    /// Writes what Linux leaves on a new process's stack, in pages of its own: the number of arguments, the pointers
    /// to them and to the environment, each list ended by a null, and the auxiliary vector.
    /// </summary>
    /// <param name="user">What tells a program of arguments and variables that are paths as Windows writes them.</param>
    private long WriteInitialBlock(WindowsUser? user)
    {
        const long PageSizeEntry = 6, UserEntry = 11, EffectiveUserEntry = 12, GroupEntry = 13, EffectiveGroupEntry = 14, CapabilitiesEntry = 16, RandomEntry = 25,
            MoreCapabilitiesEntry = 26;

        // (musl's RILICA_AT_THREADS, which is none of Linux's: any thread may call a library, and has a thread pointer)
        const long ThreadsEntry = 0x10000;
        const int RandomSize = 16;

        byte[][] arguments = _given?.Arguments ?? [.. (user?.TakeArguments(Arguments) ?? Arguments.AsEnumerable()).Select(HostProcess.BytesOf)];
        byte[][] environment = _given?.Variables ?? VariablesFor(user);

        int entries = TakesHostAddresses ? 10 : 9;
        long words = 1 + arguments.Length + 1 + environment.Length + 1 + entries * 2;
        long size = words * 8 + RandomSize;
        foreach (byte[] argument in arguments)
        {
            size += argument.Length;
        }

        foreach (byte[] variable in environment)
        {
            size += variable.Length;
        }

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

        void Entry(long type, long value)
        {
            Word(type);
            Word(value);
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
        FillWithRandom(_memory.GetWritableSpan(random, RandomSize));
        text += RandomSize;

        Word(arguments.Length);
        Strings(arguments);
        Strings(environment);
        long vector = word;
        Entry(PageSizeEntry, PageSize);
        Entry(UserEntry, _user.User);
        Entry(EffectiveUserEntry, _user.EffectiveUser);
        Entry(GroupEntry, _user.Group);
        Entry(EffectiveGroupEntry, _user.EffectiveGroup);
        Entry(CapabilitiesEntry, MachineCpu.Capabilities);
        Entry(MoreCapabilitiesEntry, MachineCpu.MoreCapabilities);
        Entry(RandomEntry, random);
        if (TakesHostAddresses)
        {
            Entry(ThreadsEntry, 1);
        }

        Entry(0, 0);
        Debug.Assert(word == random);
        _auxiliaryVector = _memory.GetSpan(vector, (int)(word - vector)).ToArray();
        return block;
    }

    /// <summary>The program's environment as it has it in its memory: each variable with its value, ended by a null.</summary>
    private byte[][] VariablesFor(WindowsUser? user)
    {
        byte[][] variables = new byte[EnvironmentVariables.Count][];
        int count = 0;
        foreach (var (name, value) in EnvironmentVariables)
        {
            variables[count++] = Encoding.UTF8.GetBytes($"{name}={user?.TakeVariable(value) ?? value}\0");
        }

        return variables;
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
        1 or 2 or 3 or 4 or 6 or 7 => NanosecondsOf(_time.GetTimestamp() - _started),
        _ => null,
    };

    /// <summary>A time in nanoseconds, which the system's clock counts anyway, but for Windows' (a program may ask some million times a second).</summary>
    private long NanosecondsOf(long ticks) =>
        _time.TimestampFrequency is var frequency && frequency == NanosecondsPerSecond ? ticks : (long)((Int128)ticks * NanosecondsPerSecond / frequency);

    private long GetClock(long clock, long time)
    {
        if (Now(ClockOf(clock)) is not { } now)
        {
            return Error(LinuxErrno.Invalid);
        }

        var span = _memory.GetWritableSpan(time, 16);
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
            var span = _memory.GetWritableSpan(resolution, 16);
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

    /// <summary>Has the thread wait for a time to pass: false when that was ended before, with how much is left.</summary>
    private bool WaitFor(Int128 nanoseconds, out Int128 left)
    {
        // (in parts of no more than a thread can sleep for)
        Int128 longest = (Int128)int.MaxValue * 1_000_000;
        var thread = CurrentSignals;
        long begun = Stopwatch.GetTimestamp();
        for (left = nanoseconds; left > 0;)
        {
            var part = Int128.Min(left, longest);
            var time = TimeSpan.FromTicks((long)((part + 99) / 100));
            if (Sleep != s_sleep)
            {
                Sleep(time);
                left -= part;
                continue;
            }

            bool isInterrupted = !thread.Waits.Sleep(time);
            left = Int128.Max(nanoseconds - (Int128)Stopwatch.GetElapsedTime(begun).Ticks * 100, 0);
            if (isInterrupted && thread.EndsWait())
            {
                return false;
            }
        }

        return true;
    }

    /// <param name="remaining">Where it goes how much was left of a time that a signal has ended, or 0.</param>
    private long SleepFor(long clock, long flags, long request, long remaining)
    {
        const long Absolute = 1;
        if (Now(ClockOf(clock)) is not { } now || ReadTime(request) is not { } time)
        {
            return Error(LinuxErrno.Invalid);
        }

        bool isAbsolute = (flags & Absolute) != 0;
        if (WaitFor(isAbsolute ? time - now : time, out var left))
        {
            return 0;
        }

        if (remaining != 0 && !isAbsolute)
        {
            _memory.WriteInt64(remaining, (long)(left / NanosecondsPerSecond));
            _memory.WriteInt64(remaining + 8, (long)(left % NanosecondsPerSecond));
        }

        return Error(LinuxErrno.Interrupted);
    }

    private long GetRandom(long buffer, long length, uint flags)
    {
        // (none of which changes anything here: the bytes are always there, and one source is as good as the other)
        const uint NonBlocking = 1, Random = 2, Insecure = 4;
        if ((flags & ~(NonBlocking | Random | Insecure)) != 0 || (flags & (Random | Insecure)) == (Random | Insecure))
        {
            return Error(LinuxErrno.Invalid);
        }

        var bytes = _memory.GetWritableSpan(buffer, (int)Math.Clamp(length, 0, MaximumTransfer));
        FillWithRandom(bytes);
        return bytes.Length;
    }

    private void FillWithRandom(Span<byte> bytes)
    {
        lock (_randomLock)
        {
            Random(bytes);
        }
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
            : HostKernel.GetGroups(MemoryMarshal.Cast<byte, uint>(count == 0 ? [] : _memory.GetWritableSpan(groups, (int)Math.Min(count, Maximum) * 4)));
    }

    private long GetSystemName(long buffer)
    {
        const int FieldSize = 65;
        string[] fields = ["Linux", HasSurroundings ? SystemNames.MachineName : OwnName, "6.6.0", "#1 Rilica", "aarch64", "(none)"];
        var name = _memory.GetWritableSpan(buffer, FieldSize * fields.Length);
        name.Clear();
        for (int i = 0; i < fields.Length; i++)
        {
            byte[] text = Encoding.UTF8.GetBytes(fields[i]);
            text.AsSpan(0, Math.Min(text.Length, FieldSize - 1)).CopyTo(name[(i * FieldSize)..]);
        }

        return 0;
    }

    /// <summary>
    /// The limits of the process: none but that of the stack, and none can be set but that on descriptors and that on what is
    /// left of a process that a signal ends (<c>RLIMIT_CORE</c>); any may be set to what it is. A program that recurses asks
    /// for that of the stack to know how far the addresses of its variables may come from where it began. With addresses of
    /// the host that is the stack of the thread that asks. In a memory of its own it is what the linker gave it, which the
    /// host does not know: it is told what an executable has, and Linux gives a process.
    /// </summary>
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

        const long Stack = 3, Core = 4, Descriptors = 7;
        bool isOfTheSystem = resource == Core && IsTheProcess && HostKernel.HasLimits;
        var (limit, highest) = resource switch
        {
            Stack => (TakesHostAddresses && HostKernel.GetStackBounds() is var (low, high) ? (ulong)(high - low) : 8 << 20, ulong.MaxValue),
            Core => isOfTheSystem ? HostKernel.GetLimitOfCore() : _limitOfCore,
            Descriptors => (_descriptorLimit, _highestDescriptorLimit),
            _ => (ulong.MaxValue, ulong.MaxValue),
        };
        if (changed != 0)
        {
            ulong newLimit = (ulong)_memory.ReadInt64(changed), newHighest = (ulong)_memory.ReadInt64(changed + 8);
            if (newLimit > newHighest)
            {
                return Error(LinuxErrno.Invalid);
            }

            if (isOfTheSystem)
            {
                if (HostKernel.SetLimitOfCore(newLimit, newHighest) is < 0 and var error)
                {
                    return error;
                }
            }
            else if ((newLimit, newHighest) != (limit, highest))
            {
                if (resource is not (Core or Descriptors) || newHighest > highest)
                {
                    return Error(LinuxErrno.NotPermitted);
                }

                if (resource == Core)
                {
                    _limitOfCore = (newLimit, newHighest);
                }
                else
                {
                    (_descriptorLimit, _highestDescriptorLimit) = (newLimit, newHighest);
                }
            }
        }

        if (previous != 0)
        {
            _memory.WriteInt64(previous, (long)limit);
            _memory.WriteInt64(previous + 8, (long)highest);
        }

        return 0;
    }
}
