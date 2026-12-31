using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// The threads that a program starts itself, and how they end: one alone, or all of them with the program.
public sealed unsafe partial class LinuxSyscallHost
{
    /// <summary>
    /// The least stack that a thread is given. What a program asks for is what its machine code would need, and what musl
    /// gives one that asks for none (128 KiB) is little for that too. The frames of methods are larger, above all before
    /// the JIT has optimized them, and .NET works on the same stack, its JIT among it. This is what a thread has with
    /// glibc, for which most programs are written, and memory is taken for no more of it than is used.
    /// </summary>
    private const int LeastStackSize = 8 << 20;

    /// <summary>
    /// How many times what a thread asks for it is given, and up to what size: one that recurses until its 8 MiB are full
    /// has as much here as the first thread of a program (<c>HostProcess</c>). Beyond that it is given what it asks for,
    /// since a system with little memory may refuse a thread with a stack larger than that. Where the process may have only
    /// so many addresses, a thread has what it asks for: larger stacks would leave none for .NET itself.
    /// </summary>
    private const int StackSizeFactor = 32, LargestEnlargedStackSize = 256 << 20;

    /// <summary>What is known of the thread that asks, where it is one of a program: null where it merely calls a library.</summary>
    [ThreadStatic]
    private static ProgramThread? t_thread;

    /// <summary>The threads that libraries started. They go on until they end themselves, or the host is disposed.</summary>
    private readonly ThreadGroup _threadsOfLibraries;

    /// <summary>The host itself until it is disposed, and its threads that are there: the last one gives the memory back.</summary>
    private int _users = 1;

    /// <summary>The thread that asks, if it is one of a program of this host.</summary>
    private ProgramThread? CurrentThread => t_thread is { } thread && thread.Group.Host == this ? thread : null;

    /// <summary>A thread that a program started, or the first one of a program that is run (<see cref="Run"/>).</summary>
    private sealed class ProgramThread(ThreadGroup group, long number)
    {
        public ThreadGroup Group { get; } = group;

        /// <summary>What it has of the program's signals, and what another thread ends its waits by.</summary>
        public ThreadSignals Signals { get; } = new(group.Host, group);

        /// <summary>What the program knows the thread by.</summary>
        public long Number { get; } = number;

        /// <summary>
        /// What the system knows it by, which it says itself as it begins (<see cref="HostKernel.NumberOfThread"/>): who has just
        /// started it and asks waits a moment for that. Null for one that never began.
        /// </summary>
        public int? SystemNumber
        {
            get => SpinWait.SpinUntil(() => Volatile.Read(ref _systemNumber) != 0, TimeSpan.FromSeconds(1)) ? _systemNumber : null;
            set => Volatile.Write(ref _systemNumber, value ?? 0);
        }

        private int _systemNumber;

        /// <summary>The name that the program gave it, or the thread that started it: bytes, which need not be UTF-8.</summary>
        public byte[]? Name { get; set; }

        /// <summary>Whether it runs no code of the program any more. With the lock of the group's threads.</summary>
        public bool HasLeft { get; set; }
    }

    /// <summary>
    /// The threads that end together: those of a program, or those of the libraries. The first one that ends the program
    /// says with what.
    /// </summary>
    private sealed class ThreadGroup(LinuxSyscallHost host)
    {
        private readonly List<ProgramThread> _threads = [];

        /// <summary>
        /// All numbers that a thread of the program has had. (.NET gives those of threads that are over again, so there are no more
        /// than there were threads at once.) With the lock of the threads.
        /// </summary>
        private readonly HashSet<long> _numbers = [];

        /// <summary>What the threads have that call a library and are none of its own: each keeps its own itself.</summary>
        private readonly List<WeakReference<ThreadSignals>> _callers = [];

        private bool _hasEnded;
        private int _exitCode;
        private ExceptionDispatchInfo? _error;
        private IntervalTimer? _timer;

        /// <summary>
        /// Where the program looks whether a signal has come (<c>__rilica_look_for_signals</c>): one place for each library
        /// that has set a handler. With the lock of the signals.
        /// </summary>
        private readonly List<long> _lookedAt = [];

        /// <summary>
        /// The number of the last signal for which the threads are to look, which is written there: a thread that has
        /// looked for it does not ask the host again before the next one.
        /// </summary>
        private int _look;

        public LinuxSyscallHost Host { get; } = host;

        /// <summary>What the threads run, where another program has asked for it to be in its place (<c>execve</c>), or null for the first one.</summary>
        public HostedProgram? Program { get; init; }

        /// <summary>The threads of the program in whose favour this one has ended, or null.</summary>
        public ThreadGroup? Successor { get; private set; }

        /// <summary>Those that have the signals of the process now. With the lock of the signals.</summary>
        public ThreadGroup Latest
        {
            get
            {
                var latest = this;
                while (latest.Successor is { } next)
                {
                    latest = next;
                }

                return latest;
            }
        }

        /// <summary>The signals that have come to the program, for any of its threads.</summary>
        public PendingSignals Pending { get; } = new();

        /// <summary>Those that its first thread has from the beginning: they had come to the thread that asked for the program (<c>execve</c>).</summary>
        public PendingSignals PendingOfFirst { get; } = new();

        /// <summary>
        /// Which threads those of them are for that the others leave to them (<see cref="LeaveTo"/>). What is said here of a
        /// signal that was taken means nothing. With the lock of the signals.
        /// </summary>
        private readonly List<(ulong Signal, ThreadSignals Thread)> _chosen = [];

        /// <summary>The program's timer (<c>setitimer</c>).</summary>
        public IntervalTimer Timer => LazyInitializer.EnsureInitialized(ref _timer, () => new IntervalTimer(RaiseAlarm));

        /// <summary>Sets the program's timer, as <see cref="IntervalTimer.Set"/>: one that has ended has none any more.</summary>
        public (TimeSpan Left, TimeSpan Interval) SetTimer(TimeSpan first, TimeSpan interval)
        {
            var before = Timer.Set(first, interval);
            if (HasEnded)
            {
                // (another thread has ended the program since this call began, and may have stopped the timer before it was set)
                _ = Timer.Set(default, default);
            }

            return before;
        }

        private void RaiseAlarm()
        {
            if (!IsOver)
            {
                Host.Raise(new SignalInfo(SignalSet.Alarm, SignalInfo.ByKernel), this);
            }
        }

        /// <summary>
        /// Whether there is anything that sends a signal to a thread that waits for one: another thread, the program's
        /// timer, a process that it has started, or, where the program is a process, whoever ends that, and where an
        /// application runs it, the application.
        /// </summary>
        /// <remarks>
        /// One that waits asks for this before it looks what has come: where there is none, all that they sent is there by
        /// then. Asked for afterwards, it would miss what the last of them sent in between. (The threads come before the
        /// timer for the same reason: the last of them may set it and end.)
        /// </remarks>
        public bool HasSenders =>
            Host.IsTheProcess || Host._hosted == this || Volatile.Read(ref Host._hearing) == this || (Host.TakesHostAddresses && (this == Host._threadsOfLibraries || Count > 1)) || _timer is { IsSet: true };

        public bool HasEnded => Volatile.Read(ref _hasEnded);

        /// <summary>Whether the process has ended with the program, so that no signal is for it any more.</summary>
        public bool IsOver => HasEnded && Successor is null;

        /// <summary>The signal that has ended the program, or 0 where it was not one.</summary>
        public int EndedBy { get; private set; }

        public int Count
        {
            get
            {
                lock (_threads)
                {
                    return _threads.Count;
                }
            }
        }

        public void Add(ProgramThread thread)
        {
            lock (_threads)
            {
                _threads.Add(thread);
                _numbers.Add(thread.Number);
            }
        }

        public void Remove(ProgramThread thread)
        {
            lock (_threads)
            {
                _threads.Remove(thread);
                Monitor.PulseAll(_threads);
            }
        }

        public void AddCaller(ThreadSignals caller)
        {
            lock (_threads)
            {
                _callers.RemoveAll(static caller => !caller.TryGetTarget(out _));
                _callers.Add(new(caller));
            }
        }

        /// <summary>What all the threads have, the first one's first.</summary>
        private IEnumerable<ThreadSignals> AllSignals()
        {
            foreach (var thread in _threads)
            {
                yield return thread.Signals;
            }

            foreach (var caller in _callers)
            {
                if (caller.TryGetTarget(out var signals))
                {
                    yield return signals;
                }
            }

            if (this == Host._threadsOfLibraries && !Host.TakesHostAddresses)
            {
                yield return Host._signalsOfOnlyThread;
            }
        }

        /// <summary>
        /// The thread that a signal is for: one that waits for just that, or the first that does not block it, or none. One
        /// that waits goes before one that computes, as that one takes a signal at its next system call only.
        /// </summary>
        /// <param name="sender">The thread that sends it, whose system call ends just after.</param>
        public ThreadSignals? FindTaker(ulong signal, ThreadSignals? sender = null)
        {
            lock (_threads)
            {
                ThreadSignals? taker = null;
                bool IsNearASystemCall(ThreadSignals signals) => signals == sender || signals.IsWaiting;
                foreach (var signals in AllSignals())
                {
                    if ((signals.Awaited & signal) != 0)
                    {
                        return signals;
                    }

                    if (IsFor(signals, signal) && (taker is null || (IsNearASystemCall(signals) && !IsNearASystemCall(taker))))
                    {
                        taker = signals;
                    }
                }

                return taker;
            }
        }

        /// <summary>
        /// Has the other threads leave a signal of the program's to the one that it is for (<see cref="FindTaker"/>), if that
        /// one is sure to look soon: it waits, and is woken, or it is the sender. One that computes may not look for long, and
        /// then whoever looks first takes it. After the signal is counted, and with the lock of the signals.
        /// </summary>
        /// <param name="isAnother">Whether one of the kind waits already, which another thread may have been woken for.</param>
        /// <returns>
        /// The threads to be woken for it: that one, or else all that take it. Any of them may be about to wait. It has looked for
        /// signals then, and is not seen to wait yet: nothing but a request would end its wait (<see cref="WaitInterruption"/>).
        /// </returns>
        public List<ThreadSignals> LeaveTo(ThreadSignals? taker, ulong signal, ThreadSignals? sender = null, bool isAnother = false)
        {
            if (!isAnother)
            {
                _chosen.RemoveAll(one => one.Signal == signal);
            }

            // (a thread leaves its wait, and looks then whether there is a signal. Here it is the other way round, so that one of
            // the two sees the other)
            Interlocked.MemoryBarrier();
            if (taker is null || !(taker == sender || taker.IsWaiting || (taker.Awaited & signal) != 0))
            {
                lock (_threads)
                {
                    return [.. AllSignals().Where(signals => IsFor(signals, signal))];
                }
            }

            if (!_chosen.Contains((signal, taker)))
            {
                _chosen.Add((signal, taker));
            }

            return [taker];
        }

        /// <summary>Whether a thread has a handler called for a signal, or whatever else it does, wherever it is just now.</summary>
        private static bool IsFor(ThreadSignals signals, ulong signal) => !signals.IsHeld && (signals.Mask & signal) == 0;

        /// <summary>Whom a signal is left to that takes it still, or null.</summary>
        public ThreadSignals? FindChosen(ulong signal)
        {
            foreach (var (left, taker) in _chosen)
            {
                if (left == signal && taker.Takes(signal))
                {
                    return taker;
                }
            }

            return null;
        }

        /// <summary>Which of the program's signals a thread is not to take, since they are for others that do.</summary>
        public ulong LeftToOthers(ThreadSignals thread)
        {
            ulong others = 0, own = 0;
            foreach (var (signal, taker) in _chosen)
            {
                if (taker == thread)
                {
                    own |= signal;
                }
                else if (taker.Takes(signal))
                {
                    others |= signal;
                }
            }

            return others & ~own;
        }

        /// <summary>Leaves nothing to a thread that has ended.</summary>
        public void LeaveNothingTo(ThreadSignals thread) => _chosen.RemoveAll(one => one.Thread == thread);

        /// <summary>Whether one of some signals has come to the program or to one of its threads, which nobody has taken.</summary>
        public bool HasCome(ulong signals)
        {
            lock (_threads)
            {
                return (Pending.Set & signals) != 0 || AllSignals().Any(thread => (thread.Pending.Set & signals) != 0);
            }
        }

        /// <summary>Whether a signal has come that one of the threads takes at its next system call.</summary>
        public bool IsAnyDeliverable
        {
            get
            {
                lock (_threads)
                {
                    return AllSignals().Any(static signals => signals.Deliverable != 0);
                }
            }
        }

        public void AddLookedAt(long address)
        {
            if (!_lookedAt.Contains(address))
            {
                _lookedAt.Add(address);
            }
        }

        /// <summary>
        /// Has the program make a system call where it next reads a variable that a handler may have written, for a thread
        /// that may only compute. With the lock of the signals, which the program's memory is not given back without.
        /// </summary>
        public void HaveProgramLook()
        {
            _look = _look == int.MaxValue ? 1 : _look + 1;
            TellProgram(_look);
        }

        /// <summary>
        /// A thread has looked, and has taken what was its own: the number for which it need not look again. No thread
        /// looks any more once nobody has a signal to take. With the lock of the signals.
        /// </summary>
        public int EndLook()
        {
            if (HasEnded)
            {
                // (since this system call began: the next look ends the thread)
                return 0;
            }

            if (IsAnyDeliverable)
            {
                return _look;
            }

            TellProgram(0);
            return 0;
        }

        private void TellProgram(int look)
        {
            foreach (long address in Host._hasMemory ? _lookedAt : [])
            {
                MemoryMarshal.Write(Host._memory.GetWritableSpan(address, sizeof(int)), look);
            }
        }

        /// <summary>Forgets a signal that has come to the program or to one of its threads, and says how often it had.</summary>
        public int Forget(int signal)
        {
            lock (_threads)
            {
                return Pending.Forget(signal) + AllSignals().Sum(signals => signals.Pending.Forget(signal));
            }
        }

        public ProgramThread? Find(long number)
        {
            lock (_threads)
            {
                return _threads.Find(thread => thread.Number == number);
            }
        }

        /// <summary>Whether a thread has the number, or one had it that is over.</summary>
        public bool HasHad(long number)
        {
            lock (_threads)
            {
                return _numbers.Contains(number);
            }
        }

        /// <summary>
        /// Ends the program, if it has not ended. Nothing of the host's can stop a thread: one that waits is woken, and
        /// each ends at its next system call, or where it looks for signals.
        /// </summary>
        /// <param name="error">What went wrong in a thread that is not the first one.</param>
        /// <param name="signal">The signal that ends it, if one does.</param>
        /// <returns>Whether it had not.</returns>
        public bool End(int exitCode, Exception? error = null, int signal = 0)
        {
            lock (_threads)
            {
                if (_hasEnded)
                {
                    return false;
                }

                (_exitCode, EndedBy) = (exitCode, signal);
                _error = error is null ? null : ExceptionDispatchInfo.Capture(error);
                Volatile.Write(ref _hasEnded, true);
                Monitor.PulseAll(_threads);
            }

            _ = EndThreads();
            Host.EndStartedPrograms();
            return true;
        }

        /// <summary>
        /// Ends the program as <see cref="End"/> does, if it has not ended, but not its process: that goes on with another program, which has
        /// the signals that nobody has taken, the timer, and the news of the processes that were started.
        /// </summary>
        /// <param name="asking">What the thread has that asks for this, whose own signals the other program's first thread has.</param>
        public bool EndFor(ThreadGroup successor, ThreadSignals asking)
        {
            lock (Host._signalLock)
            {
                lock (_threads)
                {
                    if (_hasEnded)
                    {
                        return false;
                    }

                    Successor = successor;
                    Volatile.Write(ref _hasEnded, true);
                    Monitor.PulseAll(_threads);
                }

                Host._signals -= successor.Pending.TakeFrom(Pending) + successor.PendingOfFirst.TakeFrom(asking.Pending);
                Host._hosted = successor;
                _ = Interlocked.CompareExchange(ref Host._hearing, successor, this);
            }

            var (left, interval) = EndThreads();
            if (left != default)
            {
                _ = successor.SetTimer(left, interval);
            }

            return true;
        }

        /// <summary>Wakes the threads, for which the program has ended: what the timer was set to.</summary>
        private (TimeSpan Left, TimeSpan Interval) EndThreads()
        {
            // (not with the lock, which the timer's thread takes to find who is to be told, and a thread as it ends)
            var timer = Timer.Set(default, default);
            ProgramThread[] threads;
            lock (_threads)
            {
                threads = [.. _threads];
            }

            lock (Host._signalLock)
            {
                HaveProgramLook();
            }

            foreach (var thread in threads)
            {
                thread.Signals.Waits.Request();
            }

            return timer;
        }

        /// <summary>
        /// The code that the program ended with, for its first thread, which has ended: once another thread ends the
        /// program, or the last one has ended.
        /// </summary>
        /// <param name="ownCode">What the first thread ended with, which it is where no other says anything.</param>
        public int WaitForEnd(ProgramThread first, int ownCode)
        {
            lock (_threads)
            {
                first.HasLeft = true;
                Monitor.PulseAll(_threads);
                while (!_hasEnded && _threads.Count > 1)
                {
                    Monitor.Wait(_threads);
                }
            }

            End(ownCode);
            _error?.Throw();
            return _exitCode;
        }

        /// <summary>Waits until none of the threads runs code of the program that has ended, which this one does not either from now on.</summary>
        public void WaitForOthers(ProgramThread thread)
        {
            lock (_threads)
            {
                thread.HasLeft = true;
                Monitor.PulseAll(_threads);
                while (_threads.Exists(static other => !other.HasLeft))
                {
                    Monitor.Wait(_threads);
                }
            }
        }
    }

    /// <summary>
    /// Starts a thread, which is one of .NET's, for a program or a library whose pointers are addresses of the host. It
    /// does not keep the process from ending, as a native one does not.
    /// </summary>
    /// <param name="method">The method that it runs, of one argument (<c>rilica.method.address</c>).</param>
    /// <param name="stackSize">The stack that the program asks for.</param>
    /// <returns>The thread's number.</returns>
    private long StartThread(long method, long argument, long stackSize)
    {
        int size = (int)Math.Clamp(stackSize, LeastStackSize, int.MaxValue);
        int enlarged = HostKernel.HasLimitOfAddresses ? size : (int)Math.Max(size, Math.Min(Math.Min(stackSize, size) * StackSizeFactor, LargestEnlargedStackSize));
        long number = StartThreadWithStack(method, argument, enlarged);

        // There may be a thread all the same where one with a larger stack is refused: the system counts all that a stack
        // may become (vm.overcommit_memory=2), or a limit of addresses came later (prlimit)
        return number == Error(LinuxErrno.Again) && enlarged > size ? StartThreadWithStack(method, argument, size) : number;
    }

    private long StartThreadWithStack(long method, long argument, int stackSize)
    {
        if (!TakesHostAddresses)
        {
            return Error(LinuxErrno.NotImplemented);
        }

        var creator = CurrentThread;
        ProgramThread started = null!;
        var thread = new Thread(() => RunThread(started, method, argument), stackSize) { IsBackground = true };
        started = new ProgramThread(creator?.Group ?? _threadsOfLibraries, NumberOf(thread.ManagedThreadId)) { Name = creator?.Name };
        started.Signals.Mask = CurrentSignals.Mask;
        if (!TryUse())
        {
            return Error(LinuxErrno.Again);
        }

        UnwindOnce();
        started.Group.Add(started);
        try
        {
            // (what flows from one thread to the next in C# is nothing to C)
            thread.UnsafeStart();
        }
        catch (Exception exception) when (exception is OutOfMemoryException or ThreadStartException)
        {
            started.Group.Remove(started);
            EndUse();
            return Error(LinuxErrno.Again);
        }

        return started.Number;
    }

    private static readonly Lock s_unwinding = new();
    private static bool s_hasUnwound;

    /// <summary>Has the runtime unwind the stack for the first time before there is a second thread of the program's.</summary>
    /// <remarks>
    /// The .NET of a Linux distribution may use the system's libunwind, and that of Ubuntu 26.04 does. From 1.8 on, that library
    /// opens a pipe when it first checks an address, and has no lock there (<c>_write_validate</c> of
    /// <c>src/mi/Gaddress_validator.c</c>, 1.8.3): of two threads that come to it at once, one can close the pipe that the other
    /// is about to use. The other's step fails, which ends the process with "Internal CLR error. (0x80131506)". The runtime
    /// unwinds for an exception, and to go on in optimized code in the middle of a loop, which is what threads that have just
    /// started soon do: of a program that starts 16 at once, one run in 80 ended so. What other threads the process has when a
    /// library starts its first is not known here.
    /// </remarks>
    private static void UnwindOnce()
    {
        if (s_hasUnwound || !OperatingSystem.IsLinux())
        {
            return;
        }

        lock (s_unwinding)
        {
            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
            }

            s_hasUnwound = true;
        }
    }

    private void RunThread(ProgramThread thread, long method, long argument)
    {
        t_thread = thread;
        thread.SystemNumber = HostKernel.NumberOfThread;
        try
        {
            using var scope = Enter();
            if (_instance is { } program)
            {
                program.CreateThread().RunThread(method, argument);
            }
            else
            {
                ((delegate*<long, void>)method)(argument);
            }
        }
        catch (Exception exception) when (LeavesTogether(thread, exception))
        {
            throw new UnreachableException();
        }
        catch (ThreadExitException)
        {
        }
        catch (LinuxExitException exit) when (thread.Group != _threadsOfLibraries)
        {
            thread.Group.End(exit.ExitCode, signal: exit.Signal);
        }
        catch (Exception exception) when (thread.Group != _threadsOfLibraries && !IsTheProcess)
        {
            // What a signal would end the program by is for whoever runs the program to see. (In a process of its own, and
            // in a library, nobody catches it: it ends the process.)
            thread.Group.End(0, exception);
        }
        finally
        {
            thread.Group.Remove(thread);
            EndSignalsOf(thread.Signals);
            EndUse();
        }
    }

    /// <summary>
    /// Has a thread that is to leave its functions, because the program that an application runs has ended, wait until all others are to
    /// as well. This is asked where an exception is looked for a handler, before anything is left.
    /// </summary>
    /// <remarks>
    /// A thread that computes goes on until its next system call, and may use what is on the stacks of the others: were these gone, it
    /// would end the application (<see cref="EndProcess"/>).
    /// </remarks>
    /// <returns>False: the exception is for the handlers after this.</returns>
    private bool LeavesTogether(ProgramThread thread, Exception exception)
    {
        if (IsHosted && thread.Group != _threadsOfLibraries && (exception is not ThreadExitException || thread.Group.HasEnded))
        {
            _ = exception is LinuxExitException exit ? thread.Group.End(exit.ExitCode, signal: exit.Signal) : thread.Group.End(0, exception);
            thread.Group.WaitForOthers(thread);
        }

        return false;
    }

    /// <summary>The threads of the program that is all of the process (<see cref="IsTheProcess"/>), once it runs.</summary>
    private ThreadGroup? _program;

    /// <summary>
    /// Ends the program that is all of the process, unless it has ended: it may be one of its threads that says so or any
    /// other, which goes on.
    /// </summary>
    private void EndProgram(int exitCode)
    {
        if (_program is not { } program || !program.End(exitCode))
        {
            return;
        }

        // (a stream of the caller's may fail, which is for the caller to see: the thread that is here has nobody who would)
        Exception? error = null;
        try
        {
            using (this)
            {
                FlushStandardStreams();
            }
        }
        catch (Exception exception)
        {
            error = exception;
        }

        HostProcess.End(exitCode, error);
    }

    /// <summary>
    /// Whether the thread is one of the program that is all of the process, and what is thrown ends that, or the thread
    /// because the program has ended.
    /// </summary>
    internal bool EndsProcess(LinuxExitException exit) =>
        _program is { } program && CurrentThread?.Group == program && (exit is not ThreadExitException || program.HasEnded);

    /// <summary>
    /// Ends the program that is all of the process, if it has not ended, and keeps the thread that asks where it is.
    /// </summary>
    /// <remarks>
    /// Linux stops all threads of a process at once. One of .NET's cannot be stopped, and one that computes goes on until
    /// the process has ended, which takes a while. It may use what is on the stacks of the others: a thread that left its
    /// functions for the end, by an exception, would take that away.
    /// </remarks>
    internal long EndProcess(int exitCode)
    {
        EndProgram(exitCode);
        HostProcess.Stay();
        throw new UnreachableException();
    }

    /// <summary>Has a thread keep the memory of the programs: false once the host is disposed.</summary>
    private bool TryUse()
    {
        for (int users = Volatile.Read(ref _users); users > 0;)
        {
            int before = Interlocked.CompareExchange(ref _users, users + 1, users);
            if (before == users)
            {
                return true;
            }

            users = before;
        }

        return false;
    }

    private void EndUse()
    {
        if (Interlocked.Decrement(ref _users) == 0)
        {
            _signalsOfCallers.Dispose();
            lock (_signalLock)
            {
                _hasMemory = false;
            }

            _memory.Dispose();
            EndHosted();
        }
    }

    /// <summary>Whether the program's memory is there. It is given back by whoever uses it last, and a signal may come even then.</summary>
    private bool _hasMemory = true;

    // ---- What a program asks of its threads ----

    /// <summary><c>PR_SET_NAME</c> and <c>PR_GET_NAME</c>, and the bytes of a name with the zero that ends it.</summary>
    private const long SetName = 15, GetName = 16;
    private const int NameSize = 16;

    /// <summary>Gives the thread a name, which a debugger and the system's own tools show too.</summary>
    private long SetThreadName(long name)
    {
        var bytes = new List<byte>(NameSize);
        for (byte b; bytes.Count < NameSize - 1 && (b = _memory.GetSpan(name + bytes.Count, 1)[0]) != 0;)
        {
            bytes.Add(b);
        }

        Thread.CurrentThread.Name = Encoding.UTF8.GetString([.. bytes]);
        CurrentThread?.Name = [.. bytes];
        return 0;
    }

    /// <summary>The thread's name, which is the program's for one that was given none.</summary>
    private long GetThreadName(long name)
    {
        byte[] text = CurrentThread?.Name ?? Encoding.UTF8.GetBytes(Thread.CurrentThread.Name ?? Path.GetFileName(Arguments.Count > 0 ? Arguments[0] : ""));
        var bytes = _memory.GetWritableSpan(name, NameSize);
        bytes.Clear();
        text.AsSpan(0, Math.Min(text.Length, NameSize - 1)).CopyTo(bytes);
        return 0;
    }

    /// <summary>
    /// Which processors a thread may run on, a bit for each: as many as .NET says that the process has, and one for a
    /// program with a memory of its own, which can start no threads.
    /// </summary>
    private long GetProcessors(long thread, long size, long mask)
    {
        int count = TakesHostAddresses ? Environment.ProcessorCount : 1, bytes = (count + 63) / 64 * 8;
        if (size < bytes || size % 8 != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var bits = _memory.GetWritableSpan(mask, bytes);
        bits.Clear();
        for (int i = 0; i < count; i++)
        {
            bits[i / 8] |= (byte)(1 << (i % 8));
        }

        return bytes;
    }
}
