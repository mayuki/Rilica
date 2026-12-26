using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What the operating system has for a program as it is, a socket, a pipe, a counter (eventfd) or an epoll, and the calls
// that wait for descriptors (poll, select, epoll_wait). The calls of sockets alone are in LinuxSyscallHost.Sockets.cs.
public sealed partial class LinuxSyscallHost
{
    private const int ModeSocket = 0xc000;
    private const long OpenNonBlocking = 0x800;

    private enum SystemKind
    {
        Socket,
        Pipe,
        Counter,
        Epoll,
    }

    /// <summary>
    /// A descriptor of the system's own. The program has one for each of its numbers, also where several are of one
    /// thing (<c>dup</c>): what the system knows by descriptors, as an epoll does what it watches, is so the program's.
    /// </summary>
    /// <remarks>
    /// The host's lock is not held while the system works on one: such a call may wait for what another thread does. One
    /// that is closed meanwhile is closed for the system when the call is done.
    /// </remarks>
    /// <param name="name">What the program called a socket, which is one for all descriptors of it.</param>
    private sealed class SystemDescriptor(SafeFileHandle handle, SystemKind kind, SocketName? name = null) : Descriptor
    {
        public SafeFileHandle Handle { get; } = handle;
        public SystemKind Kind { get; } = kind;
        public SocketName Name { get; } = name ?? new();

        public override void Dispose() => Handle.Dispose();
    }

    private SystemDescriptor? GetSystemDescriptor(long descriptor)
    {
        lock (_lock)
        {
            return Get(descriptor) as SystemDescriptor;
        }
    }

    /// <summary>Gives the program a number for what the system has made.</summary>
    /// <param name="flags">Those that all calls have which make a descriptor (<c>O_CLOEXEC</c>).</param>
    private long Allocate(SafeFileHandle handle, SystemKind kind, long flags, SocketName? name = null)
    {
        lock (_lock)
        {
            return Allocate(new SystemDescriptor(handle, kind, name), (flags & OpenCloseOnExecute) != 0);
        }
    }

    /// <summary>Gives the program two numbers, and writes them where it says.</summary>
    private long AllocatePair(SafeFileHandle first, SafeFileHandle second, SystemKind kind, long flags, long numbers)
    {
        // (the program's pointer comes first, so that nothing is left where it is a wrong one)
        var written = _memory.GetSpan(numbers, 2 * sizeof(int));
        lock (_lock)
        {
            bool closeOnExecute = (flags & OpenCloseOnExecute) != 0;
            long one = Allocate(new SystemDescriptor(first, kind), closeOnExecute), other = Allocate(new SystemDescriptor(second, kind), closeOnExecute);
            if (other < 0)
            {
                if (one >= 0)
                {
                    Close(one);
                }

                return other;
            }

            BinaryPrimitives.WriteInt32LittleEndian(written, (int)one);
            BinaryPrimitives.WriteInt32LittleEndian(written[sizeof(int)..], (int)other);
        }

        return 0;
    }

    private long MakeCounter(long value, long flags)
    {
        const long Semaphore = 1;
        if ((flags & ~(Semaphore | OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long result = HostKernel.CreateCounter((uint)value, (int)(flags & ~OpenCloseOnExecute), out var counter);
        return result < 0 ? result : Allocate(counter, SystemKind.Counter, flags);
    }

    private long MakePipe(long ends, long flags)
    {
        if ((flags & ~(OpenNonBlocking | OpenCloseOnExecute)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        _ = _memory.GetSpan(ends, 2 * sizeof(int));
        long result = HostKernel.CreatePipe((flags & OpenNonBlocking) != 0, out var read, out var write);
        return result < 0 ? result : AllocatePair(read, write, SystemKind.Pipe, flags, ends);
    }

    // ---- Reading and writing ----

    /// <summary>Reads or writes one buffer.</summary>
    private unsafe long Transfer(SystemDescriptor open, long address, long length, bool write)
    {
        if (length < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        int size = (int)Math.Min(length, MaximumTransfer);
        return Transfer(open, [new HostKernel.Buffer(_memory.PointerTo(address, size), (nuint)size)], write);
    }

    private unsafe long TransferVector(SystemDescriptor open, long vectors, long count, bool write)
    {
        if (count is < 0 or > MaximumBuffers)
        {
            return Error(LinuxErrno.Invalid);
        }

        Span<HostKernel.Buffer> buffers = count <= 16 ? stackalloc HostKernel.Buffer[16] : new HostKernel.Buffer[count];
        buffers = buffers[..(int)count];
        ReadBuffers(vectors, buffers);
        return Transfer(open, buffers, write);
    }

    private static unsafe long Transfer(SystemDescriptor open, ReadOnlySpan<HostKernel.Buffer> buffers, bool write)
    {
        if (!write)
        {
            return HostKernel.Read(open.Handle, buffers);
        }

        if (open.Kind != SystemKind.Socket)
        {
            return HostKernel.Write(open.Handle, buffers);
        }

        fixed (HostKernel.Buffer* first = buffers)
        {
            var message = new HostKernel.Message { Buffers = first, BufferCount = (nuint)buffers.Length };
            return HostKernel.Send(open.Handle, ref message, 0);
        }
    }

    private static unsafe long WriteTo(SystemDescriptor open, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* first = bytes)
        {
            return Transfer(open, [new HostKernel.Buffer(first, (nuint)bytes.Length)], write: true);
        }
    }

    /// <summary>The most buffers that one call takes (<c>IOV_MAX</c>).</summary>
    private const int MaximumBuffers = 1024;

    /// <summary>Reads a list of buffers (<c>struct iovec</c>): where they are for the system.</summary>
    private unsafe void ReadBuffers(long vectors, Span<HostKernel.Buffer> buffers)
    {
        long left = MaximumTransfer;
        for (int i = 0; i < buffers.Length; i++)
        {
            long address = _memory.ReadInt64(vectors + i * 16L), length = _memory.ReadInt64(vectors + i * 16L + 8);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            int size = (int)Math.Min(length, left);
            buffers[i] = new(_memory.PointerTo(address, size), (nuint)size);
            left -= size;
        }
    }

    // ---- What one is ----

    /// <summary>The requests (<c>ioctl</c>) that a descriptor of the system's own is asked, with the size of what each points at.</summary>
    private unsafe long Control(SystemDescriptor open, long request, long argument)
    {
        switch ((uint)request)
        {
            // FIONBIO, FIONREAD, TIOCOUTQ and SIOCATMARK
            case 0x5421 or 0x541b or 0x5411 or 0x8905:
                return HostKernel.Control(open.Handle, (uint)request, _memory.PointerTo(argument, sizeof(int)));

            // Those of an interface of the network (struct ifreq), which any socket can be asked for: its name, flags,
            // addresses, MTU and number
            case 0x8910 or 0x8913 or 0x8915 or 0x8919 or 0x891b or 0x8921 or 0x8927 or 0x8933:
                return HasNetwork ? HostKernel.Control(open.Handle, (uint)request, _memory.PointerTo(argument, 40)) : RefuseNetwork();

            default:
                return Error(LinuxErrno.NotTerminal);
        }
    }

    private long StatSystemDescriptor(SystemDescriptor open, long buffer)
    {
        HostKernel.FileStatus status;
        if (HostKernel.HasStatus)
        {
            long result = HostKernel.GetStatus(open.Handle, out status);
            if (result < 0)
            {
                return result;
            }
        }
        else
        {
            int mode = open.Kind switch
            {
                SystemKind.Socket => ModeSocket | 0x1ff,
                SystemKind.Pipe => ModeFifo | 0x180,
                _ => 0x180,
            };
            status = StatusOf(open.Handle.DangerousGetHandle(), mode, 0, DateTime.UnixEpoch, DateTime.UnixEpoch);
        }

        WriteStat(buffer, in status);
        return 0;
    }

    // ---- Waiting ----

    /// <summary>What a file answers that is asked whether it can be read or written: it never has to wait.</summary>
    private const short AlwaysReady =
        HostKernel.PollInput | HostKernel.PollNormalInput | HostKernel.PollOutput | HostKernel.PollNormalOutput;

    /// <summary>The longest that the system is asked to wait: a time that is longer has no end.</summary>
    private static readonly Int128 s_longestWait = (Int128)int.MaxValue * NanosecondsPerSecond;

    private long Poll(long entries, long count, long time)
    {
        if (count is < 0 or > MaximumDescriptors)
        {
            return Error(LinuxErrno.Invalid);
        }

        Int128? wait = null;
        if (time != 0 && (wait = ReadTime(time)) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        var asked = MemoryMarshal.Cast<byte, HostKernel.PollEntry>(_memory.GetSpan(entries, (int)count * Unsafe.SizeOf<HostKernel.PollEntry>()));
        return WaitForDescriptors(asked, wait);
    }

    /// <summary>
    /// The three sets of <c>select</c>, a bit for each descriptor, as entries of <c>poll</c>: what each stands for is as
    /// Linux has it.
    /// </summary>
    private long Select(long count, long readable, long writable, long exceptional, long time)
    {
        const short Input = HostKernel.PollInput | HostKernel.PollNormalInput | HostKernel.PollBandInput;
        const short Output = HostKernel.PollOutput | HostKernel.PollNormalOutput | HostKernel.PollBandOutput;
        if (count < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        Int128? wait = null;
        if (time != 0 && (wait = ReadTime(time)) is null)
        {
            return Error(LinuxErrno.Invalid);
        }

        // (Linux looks at no number that its table of descriptors has no place for, and that has 64 at least)
        const int Word = 64;
        lock (_lock)
        {
            count = Math.Min(count, Math.Max(_descriptors.Count + Word - 1, Word) / Word * Word);
        }

        int size = (int)((count + Word - 1) / Word * sizeof(long));
        Span<byte> read = SetAt(readable), write = SetAt(writable), other = SetAt(exceptional);
        var entries = new List<HostKernel.PollEntry>();
        for (int i = 0; i < count; i++)
        {
            int asked = (Has(read, i) ? Input : 0) | (Has(write, i) ? Output : 0) | (Has(other, i) ? HostKernel.PollPriority : 0);
            if (asked != 0)
            {
                entries.Add(new() { Descriptor = i, Asked = (short)asked });
            }
        }

        var found = CollectionsMarshal.AsSpan(entries);
        long result = WaitForDescriptors(found, wait);
        if (result < 0)
        {
            return result;
        }

        foreach (ref readonly var entry in found)
        {
            if ((entry.Found & HostKernel.PollInvalid) != 0)
            {
                return Error(LinuxErrno.BadDescriptor);
            }
        }

        read.Clear();
        write.Clear();
        other.Clear();
        long bits = 0;
        foreach (ref readonly var entry in found)
        {
            bits += Mark(read, entry, Input, HostKernel.PollHangUp | HostKernel.PollError)
                + Mark(write, entry, Output, HostKernel.PollError)
                + Mark(other, entry, HostKernel.PollPriority, 0);
        }

        return bits;

        Span<byte> SetAt(long address) => address == 0 ? default : _memory.GetSpan(address, size);

        static bool Has(ReadOnlySpan<byte> set, int number) => !set.IsEmpty && (set[number >> 3] & (1 << (number & 7))) != 0;

        static int Mark(Span<byte> set, in HostKernel.PollEntry entry, int asked, int besides)
        {
            if (set.IsEmpty || (entry.Asked & asked) == 0 || (entry.Found & (asked | besides)) == 0)
            {
                return 0;
            }

            set[entry.Descriptor >> 3] |= (byte)(1 << (entry.Descriptor & 7));
            return 1;
        }
    }

    /// <summary>
    /// Waits until one of the program's descriptors has what it is asked for, and says how many have it. The system
    /// waits for those that are its own; any other never has to wait.
    /// </summary>
    /// <param name="time">How many nanoseconds, or null for a wait without an end.</param>
    private long WaitForDescriptors(Span<HostKernel.PollEntry> entries, Int128? time)
    {
        if (entries.IsEmpty)
        {
            if (time is not { } pause)
            {
                // What a C library's pause is: only a signal ends it, and there are none
                return Error(LinuxErrno.NotImplemented);
            }

            WaitFor(pause);
            return 0;
        }

        // Whose descriptor each entry is that the system is given, and where it is among the program's
        var asked = new HostKernel.PollEntry[entries.Length];
        var places = new int[entries.Length];
        var used = new SafeFileHandle?[entries.Length];
        int count = 0;
        long ready = 0;
        try
        {
            lock (_lock)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    ref var entry = ref entries[i];
                    entry.Found = 0;
                    if (entry.Descriptor < 0)
                    {
                        continue;
                    }

                    var open = Get(entry.Descriptor);
                    int number = -1;
                    switch (open)
                    {
                        case null:
                            entry.Found = HostKernel.PollInvalid;
                            break;
                        case SystemDescriptor { Handle: var handle }:
                            bool added = false;
                            handle.DangerousAddRef(ref added);
                            used[count] = handle;
                            number = (int)handle.DangerousGetHandle();
                            break;
                        case StreamDescriptor { IsOfTheSystem: true } standard:
                            number = standard.Number;
                            break;
                        default:
                            entry.Found = (short)(entry.Asked & AlwaysReady);
                            break;
                    }

                    if (number >= 0)
                    {
                        asked[count] = new() { Descriptor = number, Asked = entry.Asked };
                        places[count++] = i;
                    }
                    else if (entry.Found != 0)
                    {
                        ready++;
                    }
                }
            }

            if (count == 0 && ready > 0)
            {
                return ready;
            }

            long result = HostKernel.Poll(asked.AsSpan(0, count), ready > 0 ? TimeSpan.Zero : TimeOf(time));
            for (int i = 0; result >= 0 && i < count; i++)
            {
                entries[places[i]].Found = asked[i].Found;
            }

            return result < 0 ? result : result + ready;
        }
        finally
        {
            foreach (var handle in used.AsSpan(0, count))
            {
                handle?.DangerousRelease();
            }
        }

        static TimeSpan? TimeOf(Int128? nanoseconds) =>
            nanoseconds is { } wait && wait < s_longestWait ? TimeSpan.FromTicks((long)((wait + 99) / 100)) : null;
    }

    /// <summary>Whether something can be read of a standard stream of the process's.</summary>
    private static bool IsReadable(int number)
    {
        var entry = new HostKernel.PollEntry { Descriptor = number, Asked = HostKernel.PollInput };
        return HostKernel.Poll(new Span<HostKernel.PollEntry>(ref entry), TimeSpan.Zero) != 0;
    }

    // ---- epoll ----

    private long MakeEpoll(long flags)
    {
        if ((flags & ~OpenCloseOnExecute) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long result = HostKernel.CreateEpoll(out var epoll);
        return result < 0 ? result : Allocate(epoll, SystemKind.Epoll, flags);
    }

    private long ChangeEpoll(long epoll, long operation, long descriptor, long change)
    {
        const long Remove = 2;
        uint events = 0;
        long data = 0;
        if (operation != Remove)
        {
            events = (uint)_memory.ReadInt32(change);
            data = _memory.ReadInt64(change + 8);
        }

        // (with the lock, so that no other thread closes the descriptor meanwhile, whose number may be another's then)
        lock (_lock)
        {
            if (Get(epoll) is not { } open || Get(descriptor) is not { } watched)
            {
                return Error(LinuxErrno.BadDescriptor);
            }

            int number = watched switch
            {
                SystemDescriptor { Handle: var handle } => (int)handle.DangerousGetHandle(),
                StreamDescriptor { IsOfTheSystem: true } standard => standard.Number,

                // What a file answers, which has nothing to wait for
                _ => -1,
            };
            return number < 0 ? Error(LinuxErrno.NotPermitted)
                : open is not SystemDescriptor { Kind: SystemKind.Epoll } system ? Error(LinuxErrno.Invalid)
                : HostKernel.ChangeEpoll(system.Handle, (int)operation, number, events, data);
        }
    }

    private unsafe long WaitForEpoll(long epoll, long events, long maximum, long milliseconds)
    {
        const int EventSize = 16;
        if (GetSystemDescriptor(epoll) is not { Kind: SystemKind.Epoll } open)
        {
            lock (_lock)
            {
                return Error(Get(epoll) is null ? LinuxErrno.BadDescriptor : LinuxErrno.Invalid);
            }
        }

        return maximum is <= 0 or > int.MaxValue / EventSize
            ? Error(LinuxErrno.Invalid)
            : HostKernel.WaitForEpoll(open.Handle, (byte*)_memory.PointerTo(events, (int)maximum * EventSize), (int)maximum, (int)milliseconds);
    }
}
