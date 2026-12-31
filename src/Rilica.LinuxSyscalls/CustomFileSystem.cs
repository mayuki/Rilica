using System.Text;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Files that an application makes by code of its own: what is in an archive, a database, or a store that is far away. What a class that is
/// derived from this one says is there is what programs find, and also what the methods for the application find.
/// </summary>
/// <remarks>
/// <para>
/// The paths begin at the root of the file system (<c>/a/b.txt</c>), have no <c>.</c>, <c>..</c> or empty name in them, and are what the program asks
/// for: names may have any character but <c>/</c> and zero. The root is always there, and is not asked for but by <see cref="GetNames"/>.
/// </para>
/// <para>
/// The methods run on the threads of the programs, several at the same time. Only those that change names (<see cref="CreateFile"/>,
/// <see cref="MakeDirectory"/>, <see cref="Remove"/>, <see cref="Move"/>) are called one at a time, and must not wait for a program that uses the
/// same file system. A program that ends waits for all of them.
/// </para>
/// <para>
/// A program is told of an exception by an error: of <see cref="FileNotFoundException"/> and <see cref="DirectoryNotFoundException"/> by
/// <c>ENOENT</c>, of <see cref="UnauthorizedAccessException"/> by <c>EACCES</c>, of <see cref="NotSupportedException"/> by <c>EPERM</c>, and of
/// <see cref="InvalidDataException"/> and any other <see cref="IOException"/> by <c>EIO</c>, which <see cref="ProgramOptions.Log"/> is told as well.
/// Exceptions that are none of input and output end the program (<see cref="ProgramFailedException"/>), those of a database or of the network too: an
/// <see cref="IOException"/> is to be thrown in their place.
/// </para>
/// </remarks>
public abstract partial class CustomFileSystem : ProgramFileSystem
{
    private const int ModePermissions = 0xfff, ModeDirectory = 0x4000, ModeRegularFile = 0x8000, ModeSymbolicLink = 0xa000;
    private const int UsualOfFile = 0x1a4, UsualOfDirectory = 0x1ed, OfLink = 0x1ff;

    private readonly uint _device = NewDevice();
    private readonly HostKernel.Time _begun = TimeOf(DateTimeOffset.UtcNow);

    /// <summary>Held while names change: that nothing is there is still so when it is made then.</summary>
    private readonly Lock _names = new();

    /// <param name="isReadOnly">Whether programs, and the application by this, change nothing in it (<c>EROFS</c>). Only the methods that read are called then.</param>
    protected CustomFileSystem(bool isReadOnly = true) => IsReadOnly = isReadOnly;

    internal sealed override bool IsReadOnly { get; }

    /// <inheritdoc cref="OpenedFile.StaysAsItIs"/>
    internal virtual bool FilesStayAsTheyAre => false;

    // ---- What a derived class says ----

    /// <summary>Tells what is at a path, or null where nothing is. It is asked for each directory on the way to a file, and often.</summary>
    protected abstract ProgramFileInfo? GetInfo(string path);

    /// <summary>
    /// The names of what is in a directory, in any order. What is told twice is there once, and a name that Linux cannot have (empty, with <c>/</c> in it,
    /// or longer than 255 bytes) is left out.
    /// </summary>
    protected abstract IEnumerable<string> GetNames(string path);

    /// <summary>Opens a file that is there.</summary>
    /// <returns>
    /// A stream of the file's contents, which is closed when the program closes the file. It is used by one thread at a time. A program reads and writes at
    /// any place by <see cref="Stream.Position"/>; by a stream that cannot seek only from the beginning to the end, and has an error else (<c>ESPIPE</c>).
    /// What is written to one stream is there for all others of the same file at once.
    /// </returns>
    protected abstract Stream OpenFile(string path, FileAccess access);

    /// <summary>Opens a file that has nothing in it: a new one, or one that is there and whose contents are given up.</summary>
    /// <inheritdoc cref="OpenFile" path="/returns"/>
    protected virtual Stream CreateFile(string path, FileAccess access, UnixFileMode mode) => throw new NotSupportedException();

    /// <summary>Makes a directory in one that is there.</summary>
    protected virtual void MakeDirectory(string path, UnixFileMode mode) => throw new NotSupportedException();

    /// <summary>Takes away a file, or a directory that has nothing in it. Who has the file open goes on with the stream.</summary>
    protected virtual void Remove(string path) => throw new NotSupportedException();

    /// <summary>
    /// Gives a file or a directory another path, with all that is in it. A file that is there already is replaced by it, and so is a directory that has nothing in it.
    /// Without this, programs are told that the two are in different file systems (<c>EXDEV</c>), at which commands like <c>mv</c> copy the file.
    /// </summary>
    protected virtual void Move(string from, string to) => throw new NotSupportedException();

    /// <summary>Sets what may be done with a file or a directory. Without this nothing is done, and programs are not told of that.</summary>
    protected virtual void SetMode(string path, UnixFileMode mode)
    {
    }

    /// <summary>Sets when a file or a directory was changed last. Without this nothing is done, and programs are not told of that.</summary>
    protected virtual void SetLastWriteTime(string path, DateTimeOffset time)
    {
    }

    // ---- What the host asks ----

    private static string PathOf(ReadOnlySpan<string> names) => "/" + string.Join('/', names!);

    internal override long GetStatus(ReadOnlySpan<string> names, out HostKernel.FileStatus status)
    {
        string path = PathOf(names);
        long result = Find(path, out var info);
        status = result == 0 ? StatusOf(in info, NumberOf(path)) : default;
        if (result == 0 && names.IsEmpty)
        {
            status.Accessed = status.Changed = status.Modified = _begun;
        }

        return result;
    }

    private long Find(string path, out ProgramFileInfo info)
    {
        info = new() { IsDirectory = true };
        if (path == "/")
        {
            return 0;
        }

        try
        {
            if (IsTooLong(path[(path.LastIndexOf('/') + 1)..]))
            {
                return Error(LinuxErrno.NameTooLong);
            }

            if (GetInfo(path) is not { } found)
            {
                return Error(LinuxErrno.NoEntry);
            }

            info = found;
            return 0;
        }
        catch (Exception exception)
        {
            return ErrorOf(exception);
        }
    }

    private HostKernel.FileStatus StatusOf(in ProgramFileInfo info, long number)
    {
        // (whoever asks has it)
        const uint AnyUser = uint.MaxValue;
        const int SizeOfBlock = 512;
        long size = info.LinkTarget is { } target ? Encoding.UTF8.GetByteCount(target) : info.IsDirectory ? 0 : info.Length;
        var time = TimeOf(info.LastWriteTime);
        return new()
        {
            DeviceMajor = DeviceMajor,
            DeviceMinor = _device,
            Number = number,
            Mode = (ushort)(info.LinkTarget is not null ? ModeSymbolicLink | OfLink
                : info.IsDirectory ? ModeDirectory | ((int)(info.Mode ?? (UnixFileMode)UsualOfDirectory) & ModePermissions)
                : ModeRegularFile | ((int)(info.Mode ?? (UnixFileMode)UsualOfFile) & ModePermissions)),

            // (it is not known how many directories are in one: so Linux says it too)
            Links = 1,
            User = AnyUser,
            Group = AnyUser,
            Size = size,
            BlockSize = (uint)ProgramMemory.PageSize,
            Blocks = (size + SizeOfBlock - 1) / SizeOfBlock,
            Accessed = time,
            Modified = time,
            Changed = time,
        };
    }

    private static HostKernel.Time TimeOf(DateTimeOffset time)
    {
        long ticks = time == default ? 0 : time.UtcTicks - DateTimeOffset.UnixEpoch.Ticks, seconds = (long)Math.Floor((decimal)ticks / TimeSpan.TicksPerSecond);
        return new() { Seconds = seconds, Nanoseconds = (uint)(ticks - (seconds * TimeSpan.TicksPerSecond)) * 100 };
    }

    /// <summary>The time that a program sets, or null where that one is to stay.</summary>
    private static DateTimeOffset? TimeOf(HostKernel.NewTime time) => time.Nanoseconds switch
    {
        HostKernel.NewTime.Unchanged => null,
        HostKernel.NewTime.Now => DateTimeOffset.UtcNow,
        var nanoseconds => DateTimeOffset.FromUnixTimeSeconds(
            Math.Clamp(time.Seconds, DateTimeOffset.MinValue.ToUnixTimeSeconds(), DateTimeOffset.MaxValue.ToUnixTimeSeconds())).AddTicks(nanoseconds / 100),
    };

    internal override long ReadLink(ReadOnlySpan<string> names, out string target)
    {
        long result = Find(PathOf(names), out var info);
        target = info.LinkTarget ?? "";
        return result != 0 || info.LinkTarget is not null ? result : Error(LinuxErrno.Invalid);
    }

    private static bool IsName(string name) => name is not ("" or "." or "..") && !name.AsSpan().ContainsAny('/', '\0') && !IsTooLong(name);

    internal override long List(ReadOnlySpan<string> names, out List<string> entries)
    {
        entries = [];
        string path = PathOf(names);
        long result = Find(path, out var info);
        if (result != 0 || info is { IsDirectory: false } or { LinkTarget: not null })
        {
            return result != 0 ? result : Error(LinuxErrno.NotDirectory);
        }

        try
        {
            entries = [.. GetNames(path).Where(IsName).Distinct().Order(StringComparer.Ordinal)];
            return 0;
        }
        catch (Exception exception)
        {
            return ErrorOf(exception);
        }
    }

    internal override long Open(ReadOnlySpan<string> names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file)
    {
        file = null;
        string path = PathOf(names);
        if (mode is FileMode.Open or FileMode.OpenOrCreate)
        {
            // (without the lock: opening may take long, and is no change where the file is there)
            long opened = OpenThere(path, access, out file);
            if (mode == FileMode.Open || opened != Error(LinuxErrno.NoEntry))
            {
                return opened;
            }
        }

        lock (_names)
        {
            long result = Find(path, out var info);
            bool isNew = result == Error(LinuxErrno.NoEntry) && mode != FileMode.Truncate;
            if (result != 0 && !isNew)
            {
                return result;
            }

            if (!isNew && mode is FileMode.CreateNew or FileMode.OpenOrCreate)
            {
                return mode == FileMode.CreateNew ? Error(LinuxErrno.Exists) : OpenThere(path, access, out file);
            }

            result = IsReadOnly ? Error(LinuxErrno.ReadOnly) : isNew ? 0 : RefuseToOpen(in info, FileAccess.Write);
            if (result != 0)
            {
                return result;
            }

            var modeOfFile = isNew ? (UnixFileMode)(permissions & ModePermissions) : info.Mode ?? (UnixFileMode)UsualOfFile;
            return Open(path, () => CreateFile(path, access, modeOfFile), access, out file, out _);
        }
    }

    private long OpenThere(string path, FileAccess access, out OpenedFile? file)
    {
        file = null;
        while (true)
        {
            long result = Find(path, out var info);
            result = result == 0 ? RefuseToOpen(in info, access) : result;
            if (result != 0 || (result = Open(path, () => OpenFile(path, access), access, out file, out bool isOther)) != 0 || !isOther)
            {
                return result;
            }

            // (it would have the number, the locks and the mode of the one, and the contents of the other)
            try
            {
                file!.Dispose();
                file = null;
            }
            catch (Exception exception)
            {
                file = null;
                return ErrorOf(exception);
            }
        }
    }

    private long RefuseToOpen(in ProgramFileInfo info, FileAccess access) =>
        info.LinkTarget is not null ? Error(LinuxErrno.TooManyLinks)
        : info.IsDirectory ? Error(LinuxErrno.IsDirectory)
        : IsReadOnly && access != FileAccess.Read ? Error(LinuxErrno.ReadOnly)
        : 0;

    private static bool IsDirectory(in ProgramFileInfo info) => info is { IsDirectory: true, LinkTarget: null };

    internal override long MakeDirectory(ReadOnlySpan<string> names, int permissions)
    {
        string path = PathOf(names);
        lock (_names)
        {
            long result = Find(path, out _);
            return result == 0 ? Error(LinuxErrno.Exists)
                : result != Error(LinuxErrno.NoEntry) ? result
                : Change(() => MakeDirectory(path, (UnixFileMode)(permissions & ModePermissions)));
        }
    }

    internal override long Remove(ReadOnlySpan<string> names, bool isDirectory)
    {
        string path = PathOf(names);
        lock (_names)
        {
            long result = Find(path, out var info);
            if (result != 0 || IsDirectory(in info) != isDirectory)
            {
                return result != 0 ? result : Error(isDirectory ? LinuxErrno.NotDirectory : LinuxErrno.IsDirectory);
            }

            result = isDirectory ? RefuseWhatIsIn(names) : 0;
            result = result == 0 ? Change(() => Remove(path)) : result;
            if (result == 0)
            {
                NoteEnd(path, in info);
            }

            return result;
        }
    }

    internal override long Rename(ReadOnlySpan<string> from, ReadOnlySpan<string> to, bool replaces)
    {
        string path = PathOf(from), newPath = PathOf(to);
        lock (_names)
        {
            long result = Find(path, out var info), there = Find(newPath, out var other);
            if (result != 0 || (there != 0 && there != Error(LinuxErrno.NoEntry)))
            {
                return result != 0 ? result : there;
            }

            if (there == 0 && (!replaces || path == newPath))
            {
                return replaces ? 0 : Error(LinuxErrno.Exists);
            }

            if (IsDirectory(in info) && newPath.StartsWith(path + "/", StringComparison.Ordinal))
            {
                return Error(LinuxErrno.Invalid);
            }

            if (path.StartsWith(newPath + "/", StringComparison.Ordinal))
            {
                return Error(LinuxErrno.NotEmpty);
            }

            if (there == 0)
            {
                result = IsDirectory(in info) != IsDirectory(in other) ? Error(IsDirectory(in other) ? LinuxErrno.IsDirectory : LinuxErrno.NotDirectory)
                    : IsDirectory(in other) ? RefuseWhatIsIn(to)
                    : 0;
            }

            result = result == 0 ? Change(() => Move(path, newPath), unsupported: LinuxErrno.OtherDevice) : result;
            if (result == 0)
            {
                NoteEnd(newPath, in other);
                NoteMove(path, newPath);
            }

            return result;
        }
    }

    private long RefuseWhatIsIn(ReadOnlySpan<string> directory)
    {
        long result = List(directory, out var entries);
        return result == 0 && entries.Count > 0 ? Error(LinuxErrno.NotEmpty) : result;
    }

    // (these are no names that a derived class has)
    internal override long Link(ReadOnlySpan<string> from, ReadOnlySpan<string> to) => Error(IsReadOnly ? LinuxErrno.ReadOnly : LinuxErrno.NotPermitted);

    internal override long MakeSymbolicLink(ReadOnlySpan<string> names, string target) => Error(IsReadOnly ? LinuxErrno.ReadOnly : LinuxErrno.NotPermitted);

    internal override long SetMode(ReadOnlySpan<string> names, int mode) => SetMode(PathOf(names), mode);

    private long SetMode(string path, int mode) => path == "/" ? 0 : Change(() => SetMode(path, (UnixFileMode)(mode & ModePermissions)));

    // (whoever asks has the file, whoever that is)
    internal override long SetOwner(ReadOnlySpan<string> names, uint user, uint group) => IsReadOnly ? Error(LinuxErrno.ReadOnly) : 0;

    internal override long SetTimes(ReadOnlySpan<string> names, HostKernel.NewTime accessed, HostKernel.NewTime modified) => SetTime(PathOf(names), modified);

    private long SetTime(string path, HostKernel.NewTime modified) =>
        path != "/" && TimeOf(modified) is { } time ? Change(() => SetLastWriteTime(path, time)) : 0;

    internal override long GetFileSystem(out HostKernel.FileSystemStatus status)
    {
        // (nobody says how much there is room for: a program that asks before it writes is not to give up)
        const ulong ManyBlocks = 1UL << 38;
        status = HostKernel.FileSystemStatus.Empty(HostKernel.FileSystemStatus.Memory);
        if (!IsReadOnly)
        {
            status.Blocks = status.Files = status.Free = status.Available = status.FreeFiles = ManyBlocks;
        }

        return 0;
    }

    // ---- Errors ----

    /// <summary>The last exception on this thread that a program was told of by <c>EIO</c>, which says nothing of what is wrong.</summary>
    [ThreadStatic]
    private static Exception? t_failure;

    internal static Exception? TakeFailure()
    {
        var failure = t_failure;
        t_failure = null;
        return failure;
    }

    private static long Error(LinuxErrno errno) => -(long)errno;

    private long Change(Action change, LinuxErrno unsupported = LinuxErrno.NotPermitted)
    {
        if (IsReadOnly)
        {
            return Error(LinuxErrno.ReadOnly);
        }

        try
        {
            change();
            return 0;
        }
        catch (Exception exception)
        {
            return ErrorOf(exception, unsupported);
        }
    }

    /// <summary>
    /// The error that a program is told of for an exception of a derived class. One that is none of input and output is a fault of the class, and goes on inside of
    /// another one, which no host takes for an error of the program's (an <see cref="ArgumentException"/> would be <c>EINVAL</c>).
    /// </summary>
    private static long ErrorOf(Exception exception, LinuxErrno unsupported = LinuxErrno.NotPermitted)
    {
        if (exception is not (IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException))
        {
            throw new InvalidOperationException("A file system of the application failed.", exception);
        }

        var errno = exception is NotSupportedException ? unsupported : LinuxSyscallHost.ErrnoOf(exception) ?? LinuxErrno.IO;
        t_failure = errno == LinuxErrno.IO ? exception : null;
        return Error(errno);
    }
}
