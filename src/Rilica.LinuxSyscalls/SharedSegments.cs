using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The segments of memory that a program finds by a key (<c>shmget</c> and its like). Each call answers what Linux does,
/// or an error's number as its negative.
/// </summary>
internal abstract class SharedSegments
{
    /// <summary>What a segment's mode has beside the rights: that it is removed, once nobody has it any more.</summary>
    protected const int IsRemoved = 0x200;

    protected const int Remove = 0, Set = 1, Tell = 2;

    public abstract long Get(int key, long size, long flags);

    public abstract long Attach(int segment, bool readOnly);

    public abstract long Detach(long address);

    public abstract long Control(int segment, int command, long argument);
}

/// <summary>Those of the operating system, which every process of it finds that may. They stay when the program has ended.</summary>
internal sealed unsafe class SystemSegments(ProgramMemory memory) : SharedSegments
{
    public override long Get(int key, long size, long flags) => HostKernel.GetSegment(key, size, (int)flags);

    public override long Attach(int segment, bool readOnly)
    {
        long* status = stackalloc long[HostKernel.SegmentStatusSize / sizeof(long)];
        long result = HostKernel.ControlSegment(segment, Tell, status);
        return result < 0 ? result : memory.MapShared(ProgramMemory.PageUp(status[6]), readOnly ? 1 : 3, segment);
    }

    public override long Detach(long address) => memory.UnmapSegment(address) ? 0 : -(long)LinuxErrno.Invalid;

    public override long Control(int segment, int command, long argument)
    {
        // What each reads or writes: of a segment, of the limits (IPC_INFO) and of what is used of them (SHM_INFO), which
        // ipcs asks for; or nothing (SHM_LOCK, SHM_UNLOCK)
        int? size = command switch
        {
            Set or Tell or 13 or 15 => HostKernel.SegmentStatusSize,
            3 => 72,
            14 => 48,
            Remove or 11 or 12 => 0,
            _ => null,
        };
        return size is not { } length ? -(long)LinuxErrno.Invalid
            : HostKernel.ControlSegment(segment, command, length == 0 ? null : memory.PointerTo(argument, length));
    }
}

/// <summary>
/// Those that a host keeps itself, for programs that are to know nothing of other processes, and where the system has none.
/// A segment is in one place of the program's memory, however often the program asks for it, which each time adds to how
/// often it has to give it back.
/// </summary>
internal sealed class OwnSegments(ProgramMemory memory, LinuxSyscallHost host) : SharedSegments
{
    private const int NoKey = 0;

    /// <summary><c>struct shmid_ds</c>.</summary>
    [StructLayout(LayoutKind.Sequential, Size = HostKernel.SegmentStatusSize)]
    private struct Status
    {
        public int Key;
        public uint User, Group, CreatingUser, CreatingGroup;
        public int Mode;
        public long Sequence, Unused1, Unused2;
        public long Size, Attached, Detached, Changed;
        public int Creator, Last;
        public long Count;
    }

    private sealed class Segment(long address, Status status)
    {
        public long Address => address;

        public Status Status = status;
    }

    private readonly Dictionary<int, Segment> _segments = [];
    private int _next;

    private long Now => host.TimeProvider.GetUtcNow().ToUnixTimeSeconds();

    public override long Get(int key, long size, long flags)
    {
        const long Create = 0x200, Exclusive = 0x400, Rights = 0x1ff;
        if (key != NoKey)
        {
            foreach (var (number, segment) in _segments)
            {
                if (segment.Status.Key == key)
                {
                    return (flags & (Create | Exclusive)) == (Create | Exclusive) ? -(long)LinuxErrno.Exists
                        : size > segment.Status.Size ? -(long)LinuxErrno.Invalid
                        : number;
                }
            }

            if ((flags & Create) == 0)
            {
                return -(long)LinuxErrno.NoEntry;
            }
        }

        if (size <= 0)
        {
            return -(long)LinuxErrno.Invalid;
        }

        if (size > long.MaxValue - ProgramMemory.PageSize)
        {
            return -(long)LinuxErrno.NoMemory;
        }

        const int ReadWrite = 3;
        long address = memory.MapShared(ProgramMemory.PageUp(size), ReadWrite);
        if (address < 0)
        {
            return address;
        }

        var (user, group, process) = host.Identity;
        _segments.Add(_next, new Segment(address, new()
        {
            Key = key,
            User = user,
            Group = group,
            CreatingUser = user,
            CreatingGroup = group,
            Mode = (int)(flags & Rights),
            Size = size,
            Changed = Now,
            Creator = process,
        }));
        return _next++;
    }

    public override long Attach(int segment, bool readOnly)
    {
        if (!_segments.TryGetValue(segment, out var found))
        {
            return -(long)LinuxErrno.Invalid;
        }

        found.Status.Count++;
        found.Status.Attached = Now;
        found.Status.Last = host.Identity.Process;
        return found.Address;
    }

    public override long Detach(long address)
    {
        foreach (var (number, segment) in _segments)
        {
            if (segment.Address == address && segment.Status.Count > 0)
            {
                segment.Status.Count--;
                segment.Status.Detached = Now;
                segment.Status.Last = host.Identity.Process;
                EndIfUnused(number, segment);
                return 0;
            }
        }

        return -(long)LinuxErrno.Invalid;
    }

    private void EndIfUnused(int number, Segment segment)
    {
        if (segment.Status is { Count: 0, Mode: var mode, Size: var size } && (mode & IsRemoved) != 0)
        {
            _segments.Remove(number);
            memory.Unmap(segment.Address, segment.Address + ProgramMemory.PageUp(size));
        }
    }

    public override long Control(int segment, int command, long argument)
    {
        const int Rights = 0x1ff;
        if (command is not (Remove or Set or Tell) || !_segments.TryGetValue(segment, out var found))
        {
            return -(long)LinuxErrno.Invalid;
        }

        switch (command)
        {
            case Remove:
                found.Status.Mode |= IsRemoved;
                found.Status.Key = NoKey;
                EndIfUnused(segment, found);
                break;

            case Set:
                var asked = MemoryMarshal.Read<Status>(memory.GetSpan(argument, HostKernel.SegmentStatusSize));
                (found.Status.User, found.Status.Group) = (asked.User, asked.Group);
                found.Status.Mode = (found.Status.Mode & ~Rights) | (asked.Mode & Rights);
                found.Status.Changed = Now;
                break;

            default:
                MemoryMarshal.Write(memory.GetSpan(argument, HostKernel.SegmentStatusSize), in found.Status);
                break;
        }

        return 0;
    }
}
