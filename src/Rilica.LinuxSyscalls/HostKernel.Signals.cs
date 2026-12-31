using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// What the process itself does about its signals, for a program that is all of it. Numbers are Linux's.
//
// .NET tells of the signals that come to the process (PosixSignalRegistration), and has the one handler that a runtime can
// have for that, which writes to a pipe. What the system does about a signal is set here all the same: .NET has no way to
// ignore one, and does not put its handler in the place of what it once found ignored.
internal static unsafe partial class HostKernel
{
    /// <summary>What the process does about a signal: what it did before the program said anything, nothing, or tell the program.</summary>
    public enum SignalUse
    {
        AsBefore,
        Ignored,
        Told,
    }

    /// <summary>A signal that the program has said something about.</summary>
    /// <param name="before">What was done about it until then (<c>struct sigaction</c>).</param>
    private sealed class UsedSignal(byte[] before)
    {
        public byte[] Before { get; } = before;

        /// <summary>.NET's handler, once the program was to be told of the signal.</summary>
        public byte[]? Handler { get; set; }

        public SignalUse Use { get; set; }
    }

    /// <summary>The signals whose use is not <see cref="SignalUse.AsBefore"/>, or was not once. Its lock is that of all that is here.</summary>
    private static readonly Dictionary<int, UsedSignal> s_usedSignals = [];

    /// <summary>What .NET tells of a signal by. None is given back: on Windows that waits for whoever is being told just now.</summary>
    private static readonly Dictionary<int, PosixSignalRegistration> s_registrations = [];

    // (struct sigaction begins with the handler everywhere, and has nothing that must not be zero)
    private const int FirstOfRealTime = 32, SizeOfAction = 256;
    private const byte Default = 0, Ignores = 1;

    /// <summary>
    /// What the process ignores since it was started, a bit for each signal. .NET leaves these as they are but for the
    /// ones that it needs itself, and has the process ignore <c>SIGPIPE</c>, which is not told of here.
    /// </summary>
    public static ulong FindIgnored()
    {
        ulong found = 0;
        for (int signal = 1; signal < FirstOfRealTime; signal++)
        {
            int number = NumberOfOwn(signal);
            if (signal == SignalSet.Pipe || number == 0 || !IsIgnored(GetAction(number)))
            {
                continue;
            }

            found |= SignalSet.Of(signal);
            lock (s_usedSignals)
            {
                s_usedSignals.TryAdd(signal, new(ActionOf(Default)) { Use = SignalUse.Ignored });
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
        ulong* set = stackalloc ulong[WordsOfSignalSet];
        return !HasProcesses || pthread_sigmask(0, null, set) != 0 ? 0 : ReadSet(set);
    }

    /// <summary>
    /// Whether a signal that all threads of the process block waits for the first one of them alone, which is none of the
    /// program's: macOS does not give it to another one that blocks it no longer, nor tell that one of it.
    /// </summary>
    public static bool LeavesBlockedToFirstThread => s_isMacOS;

    /// <summary>What has come to the process and all of its threads block (<see cref="FindBlocked"/>), a bit for each signal.</summary>
    public static ulong FindPending()
    {
        ulong* set = stackalloc ulong[WordsOfSignalSet];
        return !HasProcesses || sigpending(set) != 0 ? 0 : ReadSet(set);
    }

    private static ulong ReadSet(ulong* set)
    {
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
    /// Has the process take signals that it was started to block (<see cref="FindBlocked"/>), on a thread that is there for that
    /// alone and stays: were it the program's, all others would block them again once that one has ended. Those that have come
    /// are taken when this returns.
    /// </summary>
    public static void Unblock(ulong signals)
    {
        lock (s_usedSignals)
        {
            (s_receiver ??= new()).Take(signals);
        }
    }

    private static Receiver? s_receiver;

    private sealed class Receiver
    {
        private readonly SemaphoreSlim _asked = new(0), _done = new(0);
        private ulong _signals;

        public Receiver() => new Thread(Run) { IsBackground = true, Name = "Signals of other processes" }.Start();

        /// <summary>Has the thread take some more. One thread asks at a time.</summary>
        public void Take(ulong signals)
        {
            _signals = signals;
            _asked.Release();
            _done.Wait();
        }

        private void Run()
        {
            while (true)
            {
                _asked.Wait();
                UnblockHere(_signals);
                _done.Release();
            }
        }
    }

    /// <summary>Has the calling thread take signals that it blocks.</summary>
    private static void UnblockHere(ulong signals) => UnblockNumbers(s_isMacOS ? MacOS.SignalsOf(signals) : signals);

    /// <param name="signals">A bit for each, by the system's own numbers.</param>
    private static void UnblockNumbers(ulong signals)
    {
        ulong* set = stackalloc ulong[WordsOfSignalSet];
        new Span<ulong>(set, WordsOfSignalSet).Clear();
        *set = signals;
        _ = pthread_sigmask(s_isMacOS ? 2 : 1, set, null);
    }

    private const int WordsOfSignalSet = 16;

    /// <summary>The signals of other processes and of the system that a program can be told of (<see cref="Use"/>), a bit for each.</summary>
    public static ulong SignalsToTell => ToldSignals.All;

    // (a type of its own: this is asked for by programs with something to do about signals alone)
    private static class ToldSignals
    {
        public static readonly ulong All = Find();

        private static ulong Find()
        {
            ulong found = 0;
            for (int signal = 1; signal < FirstOfRealTime; signal++)
            {
                // (nobody is told of two. SIGPIPE comes with every write of the host's own to a pipe that is closed: .NET ignores it)
                bool canBe = s_isWindows ? signal == SignalSet.WindowChanged || RegisteredOnWindows(signal) is not null
                    : signal is not (SignalSet.Kill or SignalSet.Pipe or SignalSet.Stop) && (signal == SignalSet.Continue ? HasProcesses : NumberOfOwn(signal) != 0);
                found |= canBe ? SignalSet.Of(signal) : 0;
            }

            return found;
        }
    }

    /// <summary>
    /// Has the process ignore a signal, and with it whatever program it starts, or tell the program of it, or do again what it
    /// did before. The signals that the runtime needs for itself stay as they are.
    /// </summary>
    /// <param name="tell">
    /// Is told of the signal, by its number, on a thread of .NET's: whether nothing is to be done about it any more. The one that
    /// is given first is told of all that come of the kind.
    /// </param>
    public static void Use(int signal, SignalUse use, Func<int, bool> tell)
    {
        bool canTell = (SignalsToTell & SignalSet.Of(signal)) != 0;
        lock (s_usedSignals)
        {
            if (s_isWindows && signal == SignalSet.WindowChanged)
            {
                ConsoleTerminal.WatchWindow(use == SignalUse.Told ? () => tell(signal) : null);
                return;
            }

            if (s_isWindows || signal == SignalSet.Continue)
            {
                // Windows does nothing about its events that is not said when they come. And .NET has its handler for SIGCONT from
                // the start: that one stays
                if (use != SignalUse.AsBefore && canTell)
                {
                    Register(signal, tell);
                }

                return;
            }

            use = use == SignalUse.Told && !canTell ? SignalUse.AsBefore : use;

            int number = NumberOfOwn(signal);
            if (number == 0)
            {
                return;
            }

            if (!s_usedSignals.TryGetValue(signal, out var used))
            {
                if (use == SignalUse.AsBefore)
                {
                    return;
                }

                s_usedSignals.Add(signal, used = new(GetAction(number)));
            }

            if (used.Use == use)
            {
                return;
            }

            if (use == SignalUse.Told && used.Handler is null)
            {
                Register(signal, tell);

                // (.NET sets its handler once, and not where the signal was ignored when it looked first. It has the same one for
                // all signals, and for SIGCONT in any case. So it is in .NET 10 and 11, and .NET promises nothing of it: with
                // another one TakesTheSignalsThatItWasStartedToLeave fails)
                byte[] handler = GetAction(number);
                used.Handler = IsHandler(handler) ? handler : GetAction(SystemNumberOf(SignalSet.Continue));
                if (signal is SignalSet.ReadsInBackground or SignalSet.WritesInBackground)
                {
                    // The system would make the call again at once that gave the signal, and give it again: the program is told first
                    EndCalls(used.Handler);
                }
            }

            SetAction(number, use switch
            {
                SignalUse.Told => used.Handler!,
                SignalUse.Ignored => ActionOf(Ignores),
                _ => used.Before,
            });
            used.Use = use;
        }
    }

    private static void Register(int signal, Func<int, bool> tell)
    {
        if (!s_registrations.ContainsKey(signal))
        {
            // With the first of these .NET notes the settings of the terminal, and gives it the same ones again whenever the process goes
            // on after a stop, when the program may have set others since. It does not where somebody else sees to SIGCONT
            if (!s_isWindows && signal != SignalSet.Continue)
            {
                Register(SignalSet.Continue, tell);
            }

            // (a number that is above 0 is the system's own)
            var number = s_isWindows ? RegisteredOnWindows(signal)!.Value : (PosixSignal)SystemNumberOf(signal);
            s_registrations.Add(signal, PosixSignalRegistration.Create(number, context => context.Cancel = tell(signal)));
        }
    }

    /// <summary>What .NET calls Ctrl+C, Ctrl+Break, the end of the console, and that of the system, or null for a signal that Windows has nothing like.</summary>
    private static PosixSignal? RegisteredOnWindows(int signal) => signal switch
    {
        1 => PosixSignal.SIGHUP,
        2 => PosixSignal.SIGINT,
        3 => PosixSignal.SIGQUIT,
        15 => PosixSignal.SIGTERM,
        _ => null,
    };

    /// <summary>
    /// Whether the system ends the process as soon as it has been told of a signal, or after a few seconds in any case: Windows
    /// does so as the console is closed, and as it ends itself.
    /// </summary>
    public static bool EndsAfterTelling(int signal) => s_isWindows && signal is 1 or 15;

    /// <summary>Has a program be told when a process that it has started ends or stops, though it is only a part of this process, until what is returned is disposed.</summary>
    public static IDisposable ListenForChildren(Action tell) =>
        PosixSignalRegistration.Create((PosixSignal)SystemNumberOf(SignalSet.Child), _ => tell());

    /// <summary>
    /// Stops the process by a signal, as the system does where nobody has said otherwise (<c>SIGTSTP</c>), and returns when it
    /// goes on.
    /// </summary>
    public static void Stop(int signal)
    {
        int number = SystemNumberOf(signal);
        lock (s_usedSignals)
        {
            byte[]? handler = s_usedSignals.TryGetValue(signal, out var used) && used.Use == SignalUse.Told ? used.Handler : null;
            if (handler is not null)
            {
                SetAction(number, ActionOf(Default));
            }

            // (sent to the thread itself, it is there before this returns. The thread may block it since the process was started)
            UnblockHere(SignalSet.Of(signal));
            _ = PosixThreads.Send(PosixThreads.Self(), number);
            if (handler is not null)
            {
                SetAction(number, handler);
            }
        }
    }

    /// <summary>
    /// Ends the process by a signal, as the system does where nobody has said otherwise. It returns where the system does not:
    /// the first process of a container is not ended so.
    /// </summary>
    public static void EndBy(int signal)
    {
        int number = SystemNumberOf(signal);
        lock (s_usedSignals)
        {
            SetAction(number, ActionOf(Default));
            UnblockHere(SignalSet.Of(signal));
            _ = PosixThreads.Send(PosixThreads.Self(), number);
        }
    }

    /// <summary>What the system does about a signal without a handler.</summary>
    private static byte[] ActionOf(byte handler)
    {
        byte[] action = new byte[SizeOfAction];
        action[0] = handler;
        return action;
    }

    private static byte[] GetAction(int number)
    {
        byte[] action = new byte[SizeOfAction];
        fixed (byte* found = action)
        {
            _ = sigaction(number, null, found);
        }

        return action;
    }

    private static void SetAction(int number, byte[] action)
    {
        fixed (byte* set = action)
        {
            _ = sigaction(number, set, null);
        }
    }

    /// <summary>Has a signal end the call that it interrupts (without <c>SA_RESTART</c>).</summary>
    private static void EndCalls(byte[] action)
    {
        // (sa_flags, behind sa_mask)
        var (at, restarts) = s_isMacOS ? (12, 2) : (136, 0x10000000);
        MemoryMarshal.Write(action.AsSpan(at), MemoryMarshal.Read<int>(action.AsSpan(at)) & ~restarts);
    }

    private static bool IsIgnored(byte[] action) => MemoryMarshal.Read<nint>(action) == Ignores;

    private static bool IsHandler(byte[] action) => MemoryMarshal.Read<nint>(action) is not (Default or Ignores);

    /// <summary>The system's number of a signal, or 0 where there is none or the runtime needs the signal for itself.</summary>
    private static int NumberOfOwn(int signal)
    {
        // (faults, abort, what goes on after a stop, those that stop its threads, and what this library wakes one by:
        // SIGSTKFLT, see Interruption)
        const long OfTheRuntime = 1L << 4 | 1L << 5 | 1L << 6 | 1L << 7 | 1L << 8 | 1L << 11 | 1L << 16 | 1L << SignalSet.Continue;

        // (macOS has none of real time, and .NET stops threads by SIGUSR1 there: with that ignored a garbage collection
        // would wait for a thread that computes until it is done)
        const int StopsThreadsOnMacOS = 10;
        return !HasProcesses || signal >= FirstOfRealTime || (OfTheRuntime >> signal & 1) != 0 ? 0
            : s_isMacOS && signal == StopsThreadsOnMacOS ? 0
            : SystemNumberOf(signal);
    }

    /// <summary>The number that the system has for a signal, or 0 where it has none.</summary>
    private static int SystemNumberOf(int signal) => s_isMacOS ? MacOS.SignalOf(signal) : signal;

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial int sigaction(int signal, void* action, void* before);

    [LibraryImport("libc")]
    private static partial int sigpending(void* set);

    [LibraryImport("libc")]
    private static partial int pthread_sigmask(int how, void* set, void* before);
#pragma warning restore IDE1006
}
