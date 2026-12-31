using System.Diagnostics;

namespace Rilica.LinuxSyscalls;

// The table of system calls, by the numbers of AArch64 (those of asm-generic, which every newer architecture has).
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// No system calls: what musl (<c>eng/musl</c>) asks here when its start was not called (<c>RILICA_NOT_STARTED</c>),
    /// when a thread is new to it (<c>RILICA_THREAD_AREA</c>), where the thread's stack is (<c>RILICA_STACK_BOUNDS</c>),
    /// to start a thread (<c>RILICA_START_THREAD</c>), and to start another program (<c>RILICA_START_PROGRAM</c>). What it
    /// asks about signals is with those (<see cref="TakeSignal"/>).
    /// </summary>
    private const long NotStarted = long.MinValue, ThreadArea = long.MinValue + 1, StackBounds = long.MinValue + 2, NewThread = long.MinValue + 3,
        NewProgram = long.MinValue + 24;

    internal long SystemCall(long number, long a, long b, long c, long d, long e, long f)
    {
        EndWithProgram();
        if (TakesHandlerFirst(number, c, d))
        {
            return Error(LinuxErrno.Interrupted);
        }

        // What waits for other threads, for other processes or for time to pass does not keep the threads from the host,
        // and neither does what is asked often. It uses nothing of the host's that another call changes.
        switch (number)
        {
            case 25 when b is GetLock or SetLock or GetOpenFileLock or SetOpenFileLock: // fcntl
                return LockRange(a, b, c);
            case 94 when CurrentThread?.Group is { } group && group == _program: // exit_group
                return EndProcess((int)(a & 0xff));
            case 98: // futex
                return Futex(a, b, (int)c, d, e, (uint)f);
            case 101: // nanosleep
                return SleepFor(clock: 1, flags: 0, a, b);
            case 113: // clock_gettime
                return GetClock(a, b);
            case 115: // clock_nanosleep
                return SleepFor(a, b, c, d);
            case 124: // sched_yield
                Thread.Yield();
                return 0;
            case 168: // getcpu
                return GetProcessor(a, b);
            case 283: // membarrier
                return OrderThreads(a, b);
            case 130: // tkill
                return SignalThread(a, b);
            case 131: // tgkill
                return a == _processId ? SignalThread(b, c) : Error(LinuxErrno.NoProcess);
            case 178: // gettid
                return ThreadId;

            // Signals, which another thread may be told of
            case 102: // getitimer
                return GetTimer(a, b);
            case 103: // setitimer
                return SetTimer(a, b, c);
            case 129: // kill
                return SendSignal(a, b) ?? Send(SentByProgram(b, SignalInfo.ByUser), null);
            case 132: // sigaltstack
                return SetAlternateStack(a, b);
            case 133: // rt_sigsuspend
                return SuspendForSignal(a, b);
            case 134: // rt_sigaction
                return SetSignalAction(a, b, c, d, e, f);
            case 135: // rt_sigprocmask
                return SetSignalMask(a, b, c, d, isForLibrary: e == BlocksForItself);
            case 136: // rt_sigpending
                return GetPendingSignals(a, b);
            case 137: // rt_sigtimedwait
                return AcceptSignal(a, b, c, d);
            case 138: // rt_sigqueueinfo
                return QueueSignal(a, b, c);
            case TakeSignal:
                return BeginHandler(a, b, c);
            case EndSignal:
                return FinishHandler(a);
            case Fault:
                return TakeFault(a, b, c);
            case LookForSignals:
                return EndLook();

            case StackBounds:
                return GetStackBounds(a);
            case NewThread:
                return StartThread(a, b, c);
            case NewProgram:
                return StartProgram(a);
            case 221: // execve
                return a == 0 ? Error(LinuxErrno.Fault) : ReplaceProgram(a, b, c);
            case 281 when e == AtEmptyPath && _memory.GetSpan(b, 1)[0] == 0: // execveat, by which fexecve asks
                return ReplaceProgram(0, c, d, a);
            case 95: // waitid
                return WaitForNews(a, b, c, d, e);
            case 260: // wait4
                return WaitForProcess(a, b, c, d);
            case AddressesOfName:
                return FindAddresses(a, b, c, d, e);
            case NameOfAddress:
                return FindName(a, b, c, d, e);
        }

        if ((AnswerOfTheSystem(number, a, b, c, d, e, f) ?? AnswerOfFiles(number, a, b, c, d, e)) is { } answer)
        {
            Debug.Assert(!_lock.IsHeldByCurrentThread, $"System call {number} has kept the host's lock.");
            return answer;
        }

        lock (_lock)
        {
            // (nothing is done for a program that has ended while the thread waited)
            EndWithProgram();
            return Answer(number, a, b, c, d, e, f);
        }
    }

    /// <summary>Ends the thread that asks where its program has ended.</summary>
    private void EndWithProgram()
    {
        if (CurrentThread is { Group.HasEnded: true })
        {
            throw new ThreadExitException(0);
        }
    }

    /// <summary>
    /// The calls that read or write what is open, or are for a descriptor of the system's own, or make one, or wait for
    /// some: null for any other. They too may wait, for another thread or for the other end of a socket.
    /// </summary>
    private long? AnswerOfTheSystem(long number, long a, long b, long c, long d, long e, long f)
    {
        switch (number)
        {
            case 63: // read
                return Transfer(Find(a), b, c, at: null, write: false);
            case 64: // write
                return Transfer(Find(a), b, c, at: null, write: true);
            case 65: // readv
                return TransferVector(Find(a), b, c, at: null, write: false);
            case 66: // writev
                return TransferVector(Find(a), b, c, at: null, write: true);
            case 67: // pread64
                return Transfer(Find(a), b, c, at: d, write: false);
            case 68: // pwrite64
                return Transfer(Find(a), b, c, at: d, write: true);
            case 69: // preadv
                return TransferVector(Find(a), b, c, at: d, write: false);
            case 70: // pwritev
                return TransferVector(Find(a), b, c, at: d, write: true);

            // (what is asked for besides may be done or not: a program goes on without it)
            case 286 or 287 when f != 0 && Find(a) is not null: // preadv2, pwritev2
                return Error(LinuxErrno.NotSupported);
            case 286: // preadv2
                return TransferVector(Find(a), b, c, at: d == -1 ? null : d, write: false);
            case 287: // pwritev2
                return TransferVector(Find(a), b, c, at: d == -1 ? null : d, write: true);
            case 285: // copy_file_range
                return CopyRange(a, b, c, d, e, f);
            case 213: // readahead
                return ReadAhead(a);
            case 279: // memfd_create
                return MakeFileInMemory(a, (uint)b);
            case 81: // sync
                return SynchronizeFiles();
            case 267: // syncfs
                return SynchronizeFileSystem(a);

            case 29: // ioctl
                return ControlTerminal(a, (uint)b, c);

            case 25 when b is SetLockAndWait or SetOpenFileLockAndWait: // fcntl
            case 32 or 71 or 202 or 203 or 206 or 207 or 211 or 212 or 242 or 243:
                return WaitInSystem(number, a, b, c, d, e, f);

            case 74: // signalfd4
                return MakeSignalDescriptor(a, b, c, d);
            case 19: // eventfd2
                return MakeCounter(a, b);
            case 85: // timerfd_create
                return MakeTimer(a, b);
            case 86: // timerfd_settime
                return SetTimerDescriptor(a, b, c, d);
            case 87: // timerfd_gettime
                return GetTimerDescriptor(a, b);
            case 26 when SystemDescriptors.HasFileWatchers: // inotify_init1
                return MakeFileWatcher(a);
            case 28: // inotify_rm_watch
                return NoLongerWatchFile(a, b);
            case 20: // epoll_create1
                return MakeEpoll(a);
            case 21: // epoll_ctl
                return ChangeEpoll(a, b, c, d);
            case 22: // epoll_pwait
                return WaitForEpoll(a, b, c, d, e, f);
            case 59: // pipe2
                return MakePipe(a, b);
            case 72: // pselect6
                return Select((int)a, b, c, d, e, f);
            case 73: // ppoll
                return Poll(a, b, c, d, e);

            case 198: // socket
                return MakeSocket(a, b, c);
            case 199: // socketpair
                return MakeSocketPair(a, b, c, d);
            case 200: // bind
                return BindSocket(a, b, (int)c);
            case 201: // listen
                return ListenOnSocket(a, b);
            case 204: // getsockname
                return GetSocketName(a, b, c, ofPeer: false);
            case 205: // getpeername
                return GetSocketName(a, b, c, ofPeer: true);
            case 208: // setsockopt
                return SetSocketOption(a, b, c, d, e);
            case 209: // getsockopt
                return GetSocketOption(a, b, c, d, e);
            case 210: // shutdown
                return ShutSocketDown(a, b);
            default:
                return null;
        }
    }

    /// <summary>The calls that may wait in the system, from which a signal brings the thread back.</summary>
    private long WaitInSystem(long number, long a, long b, long c, long d, long e, long f)
    {
        using var wait = CurrentSignals.Enter();
        SystemWait.LookBeforeCall();
        return number switch
        {
            25 => LockRange(a, b, c), // fcntl
            32 => LockWhole(a, b), // flock
            71 => SendFile(a, b, c, d), // sendfile
            202 => AcceptConnection(a, b, c, 0), // accept
            203 => ConnectSocket(a, b, (int)c), // connect
            206 => SendTo(a, b, c, d, e, f), // sendto
            207 => ReceiveFrom(a, b, c, d, e, f), // recvfrom
            211 => SendMessage(a, b, c), // sendmsg
            212 => ReceiveMessage(a, b, c), // recvmsg
            242 => AcceptConnection(a, b, c, d), // accept4
            243 => ReceiveMessages(a, b, c, d, e), // recvmmsg
            _ => throw new ArgumentOutOfRangeException(nameof(number)),
        };
    }

    /// <summary>
    /// The calls that ask for files by their paths, or change what is open: null for any other. The host's own state is
    /// looked at for a moment only (<see cref="Find"/>), and its lock is not kept while the system is asked, which takes
    /// Windows long. For .NET does not say which thread has a lock next: it is again and again the one that has just given
    /// it back, and beside a few that look for files others would wait for seconds.
    /// </summary>
    private long? AnswerOfFiles(long number, long a, long b, long c, long d, long e)
    {
        if (!OperatingSystem.IsWindows())
        {
            return AnswerWhateverIsRenamed(number, a, b, c, d, e);
        }

        int ended = Volatile.Read(ref s_renamesEnded);
        try
        {
            long? answer = AnswerWhateverIsRenamed(number, a, b, c, d, e);
            if (!MayBeForAMoment(answer is < 0 and > -4096 and { } error ? (LinuxErrno)(-error) : null) || Volatile.Read(ref s_renamesBegun) == ended)
            {
                return answer;
            }
        }
        catch (IOException exception) when (MayBeForAMoment(ErrnoOf(exception)) && Volatile.Read(ref s_renamesBegun) != ended)
        {
        }

        s_renames.EnterWriteLock();
        try
        {
            return AnswerWhateverIsRenamed(number, a, b, c, d, e);
        }
        finally
        {
            s_renames.ExitWriteLock();
        }

        // (what comes back between two looks of a call is a file in the place of a directory to it, and no link to readlink)
        bool MayBeForAMoment(LinuxErrno? errno) => errno is LinuxErrno.NoEntry or LinuxErrno.NotDirectory || (number == 78 && errno == LinuxErrno.Invalid);
    }

    private long? AnswerWhateverIsRenamed(long number, long a, long b, long c, long d, long e)
    {
        try
        {
            switch (number)
            {
                case 24: // dup3
                    return DuplicateTo(a, b, c);
                case 27: // inotify_add_watch
                    return WatchFile(a, b, c);
                case 33: // mknodat
                    return MakeNode(a, b, c);
                case 34: // mkdirat
                    return MakeDirectory(a, b, c);
                case 35: // unlinkat
                    return Unlink(a, b, c);
                case 36: // symlinkat
                    return MakeSymbolicLink(a, b, c);
                case 37: // linkat
                    return Link(a, b, c, d, e);
                case 38: // renameat
                    return Rename(a, b, c, d, 0);
                case 43: // statfs
                    return GetFileSystem(a, b);
                case 44: // fstatfs
                    return GetFileSystemOfDescriptor(a, b);
                case 45: // truncate
                    return Truncate(a, b);
                case 46: // ftruncate
                    return TruncateDescriptor(a, b);
                case 47: // fallocate
                    return Allocate(a, (int)b, c, d);
                case 48: // faccessat
                    return AccessAt(a, b, c);
                case 49: // chdir
                    return ChangeDirectory(a);
                case 50: // fchdir
                    return ChangeDirectoryTo(a);
                case 52: // fchmod
                    return ChangeMode(a, b);
                case 53: // fchmodat
                    return ChangeMode(a, b, c, 0);
                case 54: // fchownat
                    return ChangeOwner(a, b, (uint)c, (uint)d, e);
                case 55: // fchown
                    return ChangeOwner(a, (uint)b, (uint)c);
                case 56: // openat
                    return Open(a, b, c, d);
                case 57: // close
                    return Close(a);
                case 61: // getdents64
                    return ReadDirectory(a, b, c);
                case 62: // lseek
                    return Seek(a, b, c);
                case 78: // readlinkat
                    return ReadLink(a, b, c, d);
                case 79: // newfstatat
                    return StatAt(a, b, c, d);
                case 80: // fstat
                    return StatDescriptor(a, b);
                case 82: // fsync
                case 83: // fdatasync
                    return Synchronize(a);
                case 84: // sync_file_range
                    return WriteBack(a, b, c, (uint)d);
                case 88: // utimensat
                    return ChangeTimes(a, b, c, d);
                case 276: // renameat2
                    return Rename(a, b, c, d, e);
                case 452: // fchmodat2
                    return ChangeMode(a, b, c, d);
                default:
                    return null;
            }
        }
        finally
        {
            GiveLockBack();
        }
    }

    private long Answer(long number, long a, long b, long c, long d, long e, long f)
    {
        switch (number)
        {
            // Files
            case >= 5 and <= 16: // setxattr, getxattr, listxattr, removexattr, and those of a link and of a descriptor
                // (what a file system answers that has no such attributes, and not that there is no such call: a program
                // that copies a file goes on without them)
                return Error(LinuxErrno.NotSupported);
            case 17: // getcwd
                return GetCurrentDirectory(a, b);
            case 23: // dup
                return Duplicate(a, 0, closeOnExecute: false);
            case 25: // fcntl
                return ControlDescriptor(a, b, c);
            case 29: // ioctl
                return Control(a, b, c);
            case 166: // umask
                return SetCreationMask(a);

            // Memory
            case 194: // shmget
                return Segments.Get((int)a, b, c);
            case 195: // shmctl
                return Segments.Control((int)a, (int)b, c);
            case 196: // shmat
                return AttachSegment(a, b, c);
            case 197: // shmdt
                return Segments.Detach(a);
            case 214: // brk
                return _memory.Break(a);
            case 215: // munmap
                return Unmap(a, b);
            case 216: // mremap
                // (a C library moves the bytes itself then)
                return Error(LinuxErrno.NoMemory);
            case 222: // mmap
                return Map(b, c, d, e, f);
            case 223: // fadvise64
                return AdviseOnFile(a, c, d);
            case 226: // mprotect
                return Protect(a, b, c);
            case 227: // msync
                return SynchronizeMemory(a, b, c);
            case 233: // madvise
                return Advise(a, b, c);

            // The process and its thread
            case 93: // exit
                throw new ThreadExitException((int)(a & 0xff));
            case 94: // exit_group
                throw new LinuxExitException((int)(a & 0xff));
            case 172: // getpid
                return _processId;
            case 96: // set_tid_address
                return ThreadId;
            case 173: // getppid
                return IsTheProcess && HostKernel.HasProcesses ? HostKernel.ParentProcess : ParentOfHosted;
            case 153: // times
                return GetTimes(a);
            case 158: // getgroups
                return GetGroups(a, b);
            case 174: // getuid
                return _user.User;
            case 175: // geteuid
                return _user.EffectiveUser;
            case 176: // getgid
                return _user.Group;
            case 177: // getegid
                return _user.EffectiveGroup;
            case 155 when HostKernel.HasProcesses || _family is not null: // getpgid
                return FindInFamily((int)a)?.Group ?? Of(a, HostKernel.GetGroup);
            case 156 when HostKernel.HasProcesses || _family is not null: // getsid
                return FindInFamily((int)a)?.Session ?? Of(a, HostKernel.GetSession);
            case 155 or 156 when OperatingSystem.IsWindows():
                // (which has neither: a program is alone in its own)
                return (int)a == 0 || (int)a == _processId ? _processId : Error(LinuxErrno.NoProcess);
            case 148: // getresuid
                return WriteIdentity(a, b, c, _user.User, _user.EffectiveUser);
            case 150: // getresgid
                return WriteIdentity(a, b, c, _user.Group, _user.EffectiveGroup);
            case 140: // setpriority
                return SetPriority(a, b, c);
            case 141: // getpriority
                return GetPriority(a, b);
            case HostKernel.SetScheduledPriority or HostKernel.GetScheduledPriority or HostKernel.GetScheduledInterval: // sched_setparam, sched_getparam, sched_rr_get_interval
                return Schedule((int)number, a, policy: 0, b);
            case HostKernel.SetScheduler: // sched_setscheduler
                return Schedule((int)number, a, b, c);
            case HostKernel.GetScheduler: // sched_getscheduler
                return Schedule((int)number, a, policy: 0, value: 0);
            case 125: // sched_get_priority_max
                return PriorityOfPolicy(a, 99);
            case 126: // sched_get_priority_min
                return PriorityOfPolicy(a, 1);
            case 123: // sched_getaffinity
                return GetProcessors(a, b, c);
            case 167 when a is SetName or GetName: // prctl
                return a == SetName ? SetThreadName(b) : GetThreadName(b);
            case 179: // sysinfo
                return GetSystemStatus(a);
            case 160: // uname
                return GetSystemName(a);
            case 165: // getrusage
                return GetUsage(a, b);
            case 261: // prlimit64
                return Limits(a, b, c, d);

            // Time and random bytes
            case 114: // clock_getres
                return GetClockResolution(a, b);
            case 278: // getrandom
                return GetRandom(a, b);

            case ThreadArea:
                return AllocateThreadArea(a);
            case NotStarted when a != 0:
                throw new InvalidOperationException(
                    "A program with main, or a library that was started for one thread, was called on another thread: only a library that is linked with crt1-reactor.o and whose pointers are addresses of the host (--address-model host) is one for several.");
            case NotStarted:
                throw new InvalidOperationException(
                    "The program used its C library before the library was started: call its _initialize by LinuxSyscallHost.Initialize first (or its _start_c by LinuxSyscallHost.Run), or compile it with --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls, which starts it by itself.");

            default:
                bool isNew;
                lock (_unknown)
                {
                    isNew = _unknown.Add(number);
                }

                if (isNew)
                {
                    Log($"Rilica.LinuxSyscalls: the system call {number} is not supported (ENOSYS)");
                }

                return Error(LinuxErrno.NotImplemented);
        }
    }
}
