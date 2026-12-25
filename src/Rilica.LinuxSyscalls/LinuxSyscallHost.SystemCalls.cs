namespace Rilica.LinuxSyscalls;

// The table of system calls, by the numbers of AArch64 (those of asm-generic, which every newer architecture has).
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// No system call: what musl's functions ask here when the library's start was not called (<c>RILICA_NOT_STARTED</c>
    /// in <c>eng/musl</c>).
    /// </summary>
    private const long NotStarted = long.MinValue;

    internal long SystemCall(long number, long a, long b, long c, long d, long e, long f)
    {
        lock (_lock)
        {
            return Answer(number, a, b, c, d, e, f);
        }
    }

    private long Answer(long number, long a, long b, long c, long d, long e, long f)
    {
        switch (number)
        {
            // Files
            case 17: // getcwd
                return GetCurrentDirectory(a, b);
            case 25: // fcntl
                return ControlDescriptor(a, b, c);
            case 29: // ioctl
                return Control(a, b, c);
            case 34: // mkdirat
                return MakeDirectory(a, b);
            case 35: // unlinkat
                return Unlink(a, b, c);
            case 38: // renameat
                return Rename(a, b, c, d, 0);
            case 46: // ftruncate
                return Truncate(a, b);
            case 48: // faccessat
                return AccessAt(a, b);
            case 49: // chdir
                return ChangeDirectory(a);
            case 56: // openat
                return Open(a, b, c, d);
            case 57: // close
                return Close(a);
            case 61: // getdents64
                return ReadDirectory(a, b, c);
            case 62: // lseek
                return Seek(a, b, c);
            case 63: // read
                return Transfer(a, [(b, c)], null, write: false);
            case 64: // write
                return Transfer(a, [(b, c)], null, write: true);
            case 65: // readv
                return TransferVector(a, b, c, write: false);
            case 66: // writev
                return TransferVector(a, b, c, write: true);
            case 67: // pread64
                return Transfer(a, [(b, c)], d, write: false);
            case 68: // pwrite64
                return Transfer(a, [(b, c)], d, write: true);
            case 78: // readlinkat
                return ReadLink(a, b, c, d);
            case 79: // newfstatat
                return StatAt(a, b, c, d);
            case 80: // fstat
                return StatDescriptor(a, b);
            case 82: // fsync
            case 83: // fdatasync
                return Synchronize(a);
            case 276: // renameat2
                return Rename(a, b, c, d, e);

            // Memory
            case 214: // brk
                return _memory.Break(a);
            case 215: // munmap
                return Unmap(a, b);
            case 216: // mremap
                // (a C library moves the bytes itself then)
                return Error(LinuxErrno.NoMemory);
            case 222: // mmap
                return Map(b, d);
            case 226: // mprotect
                // All of the memory can be read and written, whatever the program says of it
                return 0;
            case 233: // madvise
                return Advise(a, b, c);

            // The process and its thread
            case 93: // exit
            case 94: // exit_group
                throw new LinuxExitException((int)(a & 0xff));
            case 96: // set_tid_address
            case 172: // getpid
            case 178: // gettid
                return ProcessId;
            case 173: // getppid
                return 0;
            case 174: // getuid
            case 175: // geteuid
            case 176: // getgid
            case 177: // getegid
                return UserId;
            case 98: // futex
                return Futex(a, b, c, d);
            case 124: // sched_yield
                return 0;
            case 129: // kill (0 and -1: every process of the program's, which is it)
                return a is 0 or -1 or ProcessId ? Kill(b) : Error(LinuxErrno.NoProcess);
            case 130: // tkill
                return a == ProcessId ? Kill(b) : Error(LinuxErrno.NoProcess);
            case 131: // tgkill
                return a == ProcessId && b == ProcessId ? Kill(c) : Error(LinuxErrno.NoProcess);
            case 134: // rt_sigaction
                return SetSignalAction(a, b, c, d);
            case 135: // rt_sigprocmask
                return SetSignalMask(a, b, c, d);
            case 160: // uname
                return GetSystemName(a);
            case 261: // prlimit64
                return Limits(a, b, c, d);

            // Time and random bytes
            case 101: // nanosleep
                return SleepFor(clock: 1, flags: 0, a);
            case 113: // clock_gettime
                return GetClock(a, b);
            case 114: // clock_getres
                return GetClockResolution(a, b);
            case 115: // clock_nanosleep
                return SleepFor(a, b, c);
            case 278: // getrandom
                return GetRandom(a, b);

            case NotStarted:
                throw new InvalidOperationException(
                    "The program used its C library before the library was started: call its _initialize by LinuxSyscallHost.Initialize first (or its _start_c by LinuxSyscallHost.Run), or compile it with --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls, which starts it by itself.");

            default:
                if (_unknown.Add(number))
                {
                    Log($"Rilica.LinuxSyscalls: the system call {number} is not supported (ENOSYS)");
                }

                return Error(LinuxErrno.NotImplemented);
        }
    }
}
