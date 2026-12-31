using System.Collections.Concurrent;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Several file systems as one, of which only the first is changed: a program finds the files of all, and what it writes,
/// renames and deletes is kept in the first. To a program it is what <c>overlayfs</c> is on Linux.
/// </summary>
/// <remarks>
/// A file of a lower layer is copied to the upper one before it is changed, and an empty file <c>.wh.name</c> there says that
/// <c>name</c> is gone from below, as in the layers of container images. No program sees such names or makes them. The layers
/// are not to be changed by others while a program uses this.
/// </remarks>
public sealed partial class OverlayFileSystem : ProgramFileSystem
{
    /// <summary>What the name of a mark begins with: what is gone from the layers below.</summary>
    private const string Mark = ".wh.";

    /// <summary>The mark in a directory that nothing is in it from the layers below.</summary>
    private const string OpaqueMark = ".wh..wh..opq";

    /// <summary>What a copy is called until it is complete. A program that ends before leaves only what nobody sees.</summary>
    private const string Unfinished = ".wh..wh.copy.";

    /// <summary>The rights that its owner needs to change the names in a directory (<c>0300</c>).</summary>
    private const int ChangesDirectory = 0xc0;

    private const int ModeKind = 0xf000, ModeRegularFile = 0x8000, ModeSymbolicLink = 0xa000, ModePermissions = 0xfff;

    /// <summary>The first is the upper one.</summary>
    private readonly ProgramFileSystem[] _layers;

    /// <summary>For the names in all layers: who changes them is alone. It is taken before what the layers have for themselves.</summary>
    private readonly ReaderWriterLockSlim _lock = new();

    private readonly uint _device = NewDevice();

    /// <summary>The directories that are known, from the root on. (To look for each again in all layers takes as many calls as the path has names, for each name.)</summary>
    private MergedDirectory? _root;

    /// <summary>Several file systems as one.</summary>
    /// <param name="upper">The one that keeps the changes. If it can only be read, nothing can be changed.</param>
    /// <param name="lowers">The others, which stay as they are. The first covers the second, and so on.</param>
    /// <exception cref="ArgumentException">The upper one is an overlay itself, or one of them is there twice.</exception>
    public OverlayFileSystem(ProgramFileSystem upper, params ReadOnlySpan<ProgramFileSystem> lowers)
    {
        ArgumentNullException.ThrowIfNull(upper);
        if (upper is OverlayFileSystem)
        {
            throw new ArgumentException("An overlay cannot keep the changes of another one, since it does not show the marks of what is gone.", nameof(upper));
        }

        _layers = [upper, .. lowers];
        for (int i = 1; i < _layers.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(_layers[i], nameof(lowers));
            if (_layers.AsSpan(0, i).Contains(_layers[i]))
            {
                throw new ArgumentException("A file system is a layer once.", nameof(lowers));
            }
        }
    }

    internal override bool IsReadOnly => _layers[0].IsReadOnly;

    internal override void Refresh()
    {
        using var writing = new Writing(_lock);
        _root = null;
        foreach (var layer in _layers)
        {
            layer.Refresh();
        }
    }

    // ---- What is where ----

    /// <summary>A directory, and the layers that have a part of it, from the upper one down.</summary>
    private sealed class MergedDirectory(int[] layers)
    {
        private readonly HashSet<string>?[] _names = new HashSet<string>?[layers.Length];

        public int[] Layers => layers;

        public ConcurrentDictionary<string, MergedDirectory> Children { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether a name is in one of the layers, as far as it is to be known before that is asked. Windows and macOS find a file by names in
        /// other letters too, and what is one name for one layer would be two for another.
        /// </summary>
        /// <param name="index">Which one of <see cref="Layers"/>.</param>
        public bool MayHave(ProgramFileSystem layer, int index, string[] names)
        {
            if (OperatingSystem.IsLinux() || layer is not DirectoryFileSystem)
            {
                return true;
            }

            if (_names[index] is not { } known)
            {
                _ = layer.List(names.AsSpan(..^1), out var entries);
                _names[index] = known = new(entries, StringComparer.Ordinal);
            }

            return known.Contains(names[^1]);
        }

        /// <summary>Is told that the upper layer has a name, or has it no more. With the lock.</summary>
        public void Change(string name, bool isThere)
        {
            Children.TryRemove(name, out _);
            if (layers[0] != 0)
            {
                return;
            }

            _ = isThere ? _names[0]?.Add(name) : _names[0]?.Remove(name);
        }
    }

    /// <param name="Layer">The highest layer that has it.</param>
    /// <param name="Directory">Of a directory, all layers that it is of.</param>
    private readonly record struct Found(int Layer, HostKernel.FileStatus Status, MergedDirectory? Directory);

    private readonly ref struct Reading
    {
        private readonly ReaderWriterLockSlim _lock;

        public Reading(ReaderWriterLockSlim @lock)
        {
            _lock = @lock;
            _lock.EnterReadLock();
        }

        public void Dispose() => _lock.ExitReadLock();
    }

    private readonly ref struct Writing
    {
        private readonly ReaderWriterLockSlim _lock;

        public Writing(ReaderWriterLockSlim @lock)
        {
            _lock = @lock;
            _lock.EnterWriteLock();
        }

        public void Dispose() => _lock.ExitWriteLock();
    }

    private static long Error(LinuxErrno errno) => -(long)errno;

    private static bool IsNone(long result) => result is -(long)LinuxErrno.NoEntry or -(long)LinuxErrno.NotDirectory;

    private static bool IsMark(string name) => name.StartsWith(Mark, StringComparison.Ordinal);

    private static string[] MarkOf(string[] names) => [.. names[..^1], Mark + names[^1]];

    private bool IsThere(int layer, string[] names) => _layers[layer].GetStatus(names, out _) == 0;

    /// <summary>Tells what is by names. With the lock, as all that follow.</summary>
    private long Look(string[] names, out Found found)
    {
        if (names.Length > 0)
        {
            found = default;
            return FindDirectory(names[..^1], out var parent) is < 0 and var error ? error : Look(parent, names, out found);
        }

        long result = FindDirectory([], out var root);
        found = result == 0 && _layers[root.Layers[0]].GetStatus([], out var status) == 0 ? new(root.Layers[0], status, root) : default;
        return result;
    }

    /// <param name="onlyBelow">Whether the upper layer is only asked for its mark.</param>
    private long Look(MergedDirectory parent, string[] names, out Found found, bool onlyBelow = false)
    {
        found = default;
        string name = names[^1];
        if (IsMark(name))
        {
            return Error(LinuxErrno.NoEntry);
        }

        HostKernel.FileStatus status;
        if (!onlyBelow && parent.Children.TryGetValue(name, out var known))
        {
            if (_layers[known.Layers[0]].GetStatus(names, out status) == 0 && status.IsDirectory)
            {
                found = new(known.Layers[0], status, known);
                return 0;
            }

            parent.Children.TryRemove(name, out _);
        }

        bool isFound = false;
        var merged = new List<int>();
        for (int i = 0; i < parent.Layers.Length; i++)
        {
            int layer = parent.Layers[i];
            bool isLast = i == parent.Layers.Length - 1;
            if (layer != 0 || !onlyBelow)
            {
                status = default;
                long result = parent.MayHave(_layers[layer], i, names) ? _layers[layer].GetStatus(names, out status) : Error(LinuxErrno.NoEntry);
                if (result == 0)
                {
                    found = isFound ? found : new(layer, status, null);
                    isFound = true;
                    if (!status.IsDirectory)
                    {
                        // (what covers directories, or is covered by one)
                        break;
                    }

                    merged.Add(layer);
                    if (!isLast && IsThere(layer, [.. names, OpaqueMark]))
                    {
                        break;
                    }
                }
                else if (!IsNone(result))
                {
                    return result;
                }
            }

            string[] mark = MarkOf(names);
            if (!isLast && parent.MayHave(_layers[layer], i, mark) && IsThere(layer, mark))
            {
                break;
            }
        }

        if (merged.Count > 0)
        {
            var directory = new MergedDirectory([.. merged]);
            found = found with { Directory = onlyBelow ? directory : parent.Children.GetOrAdd(name, directory) };
        }

        return isFound ? 0 : Error(LinuxErrno.NoEntry);
    }

    private long FindDirectory(string[] names, out MergedDirectory found)
    {
        found = _root ??= MakeRoot();
        for (int i = 0; i < names.Length; i++)
        {
            if (found.Children.TryGetValue(names[i], out var known))
            {
                found = known;
                continue;
            }

            long result = Look(found, names[..(i + 1)], out var next);
            if (result != 0 || next.Directory is null)
            {
                return result != 0 ? result : Error(LinuxErrno.NotDirectory);
            }

            found = next.Directory;
        }

        return 0;
    }

    private MergedDirectory MakeRoot()
    {
        int count = 1;
        while (count < _layers.Length && !IsThere(count - 1, [OpaqueMark]))
        {
            count++;
        }

        return new([.. Enumerable.Range(0, count)]);
    }

    /// <summary>Whether a layer below has something by names that the upper one does not say is gone.</summary>
    private bool IsBelow(MergedDirectory parent, string[] names) => Look(parent, names, out _, onlyBelow: true) == 0;

    private List<string> NamesIn(MergedDirectory directory, string[] names)
    {
        var (found, gone) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        foreach (int layer in directory.Layers)
        {
            _ = _layers[layer].List(names, out var entries);
            found.UnionWith(entries.Where(name => !IsMark(name) && !gone.Contains(name)));
            gone.UnionWith(entries.Where(IsMark).Select(static mark => mark[Mark.Length..]));
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    // ---- What is asked ----

    internal override long GetStatus(ReadOnlySpan<string> names, out HostKernel.FileStatus status)
    {
        using var reading = new Reading(_lock);
        string[] path = names.ToArray();
        long result = Look(path, out var found);
        status = result == 0 ? Shown(in found, path) : default;
        return result;
    }

    internal override long ReadLink(ReadOnlySpan<string> names, out string target)
    {
        using var reading = new Reading(_lock);
        target = "";
        long result = Look(names.ToArray(), out var found);
        return result != 0 ? result : _layers[found.Layer].ReadLink(names, out target);
    }

    internal override long List(ReadOnlySpan<string> names, out List<string> entries)
    {
        using var reading = new Reading(_lock);
        entries = [];
        string[] path = names.ToArray();
        long result = FindDirectory(path, out var directory);
        if (result == 0)
        {
            entries = NamesIn(directory, path);
        }

        return result;
    }

    internal override HostedProgram? FindProgram(ReadOnlySpan<string> names)
    {
        using var reading = new Reading(_lock);
        string[] path = names.ToArray();
        return Look(path, out var found) == 0 ? ProgramOf(in found, path) : null;
    }

    internal override long GetFileSystem(out HostKernel.FileSystemStatus status)
    {
        long result = _layers[0].GetFileSystem(out status);
        status.Type = HostKernel.FileSystemStatus.Overlay;
        return result;
    }

    // ---- What changes the upper layer ----

    /// <summary>The directory that a name is to be made in, which the upper layer has then, or an error.</summary>
    private long FindForNew(string[] names, out MergedDirectory parent)
    {
        parent = null!;
        if (names.Length == 0)
        {
            return Error(LinuxErrno.Exists);
        }

        long result = Look(names, out _);
        if (result != Error(LinuxErrno.NoEntry))
        {
            return result == 0 ? Error(LinuxErrno.Exists) : result;
        }

        result = FindDirectory(names[..^1], out parent);
        return result != 0 ? result
            : IsReadOnly ? Error(LinuxErrno.ReadOnly)
            : IsMark(names[^1]) ? Error(LinuxErrno.NotPermitted)
            : CopyUp(names[..^1], out parent);
    }

    /// <summary>Has the upper layer have a directory: 0, or an error.</summary>
    private long CopyUp(string[] names, out MergedDirectory directory)
    {
        long result = FindDirectory(names, out directory);
        if (result != 0 || directory.Layers[0] == 0)
        {
            return result;
        }

        result = Look(names, out var found);
        return result != 0 || (result = CopyUp(names, in found)) != 0 ? result : FindDirectory(names, out directory);
    }

    /// <summary>Has the upper layer have what is by names: 0, or an error. It has the same mode, owner and times there, and is the same file to programs.</summary>
    /// <param name="withContents">Whether what is in a file is needed.</param>
    private long CopyUp(string[] names, in Found found, bool withContents = true)
    {
        if (found.Layer == 0)
        {
            return 0;
        }

        if (IsReadOnly)
        {
            return Error(LinuxErrno.ReadOnly);
        }

        long result = CopyUp(names[..^1], out var parent);
        if (result != 0)
        {
            return result;
        }

        var (upper, status) = (_layers[0], found.Status);
        string[] directory = names[..^1];
        int kind = status.Mode & ModeKind;
        if (kind is not (ModeRegularFile or ModeSymbolicLink) && !status.IsDirectory)
        {
            return Error(LinuxErrno.NotPermitted);
        }

        if (HasOtherLetters(names))
        {
            return Error(LinuxErrno.Exists);
        }

        string[] made = [.. directory, Unfinished + Path.GetRandomFileName()];
        bool isDone = false, isDated = upper.GetStatus(directory, out var above) == 0;

        // (what is in a directory may be the program's to change although it may add nothing there. The system asks for the right to add
        // the copy, and Linux's own overlayfs does not ask by the program's rights)
        bool isOpened = isDated && !OperatingSystem.IsWindows() && upper is DirectoryFileSystem && (above.Mode & ChangesDirectory) != ChangesDirectory
            && TrySetMode(directory, above.Mode & ModePermissions | ChangesDirectory);
        try
        {
            result = status.IsDirectory ? upper.MakeDirectory(made, 0x1c0)
                : kind == ModeRegularFile ? CopyFile(_layers[found.Layer], names, made, status.Size, withContents)
                : _layers[found.Layer].ReadLink(names, out string target) is < 0 and var error ? error : upper.MakeSymbolicLink(made, target);
            if (result == 0)
            {
                // (whoever is not root gives a file to nobody else, and has a copy of their own)
                _ = upper.SetOwner(made, status.User, status.Group);
                result = kind == ModeSymbolicLink ? 0 : upper.SetMode(made, status.Mode & ModePermissions);
                result = result != 0 ? result : upper.SetTimes(made, TimeOf(status.Accessed), TimeOf(status.Modified));
            }

            result = result != 0 ? result : upper.Rename(made, names, replaces: true);
            isDone = result == 0;
        }
        finally
        {
            if (!isDone)
            {
                _ = upper.Remove(made, status.IsDirectory);
            }

            if (isOpened)
            {
                TrySetMode(directory, above.Mode & ModePermissions);
            }
        }

        if (isDone)
        {
            // (to a program nothing was changed in the directory)
            _ = isDated ? upper.SetTimes(directory, TimeOf(above.Accessed), TimeOf(above.Modified)) : 0;
            parent.Change(names[^1], isThere: true);
            NoteCopy(names, in found);
        }

        return result;

        static HostKernel.NewTime TimeOf(HostKernel.Time time) => new() { Seconds = (nint)time.Seconds, Nanoseconds = (nint)time.Nanoseconds };

        bool TrySetMode(string[] names, int mode)
        {
            try
            {
                return upper.SetMode(names, mode) == 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Whether the upper layer has another file by a name that differs in its letters only, where that is one name for the system:
    /// it is not to be lost to a file that programs know as another.
    /// </summary>
    private bool HasOtherLetters(string[] names) => !OperatingSystem.IsLinux() && _layers[0] is DirectoryFileSystem && IsThere(0, names);

    /// <param name="length">How long the file seems to be. It is copied to its end, wherever that is.</param>
    private unsafe long CopyFile(ProgramFileSystem layer, string[] names, string[] made, long length, bool withContents)
    {
        const int Least = 1 << 12, Most = 1 << 17;
        long result = layer.Open(names, FileMode.Open, FileAccess.Read, 0, out var source);
        if (result < 0)
        {
            return result;
        }

        using (source)
        {
            result = _layers[0].Open(made, FileMode.CreateNew, FileAccess.Write, 0x180, out var target);
            if (result < 0)
            {
                return result;
            }

            using (target)
            {
                byte[] bytes = new byte[withContents ? (int)Math.Clamp(length, Least, Most) : 0];
                fixed (byte* start = bytes)
                {
                    long place = 0;
                    while (withContents)
                    {
                        result = source!.Read([new HostKernel.Buffer(start, (nuint)bytes.Length)], place);
                        if (result <= 0)
                        {
                            break;
                        }

                        // (what is all zero may stay a hole)
                        int count = (int)result;
                        for (int written = 0; written < count && bytes.AsSpan(0, count).ContainsAnyExcept((byte)0);)
                        {
                            long at = place + written;
                            result = target!.Write([new HostKernel.Buffer(start + written, (nuint)(count - written))], ref at, appends: false);
                            if (result <= 0)
                            {
                                return result < 0 ? result : Error(LinuxErrno.IO);
                            }

                            written += (int)result;
                        }

                        place += count;
                    }

                    return result < 0 ? result : target!.SetLength(place);
                }
            }
        }
    }

    /// <summary>Has the upper layer say that nothing is by a name from below, if there is something.</summary>
    private long Hide(MergedDirectory parent, string[] names)
    {
        if (!IsBelow(parent, names))
        {
            return 0;
        }

        long result = CopyUp(names[..^1], out parent);
        if (result != 0)
        {
            return result;
        }

        string[] mark = MarkOf(names);
        if (HasOtherLetters(mark))
        {
            // (it would say of the other file alone that it is gone, and this one be there again)
            return Error(LinuxErrno.Exists);
        }

        result = _layers[0].Open(mark, FileMode.OpenOrCreate, FileAccess.Write, 0x1a4, out var file);
        file?.Dispose();
        if (result == 0)
        {
            parent.Change(mark[^1], isThere: true);
        }

        return result;
    }

    /// <summary>Takes away the marks in a directory of the upper layer that is empty but for them.</summary>
    private long RemoveMarks(string[] names)
    {
        long result = _layers[0].List(names, out var entries);
        foreach (string entry in entries.Where(IsMark))
        {
            result = result == 0 ? _layers[0].Remove([.. names, entry], isDirectory: false) : result;
        }

        return result;
    }

    internal override long Open(ReadOnlySpan<string> names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file)
    {
        file = null;
        string[] path = names.ToArray();
        bool changes = mode != FileMode.Open || (access & FileAccess.Write) != 0;
        if (!changes)
        {
            using var reading = new Reading(_lock);
            return Open(path, mode, access, permissions, out file);
        }

        using var writing = new Writing(_lock);
        return Open(path, mode, access, permissions, out file);
    }

    private long Open(string[] names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file)
    {
        file = null;
        bool truncates = mode is FileMode.Create or FileMode.Truncate, makes = mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate;
        long result = Look(names, out var found);
        OpenedFile? opened;
        if (result == Error(LinuxErrno.NoEntry) && makes)
        {
            result = FindForNew(names, out var parent);
            if (result != 0 || (result = _layers[0].Open(names, FileMode.CreateNew, access, permissions, out opened)) < 0)
            {
                return result;
            }

            parent.Change(names[^1], isThere: true);
            file = Use(names, layer: 0, opened!, isNew: true);
            return 0;
        }

        if (result != 0 || mode == FileMode.CreateNew)
        {
            return result != 0 ? result : Error(LinuxErrno.Exists);
        }

        int kind = found.Status.Mode & ModeKind;
        if (kind != ModeRegularFile)
        {
            return Error(found.Status.IsDirectory ? LinuxErrno.IsDirectory : kind == ModeSymbolicLink ? LinuxErrno.TooManyLinks : LinuxErrno.NoDeviceOrAddress);
        }

        int layer = found.Layer;
        if (truncates || (access & FileAccess.Write) != 0)
        {
            if (!IsReadOnly && ProgramOf(in found, names) is not null)
            {
                return Error(LinuxErrno.BusyProgram);
            }

            result = IsReadOnly ? Error(LinuxErrno.ReadOnly) : CopyUp(names, in found, withContents: !truncates);
            layer = 0;
        }

        if (result != 0 || (result = _layers[layer].Open(names, truncates ? FileMode.Truncate : FileMode.Open, access, 0, out opened)) < 0)
        {
            return result;
        }

        file = Use(names, layer, opened!);
        return 0;
    }

    internal override long MakeDirectory(ReadOnlySpan<string> names, int permissions)
    {
        using var writing = new Writing(_lock);
        string[] path = names.ToArray();
        long result = FindForNew(path, out var parent);
        if (result != 0 || (result = MadeIn(parent, path, _layers[0].MakeDirectory(names, permissions))) != 0)
        {
            return result;
        }

        // (the process's own mask may have taken from it)
        return _layers[0].GetStatus(names, out var status) == 0 && (status.Mode & permissions) != permissions
            ? _layers[0].SetMode(names, (status.Mode & ModePermissions) | permissions) : 0;
    }

    internal override long MakeSymbolicLink(ReadOnlySpan<string> names, string target)
    {
        using var writing = new Writing(_lock);
        string[] path = names.ToArray();
        long result = FindForNew(path, out var parent);
        return result != 0 ? result : MadeIn(parent, path, _layers[0].MakeSymbolicLink(names, target));
    }

    private static long MadeIn(MergedDirectory parent, string[] names, long result)
    {
        if (result == 0)
        {
            parent.Change(names[^1], isThere: true);
        }

        return result;
    }

    internal override long Link(ReadOnlySpan<string> from, ReadOnlySpan<string> to)
    {
        using var writing = new Writing(_lock);
        var (path, newPath) = (from.ToArray(), to.ToArray());
        long result = Look(path, out var found);
        if (result != 0 || found.Status.IsDirectory)
        {
            return result != 0 ? result : Error(LinuxErrno.NotPermitted);
        }

        result = FindForNew(newPath, out var parent);
        return result != 0 || (result = CopyUp(path, in found)) != 0 ? result : MadeIn(parent, newPath, _layers[0].Link(from, to));
    }

    internal override long Remove(ReadOnlySpan<string> names, bool isDirectory)
    {
        using var writing = new Writing(_lock);
        if (names.IsEmpty)
        {
            return Error(LinuxErrno.Busy);
        }

        string[] path = names.ToArray();
        long result = Look(path, out var found);
        if (result != 0)
        {
            return result;
        }

        if (IsReadOnly || isDirectory != found.Status.IsDirectory || (found.Directory is { } directory && NamesIn(directory, path).Count > 0))
        {
            return Error(IsReadOnly ? LinuxErrno.ReadOnly
                : isDirectory == found.Status.IsDirectory ? LinuxErrno.NotEmpty
                : isDirectory ? LinuxErrno.NotDirectory : LinuxErrno.IsDirectory);
        }

        // (what is above is taken away last: until then nobody finds what is below)
        _ = FindDirectory(path[..^1], out var parent);
        result = Hide(parent, path);
        if (result == 0 && found.Layer == 0)
        {
            result = isDirectory ? RemoveMarks(path) : 0;
            result = result != 0 ? result : _layers[0].Remove(names, isDirectory);
        }

        if (result == 0)
        {
            _ = FindDirectory(path[..^1], out parent);
            parent.Change(path[^1], isThere: false);
            NoteEnd(path, in found);
        }

        return result;
    }

    internal override long Rename(ReadOnlySpan<string> from, ReadOnlySpan<string> to, bool replaces)
    {
        using var writing = new Writing(_lock);
        var (path, newPath) = (from.ToArray(), to.ToArray());
        if (from.IsEmpty || to.IsEmpty)
        {
            return Error(LinuxErrno.Busy);
        }

        long result = Look(path, out var found);
        if (result != 0 || (result = FindDirectory(newPath[..^1], out var parent)) != 0)
        {
            return result;
        }

        result = Look(parent, newPath, out var replaced);
        bool isReplaced = result == 0, isDirectory = found.Status.IsDirectory;
        if (!isReplaced && result != Error(LinuxErrno.NoEntry))
        {
            return result;
        }

        var errno = IsReadOnly ? LinuxErrno.ReadOnly
            : isReplaced && !replaces ? LinuxErrno.Exists
            : isDirectory && to.Length > from.Length && to.StartsWith(from) ? LinuxErrno.Invalid
            : from.Length > to.Length && from.StartsWith(to) ? LinuxErrno.NotEmpty
            : IsMark(newPath[^1]) ? LinuxErrno.NotPermitted
            : from.SequenceEqual(to) || (isReplaced && !isDirectory && KeyOf(in found, path) == KeyOf(in replaced, newPath)) ? LinuxErrno.None
            : isReplaced && isDirectory != replaced.Status.IsDirectory ? isDirectory ? LinuxErrno.NotDirectory : LinuxErrno.IsDirectory

            // (as Linux does it: programs copy the directory then, as from one file system to another)
            : isDirectory && found.Directory!.Layers is not [0] ? LinuxErrno.OtherDevice
            : isReplaced && replaced.Directory is { } directory && NamesIn(directory, newPath).Count > 0 ? LinuxErrno.NotEmpty
            : (LinuxErrno)(-1);
        if (errno >= 0)
        {
            return Error(errno);
        }

        // (the upper layer may have a file of other letters although there is one of the name below. It may be the one that gets the name)
        bool isItself = from[..^1].SequenceEqual(to[..^1]) && string.Equals(path[^1], newPath[^1], StringComparison.OrdinalIgnoreCase);
        if (!(isReplaced && replaced.Layer == 0) && !isItself && HasOtherLetters(newPath))
        {
            return Error(LinuxErrno.Exists);
        }

        // Whoever looks at the layers after any of these steps finds the file by its old name or by the new one
        if ((result = CopyUp(newPath[..^1], out parent)) != 0
            || (result = CopyUp(path, in found)) != 0
            || (result = FindDirectory(path[..^1], out var source)) != 0
            || (result = Hide(source, path)) != 0
            || (result = isDirectory ? Hide(parent, newPath) : 0) != 0)
        {
            return result;
        }

        if ((result = isReplaced && isDirectory && replaced.Layer == 0 ? RemoveMarks(newPath) : 0) != 0
            || (result = _layers[0].Rename(from, to, replaces: true)) != 0)
        {
            if (isDirectory && isReplaced && replaced.Layer != 0)
            {
                // (the mark was made just now, and nothing has come into the place of the directory that it hides)
                string[] mark = MarkOf(newPath);
                _ = _layers[0].Remove(mark, isDirectory: false);
                parent.Change(mark[^1], isThere: false);
            }

            return result;
        }

        source.Change(path[^1], isThere: false);
        parent.Change(newPath[^1], isThere: true);
        if (isReplaced)
        {
            NoteEnd(newPath, in replaced);
        }

        return 0;
    }

    internal override long SetMode(ReadOnlySpan<string> names, int mode)
    {
        using var writing = new Writing(_lock);
        return FindToChange(names) is not 0 and var error ? error : _layers[0].SetMode(names, mode);
    }

    internal override long SetOwner(ReadOnlySpan<string> names, uint user, uint group)
    {
        using var writing = new Writing(_lock);
        return FindToChange(names) is not 0 and var error ? error : _layers[0].SetOwner(names, user, group);
    }

    internal override long SetTimes(ReadOnlySpan<string> names, HostKernel.NewTime accessed, HostKernel.NewTime modified)
    {
        using var writing = new Writing(_lock);
        return FindToChange(names) is not 0 and var error ? error : _layers[0].SetTimes(names, accessed, modified);
    }

    private long FindToChange(ReadOnlySpan<string> names)
    {
        string[] path = names.ToArray();
        long result = Look(path, out var found);
        return result != 0 ? result : IsReadOnly ? Error(LinuxErrno.ReadOnly) : CopyUp(path, in found);
    }
}
