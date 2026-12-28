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
    /// Not here: to type for whoever reads the terminal (<c>TIOCSTI</c>), which Linux itself refuses by now, what only the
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
        if (ArgumentOfTerminal(request) is not { } asked || TerminalOf(Find(descriptor)) is not { } terminal)
        {
            return null;
        }

        // (which terminal the process is in, and which of its processes may read, is not a part's to say)
        if (request is HostKernel.TakeTerminal or HostKernel.GiveTerminalUp or HostKernel.SetForegroundGroup && !IsTheProcess)
        {
            return Error(LinuxErrno.NotPermitted);
        }

        void* given = asked.Size == 0 ? (void*)argument : _memory.PointerTo(argument, asked.Size, writes: asked.IsAnswered);
        var thread = CurrentSignals;
        using var wait = thread.Enter();
        SystemWait.LookBeforeCall();
        using var use = new TerminalUse(this, thread, terminal, SignalSet.WritesInBackground);
        return HostKernel.ControlTerminal(terminal, request, given);
    }

    /// <summary>
    /// Writes to a terminal that is a standard stream of the process's, which may wait for as long as somebody has it stand still
    /// (Ctrl+S). One buffer after the other: what other threads write comes between them at the most.
    /// </summary>
    private long WriteToTerminal(SafeFileHandle terminal, ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        var thread = CurrentSignals;
        using var wait = thread.Enter();
        SystemWait.LookBeforeCall();
        using var use = new TerminalUse(this, thread, terminal, SignalSet.WritesInBackground);
        while (true)
        {
            long result = HostKernel.Write(terminal, buffers);
            if (result != Error(LinuxErrno.Again))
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
    /// How often the program was told of one of the two signals that stop who uses a terminal from the background, once that was
    /// over: also when the process was stopped by it and has gone on.
    /// </summary>
    private int _toldOfTerminal;

    /// <summary>
    /// The time in which a thread uses a terminal, which may be one that other processes use now. The system sends the process a
    /// signal then, unless the thread blocks it, and does so again whenever the call is made again.
    /// </summary>
    /// <remarks>
    /// What the program blocks or ignores the thread blocks for the system in this time: such a program may change the terminal,
    /// and is told that it cannot read. Any other is told of the signal by .NET, some time after that has ended the call.
    /// </remarks>
    private sealed class TerminalUse : IDisposable
    {
        private readonly LinuxSyscallHost _host;
        private readonly ThreadSignals _thread;
        private readonly SafeFileHandle _terminal;
        private readonly HostKernel.BlockedHere _blocked;
        private int _told;

        /// <param name="signal">What comes for it: that for who reads, or that for who writes or changes something.</param>
        public TerminalUse(LinuxSyscallHost host, ThreadSignals thread, SafeFileHandle terminal, int signal)
        {
            (_host, _thread, _terminal) = (host, thread, terminal);
            _told = Volatile.Read(ref host._toldOfTerminal);
            if ((thread.Mask & SignalSet.Of(signal)) != 0 || host._signalActions[signal].IsIgnored)
            {
                _blocked = HostKernel.BlockHere(SignalSet.Of(signal));
            }

            thread.Terminal = this;
        }

        /// <inheritdoc cref="SystemWait.AwaitSignal"/>
        public bool AwaitSignal()
        {
            if (!_host.IsTheProcess || !HostKernel.IsInBackground(_terminal))
            {
                return false;
            }

            var patience = TimeSpan.FromSeconds(1);
            long begun = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (Volatile.Read(ref _host._toldOfTerminal) == _told && !_thread.Waits.IsRequested && Stopwatch.GetElapsedTime(begun) < patience)
            {
                spin.SpinOnce();
            }

            _told = Volatile.Read(ref _host._toldOfTerminal);
            return true;
        }

        public void Dispose()
        {
            _thread.Terminal = null;
            _blocked.Dispose();
        }
    }
}
