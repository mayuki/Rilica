using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Rilica.LinuxSyscalls;

public sealed unsafe partial class LinuxSyscallHost
{
    // Test subset for pairs used exclusively as nonblocking control channels.
    // SocketName is shared by dup and fork. No host FD crosses a guest socket.
    sealed class Endpoint
    {
        public Endpoint Peer = null!;
        public volatile bool Async;
        public volatile int Owner;
        public readonly Queue<Packet> Incoming = new();
    }

    sealed class Packet(long length, Descriptor? right)
    {
        public long Remaining = length;
        public Descriptor? Right = right;
    }

    static readonly ConditionalWeakTable<SocketName, Endpoint> pairs = new();

    public void TrackPair(int a, int b)
    {
        var first = new Endpoint();
        var second = new Endpoint { Peer = first };
        first.Peer = second;
        pairs.Add(GetSystemDescriptor(a)!.Name, first);
        pairs.Add(GetSystemDescriptor(b)!.Name, second);
    }

    Endpoint? Channel(long fd) =>
        GetSystemDescriptor(fd) is { } socket && pairs.TryGetValue(socket.Name, out var end) ? end : null;

    public long SetChannelAsync(long fd, long at)
    {
        if (Channel(fd) is not { } end) return -25;
        end.Async = BinaryPrimitives.ReadInt32LittleEndian(_memory.GetSpan(at, 4)) != 0;
        return 0;
    }

    public long ChannelOwner(long fd, long command, long owner, int self)
    {
        if (Channel(fd) is not { } end) return -22;
        if (command == 9) return end.Owner;
        if (owner != 0 && owner != self) return -3;
        end.Owner = (int)owner;
        return 0;
    }

    // Stream data and readiness still use the underlying socket. For each
    // successful sendmsg record the byte count and optionally a duplicate
    // of one guest socket. Hold the receiving end's lock over the nonblocking
    // syscall so a reader can never consume bytes ahead of that record.
    public long? PairMessage(long fd, long at, long flags, bool send, out int notify, out int right)
    {
        notify = 0;
        right = -1;
        if (GetSystemDescriptor(fd) is not { } socket || !pairs.TryGetValue(socket.Name, out var here)
            || !(here.Async || here.Peer.Async)) return null;
        if (flags != 0 || (socket.Underlying.GetFlags() & OpenNonBlocking) == 0) return -95;
        var header = _memory.GetWritableSpan(at, MessageSize);
        if (BinaryPrimitives.ReadInt64LittleEndian(header) != 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(header[MessageBufferCount..]) != 1) return -95;
        long vectors = BinaryPrimitives.ReadInt64LittleEndian(header[MessageBuffers..]);
        long control = BinaryPrimitives.ReadInt64LittleEndian(header[MessageControl..]);
        long size = BinaryPrimitives.ReadInt64LittleEndian(header[MessageControlLength..]);
        Span<HostKernel.Buffer> buffers = stackalloc HostKernel.Buffer[1];
        ReadBuffers(vectors, buffers, areWritten: !send, mayBeCut: false);
        var length = buffers[0].Length;
        if (length == 0) return -95;

        var receiver = send ? here.Peer : here;
        lock (receiver)
        {
            var queue = receiver.Incoming;
            if (send)
            {
                Descriptor? copy = null;
                if (control != 0 && size != 0)
                {
                    // AArch64 musl cmsghdr, SOL_SOCKET, SCM_RIGHTS, one fd.
                    if (size is < 20 or > 24) return -95;
                    var ancillary = _memory.GetSpan(control, 20);
                    if (BinaryPrimitives.ReadInt64LittleEndian(ancillary) != 20 ||
                        BinaryPrimitives.ReadInt32LittleEndian(ancillary[8..]) != 1 ||
                        BinaryPrimitives.ReadInt32LittleEndian(ancillary[12..]) != 1) return -95;
                    int number = BinaryPrimitives.ReadInt32LittleEndian(ancillary[16..]);
                    lock (_lock)
                    {
                        if (Get(number) is not SystemDescriptor { Kind: SystemKind.Socket } open) return -9;
                        if (Another(open, out var duplicate) is < 0 and var error) return error;
                        copy = duplicate;
                    }
                    right = number;
                }
                long sent = socket.Underlying.Write(buffers);
                if (sent > 0)
                {
                    queue.Enqueue(new Packet(sent, copy));
                    if (receiver.Async) notify = receiver.Owner;
                }
                else
                {
                    copy?.Dispose();
                    right = -1;
                }
                return sent;
            }

            var room = control != 0 && size >= 20
                ? _memory.GetWritableSpan(control, (int)Math.Min(24, size)) : Span<byte>.Empty;
            if (queue.TryPeek(out var head) && (long)length > head.Remaining)
                buffers[0] = new HostKernel.Buffer(buffers[0].Start, (nuint)head.Remaining);
            long received = socket.Underlying.Read(buffers);
            if (received <= 0) return received;
            int used = 0, status = 0;
            if (head != null)
            {
                if (head.Right is { } copy)
                {
                    head.Right = null;
                    if (room.IsEmpty) copy.Dispose();
                    else
                    {
                        lock (_lock) right = (int)Allocate(copy, false);
                    }
                    if (right < 0) status = 8; // MSG_CTRUNC
                    else
                    {
                        used = room.Length;
                        room.Clear();
                        BinaryPrimitives.WriteInt64LittleEndian(room, 20);
                        BinaryPrimitives.WriteInt32LittleEndian(room[8..], 1);
                        BinaryPrimitives.WriteInt32LittleEndian(room[12..], 1);
                        BinaryPrimitives.WriteInt32LittleEndian(room[16..], right);
                    }
                }
                head.Remaining -= received;
                if (head.Remaining == 0) queue.Dequeue();
            }
            BinaryPrimitives.WriteInt64LittleEndian(header[MessageControlLength..], used);
            BinaryPrimitives.WriteInt32LittleEndian(header[MessageFlags..], status);
            return received;
        }
    }
}
