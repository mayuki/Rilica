using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// Terminals: their settings (termios), and what else is asked of one (ioctl). Requests and structures are Linux's.
internal static unsafe partial class HostKernel
{
    /// <summary>The requests that only a program which is all of its process may make: the whole of it has one terminal, or none.</summary>
    public const uint TakeTerminal = 0x540e, GiveTerminalUp = 0x5422, SetForegroundGroup = 0x5410;

    /// <summary>Those that wait until all is written (<c>TCSBRK</c>, <c>TCSBRKP</c>), which no handler has go on (<c>SA_RESTART</c>).</summary>
    public const uint SendBreak = 0x5409, SendLongBreak = 0x5425;

    /// <summary>Whether a descriptor is of a terminal.</summary>
    public static bool IsTerminal(SafeFileHandle descriptor)
    {
        const uint GetSettings = 0x5401;
        byte* settings = stackalloc byte[MacOSTerminals.SizeOfLinuxSettings];
        return HasTerminals && (s_isMacOS ? MacOS.IsTerminal(descriptor) : ioctl(descriptor, GetSettings, settings) != -1);
    }

    /// <summary>Asks a terminal for something, or has it do something. It may have to wait until what was written to it is out.</summary>
    /// <param name="argument">What the request's pointer points at, or its number.</param>
    public static long ControlTerminal(SafeFileHandle terminal, uint request, void* argument)
    {
        int result;
        do
        {
            result = s_isMacOS ? MacOS.ControlTerminal(terminal, request, argument) : ioctl(terminal, request, argument);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        return Answer(result);
    }

    /// <summary>Whether a terminal is that of the process, and another group of processes is the one that uses it now.</summary>
    public static bool IsInBackground(SafeFileHandle terminal)
    {
        const uint GetForegroundGroup = 0x540f;
        int group;
        return ControlTerminal(terminal, GetForegroundGroup, &group) == 0 && group != GetGroup(0);
    }

    /// <summary>
    /// Whether the system does not wait for a terminal (<c>poll</c>): macOS does not for one that was opened as the terminal of
    /// the process, whichever that is (<c>/dev/tty</c>).
    /// </summary>
    public static bool IsNotWaitedFor(int terminal) => s_isMacOS && MacOS.PathOf(terminal) == "/dev/tty";

    /// <summary>
    /// The same terminal by a descriptor that the system waits for: where it does not (<see cref="IsNotWaitedFor"/>), one that is
    /// opened by the terminal's own name in the place of the one given, if the user may.
    /// </summary>
    public static SafeFileHandle OpenToWaitFor(SafeFileHandle terminal)
    {
        if (!IsNotWaitedFor((int)terminal.DangerousGetHandle()) || MacOS.FindTerminalOfProcess() is not { } path
            || GetFileFlags(terminal, out _, out bool nonBlocking) < 0
            || Open(path, FileMode.Open, GetAccess(terminal), append: false, nonBlocking, followsLink: true, 0, out var named, takesTerminal: false) < 0)
        {
            return terminal;
        }

        terminal.Dispose();
        return named;
    }

    /// <summary>
    /// Opens a terminal that is open already once more, for calls that do not wait (<c>O_NONBLOCK</c>): that is of the open file, which
    /// other processes have as well. Null where the user may not, or it cannot be opened by a name.
    /// </summary>
    public static SafeFileHandle? OpenImpatiently(SafeFileHandle terminal)
    {
        // (by the name of the side that makes a terminal there would be another one)
        int number = (int)terminal.DangerousGetHandle();
        return PathOf(number) is { } name && !name.EndsWith("/ptmx", StringComparison.Ordinal)
            && Open(
                s_isMacOS ? name : $"/proc/self/fd/{number}", FileMode.Open, GetAccess(terminal), append: false, nonBlocking: true, followsLink: true, 0,
                out var opened, takesTerminal: false) == 0
            ? opened : null;
    }

    /// <summary>
    /// Has the calling thread block signals until what is returned is disposed. The system does not stop a process for what a
    /// thread does with a terminal that blocks the signal for that.
    /// </summary>
    public static BlockedHere BlockHere(ulong signals)
    {
        signals = HasProcesses ? signals & ~FindBlocked() : 0;
        if (signals != 0)
        {
            ulong* set = stackalloc ulong[WordsOfSignalSet];
            new Span<ulong>(set, WordsOfSignalSet).Clear();
            *set = s_isMacOS ? MacOS.SignalsOf(signals) : signals;
            _ = pthread_sigmask(s_isMacOS ? 1 : 0, set, null);
        }

        return new(signals);
    }

    /// <param name="signals">What the thread did not block before, a bit for each.</param>
    public readonly struct BlockedHere(ulong signals) : IDisposable
    {
        public void Dispose()
        {
            if (signals != 0)
            {
                UnblockHere(signals);
            }
        }
    }

    private static partial class MacOS
    {
        // The requests that no function of the C library makes, by Linux's numbers and by the system's own
        private static uint RequestOf(uint request) => request switch
        {
            0x540c => 0x2000740d, // TIOCEXCL
            0x540d => 0x2000740e, // TIOCNXCL
            TakeTerminal => 0x20007461, // TIOCSCTTY
            0x5411 => 0x40047473, // TIOCOUTQ
            0x5413 => 0x40087468, // TIOCGWINSZ
            0x5414 => 0x80087467, // TIOCSWINSZ
            0x5415 => 0x4004746a, // TIOCMGET
            0x5416 => 0x8004746c, // TIOCMBIS
            0x5417 => 0x8004746b, // TIOCMBIC
            0x5418 => 0x8004746d, // TIOCMSET
            0x541b => 0x4004667f, // FIONREAD
            0x5420 => 0x80047470, // TIOCPKT
            0x5424 => 0x4004741a, // TIOCGETD
            GiveTerminalUp => 0x20007471, // TIOCNOTTY
            0x5427 => 0x2000747b, // TIOCSBRK
            0x5428 => 0x2000747a, // TIOCCBRK
            _ => 0,
        };

        public static bool IsTerminal(SafeFileHandle descriptor) => isatty(descriptor) == 1;

        /// <inheritdoc cref="HostKernel.ControlTerminal"/>
        public static int ControlTerminal(SafeFileHandle terminal, uint request, void* argument)
        {
            const uint GetSettings = 0x5401, SetSettings = 0x5402, SetAtLeast = SetSettings + 2;
            int number = (int)(nint)argument;
            switch (request)
            {
                case GetSettings:
                    MacOSTerminals.Settings found;
                    int result = tcgetattr(terminal, &found);
                    if (result != -1)
                    {
                        MacOSTerminals.ToLinux(in found, new Span<byte>(argument, MacOSTerminals.SizeOfLinuxSettings));
                    }

                    return result;

                case >= SetSettings and <= SetAtLeast:
                    // (what Linux has no word for stays as it is)
                    MacOSTerminals.Settings settings;
                    if (tcgetattr(terminal, &settings) == -1)
                    {
                        return -1;
                    }

                    MacOSTerminals.FromLinux(new ReadOnlySpan<byte>(argument, MacOSTerminals.SizeOfLinuxSettings), ref settings);
                    return tcsetattr(terminal, (int)(request - SetSettings), &settings);

                // (with a number other than 0, Linux only waits: that is its tcdrain)
                case SendBreak:
                    return number == 0 ? tcsendbreak(terminal, 0) : tcdrain(terminal);
                case SendLongBreak:
                    return tcsendbreak(terminal, 0);

                // (what is to be done is counted from 1 here, and from 0 there)
                case 0x540a: // TCXONC
                    return tcflow(terminal, number + 1);
                case 0x540b: // TCFLSH
                    return tcflush(terminal, number + 1);

                case 0x540f: // TIOCGPGRP
                    return Give(tcgetpgrp(terminal), argument);
                case SetForegroundGroup:
                    return tcsetpgrp(terminal, *(int*)argument);
                case 0x5429: // TIOCGSID
                    return Give(tcgetsid(terminal), argument);

                default:
                    const int NotTerminal = 25;
                    if (RequestOf(request) is not 0 and var own)
                    {
                        return ioctl(terminal, own, 0, 0, 0, 0, 0, 0, argument);
                    }

                    Marshal.SetLastPInvokeError(NotTerminal);
                    return -1;
            }

            static int Give(int result, void* to)
            {
                if (result == -1)
                {
                    return -1;
                }

                *(int*)to = result;
                return 0;
            }
        }

        /// <summary>The path of the terminal that this process is in, or null where it is in none.</summary>
        public static string? FindTerminalOfProcess()
        {
            // struct proc_bsdinfo (PROC_PIDTBSDINFO), which has the number of the terminal's device behind the process's names
            const int Information = 3, Size = 136, DeviceAt = 108, None = -1, CharacterDevice = 0x2000, LongestName = 128;
            byte* found = stackalloc byte[Size], name = stackalloc byte[LongestName];
            return proc_pidinfo(Environment.ProcessId, Information, 0, found, Size) == Size && *(int*)(found + DeviceAt) is not None and var device
                && devname_r(device, CharacterDevice, name, LongestName) != null
                ? "/dev/" + Marshal.PtrToStringUTF8((nint)name) : null;
        }

        [LibraryImport("libc")]
        private static partial int isatty(SafeFileHandle descriptor);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcgetattr(SafeFileHandle terminal, MacOSTerminals.Settings* settings);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcsetattr(SafeFileHandle terminal, int when, MacOSTerminals.Settings* settings);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcsendbreak(SafeFileHandle terminal, int duration);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcdrain(SafeFileHandle terminal);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcflow(SafeFileHandle terminal, int what);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcflush(SafeFileHandle terminal, int which);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcgetpgrp(SafeFileHandle terminal);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcsetpgrp(SafeFileHandle terminal, int group);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int tcgetsid(SafeFileHandle terminal);

        [LibraryImport("libc")]
        private static partial int proc_pidinfo(int process, int kind, ulong argument, void* buffer, int size);

        [LibraryImport("libc")]
        private static partial byte* devname_r(int device, ushort kind, byte* name, int size);
    }
}
