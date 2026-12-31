using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Files in memory, for as long as somebody has this: it is empty at first, and programs and the application make, read and change
/// what is in it, also at the same time. To a program it is what <c>tmpfs</c> is on Linux, with modes, links, holes, times and locks.
/// </summary>
/// <remarks>
/// The files are in the memory of .NET. One of them becomes a file of the operating system's without a name when a program maps
/// it into its memory to share it (<c>MAP_SHARED</c>), or hands it on to a process. There are no pipes, devices and sockets.
/// </remarks>
public sealed partial class MemoryFileSystem : ProgramFileSystem
{
    private const int ModePermissions = 0xfff, ModeDirectory = 0x4000, ModeRegularFile = 0x8000, ModeSymbolicLink = 0xa000;

    /// <summary>In place of a file's user or group: whoever asks. In a call: the one that it has.</summary>
    private const uint AnyUser = uint.MaxValue;

    private readonly uint _device = NewDevice();
    private readonly bool _isReadOnly;

    /// <summary>For the tree, and all that is known of what is in it but the contents of files, each of which has a lock of its own.</summary>
    private readonly Lock _lock = new();
    private readonly DirectoryNode _root;
    private long _lastNumber;

    /// <summary>An empty file system.</summary>
    public MemoryFileSystem()
        : this(isReadOnly: false)
    {
    }

    /// <param name="isReadOnly">Whether it stays empty: a directory that only holds what else is mounted in it.</param>
    internal MemoryFileSystem(bool isReadOnly)
    {
        _isReadOnly = isReadOnly;
        _root = new DirectoryNode(++_lastNumber, isReadOnly ? 0x16d : 0x1ed) { Links = 2 };
    }

    internal override bool IsReadOnly => _isReadOnly;

    /// <summary>
    /// Makes a file that is a program, which other programs start by its path as they start any other (<c>posix_spawn</c>, <c>system</c>,
    /// <c>popen</c>), or put in their own place (<c>execve</c>). It runs in the process of the application then, as the one does that has
    /// started it, with the same files, the same network, and what that one gives it. The directories of the path are made where they are not
    /// there yet.
    /// </summary>
    /// <remarks>To read, it is a file without anything to run in it. It is taken away and given another name as any other, and cannot be written.</remarks>
    /// <param name="path">Such as <c>/bin/ls</c>. A program may be put at several paths.</param>
    /// <exception cref="IOException">There is something at the path.</exception>
    public void AddProgram(string path, HostedProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        string[] names = NamesOfPath(path);
        CreateDirectory(string.Join('/', names.SkipLast(1)));
        names = names.Length == 0 ? names : Find(path, isThere: false);
        lock (_lock)
        {
            var errno = FindDirectoryForNew(names, out var directory);
            if (errno == LinuxErrno.None)
            {
                Add(directory, names[^1], new FileNode(++_lastNumber, ModeOfProgram, program));
            }

            Check(Answer(errno), path);
        }
    }

    // ---- What is in it ----

    private abstract class Node(long number, int permissions)
    {
        public long Number { get; } = number;
        public int Permissions { get; set; } = permissions;
        public uint User { get; set; } = AnyUser;
        public uint Group { get; set; } = AnyUser;

        /// <summary>How many names it has, and of a directory how many know it for one: its own, its <c>.</c>, and the <c>..</c> of those in it.</summary>
        public uint Links { get; set; }

        public HostKernel.Time Accessed { get; set; } = Now;
        public HostKernel.Time Modified { get; set; } = Now;
        public HostKernel.Time Changed { get; set; } = Now;

        public abstract int Kind { get; }

        /// <summary>How long it is, and how many blocks of 512 bytes it takes.</summary>
        public abstract (long Size, long Blocks) Size { get; }

        /// <summary>Is told that it has other contents.</summary>
        public void Change() => Modified = Changed = Now;
    }

    private sealed class DirectoryNode(long number, int permissions) : Node(number, permissions)
    {
        public Dictionary<string, Node> Entries { get; } = new(StringComparer.Ordinal);

        public override int Kind => ModeDirectory;

        // (as tmpfs has it)
        public override (long Size, long Blocks) Size => (40 + (20 * Entries.Count), 0);
    }

    private sealed class LinkNode(long number, string target) : Node(number, 0x1ff)
    {
        public string Target { get; } = target;

        public override int Kind => ModeSymbolicLink;

        public override (long Size, long Blocks) Size => (System.Text.Encoding.UTF8.GetByteCount(Target), 0);
    }

    private static HostKernel.Time Now
    {
        get
        {
            var (seconds, ticks) = Math.DivRem((DateTime.UtcNow - DateTime.UnixEpoch).Ticks, TimeSpan.TicksPerSecond);
            return new() { Seconds = seconds, Nanoseconds = (uint)ticks * 100 };
        }
    }

    /// <summary>What is by names, or what is wrong with them. With the lock.</summary>
    private LinuxErrno Find(ReadOnlySpan<string> names, out Node node)
    {
        node = _root;
        foreach (string name in names)
        {
            if (node is not DirectoryNode directory)
            {
                return LinuxErrno.NotDirectory;
            }

            if (!directory.Entries.TryGetValue(name, out var next))
            {
                return IsTooLong(name) ? LinuxErrno.NameTooLong : LinuxErrno.NoEntry;
            }

            node = next;
        }

        return LinuxErrno.None;
    }

    /// <summary>The directory that a name is in or is to be in, which is not the root's own. With the lock.</summary>
    private LinuxErrno FindDirectoryOf(ReadOnlySpan<string> names, out DirectoryNode directory)
    {
        directory = _root;
        if (names.IsEmpty)
        {
            return LinuxErrno.Busy;
        }

        var errno = Find(names[..^1], out var node);
        if (errno != LinuxErrno.None)
        {
            return errno;
        }

        if (node is not DirectoryNode found)
        {
            return LinuxErrno.NotDirectory;
        }

        directory = found;
        return IsTooLong(names[^1]) ? LinuxErrno.NameTooLong : LinuxErrno.None;
    }

    /// <summary>The same for a name that is to be a new one.</summary>
    private LinuxErrno FindDirectoryForNew(ReadOnlySpan<string> names, out DirectoryNode directory)
    {
        directory = _root;
        if (names.IsEmpty)
        {
            return LinuxErrno.Exists;
        }

        var errno = FindDirectoryOf(names, out directory);
        return errno != LinuxErrno.None ? errno
            : directory.Entries.ContainsKey(names[^1]) ? LinuxErrno.Exists
            : _isReadOnly ? LinuxErrno.ReadOnly : LinuxErrno.None;
    }

    private static void Add(DirectoryNode directory, string name, Node node)
    {
        directory.Entries.Add(name, node);
        directory.Change();
        if (node is DirectoryNode)
        {
            directory.Links++;
            node.Links = 2;
        }
        else
        {
            node.Links++;
            node.Changed = Now;
        }
    }

    private static void TakeAway(DirectoryNode directory, string name, Node node)
    {
        directory.Entries.Remove(name);
        directory.Change();
        node.Changed = Now;
        if (node is DirectoryNode)
        {
            directory.Links--;
            node.Links = 0;
            return;
        }

        node.Links--;
        (node as FileNode)?.EndIfUnused();
    }

    private static long Answer(LinuxErrno errno) => -(long)errno;

    // ---- What is asked of it ----

    internal override long GetStatus(ReadOnlySpan<string> names, out HostKernel.FileStatus status)
    {
        lock (_lock)
        {
            var errno = Find(names, out var node);
            status = errno == LinuxErrno.None ? StatusOf(node) : default;
            return Answer(errno);
        }
    }

    private HostKernel.FileStatus StatusOf(Node node)
    {
        var (size, blocks) = node.Size;
        return new()
        {
            DeviceMajor = DeviceMajor,
            DeviceMinor = _device,
            Number = node.Number,
            Mode = (ushort)(node.Kind | node.Permissions),
            Links = node.Links,
            User = node.User,
            Group = node.Group,
            Size = size,
            BlockSize = (uint)ProgramMemory.PageSize,
            Blocks = blocks,
            Accessed = node.Accessed,
            Modified = node.Modified,
            Changed = node.Changed,
        };
    }

    internal override long ReadLink(ReadOnlySpan<string> names, out string target)
    {
        target = "";
        lock (_lock)
        {
            var errno = Find(names, out var node);
            if (errno != LinuxErrno.None || node is not LinkNode link)
            {
                return Answer(errno == LinuxErrno.None ? LinuxErrno.Invalid : errno);
            }

            target = link.Target;
            return 0;
        }
    }

    internal override long List(ReadOnlySpan<string> names, out List<string> entries)
    {
        entries = [];
        lock (_lock)
        {
            var errno = Find(names, out var node);
            if (errno != LinuxErrno.None || node is not DirectoryNode directory)
            {
                return Answer(errno == LinuxErrno.None ? LinuxErrno.NotDirectory : errno);
            }

            entries.AddRange(directory.Entries.Keys);
        }

        entries.Sort(StringComparer.Ordinal);
        return 0;
    }

    internal override HostedProgram? FindProgram(ReadOnlySpan<string> names)
    {
        lock (_lock)
        {
            return Find(names, out var node) == LinuxErrno.None ? (node as FileNode)?.Program : null;
        }
    }

    internal override long Open(ReadOnlySpan<string> names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file)
    {
        file = null;
        lock (_lock)
        {
            var errno = Find(names, out var node);
            if (errno == LinuxErrno.NoEntry && mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate)
            {
                errno = FindDirectoryForNew(names, out var directory);
                if (errno == LinuxErrno.None)
                {
                    var made = new FileNode(++_lastNumber, permissions & ModePermissions);
                    Add(directory, names[^1], made);
                    file = new Opened(this, made);
                }

                return Answer(errno);
            }

            if (errno == LinuxErrno.None)
            {
                errno = mode == FileMode.CreateNew ? LinuxErrno.Exists
                    : node is DirectoryNode ? LinuxErrno.IsDirectory
                    : node is LinkNode ? LinuxErrno.TooManyLinks
                    : _isReadOnly && access != FileAccess.Read ? LinuxErrno.ReadOnly
                    : node is FileNode { Program: not null } && (access != FileAccess.Read || mode is FileMode.Create or FileMode.Truncate) ? LinuxErrno.BusyProgram
                    : LinuxErrno.None;
            }

            if (errno != LinuxErrno.None)
            {
                return Answer(errno);
            }

            file = new Opened(this, (FileNode)node);
        }

        return mode is FileMode.Create or FileMode.Truncate ? file.SetLength(0) : 0;
    }

    internal override long MakeDirectory(ReadOnlySpan<string> names, int permissions)
    {
        lock (_lock)
        {
            var errno = FindDirectoryForNew(names, out var directory);
            if (errno == LinuxErrno.None)
            {
                Add(directory, names[^1], new DirectoryNode(++_lastNumber, permissions & ModePermissions));
            }

            return Answer(errno);
        }
    }

    internal override long MakeSymbolicLink(ReadOnlySpan<string> names, string target)
    {
        lock (_lock)
        {
            var errno = FindDirectoryForNew(names, out var directory);
            if (errno == LinuxErrno.None)
            {
                Add(directory, names[^1], new LinkNode(++_lastNumber, target));
            }

            return Answer(errno);
        }
    }

    internal override long Link(ReadOnlySpan<string> from, ReadOnlySpan<string> to)
    {
        lock (_lock)
        {
            var errno = Find(from, out var node);
            if (errno != LinuxErrno.None)
            {
                return Answer(errno);
            }

            errno = FindDirectoryForNew(to, out var directory);
            if (errno != LinuxErrno.None || node is DirectoryNode)
            {
                return Answer(errno == LinuxErrno.None ? LinuxErrno.NotPermitted : errno);
            }

            Add(directory, to[^1], node);
            return 0;
        }
    }

    internal override long Remove(ReadOnlySpan<string> names, bool isDirectory)
    {
        lock (_lock)
        {
            var errno = FindDirectoryOf(names, out var directory);
            if (errno != LinuxErrno.None)
            {
                return Answer(errno);
            }

            if (!directory.Entries.TryGetValue(names[^1], out var node))
            {
                return Answer(LinuxErrno.NoEntry);
            }

            errno = _isReadOnly ? LinuxErrno.ReadOnly
                : isDirectory && node is not DirectoryNode ? LinuxErrno.NotDirectory
                : !isDirectory && node is DirectoryNode ? LinuxErrno.IsDirectory
                : node is DirectoryNode { Entries.Count: > 0 } ? LinuxErrno.NotEmpty
                : LinuxErrno.None;
            if (errno == LinuxErrno.None)
            {
                TakeAway(directory, names[^1], node);
            }

            return Answer(errno);
        }
    }

    internal override long Rename(ReadOnlySpan<string> from, ReadOnlySpan<string> to, bool replaces)
    {
        lock (_lock)
        {
            var errno = FindDirectoryOf(from, out var source);
            if (errno != LinuxErrno.None || (errno = FindDirectoryOf(to, out var target)) != LinuxErrno.None)
            {
                return Answer(errno);
            }

            if (!source.Entries.TryGetValue(from[^1], out var node))
            {
                return Answer(LinuxErrno.NoEntry);
            }

            var replaced = target.Entries.GetValueOrDefault(to[^1]);
            errno = _isReadOnly ? LinuxErrno.ReadOnly
                : replaced is not null && !replaces ? LinuxErrno.Exists
                : node is DirectoryNode && to.Length > from.Length && to.StartsWith(from) ? LinuxErrno.Invalid
                : from.Length > to.Length && from.StartsWith(to) ? LinuxErrno.NotEmpty
                : replaced is null || replaced == node ? LinuxErrno.None
                : node is DirectoryNode && replaced is not DirectoryNode ? LinuxErrno.NotDirectory
                : node is not DirectoryNode && replaced is DirectoryNode ? LinuxErrno.IsDirectory
                : replaced is DirectoryNode { Entries.Count: > 0 } ? LinuxErrno.NotEmpty
                : LinuxErrno.None;

            // (two names of one file stay as they are, by POSIX)
            if (errno != LinuxErrno.None || replaced == node)
            {
                return Answer(errno);
            }

            if (replaced is not null)
            {
                TakeAway(target, to[^1], replaced);
            }

            source.Entries.Remove(from[^1]);
            target.Entries.Add(to[^1], node);
            if (node is DirectoryNode)
            {
                source.Links--;
                target.Links++;
            }

            source.Change();
            target.Change();
            node.Changed = Now;
            return 0;
        }
    }

    internal override long SetMode(ReadOnlySpan<string> names, int mode) => Change(names, node => SetMode(node, mode));

    internal override long SetOwner(ReadOnlySpan<string> names, uint user, uint group) => Change(names, node => SetOwner(node, user, group));

    internal override long SetTimes(ReadOnlySpan<string> names, HostKernel.NewTime accessed, HostKernel.NewTime modified) =>
        Change(names, node => SetTimes(node, accessed, modified));

    private long Change(ReadOnlySpan<string> names, Action<Node> change)
    {
        lock (_lock)
        {
            var errno = Find(names, out var node);
            if (errno == LinuxErrno.None && !_isReadOnly)
            {
                change(node);
            }

            return Answer(errno == LinuxErrno.None && _isReadOnly ? LinuxErrno.ReadOnly : errno);
        }
    }

    private static void SetMode(Node node, int mode) => (node.Permissions, node.Changed) = (mode & ModePermissions, Now);

    private static void SetOwner(Node node, uint user, uint group) => (node.User, node.Group, node.Changed) =
        (user == AnyUser ? node.User : user, group == AnyUser ? node.Group : group, Now);

    private static void SetTimes(Node node, HostKernel.NewTime accessed, HostKernel.NewTime modified)
    {
        var now = Now;
        (node.Accessed, node.Modified, node.Changed) = (TimeOf(accessed, node.Accessed), TimeOf(modified, node.Modified), now);

        HostKernel.Time TimeOf(HostKernel.NewTime time, HostKernel.Time before) => time.Nanoseconds switch
        {
            HostKernel.NewTime.Now => now,
            HostKernel.NewTime.Unchanged => before,
            _ => new() { Seconds = time.Seconds, Nanoseconds = (uint)time.Nanoseconds },
        };
    }

    /// <summary>There is as much room as the process may yet have of memory, by what .NET knows of that.</summary>
    internal override long GetFileSystem(out HostKernel.FileSystemStatus status)
    {
        const long BlockSize = ProgramMemory.PageSize;
        status = HostKernel.FileSystemStatus.Empty(HostKernel.FileSystemStatus.Memory);
        if (!_isReadOnly)
        {
            var memory = GC.GetGCMemoryInfo();
            status.Blocks = status.Files = (ulong)(memory.TotalAvailableMemoryBytes / BlockSize);
            status.Free = status.Available = status.FreeFiles =
                (ulong)(Math.Max(memory.TotalAvailableMemoryBytes - Math.Max(memory.MemoryLoadBytes, GC.GetTotalMemory(false)), 0) / BlockSize);
        }

        return 0;
    }
}
