using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Rilica.LinuxSyscalls;

// The file systems that an application gives a program (ProgramOptions.Mounts), and what the calls that take a path do where that leads
// to one of them. A directory of the system's is only another beginning of the host's paths (HostPathOf), and all that is done there is
// done as anywhere else. What the system does not know is asked of the file system.
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// What the host's path begins with of what is in no file system of the operating system's (<see cref="IsElsewhere"/>). A call that does
    /// not look for it finds nothing: there is nothing below a device, and no program can say the name that follows, half of a
    /// surrogate. (With a zero in it, as in <see cref="OwnDevice"/>, some calls would take it for the current directory.)
    /// </summary>
    private static readonly string s_elsewhere = OperatingSystem.IsWindows() ? WindowsPaths.Root + "\ud800/" : "/dev/null/\ud800/";

    /// <summary>What is mounted, or null for a program that has the system's files and nothing else, as most have.</summary>
    private MountTable? _mounts;

    /// <summary>
    /// What is not among the system's own files: what is mounted, and what the host supplies (<see cref="SuppliedFiles"/>). Only a path to one of these
    /// is followed name by name where nothing is mounted (<see cref="IsAmongSupplied"/>).
    /// </summary>
    private MountTable? Places => _mounts ?? (_root == FileSystemRoot ? SuppliedFiles.Table : null);

    private bool IsAmongSupplied(string[] parts) => _mounts is null && Places?.Find(parts) is not null;

    // ---- What is where ----

    /// <summary>Gives the program its file systems, and the directory that it begins in.</summary>
    /// <param name="workingDirectory">A path of the program's, if it begins with a <c>/</c>, or else one of the system's; or null.</param>
    private void Mount(IDictionary<string, ProgramFileSystem> mounts, string? workingDirectory)
    {
        var asked = new List<(string Path, string[] Names, ProgramFileSystem Files)>();
        foreach (var (path, files) in mounts)
        {
            string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (!path.StartsWith('/') || names.Any(static name => name is "." or "..") || path.Contains('\0'))
            {
                throw new ArgumentException($"'{path}' is no path from the program's root, which a file system could be mounted at.");
            }

            asked.Add((path, names, files ?? throw new ArgumentException($"There is no file system for '{path}'.")));
        }

        asked.Sort(static (one, other) => one.Names.Length != other.Names.Length
            ? one.Names.Length.CompareTo(other.Names.Length) : string.CompareOrdinal(one.Path, other.Path));
        var table = _mounts = new MountTable();
        var places = new List<string[]>();
        bool isRootReplaced = asked[0].Names.Length == 0;
        if (isRootReplaced)
        {
            table.Add([], asked[0].Files);
            MountDevices(table, asked.ConvertAll(static one => one.Names));
        }
        else if (_root == FileSystemRoot)
        {
            SuppliedFiles.AddTo(table, asked.ConvertAll(static one => one.Names));
        }

        foreach (var (path, names, files) in asked)
        {
            files.Refresh();
            string[] place = MakePlace(table, path, names);
            if (places.Exists(other => other.AsSpan().SequenceEqual(place)))
            {
                throw new ArgumentException($"There is another file system at '{path}' already.");
            }

            places.Add(place);
            table.Add(place, files);
        }

        string directory = workingDirectory ?? (isRootReplaced ? "/" : CurrentDirectory);
        CurrentDirectory = directory.StartsWith('/') ? directory : Path.GetFullPath(directory);
    }

    /// <summary>
    /// What a program finds in <c>/dev</c> and <c>/proc</c> although its root is another one: a C library and most programs cannot do
    /// without. Who mounts something there has that alone, but for the descriptors of the program.
    /// </summary>
    private static void MountDevices(MountTable table, List<string[]> asked)
    {
        if (!asked.Exists(static names => names is [WindowsPaths.Devices]))
        {
            table.Add([WindowsPaths.Devices], new MemoryFileSystem(isReadOnly: true));
            foreach (string device in (ReadOnlySpan<string>)["null", "zero", "full", "random", "urandom", "tty", "ptmx", "pts", "stdin", "stdout", "stderr", "fd"])
            {
                table.Add([WindowsPaths.Devices, device], null);
            }

            table.Add([WindowsPaths.Devices, WindowsPaths.NamedMemory], new MemoryFileSystem());
        }

        if (!asked.Exists(static names => names is ["proc"]))
        {
            table.Add(["proc"], new MemoryFileSystem(isReadOnly: true));
            table.Add(["proc", "self"], new MemoryFileSystem(isReadOnly: true));
            table.Add(["proc", "self", "fd"], null);
        }
    }

    /// <summary>
    /// The names of a place where something is to be mounted, once the links on the way are followed, as <c>mount</c> does. A directory on the way that
    /// is not there is one that holds nothing else.
    /// </summary>
    private string[] MakePlace(MountTable table, string path, string[] names)
    {
        string[] place = [];
        for (int i = 0; i < names.Length; i++)
        {
            var end = PathEnd.Name;
            string[] found = [];
            var errno = IsSuppliedFile(table, [.. place, names[i]]) ? LinuxErrno.NoEntry : Walk(place, names[i], follows: true, out found, ref end);
            string hostPath = errno == LinuxErrno.None ? HostPathOf(found) : "";
            if (errno == LinuxErrno.None && IsDirectory(hostPath))
            {
                place = found;
                continue;
            }

            if (errno is not (LinuxErrno.None or LinuxErrno.NoEntry))
            {
                throw new ArgumentException($"No file system can be mounted at '{path}': {errno}.");
            }

            bool isLast = i == names.Length - 1;
            if (errno == LinuxErrno.None && DirectoryAt(hostPath) == LinuxErrno.NotDirectory)
            {
                throw new ArgumentException($"No file system can be mounted at '{path}': there is a file at '/{string.Join('/', found)}'.");
            }

            place = [.. place, names[i]];
            if (!isLast)
            {
                table.Add(place, new MemoryFileSystem(isReadOnly: true));
            }
        }

        return place;
    }

    /// <summary>Whether the host supplies something by these names that is no directory: a link of its own is not to say where an application's files are.</summary>
    private static bool IsSuppliedFile(MountTable table, string[] names) =>
        table.Find(names) is { Files: (SuppliedFiles or TimeZoneFileSystem) and var files, Names.Length: var depth }
        && files.GetStatus(names.AsSpan(depth), out var status) == 0 && !status.IsDirectory;

    /// <summary>
    /// Whether a host's path is that of what is in a file system of the application's which the operating system knows nothing of, and of what
    /// in it. What else is mounted has paths of the system's.
    /// </summary>
    private bool IsElsewhere(string hostPath, [NotNullWhen(true)] out ProgramFileSystem? files, out string[] names)
    {
        (files, names) = (null, []);
        if (Places is not { } places || !hostPath.StartsWith(s_elsewhere, StringComparison.Ordinal))
        {
            return false;
        }

        int end = hostPath.IndexOf('/', s_elsewhere.Length);
        files = places[int.Parse(hostPath.AsSpan(s_elsewhere.Length, end - s_elsewhere.Length))].Files!;
        names = end + 1 == hostPath.Length ? [] : hostPath[(end + 1)..].Split('/');
        return true;
    }

    /// <inheritdoc cref="IsElsewhere(string, out ProgramFileSystem?, out string[])"/>
    private bool IsElsewhere(string hostPath) => Places is not null && hostPath.StartsWith(s_elsewhere, StringComparison.Ordinal);

    /// <summary>The host's path of what is mounted at names, or null for the system's own files.</summary>
    private string? MountedPathOf(string[] parts) => Places?.Find(parts) switch
    {
        { Files: DirectoryFileSystem directory, Names.Length: var depth } when !IsOfDescriptor(parts) => directory.HostPathOf(parts.AsSpan(depth)),
        { Files: not null, Number: var number, Names.Length: var depth } when !IsOfDescriptor(parts) => $"{s_elsewhere}{number}/{string.Join('/', parts[depth..])}",
        _ => null,
    };

    /// <summary>Whether names are those of a descriptor of the program's, which it finds there whatever is mounted.</summary>
    private bool IsOfDescriptor(string[] parts) => FindDescriptor(parts, out _, out _);

    /// <summary>Whether names are in a directory of the system's that is mounted, whose links the system is to follow no more.</summary>
    private bool IsInMountedDirectory(string[] parts) => _mounts?.Find(parts) is { Files: DirectoryFileSystem };

    /// <summary>
    /// The error for a call that would change what is there, where a directory of the system's is mounted that can only be read: the system
    /// does not know of that.
    /// </summary>
    /// <param name="follows">Whether the call is about what a link leads to, and not the link.</param>
    private LinuxErrno RefuseInReadOnly(string[] parts, string hostPath, bool follows = true) =>
        !IsReadOnly(parts) ? LinuxErrno.None
        : (follows ? IsThere(hostPath) : IsThere(hostPath) || IsLink(hostPath)) ? LinuxErrno.ReadOnly : MissingEntry(hostPath);

    /// <summary>Whether names are in a directory of the system's that is mounted to be read alone, or of a descriptor of what is.</summary>
    private bool IsReadOnly(string[] parts) => _mounts is { } mounts && (mounts.Find(parts) is { Files: DirectoryFileSystem { IsReadOnly: true } }
        || (FindDescriptor(parts, out int number, out string[] rest) && rest.Length == 0 && Find(number) is SystemFile { StaysAsItIs: true }));

    /// <summary>Whether two paths are in two file systems, or in two places of one, between which nothing is renamed or linked.</summary>
    private bool AreApart(string[] parts, string[] others) => Places is { } mounts && mounts.Find(parts)?.Number != mounts.Find(others)?.Number;

    // ---- The way there ----

    /// <summary>
    /// Follows a path name by name, as the system does it, but with the program's names: only the host knows what is mounted where, and so where a
    /// link leads. What is behind the last name is not looked for, and need not be there.
    /// </summary>
    /// <param name="follows">Whether a link at the end is what it leads to.</param>
    /// <param name="end">How the path ends, which is then as the text of a link at its end does.</param>
    private LinuxErrno Walk(string[] from, string path, bool follows, out string[] parts, ref PathEnd end)
    {
        const int MostLinks = 40;
        parts = from;
        if (path.Length == 0)
        {
            return LinuxErrno.NoEntry;
        }

        var names = new List<string>(path[0] == '/' ? [] : from);
        var left = new Stack<string>();
        if (HasDrives && WalksAsOnWindows(from, path, out string[] whole, out var wrong))
        {
            if (wrong != LinuxErrno.None)
            {
                return wrong;
            }

            names.Clear();
            Put(whole);
        }
        else
        {
            Put(path.Split('/'));
        }

        bool isDirectory = true;
        for (int links = 0; left.TryPop(out string? name);)
        {
            if (name == "..")
            {
                if (!isDirectory && DirectoryAt(HostPathOf([.. names])) is not LinuxErrno.None and var none)
                {
                    return none;
                }

                isDirectory = true;
                names.RemoveRange(Math.Max(names.Count - 1, 0), Math.Min(names.Count, 1));
                continue;
            }

            string[] here = [.. names, name];
            if (FindDescriptor(here, out int number, out _))
            {
                KeepLock();
                if ((left.Count > 0 || follows) && DirectoryOf(number) is { } open)
                {
                    names = [.. open];
                    continue;
                }

                if (left.Count > 0)
                {
                    return Find(number) is null ? LinuxErrno.NoEntry : LinuxErrno.NotDirectory;
                }

                names = [.. here];
                break;
            }

            var errno = LookAt(ref here, isLast: left.Count == 0, follows, out isDirectory, out string? target);
            if (errno != LinuxErrno.None)
            {
                return errno;
            }

            if (target is null)
            {
                names = [.. here];
                continue;
            }

            if (target.Length == 0 || ++links > MostLinks)
            {
                return target.Length == 0 ? LinuxErrno.NoEntry : LinuxErrno.TooManyLinks;
            }

            if (left.Count == 0 && EndOf(target) is not PathEnd.Name and var asDirectory)
            {
                end = asDirectory;
            }

            if (target[0] == '/')
            {
                names.Clear();
            }

            isDirectory = true;
            Put(target.Split('/'));
        }

        parts = [.. names];
        return LinuxErrno.None;

        void Put(string[] text)
        {
            for (int i = text.Length - 1; i >= 0; i--)
            {
                if (text[i] is not ("" or "."))
                {
                    left.Push(text[i]);
                }
            }
        }
    }

    /// <summary>What is by a name on the way: what a link leads to, which is to be followed, or null.</summary>
    /// <param name="here">The names down to it, of which the last may be written another way then.</param>
    /// <param name="isDirectory">Whether it is known for one. The system says itself what is wrong with a way that leads over its files.</param>
    private LinuxErrno LookAt(ref string[] here, bool isLast, bool follows, out bool isDirectory, out string? target)
    {
        (isDirectory, target) = (false, null);
        if (OperatingSystem.IsWindows() && TakeNameOfWindows(ref here) is not LinuxErrno.None and var wrong)
        {
            return wrong;
        }

        string hostPath = HostPathOf(here);
        if (!IsElsewhere(hostPath, out var files, out string[] names))
        {
            target = (isLast && !follows) || IsLinkOfSystem(here) ? null : TargetOf(here, hostPath);
            return LinuxErrno.None;
        }

        if (files is SuppliedFiles && here is ["proc", var number] && number == _processId.ToString(CultureInfo.InvariantCulture) && !(isLast && !follows))
        {
            // (which may be one of many programs in this process, each with a number)
            target = "self";
            return LinuxErrno.None;
        }

        long result = files.GetStatus(names, out var status);
        if (result != 0)
        {
            // (the host has more in /proc than what is supplied there, for which it asks by the names: IsAuxiliaryVector)
            return (isLast || files is SuppliedFiles) && result == Error(LinuxErrno.NoEntry) ? LinuxErrno.None : (LinuxErrno)(-result);
        }

        isDirectory = status.IsDirectory;
        if ((status.Mode & ModeKind) == ModeSymbolicLink)
        {
            return isLast && !follows ? LinuxErrno.None : (LinuxErrno)(-files.ReadLink(names, out target));
        }

        return isLast ? LinuxErrno.None
            : !isDirectory ? LinuxErrno.NotDirectory
            : MayDo(in status, MayExecute) ? LinuxErrno.None : LinuxErrno.Access;
    }

    /// <summary>Whether names are of a link that the system follows to something else than its text says: what another process has open.</summary>
    private static bool IsLinkOfSystem(string[] here) => here is ["proc", _, "fd", _] or ["proc", _, "task", _, "fd", _];

    /// <summary>What a link among the system's files leads to, or null for what is none.</summary>
    private string? TargetOf(string[] here, string hostPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return IsDevice(hostPath) ? null : HostKernel.LinkTargetOf(hostPath);
        }

        if (IsOfTheProgramAlone(hostPath) || IsDevice(hostPath)
            || new FileInfo(hostPath) is not { Attributes: var attributes and not (FileAttributes)(-1) } || (attributes & FileAttributes.ReparsePoint) == 0)
        {
            return null;
        }

        return LinkTargetOf("", here, hostPath);
    }

    /// <summary>Takes a path that the user of Windows has written, or its <c>nul</c>, for the names that it is of.</summary>
    private bool WalksAsOnWindows(string[] from, string path, out string[] whole, out LinuxErrno errno)
    {
        (whole, errno) = ([], LinuxErrno.None);
        if (!path.Equals("nul", StringComparison.OrdinalIgnoreCase) && !(_windowsUser?.FindIn(path, from).End > 0))
        {
            return false;
        }

        if (path.Equals("nul", StringComparison.OrdinalIgnoreCase) && _windowsUser?.NamesNull == false)
        {
            return false;
        }

        errno = Follow(from, path, out whole);
        return true;
    }

    /// <summary>
    /// Checks the last of names on Windows, and has it written as the drive or the directory has it. What is in a file system that the system
    /// knows nothing of may have any name.
    /// </summary>
    private LinuxErrno TakeNameOfWindows(ref string[] here)
    {
        var mount = Places?.Find(here);
        if (mount is { Files: not (null or DirectoryFileSystem) } || (mount is not null && mount.Names.Length == here.Length))
        {
            return LinuxErrno.None;
        }

        if (mount is { Files: not null })
        {
            return WindowsPaths.IsNoName(here[^1]) ? LinuxErrno.Invalid : TakeLongNames(here, known: 0);
        }

        var errno = WindowsPaths.Follow(here[..^1], here[^1], default, out here);
        return errno != LinuxErrno.None ? errno
            : _windowsUser?.MayAsk(here) == false ? LinuxErrno.NoEntry
            : TakeLongNames(here, known: 0);
    }

    // ---- What may be done there ----

    private const int MayRead = 4, MayWrite = 2, MayExecute = 1;

    /// <summary>
    /// Whether the program may do something with what is in a file system that the operating system knows nothing of, by its mode and its owner. The
    /// further groups of the user are not looked at.
    /// </summary>
    private bool MayDo(in HostKernel.FileStatus status, int asked)
    {
        const int AnyoneExecutes = 0x49;
        if (_user.EffectiveUser == 0)
        {
            return status.IsDirectory || (asked & MayExecute) == 0 || (status.Mode & AnyoneExecutes) != 0;
        }

        int shift = IsOwn(in status) ? 6 : status.Group == OwnUser || status.Group == _user.EffectiveGroup ? 3 : 0;
        return ((status.Mode >> shift) & asked) == asked;
    }

    private bool IsOwn(in HostKernel.FileStatus status) => status.User == OwnUser || status.User == _user.EffectiveUser;

    /// <summary>The same as an error for what is open.</summary>
    private long Refuse(OpenedFile file, FileAccess access) =>
        file.GetStatus(out var status) is < 0 and var error ? error
        : MayDo(in status, ((access & FileAccess.Read) != 0 ? MayRead : 0) | ((access & FileAccess.Write) != 0 ? MayWrite : 0)) ? 0 : Error(LinuxErrno.Access);

    /// <summary>An error where the program may not change the mode or the times of what is another user's.</summary>
    private long RefuseChangeOf(OpenedFile file) => file.GetStatus(out var status) is < 0 and var error ? error : RefuseChangeOf(in status);

    private long RefuseChangeOf(in HostKernel.FileStatus status) => _user.EffectiveUser == 0 || IsOwn(in status) ? 0 : Error(LinuxErrno.NotPermitted);

    /// <summary>An error where the program may not give what it has to somebody.</summary>
    private long RefuseOwner(uint user, uint group) => HasOwners && _user.EffectiveUser == 0 ? 0 : LeaveOwner(user, group);

    /// <summary>An error where a name cannot be made or taken away, whatever is by it: the directory that it is in is not there, or not the program's to change.</summary>
    private long RefuseName(ProgramFileSystem files, string[] names, bool isThere)
    {
        if (names.Length == 0)
        {
            return Error(LinuxErrno.Busy);
        }

        long result = files.GetStatus(names.AsSpan(0, names.Length - 1), out var directory);
        return result != 0 ? result
            : !directory.IsDirectory ? Error(LinuxErrno.NotDirectory)
            : !isThere && ProgramFileSystem.IsTooLong(names[^1]) ? Error(LinuxErrno.NameTooLong)
            : files.IsReadOnly ? Error(LinuxErrno.ReadOnly)
            : MayDo(in directory, MayWrite | MayExecute) ? 0 : Error(LinuxErrno.Access);
    }

    /// <summary>The same as <see cref="ModeOfNew"/>, but with what the process's own mask takes from it: no system does that here.</summary>
    private int ModeOfNewElsewhere(long permissions)
    {
        int mode = ModeOfNew(permissions, out bool hasMask);
        return hasMask ? mode : mode & ~(_maskOfProcess ??= HostKernel.CreationMask);
    }

    /// <summary>(It is asked for once, since that takes far longer than to make a file.)</summary>
    private int? _maskOfProcess;

    // ---- What the calls do there ----

    /// <summary>Opens what is there: 0, or an error (<see cref="FindToOpen"/>).</summary>
    private long OpenElsewhere(
        ProgramFileSystem files, string[] names, string[] parts, PathEnd end, long flags, long permissions, bool followsLink, out Descriptor? opened)
    {
        opened = null;
        bool create = (flags & OpenCreate) != 0, exclusive = create && (flags & OpenExclusive) != 0, truncate = (flags & OpenTruncate) != 0;
        bool write = (flags & OpenAccessMode) != 0, read = (flags & OpenAccessMode) != OpenWriteOnly;
        if ((flags & OpenAccessMode) == OpenAccessMode)
        {
            return Error(LinuxErrno.Invalid);
        }

        long result = files.GetStatus(names, out var status);
        if (create && end == PathEnd.Slash)
        {
            // What is made here is a file, whatever there is
            return result == 0 || RefuseName(files, names, isThere: false) is 0 or -(long)LinuxErrno.Access or -(long)LinuxErrno.ReadOnly
                ? Error(LinuxErrno.IsDirectory) : result;
        }

        if (result == Error(LinuxErrno.NoEntry) && create)
        {
            result = RefuseName(files, names, isThere: false);
            if (result != 0)
            {
                return result;
            }
        }
        else if (result != 0)
        {
            return result;
        }
        else if (exclusive)
        {
            return Error(LinuxErrno.Exists);
        }
        else if ((status.Mode & ModeKind) == ModeSymbolicLink)
        {
            return Error(followsLink ? LinuxErrno.NoEntry : (flags & OpenDirectory) != 0 ? LinuxErrno.NotDirectory : LinuxErrno.TooManyLinks);
        }
        else if (status.IsDirectory)
        {
            if (write || create || truncate)
            {
                return Error(LinuxErrno.IsDirectory);
            }

            opened = MayDo(in status, MayRead) ? new DirectoryDescriptor(parts) : null;
            return opened is null ? Error(LinuxErrno.Access) : 0;
        }
        else if ((flags & OpenDirectory) != 0)
        {
            return Error(LinuxErrno.NotDirectory);
        }
        else if ((write || truncate) && files.IsReadOnly)
        {
            return Error(LinuxErrno.ReadOnly);
        }
        else if (!MayDo(in status, (read ? MayRead : 0) | (write || truncate ? MayWrite : 0)))
        {
            return Error(LinuxErrno.Access);
        }

        var mode = exclusive ? FileMode.CreateNew
            : truncate ? create ? FileMode.Create : FileMode.Truncate
            : create ? FileMode.OpenOrCreate : FileMode.Open;
        var access = read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read;
        result = files.Open(names, mode, access, create ? ModeOfNewElsewhere(permissions) : 0, out var file);
        if (result < 0)
        {
            return result;
        }

        opened = new ContentFile(this, file!, parts, access, flags);
        return 0;
    }

    private long StatElsewhere(ProgramFileSystem files, string[] names, long buffer)
    {
        long result = files.GetStatus(names, out var status);
        if (result == 0)
        {
            WriteStat(buffer, in status);
        }

        return result;
    }

    private long AccessElsewhere(ProgramFileSystem files, string[] names, int mode)
    {
        long result = files.GetStatus(names, out var status);
        return result != 0 ? result
            : (mode & MayWrite) != 0 && files.IsReadOnly ? Error(LinuxErrno.ReadOnly)
            : MayDo(in status, mode & (MayRead | MayWrite | MayExecute)) ? 0 : Error(LinuxErrno.Access);
    }

    private long ChangeModeElsewhere(ProgramFileSystem files, string[] names, int mode) =>
        files.GetStatus(names, out var status) is < 0 and var missing ? missing
        : files.IsReadOnly ? Error(LinuxErrno.ReadOnly)
        : RefuseChangeOf(in status) is < 0 and var error ? error
        : files.SetMode(names, mode);

    private long ChangeOwnerElsewhere(ProgramFileSystem files, string[] names, uint user, uint group) =>
        files.GetStatus(names, out _) is < 0 and var missing ? missing
        : files.IsReadOnly ? Error(LinuxErrno.ReadOnly)
        : RefuseOwner(user, group) is < 0 and var error ? error
        : files.SetOwner(names, user, group);

    private long ChangeTimesElsewhere(ProgramFileSystem files, string[] names, HostKernel.NewTime accessed, HostKernel.NewTime modified)
    {
        long result = files.GetStatus(names, out var status);
        if (result != 0 || files.IsReadOnly)
        {
            return result != 0 ? result : Error(LinuxErrno.ReadOnly);
        }

        // (who may write a file may say that it was changed just now, and who has it anything)
        bool areNow = accessed.Nanoseconds == HostKernel.NewTime.Now && modified.Nanoseconds == HostKernel.NewTime.Now;
        result = areNow && MayDo(in status, MayWrite) ? 0 : RefuseChangeOf(in status);
        return result == 0 ? files.SetTimes(names, accessed, modified) : areNow ? Error(LinuxErrno.Access) : result;
    }

    private long TruncateElsewhere(ProgramFileSystem files, string[] names, long length)
    {
        long result = files.GetStatus(names, out var status);
        if (result != 0 || status.IsDirectory || files.IsReadOnly || !MayDo(in status, MayWrite))
        {
            return result != 0 ? result : Error(status.IsDirectory ? LinuxErrno.IsDirectory : files.IsReadOnly ? LinuxErrno.ReadOnly : LinuxErrno.Access);
        }

        result = files.Open(names, FileMode.Open, FileAccess.Write, 0, out var file);
        using (file)
        {
            return result < 0 ? result : file!.SetLength(length);
        }
    }

    /// <summary>An error where nothing can be made by a name, or 0.</summary>
    private long RefuseNew(ProgramFileSystem files, string[] names) => files.GetStatus(names, out _) switch
    {
        0 => Error(LinuxErrno.Exists),
        var result when result == Error(LinuxErrno.NoEntry) => RefuseName(files, names, isThere: false),
        var result => result,
    };

    /// <summary>Makes an empty file. There are no pipes, sockets and devices.</summary>
    private long MakeNodeElsewhere(ProgramFileSystem files, string[] names, int kind, long mode)
    {
        long result = RefuseNew(files, names);
        if (result != 0 || kind is not (0 or ModeRegularFile))
        {
            return result != 0 ? result : Error(LinuxErrno.NotPermitted);
        }

        result = files.Open(names, FileMode.CreateNew, FileAccess.Write, ModeOfNewElsewhere(mode), out var file);
        file?.Dispose();
        return Math.Min(result, 0);
    }

    private long UnlinkElsewhere(ProgramFileSystem files, string[] names, PathEnd end, bool isDirectory)
    {
        long result = files.GetStatus(names, out var status);
        if (result != 0)
        {
            return result;
        }

        if (end != PathEnd.Name && !isDirectory)
        {
            return Error(status.IsDirectory ? LinuxErrno.IsDirectory : LinuxErrno.NotDirectory);
        }

        result = RefuseName(files, names, isThere: true);
        return result != 0 ? result : files.Remove(names, isDirectory);
    }

    /// <summary>Gives something another name in the same file system.</summary>
    private long RenameElsewhere(ProgramFileSystem files, string[] from, string[] to, bool isDirectoryAsked, bool replaces)
    {
        long result = files.GetStatus(from, out var status);
        if (result != 0 || (isDirectoryAsked && !status.IsDirectory))
        {
            return result != 0 ? result : Error(LinuxErrno.NotDirectory);
        }

        result = RefuseName(files, from, isThere: true);
        if (result == 0)
        {
            result = RefuseName(files, to, isThere: false);
        }

        return result != 0 ? result : files.Rename(from, to, replaces);
    }

    /// <summary>Gives a file one more name, or tells why that cannot be; null where the system does it as without any mounts.</summary>
    private long? LinkWithMounts(string[] fromParts, string from, string[] toParts, string to, PathEnd end, bool isDirectoryAsked)
    {
        if (IsElsewhere(from, out var files, out string[] fromNames) && files.GetStatus(fromNames, out _) is < 0 and var missing)
        {
            return missing;
        }

        if (AreApart(fromParts, toParts))
        {
            return files is null && !IsThere(from) && !IsLink(from) ? Error(MissingEntry(from)) : Error(LinuxErrno.OtherDevice);
        }

        if (files is null)
        {
            // (what is there already is told first)
            return RefuseInReadOnly(fromParts, from, follows: false) is not LinuxErrno.None and var refusal
                ? Error(refusal == LinuxErrno.ReadOnly && Path.Exists(to) ? LinuxErrno.Exists : refusal) : null;
        }

        return !IsElsewhere(to, out _, out string[] toNames) ? Error(LinuxErrno.OtherDevice)
            : end != PathEnd.Name ? RefuseNew(files, toNames) is not 0 and var error ? error : Error(LinuxErrno.NoEntry)
            : isDirectoryAsked ? Error(LinuxErrno.NotPermitted)
            : LinkElsewhere(files, fromNames, toNames);
    }

    private long LinkElsewhere(ProgramFileSystem files, string[] from, string[] to)
    {
        long result = files.GetStatus(from, out var status);
        if (result != 0)
        {
            return result;
        }

        result = RefuseNew(files, to);
        return result != 0 ? result : status.IsDirectory ? Error(LinuxErrno.NotPermitted) : files.Link(from, to);
    }

    /// <summary>The names in a directory, of whichever file system: what is in it, and what is mounted there. 0, or an error.</summary>
    private long ListWithMounts(string[] directory, string hostPath, out IEnumerable<string> entries)
    {
        entries = [];
        IEnumerable<string> found;
        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            if (files.List(names, out var list) is < 0 and var error)
            {
                return error;
            }

            found = list;
        }
        else
        {
            found = IsOfTheProgramAlone(hostPath) ? WindowsPaths.EntriesOf(hostPath) : new DirectoryInfo(hostPath).EnumerateFileSystemInfos().Select(static entry => entry.Name);
        }

        // (of what the program finds without any mounts, not all is there on each system)
        var mounted = Places!.NamesIn(directory).Where(name =>
            HostPathOf([.. directory, name]) is var place && (IsElsewhere(place) || IsOfTheProgramAlone(place) || IsDevice(place) || Path.Exists(place)));
        entries = found.Union(mounted, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return 0;
    }
}
