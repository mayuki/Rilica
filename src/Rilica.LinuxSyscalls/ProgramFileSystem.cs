using System.Text;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Files that a program has at a place of the application's choice (<see cref="ProgramOptions.Mounts"/>): a directory of the
/// operating system's (<see cref="DirectoryFileSystem"/>), files in memory (<see cref="MemoryFileSystem"/>), or what code of the
/// application's says is there (<see cref="CustomFileSystem"/>). Several programs may have the same one, also at once and at different
/// places, and the application reads and writes it at any time.
/// </summary>
/// <remarks>
/// The paths of the methods here begin at the file system's own root, wherever a program has it: what a program has as
/// <c>/out/a.mp3</c> is <c>/a.mp3</c> of the file system that is at <c>/out</c>. A symbolic link is followed inside of the file system.
/// </remarks>
public abstract class ProgramFileSystem
{
    private const int ModeOfFile = 0x1a4, ModeOfDirectory = 0x1ed;

    /// <summary>The longest name of a file, in bytes.</summary>
    internal const int LongestName = 255;

    private protected ProgramFileSystem()
    {
    }

    // ---- For the application ----

    /// <summary>Opens a file for reading.</summary>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    public Stream OpenRead(string path) => Open(path, FileMode.Open, FileAccess.Read);

    /// <summary>Opens a file to read and to write it, or only to write behind its end (<see cref="FileMode.Append"/>).</summary>
    /// <inheritdoc cref="Open(string, FileMode, FileAccess)" path="/exception"/>
    public Stream Open(string path, FileMode mode) => Open(path, mode, mode == FileMode.Append ? FileAccess.Write : FileAccess.ReadWrite);

    /// <summary>Opens a file. The stream reads and writes the file itself, also what a program writes to it meanwhile.</summary>
    /// <exception cref="FileNotFoundException">There is no such file, or no directory for a new one.</exception>
    /// <exception cref="UnauthorizedAccessException">The file system can only be read, or there is a directory by that name.</exception>
    /// <exception cref="IOException">The file is there, and was to be a new one.</exception>
    public Stream Open(string path, FileMode mode, FileAccess access)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }

        if (access is not (FileAccess.Read or FileAccess.Write or FileAccess.ReadWrite))
        {
            throw new ArgumentOutOfRangeException(nameof(access), access, null);
        }

        if ((access & FileAccess.Write) == 0 && mode is not (FileMode.Open or FileMode.OpenOrCreate))
        {
            throw new ArgumentException($"A file that is opened with {mode} is to be written.", nameof(access));
        }

        if (mode == FileMode.Append && access != FileAccess.Write)
        {
            throw new ArgumentException("A file that is written behind its end is not to be read.", nameof(access));
        }

        string[] names = Find(path, isThere: mode is FileMode.Open or FileMode.Truncate, followsLast: mode != FileMode.CreateNew);
        Check(OpenStream(names, mode, access, ModeOfFile, out var stream), path);
        return stream!;
    }

    /// <summary>Opens a file for the application.</summary>
    /// <param name="permissions">The mode of a new file.</param>
    private protected virtual long OpenStream(string[] names, FileMode mode, FileAccess access, int permissions, out Stream? stream)
    {
        long result = Open(names, mode == FileMode.Append ? FileMode.OpenOrCreate : mode, access, permissions, out var file);
        stream = null;
        if (file is not null)
        {
            try
            {
                stream = new ContentStream(file, access, isAtEnd: mode == FileMode.Append);
            }
            finally
            {
                if (stream is null)
                {
                    file.Dispose();
                }
            }
        }

        return result;
    }

    /// <summary>All that is in a file.</summary>
    /// <inheritdoc cref="OpenRead" path="/exception"/>
    /// <exception cref="IOException">There is more in the file than an array can have.</exception>
    public byte[] ReadAllBytes(string path)
    {
        using var file = OpenRead(path);
        if (file.Length > Array.MaxLength)
        {
            throw new IOException($"'{path}' has more in it than an array can have.");
        }

        byte[] bytes = new byte[file.Length];
        int count = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return count == bytes.Length ? bytes : bytes[..count];
    }

    /// <summary>Makes a file with some bytes in it, or has them take the place of what is in one.</summary>
    /// <inheritdoc cref="Open(string, FileMode, FileAccess)" path="/exception"/>
    public void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        using var file = Open(path, FileMode.Create, FileAccess.Write);
        file.Write(bytes);
    }

    /// <summary>Whether there is a file at a path.</summary>
    public bool FileExists(string path) => GetStatus(path) is { IsDirectory: false };

    /// <summary>Whether there is a directory at a path.</summary>
    public bool DirectoryExists(string path) => GetStatus(path) is { IsDirectory: true };

    /// <summary>Makes a directory, and those that it is to be in, where they are not there yet.</summary>
    /// <exception cref="UnauthorizedAccessException">The file system can only be read.</exception>
    /// <exception cref="IOException">There is a file by one of the names.</exception>
    public void CreateDirectory(string path)
    {
        string[] names = NamesOfPath(path);
        for (int i = 1; i <= names.Length; i++)
        {
            string[] directory = Find("/" + string.Join('/', names[..i]), isThere: false);
            long result = GetStatus(directory, out var status);
            if (result == -(long)LinuxErrno.NoEntry)
            {
                result = MakeDirectory(directory, ModeOfDirectory);
                if (result != -(long)LinuxErrno.Exists)
                {
                    Check(result, path);
                    continue;
                }

                // (somebody has just made it, or something else by that name)
                result = GetStatus(directory, out status);
            }

            Check(result, path);
            Check(status.IsDirectory ? 0 : -(long)LinuxErrno.Exists, path);
        }
    }

    /// <summary>Takes away a file, or a directory that nothing is in. Of a symbolic link it is the link that is gone.</summary>
    /// <exception cref="FileNotFoundException">There is nothing at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">The file system can only be read.</exception>
    /// <exception cref="IOException">The directory has something in it.</exception>
    public void Delete(string path)
    {
        string[] names = Find(path, isThere: true, followsLast: false);
        Check(GetStatus(names, out var status), path);
        Check(Remove(names, status.IsDirectory), path);
    }

    /// <summary>The paths of the files in a directory, in the order of their names.</summary>
    /// <param name="recursive">Whether those in the directories in it are told as well.</param>
    /// <exception cref="FileNotFoundException">There is no such directory.</exception>
    public IEnumerable<string> EnumerateFiles(string path = "/", bool recursive = false)
    {
        string[] names = Find(path, isThere: true);
        return Enumerate(names, names, new List<string>());

        List<string> Enumerate(string[] shown, string[] directory, List<string> found)
        {
            long result = List(directory, out var entries);
            if (result == -(long)LinuxErrno.NoEntry && shown.Length > names.Length)
            {
                // (it was removed meanwhile)
                return found;
            }

            Check(result, "/" + string.Join('/', shown));
            foreach (string entry in entries)
            {
                string[] each = [.. directory, entry], name = [.. shown, entry];
                if (GetStatus(each, out var status) != 0 || (IsLink(status) && GetStatus("/" + string.Join('/', each)) is not { IsDirectory: false }))
                {
                    // (a link to a directory may lead to one that it is in)
                    continue;
                }

                if (!status.IsDirectory)
                {
                    found.Add("/" + string.Join('/', name));
                }
                else if (recursive)
                {
                    Enumerate(name, each, found);
                }
            }

            return found;
        }
    }

    private static bool IsLink(in HostKernel.FileStatus status) => (status.Mode & 0xf000) == 0xa000;

    private HostKernel.FileStatus? GetStatus(string path)
    {
        long error = Follow(path, isThere: true, followsLast: true, out string[] names);
        return error == 0 && GetStatus(names, out var status) == 0 ? status : null;
    }

    private protected static string[] NamesOfPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string[] names = [.. path.Split('/').Where(static name => name is not ("" or "."))];
        return !names.Contains("..") && !path.Contains('\0') ? names : throw new ArgumentException($"'{path}' is no path from the root of the file system.", nameof(path));
    }

    /// <summary>The names from the root down that a path is of, once all links in it are followed.</summary>
    private protected string[] Find(string path, bool isThere, bool followsLast = true)
    {
        Check(Follow(path, isThere, followsLast, out string[] names), path);
        return names;
    }

    private long Follow(string path, bool isThere, bool followsLast, out string[] found)
    {
        const int MostLinks = 40;
        Refresh();
        var names = new List<string>();
        var left = new Stack<string>(NamesOfPath(path).Reverse());
        for (int links = 0; left.TryPop(out string? name);)
        {
            if (name == "..")
            {
                names.RemoveRange(Math.Max(names.Count - 1, 0), Math.Min(names.Count, 1));
                continue;
            }

            names.Add(name);
            string[] here = [.. names];
            long result = GetStatus(here, out var status);
            if (result != 0)
            {
                found = here;
                return left.Count == 0 && !isThere && result == -(long)LinuxErrno.NoEntry ? 0 : result;
            }

            if (!IsLink(status) || (left.Count == 0 && !followsLast))
            {
                continue;
            }

            if (++links > MostLinks)
            {
                found = here;
                return -(long)LinuxErrno.TooManyLinks;
            }

            result = ReadLink(here, out string target);
            if (result != 0)
            {
                found = here;
                return result;
            }

            names.RemoveRange(target.StartsWith('/') ? 0 : names.Count - 1, target.StartsWith('/') ? names.Count : 1);
            foreach (string next in target.Split('/').Where(static name => name is not ("" or ".")).Reverse())
            {
                left.Push(next);
            }
        }

        found = [.. names];
        return 0;
    }

    /// <summary>Says by an exception of .NET's what went wrong.</summary>
    private protected static void Check(long result, string path)
    {
        if (result >= 0)
        {
            return;
        }

        throw (LinuxErrno)(-result) switch
        {
            LinuxErrno.NoEntry or LinuxErrno.NotDirectory => new FileNotFoundException($"There is no '{path}' in the file system.", path),
            LinuxErrno.Exists => new IOException($"There is something at '{path}' in the file system already."),
            LinuxErrno.NotEmpty => new IOException($"The directory '{path}' has something in it."),
            LinuxErrno.ReadOnly => new UnauthorizedAccessException($"The file system with '{path}' can only be read."),
            LinuxErrno.IsDirectory => new UnauthorizedAccessException($"'{path}' is a directory."),
            LinuxErrno.Access or LinuxErrno.NotPermitted => new UnauthorizedAccessException($"The access to '{path}' was refused."),
            LinuxErrno.BusyProgram => new UnauthorizedAccessException($"'{path}' is a program, which is not to be written."),
            LinuxErrno.NoSpace => new IOException($"There is no room for '{path}'."),
            var errno => new IOException($"'{path}' cannot be used: {errno}.", CustomFileSystem.TakeFailure()),
        };
    }

    /// <summary>What Linux numbers no device by. The file systems that the system does not know are told apart by the other half of the number.</summary>
    private protected const uint DeviceMajor = 0xfff;
    private static uint s_devices;

    private protected static uint NewDevice() => Interlocked.Increment(ref s_devices);

    /// <summary>Has it forget what it knows of others that it is made of: a program begins with it, or the application uses it.</summary>
    internal virtual void Refresh()
    {
    }

    /// <summary>Whether nothing in it can be changed.</summary>
    internal virtual bool IsReadOnly => false;

    // ---- For the host: 0 or more, or the negative of an error. The names are those from the root down, and no link is among them but the last ----

    /// <summary>Tells what is there, of a symbolic link the link itself.</summary>
    internal abstract long GetStatus(ReadOnlySpan<string> names, out HostKernel.FileStatus status);

    /// <summary>What a symbolic link says that it leads to, or <see cref="LinuxErrno.Invalid"/> for what is none.</summary>
    internal abstract long ReadLink(ReadOnlySpan<string> names, out string target);

    /// <summary>The names in a directory, in an order that is always the same.</summary>
    internal abstract long List(ReadOnlySpan<string> names, out List<string> entries);

    /// <summary>What an application has put there as a file that can be started (<see cref="MemoryFileSystem.AddProgram"/>), or null for anything else.</summary>
    internal virtual HostedProgram? FindProgram(ReadOnlySpan<string> names) => null;

    /// <summary>
    /// Opens a file, or makes it. A symbolic link is not followed (<see cref="LinuxErrno.TooManyLinks"/>). The host does not ask
    /// this of a <see cref="DirectoryFileSystem"/> that is mounted, whose files it opens by the paths that the system has for them.
    /// </summary>
    /// <param name="mode">But for <see cref="FileMode.Append"/>.</param>
    /// <param name="permissions">The mode of a new file.</param>
    internal abstract long Open(ReadOnlySpan<string> names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file);

    internal abstract long MakeDirectory(ReadOnlySpan<string> names, int permissions);

    /// <summary>Takes away a name.</summary>
    /// <param name="isDirectory">Whether it is to be one of an empty directory, or else of anything but that.</param>
    internal abstract long Remove(ReadOnlySpan<string> names, bool isDirectory);

    /// <summary>Gives something another name.</summary>
    /// <param name="replaces">Whether it may take the place of what has the name.</param>
    internal virtual long Rename(ReadOnlySpan<string> from, ReadOnlySpan<string> to, bool replaces) => -(long)LinuxErrno.ReadOnly;

    /// <summary>Gives a file one more name.</summary>
    internal virtual long Link(ReadOnlySpan<string> from, ReadOnlySpan<string> to) => -(long)LinuxErrno.ReadOnly;

    internal virtual long MakeSymbolicLink(ReadOnlySpan<string> names, string target) => -(long)LinuxErrno.ReadOnly;

    internal virtual long SetMode(ReadOnlySpan<string> names, int mode) => -(long)LinuxErrno.ReadOnly;

    internal virtual long SetOwner(ReadOnlySpan<string> names, uint user, uint group) => -(long)LinuxErrno.ReadOnly;

    internal virtual long SetTimes(ReadOnlySpan<string> names, HostKernel.NewTime accessed, HostKernel.NewTime modified) => -(long)LinuxErrno.ReadOnly;

    /// <summary>Tells how large the file system is, and what is free of it.</summary>
    internal virtual long GetFileSystem(out HostKernel.FileSystemStatus status)
    {
        status = HostKernel.FileSystemStatus.Empty(HostKernel.FileSystemStatus.Memory);
        return 0;
    }

    internal static bool IsTooLong(string name) => name.Length > LongestName / 3 && Encoding.UTF8.GetByteCount(name) > LongestName;
}

/// <summary>
/// A file of a <see cref="ProgramFileSystem"/> that somebody has open. It is read and written by places: who has it open
/// keeps one for itself. What is not there but an error is told as by the calls of the system (<see cref="HostKernel"/>).
/// </summary>
internal abstract class OpenedFile : IDisposable
{
    public abstract long GetLength();

    /// <summary>Has the file be of a length: what is beyond it is gone, and what is added is zero.</summary>
    public abstract long SetLength(long length);

    /// <summary>Reads at a place: how many bytes there were, 0 at the end and behind it.</summary>
    public abstract long Read(ReadOnlySpan<HostKernel.Buffer> buffers, long place);

    /// <summary>Writes at a place, which may be behind the end.</summary>
    /// <param name="place">Is set to where it was written, if <paramref name="appends"/> says that this is the end, whoever else writes there.</param>
    public abstract long Write(ReadOnlySpan<HostKernel.Buffer> buffers, ref long place, bool appends);

    /// <summary>Has a range of the file have its place, or takes it back (<c>fallocate</c>).</summary>
    public abstract long Allocate(int mode, long offset, long length);

    public abstract long Synchronize();

    /// <summary>Hands on what was written, where that is not done by the writing. It need not be on a disk by then.</summary>
    public virtual long Flush() => 0;

    public abstract long GetStatus(out HostKernel.FileStatus status);

    public abstract long GetFileSystem(out HostKernel.FileSystemStatus status);

    public abstract long SetMode(int mode);

    public abstract long SetOwner(uint user, uint group);

    public abstract long SetTimes(HostKernel.NewTime accessed, HostKernel.NewTime modified);

    /// <summary>
    /// A file of the system's that has the contents, and from then on is where they are read and written: for pages that several
    /// have, and for processes. It is not the caller's to close.
    /// </summary>
    public abstract long GetSystemFile(out Microsoft.Win32.SafeHandles.SafeFileHandle handle);

    /// <summary>The locks that programs have on the file: on ranges of it (<c>fcntl</c>), and on all of it (<c>flock</c>).</summary>
    public abstract (FileLocks OfRanges, FileLocks OfAll) Locks { get; }

    /// <summary>What two that are of one file have in common, and no others.</summary>
    public abstract object Identity { get; }

    /// <summary>Whether it is a program of the application's (<see cref="MemoryFileSystem.AddProgram"/>), which nobody writes.</summary>
    public virtual bool IsProgram => false;

    /// <summary>Whether the contents are in a file of the system's from the beginning (<see cref="GetSystemFile"/>).</summary>
    public virtual bool IsOfSystem => false;

    /// <summary>Whether nobody changes what the file has in it, as long as it is open.</summary>
    public virtual bool StaysAsItIs => false;

    /// <summary>Opens the same file once more: 0, or an error.</summary>
    public abstract long OpenAgain(FileAccess access, out OpenedFile? another);

    public abstract void Dispose();
}

/// <summary>What an application reads and writes a file of a <see cref="ProgramFileSystem"/> by.</summary>
internal sealed unsafe class ContentStream(OpenedFile file, FileAccess access, bool isAtEnd) : Stream
{
    private long _position = isAtEnd ? Answer(file.GetLength()) : 0;
    private bool _isClosed;

    public override bool CanRead => !_isClosed && (access & FileAccess.Read) != 0;
    public override bool CanWrite => !_isClosed && (access & FileAccess.Write) != 0;
    public override bool CanSeek => !_isClosed;

    public override long Length => Answer(Opened.GetLength());

    public override long Position
    {
        get
        {
            _ = Opened;
            return _position;
        }
        set
        {
            _ = Opened;
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    private OpenedFile Opened
    {
        get
        {
            ObjectDisposedException.ThrowIf(_isClosed, this);
            return file;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        var opened = Opened;
        if (!CanRead)
        {
            throw new NotSupportedException("The file was not opened for reading.");
        }

        fixed (byte* start = buffer)
        {
            int count = (int)Answer(opened.Read([new HostKernel.Buffer(start, (nuint)buffer.Length)], _position));
            _position += count;
            return count;
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var opened = Opened;
        if (!CanWrite)
        {
            throw new NotSupportedException("The file was not opened for writing.");
        }

        fixed (byte* start = buffer)
        {
            for (int written = 0; written < buffer.Length;)
            {
                long place = _position;
                int count = (int)Answer(opened.Write([new HostKernel.Buffer(start + written, (nuint)(buffer.Length - written))], ref place, isAtEnd));
                written += count;
                _position = place + count;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    // (nothing is waited for)
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        try
        {
            return new(Read(buffer.Span));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<int>(exception);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        try
        {
            Write(buffer.Span);
            return default;
        }
        catch (Exception exception)
        {
            return ValueTask.FromException(exception);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long from = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
        };
        long place = checked(from + offset);
        return place >= 0 ? Position = place : throw new IOException("There is nothing before the beginning of a file.");
    }

    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        var opened = Opened;
        if (!CanWrite)
        {
            throw new NotSupportedException("The file was not opened for writing.");
        }

        Answer(opened.SetLength(value));
        _position = Math.Min(_position, value);
    }

    public override void Flush() => _ = Answer(Opened.Flush());

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_isClosed)
        {
            _isClosed = true;
            file.Dispose();
        }

        base.Dispose(disposing);
    }

    private static long Answer(long result) => result >= 0 ? result
        : throw new IOException(
            (LinuxErrno)(-result) == LinuxErrno.NoSpace ? "There is no room for the file." : $"The file cannot be used: {(LinuxErrno)(-result)}.", CustomFileSystem.TakeFailure());
}
