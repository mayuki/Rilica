namespace Rilica.LinuxSyscalls;

/// <summary>What went wrong with a system call, by Linux's numbers: the call answers the number's negative.</summary>
public enum LinuxErrno
{
    None = 0,
    NotPermitted = 1,
    NoEntry = 2,
    NoProcess = 3,
    Interrupted = 4,
    IO = 5,
    NoDeviceOrAddress = 6,
    TooManyArguments = 7,
    NotExecutable = 8,
    BadDescriptor = 9,
    NoChild = 10,
    Again = 11,
    NoMemory = 12,
    Access = 13,
    Fault = 14,
    Busy = 16,
    Exists = 17,
    OtherDevice = 18,
    NoDevice = 19,
    NotDirectory = 20,
    IsDirectory = 21,
    Invalid = 22,
    TooManyOpenFiles = 24,
    NotTerminal = 25,
    BusyProgram = 26,
    FileTooLarge = 27,
    NoSpace = 28,
    NotSeekable = 29,
    ReadOnly = 30,
    BrokenPipe = 32,
    Range = 34,
    Deadlock = 35,
    NameTooLong = 36,
    NoLocks = 37,
    NotImplemented = 38,
    NotEmpty = 39,
    TooManyLinks = 40,
    NoData = 61,
    Overflow = 75,
    IllegalSequence = 84,
    NotSocket = 88,
    DestinationNeeded = 89,
    MessageTooLong = 90,
    NoSuchOption = 92,
    ProtocolNotSupported = 93,
    SocketTypeNotSupported = 94,
    NotSupported = 95,
    FamilyNotSupported = 97,
    AddressInUse = 98,
    AddressNotAvailable = 99,
    NetworkUnreachable = 101,
    ConnectionAborted = 103,
    ConnectionReset = 104,
    NoBufferSpace = 105,
    IsConnected = 106,
    NotConnected = 107,
    ShutDown = 108,
    TimedOut = 110,
    ConnectionRefused = 111,
    Already = 114,
    InProgress = 115,
    Stale = 116,
    Quota = 122,
}

/// <summary>The program ended itself: <c>exit</c>, or a signal that ends a process (C's <c>abort</c>).</summary>
public class LinuxExitException : Exception
{
    public LinuxExitException(int exitCode)
        : this(exitCode, $"The program exited with {exitCode}")
    {
    }

    private protected LinuxExitException(int exitCode, string message)
        : base(message) => ExitCode = exitCode;

    /// <summary>The low 8 bits of what <c>exit</c> was given, or 128 and the signal's number, as a shell tells it.</summary>
    public int ExitCode { get; }

    /// <summary>The signal, or 0.</summary>
    internal int Signal { get; init; }
}

/// <summary>
/// The program ended the thread that throws this, and not itself: <c>pthread_exit</c>, or the thread of a program that has
/// ended. A thread that the program started ends by it, and a caller of a library gets it, whose thread goes on.
/// </summary>
internal sealed class ThreadExitException(int exitCode) : LinuxExitException(exitCode, "The program ended the thread that it was called on (pthread_exit)");
