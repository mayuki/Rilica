using System.Buffers.Binary;
using System.Text;
using Rilica.Runtime;

namespace Rilica.Wasi;

// The descriptors: the standard streams, the directories the host opened for the program, and what the program
// opened under them.
public sealed partial class WasiHost
{
    private const byte TypeUnknown = 0, TypeCharacterDevice = 2, TypeDirectory = 3, TypeRegularFile = 4, TypeSymbolicLink = 7;
    private const int OpenCreate = 1, OpenDirectory = 2, OpenExclusive = 4, OpenTruncate = 8;
    private const int FlagAppend = 1;
    private const long RightRead = 1 << 1, RightSeek = 1 << 2, RightTell = 1 << 5, RightWrite = 1 << 6;
    private const int SetAccessTime = 1, SetAccessTimeNow = 2, SetModificationTime = 4, SetModificationTimeNow = 8;
    private const int DirectoryEntrySize = 24, FileStatSize = 64;

    private readonly List<Descriptor?> _descriptors;

    private abstract class Descriptor : IDisposable
    {
        public virtual void Dispose()
        {
        }
    }

    /// <summary>A standard stream: bytes one after the other, with no place in them to go to.</summary>
    private sealed class StreamDescriptor(Stream stream, bool isTerminal) : Descriptor
    {
        public Stream Stream { get; } = stream;
        public bool IsTerminal { get; } = isTerminal;
    }

    private sealed class FileDescriptor(FileStream stream) : Descriptor
    {
        public FileStream Stream { get; } = stream;
        public bool Append { get; set; }

        public override void Dispose() => Stream.Dispose();
    }

    /// <summary>
    /// A directory: the host's directory that was opened for the program (<paramref name="root"/>), and the names
    /// from there down to this one. A path of the program's is resolved against the names, so that it stays under
    /// the root.
    /// </summary>
    private sealed class DirectoryDescriptor(string root, string[] parts, bool isReadOnly, string? preopenedAs) : Descriptor
    {
        public string Root { get; } = root;
        public string[] Parts { get; } = parts;
        public bool IsReadOnly { get; } = isReadOnly;

        /// <summary>The name the program knows a directory the host opened for it by, or null for one it opened itself.</summary>
        public string? PreopenedAs { get; } = preopenedAs;

        public string HostPath => HostPathOf(Root, Parts);

        /// <summary>The entries as they were when the program began to read them: a place among them is a number.</summary>
        public List<(string Name, byte Type)>? Entries { get; set; }
    }

    private static string HostPathOf(string root, IReadOnlyList<string> parts) =>
        parts.Count == 0 ? root : Path.Join(root, string.Join(Path.DirectorySeparatorChar, parts));

    /// <summary>
    /// Opens a directory of the host for the program under a name (<c>/</c>, <c>.</c>, <c>/data</c>): the program's
    /// C library finds a file by the longest such name its path begins with.
    /// </summary>
    public void Preopen(string name, string hostDirectory, bool isReadOnly = false)
    {
        string root = Path.GetFullPath(hostDirectory);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"The directory '{hostDirectory}' to open for the program as '{name}' does not exist.");
        }

        // (never at the number of a standard stream that is closed: the program looks for these from 3 on)
        _descriptors.Add(new DirectoryDescriptor(root, [], isReadOnly, name));
    }

    private Descriptor? Get(int descriptor) => (uint)descriptor < (uint)_descriptors.Count ? _descriptors[descriptor] : null;

    private int Allocate(Descriptor descriptor)
    {
        int free = _descriptors.IndexOf(null);
        if (free < 0)
        {
            _descriptors.Add(descriptor);
            return _descriptors.Count - 1;
        }

        _descriptors[free] = descriptor;
        return free;
    }

    // ---- Paths ----

    /// <summary>
    /// The host's path of a path the program gives relative to a directory it has open. The path is followed name
    /// by name, and one that would leave the directory the host opened is refused.
    /// </summary>
    private WasiErrno Resolve(int directory, int path, int pathLength, out DirectoryDescriptor root, out string[] parts)
    {
        root = null!;
        parts = [];
        switch (Get(directory))
        {
            case null:
                return WasiErrno.BadDescriptor;
            case DirectoryDescriptor found:
                root = found;
                break;
            default:
                return WasiErrno.NotDirectory;
        }

        string text = ReadString(path, pathLength);
        if (text.StartsWith('/') || text.Contains('\0'))
        {
            return WasiErrno.NotCapable;
        }

        var names = new List<string>(root.Parts);
        foreach (string name in text.Split('/'))
        {
            switch (name)
            {
                case "" or ".":
                    break;

                case "..":
                    if (names.Count == 0)
                    {
                        return WasiErrno.NotCapable;
                    }

                    names.RemoveAt(names.Count - 1);
                    break;

                default:
                    // (a name is one name on the host too: no separator of the host's that the program's path has not)
                    if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar) || (OperatingSystem.IsWindows() && name.Contains(':')))
                    {
                        return WasiErrno.Invalid;
                    }

                    names.Add(name);
                    break;
            }
        }

        parts = [.. names];
        return WasiErrno.Success;
    }

    private WasiErrno Resolve(int directory, int path, int pathLength, out string hostPath, out bool isReadOnly)
    {
        var errno = Resolve(directory, path, pathLength, out var root, out string[] parts);
        hostPath = errno == WasiErrno.Success ? HostPathOf(root.Root, parts) : "";
        isReadOnly = errno == WasiErrno.Success && root.IsReadOnly;
        return errno;
    }

    internal WasiErrno PathOpen(int directory, int path, int pathLength, int openFlags, long rights, int descriptorFlags, int opened)
    {
        var errno = Resolve(directory, path, pathLength, out var root, out string[] parts);
        if (errno != WasiErrno.Success)
        {
            return errno;
        }

        string hostPath = HostPathOf(root.Root, parts);
        bool create = (openFlags & OpenCreate) != 0, exclusive = (openFlags & OpenExclusive) != 0, truncate = (openFlags & OpenTruncate) != 0;
        bool write = (rights & RightWrite) != 0, read = (rights & RightRead) != 0 || !write;
        if (Directory.Exists(hostPath))
        {
            if (create && exclusive)
            {
                return WasiErrno.Exists;
            }

            if (write && (openFlags & OpenDirectory) == 0)
            {
                return WasiErrno.IsDirectory;
            }

            WriteInt32(opened, Allocate(new DirectoryDescriptor(root.Root, parts, root.IsReadOnly, preopenedAs: null)));
            return WasiErrno.Success;
        }

        bool exists = File.Exists(hostPath);
        if ((openFlags & OpenDirectory) != 0)
        {
            return exists ? WasiErrno.NotDirectory : WasiErrno.NoEntry;
        }

        if (!exists && !create)
        {
            return WasiErrno.NoEntry;
        }

        if (exists && create && exclusive)
        {
            return WasiErrno.Exists;
        }

        if (root.IsReadOnly && (write || truncate || !exists))
        {
            return WasiErrno.ReadOnly;
        }

        var mode = (create, exclusive, truncate) switch
        {
            (true, true, _) => FileMode.CreateNew,
            (true, false, true) => FileMode.Create,
            (true, false, false) => FileMode.OpenOrCreate,
            (false, _, true) => FileMode.Truncate,
            _ => FileMode.Open,
        };

        // (a file is made or emptied through an access that writes, whatever the program then does with it)
        var access = write || mode is not (FileMode.Open or FileMode.OpenOrCreate)
            ? (read ? FileAccess.ReadWrite : FileAccess.Write)
            : FileAccess.Read;

        // Not buffered: a read or a write at a place of its own (pread, pwrite) goes past the stream to the file
        var stream = new FileStream(
            hostPath, new FileStreamOptions { Mode = mode, Access = access, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0 });
        WriteInt32(opened, Allocate(new FileDescriptor(stream) { Append = (descriptorFlags & FlagAppend) != 0 }));
        return WasiErrno.Success;
    }

    // ---- Reading and writing ----

    private Span<byte> Vector(int vectors, int index) => Bytes(ReadInt32(vectors + index * 8), ReadInt32(vectors + index * 8 + 4));

    internal WasiErrno FdRead(int descriptor, int vectors, int count, int read)
    {
        Stream stream;
        switch (Get(descriptor))
        {
            case StreamDescriptor standard:
                stream = standard.Stream;
                break;
            case FileDescriptor file:
                stream = file.Stream;
                break;
            case DirectoryDescriptor:
                return WasiErrno.IsDirectory;
            default:
                return WasiErrno.BadDescriptor;
        }

        if (!stream.CanRead)
        {
            return WasiErrno.BadDescriptor;
        }

        int total = 0;
        for (int i = 0; i < count; i++)
        {
            var buffer = Vector(vectors, i);
            int got = stream.Read(buffer);
            total += got;
            if (got < buffer.Length)
            {
                break;
            }
        }

        WriteInt32(read, total);
        return WasiErrno.Success;
    }

    internal WasiErrno FdWrite(int descriptor, int vectors, int count, int written)
    {
        Stream stream;
        switch (Get(descriptor))
        {
            case StreamDescriptor standard:
                stream = standard.Stream;
                break;
            case FileDescriptor file:
                stream = file.Stream;
                if (file.Append)
                {
                    stream.Seek(0, SeekOrigin.End);
                }

                break;
            case DirectoryDescriptor:
                return WasiErrno.IsDirectory;
            default:
                return WasiErrno.BadDescriptor;
        }

        if (!stream.CanWrite)
        {
            return WasiErrno.BadDescriptor;
        }

        int total = 0;
        for (int i = 0; i < count; i++)
        {
            var buffer = Vector(vectors, i);
            stream.Write(buffer);
            total += buffer.Length;
        }

        if (stream is not FileStream)
        {
            // What the program says is seen when it says it: its C library has done the buffering
            stream.Flush();
        }

        WriteInt32(written, total);
        return WasiErrno.Success;
    }

    internal WasiErrno FdPread(int descriptor, int vectors, int count, long offset, int read)
    {
        if (Get(descriptor) is not FileDescriptor file)
        {
            return Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.NotSeekable;
        }

        int total = 0;
        for (int i = 0; i < count; i++)
        {
            var buffer = Vector(vectors, i);
            int got = RandomAccess.Read(file.Stream.SafeFileHandle, buffer, offset + total);
            total += got;
            if (got < buffer.Length)
            {
                break;
            }
        }

        WriteInt32(read, total);
        return WasiErrno.Success;
    }

    internal WasiErrno FdPwrite(int descriptor, int vectors, int count, long offset, int written)
    {
        if (Get(descriptor) is not FileDescriptor file)
        {
            return Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.NotSeekable;
        }

        int total = 0;
        for (int i = 0; i < count; i++)
        {
            var buffer = Vector(vectors, i);
            RandomAccess.Write(file.Stream.SafeFileHandle, buffer, offset + total);
            total += buffer.Length;
        }

        WriteInt32(written, total);
        return WasiErrno.Success;
    }

    internal WasiErrno FdSeek(int descriptor, long offset, int whence, int position)
    {
        if (Get(descriptor) is not FileDescriptor file)
        {
            return Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.NotSeekable;
        }

        if ((uint)whence > 2)
        {
            return WasiErrno.Invalid;
        }

        long from = whence switch
        {
            0 => 0,
            1 => file.Stream.Position,
            _ => file.Stream.Length,
        };
        if (offset < -from)
        {
            return WasiErrno.Invalid;
        }

        WriteInt64(position, file.Stream.Seek(from + offset, SeekOrigin.Begin));
        return WasiErrno.Success;
    }

    internal WasiErrno FdTell(int descriptor, int position)
    {
        if (Get(descriptor) is not FileDescriptor file)
        {
            return Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.NotSeekable;
        }

        WriteInt64(position, file.Stream.Position);
        return WasiErrno.Success;
    }

    internal WasiErrno FdClose(int descriptor)
    {
        if (Get(descriptor) is not { } open)
        {
            return WasiErrno.BadDescriptor;
        }

        _descriptors[descriptor] = null;
        open.Dispose();
        return WasiErrno.Success;
    }

    internal WasiErrno FdRenumber(int from, int to)
    {
        if (Get(from) is not { } moved || Get(to) is not { } replaced)
        {
            return WasiErrno.BadDescriptor;
        }

        if (from != to)
        {
            _descriptors[to] = moved;
            _descriptors[from] = null;
            replaced.Dispose();
        }

        return WasiErrno.Success;
    }

    internal WasiErrno FdSync(int descriptor)
    {
        switch (Get(descriptor))
        {
            case null:
                return WasiErrno.BadDescriptor;
            case FileDescriptor file:
                file.Stream.Flush(flushToDisk: true);
                break;
            case StreamDescriptor standard:
                standard.Stream.Flush();
                break;
        }

        return WasiErrno.Success;
    }

    /// <summary>What is said of how a file will be read changes nothing here.</summary>
    internal WasiErrno FdAdvise(int descriptor) => Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.Success;

    internal WasiErrno FdAllocate(int descriptor, long offset, long length)
    {
        if (Get(descriptor) is not FileDescriptor file)
        {
            return WasiErrno.BadDescriptor;
        }

        if (offset < 0 || length < 0)
        {
            return WasiErrno.Invalid;
        }

        if (offset + length > file.Stream.Length)
        {
            file.Stream.SetLength(offset + length);
        }

        return WasiErrno.Success;
    }

    // ---- What a descriptor is ----

    internal WasiErrno FdFdstatGet(int descriptor, int buffer)
    {
        byte type;
        long rights = -1;
        int flags = 0;
        switch (Get(descriptor))
        {
            case StreamDescriptor standard:
                // A C library takes for a terminal a character device that has no place to seek to
                type = standard.IsTerminal ? TypeCharacterDevice : TypeUnknown;
                rights = ~(RightSeek | RightTell);
                break;
            case FileDescriptor file:
                type = TypeRegularFile;
                flags = file.Append ? FlagAppend : 0;
                break;
            case DirectoryDescriptor:
                type = TypeDirectory;
                break;
            default:
                return WasiErrno.BadDescriptor;
        }

        var stat = Bytes(buffer, 24);
        stat.Clear();
        stat[0] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(stat[2..], (ushort)flags);
        BinaryPrimitives.WriteInt64LittleEndian(stat[8..], rights);
        BinaryPrimitives.WriteInt64LittleEndian(stat[16..], rights);
        return WasiErrno.Success;
    }

    internal WasiErrno FdFdstatSetFlags(int descriptor, int flags)
    {
        switch (Get(descriptor))
        {
            case null:
                return WasiErrno.BadDescriptor;
            case FileDescriptor file:
                file.Append = (flags & FlagAppend) != 0;
                break;
        }

        return WasiErrno.Success;
    }

    /// <summary>A program gives up rights of a descriptor; this host keeps none for it, so there is nothing to give up.</summary>
    internal WasiErrno FdFdstatSetRights(int descriptor) => Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.Success;

    internal WasiErrno FdPrestatGet(int descriptor, int buffer)
    {
        if (Get(descriptor) is not DirectoryDescriptor { PreopenedAs: { } name })
        {
            return WasiErrno.BadDescriptor;
        }

        // The kind (0: a directory), and the length of its name
        WriteInt32(buffer, 0);
        WriteInt32(buffer + 4, Encoding.UTF8.GetByteCount(name));
        return WasiErrno.Success;
    }

    internal WasiErrno FdPrestatDirName(int descriptor, int path, int pathLength)
    {
        if (Get(descriptor) is not DirectoryDescriptor { PreopenedAs: { } name })
        {
            return WasiErrno.BadDescriptor;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > pathLength)
        {
            return WasiErrno.NameTooLong;
        }

        bytes.CopyTo(Bytes(path, bytes.Length));
        return WasiErrno.Success;
    }

    // ---- What a file is ----

    private static long Nanoseconds(DateTime utc) => (utc - DateTime.UnixEpoch).Ticks * 100;

    /// <summary>A number for a file that two paths of one file share and two files do not, as far as a path tells.</summary>
    private static long FileNumber(string hostPath)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in hostPath)
        {
            hash = (hash ^ c) * 1099511628211;
        }

        return (long)hash;
    }

    private void WriteFileStat(int buffer, byte type, long number, long size, DateTime accessed, DateTime modified, DateTime changed)
    {
        var stat = Bytes(buffer, FileStatSize);
        stat.Clear();
        BinaryPrimitives.WriteInt64LittleEndian(stat[8..], number);
        stat[16] = type;
        BinaryPrimitives.WriteInt64LittleEndian(stat[24..], 1);
        BinaryPrimitives.WriteInt64LittleEndian(stat[32..], size);
        BinaryPrimitives.WriteInt64LittleEndian(stat[40..], Nanoseconds(accessed));
        BinaryPrimitives.WriteInt64LittleEndian(stat[48..], Nanoseconds(modified));
        BinaryPrimitives.WriteInt64LittleEndian(stat[56..], Nanoseconds(changed));
    }

    private WasiErrno WriteFileStat(int buffer, string hostPath)
    {
        FileSystemInfo info = Directory.Exists(hostPath) ? new DirectoryInfo(hostPath) : new FileInfo(hostPath);
        if (!info.Exists)
        {
            return WasiErrno.NoEntry;
        }

        WriteFileStat(
            buffer,
            info is DirectoryInfo ? TypeDirectory : TypeRegularFile,
            FileNumber(info.FullName),
            info is FileInfo file ? file.Length : 0,
            info.LastAccessTimeUtc,
            info.LastWriteTimeUtc,
            info.LastWriteTimeUtc);
        return WasiErrno.Success;
    }

    internal WasiErrno FdFilestatGet(int descriptor, int buffer)
    {
        switch (Get(descriptor))
        {
            case StreamDescriptor standard:
                WriteFileStat(buffer, standard.IsTerminal ? TypeCharacterDevice : TypeUnknown, descriptor, 0, DateTime.UnixEpoch, DateTime.UnixEpoch, DateTime.UnixEpoch);
                return WasiErrno.Success;
            case FileDescriptor file:
                return WriteFileStat(buffer, file.Stream.Name);
            case DirectoryDescriptor directory:
                return WriteFileStat(buffer, directory.HostPath);
            default:
                return WasiErrno.BadDescriptor;
        }
    }

    internal WasiErrno PathFilestatGet(int directory, int path, int pathLength, int buffer)
    {
        var errno = Resolve(directory, path, pathLength, out string hostPath, out _);
        return errno != WasiErrno.Success ? errno : WriteFileStat(buffer, hostPath);
    }

    internal WasiErrno FdFilestatSetSize(int descriptor, long size)
    {
        if (Get(descriptor) is not FileDescriptor file)
        {
            return WasiErrno.BadDescriptor;
        }

        if (size < 0)
        {
            return WasiErrno.Invalid;
        }

        file.Stream.SetLength(size);
        return WasiErrno.Success;
    }

    private WasiErrno SetTimes(string hostPath, long accessed, long modified, int flags)
    {
        bool isDirectory = Directory.Exists(hostPath);
        if (!isDirectory && !File.Exists(hostPath))
        {
            return WasiErrno.NoEntry;
        }

        DateTime? Time(long nanoseconds, int at, int now) =>
            (flags & now) != 0 ? _time.GetUtcNow().UtcDateTime
            : (flags & at) != 0 ? DateTime.UnixEpoch.AddTicks(nanoseconds / 100)
            : null;

        if (Time(accessed, SetAccessTime, SetAccessTimeNow) is { } access)
        {
            if (isDirectory)
            {
                Directory.SetLastAccessTimeUtc(hostPath, access);
            }
            else
            {
                File.SetLastAccessTimeUtc(hostPath, access);
            }
        }

        if (Time(modified, SetModificationTime, SetModificationTimeNow) is { } write)
        {
            if (isDirectory)
            {
                Directory.SetLastWriteTimeUtc(hostPath, write);
            }
            else
            {
                File.SetLastWriteTimeUtc(hostPath, write);
            }
        }

        return WasiErrno.Success;
    }

    internal WasiErrno FdFilestatSetTimes(int descriptor, long accessed, long modified, int flags) => Get(descriptor) switch
    {
        FileDescriptor file => SetTimes(file.Stream.Name, accessed, modified, flags),
        DirectoryDescriptor { IsReadOnly: true } => WasiErrno.ReadOnly,
        DirectoryDescriptor directory => SetTimes(directory.HostPath, accessed, modified, flags),
        null => WasiErrno.BadDescriptor,
        _ => WasiErrno.Invalid,
    };

    internal WasiErrno PathFilestatSetTimes(int directory, int path, int pathLength, long accessed, long modified, int flags)
    {
        var errno = Resolve(directory, path, pathLength, out string hostPath, out bool isReadOnly);
        return errno != WasiErrno.Success ? errno : isReadOnly ? WasiErrno.ReadOnly : SetTimes(hostPath, accessed, modified, flags);
    }

    // ---- Directories ----

    internal WasiErrno FdReaddir(int descriptor, int buffer, int bufferLength, long cookie, int used)
    {
        if (Get(descriptor) is not DirectoryDescriptor directory)
        {
            return Get(descriptor) is null ? WasiErrno.BadDescriptor : WasiErrno.NotDirectory;
        }

        if (cookie == 0 || directory.Entries is null)
        {
            // In an order that is the same wherever the program runs
            var entries = new List<(string, byte)> { (".", TypeDirectory), ("..", TypeDirectory) };
            foreach (var info in new DirectoryInfo(directory.HostPath).EnumerateFileSystemInfos().OrderBy(static i => i.Name, StringComparer.Ordinal))
            {
                entries.Add((info.Name, info.LinkTarget is not null ? TypeSymbolicLink : info is DirectoryInfo ? TypeDirectory : TypeRegularFile));
            }

            directory.Entries = entries;
        }

        // Entry after entry, the last one cut off where the buffer ends: a buffer that is full says there is more
        var output = Bytes(buffer, bufferLength);
        int written = 0;
        for (long i = Math.Max(cookie, 0); i < directory.Entries.Count && written < output.Length; i++)
        {
            var (name, type) = directory.Entries[(int)i];
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            byte[] entry = new byte[DirectoryEntrySize + nameBytes.Length];
            BinaryPrimitives.WriteInt64LittleEndian(entry, i + 1);
            BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(8), FileNumber(Path.Join(directory.HostPath, name)));
            BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(16), nameBytes.Length);
            entry[20] = type;
            nameBytes.CopyTo(entry, DirectoryEntrySize);

            int length = Math.Min(entry.Length, output.Length - written);
            entry.AsSpan(0, length).CopyTo(output[written..]);
            written += length;
        }

        WriteInt32(used, written);
        return WasiErrno.Success;
    }

    internal WasiErrno PathCreateDirectory(int directory, int path, int pathLength)
    {
        var errno = Resolve(directory, path, pathLength, out string hostPath, out bool isReadOnly);
        if (errno != WasiErrno.Success)
        {
            return errno;
        }

        if (Directory.Exists(hostPath) || File.Exists(hostPath))
        {
            return WasiErrno.Exists;
        }

        if (isReadOnly)
        {
            return WasiErrno.ReadOnly;
        }

        if (!Directory.Exists(Path.GetDirectoryName(hostPath)))
        {
            return WasiErrno.NoEntry;
        }

        Directory.CreateDirectory(hostPath);
        return WasiErrno.Success;
    }

    internal WasiErrno PathRemoveDirectory(int directory, int path, int pathLength)
    {
        var errno = Resolve(directory, path, pathLength, out var root, out string[] parts);
        if (errno != WasiErrno.Success)
        {
            return errno;
        }

        string hostPath = HostPathOf(root.Root, parts);
        if (!Directory.Exists(hostPath))
        {
            return File.Exists(hostPath) ? WasiErrno.NotDirectory : WasiErrno.NoEntry;
        }

        if (root.IsReadOnly)
        {
            return WasiErrno.ReadOnly;
        }

        // (the directory the host opened is not the program's to remove)
        if (parts.Length == 0)
        {
            return WasiErrno.Busy;
        }

        if (Directory.EnumerateFileSystemEntries(hostPath).Any())
        {
            return WasiErrno.NotEmpty;
        }

        Directory.Delete(hostPath);
        return WasiErrno.Success;
    }

    internal WasiErrno PathUnlinkFile(int directory, int path, int pathLength)
    {
        var errno = Resolve(directory, path, pathLength, out string hostPath, out bool isReadOnly);
        if (errno != WasiErrno.Success)
        {
            return errno;
        }

        if (Directory.Exists(hostPath))
        {
            return WasiErrno.IsDirectory;
        }

        if (!File.Exists(hostPath))
        {
            return WasiErrno.NoEntry;
        }

        if (isReadOnly)
        {
            return WasiErrno.ReadOnly;
        }

        File.Delete(hostPath);
        return WasiErrno.Success;
    }

    internal WasiErrno PathRename(int directory, int path, int pathLength, int newDirectory, int newPath, int newPathLength)
    {
        var errno = Resolve(directory, path, pathLength, out string from, out bool fromReadOnly);
        if (errno == WasiErrno.Success)
        {
            errno = Resolve(newDirectory, newPath, newPathLength, out string to, out bool toReadOnly);
            if (errno != WasiErrno.Success)
            {
                return errno;
            }

            if (fromReadOnly || toReadOnly)
            {
                return WasiErrno.ReadOnly;
            }

            if (Directory.Exists(from))
            {
                // (the numbers are those of Linux and of macOS, where two of them differ)
                return HostDirectory.Rename(from, to) switch
                {
                    0 => WasiErrno.Success,
                    1 => WasiErrno.NotPermitted,
                    2 => WasiErrno.NoEntry,
                    13 => WasiErrno.Access,
                    16 => WasiErrno.Busy,
                    17 or 39 or 66 => WasiErrno.NotEmpty,
                    18 => WasiErrno.OtherDevice,
                    20 => WasiErrno.NotDirectory,
                    21 => WasiErrno.IsDirectory,
                    22 => WasiErrno.Invalid,
                    28 => WasiErrno.NoSpace,
                    30 => WasiErrno.ReadOnly,
                    36 or 63 => WasiErrno.NameTooLong,
                    _ => WasiErrno.IO,
                };
            }

            if (!File.Exists(from))
            {
                return WasiErrno.NoEntry;
            }

            if (Directory.Exists(to))
            {
                return WasiErrno.IsDirectory;
            }

            File.Move(from, to, overwrite: true);
        }

        return errno;
    }

    internal WasiErrno PathReadlink(int directory, int path, int pathLength, int buffer, int bufferLength, int used)
    {
        var errno = Resolve(directory, path, pathLength, out string hostPath, out _);
        if (errno != WasiErrno.Success)
        {
            return errno;
        }

        FileSystemInfo info = Directory.Exists(hostPath) ? new DirectoryInfo(hostPath) : new FileInfo(hostPath);
        if (!info.Exists)
        {
            return WasiErrno.NoEntry;
        }

        if (info.LinkTarget is not { } target)
        {
            return WasiErrno.Invalid;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(target);
        int length = Math.Min(bytes.Length, bufferLength);
        bytes.AsSpan(0, length).CopyTo(Bytes(buffer, length));
        WriteInt32(used, length);
        return WasiErrno.Success;
    }
}
