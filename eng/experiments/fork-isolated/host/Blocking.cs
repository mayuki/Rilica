using System.Buffers;

namespace Rilica.LinuxSyscalls;

public sealed unsafe partial class LinuxSyscallHost
{
    // A host wait must not write through a guest pointer while the snapshot
    // is taken. Keep large transfers on the conservative, locked path.
    const int ScratchLimit = 1 << 20;
    bool CanPark => Snapshot.IsReadLockHeld && CurrentSignals.Group.Count > 1;

    long TransferWhileParked(HostDescriptor file, ReadOnlySpan<HostKernel.Buffer> buffers, bool write)
    {
        if (buffers.Length != 1 || buffers[0].Length is 0 or > ScratchLimit || !CanPark ||
            (file.GetFlags() & OpenNonBlocking) != 0)
            return write ? file.Write(buffers) : file.Read(buffers);

        int length = (int)buffers[0].Length;
        var guest = new Span<byte>(buffers[0].Start, length);
        byte[] temporary = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (write) guest.CopyTo(temporary);
            long result;
            fixed (byte* start = temporary)
            {
                var buffer = new HostKernel.Buffer(start, (nuint)length);
                Snapshot.ExitReadLock();
                try { result = write ? file.Write([buffer]) : file.Read([buffer]); }
                finally { Snapshot.EnterReadLock(); }
            }
            if (!write && result > 0) temporary.AsSpan(0, checked((int)result)).CopyTo(guest);
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(temporary); }
    }

    long WaitForEvents(HostDescriptor epoll, byte* events, int count, int timeout)
    {
        const int EventSize = 16;
        if (timeout == 0 || count > ScratchLimit / EventSize || !CanPark)
            return epoll.WaitForEvents(events, count, timeout);

        byte[] temporary = ArrayPool<byte>.Shared.Rent(count * EventSize);
        try
        {
            long result;
            // Preserve ABI padding without exposing data from a pooled array.
            temporary.AsSpan(0, count * EventSize).Clear();
            fixed (byte* start = temporary)
            {
                Snapshot.ExitReadLock();
                try { result = epoll.WaitForEvents(start, count, timeout); }
                finally { Snapshot.EnterReadLock(); }
            }
            if (result > 0)
                temporary.AsSpan(0, checked((int)result * EventSize)).CopyTo(new Span<byte>(events, count * EventSize));
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(temporary); }
    }

    long PollWhileParked(Func<long> poll, TimeSpan? timeout)
    {
        if (timeout == TimeSpan.Zero || !CanPark) return poll();
        Snapshot.ExitReadLock();
        try { return poll(); }
        finally { Snapshot.EnterReadLock(); }
    }
}
