using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>What a descriptor of a program's is of that is no file.</summary>
internal enum SystemKind
{
    Socket,
    Pipe,
    Counter,
    Epoll,
    Timer,
    FileWatcher,
    Terminal,
}

/// <summary>What a timer of a program's is set to (<c>timerfd_settime</c>), in nanoseconds.</summary>
internal readonly record struct HostTimerSetting
{
    /// <summary>Whether it will go off.</summary>
    public bool IsSet { get; init; }

    /// <summary>After how long that is, which is 0 or less for a time that is over, or when (<see cref="IsTimeOfTheDay"/>).</summary>
    public long First { get; init; }

    /// <summary>How long it is from each time to the next, or 0 where there is but one.</summary>
    public long Interval { get; init; }

    /// <summary>Whether <see cref="First"/> is a time of the system's clock, from the beginning of 1970 on, also if that is set meanwhile.</summary>
    public bool IsTimeOfTheDay { get; init; }

    /// <summary>Whether who waits is told that the clock was set (<c>TFD_TIMER_CANCEL_ON_SET</c>).</summary>
    public bool EndsWhenClockIsSet { get; init; }
}

/// <summary>
/// A socket, a pipe, a counter (<c>eventfd</c>), an epoll, a timer (<c>timerfd</c>), a watcher of files (<c>inotify</c>) or a
/// terminal of a program's. Each call answers what Linux does, or an
/// error's number as its negative, by Linux's numbers and structures. Several threads may call one at a time, and one
/// that waits does not keep the others from it.
/// </summary>
/// <remarks>
/// On Linux it is the system's (<see cref="KernelDescriptors"/>); on other systems, which do not have all of them, this
/// library makes them (<see cref="EmulatedDescriptors"/>). It is asked for nothing that its <see cref="Kind"/> has not.
/// </remarks>
internal abstract unsafe class HostDescriptor(SystemKind kind)
{
    public SystemKind Kind { get; } = kind;

    /// <summary>What another program can be given that is started, or null where this library alone knows what it is of.</summary>
    public virtual SafeHandle? SystemHandle => null;

    /// <summary>Takes one of the program's descriptors away from it, with which it ends when there is no other.</summary>
    public abstract void Close();

    /// <summary>One more descriptor of the same, which may be this object.</summary>
    public abstract long Duplicate(out HostDescriptor another);

    public abstract long Read(ReadOnlySpan<HostKernel.Buffer> buffers);

    /// <summary>
    /// Reads a line that somebody types by what the system has for that, where it has it for this terminal, out of which nothing brings
    /// a thread back: null where the program is to read as from anything else.
    /// </summary>
    public virtual long? ReadLine(ReadOnlySpan<HostKernel.Buffer> buffers) => null;

    /// <summary>Writes, and has another side that is closed be an error (<c>EPIPE</c>) and no signal.</summary>
    public abstract long Write(ReadOnlySpan<HostKernel.Buffer> buffers);

    /// <summary>Which way it can be used (<c>O_ACCMODE</c>), and whether it waits (<c>O_NONBLOCK</c>).</summary>
    public abstract long GetFlags();

    /// <summary>Has all descriptors of the same wait, or not.</summary>
    public abstract long SetNonBlocking(bool nonBlocking);

    /// <param name="argument">What the pointer of the request (<c>ioctl</c>) points at.</param>
    public abstract long Control(uint request, void* argument);

    public abstract long GetStatus(out HostKernel.FileStatus status);

    /// <summary>What Linux says of one: what it is, and that it is the process's own.</summary>
    /// <param name="number">What no other has.</param>
    protected static HostKernel.FileStatus StatusOf(SystemKind kind, long number)
    {
        const ushort Socket = 0xc1ff, Pipe = 0x1180, Terminal = 0x2180, NoFile = 0x180;
        return new()
        {
            Number = number,
            Mode = kind switch { SystemKind.Socket => Socket, SystemKind.Pipe => Pipe, SystemKind.Terminal => Terminal, _ => NoFile },
            Links = 1,
            BlockSize = 4096,
        };
    }

    // ---- A socket ----

    public virtual long Bind(ReadOnlySpan<byte> address) => throw new UnreachableException();

    public virtual long Listen(int backlog) => throw new UnreachableException();

    /// <inheritdoc cref="HostKernel.Accept"/>
    public virtual long Accept(Span<byte> address, out int length, bool nonBlocking, out HostDescriptor? accepted) => throw new UnreachableException();

    public virtual long Connect(ReadOnlySpan<byte> address) => throw new UnreachableException();

    public virtual long Shutdown(int how) => throw new UnreachableException();

    /// <inheritdoc cref="HostKernel.GetName"/>
    public virtual long GetName(bool ofPeer, Span<byte> address, out int length) => throw new UnreachableException();

    public virtual long Send(ref HostKernel.Message message, int flags) => throw new UnreachableException();

    public virtual long Receive(ref HostKernel.Message message, int flags) => throw new UnreachableException();

    public virtual long GetOption(int level, int name, void* value, ref int length) => throw new UnreachableException();

    public virtual long SetOption(int level, int name, void* value, int length) => throw new UnreachableException();

    // ---- An epoll ----

    /// <summary>Has the epoll watch a descriptor, or watch it otherwise, or no more (<c>epoll_ctl</c>).</summary>
    /// <param name="key">What is one for each of the program's descriptors: two of the same socket are two to watch.</param>
    /// <param name="watched">What it is of, or null for a standard stream of the process's.</param>
    /// <param name="standard">The number of that stream.</param>
    /// <param name="data">What the epoll tells of the descriptor.</param>
    public virtual long ChangeWatched(int operation, object key, HostDescriptor? watched, int standard, uint events, long data) =>
        throw new UnreachableException();

    /// <summary>Waits for what the epoll watches, and writes it as AArch64 has it: 16 bytes for each event, with the data at 8.</summary>
    /// <param name="milliseconds">How long, or less than 0 for a wait without an end.</param>
    public virtual long WaitForEvents(byte* events, int maximum, int milliseconds) => throw new UnreachableException();

    // ---- A timer ----

    /// <summary>Whether its clock is that of the day (<c>CLOCK_REALTIME</c>), and not one that goes on by itself.</summary>
    public virtual bool IsOfTheDay => throw new UnreachableException();

    /// <param name="before">What it was set to, as <see cref="GetTimer"/> tells it.</param>
    public virtual long SetTimer(HostTimerSetting setting, out HostTimerSetting before) => throw new UnreachableException();

    /// <summary>What it is set to: after how long it goes off, or 0 for never.</summary>
    public virtual long GetTimer(out HostTimerSetting setting) => throw new UnreachableException();

    // ---- A watcher of files ----

    /// <summary>Watches what is at a path of the host's (<c>inotify_add_watch</c>): the number of that, or an error.</summary>
    public virtual long WatchFile(string path, uint events) => throw new UnreachableException();

    public virtual long NoLongerWatchFile(int watch) => throw new UnreachableException();
}

/// <summary>Makes what a program has besides files, and waits for several at once.</summary>
internal abstract class HostDescriptors : IDisposable
{
    /// <summary>
    /// The process's own standard input, for where the system cannot be asked whether it has something: a
    /// <see cref="WatchedInputStream"/> tells, and any other never waits.
    /// </summary>
    public Stream? StandardInput { get; set; }

    /// <summary>The console of Windows that the program is in, once it is known, and which of the standard streams are of it, a bit for each.</summary>
    public (ConsoleTerminal Terminal, int Streams)? Console { get; set; }

    /// <summary>What the program has of the console that it has opened by a path (<c>/dev/tty</c>).</summary>
    public virtual HostDescriptor OpenConsole(int accessMode) => throw new UnreachableException();

    /// <summary>The same of a standard stream, which is there for as long as this is.</summary>
    public virtual HostDescriptor FindConsole(int number) => throw new UnreachableException();

    /// <summary>Tells that the program has read that input, or tried to: what an epoll has told of it may come anew (<c>EPOLLET</c>).</summary>
    public virtual void HasReadStandardInput()
    {
    }

    /// <summary>Gives back what was needed to wait. The descriptors that were made are closed by who has them.</summary>
    public virtual void Dispose()
    {
    }

    /// <param name="flags">Those of the call without <c>O_CLOEXEC</c>, which is of the program's number alone.</param>
    public abstract long CreateCounter(uint value, int flags, out HostDescriptor? counter);

    /// <summary>What a program has of a terminal that it has opened by a path (<c>/dev/tty</c>), and that the system has.</summary>
    public abstract HostDescriptor TakeTerminal(SafeFileHandle terminal);

    public abstract long CreatePipe(bool nonBlocking, out HostDescriptor? read, out HostDescriptor? write);

    public abstract long CreateEpoll(out HostDescriptor? epoll);

    /// <param name="isOfTheDay">Whether its clock is that of the day.</param>
    public abstract long CreateTimer(bool isOfTheDay, bool nonBlocking, out HostDescriptor? timer);

    /// <summary>
    /// Whether there are watchers of files. Only Linux tells who has opened, read and closed a file, and a program that has no watcher at
    /// all looks at the files now and then instead.
    /// </summary>
    public abstract bool HasFileWatchers { get; }

    public abstract long CreateFileWatcher(bool nonBlocking, out HostDescriptor? watcher);

    /// <param name="type">The kind of socket, and whether it is one that does not wait.</param>
    public abstract long OpenSocket(int family, int type, int protocol, out HostDescriptor? socket);

    public abstract long OpenSocketPair(int family, int type, int protocol, out HostDescriptor? first, out HostDescriptor? second);

    /// <summary>
    /// Waits until something is so that one of the descriptors is asked for: how many have it, 0 when the time is over.
    /// </summary>
    /// <param name="entries">
    /// What each is asked for, and is found to have. Where there is no descriptor for one, its number is that of a
    /// standard stream of the process's, or less than 0 for none.
    /// </param>
    /// <param name="descriptors">The descriptors, in the same order.</param>
    /// <param name="time">How long, or null for a wait without an end.</param>
    public abstract long Poll(Span<HostKernel.PollEntry> entries, ReadOnlySpan<HostDescriptor?> descriptors, TimeSpan? time);
}

/// <summary>What is left of a time to wait for, which what ends a wait early does not begin anew: null for one without an end.</summary>
internal readonly struct Deadline(TimeSpan? time)
{
    private readonly long _start = Stopwatch.GetTimestamp();

    public TimeSpan? Left => time is { } limit ? Max(limit - Stopwatch.GetElapsedTime(_start), TimeSpan.Zero) : null;

    private static TimeSpan Max(TimeSpan one, TimeSpan other) => one > other ? one : other;
}
