using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a system has of sockets, for <see cref="EmulatedDescriptors"/> to make a program's of: none of
/// them ever waits, and <see cref="Poll"/> does for all. Numbers and structures are Linux's, and a call answers an
/// error's number as its negative.
/// </summary>
internal abstract unsafe class SystemSockets
{
    /// <summary>The largest address of any family (<c>struct sockaddr_storage</c>).</summary>
    public const int MaximumAddress = 128;

    public const int FamilyUnspecified = 0, FamilyUnix = 1, FamilyInternet = 2, FamilyInternet6 = 10;

    public const int Stream = 1, Datagram = 2, Records = 5;

    /// <summary>Flags of a message: of those that a program gives, the system is given the first three alone.</summary>
    public const int OutOfBand = 1, Peek = 2, DoNotRoute = 4, Truncated = 0x20, DoNotWait = 0x40, WaitForAll = 0x100,
        ErrorQueue = 0x2000;

    /// <summary>
    /// What <see cref="Poll"/> finds besides what <see cref="HostKernel"/> names: that the other side sends no more
    /// (<c>POLLRDHUP</c>).
    /// </summary>
    public const short PollEnd = 0x2000;

    /// <summary>The sockets of this system, or null where it has none that are known here.</summary>
    public static SystemSockets? OfThisSystem { get; } =
        OperatingSystem.IsWindows() && Environment.Is64BitProcess ? new WindowsSockets() :
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? new MacOSSockets() :
        HostKernel.HasDescriptors ? new LinuxSockets() : null;

    /// <summary>
    /// Whether what is no socket can be waited for by its number too: a standard stream of the process's, and a pipe.
    /// </summary>
    public virtual bool WaitsForOthers => true;

    public abstract long Open(int family, int type, int protocol, out SafeHandle socket);

    public abstract long Bind(SafeHandle socket, ReadOnlySpan<byte> address);

    public abstract long Listen(SafeHandle socket, int backlog);

    /// <param name="length">How long the address of the other side is.</param>
    public abstract long Accept(SafeHandle socket, Span<byte> address, out int length, out SafeHandle accepted);

    /// <summary>Begins to connect, and answers <see cref="LinuxErrno.InProgress"/> where that takes time.</summary>
    public abstract long Connect(SafeHandle socket, ReadOnlySpan<byte> address);

    public abstract long Shutdown(SafeHandle socket, int how);

    /// <inheritdoc cref="HostKernel.GetName"/>
    public abstract long GetName(SafeHandle socket, bool ofPeer, Span<byte> address, out int length);

    public abstract long Send(SafeHandle socket, ref HostKernel.Message message, int flags);

    /// <summary>Receives, and has nothing beside the message: what would be there (<c>struct cmsghdr</c>) is not known here.</summary>
    public abstract long Receive(SafeHandle socket, ref HostKernel.Message message, int flags);

    public abstract long GetOption(SafeHandle socket, int level, int name, void* value, ref int length);

    public abstract long SetOption(SafeHandle socket, int level, int name, void* value, int length);

    /// <summary>
    /// Whether an option that the system does not have changes nothing that a program could see, but for how fast it is:
    /// the program is told that it is so then.
    /// </summary>
    /// <param name="type">The kind of socket.</param>
    public abstract bool IsHint(int type, int level, int name);

    /// <summary>Asks one of the questions (<c>ioctl</c>) whose answer is a number.</summary>
    public abstract long Control(SafeHandle socket, uint request, int* argument);

    /// <summary>
    /// Waits until something is so that one of the sockets is asked for. Where the other side of a connection sends no
    /// more, or it is broken, it may say no more than <see cref="HostKernel.PollHangUp"/>, also where it is not asked:
    /// <see cref="GetEnd"/> knows what it is. It may be over early.
    /// </summary>
    /// <param name="time">How long, or null for a wait without an end.</param>
    public abstract long Poll(Span<HostKernel.PollEntry> entries, TimeSpan? time);

    /// <summary>What <see cref="Poll"/> would find on Linux of a socket of which it has said that it is at its end.</summary>
    /// <param name="found">What it has said.</param>
    /// <param name="isShut">Whether the program has said that it sends no more.</param>
    /// <param name="error">Why the connection is broken, which the system may tell only once.</param>
    public abstract short GetEnd(SafeHandle socket, short found, bool isShut, out LinuxErrno error);

    /// <summary>What is wrong with a socket (<c>SO_ERROR</c>), which is told once.</summary>
    protected abstract LinuxErrno TakeError(SafeHandle socket);

    /// <summary><see cref="GetEnd"/> by asking for each half of the connection, where <see cref="Poll"/> says of it alone that it is at its end.</summary>
    protected short GetEndByHalves(SafeHandle socket, short found, out LinuxErrno error)
    {
        const short End = HostKernel.PollHangUp;
        error = LinuxErrno.None;
        int descriptor = (int)socket.DangerousGetHandle();
        Span<HostKernel.PollEntry> halves =
        [
            new() { Descriptor = descriptor, Asked = HostKernel.PollInput },
            new() { Descriptor = descriptor, Asked = HostKernel.PollOutput },
        ];
        if (Poll(halves, TimeSpan.Zero) < 0)
        {
            return found;
        }

        bool sendsNoMore = (halves[0].Found & End) != 0, takesNoMore = (halves[1].Found & End) != 0;
        int result = (halves[0].Found & HostKernel.PollInput) | (halves[1].Found & HostKernel.PollOutput);
        result |= sendsNoMore ? HostKernel.PollInput | PollEnd : 0;
        result |= takesNoMore ? HostKernel.PollOutput : 0;
        if (sendsNoMore && takesNoMore)
        {
            error = TakeError(socket);
            result |= HostKernel.PollHangUp | (error != LinuxErrno.None ? HostKernel.PollError : 0);
        }

        return (short)result;
    }

    /// <summary><see cref="GetEnd"/> by what the next read would say: that there is more, that there is no more, or that the connection is broken.</summary>
    protected short GetEndByReading(SafeHandle socket, short found, bool isShut, out LinuxErrno error)
    {
        int result = (found & (HostKernel.PollOutput | HostKernel.PollPriority)) | HostKernel.PollInput | PollEnd;
        error = (found & HostKernel.PollError) != 0 ? TakeError(socket) : LinuxErrno.None;
        if (error == LinuxErrno.None)
        {
            byte next;
            var buffer = new HostKernel.Buffer(&next, 1);
            var message = new HostKernel.Message { Buffers = &buffer, BufferCount = 1 };
            long there = Receive(socket, ref message, Peek);
            error = there < 0 && there != -(long)LinuxErrno.Again ? (LinuxErrno)(-there) : LinuxErrno.None;
        }

        if (error != LinuxErrno.None)
        {
            result |= HostKernel.PollError | HostKernel.PollHangUp | HostKernel.PollOutput;
        }
        else if (isShut)
        {
            result |= HostKernel.PollHangUp | HostKernel.PollOutput;
        }

        return (short)result;
    }

    /// <summary>
    /// Makes what another thread can end a wait with: a byte that is sent to the one is found at the other, which may be
    /// the same.
    /// </summary>
    public abstract long OpenWakeUp(out SafeHandle waits, out SafeHandle wakes);
}
