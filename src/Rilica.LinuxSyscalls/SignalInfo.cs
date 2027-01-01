using System.Buffers.Binary;

namespace Rilica.LinuxSyscalls;

/// <summary>What a program is told of a signal that has come (<c>siginfo_t</c>).</summary>
/// <param name="Number">Which signal it is.</param>
/// <param name="Code">What has sent it.</param>
/// <param name="Process">The process that sent it.</param>
/// <param name="User">The user of that process.</param>
/// <param name="Value">What the sender gave with it, or the address that a fault is about, or the status of a process that has ended.</param>
/// <param name="Error">The number of an error, which only a program gives (<c>si_errno</c>).</param>
/// <param name="IsFromOutside">Whether it has come to the process from another one, or from the system: who has sent it is not known.</param>
internal readonly record struct SignalInfo(int Number, int Code, int Process = 0, uint User = 0, long Value = 0, int Error = 0, bool IsFromOutside = false)
{
    /// <summary>What became of a process that the program has started (<c>CLD_EXITED</c> and those after it), with its status or a signal.</summary>
    public const int ChildEnded = 1, ChildWasKilled = 2, ChildDumped = 3, ChildStopped = 5, ChildGoesOn = 6;

    /// <summary>That it was sent by <c>kill</c>, by the system itself, or to one thread.</summary>
    public const int ByUser = 0, ByKernel = 0x80, ToThread = -6;

    /// <summary>How many bytes it has in the program's memory.</summary>
    public const int Size = 128;

    // (the members of siginfo_t that AArch64 and x64 have at one place: a union begins at 16)
    private const int ErrorAt = 4, CodeAt = 8, ProcessAt = 16, UserAt = 20, ValueAt = 24, AddressAt = 16;

    /// <summary>What a program sends itself with the bytes of its own (<c>rt_sigqueueinfo</c>).</summary>
    public static SignalInfo Read(int number, ReadOnlySpan<byte> from) => new(
        number,
        BinaryPrimitives.ReadInt32LittleEndian(from[CodeAt..]),
        BinaryPrimitives.ReadInt32LittleEndian(from[ProcessAt..]),
        BinaryPrimitives.ReadUInt32LittleEndian(from[UserAt..]),
        BinaryPrimitives.ReadInt64LittleEndian(from[ValueAt..]),
        BinaryPrimitives.ReadInt32LittleEndian(from[ErrorAt..]));

    public void Write(Span<byte> to)
    {
        to.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(to, Number);
        BinaryPrimitives.WriteInt32LittleEndian(to[ErrorAt..], Error);
        BinaryPrimitives.WriteInt32LittleEndian(to[CodeAt..], Code);
        if (IsFault)
        {
            BinaryPrimitives.WriteInt64LittleEndian(to[AddressAt..], Value);
            return;
        }

        BinaryPrimitives.WriteInt32LittleEndian(to[ProcessAt..], Process);
        BinaryPrimitives.WriteUInt32LittleEndian(to[UserAt..], User);
        BinaryPrimitives.WriteInt64LittleEndian(to[ValueAt..], Value);
    }

    /// <summary>As a program reads it from a descriptor (<c>struct signalfd_siginfo</c>), of as many bytes.</summary>
    public void WriteForDescriptor(Span<byte> to)
    {
        to.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(to, Number);
        BinaryPrimitives.WriteInt32LittleEndian(to[4..], Error);
        BinaryPrimitives.WriteInt32LittleEndian(to[8..], Code);
        if (IsFault)
        {
            BinaryPrimitives.WriteInt64LittleEndian(to[72..], Value);
            return;
        }

        BinaryPrimitives.WriteInt32LittleEndian(to[12..], Process);
        BinaryPrimitives.WriteUInt32LittleEndian(to[16..], User);
        if (Number == SignalSet.Child && Code is > 0 and < ByKernel)
        {
            BinaryPrimitives.WriteInt32LittleEndian(to[40..], (int)Value);
        }
        else if (Code is not (ByUser or ByKernel))
        {
            // (a number, and the pointer that is in its place)
            BinaryPrimitives.WriteInt32LittleEndian(to[44..], (int)Value);
            BinaryPrimitives.WriteInt64LittleEndian(to[48..], Value);
        }
    }

    /// <summary>Whether an instruction of the program's is what it is about.</summary>
    private bool IsFault => Code is > 0 and < ByKernel && Number is 4 or 5 or 7 or 8 or 11; // SIGILL, SIGTRAP, SIGBUS, SIGFPE, SIGSEGV
}

/// <summary>What a program does about a signal (<c>struct sigaction</c> as the kernel has it).</summary>
internal readonly record struct SignalAction(long Handler, long Flags, long Restorer, ulong Mask)
{
    public const int Size = 32;

    private const long Default = 0, Ignore = 1;
    private const long LeavesOutStop = 1, LeavesOutEnds = 2, RestartsCalls = 0x10000000, TakesItself = 0x40000000, IsForOnce = 0x80000000;

    public static SignalAction OfIgnored { get; } = new(Ignore, 0, 0, 0);

    public static SignalAction Read(ReadOnlySpan<byte> from) => new(
        BinaryPrimitives.ReadInt64LittleEndian(from),
        BinaryPrimitives.ReadInt64LittleEndian(from[8..]),
        BinaryPrimitives.ReadInt64LittleEndian(from[16..]),
        BinaryPrimitives.ReadUInt64LittleEndian(from[24..]) & ~SignalSet.Unblockable);

    public void Write(Span<byte> to)
    {
        BinaryPrimitives.WriteInt64LittleEndian(to, Handler);
        BinaryPrimitives.WriteInt64LittleEndian(to[8..], Flags);
        BinaryPrimitives.WriteInt64LittleEndian(to[16..], Restorer);
        BinaryPrimitives.WriteUInt64LittleEndian(to[24..], Mask);
    }

    public bool HasHandler => Handler is not (Default or Ignore);

    /// <summary>Whether the program says that nothing is done with it (<c>SIG_IGN</c>), which is so for those that it starts too.</summary>
    public bool IsIgnored => Handler == Ignore;

    /// <summary>Whether a call that it ends is made once more (<c>SA_RESTART</c>).</summary>
    public bool Restarts => (Flags & RestartsCalls) != 0;

    /// <summary>Whether the program is not told that a process which it has started was stopped, or goes on (<c>SA_NOCLDSTOP</c>).</summary>
    public bool LeavesOutStops => (Flags & LeavesOutStop) != 0;

    /// <summary>Whether the program waits for none that it has started: they are gone as they end (<c>SA_NOCLDWAIT</c>, or by <c>SIG_IGN</c>).</summary>
    public bool LeavesNobodyToWaitFor => IsIgnored || (Flags & LeavesOutEnds) != 0;

    /// <summary>What a thread does not take while the handler of a signal runs, beside what it does not take already.</summary>
    public ulong MaskOf(int signal) => Mask | ((Flags & TakesItself) != 0 ? 0 : SignalSet.Of(signal));

    /// <summary>Whether it is for the next signal alone (<c>SA_RESETHAND</c>).</summary>
    public bool IsForOne => (Flags & IsForOnce) != 0;

    /// <summary>What is left of it once it is done: nothing, where it was for one signal.</summary>
    public SignalAction After => IsForOne ? this with { Handler = Default } : this;

    /// <summary>What becomes of the program by a signal.</summary>
    public SignalEffect EffectOf(int signal) => Handler switch
    {
        Ignore => SignalEffect.None,
        not Default => SignalEffect.Handler,
        _ => signal switch
        {
            SignalSet.Child or SignalSet.Continue or SignalSet.WindowChanged or 23 => SignalEffect.None, // and SIGURG
            SignalSet.Stop or 20 or 21 or 22 => SignalEffect.Stop, // and SIGTSTP, SIGTTIN, SIGTTOU
            _ => SignalEffect.End,
        },
    };
}

internal enum SignalEffect
{
    None,
    Handler,
    End,
    Stop,
}

/// <summary>What a program does about each signal: all threads of a program have it in common.</summary>
internal sealed class SignalActions
{
    private readonly SignalAction[] _actions = new SignalAction[SignalSet.Count + 1];

    public ref SignalAction this[int signal] => ref _actions[signal];
}

/// <summary>Sets of signals: a bit for each, from 1 on.</summary>
internal static class SignalSet
{
    public const int Count = 64, HangUp = 1, Interrupt = 2, Kill = 9, Pipe = 13, Alarm = 14, Child = 17, Continue = 18, Stop = 19,
        ReadsInBackground = 21, WritesInBackground = 22, WindowChanged = 28;

    /// <summary>The first of the signals of which as many wait as were sent. Of one before it no more than one does.</summary>
    public const int FirstQueued = 32;

    /// <summary>Those that stop a program: <see cref="Stop"/>, <c>SIGTSTP</c>, <c>SIGTTIN</c> and <c>SIGTTOU</c>.</summary>
    public const ulong Stops = 1ul << (Stop - 1) | 1ul << 19 | 1ul << 20 | 1ul << 21;

    /// <summary>What no program keeps from itself.</summary>
    public const ulong Unblockable = 1ul << (Kill - 1) | 1ul << (Stop - 1);

    public static ulong Of(int signal) => 1ul << (signal - 1);
}

/// <summary>The signals that have come and were not taken yet, in the order in which they came.</summary>
internal sealed class PendingSignals
{
    /// <summary>(Few programs are sent any, and no list is made for the others.)</summary>
    private List<SignalInfo>? _signals;

    public ulong Set { get; private set; }

    /// <summary>Adds one: false where one of the kind waits already that is told of once.</summary>
    public bool Add(in SignalInfo signal)
    {
        ulong bit = SignalSet.Of(signal.Number);
        if (signal.Number < SignalSet.FirstQueued && (Set & bit) != 0)
        {
            return false;
        }

        (_signals ??= []).Add(signal);
        Set |= bit;
        return true;
    }

    /// <summary>The first one of a kind, which is there.</summary>
    public SignalInfo Find(int number) => _signals!.Find(signal => signal.Number == number);

    /// <summary>Takes the first one of a kind, which is there.</summary>
    public SignalInfo Take(int number)
    {
        int place = _signals!.FindIndex(signal => signal.Number == number);
        var taken = _signals[place];
        _signals.RemoveAt(place);
        if (!_signals.Exists(signal => signal.Number == number))
        {
            Set &= ~SignalSet.Of(number);
        }

        return taken;
    }

    /// <summary>Forgets those of a kind, and says how many there were.</summary>
    public int Forget(int number)
    {
        if ((Set & SignalSet.Of(number)) == 0)
        {
            return 0;
        }

        Set &= ~SignalSet.Of(number);
        return _signals!.RemoveAll(signal => signal.Number == number);
    }

    /// <summary>Adds all that others are, which are none there any more, and says how many of them were not added.</summary>
    public int TakeFrom(PendingSignals others)
    {
        int left = 0;
        if (others._signals is { } signals)
        {
            foreach (var signal in signals)
            {
                left += Add(in signal) ? 0 : 1;
            }
        }

        others.Clear();
        return left;
    }

    /// <summary>Forgets all, and says how many there were.</summary>
    public int Clear()
    {
        int count = _signals?.Count ?? 0;
        _signals = null;
        Set = 0;
        return count;
    }
}
