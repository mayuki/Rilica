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

    /// <summary>
    /// Takes the pages from one address to before another back (<c>munmap</c>), those of segments among them: a segment of
    /// which the program has unmapped all is one that it has given back.
    /// </summary>
    public abstract void Unmap(long start, long end);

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

    public override void Unmap(long start, long end) => memory.Unmap(start, end);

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
            : HostKernel.ControlSegment(segment, command, length == 0 ? null : memory.PointerTo(argument, length, writes: command != Set));
    }
}

/// <summary>
/// Those that a host keeps itself, for programs that are to know nothing of other processes, and where the system has none.
/// A segment is in one place of the program's memory, however often the program asks for it, which each time adds to how
/// often it has to give it back. That place is the segment's until it ends, whether the program has it or not.
/// </summary>
/// <remarks>So one that the program asks for only to read it can be written to as well.</remarks>
internal sealed class OwnSegments(ProgramMemory memory, LinuxSyscallHost host) : SharedSegments
{
    private const int NoKey = 0, Rights = 0x1ff, ReadWrite = 3;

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
        public long End { get; } = address + ProgramMemory.PageUp(status.Size);

        public Status Status = status;

        /// <summary>For each time that the program asked for it and has not given it back: what of it the program has not unmapped.</summary>
        public List<List<(long Start, long End)>> Attached { get; } = [];
    }

    private readonly Dictionary<int, Segment> _segments = [];
    private int _next;

    private long Now => host.TimeProvider.GetUtcNow().ToUnixTimeSeconds();

    public override long Get(int key, long size, long flags)
    {
        const long Create = 0x200, Exclusive = 0x400;
        if (key != NoKey)
        {
            foreach (var (number, segment) in _segments)
            {
                if (segment.Status.Key == key)
                {
                    return (flags & (Create | Exclusive)) == (Create | Exclusive) ? -(long)LinuxErrno.Exists
                        : (ulong)size > (ulong)segment.Status.Size ? -(long)LinuxErrno.Invalid
                        : !Allows(segment, (int)flags) ? -(long)LinuxErrno.Access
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

        const int Read = 0x100, Write = 0x80;
        if (!Allows(found, readOnly ? Read : Read | Write))
        {
            return -(long)LinuxErrno.Access;
        }

        // (what the program said of the pages, for as long as it had them, does not hold for those that it is given now)
        var errno = memory.Protect(found.Address, found.End, ReadWrite);
        if (errno != LinuxErrno.None)
        {
            return -(long)errno;
        }

        found.Attached.Add([(found.Address, found.End)]);
        found.Status.Count++;
        found.Status.Attached = Now;
        found.Status.Last = host.Identity.Process;
        return found.Address;
    }

    public override long Detach(long address)
    {
        foreach (var (number, segment) in _segments)
        {
            if (segment.Address == address && segment.Attached.Count > 0)
            {
                // (the first, of which a part may be unmapped: more is left with the others)
                segment.Attached.RemoveAt(0);
                HasLess(number, segment);
                return 0;
            }
        }

        return -(long)LinuxErrno.Invalid;
    }

    public override void Unmap(long start, long end)
    {
        List<(long Start, long End)> others = [(start, end)];
        foreach (var (number, segment) in _segments.ToArray())
        {
            // (a segment that the program does not have now is none of what it unmaps, though it lies in between)
            PageRanges.Remove(others, segment.Address, segment.End);

            // The program has it at one place however often it asked for it, and unmaps each page of that once at a time
            List<(long Start, long End)> asked = [(start, end)];
            for (int i = 0; i < segment.Attached.Count;)
            {
                var mapped = segment.Attached[i];
                (long Start, long End)[] before = [.. mapped];
                foreach (var range in asked.ToArray())
                {
                    PageRanges.Remove(mapped, range.Start, range.End);
                }

                foreach (var range in before)
                {
                    PageRanges.Remove(asked, range.Start, range.End);
                }

                if (mapped.Count > 0)
                {
                    i++;
                    continue;
                }

                segment.Attached.RemoveAt(i);
                HasLess(number, segment);
            }
        }

        foreach (var range in others)
        {
            memory.Unmap(range.Start, range.End);
        }
    }

    /// <summary>The program has a segment one time less than before.</summary>
    private void HasLess(int number, Segment segment)
    {
        segment.Status.Count--;
        segment.Status.Detached = Now;
        segment.Status.Last = host.Identity.Process;
        EndIfUnused(number, segment);
    }

    private void EndIfUnused(int number, Segment segment)
    {
        if (segment.Status is { Count: 0, Mode: var mode } && (mode & IsRemoved) != 0)
        {
            _segments.Remove(number);
            memory.Unmap(segment.Address, segment.End);
        }
    }

    /// <summary>Whether the program's user is one that made a segment or owns it.</summary>
    private bool IsOwner(in Status status) => host.Identity.User is var user && (user == status.User || user == status.CreatingUser || user == 0);

    /// <summary>Whether a segment's mode lets the program do what is asked: rights as those of files, of which each counts wherever it is.</summary>
    private bool Allows(Segment segment, int asked)
    {
        const int All = 7;
        ref var status = ref segment.Status;
        int given = IsOwner(status) ? status.Mode >> 6
            : host.Identity.Group is var group && (group == status.Group || group == status.CreatingGroup) ? status.Mode >> 3
            : status.Mode;
        return host.Identity.User == 0 || (((asked >> 6) | (asked >> 3) | asked) & All & ~given) == 0;
    }

    public override long Control(int segment, int command, long argument)
    {
        const int Read = 0x100;
        if (command is not (Remove or Set or Tell) || !_segments.TryGetValue(segment, out var found))
        {
            return -(long)LinuxErrno.Invalid;
        }

        if (command == Tell ? !Allows(found, Read) : !IsOwner(found.Status))
        {
            return command == Tell ? -(long)LinuxErrno.Access : -(long)LinuxErrno.NotPermitted;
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
                MemoryMarshal.Write(memory.GetWritableSpan(argument, HostKernel.SegmentStatusSize), in found.Status);
                break;
        }

        return 0;
    }
}
