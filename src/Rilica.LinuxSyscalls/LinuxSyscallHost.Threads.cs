using System.Diagnostics;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// The threads that run a program: their numbers, what they have for themselves, and how they wait for each other.
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// The number of the thread that makes the call. A program with a memory of its own has one thread, whichever
    /// thread of the host's that is at the time, and it has the number of the process, as the first one of Linux's. So
    /// has the first one of a program that is all of its process.
    /// </summary>
    private long ThreadId => TakesHostAddresses ? CurrentThread?.Number ?? NumberOf(Environment.CurrentManagedThreadId) : _processId;

    /// <summary>
    /// The number that a thread of .NET's has here. No other thread of the process has it, and it is the same whichever
    /// host the thread has, since a library that several threads call knows by it whose a lock is. It is no thread's of the
    /// system's.
    /// </summary>
    private static long NumberOf(int managedThreadId) => Environment.ProcessId + (long)managedThreadId;

    /// <summary>
    /// A wait on a word of memory, and the wake of those that wait. Where threads run the program as they like it is
    /// that of <see cref="AtomicWaiters"/>. A program with a memory of its own has one: nobody waits when there is a
    /// wake, and nothing ends a wait but the time it is given, or a signal.
    /// </summary>
    /// <param name="bits">With the two operations that have them, for which of 32 bits it waits or wakes.</param>
    private unsafe long Futex(long address, long operation, int value, long timeout, long second, uint bits)
    {
        const long Private = 0x80, ByRealTime = 0x100, Wait = 0, Wake = 1, Requeue = 3, WaitForBits = 9, WakeForBits = 10;
        long asked = operation & ~(Private | ByRealTime);
        bool isByRealTime = (operation & ByRealTime) != 0;
        if (asked is not (Wait or Wake or Requeue or WaitForBits or WakeForBits) || (isByRealTime && asked != WaitForBits))
        {
            return Error(LinuxErrno.NotImplemented);
        }

        if (asked is Wait or Wake or Requeue)
        {
            bits = uint.MaxValue;
        }

        if (address % sizeof(int) != 0 || bits == 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        switch (asked)
        {
            // (Linux looks at the number when it has woken one)
            case Wake or WakeForBits:
                return TakesHostAddresses ? AtomicWaiters.Notify((void*)address, Math.Max(value, 1), bits) : 0;

            // Wakes some, and has others wait at another address (as many as the argument in the timeout's place says).
            // Those are woken as well: each looks at what it waits for again, and then waits there itself.
            case Requeue:
                int others = (int)timeout;
                return value < 0 || others < 0 || second % sizeof(int) != 0 ? Error(LinuxErrno.Invalid)
                    : TakesHostAddresses ? AtomicWaiters.Notify((void*)address, (int)Math.Min((long)value + others, int.MaxValue))
                    : 0;

            default:
                Int128? time = null;
                if (timeout != 0 && (time = ReadTime(timeout)) is null)
                {
                    return Error(LinuxErrno.Invalid);
                }

                if (asked == WaitForBits && time is { } end)
                {
                    // (until then, and not for as long)
                    time = Int128.Max(end - Now(isByRealTime ? 0 : 1)!.Value, 0);
                }

                return TakesHostAddresses ? WaitForThread(address, value, time, bits) : WaitAlone(address, value, time);
        }
    }

    private unsafe long WaitForThread(long address, int value, Int128? time, uint bits)
    {
        // (the address is checked, and then read under the lock of those that wait there)
        _ = _memory.GetSpan(address, sizeof(int));
        var thread = CurrentSignals;
        long limit = time is { } given ? (long)Int128.Min(given, long.MaxValue) : -1, begun = Stopwatch.GetTimestamp();
        for (long left = limit; ;)
        {
            switch (AtomicWaiters.Wait32((int*)address, value, left, thread.Waits, bits))
            {
                case AtomicWaiters.Woken:
                    return 0;
                case AtomicWaiters.NotEqual:
                    return Error(LinuxErrno.Again);
                case AtomicWaiters.Interrupted when thread.EndsWait():
                    return Error(LinuxErrno.Interrupted);
                case AtomicWaiters.Interrupted:
                    left = limit < 0 ? limit : Math.Max(limit - Stopwatch.GetElapsedTime(begun).Ticks * TimeSpan.NanosecondsPerTick, 0);
                    break;
                default:
                    return Error(LinuxErrno.TimedOut);
            }
        }
    }

    private long WaitAlone(long address, int value, Int128? time)
    {
        if (_memory.ReadInt32(address) != value)
        {
            return Error(LinuxErrno.Again);
        }

        // (a handler may be what changes it, if anything is that calls one)
        var group = CurrentSignals.Group;
        if (time is null && !group.Timer.IsSet && !(_hasHandlers && group.HasSenders))
        {
            throw new InvalidOperationException($"The program waits at 0x{address:x} for another thread, and there is none: it would wait forever.");
        }

        return WaitFor(time ?? s_longestWait, out _) ? Error(LinuxErrno.TimedOut) : Error(LinuxErrno.Interrupted);
    }

    /// <summary>
    /// Has all threads of the program see in one order what they have written (<c>membarrier</c>), so that one of two that share
    /// something can do without a barrier of its own. .NET does the same for the whole process.
    /// </summary>
    /// <remarks>
    /// Linux refuses it to a process that has not registered (<c>EPERM</c>). musl would send signals then, to the threads that it
    /// knows alone, and those that call a library are none of them.
    /// </remarks>
    private static long OrderThreads(long command, long flags)
    {
        const long Query = 0, OfProcess = 8, RegisterProcess = 16;
        if (flags != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        switch (command)
        {
            case Query:
                return OfProcess | RegisterProcess;
            case OfProcess:
                Interlocked.MemoryBarrierProcessWide();
                return 0;
            case RegisterProcess:
                return 0;
            default:
                return Error(LinuxErrno.Invalid);
        }
    }

    /// <summary>What a library has for a thread that called it (<c>struct pthread</c> in musl), until the thread has ended.</summary>
    private static unsafe long AllocateThreadArea(long size) => (long)ThreadMemory.AllocateZeroed((nuint)size, 16);

    /// <summary>
    /// Writes where the stack begins and ends that the program runs on: the thread's. A program with a memory of its own
    /// has its stack there, where the linker laid it out, and knows that itself: nothing is written for it.
    /// </summary>
    private long GetStackBounds(long bounds)
    {
        if (!TakesHostAddresses)
        {
            return 0;
        }

        if (HostKernel.GetStackBounds() is not var (low, high))
        {
            return Error(LinuxErrno.NotSupported);
        }

        _memory.WriteInt64(bounds, low);
        _memory.WriteInt64(bounds + 8, high);
        return 0;
    }
}
