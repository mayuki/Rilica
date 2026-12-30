using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// The IPC namespace lives as long as the process tree. Keys and IDs belong to
// that namespace. Attachments (including their guest addresses) are per process.
internal sealed class FamilySegments : SharedSegments, IDisposable
{
    // AArch64 musl shmid_ds, with the same layout as OwnSegments.
    [StructLayout(LayoutKind.Sequential, Size = HostKernel.SegmentStatusSize)]
    struct Status
    {
        public int Key;
        public uint User, Group, CreatingUser, CreatingGroup;
        public int Mode;
        public long Sequence, Unused1, Unused2;
        public long Size, Attached, Detached, Changed;
        public int Creator, Last;
        public long Count;
    }

    sealed class Segment(LinearProgramMemory.Region pages, Status info)
    {
        public readonly LinearProgramMemory.Region Pages = pages;
        public Status Info = info;
    }

    sealed class Registry
    {
        public readonly Dictionary<int, Segment> Entries = [];
        public int Next, Processes;
    }

    readonly LinuxSyscallHost host;
    readonly LinearProgramMemory memory;
    readonly Registry registry;
    readonly Dictionary<long, (int Id, List<(long Start, long End)> Ranges)> attachments = [];
    long Now => host.TimeProvider.GetUtcNow().ToUnixTimeSeconds();

    public FamilySegments(LinuxSyscallHost host, LinearProgramMemory memory, FamilySegments? parent = null)
    {
        this.host = host;
        this.memory = memory;
        registry = parent?.registry ?? new Registry();
        lock (registry)
        {
            registry.Processes++;
            if (parent == null) return;
            foreach (var (address, attached) in parent.attachments)
            {
                attachments.Add(address, (attached.Id, [.. attached.Ranges]));
                registry.Entries[attached.Id].Info.Count++;
            }
        }
    }

    bool Owner(in Status info) => host.Identity.User == 0 || host.Identity.User == info.User ||
        host.Identity.User == info.CreatingUser;

    bool Allows(in Status info, int flags)
    {
        int rights = Owner(info) ? info.Mode >> 6 :
            host.Identity.Group == info.Group || host.Identity.Group == info.CreatingGroup ? info.Mode >> 3 : info.Mode;
        return host.Identity.User == 0 || (((flags >> 6) | (flags >> 3) | flags) & 7 & ~rights) == 0;
    }

    public override long Get(int key, long size, long flags)
    {
        const int Create = 0x200, Exclusive = 0x400;
        lock (registry)
        {
            if (key != 0)
            {
                foreach (var (id, entry) in registry.Entries)
                {
                    if (entry.Info.Key != key) continue;
                    if ((flags & (Create | Exclusive)) == (Create | Exclusive)) return -(long)LinuxErrno.Exists;
                    if ((ulong)size > (ulong)entry.Info.Size) return -(long)LinuxErrno.Invalid;
                    return Allows(entry.Info, (int)flags) ? id : -(long)LinuxErrno.Access;
                }
                if ((flags & Create) == 0) return -(long)LinuxErrno.NoEntry;
            }
            if (size <= 0 || size > long.MaxValue - ProgramMemory.PageSize) return -(long)LinuxErrno.Invalid;
            var (uid, gid, pid) = host.Identity;
            var pages = LinearProgramMemory.NewRegion(ProgramMemory.PageUp(size));
            int number = registry.Next++;
            registry.Entries.Add(number, new Segment(pages, new Status
            {
                Key = key, User = uid, CreatingUser = uid, Group = gid, CreatingGroup = gid,
                Mode = (int)flags & 0x1ff, Size = size, Creator = pid, Changed = Now
            }));
            return number;
        }
    }

    public override long Attach(int id, bool readOnly)
    {
        lock (registry)
        {
            if (!registry.Entries.TryGetValue(id, out var entry)) return -(long)LinuxErrno.Invalid;
            if (!Allows(entry.Info, readOnly ? 0x100 : 0x180)) return -(long)LinuxErrno.Access;
            long length = ProgramMemory.PageUp(entry.Info.Size);
            long address = memory.MapRegion(entry.Pages, length, readOnly ? 1 : 3);
            if (address < 0) return address;
            attachments.Add(address, (id, [(address, address + length)]));
            entry.Info.Count++;
            entry.Info.Attached = Now;
            entry.Info.Last = host.Identity.Process;
            return address;
        }
    }

    public override long Detach(long address)
    {
        lock (registry)
        {
            if (!attachments.Remove(address, out var found)) return -(long)LinuxErrno.Invalid;
            foreach (var range in found.Ranges) memory.Unmap(range.Start, range.End);
            Drop(found.Id);
            return 0;
        }
    }

    public override void Unmap(long start, long end)
    {
        lock (registry)
        {
            foreach (var (address, found) in attachments)
            {
                PageRanges.Remove(found.Ranges, start, end);
                if (found.Ranges.Count > 0) continue;
                attachments.Remove(address);
                Drop(found.Id);
            }
            memory.Unmap(start, end);
        }
    }

    void Drop(int id)
    {
        var entry = registry.Entries[id];
        entry.Info.Count--;
        entry.Info.Detached = Now;
        entry.Info.Last = host.Identity.Process;
        ForgetIfUnused(id, entry);
    }

    void ForgetIfUnused(int id, Segment entry)
    {
        if (entry.Info.Count == 0 && (entry.Info.Mode & IsRemoved) != 0)
        {
            registry.Entries.Remove(id);
            entry.Pages.Release();
        }
    }

    public override long Control(int id, int command, long argument)
    {
        lock (registry)
        {
            if (!registry.Entries.TryGetValue(id, out var entry)) return -(long)LinuxErrno.Invalid;
            ref var info = ref entry.Info;
            if (command == Tell)
            {
                if (!Allows(info, 0x100)) return -(long)LinuxErrno.Access;
                MemoryMarshal.Write(memory.GetWritableSpan(argument, HostKernel.SegmentStatusSize), in info);
                return 0;
            }
            if (!Owner(info)) return -(long)LinuxErrno.NotPermitted;
            if (command == Set)
            {
                var value = MemoryMarshal.Read<Status>(memory.GetSpan(argument, HostKernel.SegmentStatusSize));
                (info.User, info.Group) = (value.User, value.Group);
                info.Mode = (info.Mode & ~0x1ff) | (value.Mode & 0x1ff);
                info.Changed = Now;
                return 0;
            }
            if (command != Remove) return -(long)LinuxErrno.Invalid;
            info.Key = 0;
            info.Mode |= IsRemoved;
            ForgetIfUnused(id, entry);
            return 0;
        }
    }

    public void Dispose()
    {
        lock (registry)
        {
            foreach (var attachment in attachments.Values) Drop(attachment.Id);
            attachments.Clear();
            if (--registry.Processes != 0) return;
            foreach (var entry in registry.Entries.Values) entry.Pages.Release();
            registry.Entries.Clear();
        }
    }
}
