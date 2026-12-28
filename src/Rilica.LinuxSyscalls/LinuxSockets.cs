using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The sockets of Linux as <see cref="EmulatedDescriptors"/> has those of other systems. They are for a program that has some
/// besides which are none of the system's (<see cref="ProgramNetwork"/>): any other has Linux's as they are (<see cref="KernelDescriptors"/>).
/// </summary>
internal unsafe class LinuxSockets : SystemSockets
{
    private const int NonBlocking = 0x800;

    private static SafeFileHandle Of(SafeHandle socket) => (SafeFileHandle)socket;

    public override long Open(int family, int type, int protocol, out SafeHandle socket)
    {
        long result = HostKernel.OpenSocket(family, type | NonBlocking, protocol, out var made);
        socket = made;
        return result;
    }

    public override long Bind(SafeHandle socket, ReadOnlySpan<byte> address) => HostKernel.Bind(Of(socket), address);

    public override long Listen(SafeHandle socket, int backlog) => HostKernel.Listen(Of(socket), backlog);

    public override long Accept(SafeHandle socket, Span<byte> address, out int length, out SafeHandle accepted)
    {
        long result = HostKernel.Accept(Of(socket), address, out length, nonBlocking: true, out var made);
        accepted = made;
        return result;
    }

    public override long Connect(SafeHandle socket, ReadOnlySpan<byte> address)
    {
        // (where a connection could not be made without waiting, the next call only says so once more, and the socket is free after it)
        long result = HostKernel.Connect(Of(socket), address);
        return result == -(long)LinuxErrno.ConnectionAborted ? HostKernel.Connect(Of(socket), address) : result;
    }

    public override long Shutdown(SafeHandle socket, int how) => HostKernel.Shutdown(Of(socket), how);

    public override long GetName(SafeHandle socket, bool ofPeer, Span<byte> address, out int length) =>
        HostKernel.GetName(Of(socket), ofPeer, address, out length);

    public override long Send(SafeHandle socket, ref HostKernel.Message message, int flags) =>
        HostKernel.Send(Of(socket), ref message, flags & (OutOfBand | DoNotRoute));

    public override long Receive(SafeHandle socket, ref HostKernel.Message message, int flags) =>
        HostKernel.Receive(Of(socket), ref message, flags & (OutOfBand | Peek | DoNotRoute));

    public override long GetOption(SafeHandle socket, int level, int name, void* value, ref int length) =>
        HostKernel.GetOption(Of(socket), level, name, value, ref length);

    public override long SetOption(SafeHandle socket, int level, int name, void* value, int length) =>
        HostKernel.SetOption(Of(socket), level, name, value, length);

    public override bool IsHint(int type, int level, int name) => false;

    public override long Control(SafeHandle socket, uint request, int* argument) => HostKernel.Control(Of(socket), request, argument);

    protected override LinuxErrno TakeError(SafeHandle socket)
    {
        const int SocketLevel = 1, SocketError = 4;
        int error = 0, length = sizeof(int);
        HostKernel.GetOption(Of(socket), SocketLevel, SocketError, &error, ref length);
        return (LinuxErrno)error;
    }

    public override long Poll(Span<HostKernel.PollEntry> entries, TimeSpan? time) => HostKernel.Poll(entries, time);

    public override short GetEnd(SafeHandle socket, short found, bool isShut, out LinuxErrno error)
    {
        error = (found & HostKernel.PollError) != 0 ? TakeError(socket) : LinuxErrno.None;
        var entry = new HostKernel.PollEntry
        {
            Descriptor = (int)socket.DangerousGetHandle(),
            Asked = HostKernel.PollInput | HostKernel.PollOutput | HostKernel.PollPriority | PollEnd,
        };
        HostKernel.Poll(new Span<HostKernel.PollEntry>(ref entry), TimeSpan.Zero);
        return entry.Found;
    }

    public override long OpenWakeUp(out SafeHandle waits, out SafeHandle wakes)
    {
        long result = HostKernel.OpenSocketPair(FamilyUnix, Stream | NonBlocking, 0, out var one, out var other);
        (waits, wakes) = (one, other);
        return result;
    }
}
