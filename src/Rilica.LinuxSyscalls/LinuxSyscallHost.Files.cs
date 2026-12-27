using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

// The descriptors: the standard streams, and the files and directories the program opened under its root.
public sealed partial class LinuxSyscallHost
{
    private const int CurrentDirectoryDescriptor = -100;
    private const long OpenAccessMode = 3, OpenWriteOnly = 1, OpenReadWrite = 2, OpenCreate = 0x40, OpenExclusive = 0x80,
        OpenTruncate = 0x200, OpenAppend = 0x400, OpenDirectory = 0x4000, OpenNoFollow = 0x8000, OpenCloseOnExecute = 0x80000;

    private const int ModeFifo = 0x1000, ModeCharacterDevice = 0x2000, ModeDirectory = 0x4000, ModeRegularFile = 0x8000,
        ModeSymbolicLink = 0xa000, ModeKind = 0xf000;
    private const byte EntryDirectory = 4, EntryRegularFile = 8, EntrySymbolicLink = 10;
    private const int StatSize = 128;
    private const long AtSymbolicLinkNoFollow = 0x100, AtRemoveDirectory = 0x200, AtEmptyPath = 0x1000, RenameNoReplace = 1;
    private const long GetLock = 5, SetLock = 6, SetLockAndWait = 7, GetOpenFileLock = 36, SetOpenFileLock = 37, SetOpenFileLockAndWait = 38;

    /// <summary>The most that one call reads or writes, as Linux has it.</summary>
    private const long MaximumTransfer = 0x7ffff000;

    /// <summary>How many descriptors a program can have, which is as many as Linux gives a process at most.</summary>
    private const int MaximumDescriptors = 1 << 20;

    /// <summary>
    /// The number that no descriptor of the program's reaches (<c>RLIMIT_NOFILE</c>), and how far it may raise that. It
    /// has no limit until it sets itself one.
    /// </summary>
    private ulong _descriptorLimit = ulong.MaxValue, _highestDescriptorLimit = ulong.MaxValue;

    /// <summary>What each descriptor is of. Several may be of one, which the program has opened once.</summary>
    private readonly List<Descriptor?> _descriptors;

    /// <summary>
    /// The descriptors that another program would not have which the program starts (<c>FD_CLOEXEC</c>). None is started
    /// here: the program is told what it said.
    /// </summary>
    private readonly HashSet<int> _closedOnExecute = [];

    /// <summary>The names from the root down to the program's current directory.</summary>
    private string[] _currentDirectory = [];
    private string? _root;

    /// <summary>A number that no lower one than is free.</summary>
    private int _lowestFree;

    private abstract class Descriptor : IDisposable
    {
        public virtual void Dispose()
        {
        }
    }

    /// <summary>A standard stream: bytes one after the other, with no place in them to go to.</summary>
    /// <param name="number">What the program knows it by, whichever descriptors it has of it.</param>
    /// <param name="isOfTheSystem">Whether it is the process's own, which the system knows by the number as well.</param>
    private sealed class StreamDescriptor(int number, Stream stream, bool isTerminal, bool isOfTheSystem = false) : Descriptor
    {
        public int Number { get; } = number;
        public Stream Stream { get; } = stream;
        public bool IsTerminal { get; } = isTerminal;
        public bool IsOfTheSystem { get; } = isOfTheSystem;

        /// <summary>The system's descriptor, where that is read and not the stream: a signal ends a wait for it.</summary>
        public SafeFileHandle? Handle { get; init; }

        /// <summary>Whether the program would not wait for something to read. (The process's own is not changed, which other code reads too.)</summary>
        public bool IsNonBlocking { get; set; }
    }

    /// <param name="hostPath">What the file was called when it was opened.</param>
    private sealed class FileDescriptor(FileStream stream, string hostPath) : Descriptor
    {
        public FileStream Stream { get; } = stream;
        public string HostPath { get; } = hostPath;

        /// <summary>The operating system's descriptor (that <see cref="FileStream.SafeFileHandle"/> moves in the file each time it is asked).</summary>
        public SafeFileHandle Handle { get; } = stream.SafeFileHandle;
        public bool Append { get; set; }

        public override void Dispose()
        {
            HostKernel.EndLocks(Handle, staysOpen: false);
            Stream.Dispose();
        }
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
    /// The <see cref="RootDirectory"/> of a program that has all files that its process has, by the process's own paths.
    /// On Windows, whose drives are in no directory, the program finds them in its <c>/</c>: <c>C:\data</c> is
    /// <c>/C:/data</c>, a share of another machine <c>/UNC/server/share</c>, and <c>/tmp</c> the directory for temporary
    /// files. A path may be given to the program as Windows writes it.
    /// </summary>
    public static string FileSystemRoot => OperatingSystem.IsWindows() ? WindowsPaths.Root : "/";

    /// <summary>
    /// The host's directory that is the program's <c>/</c>, or null for a program that has no files. The program
    /// starts in it, unless <see cref="CurrentDirectory"/> is set after it and says otherwise.
    /// </summary>
    public string? RootDirectory
    {
        get => _root;
        set
        {
            if (value is not null && value != FileSystemRoot && !Directory.Exists(value))
            {
                throw new DirectoryNotFoundException($"The directory '{value}' to be the program's root does not exist.");
            }

            _root = value is null || value == FileSystemRoot ? value : Path.GetFullPath(value);
            _currentDirectory = [];
        }
    }

    /// <summary>The program's current directory, as a path of the program's own (<c>/home</c>).</summary>
    public string CurrentDirectory
    {
        get => "/" + string.Join('/', _currentDirectory);
        set => _currentDirectory = Follow([], value, out string[] parts) == LinuxErrno.None && IsDirectory(HostPathOf(parts))
            ? parts
            : throw new DirectoryNotFoundException($"The program's directory '{value}' does not exist under its root.");
    }

    private Descriptor? Get(long descriptor) => (ulong)descriptor < (ulong)_descriptors.Count ? _descriptors[(int)descriptor] : null;

    /// <summary>
    /// The first descriptor that is free, from a number on, for what is open. Where the program has set itself a limit
    /// (<c>RLIMIT_NOFILE</c>) and is there, it gets an error, and what is open is closed.
    /// </summary>
    private long Allocate(Descriptor descriptor, bool closeOnExecute, int from = 0)
    {
        int number = FirstFree(from);
        if ((ulong)number >= _descriptorLimit)
        {
            if (!_descriptors.Contains(descriptor))
            {
                descriptor.Dispose();
            }

            return Error(LinuxErrno.TooManyOpenFiles);
        }

        while (_descriptors.Count <= number)
        {
            _descriptors.Add(null);
        }

        _descriptors[number] = descriptor;
        if (from <= _lowestFree)
        {
            _lowestFree = number + 1;
        }

        if (closeOnExecute)
        {
            _closedOnExecute.Add(number);
        }

        return number;
    }

    private int FirstFree(int from)
    {
        from = Math.Max(from, _lowestFree);
        int free = from < _descriptors.Count ? _descriptors.IndexOf(null, from) : -1;
        return free >= 0 ? free : Math.Max(from, _descriptors.Count);
    }

    // ---- Paths ----

    /// <summary>Whether the program has the files of Windows as they are, and not those under a directory.</summary>
    private bool HasDrives => _root == WindowsPaths.Root;

    private string HostPathOf(string[] parts) =>
        HasDrives ? WindowsPaths.HostPathOf(parts, Path.GetTempPath()) :
        parts.Length == 0 ? _root! : Path.Join(_root, string.Join(Path.DirectorySeparatorChar, parts));

    /// <summary>Whether a path is a directory's, one of Windows' or one that only the program has.</summary>
    private bool IsDirectory(string hostPath) => IsOfTheProgramAlone(hostPath) || Directory.Exists(hostPath);

    /// <summary>
    /// Whether a host's path is that of a directory which only the program has. (A root that is one directory may be given
    /// with the same beginning, <c>\\?\C:\data</c>, and all in it are files of Windows'.)
    /// </summary>
    private bool IsOfTheProgramAlone(string hostPath) => HasDrives && WindowsPaths.IsOfTheProgramAlone(hostPath);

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

        if (HasDrives)
        {
            return WindowsPaths.Follow(from, path, out parts);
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

    /// <summary>How the text of a path ends: with a name, with a slash after one, or with a "." (or it is the root).</summary>
    private enum PathEnd
    {
        Name,
        Slash,
        Dot,
    }

    private PathEnd EndOf(string path)
    {
        string trimmed = HasDrives ? path.TrimEnd('/', '\\') : path.TrimEnd('/');
        return trimmed is "" or "." || trimmed.EndsWith("/.", StringComparison.Ordinal) ? path.Length == 0 ? PathEnd.Name : PathEnd.Dot
            : trimmed.Length < path.Length ? PathEnd.Slash : PathEnd.Name;
    }

    /// <summary>
    /// Whether a path ends as only that of a directory may. A link at its end is followed then, also by a call that would
    /// take the link itself for what the path is of.
    /// </summary>
    private bool EndsAsDirectory(long path) => EndOf(_memory.ReadCString(path, 4097)) != PathEnd.Name;

    /// <summary>
    /// The host's path of what a path is of that the program gives with a directory's descriptor, or <c>AT_FDCWD</c>. One
    /// that ends as a directory's (<c>file/</c>) is an error where there is something else.
    /// </summary>
    private LinuxErrno Resolve(long directory, long path, out string[] parts, out string hostPath)
    {
        var errno = ResolveName(directory, path, out parts, out hostPath, out var end);
        return errno == LinuxErrno.None && end == PathEnd.Slash ? DirectoryAt(hostPath) : errno;
    }

    /// <summary>No error where a path is that of a directory, or of a link to one, and otherwise what is wrong.</summary>
    private LinuxErrno DirectoryAt(string hostPath)
    {
        if (IsDirectory(hostPath))
        {
            return LinuxErrno.None;
        }

        // (.NET says of a link that leads nowhere that there is a file)
        bool isThere = HostKernel.HasStatus ? HostKernel.GetStatus(hostPath, 0, out _) == 0 : File.Exists(hostPath);
        return isThere ? LinuxErrno.NotDirectory : MissingEntry(hostPath);
    }

    /// <summary>
    /// The host's path of a name that a call makes, takes away or changes, and how the path ends. What a slash after the
    /// name means is the call's to know: a directory can be made by <c>new/</c>, and a file cannot.
    /// </summary>
    private LinuxErrno ResolveName(long directory, long path, out string[] parts, out string hostPath, out PathEnd end)
    {
        string text = _memory.ReadCString(path, 4097);
        string[] from = _currentDirectory;
        parts = [];
        hostPath = "";
        end = EndOf(text);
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

            // (what is before a "." is no name any more, but a directory that is looked into)
            if (end == PathEnd.Dot)
            {
                errno = DirectoryAt(hostPath);
            }
        }

        return errno;
    }

    private long Open(long directory, long path, long flags, long permissions)
    {
        string[] parts;
        string hostPath;
        var end = PathEnd.Name;
        var errno = (flags & OpenCreate) != 0
            ? ResolveName(directory, path, out parts, out hostPath, out end)
            : Resolve(directory, path, out parts, out hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (end == PathEnd.Slash)
        {
            // What is made here is a file, whatever there is
            return Error(Directory.Exists(Path.GetDirectoryName(hostPath) ?? hostPath) ? LinuxErrno.IsDirectory : MissingEntry(hostPath));
        }

        bool create = (flags & OpenCreate) != 0, exclusive = (flags & OpenExclusive) != 0, truncate = (flags & OpenTruncate) != 0;
        if ((flags & OpenAccessMode) == OpenAccessMode)
        {
            return Error(LinuxErrno.Invalid);
        }

        if ((flags & OpenNoFollow) != 0 && IsLink(hostPath) && !EndsAsDirectory(path))
        {
            return Error(create && exclusive ? LinuxErrno.Exists : (flags & OpenDirectory) != 0 ? LinuxErrno.NotDirectory : LinuxErrno.TooManyLinks);
        }

        bool closeOnExecute = (flags & OpenCloseOnExecute) != 0;
        bool write = (flags & OpenAccessMode) != 0, read = (flags & OpenAccessMode) != OpenWriteOnly;
        if (IsDirectory(hostPath))
        {
            return create && exclusive ? Error(LinuxErrno.Exists)
                : write || create || truncate ? Error(LinuxErrno.IsDirectory)
                : Allocate(new DirectoryDescriptor(parts), closeOnExecute);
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
        int modeOfNew = ModeOfNew(permissions);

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
            options.UnixCreateMode = (UnixFileMode)modeOfNew;
        }

        FileStream stream;
        if (HostKernel.OpensFiles)
        {
            // Whether it is this call that makes the file has to be known where the file may lack some of its mode
            bool makes = create && !exists && _creationMask is not null;
            long result = HostKernel.Open(hostPath, makes ? FileMode.CreateNew : mode, options.Access, modeOfNew, out var handle);
            if (makes && !exclusive && result == Error(LinuxErrno.Exists))
            {
                (makes, result) = (false, HostKernel.Open(hostPath, mode, options.Access, modeOfNew, out handle));
            }

            if (result < 0)
            {
                return result;
            }

            if (makes)
            {
                HostKernel.CompleteMode(handle, modeOfNew);
            }

            stream = new FileStream(handle, options.Access, options.BufferSize);
        }
        else
        {
            stream = new FileStream(hostPath, options);
        }

        return Allocate(new FileDescriptor(stream, hostPath) { Append = (flags & OpenAppend) != 0 }, closeOnExecute);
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
        _lowestFree = Math.Min(_lowestFree, (int)descriptor);
        _closedOnExecute.Remove((int)descriptor);
        if (open is StreamDescriptor standard && standard.Stream.CanWrite)
        {
            // The stream is the host's: it stays open
            standard.Stream.Flush();
        }

        // (one of the system's own is of one number alone, and a server has many)
        if (open is SystemDescriptor || !_descriptors.Contains(open))
        {
            open.Dispose();
        }
        else if (open is FileDescriptor file)
        {
            HostKernel.EndLocks(file.Handle, staysOpen: true);
        }

        return 0;
    }

    /// <summary>One more descriptor of what one is of: the first that is free from a number on (<c>dup</c>, <c>F_DUPFD</c>).</summary>
    private long Duplicate(long descriptor, int from, bool closeOnExecute) =>
        Get(descriptor) is not { } open ? Error(LinuxErrno.BadDescriptor)
        : (ulong)from >= Math.Min(MaximumDescriptors, _descriptorLimit) ? Error(LinuxErrno.Invalid)
        : Another(open, out var another) is < 0 and var error ? error
        : Allocate(another, closeOnExecute, from);

    /// <summary>What another descriptor of the same thing has: the same, or one of the system's of its own.</summary>
    private static long Another(Descriptor open, out Descriptor another)
    {
        another = open;
        if (open is not SystemDescriptor system)
        {
            return 0;
        }

        long result = system.Underlying.Duplicate(out var made);
        if (result >= 0)
        {
            system.Signals?.Add();
        }

        another = new SystemDescriptor(made, system.Name, system.Signals);
        return result;
    }

    /// <summary>The same with a number of the program's choice, which is closed first if it is open (<c>dup3</c>).</summary>
    private long DuplicateTo(long descriptor, long to, long flags)
    {
        if ((flags & ~OpenCloseOnExecute) != 0 || descriptor == to)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (Get(descriptor) is not { } open || (ulong)to >= Math.Min(MaximumDescriptors, _descriptorLimit))
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        long result = Another(open, out var another);
        if (result < 0)
        {
            return result;
        }

        if (Get(to) is not null)
        {
            Close(to);
        }

        return Allocate(another, (flags & OpenCloseOnExecute) != 0, (int)to);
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
        SafeFileHandle? handle = null;
        switch (Get(descriptor))
        {
            case StreamDescriptor standard when at is null:
                stream = standard.Stream;
                break;
            case StreamDescriptor or SystemDescriptor:
                return Error(LinuxErrno.NotSeekable);
            case FileDescriptor file:
                (stream, handle) = (file.Stream, file.Handle);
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

            int done = _memory.CountAccessible(address, (int)Math.Min(length, MaximumTransfer - total), writes: !write, mayBeNone: total > 0);
            bool isCopied = handle is not null && _memory.MustBeCopied(address, done);
            if (write)
            {
                var given = _memory.GetSpan(address, done);
                var buffer = isCopied ? given.ToArray() : given;
                if (at is { } place)
                {
                    RandomAccess.Write(handle!, buffer, place + total);
                }
                else
                {
                    stream.Write(buffer);
                }
            }
            else if (done > 0)
            {
                var given = _memory.GetWritableSpan(address, done);
                var buffer = isCopied ? new byte[done] : given;
                done = at is { } place ? RandomAccess.Read(handle!, buffer, place + total) : stream.Read(buffer);
                if (isCopied)
                {
                    buffer[..done].CopyTo(given);
                }
            }

            total += done;
            if (done < length)
            {
                break;
            }
        }

        if (write && handle is not null)
        {
            HostKernel.FollowGrowth(handle);
        }

        if (write && stream is not FileStream)
        {
            // What the program says is seen when it says it: its C library has done the buffering
            stream.Flush();
        }

        return total;
    }

    private long TransferVector(long descriptor, long vectors, long count, bool write, long? at = null)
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

        return Transfer(descriptor, buffers, at, write);
    }

    /// <summary>
    /// Writes what a file has to another descriptor (<c>sendfile</c>): from the place that <paramref name="at"/> points
    /// at, which moves on, or without it from the file's own. What it is written to may have it wait, so the host's lock
    /// is held only where a place of a descriptor's own is asked or changed.
    /// </summary>
    private long SendFile(long to, long from, long at, long count)
    {
        const int Piece = 1 << 17;
        FileDescriptor file;
        SystemDescriptor? system;
        long place;
        lock (_lock)
        {
            var (source, target) = (Get(from), Get(to));
            if (source is null or FileDescriptor { Stream.CanRead: false } ||
                target is null or DirectoryDescriptor or FileDescriptor { Stream.CanWrite: false } or StreamDescriptor { Stream.CanWrite: false })
            {
                return Error(LinuxErrno.BadDescriptor);
            }

            if (source is not FileDescriptor open || target is FileDescriptor { Append: true } or SystemDescriptor { Signals: not null })
            {
                return Error(LinuxErrno.Invalid);
            }

            (file, system, place) = (open, target as SystemDescriptor, at == 0 ? open.Stream.Position : _memory.ReadInt64(at));
        }

        if (place < 0 || count < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long sent = 0, error = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(count, Piece));
        try
        {
            count = Math.Min(count, MaximumTransfer);
            while (sent < count)
            {
                var piece = buffer.AsSpan(0, (int)Math.Min(count - sent, buffer.Length));
                piece = piece[..RandomAccess.Read(file.Handle, piece, place + sent)];
                if (piece.IsEmpty)
                {
                    break;
                }

                long done = system is null ? WriteTo(to, piece) : WriteTo(system.Underlying, piece);
                if (done < 0)
                {
                    error = done;
                    break;
                }

                sent += done;
                if (done < piece.Length)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (sent == 0)
        {
            return error;
        }

        if (at != 0)
        {
            _memory.WriteInt64(at, place + sent);
        }
        else
        {
            lock (_lock)
            {
                file.Stream.Position = place + sent;
            }
        }

        return sent;
    }

    /// <summary>Writes all of <paramref name="bytes"/> to a file or a standard stream.</summary>
    private long WriteTo(long descriptor, ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
        {
            var open = Get(descriptor);
            var stream = open is FileDescriptor file ? file.Stream : (open as StreamDescriptor)?.Stream;
            if (stream is null)
            {
                return Error(LinuxErrno.BadDescriptor);
            }

            stream.Write(bytes);
            stream.Flush();
            if (open is FileDescriptor { Handle: var handle })
            {
                HostKernel.FollowGrowth(handle);
            }

            return bytes.Length;
        }
    }

    private long Seek(long descriptor, long offset, long whence)
    {
        long position, length;
        switch (Get(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor or SystemDescriptor:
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

    private long TruncateDescriptor(long descriptor, long length)
    {
        if (Get(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (length < 0 || open is not FileDescriptor { Stream.CanWrite: true } file)
        {
            return Error(LinuxErrno.Invalid);
        }

        SetLength(file, length);
        return 0;
    }

    private static void SetLength(FileDescriptor file, long length)
    {
        // (a place of the descriptor's after the new end stays where it is, which SetLength would move)
        long position = file.Stream.Position;
        file.Stream.SetLength(length);
        file.Stream.Position = position;
        HostKernel.FollowGrowth(file.Handle);
    }

    /// <summary>
    /// Has a range of a file have its place where the file is kept (<c>fallocate</c>). Where the system does not do that for
    /// a range, the file is made as long, which is all of it that a program sees until there is no room; what else can
    /// be asked for is refused there.
    /// </summary>
    private long Allocate(long descriptor, int mode, long offset, long length)
    {
        var open = Get(descriptor);
        if (open is null)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (offset < 0 || length <= 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        switch (open)
        {
            case FileDescriptor { Handle: var handle } when HostKernel.HasRangesOfFiles:
                return HostKernel.Allocate(handle, mode, offset, length);
            case not null when mode != 0:
                return Error(LinuxErrno.NotSupported);
            case DirectoryDescriptor or FileDescriptor { Stream.CanWrite: false } or StreamDescriptor { Stream.CanWrite: false }:
            case SystemDescriptor { Underlying: var system } when (system.GetFlags() & OpenAccessMode) == 0:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor { IsTerminal: false } or SystemDescriptor { Kind: SystemKind.Pipe }:
                return Error(LinuxErrno.NotSeekable);
            case FileDescriptor when offset > long.MaxValue - length:
                return Error(LinuxErrno.FileTooLarge);
            case FileDescriptor file:
                if (file.Stream.Length < offset + length)
                {
                    SetLength(file, offset + length);
                }

                return 0;
            default:
                return Error(LinuxErrno.NoDevice);
        }
    }

    /// <summary>
    /// Has what was written to a range of a file go to where the file is kept (<c>sync_file_range</c>), which a program asks
    /// for so that a later <c>fsync</c> finds little to do. Where the system does not do that for a range, only one who
    /// waits for the end of it is given something: all of the file is written then.
    /// </summary>
    private long WriteBack(long descriptor, long offset, long length, uint flags)
    {
        const uint WaitBefore = 1, Write = 2, WaitAfter = 4;
        var open = Get(descriptor);
        if (open is null)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (offset < 0 || length < 0 || offset > long.MaxValue - length || (flags & ~(WaitBefore | Write | WaitAfter)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        switch (open)
        {
            case FileDescriptor { Handle: var handle } when HostKernel.HasRangesOfFiles:
                return HostKernel.WriteBack(handle, offset, length, flags);
            case FileDescriptor when (flags & WaitAfter) != 0:
                return Synchronize(descriptor);
            case FileDescriptor or DirectoryDescriptor:
                return 0;
            default:
                return Error(LinuxErrno.NotSeekable);
        }
    }

    private long Synchronize(long descriptor)
    {
        switch (Get(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor or SystemDescriptor:
                return Error(LinuxErrno.Invalid);
            case FileDescriptor { Stream.CanWrite: true } file:
                file.Stream.Flush(flushToDisk: true);
                break;
        }

        return 0;
    }

    // ---- What a descriptor is ----

    /// <summary>
    /// What is asked of a descriptor whatever it is of; and the one question a C library asks of a device: whether it is
    /// a terminal, by its window's size.
    /// </summary>
    private long Control(long descriptor, long request, long argument)
    {
        const uint GetWindowSize = 0x5413, DoNotCloseOnExecute = 0x5450, CloseOnExecute = 0x5451, NonBlocking = 0x5421;
        const long SetDescriptorFlags = 2;
        switch (Get(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case not null when (uint)request is DoNotCloseOnExecute or CloseOnExecute:
                return ControlDescriptor(descriptor, SetDescriptorFlags, (uint)request == CloseOnExecute ? 1 : 0);
            case SystemDescriptor open:
                return Control(open, request, argument);
            case StreamDescriptor standard when (uint)request == NonBlocking:
                standard.IsNonBlocking = _memory.ReadInt32(argument) != 0;
                return 0;
            case StreamDescriptor { IsTerminal: true } terminal when (uint)request == GetWindowSize:
                var (rows, columns) = HostKernel.GetWindowSize(terminal.Number);
                var size = _memory.GetWritableSpan(argument, 8);
                size.Clear();
                BinaryPrimitives.WriteUInt16LittleEndian(size, rows);
                BinaryPrimitives.WriteUInt16LittleEndian(size[2..], columns);
                return 0;
            default:
                return Error(LinuxErrno.NotTerminal);
        }
    }

    private long ControlDescriptor(long descriptor, long command, long argument)
    {
        const long Duplicate = 0, GetDescriptorFlags = 1, SetDescriptorFlags = 2, GetStatusFlags = 3, SetStatusFlags = 4;
        const long DuplicateCloseOnExecute = 1030, CloseOnExecute = 1;
        if (Get(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        switch (command)
        {
            // (what a C function without a type for it is given is an int, with anything in the other half)
            case Duplicate:
            case DuplicateCloseOnExecute:
                return this.Duplicate(descriptor, (int)argument, closeOnExecute: command == DuplicateCloseOnExecute);

            case GetDescriptorFlags:
                return _closedOnExecute.Contains((int)descriptor) ? CloseOnExecute : 0;

            case SetDescriptorFlags:
                _ = (argument & CloseOnExecute) != 0 ? _closedOnExecute.Add((int)descriptor) : _closedOnExecute.Remove((int)descriptor);
                return 0;

            case GetStatusFlags when open is SystemDescriptor system:
                return system.Underlying.GetFlags();

            case GetStatusFlags:
                var (read, write) = open switch
                {
                    StreamDescriptor standard => (standard.Stream.CanRead, standard.Stream.CanWrite),
                    FileDescriptor file => (file.Stream.CanRead, file.Stream.CanWrite),
                    _ => (true, false),
                };
                return (write ? (read ? OpenReadWrite : OpenWriteOnly) : 0)
                    | (open is FileDescriptor { Append: true } ? OpenAppend : 0) | (open is StreamDescriptor { IsNonBlocking: true } ? OpenNonBlocking : 0);

            case SetStatusFlags:
                switch (open)
                {
                    case FileDescriptor file:
                        file.Append = (argument & OpenAppend) != 0;
                        break;
                    case StreamDescriptor standard:
                        standard.IsNonBlocking = (argument & OpenNonBlocking) != 0;
                        break;
                    case SystemDescriptor system:
                        return system.Underlying.SetNonBlocking((argument & OpenNonBlocking) != 0);
                }

                return 0;

            default:
                return Error(LinuxErrno.Invalid);
        }
    }

    /// <summary>
    /// The locks on ranges of a file (<c>struct flock</c>), those of the process and those of an open file: they are the
    /// operating system's, against its other processes. What waits for one does not keep other threads from the host,
    /// which may have to give the lock back.
    /// </summary>
    /// <remarks>
    /// They are as POSIX has them, which a program that uses them knows: all threads of the process have them together,
    /// and closing any descriptor of a file ends all that the process has on it. The host opens no file of the
    /// program's besides, so that this is of the program's own doing.
    /// </remarks>
    private long LockRange(long descriptor, long command, long argument)
    {
        const short Unlocked = 2, FromStart = 0, FromPosition = 1;
        SafeFileHandle handle;
        long position;
        lock (_lock)
        {
            switch (Get(descriptor))
            {
                case null:
                    return Error(LinuxErrno.BadDescriptor);
                case FileDescriptor file:
                    (handle, position) = (file.Handle, file.Stream.CanSeek ? file.Stream.Position : 0);
                    break;
                default:
                    return Error(LinuxErrno.Invalid);
            }
        }

        bool asks = command is GetLock or GetOpenFileLock;
        int size = Unsafe.SizeOf<HostKernel.FileLock>();
        var given = _memory.GetSpan(argument, size);
        var answer = asks ? _memory.GetWritableSpan(argument, size) : default;
        if (!HostKernel.HasLocks)
        {
            // Where the locks are not the system's, the program gets every one it asks for and finds none held: a file
            // that another process writes at the same time is not safe
            if (asks)
            {
                BinaryPrimitives.WriteInt16LittleEndian(answer, Unlocked);
            }

            return 0;
        }

        // (the place of the descriptor in the file is the stream's to know, and not the system's)
        var range = MemoryMarshal.Read<HostKernel.FileLock>(given);
        if (range.Whence == FromPosition)
        {
            if (range.Start > long.MaxValue - position)
            {
                return Error(LinuxErrno.Overflow);
            }

            range.Start += position;
            range.Whence = FromStart;
        }

        long result = HostKernel.Lock(handle, (int)command, ref range);
        if (asks && result == 0)
        {
            if (range.Type == Unlocked)
            {
                BinaryPrimitives.WriteInt16LittleEndian(answer, Unlocked);
            }
            else
            {
                MemoryMarshal.Write(answer, in range);
            }
        }

        return result;
    }

    // ---- What a file is ----

    /// <summary>
    /// A number for a file where the system does not tell its own: one that two files do not share, as far as a path
    /// tells.
    /// </summary>
    private static long FileNumber(string hostPath)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in hostPath)
        {
            hash = (hash ^ c) * 1099511628211;
        }

        return (long)hash;
    }

    /// <summary>In place of a file's user: the program's, since the system does not say whose it is.</summary>
    private const uint OwnUser = uint.MaxValue;

    /// <summary>
    /// Writes a <c>struct stat</c> of AArch64. All that there is belongs to the program's user, but for one that is a user
    /// of the system.
    /// </summary>
    private void WriteStat(long buffer, in HostKernel.FileStatus status)
    {
        var stat = _memory.GetWritableSpan(buffer, StatSize);
        stat.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(stat, DeviceNumber(status.DeviceMajor, status.DeviceMinor));
        BinaryPrimitives.WriteInt64LittleEndian(stat[8..], status.Number);
        BinaryPrimitives.WriteInt32LittleEndian(stat[16..], status.Mode);
        BinaryPrimitives.WriteUInt32LittleEndian(stat[20..], status.Links);
        bool hasOwner = HasOwners && status.User != OwnUser;
        BinaryPrimitives.WriteUInt32LittleEndian(stat[24..], hasOwner ? status.User : _user.EffectiveUser);
        BinaryPrimitives.WriteUInt32LittleEndian(stat[28..], hasOwner ? status.Group : _user.EffectiveGroup);
        BinaryPrimitives.WriteUInt64LittleEndian(stat[32..], DeviceNumber(status.SpecialMajor, status.SpecialMinor));
        BinaryPrimitives.WriteInt64LittleEndian(stat[48..], status.Size);
        BinaryPrimitives.WriteUInt32LittleEndian(stat[56..], status.BlockSize);
        BinaryPrimitives.WriteInt64LittleEndian(stat[64..], status.Blocks);
        WriteTime(stat[72..], status.Accessed);
        WriteTime(stat[88..], status.Modified);
        WriteTime(stat[104..], status.Changed);

        // (makedev of a C library)
        static ulong DeviceNumber(uint major, uint minor) =>
            ((major & 0xfffff000ul) << 32) | ((major & 0xfffu) << 8) | ((minor & 0xffffff00ul) << 12) | (minor & 0xffu);

        static void WriteTime(Span<byte> stat, HostKernel.Time time)
        {
            BinaryPrimitives.WriteInt64LittleEndian(stat, time.Seconds);
            BinaryPrimitives.WriteInt64LittleEndian(stat[8..], time.Nanoseconds);
        }
    }

    /// <summary>What there is to say of a file where the system is not asked for the whole of it.</summary>
    private static HostKernel.FileStatus StatusOf(long number, int mode, long size, DateTime accessed, DateTime modified)
    {
        return new HostKernel.FileStatus
        {
            DeviceMinor = 1,
            Number = number,
            Mode = (ushort)mode,
            Links = 1,
            User = OwnUser,
            Size = size,
            BlockSize = (uint)PageSize,
            Blocks = (size + 511) / 512,
            Accessed = TimeOf(accessed),
            Modified = TimeOf(modified),
            Changed = TimeOf(modified),
        };

        static HostKernel.Time TimeOf(DateTime time)
        {
            var (seconds, ticks) = Math.DivRem((time - DateTime.UnixEpoch).Ticks, TimeSpan.TicksPerSecond);
            return ticks < 0
                ? new() { Seconds = seconds - 1, Nanoseconds = (uint)(ticks + TimeSpan.TicksPerSecond) * 100 }
                : new() { Seconds = seconds, Nanoseconds = (uint)ticks * 100 };
        }
    }

    /// <param name="path">The path as the program gave it.</param>
    /// <param name="parts">The names from the root down that it is.</param>
    private long StatPath(string path, string[] parts, string hostPath, long buffer, long flags = 0)
    {
        if (IsOfTheProgramAlone(hostPath))
        {
            WriteStat(buffer, StatusOf(FileNumber(hostPath), 0x16d | ModeDirectory, 0, DateTime.UnixEpoch, DateTime.UnixEpoch));
            return 0;
        }

        if (HostKernel.HasStatus)
        {
            long result = HostKernel.GetStatus(hostPath, (int)(flags & AtSymbolicLinkNoFollow), out var status);
            if (result == 0)
            {
                if (OperatingSystem.IsWindows() && (status.Mode & ModeKind) == ModeSymbolicLink)
                {
                    // (its size is the length of what it leads to, which a program makes room for before it reads it)
                    status.Size = LinkTargetOf(path, parts, hostPath) is { } target ? Encoding.UTF8.GetByteCount(target) : 0;
                }

                WriteStat(buffer, in status);
            }

            return result;
        }

        FileSystemInfo info = Directory.Exists(hostPath) ? new DirectoryInfo(hostPath) : new FileInfo(hostPath);
        if (!info.Exists)
        {
            return Error(MissingEntry(hostPath));
        }

        int permissions = OperatingSystem.IsWindows() ? (info is DirectoryInfo ? 0x1ed : 0x1a4) : (int)info.UnixFileMode;
        WriteStat(buffer, StatusOf(
            FileNumber(info.FullName),
            permissions | (info is DirectoryInfo ? ModeDirectory : ModeRegularFile),
            info is FileInfo file ? file.Length : 0,
            info.LastAccessTimeUtc,
            info.LastWriteTimeUtc));
        return 0;
    }

    private long StatDescriptor(long descriptor, long buffer)
    {
        switch (Get(descriptor))
        {
            case StreamDescriptor standard:
                WriteStat(buffer, StatusOf(standard.Number, (standard.IsTerminal ? ModeCharacterDevice : ModeFifo) | 0x180, 0, DateTime.UnixEpoch, DateTime.UnixEpoch));
                return 0;

            // By the file and not by its name, which the program may have taken from it since
            case FileDescriptor { Handle: var handle } when HostKernel.HasStatus:
                long result = HostKernel.GetStatus(handle, out var status);
                if (result == 0)
                {
                    WriteStat(buffer, in status);
                }

                return result;

            case FileDescriptor { Stream: var stream, Handle: var handle, HostPath: var hostPath }:
                int permissions = OperatingSystem.IsWindows() ? 0x1a4 : (int)File.GetUnixFileMode(handle);
                WriteStat(buffer, StatusOf(
                    FileNumber(hostPath), permissions | ModeRegularFile, stream.Length, File.GetLastAccessTimeUtc(handle), File.GetLastWriteTimeUtc(handle)));
                return 0;

            case DirectoryDescriptor directory:
                return StatPath("/", directory.Parts, HostPathOf(directory.Parts), buffer);
            case SystemDescriptor system:
                return StatSystemDescriptor(system, buffer);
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

        var errno = Resolve(directory, path, out string[] parts, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if ((flags & AtSymbolicLinkNoFollow) != 0 && EndsAsDirectory(path))
        {
            flags &= ~AtSymbolicLinkNoFollow;
        }

        return StatPath(_memory.ReadCString(path, 4097), parts, hostPath, buffer, flags);
    }

    /// <summary>Whether there is something at a path that the program may read, write or execute, as it asks.</summary>
    private long AccessAt(long directory, long path, long mode)
    {
        const long Write = 2;
        const int AnyoneMayWrite = 0x92;
        var errno = Resolve(directory, path, out _, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (!OperatingSystem.IsWindows())
        {
            return HostKernel.Access(hostPath, (int)mode);
        }

        // (who may do what Windows tells when it is done, and here only what a program can change: that nobody writes a file)
        if (IsDirectory(hostPath))
        {
            return 0;
        }

        return !HostKernel.HasStatus ? (File.Exists(hostPath) ? 0 : Error(MissingEntry(hostPath)))
            : HostKernel.GetStatus(hostPath, 0, out var status) is not 0 and var error ? (error == Error(LinuxErrno.NoEntry) ? Error(MissingEntry(hostPath)) : error)
            : (mode & Write) != 0 && (status.Mode & AnyoneMayWrite) == 0 ? Error(LinuxErrno.Access) : 0;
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

        if (!IsDirectory(hostPath))
        {
            return Error(File.Exists(hostPath) ? LinuxErrno.NotDirectory : MissingEntry(hostPath));
        }

        _currentDirectory = parts;
        return 0;
    }

    /// <summary>The number and the kind of what a directory's entry is, which <see cref="StatPath"/> tells of it too.</summary>
    /// <param name="type">The kind as .NET tells it, which knows no sockets and no pipes.</param>
    private (long Number, byte Type) EntryOf(string[] directory, string name, byte type)
    {
        // (the root is its own parent)
        string hostPath = HostPathOf(name switch
        {
            "." => directory,
            ".." => directory.Length == 0 ? [] : directory[..^1],
            _ => [.. directory, name],
        });
        return HostKernel.HasStatus && HostKernel.GetStatus(hostPath, (int)AtSymbolicLinkNoFollow, out var status) == 0
            ? (status.Number, (byte)((status.Mode & ModeKind) >> 12))
            : (FileNumber(hostPath), type);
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
            entries.AddRange(IsOfTheProgramAlone(hostPath)
                ? WindowsPaths.EntriesOf(hostPath).Select(static name => (name, EntryDirectory))
                : new DirectoryInfo(hostPath).EnumerateFileSystemInfos().OrderBy(static i => i.Name, StringComparer.Ordinal).Select(
                    static i => (i.Name, i.LinkTarget is not null ? EntrySymbolicLink : i is DirectoryInfo ? EntryDirectory : EntryRegularFile)));

            directory.Entries = entries;
        }

        var output = _memory.GetWritableSpan(buffer, (int)Math.Clamp(length, 0, int.MaxValue));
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
            (long number, type) = EntryOf(directory.Parts, name, type);
            BinaryPrimitives.WriteInt64LittleEndian(entry, number);
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], directory.Position + 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[16..], (ushort)size);
            entry[18] = type;
            nameBytes.CopyTo(entry[NameOffset..]);
            written += size;
        }

        return written;
    }

    private long MakeDirectory(long directory, long path, long permissions)
    {
        var errno = ResolveName(directory, path, out _, out string hostPath, out _);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (Path.Exists(hostPath) || IsOfTheProgramAlone(hostPath))
        {
            return Error(LinuxErrno.Exists);
        }

        if (!Directory.Exists(Path.GetDirectoryName(hostPath)))
        {
            return Error(MissingEntry(hostPath));
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(hostPath);
            return 0;
        }

        int mode = ModeOfNew(permissions);
        Directory.CreateDirectory(hostPath, (UnixFileMode)mode);
        if (_creationMask is not null)
        {
            HostKernel.CompleteMode(hostPath, mode);
        }

        return 0;
    }

    private long Unlink(long directory, long path, long flags)
    {
        var errno = ResolveName(directory, path, out string[] parts, out string hostPath, out var end);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        // (a link is one whatever it leads to)
        bool isLink = IsLink(hostPath), isDirectory = !isLink && IsDirectory(hostPath);
        if (!isLink && !isDirectory && !File.Exists(hostPath))
        {
            return Error(MissingEntry(hostPath));
        }

        if ((flags & AtRemoveDirectory) == 0)
        {
            if (isDirectory)
            {
                return Error(LinuxErrno.IsDirectory);
            }

            if (end != PathEnd.Name)
            {
                return Error(end == PathEnd.Dot ? LinuxErrno.IsDirectory : LinuxErrno.NotDirectory);
            }

            HostKernel.Delete(hostPath);
            return 0;
        }

        if (end == PathEnd.Dot && parts.Length != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (!isDirectory)
        {
            return Error(LinuxErrno.NotDirectory);
        }

        // (the root is not the program's to remove)
        if (parts.Length == 0 || IsOfTheProgramAlone(hostPath))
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

        var errno = ResolveName(directory, path, out string[] fromParts, out string from, out var fromEnd);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        errno = ResolveName(newDirectory, newPath, out string[] toParts, out string to, out var toEnd);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (fromParts.Length == 0 || toParts.Length == 0 || fromEnd == PathEnd.Dot || toEnd == PathEnd.Dot || IsOfTheProgramAlone(from) || IsOfTheProgramAlone(to))
        {
            return Error(LinuxErrno.Busy);
        }

        if ((flags & RenameNoReplace) != 0 && Path.Exists(to))
        {
            return Error(LinuxErrno.Exists);
        }

        if ((fromEnd == PathEnd.Slash || toEnd == PathEnd.Slash) && (IsLink(from) || !IsDirectory(from)))
        {
            // Only a directory has such a name, before and after
            return Error(!Directory.Exists(Path.GetDirectoryName(to)) ? MissingEntry(to)
                : !IsLink(from) && !File.Exists(from) ? MissingEntry(from) : LinuxErrno.NotDirectory);
        }

        if (!OperatingSystem.IsWindows())
        {
            return HostKernel.Rename(from, to);
        }

        // What Linux and macOS know of links and directories themselves
        bool isDirectory = !IsLink(from) && Directory.Exists(from);
        if (!isDirectory && !Path.Exists(from))
        {
            return Error(MissingEntry(from));
        }

        if (fromParts.AsSpan().SequenceEqual(toParts))
        {
            return 0;
        }

        if (!Directory.Exists(Path.GetDirectoryName(to)))
        {
            return Error(MissingEntry(to));
        }

        if (isDirectory)
        {
            return Error((LinuxErrno)HostDirectory.Rename(from, to));
        }

        if (IsLink(to))
        {
            // Windows does not put a file in the place of a directory, which a link to one is to it. (The link may be the
            // one that is renamed, by a name that the file system takes for the same)
            if (!WindowsFiles.AreSame(from, to))
            {
                HostDirectory.Replace(to, () => HostKernel.Rename(from, to));
                return 0;
            }
        }
        else if (Directory.Exists(to))
        {
            return Error(LinuxErrno.IsDirectory);
        }

        return HostKernel.Rename(from, to);
    }

    /// <summary>What a symbolic link leads to, as a path of the program's, or null for what is none.</summary>
    /// <param name="path">The path as the program gave it.</param>
    /// <param name="parts">The names from the root down that it is.</param>
    private string? LinkTargetOf(string path, string[] parts, string hostPath)
    {
        if (HasDrives && WindowsPaths.IsWrittenAsOnWindows(path) && (IsDirectory(hostPath) || File.Exists(hostPath)))
        {
            // One name that leads to a path of the program's own, for realpath: a C library follows a path from slash to
            // slash, and would put what a link leads to in place of all that it takes for the link's name
            return "/" + string.Join('/', parts);
        }

        if (IsOfTheProgramAlone(hostPath))
        {
            return null;
        }

        FileSystemInfo info = Directory.Exists(hostPath) ? new DirectoryInfo(hostPath) : new FileInfo(hostPath);
        if (!OperatingSystem.IsWindows() || info.LinkTarget is not { } target)
        {
            return info.LinkTarget;
        }

        return HasDrives && Path.IsPathFullyQualified(target) && Follow([], target, out string[] names) == LinuxErrno.None
            ? "/" + string.Join('/', names)
            : target.Replace('\\', '/');
    }

    private long ReadLink(long directory, long path, long buffer, long length)
    {
        var errno = Resolve(directory, path, out string[] parts, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (EndsAsDirectory(path) || LinkTargetOf(_memory.ReadCString(path, 4097), parts, hostPath) is not { } target)
        {
            return Error(IsDirectory(hostPath) || File.Exists(hostPath) ? LinuxErrno.Invalid : MissingEntry(hostPath));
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
