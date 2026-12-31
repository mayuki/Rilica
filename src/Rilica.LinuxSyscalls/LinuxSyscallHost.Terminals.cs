using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// Terminals: the one that the process is in, by its standard streams or by /dev/tty, and others that the program opens.
//
// They are the operating system's, and so are their settings (termios): they stay as the program leaves them when it ends, and
// whoever else has the terminal sees what the program does with it. The application that a program is a part of is such a one.
public sealed partial class LinuxSyscallHost
{
    /// <summary>The system's descriptor of a terminal, or null for what is none, or is one that the system has no descriptor for (a console of Windows).</summary>
    private static SafeFileHandle? TerminalOf(Descriptor? open) => open switch
    {
        SystemDescriptor { Kind: SystemKind.Terminal, Underlying.SystemHandle: SafeFileHandle handle } => handle,
        StreamDescriptor { IsTerminal: true, Handle: { } handle } => handle,
        _ => null,
    };

    /// <summary>
    /// What a terminal is asked (<c>ioctl</c>), with the size of what the request's pointer points at (0 where it has a number in
    /// its place), and whether the answer goes there: null for what is asked of other descriptors, or is not here.
    /// </summary>
    /// <remarks>
    /// Not here: to type for whoever reads the terminal (<c>TIOCSTI</c>), which many a Linux refuses by now, what only the
    /// screen and the keyboard of the machine have, and the settings as they were before POSIX (<c>TCGETA</c>).
    /// </remarks>
    private static (int Size, bool IsAnswered)? ArgumentOfTerminal(uint request)
    {
        const int Settings = MacOSTerminals.SizeOfLinuxSettings, WindowSize = 8;
        return request switch
        {
            0x5401 => (Settings, true), // TCGETS
            0x5402 or 0x5403 or 0x5404 => (Settings, false), // TCSETS, TCSETSW, TCSETSF
            0x802c542a => (Settings + 8, true), // TCGETS2, with the two speeds behind them
            0x402c542b or 0x402c542c or 0x402c542d => (Settings + 8, false), // TCSETS2, TCSETSW2, TCSETSF2
            HostKernel.SendBreak or HostKernel.SendLongBreak => (0, false), // TCSBRK, TCSBRKP
            0x540a or 0x540b => (0, false), // TCXONC, TCFLSH
            0x540c or 0x540d => (0, false), // TIOCEXCL, TIOCNXCL
            HostKernel.TakeTerminal or HostKernel.GiveTerminalUp => (0, false), // TIOCSCTTY, TIOCNOTTY
            0x540f or 0x5429 => (sizeof(int), true), // TIOCGPGRP, TIOCGSID
            0x5424 or 0x80045440 => (sizeof(int), true), // TIOCGETD, TIOCGEXCL
            HostKernel.SetForegroundGroup => (sizeof(int), false), // TIOCSPGRP
            0x5411 or 0x541b => (sizeof(int), true), // TIOCOUTQ, FIONREAD
            0x5413 => (WindowSize, true), // TIOCGWINSZ
            0x5414 => (WindowSize, false), // TIOCSWINSZ
            0x5415 => (sizeof(int), true), // TIOCMGET
            0x5416 or 0x5417 or 0x5418 => (sizeof(int), false), // TIOCMBIS, TIOCMBIC, TIOCMSET
            0x5427 or 0x5428 => (0, false), // TIOCSBRK, TIOCCBRK

            // Those of the side of a pseudo-terminal that makes it: TIOCPKT, TIOCSPTLCK, TIOCGPTN, TIOCGPTLCK and TIOCGPKT
            0x5420 or 0x40045431 => (sizeof(int), false),
            0x80045430 or 0x80045439 or 0x80045438 => (sizeof(int), true),
            0x80045432 => (sizeof(int), true), // TIOCGDEV
            _ => null,
        };
    }

    /// <summary>
    /// Asks a terminal for something, or changes it: null where the descriptor is of no terminal, or the request is one of any
    /// descriptor. It may wait until the terminal has shown what was written, or stop the process.
    /// </summary>
    private unsafe long? ControlTerminal(long descriptor, uint request, long argument)
    {
        if (ArgumentOfTerminal(request) is not { } asked || Find(descriptor) is not { } open)
        {
            return null;
        }

        var terminal = TerminalOf(open);
        var console = ConsoleOf(open);
        if (terminal is null && console is null)
        {
            return null;
        }

        // (which terminal the process is in, and which of its processes may read, is not a part's to say)
        if (request is HostKernel.TakeTerminal or HostKernel.GiveTerminalUp or HostKernel.SetForegroundGroup && !IsTheProcess)
        {
            return Error(LinuxErrno.NotPermitted);
        }

        void* given = asked.Size == 0 ? (void*)argument : _memory.PointerTo(argument, asked.Size, writes: asked.IsAnswered);
        if (terminal is null)
        {
            return ControlConsole(console!, request, given);
        }

        var thread = CurrentSignals;
        using var wait = thread.Enter();
        SystemWait.LookBeforeCall();
        using var use = new TerminalUse(this, thread, terminal, SignalSet.WritesInBackground);
        return HostKernel.ControlTerminal(terminal, request, given);
    }

    /// <summary>The console of Windows that a descriptor is of, or null for what is none.</summary>
    private HostDescriptor? ConsoleOf(Descriptor open) => open switch
    {
        SystemDescriptor { Kind: SystemKind.Terminal, Underlying: { SystemHandle: null } console } => console,
        StreamDescriptor { IsConsole: true, Number: var number } => SystemDescriptors.FindConsole(number),
        _ => null,
    };

    /// <summary>The same as <see cref="ControlTerminal"/> of a console, which has no groups of processes that take turns at it: this one has it.</summary>
    private unsafe long ControlConsole(HostDescriptor console, uint request, void* argument)
    {
        const uint GetForegroundGroup = 0x540f, GetSession = 0x5429;
        switch (request)
        {
            case GetForegroundGroup or GetSession:
                *(int*)argument = _processId;
                return 0;
            case HostKernel.SetForegroundGroup:
                return *(int*)argument == _processId ? 0 : Error(LinuxErrno.NotPermitted);
            default:
                return console.Control(request, argument);
        }
    }

    /// <summary>Opens the console that the process is in, whatever its standard streams are (<c>/dev/tty</c>).</summary>
    private long OpenConsole(int accessMode, bool nonBlocking, out Descriptor? opened)
    {
        opened = null;
        if (SystemDescriptors.Console is null && ConsoleTerminal.OfProcess is { } terminal)
        {
            SystemDescriptors.Console = (terminal, 0);
        }

        if (SystemDescriptors.Console is null)
        {
            return Error(LinuxErrno.NoDeviceOrAddress);
        }

        var console = SystemDescriptors.OpenConsole(accessMode);
        console.SetNonBlocking(nonBlocking);
        opened = new SystemDescriptor(console);
        return 0;
    }

    /// <summary>Has the program read and write a console as the standard streams of the process's own.</summary>
    /// <param name="streams">What each of the streams is for the host's caller, or null for one that is not of the console.</param>
    internal void SetProcessConsole(ConsoleTerminal terminal, params ReadOnlySpan<Stream?> streams)
    {
        int numbers = 0;
        for (int i = 0; i < streams.Length; i++)
        {
            if (streams[i] is { } stream)
            {
                _descriptors[i] = new StreamDescriptor(i, stream, isTerminal: true, isOfTheSystem: true) { IsConsole = true };
                numbers |= 1 << i;
            }
        }

        SystemDescriptors.Console = (terminal, numbers);
    }

    /// <summary>
    /// Writes to a terminal that is a standard stream of the process's, which may wait for as long as somebody has it stand still
    /// (Ctrl+S). One buffer after the other: what other threads write comes between them at the most.
    /// </summary>
    private long WriteToTerminal(StreamDescriptor standard, ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        var terminal = standard.Impatient ?? standard.Handle!;
        var thread = CurrentSignals;
        using var wait = thread.Enter();
        SystemWait.LookBeforeCall();
        using var use = new TerminalUse(this, thread, terminal, SignalSet.WritesInBackground);
        while (true)
        {
            long result = HostKernel.Write(terminal, buffers);
            if (result != Error(LinuxErrno.Again) || standard.IsNonBlocking)
            {
                return result;
            }

            // Another process that has the same open file does not wait for room in it (O_NONBLOCK), but this one does
            var entry = new HostKernel.PollEntry { Descriptor = (int)terminal.DangerousGetHandle(), Asked = HostKernel.PollOutput };
            if (SystemDescriptors.Poll(new Span<HostKernel.PollEntry>(ref entry), [null], null) is < 0 and var error)
            {
                return error;
            }
        }
    }

    /// <summary>
    /// Has the process not end by a signal, until what is returned is disposed, as the program's terminals are closed: with the side that
    /// makes one, the process that has the other one for its own gets <c>SIGHUP</c>, which natively finds no program any more.
    /// </summary>
    private TerminalsLeft LeaveTerminals()
    {
        bool hasTerminals;
        lock (_lock)
        {
            hasTerminals = IsTheProcess && HostKernel.HasTerminals && _descriptors.Exists(static open => open is SystemDescriptor { Kind: SystemKind.Terminal });
        }

        if (!hasTerminals)
        {
            return default;
        }

        lock (_signalLock)
        {
            HostKernel.Use(SignalSet.HangUp, HostKernel.SignalUse.Ignored, TakeFromOutside);
        }

        return new(this);
    }

    /// <summary>The time in which the terminals are closed.</summary>
    private readonly struct TerminalsLeft(LinuxSyscallHost host) : IDisposable
    {
        public void Dispose()
        {
            if (host is not null)
            {
                lock (host._signalLock)
                {
                    host.Arrange(SignalSet.HangUp);
                }
            }
        }
    }

    /// <summary>
    /// When a thread was last given one of the two signals that stop who uses a terminal from the background, once that was over: also
    /// when the process was stopped by it and has gone on. While that lasts it is <see cref="IsBeingTold"/>, and 0 before the first one.
    /// </summary>
    private long _toldByCall;

    private const long IsBeingTold = long.MaxValue;

    /// <summary>The terminals that threads use just now. Its own lock.</summary>
    private readonly List<TerminalUse> _terminalUses = [];

    /// <summary>
    /// Whether one of the two signals is that of a call which a thread makes just now or has just made, so that the thread itself has the
    /// program be told of it. It comes more than once for one call where another thread of the process takes it from the system first:
    /// the system makes the call again then.
    /// </summary>
    private bool IsToldByCall(int signal)
    {
        // (.NET tells some microseconds later, or some milliseconds where all processors have work)
        var latest = TimeSpan.FromSeconds(1);
        long told = Volatile.Read(ref _toldByCall);
        if (told == IsBeingTold || (told != 0 && Stopwatch.GetElapsedTime(told) < latest))
        {
            return true;
        }

        lock (_terminalUses)
        {
            return _terminalUses.Exists(use => use.IsInterruptedBy(signal));
        }
    }

    /// <summary>
    /// The time in which a thread uses a terminal, which may be one that other processes use now. The system sends the process a
    /// signal then, unless the thread blocks it, and does so again whenever the call is made again.
    /// </summary>
    /// <remarks>
    /// What the program blocks or ignores the thread blocks for the system in this time: such a program may change the terminal,
    /// and is told that it cannot read. Any other is told of the signal by the thread, once that has ended the call.
    /// </remarks>
    private sealed class TerminalUse : IDisposable
    {
        private readonly LinuxSyscallHost _host;
        private readonly ThreadSignals _thread;
        private readonly SafeFileHandle _terminal;
        private readonly int _signal;
        private readonly HostKernel.BlockedHere _blocked;

        /// <param name="signal">What comes for it: that for who reads, or that for who writes or changes something.</param>
        public TerminalUse(LinuxSyscallHost host, ThreadSignals thread, SafeFileHandle terminal, int signal)
        {
            (_host, _thread, _terminal, _signal) = (host, thread, terminal, signal);
            if ((thread.Mask & SignalSet.Of(signal)) != 0 || host._signalActions[signal].IsIgnored)
            {
                _blocked = HostKernel.BlockHere(SignalSet.Of(signal));
            }

            lock (host._terminalUses)
            {
                host._terminalUses.Add(this);
            }

            thread.Terminal = this;
        }

        public bool IsInterruptedBy(int signal) => signal == _signal && HostKernel.IsInBackground(_terminal);

        /// <inheritdoc cref="SystemWait.RaiseForCall"/>
        public bool Raise()
        {
            if (!_host.IsTheProcess || !HostKernel.IsInBackground(_terminal))
            {
                return false;
            }

            // (this returns only when the process has gone on, if the signal stops it)
            Volatile.Write(ref _host._toldByCall, IsBeingTold);
            _host.Raise(new SignalInfo(_signal, SignalInfo.ByKernel, IsFromOutside: true), _thread.Group, sender: _thread);
            Volatile.Write(ref _host._toldByCall, Stopwatch.GetTimestamp());
            return true;
        }

        public void Dispose()
        {
            _thread.Terminal = null;
            lock (_host._terminalUses)
            {
                _host._terminalUses.Remove(this);
            }

            _blocked.Dispose();
        }
    }
}
