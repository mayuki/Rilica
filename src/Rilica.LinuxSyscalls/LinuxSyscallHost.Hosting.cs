using System.Runtime.ExceptionServices;

namespace Rilica.LinuxSyscalls;

// A program that an application runs inside of its own process (HostedProgram). It is a program as one that is run (Run), on
// a thread of its own, with the streams of the application, and signals that the application sends it; and when it has
// ended, all is given back that it had.
public sealed unsafe partial class LinuxSyscallHost
{
    /// <summary>
    /// The number that the first process has: twice what any of Linux's may have (<c>PID_MAX_LIMIT</c>), so that no thread has it
    /// either (<see cref="NumberOf"/>). Each run has one of its own: a program makes names of it that are to be nobody else's
    /// (<c>/tmp/x.1234</c>), and one that finds its number in a file takes it for another process that has ended.
    /// </summary>
    private const int FirstHostedProcess = 1 << 23;
    private static int s_hosted;

    /// <summary>For how long a stream of the application's may take to leave off, once the program has ended.</summary>
    private static readonly TimeSpan s_streamPatience = TimeSpan.FromSeconds(1);

    /// <summary>The threads of the program that an application runs, from before its first one is there.</summary>
    private ThreadGroup? _hosted;
    private ProgramInstance? _instance;

    /// <summary>Whether an application runs the program.</summary>
    internal bool IsHosted => _hosted is not null;

    /// <summary>The number of the process that has the locks on files which the program takes (<c>fcntl</c>), or its own in one that runs several.</summary>
    private int LockingProgram => IsHosted ? _processId : Environment.ProcessId;

    /// <summary>What is told with which code the program has ended, or what went wrong, once all is given back.</summary>
    private Action<int, Exception?>? _whenGone;
    private (int ExitCode, Exception? Error) _end;

    /// <summary>A host for one run of a program (<see cref="StartHosted"/>).</summary>
    internal static LinuxSyscallHost CreateForHosted() => new(new HostProgramMemory(), readsProcessInput: false);

    private static int NextHostedProcess() => FirstHostedProcess + (Interlocked.Increment(ref s_hosted) & (FirstHostedProcess - 1));

    /// <summary>Starts a program on a thread of its own.</summary>
    /// <param name="create">What makes the program's data.</param>
    /// <param name="whenGone">What is told of the program's end. It is not called where this throws.</param>
    internal void StartHosted(string name, delegate*<ProgramInstance> create, ProgramOptions options, Action<int, Exception?> whenGone)
    {
        TakeSurroundings();
        (_family, _processId) = (new ProgramFamily(this), NextHostedProcess());
        (_group, _session) = HostKernel.HasProcesses ? (HostKernel.GetGroup(0), HostKernel.GetSession(0)) : (_processId, _processId);
        (HasNetwork, StartsProcesses) = (options.HasNetwork, options.StartsProcesses);
        if (options.Network is { } network)
        {
            Network = network;
            SystemDescriptors = new EmulatedDescriptors(options.SystemSockets, network) { RefuseSystem = HasNetwork ? null : RefuseNetwork };
        }

        EnvironmentVariables.Clear();
        foreach (var (variable, value) in options.EnvironmentVariables)
        {
            EnvironmentVariables[variable] = value;
        }

        if (options.Mounts.Count > 0)
        {
            Mount(options.Mounts, options.WorkingDirectory);
        }
        else if (options.WorkingDirectory is { } directory)
        {
            CurrentDirectory = Path.GetFullPath(directory);
        }

        Arguments.Add(options.ProgramName ?? name);
        Arguments.AddRange(options.Arguments);
        Log = options.Log ?? Log;
        SetStream(0, options.StandardInput);
        if (options.StandardOutput is { } output)
        {
            SetStream(1, output);
        }

        if (options.StandardError is { } error)
        {
            SetStream(2, error);
        }

        _hosted = new ThreadGroup(this);
        if (!TryBegin(name, create, whenGone))
        {
            throw new InvalidOperationException($"The system has no thread for the program {name}.");
        }
    }

    /// <summary>Has the program begin on a thread of its own: false where the system has none.</summary>
    /// <inheritdoc cref="StartHosted" path="/param"/>
    private bool TryBegin(string name, delegate*<ProgramInstance> create, Action<int, Exception?> whenGone)
    {
        UnwindOnce();

        // (as with the program's own threads, there may be a thread with a smaller stack where one with a larger is refused)
        return (!HostKernel.HasLimitOfAddresses && TryStart(LargestEnlargedStackSize)) || TryStart(LeastStackSize);

        bool TryStart(int stackSize)
        {
            var thread = new Thread(() => RunHosted(create), stackSize) { IsBackground = true, Name = name };
            _whenGone = whenGone;
            try
            {
                thread.UnsafeStart();
                return true;
            }
            catch (Exception exception) when (exception is OutOfMemoryException or ThreadStartException)
            {
                _whenGone = null;
                return false;
            }
        }
    }

    /// <summary>
    /// The state of a program that is all of the process (<see cref="IsTheProcess"/>), for its first thread to run. Nothing gives it
    /// back: threads that compute use it until the process ends.
    /// </summary>
    internal ProgramInstance CreateInstance(delegate*<ProgramInstance> create)
    {
        _instance = create();
        _instance.Host = this;
        return _instance;
    }

    private void RunHosted(delegate*<ProgramInstance> create)
    {
        HostedProgram? next = null;
        do
        {
            var program = _hosted!;
            try
            {
                if (next is not null)
                {
                    MakeWay(next.Name);
                    create = next.Create;
                }

                var instance = CreateInstance(create);
                instance.Blocks = new ProgramBlocks();
                _end = (Run(instance.Run), null);
            }
            catch (Exception exception)
            {
                _end = (0, exception);

                // (one that could not even begin has the timer yet of the program whose place it has taken)
                program.End(0);
            }

            next = program.Successor?.Program;
        }
        while (next is not null);

        if (!HasParent)
        {
            _family!.EndOthers();
        }

        // (the application goes on with its streams once it is told of the end)
        EndStreams(s_streamPatience);
        Dispose();
    }

    /// <summary>
    /// Takes from the process what was the program's alone, which has ended for another one in its place (<c>execve</c>): its memory, its handlers
    /// of signals, and the descriptors that it wants closed then. This is its first thread, on which the other one runs.
    /// </summary>
    private void MakeWay(string name)
    {
        // (the others run no code of the program's any more, and are about to end)
        SpinWait.SpinUntil(() => Volatile.Read(ref _users) == 1);
        int[] closed;
        lock (_lock)
        {
            closed = [.. _closedOnExecute];
        }

        foreach (int descriptor in closed)
        {
            CloseUnasked(() => Close(descriptor));
        }

        lock (_signalLock)
        {
            _hasHandlers = false;
            for (int signal = 1; signal <= SignalSet.Count; signal++)
            {
                _signalActions[signal] = _signalActions[signal].IsIgnored ? SignalAction.OfIgnored : default;
            }
        }

        lock (_lock)
        {
            _segments = null;
            _memory.Dispose();
        }

        _instance?.GiveBack();
        _instance = null;
        Thread.CurrentThread.Name = name;
    }

    /// <summary>Gives the first thread of a program the signals that had come to the one that asked for it (<c>execve</c>).</summary>
    private void TakeSignalsOver(ProgramThread first)
    {
        lock (_signalLock)
        {
            _signals -= first.Signals.Pending.TakeFrom(first.Group.PendingOfFirst);
        }

        // (also where there are none: what tells of signals is not to keep the program that has ended)
        TellSignalQueues();
    }

    /// <summary>The name of the program that has taken the place of the first one last, or null where none has.</summary>
    internal string? NameOfLatest => _hosted?.Program?.Name;

    /// <summary>Gives back what the program had, and tells of its end: the last of its threads has ended.</summary>
    private void EndHosted()
    {
        if (IsHosted)
        {
            _instance?.GiveBack();

            // (it knows the program that has started this one, and that one the one before: they are not to stay for each other)
            var whenGone = _whenGone;
            _whenGone = null;
            whenGone?.Invoke(_end.ExitCode, _end.Error);
        }
    }

    /// <summary>Sends the program a signal from outside, or ends it.</summary>
    internal void SendToHosted(int signal) => SendToHosted(new SignalInfo(signal, SignalInfo.ByUser, Environment.ProcessId, _user.User));

    private void SendToHosted(in SignalInfo signal)
    {
        if (signal.Number == SignalSet.Kill)
        {
            // (another program may take the place of the one that is there just now)
            for (var program = _hosted; program is not null && !program.End(128 + signal.Number, signal: signal.Number); program = program.Successor)
            {
            }
        }
        else if (_hosted is { IsOver: false } program)
        {
            Raise(signal, program);
        }
    }
}
