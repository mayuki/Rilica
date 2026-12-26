using System.Buffers.Binary;
using System.Text;

namespace Rilica.LinuxSyscalls;

// The descriptors: the standard streams, and the files and directories the program opened under its root.
public sealed partial class LinuxSyscallHost
{
    private const int CurrentDirectoryDescriptor = -100;
    private const long OpenAccessMode = 3, OpenWriteOnly = 1, OpenReadWrite = 2, OpenCreate = 0x40, OpenExclusive = 0x80,
        OpenTruncate = 0x200, OpenAppend = 0x400, OpenDirectory = 0x4000;

    private const int ModeFifo = 0x1000, ModeCharacterDevice = 0x2000, ModeDirectory = 0x4000, ModeRegularFile = 0x8000;
    private const byte EntryDirectory = 4, EntryRegularFile = 8, EntrySymbolicLink = 10;
    private const int StatSize = 128;
    private const long AtRemoveDirectory = 0x200, AtEmptyPath = 0x1000, RenameNoReplace = 1;

    /// <summary>The most that one call reads or writes, as Linux has it.</summary>
    private const long MaximumTransfer = 0x7ffff000;

    private readonly List<Descriptor?> _descriptors;

    /// <summary>The names from the root down to the program's current directory.</summary>
    private string[] _currentDirectory = [];
    private string? _root;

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

    private sealed class DirectoryDescriptor(string[] parts) : Descriptor
    {
        /// <summary>The names from the root down to this directory.</summary>
        public string[] Parts { get; } = parts;

        /// <summary>The entries as they were when the program began to read them: a place among them is a number.</summary>
        public List<(string Name, byte Type)>? Entries { get; set; }
        public long Position { get; set; }
    }

    /// <summary>
    /// The host's directory that is the program's <c>/</c>, or null for a program that has no files. The program
    /// starts in it, unless <see cref="CurrentDirectory"/> says otherwise.
    /// </summary>
    public string? RootDirectory
    {
        get => _root;
        set
        {
            if (value is not null && !Directory.Exists(value))
            {
                throw new DirectoryNotFoundException($"The directory '{value}' to be the program's root does not exist.");
            }

            _root = value is null ? null : Path.GetFullPath(value);
        }
    }

    /// <summary>The program's current directory, as a path of the program's own (<c>/home</c>).</summary>
    public string CurrentDirectory
    {
        get => "/" + string.Join('/', _currentDirectory);
        set => _currentDirectory = Follow([], value, out string[] parts) == LinuxErrno.None && Directory.Exists(HostPathOf(parts))
            ? parts
            : throw new DirectoryNotFoundException($"The program's directory '{value}' does not exist under its root.");
    }

    private Descriptor? Get(long descriptor) => (ulong)descriptor < (ulong)_descriptors.Count ? _descriptors[(int)descriptor] : null;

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

    private string HostPathOf(string[] parts) => parts.Length == 0 ? _root! : Path.Join(_root, string.Join(Path.DirectorySeparatorChar, parts));

    /// <summary>
    /// Follows a path name by name from a directory of the program's. One that would leave the root is refused, also
    /// where Linux would stay at the root (<c>/..</c>).
    /// </summary>
    private LinuxErrno Follow(string[] from, string path, out string[] parts)
    {
        parts = [];
        if (path.Length == 0 || _root is null)
        {
            return LinuxErrno.NoEntry;
        }

        List<string> names = path[0] == '/' ? [] : [.. from];
        foreach (string name in path.Split('/'))
        {
            switch (name)
            {
                case "" or ".":
                    break;

                case "..":
                    if (names.Count == 0)
                    {
                        return LinuxErrno.Access;
                    }

                    names.RemoveAt(names.Count - 1);
                    break;

                default:
                    // (a name is one name on the host too: no separator of the host's that the program's path has not)
                    if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar) || (OperatingSystem.IsWindows() && name.Contains(':')))
                    {
                        return LinuxErrno.Invalid;
                    }

                    names.Add(name);
                    break;
            }
        }

        parts = [.. names];
        return LinuxErrno.None;
    }

    /// <summary>The host's path of a path the program gives with a directory's descriptor, or <c>AT_FDCWD</c>.</summary>
    private LinuxErrno Resolve(long directory, long path, out string[] parts, out string hostPath)
    {
        string text = _memory.ReadCString(path, 4097);
        string[] from = _currentDirectory;
        parts = [];
        hostPath = "";
        if (text.Length > 4095)
        {
            return LinuxErrno.NameTooLong;
        }

        if ((int)directory != CurrentDirectoryDescriptor && !text.StartsWith('/'))
        {
            switch (Get((int)directory))
            {
                case null:
                    return LinuxErrno.BadDescriptor;
                case DirectoryDescriptor found:
                    from = found.Parts;
                    break;
                default:
                    return LinuxErrno.NotDirectory;
            }
        }

        var errno = Follow(from, text, out parts);
        if (errno == LinuxErrno.None)
        {
            hostPath = HostPathOf(parts);
        }

        return errno;
    }

    private long Open(long directory, long path, long flags, long permissions)
    {
        var errno = Resolve(directory, path, out string[] parts, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        bool create = (flags & OpenCreate) != 0, exclusive = (flags & OpenExclusive) != 0, truncate = (flags & OpenTruncate) != 0;
        if ((flags & OpenAccessMode) == OpenAccessMode)
        {
            return Error(LinuxErrno.Invalid);
        }

        bool write = (flags & OpenAccessMode) != 0, read = (flags & OpenAccessMode) != OpenWriteOnly;
        if (Directory.Exists(hostPath))
        {
            return create && exclusive ? Error(LinuxErrno.Exists)
                : write || create || truncate ? Error(LinuxErrno.IsDirectory)
                : Allocate(new DirectoryDescriptor(parts));
        }

        bool exists = File.Exists(hostPath);
        if ((flags & OpenDirectory) != 0)
        {
            return Error(exists ? LinuxErrno.NotDirectory : LinuxErrno.NoEntry);
        }

        if (!exists && !create)
        {
            return Error(MissingEntry(hostPath));
        }

        if (exists && create && exclusive)
        {
            return Error(LinuxErrno.Exists);
        }

        // Whether the file is made is decided where it is opened: another process may have made it, or taken it away,
        // since it was looked for.
        var mode = (create, exclusive, truncate) switch
        {
            (true, true, _) => FileMode.CreateNew,
            (true, false, true) => FileMode.Create,
            (true, false, false) => FileMode.OpenOrCreate,
            (false, _, true) => FileMode.Truncate,
            (false, _, false) => FileMode.Open,
        };

        // Not buffered: a read or a write at a place of its own (pread, pwrite) goes past the stream to the file.
        // (.NET wants an access that writes to empty a file, or to make one that must not be there yet, whatever the
        // program then does with it)
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = write || truncate || mode == FileMode.CreateNew ? (read ? FileAccess.ReadWrite : FileAccess.Write) : FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
        };
        if (create && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = (UnixFileMode)(permissions & 0x1ff);
        }

        return Allocate(new FileDescriptor(new FileStream(hostPath, options)) { Append = (flags & OpenAppend) != 0 });
    }

    /// <summary>Why there is nothing at a path: a name of it that is a file has nothing under it.</summary>
    private static LinuxErrno MissingEntry(string hostPath) =>
        File.Exists(Path.GetDirectoryName(hostPath)) ? LinuxErrno.NotDirectory : LinuxErrno.NoEntry;

    private long Close(long descriptor)
    {
        if (Get(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        _descriptors[(int)descriptor] = null;
        if (open is StreamDescriptor standard && standard.Stream.CanWrite)
        {
            // The stream is the host's: it stays open
            standard.Stream.Flush();
        }

        open.Dispose();
        return 0;
    }

    // ---- Reading and writing ----

    /// <summary>
    /// Reads or writes the buffers of a call one after the other: at the place of the descriptor, or, where
    /// <paramref name="at"/> is no less than 0, at a place of the call's own.
    /// </summary>
    private long Transfer(long descriptor, ReadOnlySpan<(long Address, long Length)> buffers, long? at, bool write)
    {
        if (at < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        Stream stream;
        switch (Get(descriptor))
        {
            case StreamDescriptor standard when at is null:
                stream = standard.Stream;
                break;
            case StreamDescriptor:
                return Error(LinuxErrno.NotSeekable);
            case FileDescriptor file:
                stream = file.Stream;
                if (write && at is null && file.Append)
                {
                    stream.Seek(0, SeekOrigin.End);
                }

                break;
            case DirectoryDescriptor:
                return Error(write ? LinuxErrno.BadDescriptor : LinuxErrno.IsDirectory);
            default:
                return Error(LinuxErrno.BadDescriptor);
        }

        if (write ? !stream.CanWrite : !stream.CanRead)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        long total = 0;
        foreach (var (address, length) in buffers)
        {
            if (length < 0)
            {
                return Error(LinuxErrno.Invalid);
            }

            var buffer = _memory.GetSpan(address, (int)Math.Min(length, MaximumTransfer - total));
            int done = buffer.Length;
            if (at is { } place)
            {
                var handle = ((FileStream)stream).SafeFileHandle;
                if (write)
                {
                    RandomAccess.Write(handle, buffer, place + total);
                }
                else
                {
                    done = RandomAccess.Read(handle, buffer, place + total);
                }
            }
            else if (write)
            {
                stream.Write(buffer);
            }
            else if (buffer.Length > 0)
            {
                done = stream.Read(buffer);
            }

            total += done;
            if (done < length)
            {
                break;
            }
        }

        if (write && stream is not FileStream)
        {
            // What the program says is seen when it says it: its C library has done the buffering
            stream.Flush();
        }

        return total;
    }

    private long TransferVector(long descriptor, long vectors, long count, bool write)
    {
        if (count is < 0 or > 1024)
        {
            return Error(LinuxErrno.Invalid);
        }

        var buffers = new (long, long)[count];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = (_memory.ReadInt64(vectors + i * 16), _memory.ReadInt64(vectors + i * 16 + 8));
        }

        return Transfer(descriptor, buffers, null, write);
    }

    private long Seek(long descriptor, long offset, long whence)
    {
        long position, length;
        switch (Get(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor:
                return Error(LinuxErrno.NotSeekable);
            case FileDescriptor file:
                (position, length) = (file.Stream.Position, file.Stream.Length);
                break;
            case DirectoryDescriptor directory:
                (position, length) = (directory.Position, long.MinValue);
                break;
            default:
                throw new InvalidOperationException("a descriptor of no kind");
        }

        long from = whence switch { 0 => 0, 1 => position, 2 => length, _ => -1 };
        if (from < 0 || offset < -from || offset > long.MaxValue - from)
        {
            return Error(LinuxErrno.Invalid);
        }

        position = from + offset;
        switch (Get(descriptor))
        {
            case FileDescriptor file:
                file.Stream.Seek(position, SeekOrigin.Begin);
                break;
            case DirectoryDescriptor directory:
                if (position == 0)
                {
                    // (from the beginning, the directory is read as it is then)
                    directory.Entries = null;
                }

                directory.Position = position;
                break;
        }

        return position;
    }

    private long Truncate(long descriptor, long length)
    {
        if (Get(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (length < 0 || open is not FileDescriptor { Stream.CanWrite: true } file)
        {
            return Error(LinuxErrno.Invalid);
        }

        // (a place of the descriptor's after the new end stays where it is, which SetLength would move)
        long position = file.Stream.Position;
        file.Stream.SetLength(length);
        file.Stream.Position = position;
        return 0;
    }

    private long Synchronize(long descriptor)
    {
        switch (Get(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor:
                return Error(LinuxErrno.Invalid);
            case FileDescriptor { Stream.CanWrite: true } file:
                file.Stream.Flush(flushToDisk: true);
                break;
        }

        return 0;
    }

    // ---- What a descriptor is ----

    /// <summary>The one question a C library asks of a device: whether it is a terminal, by its window's size, which is not known (0).</summary>
    private long Control(long descriptor, long request, long argument)
    {
        const long GetWindowSize = 0x5413;
        switch (Get(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor { IsTerminal: true } when (uint)request == GetWindowSize:
                _memory.GetSpan(argument, 8).Clear();
                return 0;
            default:
                return Error(LinuxErrno.NotTerminal);
        }
    }

    private long ControlDescriptor(long descriptor, long command, long argument)
    {
        const long GetDescriptorFlags = 1, SetDescriptorFlags = 2, GetStatusFlags = 3, SetStatusFlags = 4;
        const long GetLock = 5, SetLock = 6, SetLockAndWait = 7, GetOpenFileLock = 36, SetOpenFileLock = 37, SetOpenFileLockAndWait = 38;
        const short Unlocked = 2;
        if (Get(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        switch (command)
        {
            case GetDescriptorFlags:
            case SetDescriptorFlags:
                // The one flag is for a program that starts another, which none does here
                return 0;

            case GetStatusFlags:
                var (read, write) = open switch
                {
                    StreamDescriptor standard => (standard.Stream.CanRead, standard.Stream.CanWrite),
                    FileDescriptor file => (file.Stream.CanRead, file.Stream.CanWrite),
                    _ => (true, false),
                };
                return (write ? (read ? OpenReadWrite : OpenWriteOnly) : 0) | (open is FileDescriptor { Append: true } ? OpenAppend : 0);

            case SetStatusFlags:
                if (open is FileDescriptor changed)
                {
                    changed.Append = (argument & OpenAppend) != 0;
                }

                return 0;

            // A lock on a range of a file is one against other processes, and the program is the only one there is:
            // it gets every lock it asks for, and finds none held. (A process of the host's that has the same file
            // open is not kept out by it: a database that two such share is not safe.)
            case SetLock or SetLockAndWait or SetOpenFileLock or SetOpenFileLockAndWait:
                return open is FileDescriptor ? 0 : Error(LinuxErrno.Invalid);

            case GetLock or GetOpenFileLock:
                // (struct flock begins with the kind of the lock that is in the way)
                if (open is not FileDescriptor)
                {
                    return Error(LinuxErrno.Invalid);
                }

                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(_memory.GetSpan(argument, 2), Unlocked);
                return 0;

            default:
                return Error(LinuxErrno.Invalid);
        }
    }

    // ---- What a file is ----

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

    /// <summary>Writes a <c>struct stat</c> of AArch64.</summary>
    private void WriteStat(long buffer, long number, int mode, long size, DateTime accessed, DateTime modified)
    {
        var stat = _memory.GetSpan(buffer, StatSize);
        stat.Clear();
        BinaryPrimitives.WriteInt64LittleEndian(stat, 1);
        BinaryPrimitives.WriteInt64LittleEndian(stat[8..], number);
        BinaryPrimitives.WriteInt32LittleEndian(stat[16..], mode);
        BinaryPrimitives.WriteInt32LittleEndian(stat[20..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(stat[24..], UserId);
        BinaryPrimitives.WriteInt32LittleEndian(stat[28..], UserId);
        BinaryPrimitives.WriteInt64LittleEndian(stat[48..], size);
        BinaryPrimitives.WriteInt32LittleEndian(stat[56..], (int)PageSize);
        BinaryPrimitives.WriteInt64LittleEndian(stat[64..], (size + 511) / 512);
        WriteTime(stat[72..], (accessed - DateTime.UnixEpoch).Ticks);
        WriteTime(stat[88..], (modified - DateTime.UnixEpoch).Ticks);
        WriteTime(stat[104..], (modified - DateTime.UnixEpoch).Ticks);
    }

    private long StatPath(string hostPath, long buffer)
    {
        FileSystemInfo info = Directory.Exists(hostPath) ? new DirectoryInfo(hostPath) : new FileInfo(hostPath);
        if (!info.Exists)
        {
            return Error(MissingEntry(hostPath));
        }

        int permissions = OperatingSystem.IsWindows() ? (info is DirectoryInfo ? 0x1ed : 0x1a4) : (int)info.UnixFileMode;
        WriteStat(
            buffer,
            FileNumber(info.FullName),
            permissions | (info is DirectoryInfo ? ModeDirectory : ModeRegularFile),
            info is FileInfo file ? file.Length : 0,
            info.LastAccessTimeUtc,
            info.LastWriteTimeUtc);
        return 0;
    }

    private long StatDescriptor(long descriptor, long buffer)
    {
        switch (Get(descriptor))
        {
            case StreamDescriptor standard:
                WriteStat(buffer, descriptor, (standard.IsTerminal ? ModeCharacterDevice : ModeFifo) | 0x180, 0, DateTime.UnixEpoch, DateTime.UnixEpoch);
                return 0;
            case FileDescriptor { Stream: var stream }:
                // By the file and not by its name, which the program may have taken from it since
                int permissions = OperatingSystem.IsWindows() ? 0x1a4 : (int)File.GetUnixFileMode(stream.SafeFileHandle);
                WriteStat(
                    buffer,
                    FileNumber(stream.Name),
                    permissions | ModeRegularFile,
                    stream.Length,
                    File.GetLastAccessTimeUtc(stream.SafeFileHandle),
                    File.GetLastWriteTimeUtc(stream.SafeFileHandle));
                return 0;
            case DirectoryDescriptor directory:
                return StatPath(HostPathOf(directory.Parts), buffer);
            default:
                return Error(LinuxErrno.BadDescriptor);
        }
    }

    private long StatAt(long directory, long path, long buffer, long flags)
    {
        if ((flags & AtEmptyPath) != 0 && _memory.GetSpan(path, 1)[0] == 0 && (int)directory != CurrentDirectoryDescriptor)
        {
            return StatDescriptor((int)directory, buffer);
        }

        var errno = Resolve(directory, path, out _, out string hostPath);
        return errno != LinuxErrno.None ? Error(errno) : StatPath(hostPath, buffer);
    }

    /// <summary>Whether there is something at a path. Whether it may be written is told when it is opened.</summary>
    private long AccessAt(long directory, long path)
    {
        var errno = Resolve(directory, path, out _, out string hostPath);
        return errno != LinuxErrno.None ? Error(errno) : Path.Exists(hostPath) ? 0 : Error(MissingEntry(hostPath));
    }

    // ---- Directories ----

    private long GetCurrentDirectory(long buffer, long length)
    {
        byte[] path = Encoding.UTF8.GetBytes(CurrentDirectory + "\0");
        if (length < path.Length)
        {
            return Error(LinuxErrno.Range);
        }

        _memory.Write(buffer, path);
        return path.Length;
    }

    private long ChangeDirectory(long path)
    {
        var errno = Resolve(CurrentDirectoryDescriptor, path, out string[] parts, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (!Directory.Exists(hostPath))
        {
            return Error(File.Exists(hostPath) ? LinuxErrno.NotDirectory : MissingEntry(hostPath));
        }

        _currentDirectory = parts;
        return 0;
    }

    /// <summary>Writes entries (<c>struct linux_dirent64</c>) as long as whole ones fit: none is the directory's end.</summary>
    private long ReadDirectory(long descriptor, long buffer, long length)
    {
        const int NameOffset = 19;
        if (Get(descriptor) is not DirectoryDescriptor directory)
        {
            return Error(Get(descriptor) is null ? LinuxErrno.BadDescriptor : LinuxErrno.NotDirectory);
        }

        string hostPath = HostPathOf(directory.Parts);
        if (directory.Entries is null)
        {
            // In an order that is the same wherever the program runs
            var entries = new List<(string, byte)> { (".", EntryDirectory), ("..", EntryDirectory) };
            foreach (var info in new DirectoryInfo(hostPath).EnumerateFileSystemInfos().OrderBy(static i => i.Name, StringComparer.Ordinal))
            {
                entries.Add((info.Name, info.LinkTarget is not null ? EntrySymbolicLink : info is DirectoryInfo ? EntryDirectory : EntryRegularFile));
            }

            directory.Entries = entries;
        }

        var output = _memory.GetSpan(buffer, (int)Math.Clamp(length, 0, int.MaxValue));
        int written = 0;
        for (; directory.Position < directory.Entries.Count; directory.Position++)
        {
            var (name, type) = directory.Entries[(int)directory.Position];
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            int size = (NameOffset + nameBytes.Length + 1 + 7) & ~7;
            if (size > output.Length - written)
            {
                return written > 0 ? written : Error(LinuxErrno.Invalid);
            }

            var entry = output.Slice(written, size);
            entry.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(entry, FileNumber(Path.Join(hostPath, name)));
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], directory.Position + 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[16..], (ushort)size);
            entry[18] = type;
            nameBytes.CopyTo(entry[NameOffset..]);
            written += size;
        }

        return written;
    }

    private long MakeDirectory(long directory, long path)
    {
        var errno = Resolve(directory, path, out _, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (Path.Exists(hostPath))
        {
            return Error(LinuxErrno.Exists);
        }

        if (!Directory.Exists(Path.GetDirectoryName(hostPath)))
        {
            return Error(MissingEntry(hostPath));
        }

        Directory.CreateDirectory(hostPath);
        return 0;
    }

    private long Unlink(long directory, long path, long flags)
    {
        var errno = Resolve(directory, path, out string[] parts, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        bool isDirectory = Directory.Exists(hostPath);
        if (!isDirectory && !File.Exists(hostPath))
        {
            return Error(MissingEntry(hostPath));
        }

        if ((flags & AtRemoveDirectory) == 0)
        {
            if (isDirectory)
            {
                return Error(LinuxErrno.IsDirectory);
            }

            File.Delete(hostPath);
            return 0;
        }

        if (!isDirectory)
        {
            return Error(LinuxErrno.NotDirectory);
        }

        // (the root is not the program's to remove)
        if (parts.Length == 0)
        {
            return Error(LinuxErrno.Busy);
        }

        if (Directory.EnumerateFileSystemEntries(hostPath).Any())
        {
            return Error(LinuxErrno.NotEmpty);
        }

        Directory.Delete(hostPath);
        return 0;
    }

    private long Rename(long directory, long path, long newDirectory, long newPath, long flags)
    {
        if ((flags & ~RenameNoReplace) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = Resolve(directory, path, out string[] fromParts, out string from);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        errno = Resolve(newDirectory, newPath, out string[] toParts, out string to);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        bool isDirectory = Directory.Exists(from);
        if (!isDirectory && !File.Exists(from))
        {
            return Error(MissingEntry(from));
        }

        if (fromParts.Length == 0 || toParts.Length == 0)
        {
            return Error(LinuxErrno.Busy);
        }

        if ((flags & RenameNoReplace) != 0 && Path.Exists(to))
        {
            return Error(LinuxErrno.Exists);
        }

        if (fromParts.AsSpan().SequenceEqual(toParts))
        {
            return 0;
        }

        if (!Directory.Exists(Path.GetDirectoryName(to)))
        {
            return Error(MissingEntry(to));
        }

        if (!isDirectory)
        {
            if (Directory.Exists(to))
            {
                return Error(LinuxErrno.IsDirectory);
            }

            File.Move(from, to, overwrite: true);
            return 0;
        }

        // A directory does not go into itself, and takes the place of an empty one and of nothing else
        if (toParts.AsSpan().StartsWith(fromParts))
        {
            return Error(LinuxErrno.Invalid);
        }

        if (File.Exists(to))
        {
            return Error(LinuxErrno.NotDirectory);
        }

        if (Directory.Exists(to))
        {
            if (Directory.EnumerateFileSystemEntries(to).Any())
            {
                return Error(LinuxErrno.NotEmpty);
            }

            Directory.Delete(to);
        }

        Directory.Move(from, to);
        return 0;
    }

    private long ReadLink(long directory, long path, long buffer, long length)
    {
        var errno = Resolve(directory, path, out _, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        FileSystemInfo info = Directory.Exists(hostPath) ? new DirectoryInfo(hostPath) : new FileInfo(hostPath);
        if (info.LinkTarget is not { } target)
        {
            return Error(info.Exists ? LinuxErrno.Invalid : MissingEntry(hostPath));
        }

        if (length <= 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        byte[] bytes = Encoding.UTF8.GetBytes(target);
        int count = (int)Math.Min(bytes.Length, length);
        _memory.Write(buffer, bytes.AsSpan(0, count));
        return count;
    }
}
