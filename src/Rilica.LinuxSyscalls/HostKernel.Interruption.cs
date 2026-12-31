using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// How a thread is brought back from a call of the system's in which it waits
internal static unsafe partial class HostKernel
{
    /// <summary>
    /// What the system knows the thread that asks by, for <see cref="TryInterrupt"/>; 0 where no thread can be brought
    /// back from the system.
    /// </summary>
    public static nint CurrentThread => PosixThreads.Self is null ? 0 : PosixThreads.Self();

    /// <summary>
    /// Has a call end with <c>EINTR</c> in which a thread waits, which must not have ended: false where that cannot be
    /// done. If the thread is in no call this ends the next one that waits, unless <see cref="TakeInterruptions"/> is
    /// called before.
    /// </summary>
    public static bool TryInterrupt(nint thread) => Interruption.Number != 0 && PosixThreads.Send(thread, Interruption.Number) == 0;

    /// <summary>
    /// Has nothing on its way any more that interrupts the thread that asks. A signal that was sent to a thread comes to it
    /// at the end of its next call of the system at the latest, whichever that is: this is one that does nothing.
    /// </summary>
    public static void TakeInterruptions() => _ = PosixThreads.ParentProcess();

    /// <summary>
    /// Has the thread that asks, and those that it starts from now on, be brought back also where the process was started to
    /// block the signal for that.
    /// </summary>
    public static void AllowInterruptions()
    {
        if (Interruption.Number is > 0 and var number)
        {
            UnblockNumbers(SignalSet.Of(number));
        }
    }

    private static class PosixThreads
    {
        public static readonly delegate* unmanaged<nint> Self = (delegate* unmanaged<nint>)Find("pthread_self");
        public static readonly delegate* unmanaged<nint, int, int> Send = (delegate* unmanaged<nint, int, int>)Find("pthread_kill");
        public static readonly delegate* unmanaged<int> ParentProcess = (delegate* unmanaged<int>)Find("getppid");

        public static nint Find(string name) =>
            (s_isLinux || s_isMacOS) && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), name, out nint found) ? found : 0;
    }

    /// <summary>
    /// The signal by which a thread is brought back. Its handler has nothing to do, and must be code that can run wherever
    /// the thread is, which no method of .NET's is: so it is a function of the C library that reads its argument and
    /// nothing else (<c>abs</c>). It is set without <c>SA_RESTART</c>, so that the call that it finds ends. That is done when
    /// a thread is to be brought back for the first time: a process where none is has no signal taken for it.
    /// </summary>
    private static class Interruption
    {
        /// <summary>Which signal it is, or 0 for none.</summary>
        public static readonly int Number = Choose();

        // (SIGEMT, SIGSTKFLT: signals that no processor of today is the cause of. Those of real time, which are taken where
        // Linux's is in use, may not be sent where the user has too many waiting already)
        private const int EmulatorTrap = 7, StackFault = 16;

        private static int Choose()
        {
            // (struct sigaction begins with the handler everywhere; the mask and the flags after it are to be 0. The
            // largest has 152 bytes)
            const int SizeOfAction = 256;
            var act = (delegate* unmanaged<int, void*, void*, int>)PosixThreads.Find("sigaction");
            nint nothing = PosixThreads.Find("abs");
            if (act is null || nothing == 0)
            {
                return 0;
            }

            nint* action = stackalloc nint[SizeOfAction / sizeof(nint)];
            foreach (int number in s_isMacOS ? (ReadOnlySpan<int>)[EmulatorTrap] : [StackFault, 64, 63, 62, 61, 60])
            {
                // One that nobody else in the process has a use for, or that another copy of this has taken already
                new Span<nint>(action, SizeOfAction / sizeof(nint)).Clear();
                if (act(number, null, action) != 0 || (action[0] != 0 && action[0] != nothing))
                {
                    continue;
                }

                if (action[0] == nothing)
                {
                    return number;
                }

                new Span<nint>(action, SizeOfAction / sizeof(nint)).Clear();
                action[0] = nothing;
                if (act(number, action, null) == 0)
                {
                    return number;
                }
            }

            return 0;
        }
    }
}
