using System.Buffers.Binary;
using System.Numerics;

namespace Rilica.LinuxSyscalls;

// Signals: which have come, who takes them, and what a wait does that one ends.
//
// A signal that comes is noted (Raise), and a thread that waits is woken. A program is interrupted nowhere else: a thread
// takes a signal at the end of a system call. The host cannot call a handler, since a program with a memory of its own
// has no address for it, so the call answers that there is one, and the C library calls it (eng/musl/src/signal/sigaction.c):
// it asks what is to be called, calls it, says that it has returned, and then answers what the system call gave or makes
// that call once more.
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// What a system call answers when there is a handler to be called first, and by what the library asks for it, says
    /// that it has returned, and has a signal come that an instruction of the program is the cause of.
    /// </summary>
    private const long SignalAnswer = long.MinValue + 4, TakeSignal = long.MinValue + 5, EndSignal = long.MinValue + 6, Fault = long.MinValue + 7,
        LookForSignals = long.MinValue + 8;

    /// <summary>
    /// The library's word in <c>rt_sigaction</c> that it knows the answer <see cref="SignalAnswer"/>: a program that makes
    /// its system calls itself does not.
    /// </summary>
    private const long CallsHandlers = 0x52494c53;

    /// <summary>A handler that a thread is about to call.</summary>
    /// <param name="MaskAfter">What the thread does not take once the handler has returned.</param>
    /// <param name="Restarts">Whether a wait that has ended for it begins anew (<c>SA_RESTART</c>).</param>
    private sealed record HandlerCall(SignalInfo Signal, SignalAction Action, ulong MaskAfter, bool Restarts)
    {
        /// <summary>What the system call gave, or whether it is to be made once more.</summary>
        public long Result { get; set; }
        public bool Repeats { get; set; }
    }

    /// <summary>What a thread that runs a program has for itself of the program's signals.</summary>
    private sealed class ThreadSignals(LinuxSyscallHost host, ThreadGroup? group) : SystemWait
    {
        public ThreadGroup Group { get; } = group ?? host._threadsOfLibraries;

        /// <summary>What the program does about signals, as this thread has it.</summary>
        public SignalActions Actions { get; set; } = host._signalActions;

        /// <summary>The signals that the thread does not take.</summary>
        public ulong Mask { get; set; }

        /// <summary>What <see cref="Mask"/> is again once a call is over that has another one for as long as it waits.</summary>
        public ulong? MaskAfterCall { get; set; }

        /// <summary>The signals that the thread waits for in a call that takes them itself.</summary>
        public ulong Awaited { get; set; }

        /// <summary>Those that have come to this thread alone.</summary>
        public PendingSignals Pending { get; } = new();

        /// <summary>What the library is to call when this system call is over.</summary>
        public HandlerCall? Call { get; set; }

        /// <summary>Whether the thread takes no signals, whatever its mask says.</summary>
        public bool IsHeld { get; set; }

        /// <summary>Where the program would have its handlers run (<c>sigaltstack</c>): they run where the thread is.</summary>
        public (long Address, long Flags, long Size) AlternateStack { get; set; } = (0, NoStack, 0);

        /// <summary>Whether the thread takes a signal, and is where it can be woken for it.</summary>
        public bool Takes(ulong signal) => !IsOutOfReach && ((Awaited & signal) != 0 || (!IsHeld && (Mask & signal) == 0));

        public ulong Deliverable => IsHeld ? 0 : (Pending.Set | Group.Pending.Set) & ~Mask;

        public override bool EndsWait() => Group.HasEnded || host.TakeHandler(this, endsWait: true);

        /// <summary>The terminal that the thread uses just now, for which the system may send the process a signal, or null.</summary>
        public TerminalUse? Terminal { get; set; }

        protected override bool RaiseForCall() => Terminal?.Raise() == true;
    }

    private const long NoStack = 2;

    private readonly SignalActions _signalActions = new();

    /// <summary>Held where any of the signals' state is changed: nothing else is asked for with it held but what is here.</summary>
    private readonly Lock _signalLock = new();

    /// <summary>How many signals have come that no thread has taken, and handlers that are to be called.</summary>
    private int _signals;

    /// <summary>Whether the program has set a handler that can be called.</summary>
    private bool _hasHandlers;

    /// <summary>What a program with a memory of its own has, whichever thread calls it.</summary>
    private readonly ThreadSignals _signalsOfOnlyThread;

    /// <summary>What each thread has that calls a library, and is none that a program started.</summary>
    private readonly ThreadLocal<ThreadSignals> _signalsOfCallers;

    private ThreadSignals CurrentSignals =>
        CurrentThread?.Signals ?? (TakesHostAddresses ? _signalsOfCallers.Value! : _signalsOfOnlyThread);

    private ThreadSignals MakeSignalsOfCaller()
    {
        var made = new ThreadSignals(this, null);
        _threadsOfLibraries.AddCaller(made);
        return made;
    }

    // ---- One comes ----

    /// <summary>
    /// Has a signal come to the threads of a program, or to one of them. Any thread of the process may say so, and
    /// interrupts none but one that waits.
    /// </summary>
    /// <param name="to">The thread that it is for, or null for the first that takes it.</param>
    /// <param name="sender">The thread that sends it, if it is one of them.</param>
    private void Raise(in SignalInfo signal, ThreadGroup group, ThreadSignals? to = null, ThreadSignals? sender = null)
    {
        ulong bit = SignalSet.Of(signal.Number);
        ThreadSignals? taker;
        List<ThreadSignals> woken = [];
        bool hasForgotten, hasCome = false, endsProgram = false;
        lock (_signalLock)
        {
            // (another program may have taken the place of the one that it was for)
            group = group.Latest;
            hasForgotten = ForgetOpposite(signal.Number, group);
            var effect = _signalActions[signal.Number].EffectOf(signal.Number);
            taker = to ?? group.FindTaker(bit, sender);
            bool isTaken = taker is not null && ((taker.Mask | taker.Awaited) & bit) == 0;

            // What the program does nothing about is forgotten, unless no thread takes it now: when one does, there may
            // be a handler
            if (effect is SignalEffect.None or SignalEffect.Stop && isTaken)
            {
                if (effect == SignalEffect.Stop)
                {
                    StopProcess(signal.Number);
                }
            }
            else
            {
                bool isAnother = (group.Pending.Set & bit) != 0;
                hasCome = (to?.Pending ?? group.Pending).Add(signal);
                if (hasCome)
                {
                    _signals++;

                    // (a thread that blocks it looks for it when it does so no longer. Woken before, it would go on with its
                    // wait, and the system counts the time of a socket, SO_RCVTIMEO, from the beginning then)
                    woken = to is null ? group.LeaveTo(taker, bit, sender, isAnother) : isTaken || (to.Awaited & bit) != 0 ? [to] : [];
                    endsProgram = effect == SignalEffect.End && isTaken;
                    if (isTaken && taker != CurrentThread?.Signals)
                    {
                        group.HaveProgramLook();
                    }
                }
            }
        }

        if (hasCome || hasForgotten)
        {
            TellSignalQueues(hasCome ? bit : 0);
        }

        if (endsProgram && IsTheProcess && taker != CurrentThread?.Signals)
        {
            // (the thread that takes it may be where nothing wakes it, or compute; the one that this is may be none of the
            // program's, and goes on)
            EndProcessBy(signal);
            EndProgram(128 + signal.Number);
        }

        Wake(woken);
    }

    /// <summary>
    /// Forgets those that would stop a program that is to go on now, and the other way round. Linux does so as the signal
    /// comes, whatever the program does about it and whoever blocks it. With the lock of the signals, and at once with what
    /// comes: .NET tells of two that come close together on two threads.
    /// </summary>
    /// <returns>Whether there were any.</returns>
    private bool ForgetOpposite(int signal, ThreadGroup group)
    {
        ulong opposite = signal == SignalSet.Continue ? SignalSet.Stops : (SignalSet.Stops & SignalSet.Of(signal)) != 0 ? SignalSet.Of(SignalSet.Continue) : 0;
        int count = 0;
        for (; HasSignals && opposite != 0; opposite &= opposite - 1)
        {
            count += group.Forget(BitOperations.TrailingZeroCount(opposite) + 1);
        }

        _signals -= count;
        return count != 0;
    }

    /// <summary>
    /// Ends the process by a signal that another one has sent it, as if nobody had kept it from that: whoever has started it is
    /// told so. This returns for any other signal, which ends the program with an exit code, and where the system does
    /// not end the process by it (the first one of a container).
    /// </summary>
    private void EndProcessBy(in SignalInfo signal)
    {
        if (signal.IsFromOutside && IsTheProcess && HostKernel.HasProcesses)
        {
            HostKernel.EndBy(signal.Number);
        }
    }

    /// <summary>Whether a signal stops the program (<c>SIGTSTP</c>, <c>SIGSTOP</c>), which is all of a process then that can be stopped.</summary>
    private bool CanStop => IsTheProcess && HostKernel.HasProcesses;

    /// <summary>
    /// Stops the process with all its threads until it goes on. (This may hold the lock of the signals: nobody is there who
    /// would wait for it.)
    /// </summary>
    private void StopProcess(int signal)
    {
        if (CanStop)
        {
            HostKernel.Stop(signal);
        }
    }

    private static void Wake(List<ThreadSignals> threads)
    {
        foreach (var thread in threads)
        {
            thread.Waits.Request();
        }
    }

    /// <summary>Has a thread look again that takes a signal which came for another one, whose mask is not what it was.</summary>
    private void FindOtherTakers(ThreadGroup group)
    {
        var woken = new List<ThreadSignals>();
        lock (_signalLock)
        {
            for (ulong left = group.Pending.Set; left != 0; left &= left - 1)
            {
                ulong signal = left & ~(left - 1);
                // (one that was woken may be on its way: it is no longer seen to wait then, but nobody else is to have the signal)
                List<ThreadSignals> takers = group.FindChosen(signal) is { } chosen ? [chosen] : group.LeaveTo(group.FindTaker(signal), signal);
                woken.AddRange(takers.Except(woken));
            }

            if (woken.Count > 0)
            {
                group.HaveProgramLook();
            }
        }

        Wake(woken);
    }

    /// <summary>
    /// Is asked by a thread that looked for signals as it computed, after any of its own were taken. It may not have been
    /// the one that they are for: the others go on looking then, until that thread has.
    /// </summary>
    /// <returns>For which signals the thread has looked now (<see cref="ThreadGroup.EndLook"/>).</returns>
    private long EndLook()
    {
        var group = CurrentSignals.Group;
        lock (_signalLock)
        {
            return group.EndLook();
        }
    }

    /// <summary>
    /// Has other threads take what has come to the program, where this one would have taken it until just now. It may have
    /// been woken for several signals, and has taken one.
    /// </summary>
    /// <param name="signals">Those that the thread does not take any more.</param>
    private void LeaveToOthers(ThreadSignals thread, ulong signals)
    {
        if (signals == 0 || !HasSignals)
        {
            return;
        }

        bool haveCome;
        lock (_signalLock)
        {
            haveCome = (thread.Group.Pending.Set & signals) != 0;
        }

        if (haveCome)
        {
            FindOtherTakers(thread.Group);
        }
    }

    /// <summary>Forgets what has come to a thread that has ended, and has another take what it did not come to.</summary>
    private void EndSignalsOf(ThreadSignals thread)
    {
        lock (_signalLock)
        {
            _signals -= thread.Pending.Clear() + (thread.Call is null ? 0 : 1);
            thread.Call = null;
            thread.Group.LeaveNothingTo(thread);
        }

        TellSignalQueues();

        if (Volatile.Read(ref _signals) != 0)
        {
            FindOtherTakers(thread.Group);
        }
    }

    private SignalInfo SentByProgram(long signal, int code) => new((int)Math.Clamp(signal, -1, int.MaxValue), code, _processId, _user.User);

    /// <summary>
    /// A signal that the program sends itself, or one of its threads: 0, or an error. It has come when this returns, and
    /// where this thread takes it that is done at the end of the system call.
    /// </summary>
    private long Send(in SignalInfo signal, ThreadSignals? to)
    {
        if (signal.Number is < 0 or > SignalSet.Count)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (signal.Number == 0)
        {
            return 0;
        }

        var action = _signalActions[signal.Number];
        switch (action.EffectOf(signal.Number))
        {
            case SignalEffect.Stop when !CanStop:
                Log($"Rilica.LinuxSyscalls: the signal {signal.Number} is not sent: a program cannot be stopped here");
                return Error(LinuxErrno.NotImplemented);

            default:
                var sender = CurrentSignals;
                Raise(signal, sender.Group, to, sender);

                // (one that another thread takes may have ended the program, and then this one does no more either)
                EndWithProgram();
                return 0;
        }
    }

    private long SignalThread(long number, long signal) =>
        (number == ThreadId ? CurrentSignals : CurrentSignals.Group.Find(number)?.Signals) is { } to
            ? Send(SentByProgram(signal, SignalInfo.ToThread), to)
            : Error(LinuxErrno.NoProcess);

    /// <summary>A signal with what the program says of it (<c>sigqueue</c>).</summary>
    private long QueueSignal(long process, long signal, long information)
    {
        var sent = SignalInfo.Read((int)Math.Clamp(signal, -1, int.MaxValue), _memory.GetSpan(information, SignalInfo.Size));
        return process == _processId ? Send(sent, null)
            : process > 0 ? SendToFamily((int)process, in sent) ?? Error(LinuxErrno.NoProcess)
            : Error(LinuxErrno.NoProcess);
    }

    /// <summary>
    /// What a call answers that found the other end of a pipe or of a socket closed: the error, and there is a signal for
    /// it (<c>SIGPIPE</c>), which ends a program (<c>yes | head</c>) that has not said otherwise. A library that has no
    /// handler for it is told the error alone: it is not to end whoever uses it.
    /// </summary>
    internal long AnswerClosedPipe(long number, long c, long d)
    {
        const long NoSignal = 0x4000;
        bool isSent = number switch
        {
            64 or 66 or 71 => true, // write, writev, sendfile
            206 => (d & NoSignal) == 0, // sendto
            211 => (c & NoSignal) == 0, // sendmsg
            _ => false,
        };
        var action = _signalActions[SignalSet.Pipe];
        if (isSent && action.EffectOf(SignalSet.Pipe) is var effect && (effect == SignalEffect.Handler || effect == SignalEffect.End && (IsTheProcess || _hosted is not null)))
        {
            var thread = CurrentSignals;
            Raise(SentByProgram(SignalSet.Pipe, SignalInfo.ByUser), thread.Group, thread);
        }

        return Error(LinuxErrno.BrokenPipe);
    }

    // ---- One is taken ----

    /// <summary>Whether any signal has come that was not taken: all that a system call looks at as long as there is none.</summary>
    internal bool HasSignals => Volatile.Read(ref _signals) != 0;

    /// <summary>
    /// Takes the next signal that a thread is to do something about: true for a handler that is to be called, which is
    /// the thread's then (<see cref="ThreadSignals.Call"/>). One that ends the program does so here.
    /// </summary>
    /// <remarks>
    /// Linux takes all that a thread does not block at once, each on top of the one before, and so it is the last of them
    /// whose handler runs first. Here that one is taken, and the others wait until its handler has returned. Whether a wait
    /// begins anew is as the first of them has it.
    /// </remarks>
    /// <param name="endsWait">Whether the thread waited when the signal came.</param>
    private bool TakeHandler(ThreadSignals thread, bool endsWait)
    {
        ulong mask = thread.Mask;
        bool result = FindHandler(thread, endsWait);
        LeaveToOthers(thread, thread.Mask & ~mask);
        TellSignalQueues();
        return result;
    }

    private bool FindHandler(ThreadSignals thread, bool endsWait)
    {
        lock (_signalLock)
        {
            if (thread.IsHeld || thread.Call is not null)
            {
                return thread.Call is not null;
            }

            ulong mask = thread.Mask, maskBelow = mask;
            PendingSignals? from = null;
            int number = 0;
            bool restarts = false;
            foreach (var pending in (ReadOnlySpan<PendingSignals>)[thread.Pending, thread.Group.Pending])
            {
                ulong leftOut = pending == thread.Pending ? 0 : thread.Group.LeftToOthers(thread);
                for (ulong left; (left = pending.Set & ~(mask | leftOut)) != 0;)
                {
                    int next = BitOperations.TrailingZeroCount(left) + 1;
                    var found = thread.Actions[next];
                    switch (found.EffectOf(next))
                    {
                        case SignalEffect.End:
                            EndProcessBy(pending.Find(next));
                            throw new LinuxExitException(128 + next) { Signal = next };
                        case SignalEffect.Handler:
                            restarts = from is null ? endsWait && found.Restarts : restarts;
                            (from, number, maskBelow) = (pending, next, mask);
                            mask |= found.Mask | SignalSet.Of(next);
                            break;
                        case var effect:
                            pending.Take(next);
                            _signals--;
                            if (effect == SignalEffect.Stop)
                            {
                                StopProcess(next);
                            }

                            break;
                    }
                }
            }

            if (from is null)
            {
                return false;
            }

            // (it is still counted, so that the end of this system call sees that there is a handler)
            ref var action = ref thread.Actions[number];
            thread.Call = new(from.Take(number), action, thread.MaskAfterCall ?? thread.Mask, restarts);
            thread.MaskAfterCall = null;
            thread.Mask = maskBelow | action.MaskOf(number);
            if (action.IsForOne)
            {
                action = action.After;
                Arrange(number);
            }

            return true;
        }
    }

    /// <summary>
    /// Looks before a system call for signals that have come since the last one. A native program would have been
    /// interrupted by them where it was, so their handlers are called first, and then the call is made: true where there is
    /// one. What waits without an end looks itself (<see cref="WaitForSignal"/>).
    /// </summary>
    private bool TakesHandlerFirst(long number, long c, long d)
    {
        if (!HasSignals || !IsSystemCall(number) || WaitsForSignals(number, c, d) || !TakeHandler(CurrentSignals, endsWait: false))
        {
            return false;
        }

        CurrentSignals.Call!.Repeats = true;
        return true;
    }

    /// <summary>
    /// Whether a number is a system call of the program's, at which a signal can be taken: not what the library asks for
    /// besides, and not what it makes itself known by as a thread is new to it (<c>gettid</c>).
    /// </summary>
    private static bool IsSystemCall(long number) => number is (>= 0 and not 178) or LookForSignals;

    /// <summary>
    /// Whether a call waits until a signal comes, or may do so for ever: a program that waits so for what a handler does
    /// would miss one that came before, if the handler were called first.
    /// </summary>
    private bool WaitsForSignals(long number, long c, long d) => number switch
    {
        22 => (int)d < 0, // epoll_pwait
        72 => true, // pselect6
        73 => c == 0, // ppoll
        133 or 137 => true, // rt_sigsuspend, rt_sigtimedwait
        _ => false,
    };

    /// <summary>What a system call answers in the end: what it gave, or that there is a handler to be called first.</summary>
    internal long AnswerWithSignals(long number, long result, long a, long b, long c, long d)
    {
        if (!IsSystemCall(number))
        {
            return result;
        }

        var thread = CurrentSignals;
        if (!TakeHandler(thread, endsWait: false))
        {
            return result;
        }

        var call = thread.Call!;
        call.Result = result;
        call.Repeats |= call.Restarts && result == Error(LinuxErrno.Interrupted) && IsMadeAgain(number, a, b, d);
        return SignalAnswer;
    }

    /// <summary>Whether Linux makes a call once more that a signal has interrupted, where the handler is of that kind (<c>SA_RESTART</c>).</summary>
    private bool IsMadeAgain(long number, long a, long b, long d) => number switch
    {
        25 or 32 or 56 or 95 or 260 => true, // fcntl, flock, openat, waitid, wait4
        29 => (uint)b is not (HostKernel.SendBreak or HostKernel.SendLongBreak), // ioctl, of a terminal
        98 => d == 0, // futex, without a time (its argument after the value)
        63 or 65 or 202 or 207 or 212 or 242 or 243 => !HasTimeLimit(a, ofSending: false), // read, readv, accept, recvfrom, recvmsg, accept4, recvmmsg
        64 or 66 or 71 or 203 or 206 or 211 => !HasTimeLimit(a, ofSending: true), // write, writev, sendfile, connect, sendto, sendmsg
        _ => false,
    };

    /// <summary>
    /// Tells the library which handler it is to call, with what, and what it answers then: the number of the signal, the
    /// handler, what the system call gave and whether it is to be made again, as four words.
    /// </summary>
    /// <param name="information">Where what is known of the signal goes (<c>siginfo_t</c>).</param>
    /// <param name="mask">Where it goes what the thread blocks when the handler has returned (<c>uc_sigmask</c>), which the handler may change.</param>
    private long BeginHandler(long words, long information, long mask)
    {
        var thread = CurrentSignals;
        var call = thread.Call ?? throw new InvalidOperationException("The program asks for a handler to call, and there is none.");
        Keep(thread.Mask);
        _memory.WriteInt64(words, call.Signal.Number);
        _memory.WriteInt64(words + 8, call.Action.Handler);
        _memory.WriteInt64(words + 16, call.Result);
        _memory.WriteInt64(words + 24, call.Repeats ? 1 : 0);
        call.Signal.Write(_memory.GetWritableSpan(information, SignalInfo.Size));
        _memory.WriteInt64(mask, (long)call.MaskAfter);
        lock (_signalLock)
        {
            thread.Call = null;
            _signals--;
        }

        return 0;
    }

    /// <summary>Is told that a handler has returned: whether there is another one to be called.</summary>
    private long FinishHandler(long mask)
    {
        var thread = CurrentSignals;
        ulong after = (ulong)_memory.ReadInt64(mask);
        Keep(after & ~thread.Mask);
        ChangeMask(thread, after);
        return HasSignals && TakeHandler(thread, endsWait: false) ? 1 : 0;
    }

    /// <summary>
    /// Has a signal come that an instruction of the program is the cause of: whether there is a handler to be called. One
    /// that is blocked, or ignored, ends the program all the same, by what the instruction does without a handler.
    /// </summary>
    private long TakeFault(long signal, long code, long address)
    {
        var thread = CurrentSignals;
        lock (_signalLock)
        {
            if (signal is < 1 or > SignalSet.Count || thread.Call is not null || (thread.Mask & SignalSet.Of((int)signal)) != 0)
            {
                return 0;
            }

            ref var action = ref thread.Actions[(int)signal];
            if (action.EffectOf((int)signal) != SignalEffect.Handler)
            {
                return 0;
            }

            thread.Call = new(new((int)signal, (int)code, Value: address), action, thread.Mask, Restarts: false);
            thread.Mask |= action.MaskOf((int)signal);
            action = action.After;
            _signals++;
            return 1;
        }
    }

    // ---- What a thread waits for ----

    /// <summary>Waits until the thread has taken a signal, or another one has ended the wait: the error that the call answers.</summary>
    private long WaitForSignal(ThreadSignals thread)
    {
        if (!thread.Group.HasSenders && thread.Deliverable == 0)
        {
            // Nothing would ever end it: the program is told that this does not work
            return Error(LinuxErrno.NotImplemented);
        }

        while (!TakeHandler(thread, endsWait: true) && (thread.Waits.Sleep(TimeSpan.MaxValue) || !thread.EndsWait()))
        {
        }

        return Error(LinuxErrno.Interrupted);
    }

    /// <summary>
    /// Has the thread block other signals for as long as a call waits. A handler that ends the wait runs before the mask is
    /// what it was: that is done when it returns (<see cref="HandlerCall.MaskAfter"/>).
    /// </summary>
    /// <param name="mask">Where the signals are, or 0 for a call that changes nothing.</param>
    /// <returns>Whether the mask is one that a call can have.</returns>
    private bool TryBlockForCall(ThreadSignals thread, long mask, long maskSize)
    {
        if (mask == 0)
        {
            return true;
        }

        if (maskSize != 8)
        {
            return false;
        }

        ulong signals = (ulong)_memory.ReadInt64(mask);
        ulong before = thread.Mask;
        Keep(signals & ~before);
        ChangeMask(thread, signals);

        // (what is blocked again afterwards: the process may have been started to block it, and the system does not hold it back
        // any more. Not before that: one that has come already ends the program at once, however short the call is)
        Keep(before);
        thread.MaskAfterCall = before;
        return true;
    }

    private void EndCall(ThreadSignals thread)
    {
        if (thread.MaskAfterCall is { } mask)
        {
            thread.MaskAfterCall = null;
            ChangeMask(thread, mask);
        }
    }

    private long SuspendForSignal(long mask, long maskSize)
    {
        var thread = CurrentSignals;
        if (!TryBlockForCall(thread, mask, maskSize))
        {
            return Error(LinuxErrno.Invalid);
        }

        try
        {
            return WaitForSignal(thread);
        }
        finally
        {
            EndCall(thread);
        }
    }

    /// <summary>Takes one of some signals that has come to a thread, or to the program, with the lock of the signals.</summary>
    private SignalInfo? TakePending(ThreadSignals thread, ulong asked)
    {
        foreach (var pending in (ReadOnlySpan<PendingSignals>)[thread.Pending, thread.Group.Pending])
        {
            if ((pending.Set & asked) is var found and not 0)
            {
                _signals--;
                return pending.Take(BitOperations.TrailingZeroCount(found) + 1);
            }
        }

        return null;
    }

    /// <summary>Takes one of some signals without its handler, and waits for one where none has come (<c>sigwait</c>).</summary>
    private long AcceptSignal(long signals, long information, long time, long maskSize)
    {
        Int128? limit = null;
        if (maskSize != 8 || (time != 0 && (limit = ReadTime(time)) is null))
        {
            return Error(LinuxErrno.Invalid);
        }

        var thread = CurrentSignals;
        ulong asked = (ulong)_memory.ReadInt64(signals) & ~SignalSet.Unblockable;
        Keep(asked);
        var deadline = new Deadline(limit is { } nanoseconds && nanoseconds < s_longestWait ? TimeSpan.FromTicks((long)((nanoseconds + 99) / 100)) : null);
        try
        {
            for (bool isInterrupted = false; ;)
            {
                bool hasSenders = thread.Group.HasSenders;
                SignalInfo? found;
                lock (_signalLock)
                {
                    found = TakePending(thread, asked);
                    thread.Awaited = found is null ? asked : 0;
                }

                if (found is { } taken)
                {
                    TellSignalQueues();
                    if (information != 0)
                    {
                        taken.Write(_memory.GetWritableSpan(information, SignalInfo.Size));
                    }

                    return taken.Number;
                }

                if ((HasSignals && TakeHandler(thread, endsWait: true)) || (isInterrupted && thread.EndsWait()))
                {
                    return Error(LinuxErrno.Interrupted);
                }

                if (deadline.Left == TimeSpan.Zero)
                {
                    return Error(LinuxErrno.Again);
                }

                if (deadline.Left is null && !hasSenders)
                {
                    return Error(LinuxErrno.NotImplemented);
                }

                isInterrupted = !thread.Waits.Sleep(deadline.Left ?? TimeSpan.MaxValue);
            }
        }
        finally
        {
            thread.Awaited = 0;
            LeaveToOthers(thread, asked & thread.Mask);
        }
    }

    /// <summary>Whether a socket waits for no more than some time, which the program has set: such a call is not made again.</summary>
    private unsafe bool HasTimeLimit(long descriptor, bool ofSending)
    {
        const int ReceiveTime = 20, SendTime = 21;
        if (GetSystemDescriptor(descriptor) is not { Kind: SystemKind.Socket } socket)
        {
            return false;
        }

        long* time = stackalloc long[2];
        int size = 2 * sizeof(long);
        return socket.Underlying.GetOption(SocketLevel, ofSending ? SendTime : ReceiveTime, time, ref size) >= 0 && (time[0] | time[1]) != 0;
    }

    // ---- What a program says of its signals ----

    /// <summary>What the program's first thread blocks from the start.</summary>
    private ulong _blockedAtStart;

    /// <summary>
    /// Has the program ignore what its process was started to ignore (<c>nohup</c>, or a shell's <c>&amp;</c>), which it
    /// asks for before it sets a handler, and can end. The same of what the process was started to block.
    /// </summary>
    internal void TakeSignalsOfTheProcess()
    {
        _blockedAtStart = _heldBack = HostKernel.FindBlocked() & ~SignalSet.Unblockable;
        if (_blockedAtStart != 0)
        {
            HostKernel.AllowInterruptions();
        }

        ulong ignored = HostKernel.FindIgnored();
        for (int signal = 1; signal <= SignalSet.Count; signal++)
        {
            if ((ignored & SignalSet.Of(signal)) != 0)
            {
                _signalActions[signal] = SignalAction.OfIgnored;
            }
        }
    }

    /// <param name="caller">Whether the library calls handlers (<see cref="CallsHandlers"/>).</param>
    /// <param name="lookedAt">Where such a library looks whether a signal has come.</param>
    private long SetSignalAction(long signal, long action, long previous, long maskSize, long caller, long lookedAt)
    {
        if (signal is < 1 or > SignalSet.Count || maskSize != 8 || (action != 0 && signal is SignalSet.Kill or SignalSet.Stop))
        {
            return Error(LinuxErrno.Invalid);
        }

        var thread = CurrentSignals;
        int number = (int)signal;
        SignalAction? changed = action != 0 ? SignalAction.Read(_memory.GetSpan(action, SignalAction.Size)) : null;
        if (caller != CallsHandlers)
        {
            if (changed is { HasHandler: true })
            {
                Log($"Rilica.LinuxSyscalls: the program has no handler for the signal {number}: what calls handlers is a part of sigaction in the C library of eng/musl, which the program does not have");
                return Error(LinuxErrno.NotImplemented);
            }

            lookedAt = 0;
        }

        if (lookedAt != 0 && changed is not null)
        {
            // (it is written to when a signal comes, on a thread that has no program to answer EFAULT to)
            _memory.GetWritableSpan(lookedAt, sizeof(int));
        }

        var told = previous != 0 ? _memory.GetWritableSpan(previous, SignalAction.Size) : default;
        PassOverChildren(changed is { HasHandler: true } ? SignalSet.Of(number) : 0);
        SignalAction before;
        lock (_signalLock)
        {
            // (with the lock: of two threads that set the same one, the second is told what the first has set)
            before = thread.Actions[number];
            if (changed is { } set)
            {
                _hasHandlers |= set.HasHandler;
                thread.Actions[number] = set;
                if (lookedAt != 0)
                {
                    thread.Group.AddLookedAt(lookedAt);
                }

                if (set.EffectOf(number) == SignalEffect.None)
                {
                    // (what has come and is ignored now is not told of either, if there is a handler later)
                    _signals -= thread.Group.Forget(number);
                }

                // (what the process ignores is ignored by the programs that it starts, too. With the lock, so that of two
                // threads the one that comes last is so for both)
                Arrange(number);
            }
        }

        if (changed is not null)
        {
            TellSignalQueues();
        }

        if (previous != 0)
        {
            before.Write(told);
        }

        return 0;
    }

    /// <summary>Changes what a thread blocks.</summary>
    private void ChangeMask(ThreadSignals thread, ulong mask)
    {
        ulong before = thread.Mask;
        lock (_signalLock)
        {
            thread.Mask = mask & ~SignalSet.Unblockable;
            LetThrough(~thread.Mask);
        }

        LeaveToOthers(thread, thread.Mask & ~before);
    }

    /// <param name="isForLibrary">Whether it is the C library that keeps signals away for a moment (<see cref="BlocksForItself"/>).</param>
    private long SetSignalMask(long how, long mask, long previous, long maskSize, bool isForLibrary)
    {
        const long Block = 0, Unblock = 1, Set = 2;
        if (maskSize != 8)
        {
            return Error(LinuxErrno.Invalid);
        }

        var thread = CurrentSignals;
        ulong before = thread.Mask;
        if (mask != 0)
        {
            ulong value = (ulong)_memory.ReadInt64(mask);
            if (how is not (Block or Unblock or Set))
            {
                return Error(LinuxErrno.Invalid);
            }

            ulong now = how switch
            {
                Block => before | value,
                Unblock => before & ~value,
                _ => value,
            };
            Keep(isForLibrary ? 0 : how == Block ? value : now & ~before);
            ChangeMask(thread, now);
        }

        if (previous != 0)
        {
            _memory.WriteInt64(previous, (long)before);
        }

        return 0;
    }

    /// <summary>Which of the signals that the thread blocks have come.</summary>
    private long GetPendingSignals(long signals, long maskSize)
    {
        if (maskSize is < 0 or > 8)
        {
            return Error(LinuxErrno.Invalid);
        }

        var thread = CurrentSignals;
        Span<byte> bytes = stackalloc byte[8];
        ulong heldBack = Volatile.Read(ref _heldBack);
        ulong come = thread.Pending.Set | thread.Group.Pending.Set | (heldBack == 0 ? 0 : HostKernel.FindPending() & heldBack);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, come & thread.Mask);
        bytes[..(int)maskSize].CopyTo(_memory.GetWritableSpan(signals, (int)maskSize));
        return 0;
    }

    /// <summary>
    /// Notes the stack that the program would have its handlers run on, to tell it again. They run on the one that the
    /// thread is on: there is no other for a method of .NET's.
    /// </summary>
    private long SetAlternateStack(long stack, long previous)
    {
        var thread = CurrentSignals;
        var (address, flags, size) = thread.AlternateStack;
        if (stack != 0)
        {
            thread.AlternateStack = (_memory.ReadInt32(stack + 8) & NoStack) != 0
                ? (0, NoStack, 0)
                : (_memory.ReadInt64(stack), 0, _memory.ReadInt64(stack + 16));
        }

        if (previous != 0)
        {
            _memory.WriteInt64(previous, address);
            _memory.WriteInt64(previous + 8, flags);
            _memory.WriteInt64(previous + 16, size);
        }

        return 0;
    }

    // ---- Timers ----

    /// <summary>
    /// The timer of the program that measures the time as it passes, whose signal is <c>SIGALRM</c>. The two others
    /// measure the time that processors work for the program, and are not here.
    /// </summary>
    private long SetTimer(long which, long time, long previous)
    {
        const long OfRealTime = 0;
        if (which is < OfRealTime or > 2)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (which != OfRealTime)
        {
            Log($"Rilica.LinuxSyscalls: the timer {which} is not supported (setitimer): it measures the time of the processors");
            return Error(LinuxErrno.NotImplemented);
        }

        TimeSpan interval = default, first = default;
        if (time != 0 && (ReadTimerTime(time, out interval) && ReadTimerTime(time + 16, out first)) == false)
        {
            return Error(LinuxErrno.Invalid);
        }

        var before = CurrentSignals.Group.SetTimer(first, interval);
        if (previous != 0)
        {
            WriteTimer(previous, before);
        }

        return 0;
    }

    private long GetTimer(long which, long time)
    {
        if (which is < 0 or > 2)
        {
            return Error(LinuxErrno.Invalid);
        }

        WriteTimer(time, which == 0 ? CurrentSignals.Group.Timer.Time : default);
        return 0;
    }

    /// <summary>Reads a <c>struct timeval</c>: false for one that is no time.</summary>
    private bool ReadTimerTime(long from, out TimeSpan time)
    {
        const long MicrosecondsPerSecond = 1_000_000;
        long seconds = _memory.ReadInt64(from), microseconds = _memory.ReadInt64(from + 8);
        time = default;
        if (seconds < 0 || microseconds is < 0 or >= MicrosecondsPerSecond)
        {
            return false;
        }

        // (one that is longer than .NET counts does not come)
        time = seconds > TimeSpan.MaxValue.TotalSeconds / 2 ? TimeSpan.MaxValue / 2 : new TimeSpan(seconds * TimeSpan.TicksPerSecond + microseconds * TimeSpan.TicksPerMicrosecond);
        return true;
    }

    /// <summary>Writes a <c>struct itimerval</c>.</summary>
    private void WriteTimer(long to, (TimeSpan Left, TimeSpan Interval) timer)
    {
        foreach (var time in (ReadOnlySpan<TimeSpan>)[timer.Interval, timer.Left])
        {
            var (seconds, ticks) = Math.DivRem(time.Ticks, TimeSpan.TicksPerSecond);
            _memory.WriteInt64(to, seconds);
            _memory.WriteInt64(to + 8, ticks / TimeSpan.TicksPerMicrosecond);
            to += 16;
        }
    }
}
