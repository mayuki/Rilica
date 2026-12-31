using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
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
        OpenNoTerminal = 0x100, OpenTruncate = 0x200, OpenAppend = 0x400, OpenDirectory = 0x4000, OpenNoFollow = 0x8000, OpenCloseOnExecute = 0x80000;

    private const int ModeFifo = 0x1000, ModeCharacterDevice = 0x2000, ModeDirectory = 0x4000, ModeRegularFile = 0x8000,
        ModeSymbolicLink = 0xa000, ModeKind = 0xf000;
    private const byte EntryOfAnyKind = 0, EntryCharacterDevice = 2, EntryDirectory = 4, EntryRegularFile = 8, EntrySymbolicLink = 10;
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

    /// <summary>The same as it begins the host's paths.</summary>
    private string _hostRoot = "";

    /// <summary>A number that no lower one than is free.</summary>
    private int _lowestFree;

    private abstract class Descriptor : IDisposable
    {
        /// <summary>How many programs have it, and who holds it for one that is about to begin.</summary>
        private int _holders = 1;

        /// <summary>Whether it is of the process, or of who made the host, and there is no less of it when the program is done with it.</summary>
        public virtual bool StaysOpen => false;

        /// <summary>Has one more program have it, which another one starts, or keeps it until that has begun (<see cref="Release"/>).</summary>
        public void Share() => Interlocked.Increment(ref _holders);

        /// <summary>Is told that a program has it no more by any number. What nobody has any more is closed.</summary>
        public void Leave(LinuxSyscallHost host)
        {
            bool isLast = Volatile.Read(ref _holders) == 1;
            (this as FileDescriptor)?.EndLocks(staysOpen: !isLast, host.LockingProgram);
            Release();
        }

        /// <summary>Is told that somebody has it no more who has locked nothing.</summary>
        public void Release()
        {
            if (Interlocked.Decrement(ref _holders) == 0)
            {
                Dispose();
            }
        }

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

        /// <summary>By what the program reads and writes the stream of an application that it runs in, or null for the stream itself.</summary>
        public StreamChannel? Channel { get; init; }

        /// <summary>
        /// The system's descriptor, where that is used and not the stream: a signal ends a wait for it. A terminal has it whichever
        /// stream it is, and is most often open for both ways: a program that shows page by page reads the keys from its standard error.
        /// </summary>
        public SafeFileHandle? Handle { get; init; }

        /// <summary>Whether it is of the console of Windows that the process is in, which is open for both ways like any terminal.</summary>
        public bool IsConsole { get; init; }

        public bool CanRead => IsConsole || (IsTerminal && Handle is not null ? Access != FileAccess.Write : Stream.CanRead);
        public bool CanWrite => IsConsole || (IsTerminal && Handle is not null ? Access != FileAccess.Read : Stream.CanWrite);

        /// <summary>What the process may do with a terminal of its own.</summary>
        private FileAccess Access => _access ??= HostKernel.GetAccess(Handle!);

        private FileAccess? _access;

        /// <summary>
        /// Whether the program would not wait for something to read. (The process's own is not changed, which other code and other
        /// processes read too.)
        /// </summary>
        public bool IsNonBlocking
        {
            get => Channel?.IsNonBlocking ?? field;
            set
            {
                if (value && IsTerminal && Handle is not null)
                {
                    _impatient ??= HostKernel.OpenImpatiently(Handle);
                }

                field = value;
                Channel?.IsNonBlocking = value;
            }
        }

        /// <summary>
        /// The terminal by a descriptor of its own that does not wait, for as long as the program would not, or null: only the system knows
        /// what a terminal has for who does not wait, and whether it stands still.
        /// </summary>
        public SafeFileHandle? Impatient => IsNonBlocking ? _impatient : null;

        private SafeFileHandle? _impatient;

        /// <summary>Whether the program has closed it. With the lock of the channel, which alone asks for it.</summary>
        public bool IsClosed { get; set; }

        public override bool StaysOpen => true;

        public override void Dispose()
        {
            Channel?.Close(this);
            _impatient?.Dispose();
        }
    }

    private sealed class DirectoryDescriptor(string[] parts) : Descriptor
    {
        /// <summary>The names from the root down to this directory.</summary>
        public string[] Parts { get; } = parts;

        /// <summary>
        /// The entries as they were when the program began to read them: a place among them is a number. Both are read and
        /// changed with a lock on this, which nobody takes who has the host's.
        /// </summary>
        public List<(string Name, byte Type)>? Entries { get; set; }
        public long Position { get; set; }
    }

    /// <summary>
    /// The <see cref="RootDirectory"/> of a program that has all files that its process has, by the process's own paths.
    /// On Windows, whose drives are in no directory, the program finds them in its <c>/</c>: <c>C:\data</c> is
    /// <c>/C:/data</c>, a share of another machine <c>/UNC/server/share</c>, and <c>/tmp</c> the directory for temporary
    /// files. A library also takes paths as Windows writes them, and a program (<see cref="Run"/>) those that are in its
    /// <see cref="Arguments"/> or <see cref="EnvironmentVariables"/>, of which it finds a whole path written as Linux has it.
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
            _hostRoot = _root is not null && OperatingSystem.IsWindows() ? WindowsPaths.AsItIs(_root) : _root ?? "";
            _currentDirectory = [];
        }
    }

    /// <summary>The program's current directory, as a path of the program's own (<c>/home</c>).</summary>
    public string CurrentDirectory
    {
        get => "/" + string.Join('/', _currentDirectory);
        set
        {
            var end = PathEnd.Name;
            var errno = Follow([], value, null, out string[] parts);

            // (what is mounted is in no drive of Windows', and need not have a name that is one there. A path of the program's is followed as it
            // is: Follow takes a link away with a ".." behind it, whatever that leads to)
            if ((_mounts is not null || IsAmongSupplied(parts)) && (errno == LinuxErrno.None || value.StartsWith('/')))
            {
                errno = Walk([], value.StartsWith('/') ? value : "/" + string.Join('/', parts), follows: true, out parts, ref end);
            }

            _currentDirectory = errno == LinuxErrno.None && IsDirectory(HostPathOf(parts)) ? parts
                : throw new DirectoryNotFoundException($"The program's directory '{value}' does not exist under its root.");
        }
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
                descriptor.Leave(this);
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

    /// <summary>
    /// Whether <c>/dev/shm</c>, by which C libraries have memory with a name, is a directory of the host's own
    /// (<see cref="HostKernel.MakeDirectoryOfNamedMemory"/>) where the program has all files: macOS has none. Windows has none either,
    /// and there it always is.
    /// </summary>
    internal bool HasOwnNamedMemory { get; set; } = OperatingSystem.IsMacOS() && HostKernel.HasStatus;

    private bool IsOfNamedMemory(string[] parts) =>
        parts is [WindowsPaths.Devices, WindowsPaths.NamedMemory, ..] && (HasDrives || (HasOwnNamedMemory && _root == FileSystemRoot));

    /// <summary>Whether a directory is not the program's to remove or to rename: its root, and what Linux has mounted.</summary>
    private bool IsMounted(string[] parts) => parts.Length == 0 || (parts.Length == 2 && IsOfNamedMemory(parts)) || Places?.IsOnWay(parts) == true;

    private string HostPathOf(string[] parts) =>
        MountedPathOf(parts) is { } mounted ? mounted :
        IsOfNamedMemory(parts) && HostKernel.MakeDirectoryOfNamedMemory() is { } directory ? Path.Join([directory, .. parts[2..]]) :
        HasDrives ? WindowsPaths.HostPathOf(parts, HostKernel.TemporaryDirectory) :
        parts.Length == 0 ? _hostRoot :
        FindDescriptor(parts, out int number, out string[] rest) ? HostPathOf(number, rest) :
        Path.Join(_hostRoot, string.Join(Path.DirectorySeparatorChar, parts));

    /// <summary>
    /// Whether names are those by which the system has the descriptors of the process that asks (<c>/dev/stdout</c>,
    /// <c>/proc/self/fd/1</c>), and of which one. The system would take the number for one of the process's, which the
    /// program's is not: it may be a file of .NET's own.
    /// </summary>
    /// <param name="rest">The names behind it, which only a directory has.</param>
    private bool FindDescriptor(string[] parts, out int number, out string[] rest)
    {
        (number, rest) = (-1, []);
        if (HasDrives || _root != FileSystemRoot)
        {
            return false;
        }

        if (parts is ["dev", "stdin" or "stdout" or "stderr", ..])
        {
            (number, rest) = (parts[1] switch { "stdin" => 0, "stdout" => 1, _ => 2 }, parts[2..]);
            return true;
        }

        int count = parts is ["dev", "fd", ..] ? 2 : parts is ["proc", _, "fd", ..] ? 3 : parts is ["proc", _, "task", _, "fd", ..] ? 5 : 0;
        if (count == 0 || parts.Length == count || !AreDescriptors(parts.AsSpan(0, count)))
        {
            return false;
        }

        // (there is none by any other name: "01", "x")
        (number, rest) = (int.TryParse(parts[count], out int parsed) && parsed.ToString() == parts[count] ? parsed : -1, parts[(count + 1)..]);
        return true;
    }

    /// <summary>Whether names are those of a directory that has the descriptors of the process that asks.</summary>
    private bool AreDescriptors(ReadOnlySpan<string> parts)
    {
        return !HasDrives && _root == FileSystemRoot && (parts is ["dev", "fd"] || (OperatingSystem.IsLinux()
            && (parts is ["proc", var process, "fd"] ? process is "self" or "thread-self" || IsThread(process)
                : parts is ["proc", var one, "task", var thread, "fd"] && (one is "self" or "thread-self" || IsThread(one)) && IsThread(thread))));
    }

    /// <summary>Whether the system has a thread of this process by a number, which is the process's own for the first.</summary>
    private static bool IsThread(string number) => char.IsAsciiDigit(number[0]) && Directory.Exists("/proc/self/task/" + number);

    /// <summary>
    /// Takes names that have a descriptor of the program's behind a link (<c>here/5</c>, where <c>here</c> leads to
    /// <c>/proc/self/fd</c>) for those that it is found by. A name that is itself a link to a descriptor, with more names
    /// behind it, stays unknown: every name of every path would have to be asked for. The auxiliary vector is found so as well.
    /// </summary>
    /// <returns>Whether there is one, also where a directory's own names are now in place of its number.</returns>
    private bool TakeDescriptorBehindLink(ref string[] parts)
    {
        if (HasDrives || _root != FileSystemRoot)
        {
            return false;
        }

        bool isThere = false;
        for (int i = 1; i < parts.Length; i++)
        {
            if (FindDescriptor(parts, out int number, out string[] rest))
            {
                isThere = true;
                KeepLock();
                if (rest.Length == 0 || DirectoryOf(number) is not { } open)
                {
                    return true;
                }

                (parts, i) = ([.. open, .. rest], open.Length);
            }

            // Every path comes by here. Few have a number in them, and of these one question tells nearly all others
            if ((!parts[i].AsSpan().ContainsAnyExceptInRange('0', '9') || parts[i] == AuxiliaryVector) && HostPathOf(parts[..i]) is var directory
                && HostKernel.IsWhereDescriptorsAre(directory) && RealNamesOf(directory) is { } real)
            {
                string[] names = [.. real, .. parts[i..]];
                if (FindDescriptor(names, out _, out _) || IsAuxiliaryVector(names))
                {
                    (parts, i, isThere) = (names, real.Length, true);
                }
            }
        }

        return isThere;
    }

    /// <summary>The names from the root down to a directory that no link is among, or null for one that is not there.</summary>
    private static string[]? RealNamesOf(string directory) => HostKernel.RealPathOf(directory)?.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Follows a link that leads to a descriptor of the program's (<c>access.log</c> to <c>/dev/stdout</c>, as images of
    /// containers have it), and leaves any other to the system. That would take the number for one of the process's here
    /// too, and a <c>truncate</c> would cut off a file of .NET's.
    /// </summary>
    /// <param name="end">How the path ends, which is then as the link's own text does.</param>
    private LinuxErrno FollowToDescriptor(ref string[] parts, ref string hostPath, ref PathEnd end)
    {
        const int MostLinks = 40;
        if (HasDrives || _root != FileSystemRoot)
        {
            return LinuxErrno.None;
        }

        var (names, path, ending, leadsThere) = (parts, hostPath, end, false);
        for (int links = 0; !FindDescriptor(names, out _, out _) && HostKernel.LinkTargetOf(path) is { } target; links++)
        {
            if (links == MostLinks)
            {
                return LinuxErrno.TooManyLinks;
            }

            // (a ".." in it leaves the directory that the link really is in, by whatever links the path came there)
            string[] directory = names[..^1];
            if (!target.StartsWith('/') && target.Contains(".."))
            {
                if (RealNamesOf(HostPathOf(directory)) is not { } real)
                {
                    return LinuxErrno.NoEntry;
                }

                directory = real;
            }

            if (Follow(directory, target, out names) is not LinuxErrno.None and var errno)
            {
                return errno;
            }

            leadsThere |= TakeDescriptorBehindLink(ref names);
            path = HostPathOf(ref names, follows: true);
            ending = EndOf(target) is not PathEnd.Name and var asDirectory ? asDirectory : ending;
            if (leadsThere)
            {
                (parts, hostPath, end) = (names, path, ending);
            }
        }

        return LinuxErrno.None;
    }

    /// <summary>Where the system has what a descriptor of the program's is of, or a path of nothing.</summary>
    private string HostPathOf(int number, string[] rest) => Find(number) switch
    {
        null => HostKernel.PathsOfDescriptors + "none",
        DirectoryDescriptor directory => string.Join('/', [HostPathOf(directory.Parts), .. rest]),

        // (which is behind no directory, as Linux says of a file's too. macOS says of its own that there is nothing)
        _ when rest.Length > 0 => "/dev/null/none",
        { } open => NumberOfTheSystem(open) is { } own ? HostKernel.PathsOfDescriptors + own : OwnDevice + number,
    };

    /// <summary>
    /// The same as <see cref="HostPathOf(string[])"/>, where the names are to be used again: a directory of a number is
    /// known by its own names from here on, since the number may be another's by then.
    /// </summary>
    /// <param name="follows">Whether a link at the end is what it leads to, as each of the system's names of a number is one.</param>
    private string HostPathOf(ref string[] parts, bool follows)
    {
        bool isOfDescriptor = FindDescriptor(parts, out int number, out string[] rest);
        if (isOfDescriptor || (HasDrives && parts is ["dev", ..] && WindowsPaths.DescriptorAt(HostPathOf(parts)) is not null))
        {
            KeepLock();
        }

        if (isOfDescriptor && DirectoryOf(number) is { } open)
        {
            if (rest.Length == 0 && !follows)
            {
                // Another link to a directory, since the process has no descriptor of this one: the system says of both that
                // nobody can take them away or rename them. (macOS has no links in /dev/fd, where nothing can be made)
                return OperatingSystem.IsLinux() ? "/proc/self/cwd" : "/dev/fd/none";
            }

            parts = [.. open, .. rest];
        }

        return HostPathOf(parts);
    }

    /// <summary>
    /// Keeps the host's lock until the call is over (<see cref="GiveLockBack"/>), which has a path of a descriptor of the
    /// program's: if another thread closed that, the number in the path would soon be something else's.
    /// </summary>
    private void KeepLock()
    {
        if (!_lock.IsHeldByCurrentThread)
        {
            _lock.Enter();
        }
    }

    /// <summary>For the end of a call that began without the lock.</summary>
    private void GiveLockBack()
    {
        if (_lock.IsHeldByCurrentThread)
        {
            _lock.Exit();
        }
    }

    /// <summary>The number that a descriptor of the program's has in the process, or null for one that the host alone has.</summary>
    private static int? NumberOfTheSystem(Descriptor open) =>
        open is StreamDescriptor { IsOfTheSystem: true } standard ? standard.Number : (int?)HandleOfTheSystem(open)?.DangerousGetHandle();

    /// <summary>The same as what is closed with it, or null where that is never closed too.</summary>
    private static SafeHandle? HandleOfTheSystem(Descriptor open) => open switch
    {
        SystemFile file => file.Handle,
        SystemDescriptor { Signals: null } system => system.Underlying.SystemHandle,
        _ => null,
    };

    /// <summary>
    /// The names from the root down of the directory that a descriptor of the program's is of, or null for what is none. A
    /// standard stream may be one too (<c>program &lt; directory</c>).
    /// </summary>
    private string[]? DirectoryOf(int number) => Find(number) switch
    {
        DirectoryDescriptor directory => directory.Parts,
        { } open when NumberOfTheSystem(open) is { } own && HostKernel.IsDirectory(HostKernel.PathsOfDescriptors + own) =>
            (HostKernel.PathOf(own) ?? "/dev/null/none").Split('/', StringSplitOptions.RemoveEmptyEntries),
        _ => null,
    };

    /// <summary>What a path begins with that no system has: that of a descriptor whose number follows, which the host alone knows.</summary>
    private const string OwnDevice = "\0fd/";

    /// <summary>Whether a path is a directory's, one of Windows' or one that only the program has.</summary>
    private bool IsDirectory(string hostPath) => IsOfTheProgramAlone(hostPath)
        || (IsElsewhere(hostPath, out var files, out string[] names) ? files.GetStatus(names, out var status) == 0 && status.IsDirectory : HostKernel.IsDirectory(hostPath));

    /// <summary>
    /// Whether a host's path is that of a directory which only the program has. (A root that is one directory may be given
    /// with the same beginning, <c>\\?\C:\data</c>, and all in it are files of Windows'.)
    /// </summary>
    private bool IsOfTheProgramAlone(string hostPath) => HasDrives && WindowsPaths.IsOfTheProgramAlone(hostPath);

    /// <summary>
    /// Whether a host's path is that of a descriptor of the program's (<c>/dev/stdout</c>), which Linux has as a file, or on Windows of a device
    /// (<see cref="WindowsPaths.DeviceAt"/>).
    /// </summary>
    private bool IsDevice(string hostPath) => HasDrives ? WindowsPaths.IsDevice(hostPath) : hostPath.StartsWith(OwnDevice, StringComparison.Ordinal);

    /// <summary>The descriptor that such a path is that of, or null for a device.</summary>
    private int? DescriptorAt(string hostPath) =>
        HasDrives ? WindowsPaths.DescriptorAt(hostPath) : int.Parse(hostPath.AsSpan(OwnDevice.Length));

    /// <summary>
    /// Follows a path name by name from a directory of the program's. One that would leave the root is refused, also
    /// where Linux would stay at the root (<c>/..</c>), and one with a name that no file of the host's can have is
    /// <see cref="LinuxErrno.Invalid"/>.
    /// </summary>
    private LinuxErrno Follow(string[] from, string path, out string[] parts) => Follow(from, path, _windowsUser, out parts);

    /// <param name="user">Whose paths may be written as on Windows, or null where the path is one of C# code's.</param>
    private LinuxErrno Follow(string[] from, string path, WindowsUser? user, out string[] parts)
    {
        parts = [];
        if (path.Length == 0 || _root is null)
        {
            return LinuxErrno.NoEntry;
        }

        if (HasDrives)
        {
            if (path.Equals("nul", StringComparison.OrdinalIgnoreCase) && user?.NamesNull != false)
            {
                parts = WindowsPaths.NullDevice;
                return LinuxErrno.None;
            }

            var written = user is null ? WindowsPaths.FindOfCSharp(path, CurrentDirectory) : user.FindIn(path, from);
            var errno = WindowsPaths.Follow(from, path, written, out parts);
            if (errno != LinuxErrno.None || user?.MayAsk(parts) == false)
            {
                return errno == LinuxErrno.None ? LinuxErrno.NoEntry : errno;
            }

            int known = user is null ? parts.Length
                : written.End > 0 && WindowsPaths.Follow(from, path[..written.End], written, out string[] named) == LinuxErrno.None ? parts.AsSpan().CommonPrefixLength(named)
                : 0;
            return TakeLongNames(parts, known);
        }

        List<string> names = path[0] == '/' ? [] : [.. from];
        foreach (string name in path.Split('/'))
        {
            switch (name)
            {
                case "" or ".":
                    break;

                case "..":
                    if (names.Count > 0)
                    {
                        names.RemoveAt(names.Count - 1);
                    }
                    else if (_root != FileSystemRoot)
                    {
                        return LinuxErrno.Access;
                    }

                    // (the system's own root is its own parent, and nothing is above it that a program could get to)
                    break;

                default:
                    // (a name is one name on the host too: no separator of the host's that the program's path has not)
                    if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar) || (OperatingSystem.IsWindows() && WindowsPaths.IsNoName(name)))
                    {
                        return LinuxErrno.Invalid;
                    }

                    names.Add(name);
                    break;
            }
        }

        parts = [.. names];
        return OperatingSystem.IsWindows() ? TakeLongNames(parts, known: 0) : LinuxErrno.None;
    }

    /// <summary>
    /// Puts the names in a path that Windows' file systems make for others (<c>LONGNA~1</c>) back into those that they are
    /// made for. A user and C# code have paths with such names in them; anywhere else nothing is found by one, since the
    /// program has not learnt of it: it may be one that a server refuses to everybody.
    /// </summary>
    /// <param name="known">How many of the names it is known of who wrote them.</param>
    private LinuxErrno TakeLongNames(string[] parts, int known)
    {
        for (int i = 0; i < parts.Length; i++)
        {
            if (!parts[i].Contains('~') || HostPathOf(parts[..(i + 1)]) is var hostPath && IsOfTheProgramAlone(hostPath))
            {
                continue;
            }

            if (WindowsFiles.LongNameOf(hostPath) is { } name && !name.Equals(parts[i], StringComparison.OrdinalIgnoreCase))
            {
                if (i >= known)
                {
                    return LinuxErrno.Invalid;
                }

                parts[i] = name;
            }
        }

        return LinuxErrno.None;
    }

    /// <summary>A path of the user's or of a link, which is written as on Linux, with the long names in it.</summary>
    private string WithLongNames(string[] from, string path)
    {
        if (!path.Contains('~'))
        {
            return path;
        }

        string[] names = path.Split('/');
        for (int i = 0; i < names.Length; i++)
        {
            if (names[i].Contains('~') && WindowsPaths.Follow(from, string.Join('/', names[..(i + 1)]), default, out string[] parts) == LinuxErrno.None
                && _windowsUser?.MayAsk(parts) != false && TakeLongNames(parts, parts.Length) == LinuxErrno.None)
            {
                names[i] = parts[^1];
            }
        }

        return string.Join('/', names);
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
    /// <param name="follows">
    /// Whether a link at the end is what it leads to. The host's path is the link's either way, but for one to what the
    /// program has open.
    /// </param>
    private LinuxErrno Resolve(long directory, long path, out string[] parts, out string hostPath, bool follows = true)
    {
        var errno = LookedFor(ResolveName(directory, path, out parts, out hostPath, out var end, follows || EndsAsDirectory(path), isThere: true));
        return errno == LinuxErrno.None && end == PathEnd.Slash ? DirectoryAt(hostPath) : errno;
    }

    /// <summary>
    /// The error where something is looked for that is to be there: nothing is by a name that no file can have. (To make a
    /// file of such a name is what is invalid.)
    /// </summary>
    private static LinuxErrno LookedFor(LinuxErrno errno) => errno == LinuxErrno.Invalid ? LinuxErrno.NoEntry : errno;

    /// <summary>No error where a path is that of a directory, or of a link to one, and otherwise what is wrong.</summary>
    private LinuxErrno DirectoryAt(string hostPath)
    {
        if (IsDirectory(hostPath))
        {
            return LinuxErrno.None;
        }

        return IsElsewhere(hostPath, out var files, out string[] names)
            ? files.GetStatus(names, out _) is < 0 and var error ? (LinuxErrno)(-error) : LinuxErrno.NotDirectory
            : IsDevice(hostPath) || IsThere(hostPath) ? LinuxErrno.NotDirectory : MissingEntry(hostPath);
    }

    /// <summary>Whether there is a file, also at the end of a link. (.NET says so of a link that leads nowhere.)</summary>
    private static bool IsThere(string hostPath) =>
        HostKernel.HasStatus ? HostKernel.GetStatus(hostPath, 0, out _) == 0 : File.Exists(hostPath);

    /// <summary>The names from the root down that a path is of which the program gives with a directory's descriptor, or <c>AT_FDCWD</c>.</summary>
    private LinuxErrno Follow(long directory, string path, out string[] parts)
    {
        var end = PathEnd.Name;
        return Follow(directory, path, follows: false, out parts, ref end);
    }

    /// <summary>The same. With what else is mounted, the links on the way are followed as well: only then is it known where it leads.</summary>
    /// <param name="follows">Whether one at the end is followed too.</param>
    /// <param name="end">How the path ends, which is then as the text of a link at its end does.</param>
    private LinuxErrno Follow(long directory, string path, bool follows, out string[] parts, ref PathEnd end)
    {
        parts = [];
        if (path.Length > 4095)
        {
            return LinuxErrno.NameTooLong;
        }

        if ((int)directory == CurrentDirectoryDescriptor || path.StartsWith('/'))
        {
            string[] from;
            lock (_lock)
            {
                // (it is another one for a moment while a program is started that is to begin elsewhere)
                from = _currentDirectory;
            }

            return Follow(from, path, follows, out parts, ref end);
        }

        return Find((int)directory) switch
        {
            null => LinuxErrno.BadDescriptor,
            DirectoryDescriptor found => Follow(found.Parts, path, follows, out parts, ref end),
            _ => LinuxErrno.NotDirectory,
        };
    }

    /// <summary>The same from a directory whose names are known.</summary>
    private LinuxErrno Follow(string[] from, string path, bool follows, out string[] parts, ref PathEnd end)
    {
        if (_mounts is null)
        {
            var errno = Follow(from, path, out parts);
            if (!IsAmongSupplied(parts))
            {
                return errno;
            }
        }

        return Walk(from, path, follows, out parts, ref end);
    }

    /// <summary>
    /// The host's path of a name that a call makes, takes away or changes, and how the path ends. What a slash after the
    /// name means is the call's to know: a directory can be made by <c>new/</c>, and a file cannot.
    /// </summary>
    /// <param name="follows">Whether the call takes a link for what it leads to, as one that makes a file does (<see cref="Resolve"/>).</param>
    /// <param name="isThere">Whether the call is about what is there, and does not make it or take it away.</param>
    private LinuxErrno ResolveName(
        long directory, long path, out string[] parts, out string hostPath, out PathEnd end, bool follows = false, bool isThere = false)
    {
        string text = _memory.ReadCString(path, 4097);
        hostPath = "";
        end = EndOf(text);
        var errno = Follow(directory, text, follows || end == PathEnd.Dot, out parts, ref end);
        if (errno == LinuxErrno.None)
        {
            if (_mounts is null)
            {
                TakeDescriptorBehindLink(ref parts);
            }

            // (macOS has no links in /dev/fd: a number there is what is open)
            hostPath = HostPathOf(ref parts, follows || (isThere && !OperatingSystem.IsLinux()));
            if (_mounts is null && (follows || end == PathEnd.Dot) && FollowToDescriptor(ref parts, ref hostPath, ref end) is not LinuxErrno.None and var error)
            {
                return error;
            }

            if (OperatingSystem.IsWindows() && !IsElsewhere(hostPath) && !IsOfTheProgramAlone(hostPath) && !IsDevice(hostPath)
                && WindowsPaths.OfOtherPrograms(hostPath) is null && !Path.Exists(hostPath))
            {
                // (nothing is made that other programs could not take away)
                return LinuxErrno.Invalid;
            }

            // (what is before a "." is no name any more, but a directory that is looked into)
            if (end == PathEnd.Dot)
            {
                errno = DirectoryAt(hostPath);
            }
        }

        return errno;
    }

    /// <summary>
    /// Opens a file or a directory for the program (<c>openat</c>). A pipe that has a name waits here until somebody opens
    /// its other end. That may be another thread of the program, so nothing of the host's is kept from others meanwhile;
    /// and a signal ends the wait.
    /// </summary>
    private long Open(long directory, long path, long flags, long permissions)
    {
        Descriptor? opened;
        FileToOpen file;
        Held? source;
        try
        {
            long found = FindToOpen(directory, path, flags, permissions, out opened, out file);
            if (found < 0)
            {
                return found;
            }

            if (opened is not null)
            {
                // (while the lock is kept: it may be what another number is of, which another thread closes)
                lock (_lock)
                {
                    return Allocate(opened, (flags & OpenCloseOnExecute) != 0);
                }
            }

            source = file.Source is null ? null : new Held(file.Source);
        }
        finally
        {
            GiveLockBack();
        }

        using (source)
        {
            using var wait = CurrentSignals.Enter();

            SystemWait.LookBeforeCall();
            long result = Open(in file, out opened);
            if (result < 0)
            {
                return result;
            }
        }

        lock (_lock)
        {
            return Allocate(opened!, (flags & OpenCloseOnExecute) != 0);
        }
    }

    /// <summary>Opens a file or a directory, which has no number of the program's yet: 0, or an error.</summary>
    private long Open(long directory, long path, long flags, long permissions, out Descriptor? opened) =>
        FindToOpen(directory, path, flags, permissions, out opened, out var file) is < 0 and var error ? error
        : opened is null ? Open(in file, out opened)
        : 0;

    /// <summary>A file that the program opens, and how.</summary>
    /// <param name="Path">Where the host has it.</param>
    /// <param name="Appends">Whether it is written behind its end.</param>
    /// <param name="IsNonBlocking">Whether neither this nor what is done with the file waits for somebody else.</param>
    /// <param name="FollowsLink">Whether it may be a link by then, and is what that leads to.</param>
    /// <param name="Permissions">Those that the file has if it is made.</param>
    /// <param name="IsCompleted">Whether the file is given all of these once it is made, some of which the process's own mask may take.</param>
    /// <param name="TakesTerminal">Whether it becomes the terminal of the process where it is one and the process has none.</param>
    /// <param name="Source">The system's descriptor that the path is of, whose number is not to be another's before the file is opened, or null.</param>
    /// <param name="StaysAsItIs">Whether the file is in a directory that is mounted to be read alone.</param>
    private readonly record struct FileToOpen(
        string Path, FileMode Mode, FileAccess Access, bool Appends, bool IsNonBlocking, bool FollowsLink, int Permissions, bool IsCompleted,
        bool TakesTerminal = false, SafeHandle? Source = null, bool StaysAsItIs = false);

    /// <summary>
    /// Finds what the program is to have opened: 0 with a directory, which is open with that, or with null and the file
    /// that is to be opened; or an error.
    /// </summary>
    private long FindToOpen(long directory, long path, long flags, long permissions, out Descriptor? opened, out FileToOpen file)
    {
        (opened, file) = (null, default);
        string[] parts;
        string hostPath;
        var end = PathEnd.Name;
        bool create = (flags & OpenCreate) != 0, exclusive = (flags & OpenExclusive) != 0, truncate = (flags & OpenTruncate) != 0;
        bool followsLink = (flags & OpenNoFollow) == 0 || EndsAsDirectory(path);
        if (create && (flags & OpenDirectory) != 0)
        {
            // (as Linux has it since 6.4. Before, that made a file)
            return Error(LinuxErrno.Invalid);
        }

        var errno = create
            ? ResolveName(directory, path, out parts, out hostPath, out end, followsLink && !exclusive, isThere: true)
            : Resolve(directory, path, out parts, out hostPath, followsLink);

        // (where the program's root has none, nothing else is there either)
        if (errno is LinuxErrno.None or LinuxErrno.NoEntry && IsAuxiliaryVector(parts))
        {
            return OpenAuxiliaryVector(flags, EndsAsDirectory(path), out opened);
        }

        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsUsersOfMacOS(parts, flags) && OpenUsersOfMacOS(hostPath) is { } users)
        {
            opened = users;
            return 0;
        }

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return OpenElsewhere(files, names, parts, end, flags, permissions, followsLink, out opened);
        }

        if (end == PathEnd.Slash)
        {
            // What is made here is a file, whatever there is
            return Error(Directory.Exists(Path.GetDirectoryName(hostPath) ?? hostPath) ? LinuxErrno.IsDirectory : MissingEntry(hostPath));
        }

        if ((flags & OpenAccessMode) == OpenAccessMode)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (!followsLink && IsLink(hostPath))
        {
            return Error(create && exclusive ? LinuxErrno.Exists : (flags & OpenDirectory) != 0 ? LinuxErrno.NotDirectory : LinuxErrno.TooManyLinks);
        }

        bool write = (flags & OpenAccessMode) != 0, read = (flags & OpenAccessMode) != OpenWriteOnly;
        if (IsDevice(hostPath))
        {
            if ((flags & OpenDirectory) != 0 || (create && exclusive))
            {
                return Error((flags & OpenDirectory) != 0 ? LinuxErrno.NotDirectory : LinuxErrno.Exists);
            }

            if (DescriptorAt(hostPath) is { } number)
            {
                return OpenAnother(number, read, write, flags, out opened);
            }

            // (none is made or emptied)
            var access = read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read;
            var device = WindowsPaths.DeviceAt(hostPath)!;
            if (device == Device.Terminal)
            {
                return OpenConsole((int)(flags & OpenAccessMode), (flags & OpenNonBlocking) != 0, out opened);
            }

            opened = new DeviceFile(this, device, access, flags);
            return 0;
        }

        if (IsDirectory(hostPath))
        {
            if (write || create || truncate)
            {
                return Error(create && exclusive ? LinuxErrno.Exists : LinuxErrno.IsDirectory);
            }

            opened = new DirectoryDescriptor(parts);
            return 0;
        }

        bool exists = HostKernel.IsFile(hostPath);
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

        bool staysAsItIs = IsReadOnly(parts);
        if (staysAsItIs && (write || truncate || !exists))
        {
            return Error(Directory.Exists(Path.GetDirectoryName(hostPath)) ? LinuxErrno.ReadOnly : MissingEntry(hostPath));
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
        int modeOfNew = ModeOfNew(permissions, out bool hasMask);
        file = new(
            hostPath, mode, read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read,
            Appends: (flags & OpenAppend) != 0, IsNonBlocking: (flags & OpenNonBlocking) != 0, followsLink && !IsInMountedDirectory(parts),
            modeOfNew, IsCompleted: create && !exists && hasMask, TakesTerminal: IsTheProcess && (flags & OpenNoTerminal) == 0,
            Source: FindDescriptor(parts, out int source, out _) && Find(source) is { } open ? HandleOfTheSystem(open) : null, StaysAsItIs: staysAsItIs);
        return 0;
    }

    /// <summary>
    /// Whether a program opens <c>/etc/passwd</c> to read who the users are, on macOS, whose file lacks the one that the program runs for
    /// (<see cref="HostKernel.LineOfUserOfMacOS"/>).
    /// </summary>
    private bool IsUsersOfMacOS(string[] parts, long flags) =>
        OperatingSystem.IsMacOS() && parts is ["etc", "passwd"] or ["private", "etc", "passwd"] && _root == FileSystemRoot && _mounts?.Find(parts) is null
        && (flags & (OpenAccessMode | OpenCreate | OpenTruncate | OpenDirectory)) == 0;

    /// <summary>The same file with that user behind the others, or null where there is nobody to add, or no room for it: the system's own does then.</summary>
    private SystemFile? OpenUsersOfMacOS(string hostPath)
    {
        try
        {
            // (who is in both is found in the system's own)
            return HostKernel.LineOfUserOfMacOS(_user.User) is { } user
                ? new(HostKernel.OpenNameless([.. File.ReadAllBytes(hostPath), .. Encoding.UTF8.GetBytes(user + "\n")]), FileAccess.Read, "") : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The name of the file in <c>/proc/self</c>.</summary>
    private const string AuxiliaryVector = "auxv";

    /// <summary>
    /// Whether names are those by which a process reads the auxiliary vector that it was started with, as libraries do that find
    /// out by themselves what the processor has. The system's file there, where it has one, tells of the process that the program
    /// is in, and of the bits of another processor.
    /// </summary>
    private bool IsAuxiliaryVector(string[] parts)
    {
        return parts is ["proc", var process, AuxiliaryVector] ? process is "self" or "thread-self" || IsOwn(process)
            : parts is ["proc", var one, "task", var thread, AuxiliaryVector] && (one is "self" or "thread-self" || IsOwn(one)) && IsOwn(thread);

        // (the program's numbers, and where it has the system's files also those that it finds there)
        bool IsOwn(string number) => number == _processId.ToString(CultureInfo.InvariantCulture) || number == ThreadId.ToString(CultureInfo.InvariantCulture)
            || (OperatingSystem.IsLinux() && _root == FileSystemRoot && IsThread(number));
    }

    /// <param name="isDirectory">Whether the path is written as only a directory's may be.</param>
    private long OpenAuxiliaryVector(long flags, bool isDirectory, out Descriptor? opened)
    {
        opened = null;
        if ((flags & (OpenCreate | OpenExclusive)) == (OpenCreate | OpenExclusive))
        {
            return Error(LinuxErrno.Exists);
        }

        if (isDirectory || (flags & OpenDirectory) != 0)
        {
            return Error(LinuxErrno.NotDirectory);
        }

        if ((flags & OpenAccessMode) != 0)
        {
            return Error(LinuxErrno.Access);
        }

        opened = new SystemFile(HostKernel.OpenNameless(_auxiliaryVector), FileAccess.Read, "");
        return 0;
    }

    /// <summary>Opens a file that was found: 0, or an error. It uses nothing of the host's that another call changes.</summary>
    private long Open(in FileToOpen asked, out Descriptor? opened)
    {
        opened = null;
        var (hostPath, mode, access, append, nonBlocking, followsLink, modeOfNew, makes, takesTerminal, _, staysAsItIs) = asked;
        SafeFileHandle handle;
        if (HostKernel.OpensFiles)
        {
            // Whether it is this call that makes the file has to be known where the file may lack some of its mode
            long result = HostKernel.Open(hostPath, makes ? FileMode.CreateNew : mode, access, append, nonBlocking, followsLink, modeOfNew, out handle, takesTerminal);
            if (makes && mode != FileMode.CreateNew && result == Error(LinuxErrno.Exists))
            {
                (makes, result) = (false, HostKernel.Open(hostPath, mode, access, append, nonBlocking, followsLink, modeOfNew, out handle, takesTerminal));
            }

            if (result < 0)
            {
                return result;
            }

            if (makes)
            {
                HostKernel.CompleteMode(handle, modeOfNew);
            }
            else if (HostKernel.IsTerminal(handle))
            {
                // (there is something to wait for of one, and nothing in it has a place)
                opened = new SystemDescriptor(SystemDescriptors.TakeTerminal(handle));
                return 0;
            }
        }
        else if (!HostKernel.TryOpenByRuntime(hostPath, mode, access, out handle))
        {
            // (it may be that another thread is just deleting the file, which has the name until it is done with that)
            using var name = Use(hostPath);
            if (HostKernel.OpenByRuntime(hostPath, mode, access, out handle) is < 0 and var error)
            {
                return error;
            }
        }

        var file = new SystemFile(handle, access, hostPath, staysAsItIs: staysAsItIs);
        if (append && !HostKernel.OpensFiles)
        {
            file.SetFlags(OpenAppend);
        }

        opened = file;
        return 0;
    }

    /// <summary>Why there is nothing at a path: a name of it that is a file has nothing under it. (A link that leads nowhere is no file.)</summary>
    private static LinuxErrno MissingEntry(string hostPath) =>
        Path.GetDirectoryName(hostPath) is { } directory && File.Exists(directory) && IsThere(directory) ? LinuxErrno.NotDirectory : LinuxErrno.NoEntry;

    /// <summary>
    /// Closes something where nobody is told how that has gone, as on Linux where a descriptor takes the place of another one (<c>dup2</c>). It is the
    /// application's code that closes a file of its own (<see cref="CustomFileSystem"/>), and what that throws would end more than the program.
    /// </summary>
    private void CloseUnasked(Action close)
    {
        try
        {
            close();
        }
        catch (Exception exception)
        {
            LogUnasked($"closing a file failed, of which the program is not told: {exception}");
        }
    }

    private long Close(long descriptor)
    {
        Descriptor? last;
        lock (_lock)
        {
            if (Get(descriptor) is null)
            {
                return Error(LinuxErrno.BadDescriptor);
            }

            last = TakeAway((int)descriptor);
        }

        last?.Leave(this);
        return 0;
    }

    /// <summary>Has a number that is one stand for nothing any more. With the host's lock.</summary>
    /// <returns>
    /// What is to be closed (<see cref="Descriptor.Leave"/>) once the lock is given back, or null. Nobody else finds it any more, and it may take long: Windows
    /// takes its time to close a file, and a file of the application's own may even wait for what another thread of the program does.
    /// </returns>
    private Descriptor? TakeAway(int descriptor)
    {
        var open = _descriptors[descriptor]!;
        _descriptors[descriptor] = null;
        _lowestFree = Math.Min(_lowestFree, descriptor);
        _closedOnExecute.Remove(descriptor);
        if (open is StreamDescriptor { Channel: null } standard && standard.Stream.CanWrite)
        {
            // The stream is the host's: it stays open
            standard.Stream.Flush();
        }

        // (one of the system's own, or of an application's stream, is of one number alone, and a server has many)
        if (open is SystemDescriptor or StreamDescriptor { Channel: not null })
        {
            open.Leave(this);
            if (open is SystemDescriptor { Kind: SystemKind.Epoll }
                && !_descriptors.Exists(static other => other is SystemDescriptor { Kind: SystemKind.Epoll }))
            {
                // (of one that is left it is not known what it watches: it may be another descriptor of the same epoll)
                foreach (var stream in _descriptors.OfType<StreamDescriptor>())
                {
                    stream.Channel?.EndWatches(stream);
                }
            }

            return null;
        }

        if (!_descriptors.Contains(open))
        {
            return open;
        }

        (open as FileDescriptor)?.EndLocks(staysOpen: true, LockingProgram);
        return null;
    }

    /// <summary>One more descriptor of what one is of: the first that is free from a number on (<c>dup</c>, <c>F_DUPFD</c>).</summary>
    private long Duplicate(long descriptor, int from, bool closeOnExecute) =>
        Get(descriptor) is not { } open ? Error(LinuxErrno.BadDescriptor)
        : (ulong)from >= Math.Min(MaximumDescriptors, _descriptorLimit) ? Error(LinuxErrno.Invalid)
        : Another(open, out var another) is < 0 and var error ? error
        : Allocate(another, closeOnExecute, from);

    /// <summary>
    /// Opens what the program has open already, by a path (<c>/dev/stdout</c>). It is one more descriptor of the same, as
    /// on macOS: Linux opens a file anew, from its beginning, so that what is written goes over what is there. So is one done here that is
    /// in no file system of the system's.
    /// </summary>
    private long OpenAnother(int number, bool read, bool write, long flags, out Descriptor? opened)
    {
        opened = null;
        if (Find(number) is not { } open)
        {
            return Error(LinuxErrno.NoEntry);
        }

        if (open is ContentFile content)
        {
            return content.OpenAgain(read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read, flags, out opened);
        }

        var (canRead, canWrite) = open switch
        {
            StreamDescriptor standard => (standard.CanRead, standard.CanWrite),
            FileDescriptor file => (file.CanRead, file.CanWrite),
            DirectoryDescriptor => (true, false),
            _ => (true, true),
        };

        // (many a program opens what it only writes for reading as well, which is no error for a terminal or a pipe)
        return write ? canWrite ? Another(open, out opened) : Error(LinuxErrno.Access)
            : read && canRead ? Another(open, out opened) : Error(LinuxErrno.Access);
    }

    /// <summary>What another descriptor of the same thing has: the same, or one of its own by which it is waited for.</summary>
    private static long Another(Descriptor open, out Descriptor another)
    {
        another = open is StreamDescriptor { Channel: { } channel } standard
            ? new StreamDescriptor(standard.Number, standard.Stream, standard.IsTerminal) { Channel = channel }
            : open;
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

        Descriptor? last = null;
        long result;
        lock (_lock)
        {
            if (Get(descriptor) is not { } open || (ulong)to >= Math.Min(MaximumDescriptors, _descriptorLimit))
            {
                return Error(LinuxErrno.BadDescriptor);
            }

            result = Another(open, out var another);
            if (result < 0)
            {
                return result;
            }

            if (Get(to) is not null)
            {
                CloseUnasked(() => last = TakeAway((int)to));
            }

            result = Allocate(another, (flags & OpenCloseOnExecute) != 0, (int)to);
        }

        if (last is not null)
        {
            CloseUnasked(() => last.Leave(this));
        }

        return result;
    }

    // ---- Reading and writing ----

    /// <summary>Reads or writes one buffer (<c>read</c>, <c>pread64</c> and the like): see <see cref="Transfer(Descriptor?, ReadOnlySpan{HostKernel.Buffer}, long?, bool)"/>.</summary>
    private unsafe long Transfer(Descriptor? open, long address, long length, long? at, bool write)
    {
        if (open is null || length < 0)
        {
            return Error(open is null ? LinuxErrno.BadDescriptor : LinuxErrno.Invalid);
        }

        if (open is SystemDescriptor { Signals: { } signals } system && at is null)
        {
            return write ? Error(LinuxErrno.Invalid) : ReadSignals(system, signals, [(address, length)]);
        }

        int size = (int)Math.Min(length, MaximumTransfer);
        size = MayBeCut(open, write) ? _memory.CountAccessible(address, size, writes: !write, mayBeNone: false) : size;
        return Transfer(open, [new HostKernel.Buffer(_memory.PointerTo(address, size, writes: !write), (nuint)size)], at, write);
    }

    /// <summary>Reads or writes the buffers of a list, one after the other (<c>readv</c>, <c>preadv</c> and the like).</summary>
    private unsafe long TransferVector(Descriptor? open, long vectors, long count, long? at, bool write)
    {
        if (open is null || count is < 0 or > MaximumBuffers)
        {
            return Error(open is null ? LinuxErrno.BadDescriptor : LinuxErrno.Invalid);
        }

        if (open is SystemDescriptor { Signals: { } signals } system && at is null)
        {
            var places = new (long Address, long Length)[count];
            for (int i = 0; i < places.Length; i++)
            {
                places[i] = (_memory.ReadInt64(vectors + i * 16L), _memory.ReadInt64(vectors + i * 16L + 8));
            }

            return write ? Error(LinuxErrno.Invalid) : ReadSignals(system, signals, places);
        }

        Span<HostKernel.Buffer> buffers = count <= 16 ? stackalloc HostKernel.Buffer[16] : new HostKernel.Buffer[count];
        buffers = buffers[..(int)count];
        ReadBuffers(vectors, buffers, areWritten: !write, MayBeCut(open, write));
        return Transfer(open, buffers, at, write);
    }

    /// <summary>
    /// Whether a call transfers what is before the first place that the program may not access, as Linux has it: the host
    /// asks for no more, since elsewhere the system refuses the whole, and what the host does itself would end the process.
    /// </summary>
    private static bool MayBeCut(Descriptor open, bool write) => !write || open is not SystemDescriptor;

    /// <summary>
    /// Reads or writes buffers: at the place of what is open, or, where <paramref name="at"/> is not null, at one of the
    /// call's own. Nothing of the host's is kept from other threads meanwhile, since it may have to wait (for the other end
    /// of a pipe, for somebody who types, for a disk).
    /// </summary>
    private long Transfer(Descriptor open, ReadOnlySpan<HostKernel.Buffer> buffers, long? at, bool write)
    {
        if (at < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        switch (open)
        {
            case FileDescriptor file:
                return Transfer(file, buffers, at, write);
            case StreamDescriptor or SystemDescriptor when at is not null:
                return Error(LinuxErrno.NotSeekable);
            case StreamDescriptor standard:
                return write ? Write(standard, buffers) : Read(standard, buffers);
            case SystemDescriptor system:
                return Transfer(system, buffers, write);
            default:
                return Error(write ? LinuxErrno.BadDescriptor : LinuxErrno.IsDirectory);
        }
    }

    private unsafe long Transfer(FileDescriptor file, ReadOnlySpan<HostKernel.Buffer> buffers, long? at, bool write)
    {
        if (write ? !file.CanWrite : !file.CanRead)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (CopiesPagesOfFiles && AreOfFiles(buffers))
        {
            return TransferCopies(file, buffers, at, write);
        }

        using var wait = file.MayWait ? CurrentSignals.Enter() : default;
        if (file.MayWait)
        {
            SystemWait.LookBeforeCall();
        }

        return at is { } place ? file.TransferAt(buffers, place, write) : write ? file.Write(buffers) : file.Read(buffers);
    }

    /// <summary>Whether a file is read into the pages of one, and written from them, by way of a copy.</summary>
    internal bool CopiesPagesOfFiles { get; set; } = HostKernel.HangsOnMappedBuffers;

    private unsafe bool AreOfFiles(ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        lock (_lock)
        {
            foreach (var buffer in buffers)
            {
                if (_memory.AreOfFile(buffer.Start, (int)buffer.Length))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The same by way of a buffer of the host's, where the system is not to have the program's.</summary>
    private unsafe long TransferCopies(FileDescriptor file, ReadOnlySpan<HostKernel.Buffer> buffers, long? at, bool write)
    {
        long total = 0;
        foreach (var buffer in buffers)
        {
            var given = new Span<byte>(buffer.Start, (int)buffer.Length);
            byte[] copy = write ? given.ToArray() : new byte[given.Length];
            long done;
            fixed (byte* start = copy)
            {
                ReadOnlySpan<HostKernel.Buffer> one = [new HostKernel.Buffer(start, buffer.Length)];
                done = at is { } place ? file.TransferAt(one, place + total, write) : write ? file.Write(one) : file.Read(one);
            }

            if (done < 0)
            {
                return total > 0 ? total : done;
            }

            if (!write)
            {
                copy.AsSpan(0, (int)done).CopyTo(given);
            }

            total += done;
            if (done < given.Length)
            {
                break;
            }
        }

        return total;
    }

    /// <summary>Writes to a standard stream, of which other threads write no other at the same time.</summary>
    private unsafe long Write(StreamDescriptor standard, ReadOnlySpan<HostKernel.Buffer> buffers)
    {
        if (!standard.CanWrite)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (standard is { IsTerminal: true, Handle: not null })
        {
            return WriteToTerminal(standard, buffers);
        }

        if (standard.Channel is { } channel)
        {
            return channel.Write(buffers);
        }

        if (!standard.Stream.CanWrite)
        {
            // (a program that writes to the console by its standard input)
            return SystemDescriptors.FindConsole(standard.Number).Write(buffers);
        }

        long total = 0;
        lock (standard.Stream)
        {
            foreach (var buffer in buffers)
            {
                standard.Stream.Write(new ReadOnlySpan<byte>(buffer.Start, (int)buffer.Length));
                total += (long)buffer.Length;
            }

            // What the program says is seen when it says it: its C library has done the buffering
            standard.Stream.Flush();
        }

        return total;
    }

    /// <summary>
    /// Writes what a file has to another descriptor (<c>sendfile</c>): from the place that <paramref name="at"/> points
    /// at, which moves on, or without it from the file's own.
    /// </summary>
    private long SendFile(long to, long from, long at, long count)
    {
        var (source, target) = (Find(from), Find(to));
        if (source is null or FileDescriptor { CanRead: false } ||
            target is null or DirectoryDescriptor or FileDescriptor { CanWrite: false } or StreamDescriptor { CanWrite: false })
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (source is not FileDescriptor file || target is SystemDescriptor { Signals: not null } ||
            (target is FileDescriptor written && (written.GetFlags() & OpenAppend) != 0))
        {
            return Error(LinuxErrno.Invalid);
        }

        // (what has no place is a pipe among the files, which Linux takes for none either)
        long place = at == 0 ? file.Seek(0, HostKernel.FromHere) : _memory.ReadInt64(at);
        if (place < 0 || count < 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        long sent = CopyBytes(file, place, Math.Min(count, MaximumTransfer), target, at: null);
        if (sent <= 0)
        {
            return sent;
        }

        if (at != 0)
        {
            _memory.WriteInt64(at, place + sent);
        }
        else
        {
            file.Seek(place + sent, HostKernel.FromStart);
        }

        return sent;
    }

    /// <summary>
    /// Writes what a file has at a place to another descriptor, by way of a buffer of the host's: how many bytes, which are
    /// fewer where there are no more or the other takes no more, or an error where there was none.
    /// </summary>
    /// <param name="at">Where to write it, or null for the place of the other itself.</param>
    private unsafe long CopyBytes(FileDescriptor source, long place, long count, Descriptor target, long? at)
    {
        const int Piece = 1 << 17;
        long copied = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(count, Piece));
        try
        {
            fixed (byte* start = buffer)
            {
                while (copied < count)
                {
                    long read = source.TransferAt([new HostKernel.Buffer(start, (nuint)Math.Min(count - copied, buffer.Length))], place + copied, write: false);
                    long done = read <= 0 ? read : Transfer(target, [new HostKernel.Buffer(start, (nuint)read)], at + copied, write: true);
                    if (done <= 0)
                    {
                        return copied > 0 ? copied : done;
                    }

                    copied += done;
                    if (done < read)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return copied;
    }

    /// <summary>
    /// What a program says of how it will read a file (<c>posix_fadvise</c>). It changes nothing but the time that takes,
    /// and the system reads ahead without being told.
    /// </summary>
    private long AdviseOnFile(long descriptor, long length, long advice) => Get(descriptor) switch
    {
        null => Error(LinuxErrno.BadDescriptor),
        StreamDescriptor { IsTerminal: false } or SystemDescriptor { Kind: SystemKind.Pipe } => Error(LinuxErrno.NotSeekable),
        _ => length < 0 || advice is < 0 or > 5 ? Error(LinuxErrno.Invalid) : 0,
    };

    private long Seek(long descriptor, long offset, long whence)
    {
        switch (Find(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor or SystemDescriptor:
                return Error(LinuxErrno.NotSeekable);
            case FileDescriptor file:
                return whence is >= 0 and <= 2 ? file.Seek(offset, (int)whence) : Error(LinuxErrno.Invalid);
            case DirectoryDescriptor directory:
                lock (directory)
                {
                    long from = whence switch { 0 => 0, 1 => directory.Position, _ => -1 };
                    if (from < 0 || offset < -from || offset > long.MaxValue - from)
                    {
                        return Error(LinuxErrno.Invalid);
                    }

                    directory.Position = from + offset;
                    if (directory.Position == 0)
                    {
                        // (from the beginning, the directory is read as it is then)
                        directory.Entries = null;
                    }

                    return directory.Position;
                }

            default:
                throw new InvalidOperationException("a descriptor of no kind");
        }
    }

    private long TruncateDescriptor(long descriptor, long length)
    {
        if (Find(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (length < 0 || open is not FileDescriptor { CanWrite: true } file)
        {
            return Error(LinuxErrno.Invalid);
        }

        return file.SetLength(length);
    }

    /// <summary>
    /// Has a range of a file have its place where the file is kept (<c>fallocate</c>). Where the system does not do that for
    /// a range, the file is made as long, which is all of it that a program sees until there is no room; what else can
    /// be asked for is refused there.
    /// </summary>
    private long Allocate(long descriptor, int mode, long offset, long length)
    {
        var open = Find(descriptor);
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
            case FileDescriptor { HasRanges: true } ranged:
                return ranged.Allocate(mode, offset, length);
            case not null when mode != 0:
                return Error(LinuxErrno.NotSupported);
            case DirectoryDescriptor or FileDescriptor { CanWrite: false } or StreamDescriptor { CanWrite: false }:
            case SystemDescriptor { Underlying: var system } when (system.GetFlags() & OpenAccessMode) == 0:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor { IsTerminal: false } or SystemDescriptor { Kind: SystemKind.Pipe }:
                return Error(LinuxErrno.NotSeekable);
            case FileDescriptor when offset > long.MaxValue - length:
                return Error(LinuxErrno.FileTooLarge);
            case FileDescriptor file:
                return file.GetLength() is var there && (there < 0 || there >= offset + length) ? Math.Min(there, 0) : file.SetLength(offset + length);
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
        var open = Find(descriptor);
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
            case FileDescriptor { HasRanges: true } ranged:
                return ranged.WriteBack(offset, length, flags);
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
        switch (Find(descriptor))
        {
            case null:
                return Error(LinuxErrno.BadDescriptor);
            case StreamDescriptor or SystemDescriptor:
                return Error(LinuxErrno.Invalid);
            case FileDescriptor { CanWrite: true } file:
                return file.Synchronize();
        }

        return 0;
    }

    // ---- What a descriptor is ----

    /// <summary>
    /// What is asked of a descriptor whatever it is of; and of a terminal of a system that is not known the one question that a C library
    /// asks of a device: whether it is a terminal, by its window's size. Other terminals have answered before (<see cref="ControlTerminal"/>).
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
            case FileDescriptor file when (uint)request == NonBlocking:
                long flags = file.GetFlags();
                return flags < 0 ? flags : file.SetFlags(_memory.ReadInt32(argument) != 0 ? flags | OpenNonBlocking : flags & ~OpenNonBlocking);
            case StreamDescriptor standard when (uint)request == NonBlocking:
                standard.IsNonBlocking = _memory.ReadInt32(argument) != 0;
                return 0;
            case StreamDescriptor { IsTerminal: true } when (uint)request == GetWindowSize:
                _memory.GetWritableSpan(argument, 8).Clear();
                return 0;
            default:
                return Error(LinuxErrno.NotTerminal);
        }
    }

    private long ControlDescriptor(long descriptor, long command, long argument)
    {
        const long Duplicate = 0, GetDescriptorFlags = 1, SetDescriptorFlags = 2, GetStatusFlags = 3, SetStatusFlags = 4;
        const long DuplicateCloseOnExecute = 1030, AddSeals = 1033, GetSeals = 1034, CloseOnExecute = 1;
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
                    StreamDescriptor standard => (standard.CanRead, standard.CanWrite),
                    FileDescriptor file => (file.CanRead, file.CanWrite),
                    _ => (true, false),
                };
                long flags = open is FileDescriptor changed ? changed.GetFlags() : open is StreamDescriptor { IsNonBlocking: true } ? OpenNonBlocking : 0;
                return flags < 0 ? flags : flags | (write ? (read ? OpenReadWrite : OpenWriteOnly) : 0);

            case SetStatusFlags:
                switch (open)
                {
                    case FileDescriptor file:
                        return file.SetFlags(argument);
                    case StreamDescriptor standard:
                        standard.IsNonBlocking = (argument & OpenNonBlocking) != 0;
                        break;
                    case SystemDescriptor system:
                        return system.Underlying.SetNonBlocking((argument & OpenNonBlocking) != 0);
                }

                return 0;

            // (where a file in memory is one like any other, nothing would keep the program or others from it)
            case AddSeals when open is SystemFile file && HostKernel.HasFilesInMemory:
                return HostKernel.AddSeals(file.Handle, (int)argument);
            case GetSeals when open is SystemFile file && HostKernel.HasFilesInMemory:
                return HostKernel.GetSeals(file.Handle);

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
    /// program's besides, so that this is of the program's own doing. A program that an application runs is a process in this.
    /// </remarks>
    private long LockRange(long descriptor, long command, long argument)
    {
        const short Unlocked = 2;
        FileDescriptor file;
        lock (_lock)
        {
            switch (Get(descriptor))
            {
                case null:
                    return Error(LinuxErrno.BadDescriptor);
                case FileDescriptor open:
                    file = open;
                    break;
                default:
                    return Error(LinuxErrno.Invalid);
            }
        }

        bool asks = command is GetLock or GetOpenFileLock;
        int size = Unsafe.SizeOf<HostKernel.FileLock>();
        var given = _memory.GetSpan(argument, size);
        var answer = asks ? _memory.GetWritableSpan(argument, size) : default;
        if (!file.HasLocks)
        {
            // Where the locks are not the system's, the program gets every one it asks for and finds none held: a file
            // that another process writes at the same time is not safe
            if (asks)
            {
                BinaryPrimitives.WriteInt16LittleEndian(answer, Unlocked);
            }

            return 0;
        }

        var range = MemoryMarshal.Read<HostKernel.FileLock>(given);
        long result = file.Lock((int)command, ref range, LockingProgram);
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
    internal static long FileNumber(string hostPath)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in hostPath)
        {
            hash = (hash ^ c) * 1099511628211;
        }

        return (long)hash;
    }

    /// <summary>In place of a file's user: the program's, since the system does not say whose it is.</summary>
    internal const uint OwnUser = uint.MaxValue;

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
        BinaryPrimitives.WriteUInt32LittleEndian(stat[24..], HasOwners && status.User != OwnUser ? status.User : _user.EffectiveUser);
        BinaryPrimitives.WriteUInt32LittleEndian(stat[28..], HasOwners && status.Group != OwnUser ? status.Group : _user.EffectiveGroup);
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
    internal static HostKernel.FileStatus StatusOf(long number, int mode, long size, DateTime accessed, DateTime modified)
    {
        return new HostKernel.FileStatus
        {
            DeviceMinor = 1,
            Number = number,
            Mode = (ushort)mode,
            Links = 1,
            User = OwnUser,
            Group = OwnUser,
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

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return StatElsewhere(files, names, buffer);
        }

        if (IsDevice(hostPath))
        {
            return DescriptorAt(hostPath) is not { } number ? StatDevice(buffer, WindowsPaths.DeviceAt(hostPath)!)
                : Find(number) is null ? Error(LinuxErrno.NoEntry)
                : StatDescriptor(number, buffer);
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

    private long StatDevice(long buffer, Device device)
    {
        WriteStat(buffer, StatusOf(device));
        return 0;
    }

    private long StatDescriptor(long descriptor, long buffer)
    {
        switch (Find(descriptor))
        {
            // (what Windows tells of a console or a pipe is no more than a file has)
            case StreamDescriptor { IsOfTheSystem: true, IsConsole: false } standard when HostKernel.HasStatus && !OperatingSystem.IsWindows():
                long told = HostKernel.GetStatus(new SafeFileHandle(standard.Number, ownsHandle: false), out var stream);
                if (told == 0)
                {
                    WriteStat(buffer, in stream);
                }

                return told;

            case StreamDescriptor standard:
                WriteStat(buffer, StatusOf(standard.Number, (standard.IsTerminal ? ModeCharacterDevice : ModeFifo) | 0x180, 0, DateTime.UnixEpoch, DateTime.UnixEpoch));
                return 0;

            // By the file and not by its name, which the program may have taken from it since
            case FileDescriptor file:
                long result = file.GetStatus(out var status);
                if (result == 0)
                {
                    WriteStat(buffer, in status);
                }

                return result;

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

        var errno = Resolve(directory, path, out string[] parts, out string hostPath, follows: (flags & AtSymbolicLinkNoFollow) == 0);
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
        var errno = Resolve(directory, path, out string[] parts, out string hostPath);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            return AccessElsewhere(files, names, (int)mode);
        }

        if ((mode & Write) != 0 && RefuseInReadOnly(parts, hostPath) is not LinuxErrno.None and var refusal)
        {
            return Error(refusal);
        }

        if (!OperatingSystem.IsWindows() && !IsDevice(hostPath))
        {
            return HostKernel.Access(hostPath, (int)mode);
        }

        // (who may do what Windows tells when it is done, and here only what a program can change: that nobody writes a file)
        if (IsDirectory(hostPath))
        {
            return 0;
        }

        if (IsDevice(hostPath))
        {
            return DescriptorAt(hostPath) is { } number && Find(number) is null ? Error(LinuxErrno.NoEntry) : (mode & MayExecute) != 0 ? Error(LinuxErrno.Access) : 0;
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

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            errno = DirectoryAt(hostPath);
            if (errno != LinuxErrno.None || AccessElsewhere(files, names, MayExecute) != 0)
            {
                return Error(errno == LinuxErrno.None ? LinuxErrno.Access : errno);
            }
        }
        else if (DirectoryAt(hostPath) is not LinuxErrno.None and var none)
        {
            return Error(none);
        }

        lock (_lock)
        {
            _currentDirectory = parts;
        }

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
        HostKernel.FileStatus status = default;
        return (IsElsewhere(hostPath, out var files, out string[] names) ? files.GetStatus(names, out status) == 0
            : HostKernel.HasStatus && HostKernel.GetStatus(hostPath, (int)AtSymbolicLinkNoFollow, out status) == 0)
            ? (status.Number, (byte)((status.Mode & ModeKind) >> 12))
            : (FileNumber(hostPath), type);
    }

    /// <summary>Writes entries (<c>struct linux_dirent64</c>) as long as whole ones fit: none is the directory's end.</summary>
    private long ReadDirectory(long descriptor, long buffer, long length)
    {
        if (Find(descriptor) is not { } open)
        {
            return Error(LinuxErrno.BadDescriptor);
        }

        if (open is not DirectoryDescriptor directory)
        {
            return Error(LinuxErrno.NotDirectory);
        }

        lock (directory)
        {
            return ReadDirectory(directory, buffer, length);
        }
    }

    private long ReadDirectory(DirectoryDescriptor directory, long buffer, long length)
    {
        const int NameOffset = 19;
        string hostPath = HostPathOf(directory.Parts);
        if (directory.Entries is null)
        {
            // In an order that is the same wherever the program runs
            var entries = new List<(string, byte)> { (".", EntryDirectory), ("..", EntryDirectory) };
            if ((_mounts is not null || (Places is not null && (directory.Parts.Length == 0 || IsElsewhere(hostPath)))) && !AreDescriptors(directory.Parts))
            {
                // (what is mounted in it as well, whether the directory is the system's or not)
                long result = ListWithMounts(directory.Parts, hostPath, out var names);
                if (result < 0)
                {
                    return result;
                }

                entries.AddRange(names.Select(static name => (name, EntryOfAnyKind)));
            }
            else
            {
                entries.AddRange(AreDescriptors(directory.Parts)
                    ? OpenDescriptors().Select(static number => (number.ToString(), EntrySymbolicLink))
                    : IsOfTheProgramAlone(hostPath)
                    ? WindowsPaths.EntriesOf(hostPath).Select(name => (name, HostPathOf([.. directory.Parts, name]) is var path && !IsDevice(path) ? EntryDirectory
                        : WindowsPaths.DeviceAt(path) is null ? EntryOfAnyKind : EntryCharacterDevice))
                    : new DirectoryInfo(hostPath).EnumerateFileSystemInfos().OrderBy(static i => i.Name, StringComparer.Ordinal).Select(
                        static i => (i.Name, i.LinkTarget is not null ? EntrySymbolicLink : i is DirectoryInfo ? EntryDirectory : EntryRegularFile)));
            }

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

        int[] OpenDescriptors()
        {
            lock (_lock)
            {
                return [.. Enumerable.Range(0, _descriptors.Count).Where(number => _descriptors[number] is not null)];
            }
        }
    }

    /// <summary>
    /// Has a thread be the only one of the process that changes what there is by a name, wherever that is, until what is
    /// returned is disposed. To look at what is there and to change it are more than one call of the system: Windows itself
    /// opens what it is to rename or to delete, so that of two threads which take the same name away both would be told
    /// that they did. Threads that change other names go on, but for the few whose names have the same number.
    /// </summary>
    /// <remarks>
    /// A thread that has such a name may ask for the host's lock, so the other way round would have two wait for each other:
    /// one that keeps that lock, for a path of a descriptor (<see cref="KeepLock"/>), goes without.
    /// </remarks>
    /// <param name="otherPath">The other name of what is renamed.</param>
    private NameInUse Use(string hostPath, string? otherPath = null)
    {
        if (_lock.IsHeldByCurrentThread)
        {
            return default;
        }

        int one = NumberOf(hostPath), other = otherPath is null ? one : NumberOf(otherPath);

        // (always in the same order, so that two threads do not wait for each other)
        return new(s_names[Math.Min(one, other)], s_names[Math.Max(one, other)]);

        static int NumberOf(string path) => (int)((uint)string.GetHashCode(Path.GetFileName(path.AsSpan()), StringComparison.OrdinalIgnoreCase) % (uint)s_names.Length);
    }

    private static readonly Lock[] s_names = [.. Enumerable.Range(0, 64).Select(static _ => new Lock())];

    private readonly ref struct NameInUse
    {
        private readonly Lock? _first, _second;

        public NameInUse(Lock first, Lock second)
        {
            (_first, _second) = (first, second);
            first.Enter();
            second.Enter();
        }

        public void Dispose()
        {
            _second?.Exit();
            _first?.Exit();
        }
    }

    /// <summary>
    /// What renames on Windows from the first look to the end (many at a time), and who asks again for something that was
    /// not there (alone). Windows has moments without either file where one takes the place of another, some of 15 ms, also
    /// where it does that in one step; on Linux a name that is replaced is there all the time. So a call that finds nothing
    /// while a thread of the process renames, whatever that is, asks once more when none does
    /// (<see cref="AnswerOfFiles"/>): what is not there then is not there. All others wait for nobody.
    /// </summary>
    /// <remarks>
    /// It is asked for before a name (<see cref="Use"/>) and before the host's lock, and never by who has one of these. Who
    /// waits to be alone comes before those that rename later, so the wait is for what is under way and no longer.
    /// </remarks>
    private static readonly ReaderWriterLockSlim s_renames = new();

    /// <summary>
    /// How many of these have begun, and how many are over. Where the first number after a look is the second one before it,
    /// nothing was renamed meanwhile.
    /// </summary>
    private static int s_renamesBegun, s_renamesEnded;

    private readonly ref struct Renaming
    {
        private readonly bool _isCounted, _isBesideOthers;

        public Renaming(LinuxSyscallHost host)
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            // (one that asks again is alone already, and one that has the host's lock goes without, as with Use. Who looks
            // for something beside them has to know of both)
            _isBesideOthers = !host._lock.IsHeldByCurrentThread && !s_renames.IsWriteLockHeld;
            if (_isBesideOthers)
            {
                s_renames.EnterReadLock();
            }

            Interlocked.Increment(ref s_renamesBegun);
            _isCounted = true;
        }

        public void Dispose()
        {
            if (_isCounted)
            {
                Interlocked.Increment(ref s_renamesEnded);
            }

            if (_isBesideOthers)
            {
                s_renames.ExitReadLock();
            }
        }
    }

    private long MakeDirectory(long directory, long path, long permissions)
    {
        var errno = ResolveName(directory, path, out string[] parts, out string hostPath, out _);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            long refusal = RefuseNew(files, names);
            return refusal != 0 ? refusal : files.MakeDirectory(names, ModeOfNewElsewhere(permissions));
        }

        using var name = Use(hostPath);
        if (Path.Exists(hostPath) || IsOfTheProgramAlone(hostPath) || IsDevice(hostPath))
        {
            return Error(LinuxErrno.Exists);
        }

        if (!Directory.Exists(Path.GetDirectoryName(hostPath)))
        {
            return Error(MissingEntry(hostPath));
        }

        if (IsReadOnly(parts))
        {
            return Error(LinuxErrno.ReadOnly);
        }

        int mode = ModeOfNew(permissions, out bool hasMask);
        long result = HostKernel.MakeDirectory(hostPath, mode);
        if (result == 0 && hasMask)
        {
            HostKernel.CompleteMode(hostPath, mode);
        }

        return result;
    }

    private long Unlink(long directory, long path, long flags)
    {
        var errno = LookedFor(ResolveName(directory, path, out string[] parts, out string hostPath, out var end));
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            bool removesDirectory = (flags & AtRemoveDirectory) != 0;
            return removesDirectory && end == PathEnd.Dot ? Error(LinuxErrno.Invalid)
                : IsMounted(parts) ? Error(removesDirectory ? LinuxErrno.Busy : LinuxErrno.IsDirectory)
                : UnlinkElsewhere(files, names, end, removesDirectory);
        }

        if (IsDevice(hostPath))
        {
            return Error((flags & AtRemoveDirectory) != 0 ? LinuxErrno.NotDirectory : LinuxErrno.Access);
        }

        using var name = Use(hostPath);

        // (a link is one whatever it leads to)
        bool isLink = IsLink(hostPath), isDirectory = !isLink && IsDirectory(hostPath);
        if (!isLink && !isDirectory && !HostKernel.IsFile(hostPath))
        {
            return Error(MissingEntry(hostPath));
        }

        if (IsReadOnly(parts))
        {
            return Error(IsMounted(parts) ? LinuxErrno.Busy : LinuxErrno.ReadOnly);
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

            return HostKernel.Delete(hostPath);
        }

        if (end == PathEnd.Dot && parts.Length != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (!isDirectory)
        {
            return Error(LinuxErrno.NotDirectory);
        }

        if (IsMounted(parts) || IsOfTheProgramAlone(hostPath))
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

        var errno = LookedFor(ResolveName(directory, path, out string[] fromParts, out string from, out var fromEnd));
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        errno = ResolveName(newDirectory, newPath, out string[] toParts, out string to, out var toEnd);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsMounted(fromParts) || IsMounted(toParts) || fromEnd == PathEnd.Dot || toEnd == PathEnd.Dot || IsOfTheProgramAlone(from) || IsOfTheProgramAlone(to))
        {
            return Error(LinuxErrno.Busy);
        }

        if (AreApart(fromParts, toParts))
        {
            return Error(LinuxErrno.OtherDevice);
        }

        bool replaces = (flags & RenameNoReplace) == 0;
        if (IsElsewhere(from, out var files, out string[] fromNames) && IsElsewhere(to, out _, out string[] toNames))
        {
            return RenameElsewhere(files, fromNames, toNames, fromEnd == PathEnd.Slash || toEnd == PathEnd.Slash, replaces);
        }

        if (RefuseInReadOnly(fromParts, from, follows: false) is not LinuxErrno.None and var refusal)
        {
            return Error(refusal);
        }

        if (IsDevice(from) || IsDevice(to))
        {
            return Error(LinuxErrno.Access);
        }

        using var renaming = new Renaming(this);
        using var names = Use(from, to);
        if (!replaces && Path.Exists(to))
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
            return replaces ? HostKernel.Rename(from, to) : HostKernel.RenameToNew(from, to);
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
            return Error((LinuxErrno)HostDirectory.Rename(from, to, replaces));
        }

        if (!replaces)
        {
            return HostKernel.RenameToNew(from, to);
        }

        if (IsLink(to))
        {
            // Not every Windows puts a file in the place of a directory, which a link to one is to it, and to take that away
            // first leaves others without either for a moment. (The link may be the one that is renamed, by a name that the
            // file system takes for the same)
            if (!WindowsFiles.AreSame(from, to))
            {
                if (HostKernel.TryRename(from, to))
                {
                    return 0;
                }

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

        // (a whole path of Windows' that is in a directory which is mounted is one of the place that this is mounted at)
        if (_mounts?.Find(parts) is { Files: DirectoryFileSystem mounted, Names: var place } && Path.IsPathFullyQualified(target)
            && mounted.TargetOf(target) is { } inside)
        {
            return $"/{string.Join('/', [.. place, .. inside.Split('/', StringSplitOptions.RemoveEmptyEntries)])}";
        }

        if (!HasDrives || !Path.IsPathFullyQualified(target) || WindowsPaths.Follow([], target, (0, target.Length), out string[] names) != LinuxErrno.None)
        {
            target = target.Replace('\\', '/');
            return parts is [.. var directory, _] ? WithLongNames(directory, target) : target;
        }

        // (who made the link has named the server that it leads to, and may have written short names, by which the program
        // would find nothing)
        _windowsUser?.TakeServerOf(names);
        return WithLongNames([], "/" + string.Join('/', names));
    }

    /// <summary>What a descriptor of the program's is of, which Linux has a link to it lead to, or null for what has no path.</summary>
    private string? PathOf(int number) => DirectoryOf(number) is { } directory ? "/" + string.Join('/', directory)
        : Find(number) switch
        {
            ContentFile content => content.Path,
            { } open when NumberOfTheSystem(open) is { } own && HostKernel.PathOf(own) is { } hostPath => _mounts?.PathOf(hostPath) ?? hostPath,
            _ => null,
        };

    private long ReadLink(long directory, long path, long buffer, long length)
    {
        var errno = Resolve(directory, path, out string[] parts, out string hostPath, follows: false);
        if (errno != LinuxErrno.None)
        {
            return Error(errno);
        }

        if (IsElsewhere(hostPath, out var files, out string[] rest))
        {
            return files.ReadLink(rest, out string link) is < 0 and var error ? error
                : EndsAsDirectory(path) || length <= 0 ? Error(LinuxErrno.Invalid) : Write(link);
        }

        string text = _memory.ReadCString(path, 4097);
        _ = Follow(directory, text, out string[] names);
        if (_mounts is null)
        {
            TakeDescriptorBehindLink(ref names);
        }

        string? target = FindDescriptor(names, out int number, out rest) && rest.Length == 0 ? PathOf(number) : LinkTargetOf(text, parts, hostPath);
        if (EndsAsDirectory(path) || target is null)
        {
            return Error(IsDirectory(hostPath) || IsDevice(hostPath) || HostKernel.IsFile(hostPath) ? LinuxErrno.Invalid : MissingEntry(hostPath));
        }

        if (length <= 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        return Write(target);

        long Write(string target)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(target);
            int count = (int)Math.Min(bytes.Length, length);
            _memory.Write(buffer, bytes.AsSpan(0, count));
            return count;
        }
    }
}
