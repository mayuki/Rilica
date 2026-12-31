using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// What the program changes of a file but what is in it: its names, its mode, its owner, its times.
public sealed partial class LinuxSyscallHost
{
    private const int ModePermissions = 0xfff;
    private const long AtSymbolicLinkFollow = 0x400;

    /// <summary>In place of a user or a group: the one that a file has.</summary>
    private const uint Unchanged = uint.MaxValue;

    /// <summary>
    /// What the program's new files are not given of the mode they are made with, once the program has said it
    /// (<c>umask</c>). The process's own mask is that of other code too, and is set only where the program is all of it.
    /// </summary>
    private volatile int _creationMask = NotSaid;

    private const int NotSaid = -1;

    private long SetCreationMask(long mask)
    {
        const int Permissions = 0x1ff;
        if (IsTheProcess && HostKernel.HasProcesses)
        {
            // The programs that it starts have the same one
            return HostKernel.SetCreationMask((int)mask & Permissions);
        }

        int before = Interlocked.Exchange(ref _creationMask, (int)mask & Permissions);
        return before == NotSaid ? HostKernel.CreationMask : before;
    }

    /// <summary>The mode for what the program makes with one, as far as the program's own mask has it.</summary>
    /// <param name="hasMask">
    /// Whether the program has one, and what it makes is to have all of this mode. Otherwise the process's own takes from it. It
    /// is told here, as another thread may say one at any time: this mode, without one, is none that a file may have.
    /// </param>
    private int ModeOfNew(long mode, out bool hasMask)
    {
        int mask = _creationMask;
        hasMask = mask != NotSaid;
        return (int)mode & ModePermissions & ~(hasMask ? mask : 0);
    }

    /// <summary>Whether a path is that of a symbolic link, wherever it leads and whether there is anything.</summary>
    private bool IsLink(string hostPath) => IsElsewhere(hostPath, out var files, out string[] names)
        ? files.GetStatus(names, out var status) == 0 && (status.Mode & ModeKind) == ModeSymbolicLink
        : !IsOfTheProgramAlone(hostPath) && !IsDevice(hostPath) && new FileInfo(hostPath).LinkTarget is not null;

    private long ChangeMode(long directory, long path, long mode, long flags)
    {
        if ((flags & ~AtSymbolicLinkNoFollow) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = Resolve(directory, path, out string[] parts, out string hostPath, follows: (flags & AtSymbolicLinkNoFollow) == 0);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if ((flags & AtSymbolicLinkNoFollow) != 0 && IsLink(hostPath) && !EndsAsDirectory(path))
        {
            // (a link has no mode of its own on Linux)
            return Error(LinuxErrno.NotSupported);
        }

        return ChangeMode(parts, hostPath, mode);
    }

    private long ChangeMode(string[] parts, string hostPath, long mode)
    {
        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return ChangeModeElsewhere(files, names, (int)mode & ModePermissions);
        }

        if (RefuseInReadOnly(parts, hostPath) is not LinuxErrno.None and var refusal)
        {
            return Error(refusal);
        }

        if (IsOfTheProgramAlone(hostPath) || IsDevice(hostPath))
        {
            return Error(LinuxErrno.NotPermitted);
        }

        HostKernel.SetMode(hostPath, (int)mode & ModePermissions);
        return 0;
    }

    private long ChangeMode(long descriptor, long mode)
    {
        switch (Find(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case FileDescriptor file:
                return file.SetMode((int)mode & ModePermissions);
            case DirectoryDescriptor directory:
                return ChangeMode(directory.Parts, HostPathOf(directory.Parts), mode);
            case var open when TerminalOf(open) is { } terminal:
                HostKernel.SetMode(terminal, (int)mode & ModePermissions);
                return 0;
            default:
                return Error(LinuxErrno.Invalid);
        }
    }

    private long ChangeOwner(long directory, long path, uint user, uint group, long flags)
    {
        if ((flags & ~(AtSymbolicLinkNoFollow | AtEmptyPath)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if ((flags & AtEmptyPath) != 0 && _memory.GetSpan(path, 1)[0] == 0 && (int)directory != CurrentDirectoryDescriptor)
        {
            return ChangeOwner((int)directory, user, group);
        }

        bool follows = (flags & AtSymbolicLinkNoFollow) == 0;
        var errno = Resolve(directory, path, out string[] parts, out string hostPath, follows);
        return errno != LinuxErrno.None ? Error(errno) : ChangeOwner(parts, hostPath, user, group, follows);
    }

    private long ChangeOwner(string[] parts, string hostPath, uint user, uint group, bool follows)
    {
        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return ChangeOwnerElsewhere(files, names, user, group);
        }

        if (RefuseInReadOnly(parts, hostPath, follows) is not LinuxErrno.None and var refusal)
        {
            return Error(refusal);
        }

        if (HasOwners)
        {
            return HostKernel.SetOwner(hostPath, user, group, follows);
        }

        long error = IsOfTheProgramAlone(hostPath) || IsDevice(hostPath) ? 0
            : HostKernel.HasStatus ? HostKernel.GetStatus(hostPath, follows ? 0 : (int)AtSymbolicLinkNoFollow, out _)
            : Path.Exists(hostPath) ? 0 : Error(MissingEntry(hostPath));
        return error != 0 ? error : LeaveOwner(user, group);
    }

    private long ChangeOwner(long descriptor, uint user, uint group) => Find(descriptor) switch
    {
        null => Error(LinuxErrno.BadDescriptor),
        FileDescriptor file when HasOwners || file is ContentFile or SystemFile { StaysAsItIs: true } => file.SetOwner(user, group),
        DirectoryDescriptor directory => ChangeOwner(directory.Parts, HostPathOf(directory.Parts), user, group, follows: true),
        var open when HasOwners && TerminalOf(open) is { } terminal => HostKernel.SetOwner(terminal, user, group),
        _ => LeaveOwner(user, group),
    };

    /// <summary>
    /// What a user is told who may not do everything, of a file of their own: it can be given to nobody else, and stays
    /// theirs where that is asked for.
    /// </summary>
    private long LeaveOwner(uint user, uint group) =>
        (user == Unchanged || user == _user.EffectiveUser) && (group == Unchanged || group == _user.EffectiveGroup) ? 0 : Error(LinuxErrno.NotPermitted);

    /// <summary>Changes the times of a path, or, without one, of a descriptor (<c>futimens</c>).</summary>
    private long ChangeTimes(long directory, long path, long times, long flags)
    {
        if ((flags & ~AtSymbolicLinkNoFollow) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var accessed = new HostKernel.NewTime { Nanoseconds = HostKernel.NewTime.Now };
        var modified = accessed;
        if (times != 0 && !(TryReadTime(times, out accessed) && TryReadTime(times + 16, out modified)))
        {
            return Error(LinuxErrno.Invalid);
        }

        string[] parts;
        string hostPath;
        if (path != 0)
        {
            var errno = Resolve(directory, path, out parts, out hostPath, follows: (flags & AtSymbolicLinkNoFollow) == 0);
            if (errno != LinuxErrno.None)
            {
                return Error(errno);
            }
        }
        else
        {
            switch (Find((int)directory))
            {
                case null:
                    return Error((int)directory == CurrentDirectoryDescriptor ? LinuxErrno.Fault : LinuxErrno.BadDescriptor);
                case FileDescriptor file:
                    return file.SetTimes(accessed, modified);
                case DirectoryDescriptor found:
                    (parts, hostPath) = (found.Parts, HostPathOf(found.Parts));
                    break;
                case var open when TerminalOf(open) is { } terminal:
                    return HostKernel.SetTimes(terminal, accessed, modified);
                default:
                    return Error(LinuxErrno.Invalid);
            }
        }

        bool follows = (flags & AtSymbolicLinkNoFollow) == 0 || (path != 0 && EndsAsDirectory(path));
        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return ChangeTimesElsewhere(files, names, accessed, modified);
        }

        if (RefuseInReadOnly(parts, hostPath, follows) is not LinuxErrno.None and var refusal)
        {
            return Error(refusal);
        }

        return IsOfTheProgramAlone(hostPath) ? Error(LinuxErrno.NotPermitted)

            // (as anybody may whose time that is on Linux, who may write it)
            : IsDevice(hostPath) ? 0
            : HostKernel.SetTimes(hostPath, accessed, modified, follows);

        bool TryReadTime(long address, out HostKernel.NewTime time)
        {
            long nanoseconds = _memory.ReadInt64(address + 8);
            time = new() { Seconds = (nint)_memory.ReadInt64(address), Nanoseconds = (nint)nanoseconds };
            return nanoseconds is HostKernel.NewTime.Now or HostKernel.NewTime.Unchanged or (>= 0 and < NanosecondsPerSecond);
        }
    }

    private long Truncate(long path, long length)
    {
        if (length < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = Resolve(CurrentDirectoryDescriptor, path, out string[] parts, out string hostPath);
        return errno != LinuxErrno.None ? Error(errno)
            : IsElsewhere(hostPath, out var files, out string[] names) ? TruncateElsewhere(files, names, length)
            : IsDirectory(hostPath) ? Error(LinuxErrno.IsDirectory)
            : IsDevice(hostPath) ? Error(LinuxErrno.Invalid)
            : RefuseInReadOnly(parts, hostPath) is not LinuxErrno.None and var refusal ? Error(refusal)
            : HostKernel.Truncate(hostPath, length);
    }

    /// <summary>
    /// A lock of a whole file (<c>flock</c>), which the open file has and so all descriptors of it together. It is the
    /// operating system's; what waits for one does not keep other threads from the host.
    /// </summary>
    private long LockWhole(long descriptor, long operation)
    {
        const long Shared = 1, Exclusive = 2, AtOnce = 4, Free = 8;
        FileDescriptor? file = null;
        SafeFileHandle? handle = null;
        lock (_lock)
        {
            switch (Get(descriptor))
            {
                case null:
                    return Error(LinuxErrno.BadDescriptor);
                case FileDescriptor open when (operation & ~AtOnce) is Shared or Exclusive or Free:
                    file = open;
                    break;

                // (by which programs that use a serial port keep others from it)
                case var open when TerminalOf(open) is { } terminal && (operation & ~AtOnce) is Shared or Exclusive or Free:
                    handle = terminal;
                    break;
                default:
                    return Error(LinuxErrno.Invalid);
            }
        }

        // (where the locks are not the system's, the program gets every one that it asks for: see LockRange)
        return file is not null ? file.LockWhole((int)operation) : HostKernel.HasLocks ? HostKernel.LockWhole(handle!, (int)operation) : 0;
    }

    private long Link(long directory, long path, long newDirectory, long newPath, long flags)
    {
        if ((flags & ~AtSymbolicLinkFollow) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        var errno = Resolve(directory, path, out string[] fromParts, out string from, follows: (flags & AtSymbolicLinkFollow) != 0);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        errno = ResolveName(newDirectory, newPath, out string[] toParts, out string to, out var end);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (_mounts is not null && LinkWithMounts(fromParts, from, toParts, to, end, EndsAsDirectory(path)) is { } result)
        {
            return result;
        }

        using var name = Use(to);
        return end != PathEnd.Name ? Error(Path.Exists(to) ? LinuxErrno.Exists : MissingEntry(to))
            : EndsAsDirectory(path) ? Error(LinuxErrno.NotPermitted)
            : IsOfTheProgramAlone(from) || IsOfTheProgramAlone(to) || IsDevice(from) || IsDevice(to) ? Error(LinuxErrno.NotPermitted)
            : HostKernel.Link(from, to, follows: (flags & AtSymbolicLinkFollow) != 0);
    }

    /// <summary>Makes a symbolic link, which leads wherever its text says and need not lead to anything.</summary>
    /// <remarks>
    /// The host follows a link itself, by the host's paths. So a program whose root is one directory makes none that is
    /// from the root on, which would be the host's root, and none with a <c>..</c>: where that leads changes as directories
    /// are renamed, so that no look at it could tell that it stays under the root. The program is told that the file
    /// system has no such links (<c>EPERM</c>).
    /// </remarks>
    private long MakeSymbolicLink(long target, long directory, long path)
    {
        string text = _memory.ReadCString(target, 4097);
        if (text.Length is 0 or > 4095)
        {
            return Error(text.Length == 0 ? LinuxErrno.NoEntry : LinuxErrno.NameTooLong);
        }

        var errno = ResolveName(directory, path, out string[] names, out string hostPath, out var end);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsElsewhere(hostPath, out var files, out string[] rest))
        {
            long refusal = RefuseNew(files, rest);
            return refusal != 0 ? refusal : end != PathEnd.Name ? Error(LinuxErrno.NoEntry) : files.MakeSymbolicLink(rest, text);
        }

        using var name = Use(hostPath);
        if (Path.Exists(hostPath) || IsOfTheProgramAlone(hostPath) || IsDevice(hostPath))
        {
            return Error(LinuxErrno.Exists);
        }

        if (end != PathEnd.Name || !Directory.Exists(Path.GetDirectoryName(hostPath)))
        {
            return Error(MissingEntry(hostPath));
        }

        if (IsReadOnly(names))
        {
            return Error(LinuxErrno.ReadOnly);
        }

        if (_root != FileSystemRoot && (text[0] == '/' || text.Split('/').Contains("..") || Follow([], text, out _) != LinuxErrno.None))
        {
            return Error(LinuxErrno.NotPermitted);
        }

        if (OperatingSystem.IsWindows())
        {
            bool isDirectory;
            if (text[0] == '/')
            {
                errno = FollowText([], text, out string[] parts);
                if (errno != LinuxErrno.None)
                {
                    return Error(errno);
                }

                (text, isDirectory) = (HostPathOf(parts), IsDirectory(HostPathOf(parts)));
                if (IsDevice(text) || IsElsewhere(text))
                {
                    // (Windows would find nothing there)
                    return Error(LinuxErrno.NotPermitted);
                }

                text = IsOfTheProgramAlone(text) ? text : WindowsPaths.OfOtherPrograms(text) ?? text;
            }
            else if (text.Split('/').Any(static name => name is not ("" or "." or "..") && WindowsPaths.IsNoName(name)))
            {
                // (it comes from anywhere, an archive for one, and Windows would read it as it writes paths)
                return Error(LinuxErrno.Invalid);
            }
            else
            {
                isDirectory = FollowText(names[..^1], text, out string[] parts) == LinuxErrno.None && IsDirectory(HostPathOf(parts));
            }

            // (Windows has two kinds of links, for files and for directories)
            text = text.Replace('/', '\\');
            if (isDirectory)
            {
                Directory.CreateSymbolicLink(hostPath, text);
                return 0;
            }
        }

        File.CreateSymbolicLink(hostPath, text);
        return 0;

        LinuxErrno FollowText(string[] from, string text, out string[] parts)
        {
            var textEnd = PathEnd.Name;
            return _mounts is null ? Follow(from, text, out parts) : Walk(from, text, follows: false, out parts, ref textEnd);
        }
    }
}
