using System.Numerics;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// Signals from outside: another process sends one, or the system does (Ctrl+C, a terminal of another size, the end of a
// process that the program has started).
//
// They come to the process, and .NET tells of them. A program that is all of its process has them as any other signal then.
// It has only those that it has said something about: for all others the system goes on doing what it does, so that a
// program that knows nothing of signals ends by them at once, also where it computes.
//
// One that is a part of a process has none of them, since they are for whoever runs it: an application sends it what it
// wants to (HostedProgram). But the processes that it has started are its own, and it is told of their ends.
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// The library's word in <c>rt_sigprocmask</c> that it blocks signals for a few instructions of its own
    /// (<c>eng/musl/src/signal/block.c</c>), and not the program for itself.
    /// </summary>
    private const long BlocksForItself = 0x52494c42;

    /// <summary>
    /// The signals that the program has kept from its threads or taken without a handler, a bit for each: natively one that
    /// comes while it is blocked waits, and does not end the program. With the lock of the signals.
    /// </summary>
    private ulong _kept;

    /// <summary>What the process was started to block, and the system holds back yet. With the lock of the signals.</summary>
    private ulong _heldBack;

    /// <summary>What tells a program that is only a part of the process of those that it has started.</summary>
    private IDisposable? _childListener;

    /// <summary>The threads to which <c>SIGCHLD</c> comes for the processes that they have started, or null where the program does nothing about it.</summary>
    private ThreadGroup? _hearing;

    /// <summary>
    /// How often the program was told of a process before .NET told of its signal (<see cref="NoteCollected"/>), which means
    /// nothing any more then. With the lock of <see cref="_children"/>.
    /// </summary>
    private int _toldAhead;

    /// <summary>
    /// Has the process do about a signal what the program says of it now, or tell the program of it. With the lock of the signals.
    /// </summary>
    private void Arrange(int signal)
    {
        var action = _signalActions[signal];
        bool isWanted = !action.IsIgnored && (action.HasHandler || (_kept & SignalSet.Of(signal)) != 0);
        if (IsTheProcess)
        {
            HostKernel.Use(signal, action.IsIgnored ? HostKernel.SignalUse.Ignored : isWanted ? HostKernel.SignalUse.Told : HostKernel.SignalUse.AsBefore, TakeFromOutside);
            LetThrough(isWanted ? SignalSet.Of(signal) : 0);
        }
        else if (signal == SignalSet.Child && isWanted && StartsProcesses && HostKernel.HasProcesses && !_isDisposed)
        {
            _childListener ??= HostKernel.ListenForChildren(HearOfChildren);
        }

        if (signal == SignalSet.Child)
        {
            Volatile.Write(ref _hearing, isWanted && (IsTheProcess || _childListener is not null) ? CurrentSignals.Group : null);
        }
    }

    /// <summary>Has signals come to the program that it blocks, or that it is about to wait for.</summary>
    private void Keep(ulong signals)
    {
        // (one that has the program go on takes back what would stop it, if that waits. The other way round nothing is to be
        // seen of it: what has stopped goes on by another one that has it go on)
        signals |= (signals & SignalSet.Stops) != 0 ? SignalSet.Of(SignalSet.Continue) : 0;
        ulong others = signals & ~Volatile.Read(ref _kept);
        if (others == 0 || !(IsTheProcess || StartsProcesses) || (others &= HostKernel.SignalsToTell) == 0)
        {
            return;
        }

        PassOverChildren(others);
        lock (_signalLock)
        {
            _kept |= others;
            for (; others != 0; others &= others - 1)
            {
                Arrange(BitOperations.TrailingZeroCount(others) + 1);
            }
        }
    }

    /// <summary>
    /// Has the system give the process signals that it was started to block: from now on they wait here, or are taken. With the
    /// lock of the signals.
    /// </summary>
    private void LetThrough(ulong signals)
    {
        signals &= _heldBack;
        if (signals != 0)
        {
            _heldBack &= ~signals;
            HostKernel.Unblock(signals);
        }
    }

    /// <summary>
    /// Is told, on a thread of .NET's, that a signal has come to the process: whether that is all, or .NET is to do what the
    /// system does without a handler.
    /// </summary>
    private bool TakeFromOutside(int number)
    {
        try
        {
            return TakeFromOutside(number, _program!);
        }
        finally
        {
            if (number is SignalSet.ReadsInBackground or SignalSet.WritesInBackground)
            {
                Interlocked.Increment(ref _toldOfTerminal);
            }
        }
    }

    private bool TakeFromOutside(int number, ThreadGroup program)
    {
        if (number == SignalSet.Child)
        {
            HearOfChildren();
            return false;
        }

        SignalEffect effect;
        bool endsProgram;
        lock (_signalLock)
        {
            effect = _signalActions[number].EffectOf(number);
            endsProgram = effect == SignalEffect.End && program.FindTaker(SignalSet.Of(number)) is { } taker && (taker.Awaited & SignalSet.Of(number)) == 0;
        }

        if (program.HasEnded && effect != SignalEffect.None)
        {
            // The process is about to end with what the program has said, which a second Ctrl+C is not to change. If it is still
            // there after a while something keeps it, and whoever sends the signal wants it to end
            Thread.Sleep(TimeSpan.FromSeconds(1));
            endsProgram = true;
        }

        if (endsProgram)
        {
            return false;
        }

        // (who has sent it is not told. To Linux 0 is a process that the program cannot know)
        Raise(new SignalInfo(number, SignalInfo.ByUser, User: _user.User, IsFromOutside: true), program);
        if (effect != SignalEffect.None && HostKernel.EndsAfterTelling(number))
        {
            HostProcess.Stay();
        }

        return number != SignalSet.Continue;
    }

    // ---- Processes that the program has started ----

    /// <summary>The options of a wait (<c>waitid</c>) that tells whatever there is, does not wait, and leaves it to be told again.</summary>
    private const int AllNews = (int)(Exited | Stopped | Continued | NoHang | NoWait);

    /// <summary>What has become of the processes that the program has started and not been told of. With their lock.</summary>
    /// <param name="isBeingCollected">Whether one is not there any more: a thread has just waited for it, and will tell of it (<see cref="NoteCollected"/>).</param>
    private List<SignalInfo> FindNewsOfChildren(out bool isBeingCollected)
    {
        const int Process = 1;
        var news = new List<SignalInfo>();
        isBeingCollected = false;
        foreach (var (number, child) in _children)
        {
            if (child.IsForgotten || HostKernel.Wait(Process, number, AllNews, out var found) < 0)
            {
                isBeingCollected = true;
                continue;
            }

            int code = found.Process == 0 ? 0 : found.Code;
            if (code != 0 && code != child.Told)
            {
                news.Add(NewsOf(in found));
            }

            child.Told = code;
        }

        return news;
    }

    private SignalInfo NewsOf(in HostKernel.ProcessNews found) =>
        new(SignalSet.Child, found.Code, found.Process, HasOwners ? found.User : _user.User, found.Status);

    /// <summary>The same as <c>wait4</c> tells it.</summary>
    private SignalInfo NewsOf(int process, int status)
    {
        int signal = status & 0x7f, code = status >> 8 & 0xff;
        const int WasDumped = 0x80, HasStopped = 0x7f, GoesOn = 0xffff;
        var (kind, value) = signal switch
        {
            0 => (SignalInfo.ChildEnded, code),
            HasStopped when status == GoesOn => (SignalInfo.ChildGoesOn, SignalSet.Continue),
            HasStopped => (SignalInfo.ChildStopped, code),
            _ => ((status & WasDumped) != 0 ? SignalInfo.ChildDumped : SignalInfo.ChildWasKilled, signal),
        };
        return new(SignalSet.Child, kind, process, _user.User, value);
    }

    /// <summary>Has the program not be told of what became of its processes while it did nothing about <c>SIGCHLD</c>.</summary>
    /// <param name="signals">Those that it is told of from now on.</param>
    private void PassOverChildren(ulong signals)
    {
        if ((signals & SignalSet.Of(SignalSet.Child)) != 0 && Volatile.Read(ref _hearing) is null)
        {
            lock (_children)
            {
                _ = FindNewsOfChildren(out _);
            }
        }
    }

    /// <summary>
    /// Is told that a process has ended or stopped which this one has started. Which one is not said, and it may be one that
    /// is none of the program's, or one that it knows of already.
    /// </summary>
    private void HearOfChildren()
    {
        if (Volatile.Read(ref _hearing) is not { HasEnded: false } group)
        {
            return;
        }

        lock (_children)
        {
            var news = FindNewsOfChildren(out bool isBeingCollected);
            if (news.Count == 0 && !isBeingCollected && _toldAhead <= 0 && IsTheProcess)
            {
                // It may be about one that this process had before the program was in it (execve). A program that has started none
                // may have been sent the signal as any other. And else one has gone on and ended since, which was told already
                const int Any = 0;
                if (HostKernel.Wait(Any, 0, AllNews, out var found) == 0 && found.Process != 0 && !_children.ContainsKey(found.Process))
                {
                    news.Add(NewsOf(in found));
                }
                else if (!_hasTriedToStart)
                {
                    news.Add(new(SignalSet.Child, SignalInfo.ByUser, User: _user.User));
                }
            }

            // (for two that end at once .NET tells once or twice)
            _toldAhead = Math.Max(_toldAhead + news.Count - 1, isBeingCollected ? -1 : 0);

            // (with the lock: a thread that waits for one is not to go on with what it is told before the signal is there)
            foreach (var one in news)
            {
                RaiseForChild(one, group);
            }
        }
    }

    private void RaiseForChild(in SignalInfo news, ThreadGroup group, ThreadSignals? sender = null)
    {
        if (news.Code is not (SignalInfo.ChildStopped or SignalInfo.ChildGoesOn) || !_signalActions[SignalSet.Child].LeavesOutStops)
        {
            Raise(news, group, sender: sender);
        }
    }

    /// <summary>
    /// Notes what a wait has told the program of a process that it has started, and has the signal for that come if it has not:
    /// on Linux its handler has run when the wait is over, and here .NET tells of the signal some time later.
    /// </summary>
    /// <param name="stays">Whether the next wait tells the same again (<c>WNOWAIT</c>).</param>
    private void NoteCollected(ThreadSignals thread, in SignalInfo news, bool stays)
    {
        lock (_children)
        {
            if (!_children.TryGetValue(news.Process, out var child))
            {
                return;
            }

            bool isNew = child.Told != news.Code && Volatile.Read(ref _hearing) is not null;
            child.Told = stays ? news.Code : 0;
            if (!stays && news.Code is not (SignalInfo.ChildStopped or SignalInfo.ChildGoesOn))
            {
                _children.Remove(news.Process);
            }

            if (isNew)
            {
                _toldAhead++;
                RaiseForChild(news, thread.Group, thread);
            }
        }
    }
}
