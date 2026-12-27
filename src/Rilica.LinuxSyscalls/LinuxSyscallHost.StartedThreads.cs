using System.Runtime.ExceptionServices;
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

        /// <summary>What the program knows the thread by.</summary>
        public long Number { get; } = number;

        /// <summary>The signals that the thread says it does not take.</summary>
        public long SignalMask { get; set; }

        /// <summary>The name that the program gave it, or the thread that started it: bytes, which need not be UTF-8.</summary>
        public byte[]? Name { get; set; }

        /// <summary>What another thread ends its waits by.</summary>
        public WaitInterruption Waits { get; } = new();

        /// <summary>Whether there is a thread that can end its waits. (One of a library's can always be ended by the host.)</summary>
        public bool HasOthers => Group == Group.Host._threadsOfLibraries || Group.Count > 1;
    }

    /// <summary>
    /// The threads that end together: those of a program, or those of the libraries. The first one that ends the program
    /// says with what.
    /// </summary>
    private sealed class ThreadGroup(LinuxSyscallHost host)
    {
        private readonly List<ProgramThread> _threads = [];
        private bool _hasEnded;
        private int _exitCode;
        private ExceptionDispatchInfo? _error;

        public LinuxSyscallHost Host { get; } = host;

        public bool HasEnded => Volatile.Read(ref _hasEnded);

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

        public ProgramThread? Find(long number)
        {
            lock (_threads)
            {
                return _threads.Find(thread => thread.Number == number);
            }
        }

        /// <summary>
        /// Ends the program, if it has not ended. Nothing of the host's can stop a thread: one that waits for another, or
        /// for a time to pass, is woken, and each ends at its next system call.
        /// </summary>
        /// <param name="error">What went wrong in a thread that is not the first one.</param>
        public void End(int exitCode, Exception? error = null)
        {
            lock (_threads)
            {
                if (_hasEnded)
                {
                    return;
                }

                _exitCode = exitCode;
                _error = error is null ? null : ExceptionDispatchInfo.Capture(error);
                Volatile.Write(ref _hasEnded, true);
                foreach (var thread in _threads)
                {
                    thread.Waits.Request();
                }

                Monitor.PulseAll(_threads);
            }
        }

        /// <summary>
        /// The code that the program ended with, for its first thread, which has ended: once another thread ends the
        /// program, or the last one has ended.
        /// </summary>
        /// <param name="ownCode">What the first thread ended with, which it is where no other says anything.</param>
        public int WaitForEnd(int ownCode)
        {
            lock (_threads)
            {
                while (!_hasEnded && _threads.Count > 1)
                {
                    Monitor.Wait(_threads);
                }

                End(ownCode);
                _error?.Throw();
                return _exitCode;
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
        if (!TakesHostAddresses)
        {
            return Error(LinuxErrno.NotImplemented);
        }

        var creator = CurrentThread;
        ProgramThread started = null!;
        var thread = new Thread(() => RunThread(started, method, argument), (int)Math.Clamp(stackSize, LeastStackSize, int.MaxValue)) { IsBackground = true };
        started = new ProgramThread(creator?.Group ?? _threadsOfLibraries, NumberOf(thread.ManagedThreadId)) { SignalMask = SignalMask, Name = creator?.Name };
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
        try
        {
            using var scope = Enter();
            ((delegate*<long, void>)method)(argument);
        }
        catch (ThreadExitException)
        {
        }
        catch (LinuxExitException exit) when (thread.Group != _threadsOfLibraries)
        {
            thread.Group.End(exit.ExitCode);
            if (IsTheProcess)
            {
                // The first thread may be where nothing wakes it (a read of the standard input)
                FlushStandardStreams();
                Environment.Exit(exit.ExitCode);
            }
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
            EndUse();
        }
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
            _memory.Dispose();
        }
    }

    /// <summary>Sends a signal to one thread, which only ends that thread's wait where the signal is the one that musl cancels a thread by.</summary>
    private long SignalThread(long number, long signal)
    {
        const long Cancel = 33;
        var thread = (CurrentThread?.Group ?? _threadsOfLibraries).Find(number);
        if (thread is null && number != ThreadId)
        {
            return Error(LinuxErrno.NoProcess);
        }

        if (signal != Cancel)
        {
            return Kill(signal);
        }

        thread?.Waits.Request();
        return 0;
    }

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
