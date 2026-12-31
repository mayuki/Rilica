using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>A directory of the operating system's, which a program has at another place, and may be to leave as it is.</summary>
/// <remarks>
/// A symbolic link in it leads to what the program finds by the link's text, as with a directory that is mounted on Linux: one to
/// <c>/etc/x</c> to the program's <c>/etc/x</c>. This is no wall: other processes may change the directory while a path is followed.
/// </remarks>
public sealed class DirectoryFileSystem : ProgramFileSystem
{
    private readonly bool _isReadOnly;

    /// <summary>The directory, as the paths of what is in it begin.</summary>
    private readonly string _hostPath;

    /// <param name="directory">A directory that is there.</param>
    /// <param name="isReadOnly">Whether programs, and the application by this, change nothing in it (<c>EROFS</c>).</param>
    /// <exception cref="DirectoryNotFoundException">There is no such directory.</exception>
    public DirectoryFileSystem(string directory, bool isReadOnly = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        string path = Path.GetFullPath(directory);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException($"There is no directory '{directory}'.");
        }

        _isReadOnly = isReadOnly;
        FullName = OperatingSystem.IsWindows() ? new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path : HostKernel.RealPathOf(path) ?? path;
        _hostPath = OperatingSystem.IsWindows() ? WindowsPaths.AsItIs(FullName) : FullName;
    }

    /// <summary>The whole path of the directory.</summary>
    public string FullName { get; }

    internal override bool IsReadOnly => _isReadOnly;

    /// <summary>The path that the system has for names in the directory.</summary>
    internal string HostPathOf(ReadOnlySpan<string> names) =>
        names.IsEmpty ? _hostPath : Path.Join(_hostPath, string.Join(Path.DirectorySeparatorChar, names!));

    /// <summary>
    /// What a link of Windows' leads to, as a path of the file system: Windows has whole paths of its own in many. Null where that is
    /// outside of the directory.
    /// </summary>
    internal string? TargetOf(string target)
    {
        if (!Path.IsPathFullyQualified(target))
        {
            return target.Replace('\\', '/');
        }

        return NamesOf(target) is { } names ? "/" + string.Join('/', names) : null;
    }

    /// <summary>The names in the directory that a whole path of the system's is of, or null where that is outside.</summary>
    internal string[]? NamesOf(string path)
    {
        bool isOnWindows = OperatingSystem.IsWindows();
        path = isOnWindows ? WindowsPaths.AsItIs(path) : path;
        string directory = Path.TrimEndingDirectorySeparator(_hostPath);
        directory = directory == "/" ? "" : directory;
        return path.StartsWith(directory, isOnWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && (path.Length == directory.Length || path[directory.Length] == Path.DirectorySeparatorChar)
            ? path[directory.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries) : null;
    }

    /// <summary>The path for names that the application gives, or an error where no file of Windows' can have one.</summary>
    private long Find(ReadOnlySpan<string> names, out string path)
    {
        path = HostPathOf(names);
        if (OperatingSystem.IsWindows())
        {
            foreach (string name in names)
            {
                if (WindowsPaths.IsNoName(name))
                {
                    return -(long)LinuxErrno.NoEntry;
                }
            }
        }

        return 0;
    }

    internal override long GetStatus(ReadOnlySpan<string> names, out HostKernel.FileStatus status)
    {
        const int DoesNotFollow = 0x100;
        status = default;
        if (Find(names, out string path) is < 0 and var error)
        {
            return error;
        }

        if (HostKernel.HasStatus)
        {
            return HostKernel.GetStatus(path, DoesNotFollow, out status);
        }

        const int IsLink = 0xa000, IsDirectory = 0x4000, IsFile = 0x8000;
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists)
        {
            return -(long)LinuxErrno.NoEntry;
        }

        status = LinuxSyscallHost.StatusOf(
            LinuxSyscallHost.FileNumber(path), info.LinkTarget is not null ? IsLink : info is DirectoryInfo ? IsDirectory : IsFile,
            info is FileInfo file ? file.Length : 0, info.LastAccessTimeUtc, info.LastWriteTimeUtc);
        return 0;
    }

    internal override long ReadLink(ReadOnlySpan<string> names, out string target)
    {
        target = "";
        if (Find(names, out string path) is < 0 and var error)
        {
            return error;
        }

        if ((OperatingSystem.IsWindows() ? new FileInfo(path).LinkTarget : HostKernel.LinkTargetOf(path)) is not { } found)
        {
            return -(long)(Path.Exists(path) ? LinuxErrno.Invalid : LinuxErrno.NoEntry);
        }

        // (one of Windows' that leads out of the directory leads nowhere here)
        target = OperatingSystem.IsWindows() ? TargetOf(found) ?? "/" + found.Replace('\\', '/') : found;
        return 0;
    }

    internal override long List(ReadOnlySpan<string> names, out List<string> entries)
    {
        entries = [];
        long result = GetStatus(names, out var status);
        if (result != 0 || !status.IsDirectory)
        {
            return result != 0 ? result : -(long)LinuxErrno.NotDirectory;
        }

        entries.AddRange(new DirectoryInfo(HostPathOf(names)).EnumerateFileSystemInfos().Select(static entry => entry.Name).Order(StringComparer.Ordinal));
        return 0;
    }

    /// <summary>Is not asked for: the host opens the file by <see cref="HostPathOf"/>, and the application by <see cref="OpenStream"/>.</summary>
    internal override long Open(ReadOnlySpan<string> names, FileMode mode, FileAccess access, int permissions, out OpenedFile? file) =>
        throw new System.Diagnostics.UnreachableException();

    private protected override long OpenStream(string[] names, FileMode mode, FileAccess access, int permissions, out Stream? stream)
    {
        stream = null;
        if (Find(names, out string path) is < 0 and var error)
        {
            return error;
        }

        if (_isReadOnly && (access & FileAccess.Write) != 0)
        {
            return -(long)LinuxErrno.ReadOnly;
        }

        if (GetStatus(names, out var status) == 0 && status.IsDirectory)
        {
            return -(long)LinuxErrno.IsDirectory;
        }

        // (a file of .NET's own opening would be locked, and a program could not lock it: HostKernel.OpensFiles)
        var opened = mode == FileMode.Append ? FileMode.OpenOrCreate : _isReadOnly ? FileMode.Open : mode;
        SafeFileHandle handle;
        long result = HostKernel.OpensFiles
            ? HostKernel.Open(path, opened, access, append: mode == FileMode.Append, nonBlocking: false, followsLink: false, permissions, out handle)
            : HostKernel.OpenByRuntime(path, opened, access, out handle);
        if (result < 0)
        {
            return result;
        }

        stream = new FileStream(handle, access, bufferSize: 0);
        if (mode == FileMode.Append)
        {
            stream.Seek(0, SeekOrigin.End);
        }

        return 0;
    }

    internal override long MakeDirectory(ReadOnlySpan<string> names, int permissions) =>
        Find(names, out string path) is < 0 and var error ? error
        : Path.Exists(path) ? -(long)LinuxErrno.Exists
        : _isReadOnly ? -(long)LinuxErrno.ReadOnly
        : HostKernel.MakeDirectory(path, permissions);

    internal override long Remove(ReadOnlySpan<string> names, bool isDirectory)
    {
        long result = GetStatus(names, out var status);
        if (result != 0 || _isReadOnly || names.IsEmpty || isDirectory != status.IsDirectory)
        {
            return result != 0 ? result
                : -(long)(_isReadOnly ? LinuxErrno.ReadOnly : names.IsEmpty ? LinuxErrno.Busy : isDirectory ? LinuxErrno.NotDirectory : LinuxErrno.IsDirectory);
        }

        string path = HostPathOf(names);
        if (!isDirectory)
        {
            return HostKernel.Delete(path);
        }

        if (Directory.EnumerateFileSystemEntries(path).Any())
        {
            return -(long)LinuxErrno.NotEmpty;
        }

        Directory.Delete(path);
        return 0;
    }
}
