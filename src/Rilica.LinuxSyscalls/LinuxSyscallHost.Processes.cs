using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

// Other programs that the program starts (posix_spawn, system, popen), which run beside it as any other of the user's
// do, and what it does with them after that: it waits for them, and sends them signals. And one in its place (execve).
public sealed partial class LinuxSyscallHost
{
    /// <summary>
    /// Whether the program may start others (<c>posix_spawn</c>, <c>system</c>, <c>popen</c>), on Linux and on macOS, and
    /// put one in its own place if it is all of its process (<c>execve</c>). They run outside of the host, with all rights
    /// of the process's user and all files: so the program has to have those too (<see cref="FileSystemRoot"/>). Otherwise
    /// it is refused them (<c>EACCES</c>), which is told to <see cref="Log"/>.
    /// </summary>
    public bool StartsProcesses { get; set; }

    /// <summary>
    /// The processes that the program has started and that it has not been told the end of. A lock of its own is for them, so
    /// that nobody waits for one that is not here yet and not put in it after its end.
    /// </summary>
    private readonly Dictionary<int, Child> _children = [];

    /// <summary>
    /// Whether the program has ever tried to start one. An attempt that comes to nothing is a process too, whose end the system
    /// tells of: each directory that a program is looked for in and not found is one.
    /// </summary>
    private bool _hasTriedToStart;

    /// <summary>What is known of a process that the program has started.</summary>
    /// <param name="group">The group that it is in.</param>
    private sealed class Child(long group)
    {
        /// <summary>The group that it was in when it was last looked at.</summary>
        public long Group { get; set; } = group;

        /// <summary>What a wait would tell of it that the program had the signal for (<c>CLD_EXITED</c> and those after it), or 0.</summary>
        public int Told { get; set; }

        /// <summary>Whether it is not there any more, and the program asks for it as for one that it has not started.</summary>
        public bool IsForgotten { get; set; }
    }

    private readonly HashSet<string> _toldOfPrograms = [];

    private void LogOnce(string message)
    {
        lock (_toldOfPrograms)
        {
            if (!_toldOfPrograms.Add(message))
            {
                return;
            }
        }

        Log("Rilica.LinuxSyscalls: " + message);
    }

    // ---- Starting ----

    /// <summary>What the C library asks for (<c>struct program</c> of <c>eng/musl/src/process/posix_spawn.c</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct AskedProgram
    {
        /// <summary>The program's path, or its name where it is one in <see cref="Directories"/> (<c>PATH</c>), and otherwise 0.</summary>
        public readonly long Path, Directories;

        /// <summary>Lists of pointers to strings, a null at the end of each.</summary>
        public readonly long Arguments, Variables;

        /// <summary>The first thing to do of a list (<see cref="AskedAction"/>).</summary>
        public readonly long Actions;

        /// <summary>Sets of signals, and the rest of <c>posix_spawnattr_t</c>.</summary>
        public readonly long Mask, Defaults, Flags, Group;
    }

    /// <summary>What is done before the other program begins (musl's <c>struct fdop</c>, which ends in a path).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct AskedAction
    {
        public const int Close = 1, Duplicate = 2, Open = 3, ChangeDirectory = 4, ChangeDirectoryTo = 5;

        /// <summary>Where the path is, from the beginning on.</summary>
        public const int Path = 36;

        /// <summary>The one that was asked for before this one, and the one after it.</summary>
        private readonly long _before;
        public readonly long Next;
        public readonly int Kind, Number, Source, Flags;
        public readonly uint Mode;
    }

    /// <summary>Why the program is not to start another one: an error, or 0 where it may.</summary>
    private long Refusal()
    {
        if (!HostKernel.HasProcesses)
        {
            LogOnce("no other program can be started here (ENOSYS)");
            return Error(LinuxErrno.NotImplemented);
        }

        if (!StartsProcesses || _root != FileSystemRoot)
        {
            LogOnce(StartsProcesses
                ? $"the program is not to start another one, which would have other files than it has itself (EACCES): its {nameof(LinuxSyscallHost)}.{nameof(RootDirectory)} is not {nameof(FileSystemRoot)}"
                : $"the program asks for another one to be started, which it is not to (EACCES): {nameof(LinuxSyscallHost)}.{nameof(StartsProcesses)} says that it may");
            return Error(LinuxErrno.Access);
        }

        return 0;
    }

    private unsafe long StartProgram(long program)
    {
        long refusal = Refusal();
        if (refusal < 0)
        {
            return refusal;
        }

        var asked = MemoryMarshal.Read<AskedProgram>(_memory.GetSpan(program, Unsafe.SizeOf<AskedProgram>()));
        fixed (byte** arguments = PointersTo(asked.Arguments), variables = PointersTo(asked.Variables))
        {
            var process = new HostKernel.NewProgram();
            var used = new List<IDisposable>();
            try
            {
                long result;
                lock (_lock)
                {
                    result = Prepare(process, in asked, used);
                }

                return result < 0 ? result
                    : asked.Directories == 0 ? Start(process, in asked, StringAt(asked.Path, out _), arguments, variables)
                    : StartByName(process, in asked, arguments, variables);
            }
            finally
            {
                foreach (var one in used)
                {
                    one.Dispose();
                }
            }
        }
    }

    /// <summary><c>execve</c>, and <c>execveat</c> of a file that is open (<paramref name="path"/> is 0): only an error comes back.</summary>
    private unsafe long ReplaceProgram(long path, long arguments, long variables, long opened = 0)
    {
        long refusal = Refusal();
        if (refusal < 0)
        {
            return refusal;
        }

        if (!IsTheProcess)
        {
            LogOnce("the program asks for another one in its place, which would end the whole process that it is a part of (ENOSYS)");
            return Error(LinuxErrno.NotImplemented);
        }

        fixed (byte** given = PointersTo(arguments), environment = PointersTo(variables))
        {
            byte* name = path == 0 ? null : StringAt(path, out _);
            var program = new HostKernel.NewProgram();
            var used = new List<IDisposable>();
            try
            {
                int descriptor = -1;
                bool isOfThisProcess = false;
                lock (_lock)
                {
                    long result = Prepare(program, default, used);
                    if (result == 0 && path == 0)
                    {
                        result = DescriptorForProgram((int)opened, used, out descriptor, out isOfThisProcess);
                    }

                    if (result < 0)
                    {
                        return result;
                    }
                }

                long error = program.Replace(name, descriptor, isOfThisProcess, given, environment);
                if (error == Error(LinuxErrno.NotPermitted))
                {
                    LogOnce("another program in the place of this one was refused (EPERM), by itself or since the system lets no thread have descriptors of its own (unshare, close_range)");
                }

                return error;
            }
            finally
            {
                foreach (var one in used)
                {
                    one.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// What the system opens a program by that this one has open: its number where the other program has it too, as a script
    /// needs it, or else what this process has it by.
    /// </summary>
    private long DescriptorForProgram(int number, List<IDisposable> used, out int descriptor, out bool isOfThisProcess)
    {
        (descriptor, isOfThisProcess) = (number, _closedOnExecute.Contains(number));
        var open = Get(number);
        if (open is not SystemFile file)
        {
            return Error(open is null ? LinuxErrno.BadDescriptor : LinuxErrno.Access);
        }

        if (isOfThisProcess)
        {
            used.Add(new Held(file.Handle));
            descriptor = (int)file.Handle.DangerousGetHandle();
        }

        return 0;
    }

    private unsafe long Start(HostKernel.NewProgram process, in AskedProgram asked, byte* path, byte** arguments, byte** variables)
    {
        lock (_children)
        {
            _hasTriedToStart = true;
            long result = process.Start(path, arguments, variables);
            if (result > 0)
            {
                int flags = (int)asked.Flags;
                bool leads = (flags & HostKernel.NewProgram.HasSession) != 0 || ((flags & HostKernel.NewProgram.HasGroup) != 0 && (int)asked.Group == 0);

                // (the number may be there: nobody asks for the end of those that a program ignores the end of)
                _children[(int)result] = new(leads ? result
                    : (flags & HostKernel.NewProgram.HasGroup) != 0 ? (int)asked.Group
                    : HostKernel.GetGroup(0));
            }

            return result;
        }
    }

    /// <summary>
    /// Looks for a program in the directories of <c>PATH</c>, as musl does: what is no program there does not end the search.
    /// </summary>
    /// <remarks>
    /// The system's own <c>posix_spawnp</c> would look in the <c>PATH</c> of this process, which the program may have changed for itself.
    /// </remarks>
    private unsafe long StartByName(HostKernel.NewProgram process, in AskedProgram asked, byte** arguments, byte** variables)
    {
        const int LongestName = 255, LongestPath = 4096;
        byte* start = StringAt(asked.Path, out int length);
        var name = new ReadOnlySpan<byte>(start, length);
        if (name.Contains((byte)'/'))
        {
            return Start(process, in asked, start, arguments, variables);
        }

        if (length is 0 or > LongestName)
        {
            return Error(length == 0 ? LinuxErrno.NoEntry : LinuxErrno.NameTooLong);
        }

        var directories = new ReadOnlySpan<byte>(StringAt(asked.Directories, out length), length);
        var error = LinuxErrno.NoEntry;
        foreach (var part in directories.Split((byte)':'))
        {
            var directory = directories[part];
            if (directory.Length >= LongestPath)
            {
                continue;
            }

            byte[] path = directory.IsEmpty ? [.. name, 0] : [.. directory, (byte)'/', .. name, 0];
            fixed (byte* first = path)
            {
                long result = Start(process, in asked, first, arguments, variables);
                switch (-result)
                {
                    case (long)LinuxErrno.Access:
                        error = LinuxErrno.Access;
                        break;
                    case (long)LinuxErrno.NoEntry or (long)LinuxErrno.NotDirectory:
                        break;
                    default:
                        return result;
                }
            }
        }

        return Error(error);
    }

    /// <summary>
    /// Has another program have what this one has, after all that is to be done before: what it says of descriptors and of
    /// directories is done here, on a list of what this program has open, and the system is told how that has ended.
    /// </summary>
    /// <param name="used">What is not to be closed before the other program has started.</param>
    private long Prepare(HostKernel.NewProgram process, in AskedProgram asked, List<IDisposable> used)
    {
        var given = new Dictionary<int, Descriptor>();
        for (int i = 0; i < _descriptors.Count; i++)
        {
            if (_descriptors[i] is { } open)
            {
                given.Add(i, open);
            }
        }

        var closed = new HashSet<int>(_closedOnExecute);
        string[] directory = _currentDirectory;
        try
        {
            for (long at = asked.Actions; at != 0;)
            {
                var action = MemoryMarshal.Read<AskedAction>(_memory.GetSpan(at, Unsafe.SizeOf<AskedAction>()));
                long result = Do(in action, at + AskedAction.Path, given, closed, used);
                if (result < 0)
                {
                    return result;
                }

                at = action.Next;
            }

            string from = directory == _currentDirectory && IsInDirectoryOfProcess(directory) ? "" : HostPathOf(_currentDirectory);
            if (from.Length > 0)
            {
                if (!HostKernel.NewProgram.HasDirectory)
                {
                    LogOnce("a program cannot be started in another directory than the process is in (ENOSYS): the system's C library is too old for that");
                    return Error(LinuxErrno.NotImplemented);
                }

                process.BeginIn(from);
            }
        }
        finally
        {
            _currentDirectory = directory;
        }

        SetSignals(process, in asked);
        return Give(process, given, closed, used);
    }

    /// <summary>Does one of the things that are asked for: 0, or an error, with which no program is started.</summary>
    /// <param name="given">What the other program has open.</param>
    /// <param name="closed">Which of these are closed when it begins, and those that it has not been given at all.</param>
    private long Do(in AskedAction action, long path, Dictionary<int, Descriptor> given, HashSet<int> closed, List<IDisposable> used)
    {
        int number = action.Number;
        switch (action.Kind)
        {
            case AskedAction.Close:
                // (one that is not open is no error)
                given.Remove(number);
                closed.Add(number);
                return 0;

            case AskedAction.Duplicate:
                if (!given.TryGetValue(action.Source, out var open) || number is < 0 or >= MaximumDescriptors)
                {
                    return Error(LinuxErrno.BadDescriptor);
                }

                given[number] = open;
                closed.Remove(number);
                return 0;

            case AskedAction.Open:
                if (number is < 0 or >= MaximumDescriptors)
                {
                    return Error(LinuxErrno.BadDescriptor);
                }

                long result = Open(CurrentDirectoryDescriptor, path, (uint)action.Flags, action.Mode, out var opened);
                if (result < 0)
                {
                    return result;
                }

                used.Add(opened!);
                given[number] = opened!;
                closed.Remove(number);
                return 0;

            case AskedAction.ChangeDirectory:
                return ChangeDirectory(path);

            case AskedAction.ChangeDirectoryTo:
                if (!given.TryGetValue(number, out var place) || place is not DirectoryDescriptor directory)
                {
                    return Error(place is null ? LinuxErrno.BadDescriptor : LinuxErrno.NotDirectory);
                }

                _currentDirectory = directory.Parts;
                return 0;

            default:
                return Error(LinuxErrno.Invalid);
        }
    }

    private bool IsInDirectoryOfProcess(string[] directory)
    {
        try
        {
            return HostPathOf(directory) == Environment.CurrentDirectory;
        }
        catch (IOException)
        {
            // It was removed
            return false;
        }
    }

    private void SetSignals(HostKernel.NewProgram process, in AskedProgram asked)
    {
        int flags = (int)asked.Flags;
        ulong mask = (flags & HostKernel.NewProgram.HasMask) != 0 ? (ulong)_memory.ReadInt64(asked.Mask) : CurrentSignals.Mask;
        ulong defaults = (flags & HostKernel.NewProgram.HasDefaults) != 0 ? (ulong)_memory.ReadInt64(asked.Defaults) : 0;

        // (.NET ignores this one for itself, and the other program would go on doing so)
        if (!_signalActions[SignalSet.Pipe].IsIgnored)
        {
            defaults |= SignalSet.Of(SignalSet.Pipe);
        }

        flags &= HostKernel.NewProgram.ResetsUser | HostKernel.NewProgram.HasGroup | HostKernel.NewProgram.HasSession;
        process.Set(flags | HostKernel.NewProgram.HasMask | HostKernel.NewProgram.HasDefaults, (int)asked.Group, mask, defaults);
    }

    /// <summary>
    /// Has the other program have the descriptors, each by the program's number. What this process has them by are other
    /// numbers, which nothing else is to have until the other program has started.
    /// </summary>
    private long Give(HostKernel.NewProgram process, Dictionary<int, Descriptor> given, HashSet<int> closed, List<IDisposable> used)
    {
        const int StandardStreams = 3;
        for (int i = 0; i < StandardStreams; i++)
        {
            if (!given.ContainsKey(i))
            {
                closed.Add(i);
            }
        }

        foreach (var (number, open) in given)
        {
            if (closed.Contains(number))
            {
                continue;
            }

            long result = SystemHandleOf(number, open, used, out var handle);
            if (result < 0)
            {
                return result;
            }

            if (handle is null)
            {
                closed.Add(number);
                continue;
            }

            used.Add(new Held(handle));
            if (handle.DangerousGetHandle() == number && HostKernel.IsInherited(number))
            {
                continue;
            }

            process.Give((int)handle.DangerousGetHandle(), number);
        }

        foreach (int number in closed)
        {
            // (whatever else the process has is closed for another program anyway)
            if (HostKernel.IsInherited(number))
            {
                process.Close(number);
            }
        }

        return 0;
    }

    /// <summary>A descriptor that stays open until this is disposed, also where another thread closes it before.</summary>
    private sealed class Held : IDisposable
    {
        private readonly SafeHandle _handle;

        public Held(SafeHandle handle)
        {
            bool isHeld = false;
            handle.DangerousAddRef(ref isHeld);
            _handle = handle;
        }

        public void Dispose() => _handle.DangerousRelease();
    }

    /// <summary>What the system has of a descriptor, or null for one that is the host's own alone.</summary>
    private long SystemHandleOf(int number, Descriptor open, List<IDisposable> used, out SafeHandle? handle)
    {
        SafeFileHandle opened;
        long result;
        switch (open)
        {
            case FileDescriptor file:
                result = file.GetHandleForOthers(out var own);
                handle = own;
                return result;

            case StreamDescriptor { IsOfTheSystem: true } standard:
                handle = new SafeFileHandle(standard.Number, ownsHandle: false);
                return 0;

            case DirectoryDescriptor directory:
                result = HostKernel.Open(HostPathOf(directory.Parts), FileMode.Open, FileAccess.Read, append: false, nonBlocking: false, followsLink: true, 0, out opened);
                break;

            case StreamDescriptor given:
                if (given.Stream != Stream.Null)
                {
                    LogOnce($"the descriptor {number} is a {nameof(Stream)} that the host was given, which another program cannot have: it reads and writes nothing there");
                }

                result = HostKernel.Open("/dev/null", FileMode.Open, FileAccess.ReadWrite, append: false, nonBlocking: false, followsLink: true, 0, out opened);
                break;

            default:
                // (not the counter behind a descriptor of signals, from which another program would not read any)
                handle = open is SystemDescriptor { Signals: null } system ? system.Underlying.SystemHandle : null;
                if (handle is null)
                {
                    LogOnce($"the descriptor {number} is of something that this library makes itself on this system, which another program cannot have: it is closed there");
                }

                return 0;
        }

        used.Add(opened);
        handle = opened;
        return result;
    }

    /// <summary>Where a string of the program's is for the system, once it is known to have an end.</summary>
    private unsafe byte* StringAt(long address, out int length)
    {
        // (page by page: the memory may end behind the string)
        length = 0;
        while (true)
        {
            long at = address + length;
            var bytes = _memory.GetSpan(at, (int)(PageSize - at % PageSize));
            int end = bytes.IndexOf((byte)0);
            if (end >= 0)
            {
                length += end;
                return (byte*)_memory.PointerTo(address, length + 1, writes: false);
            }

            length = checked(length + bytes.Length);
        }
    }

    /// <summary>The strings of a list that a null ends, which this one ends with too. (No list is an empty one, as Linux has it.)</summary>
    private unsafe byte*[] PointersTo(long list)
    {
        var strings = new List<nint>();
        for (long at = list; at != 0; at += sizeof(long))
        {
            long address = _memory.ReadInt64(at);
            if (address == 0)
            {
                break;
            }

            strings.Add((nint)StringAt(address, out _));
        }

        byte*[] pointers = new byte*[strings.Count + 1];
        for (int i = 0; i < strings.Count; i++)
        {
            pointers[i] = (byte*)strings[i];
        }

        return pointers;
    }

    // ---- Waiting ----

    /// <summary>
    /// The options of a wait: that it does not wait, what is told besides an end (and that too, in <c>waitid</c>), that it
    /// stays to be told again, and those for threads, of which one asks for no process that is started here.
    /// </summary>
    private const long NoHang = 1, Stopped = 2, Exited = 4, Continued = 8, NoWait = 0x1000000, OfThreads = 0xe0000000;

    /// <summary>Whether a wait is only for what <c>clone</c> has started without a signal for its end (<c>__WCLONE</c> and not <c>__WALL</c>).</summary>
    private static bool IsForNoProcess(long options)
    {
        const long All = 0x40000000, OfClone = 0x80000000;
        return (options & (All | OfClone)) == OfClone;
    }

    /// <summary><c>wait4</c>.</summary>
    private unsafe long WaitForProcess(long process, long status, long options, long usage)
    {
        const int UsageSize = 144;
        if (((uint)options & ~(NoHang | Stopped | Continued | OfThreads)) != 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (IsForNoProcess(options))
        {
            return Error(LinuxErrno.NoChild);
        }

        int* told = status == 0 ? null : (int*)_memory.PointerTo(status, sizeof(int), writes: true);
        void* used = usage == 0 ? null : _memory.PointerTo(usage, UsageSize, writes: true);
        int found = 0;
        long result = WaitForChild((int)process, (options & NoHang) != 0, (child, waits) =>
            HostKernel.Wait(child, (int)(waits ? options & ~NoHang : options | NoHang), out found, used));
        if (result > 0)
        {
            if (told is not null)
            {
                *told = found;
            }

            NoteCollected(CurrentSignals, NewsOf((int)result, found), stays: false);
        }

        return result;
    }

    /// <summary><c>waitid</c>.</summary>
    /// <param name="usage">Where the system call writes what the process has used, which no C library asks for.</param>
    private unsafe long WaitForNews(long kind, long number, long news, long options, long usage)
    {
        const int Any = 0, Process = 1, Group = 2;
        const long News = Exited | Stopped | Continued;
        if (kind is not (Any or Process or Group) || (kind == Process && (int)number <= 0) || (kind == Group && (int)number < 0)
            || ((uint)options & ~(News | NoHang | NoWait | OfThreads)) != 0 || (options & News) == 0)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (usage != 0)
        {
            LogOnce("waitid does not tell what a process has used (ENOSYS), which wait4 does");
            return Error(LinuxErrno.NotImplemented);
        }

        if (IsForNoProcess(options))
        {
            return Error(LinuxErrno.NoChild);
        }

        // (the group 1, which would be any process as wait4 has it, has one of the program's where that is in it itself)
        const int NoGroup = int.MinValue;
        var told = news == 0 ? null : (HostKernel.ProcessNews*)_memory.PointerTo(news, sizeof(HostKernel.ProcessNews), writes: true);
        int asked = kind == Any ? -1 : kind == Process ? (int)number
            : (int)number != 1 ? -(int)number : HostKernel.GetGroup(0) == 1 ? 0 : NoGroup;
        HostKernel.ProcessNews found = default;
        long result = WaitForChild(asked, (options & NoHang) != 0, (child, waits) =>
        {
            var (childKind, childNumber) = child == asked ? ((int)kind, (int)number) : (Process, child);
            long result = HostKernel.Wait(childKind, childNumber, (int)(waits ? options & ~NoHang : options | NoHang), out found);
            if (result < 0)
            {
                return result;
            }

            if (told is not null && (found.Process != 0 || !waits))
            {
                if (found.Process != 0 && !HasOwners)
                {
                    found.User = _user.User;
                }

                *told = found;
            }

            return found.Process;
        });
        if (result > 0)
        {
            NoteCollected(CurrentSignals, NewsOf(in found), (options & NoWait) != 0);
        }

        return Math.Min(result, 0);
    }

    /// <summary>
    /// Has nobody wait any more for a process that is not there. It may be that another thread has just waited for it, which
    /// has the program be told of that yet (<see cref="NoteCollected"/>).
    /// </summary>
    private void Forget(int process)
    {
        lock (_children)
        {
            if (_children.TryGetValue(process, out var child))
            {
                child.IsForgotten = true;
            }
        }
    }

    /// <summary>
    /// Waits for a process that the program has started: its number, 0 where there is nothing new and the program does not
    /// wait, or an error.
    /// </summary>
    /// <param name="process">Which one, as <c>wait4</c> has it: one, any (-1), or any of a group (0 for the program's own, or less than -1).</param>
    /// <param name="ask">Asks the system for one or several, and waits if it is to.</param>
    /// <remarks>
    /// A library is in a process that may have others too, of .NET's <c>Process</c> for one, which are not to know that
    /// somebody else has waited for theirs: so only those are asked for that the program has started.
    /// </remarks>
    private long WaitForChild(int process, bool returnsAtOnce, Func<int, bool, long> ask)
    {
        if (!HostKernel.HasProcesses)
        {
            return Error(LinuxErrno.NoChild);
        }

        var thread = CurrentSignals;
        if (IsTheProcess || process > 0)
        {
            return !IsTheProcess && !IsChild(process)
                ? Error(LinuxErrno.NoChild)
                : WaitInSystem(thread, returnsAtOnce ? TimeSpan.Zero : null, (Ask: ask, Process: process), static (state, time) => state.Ask(state.Process, time is null));
        }

        const int Longest = 16;
        for (int pause = 1; ; pause = Math.Min(pause * 2, Longest))
        {
            var children = ChildrenOf(process);
            if (children.Count == 0)
            {
                return Error(LinuxErrno.NoChild);
            }

            foreach (int child in children)
            {
                long result = ask(child, false);
                if (result > 0)
                {
                    return result;
                }

                if (result == Error(LinuxErrno.NoChild))
                {
                    // (somebody else has waited for it all the same)
                    Forget(child);
                }
                else if (result < 0)
                {
                    return result;
                }
            }

            if (returnsAtOnce)
            {
                return 0;
            }

            EndWithProgram();
            if ((HasSignals && TakeHandler(thread, endsWait: true)) || (!thread.Waits.Sleep(TimeSpan.FromMilliseconds(pause)) && thread.EndsWait()))
            {
                return Error(LinuxErrno.Interrupted);
            }
        }
    }

    private bool IsChild(int process)
    {
        lock (_children)
        {
            return _children.TryGetValue(process, out var child) && !child.IsForgotten;
        }
    }

    /// <summary>Those that the program has started: all (-1), or those of a group (0 for the program's own, or its number less than that).</summary>
    private List<int> ChildrenOf(int group)
    {
        long asked = group == 0 ? HostKernel.GetGroup(0) : -(long)group;
        lock (_children)
        {
            return [.. _children.Where(static child => !child.Value.IsForgotten).Select(static child => child.Key).ToArray().Where(child => group == -1 || GroupOf(child) == asked)];
        }

        long GroupOf(int child)
        {
            // (macOS does not tell that of one that has ended)
            long found = HostKernel.GetGroup(child);
            return found < 0 ? _children[child].Group : _children[child].Group = found;
        }
    }

    /// <summary>Has the system forget those that have ended and that a library has not waited for.</summary>
    private unsafe void ForgetChildren()
    {
        lock (_children)
        {
            foreach (var (number, child) in _children)
            {
                if (!child.IsForgotten)
                {
                    HostKernel.Wait(number, (int)NoHang, out _, null);
                }
            }

            _children.Clear();
        }
    }

    /// <summary>What the system answers of the program (0 or its number), or of another process that it may know of.</summary>
    private long Of(long process, Func<int, long> asked)
    {
        int number = (int)process;
        return number == 0 || number == _processId ? asked(0)
            : IsTheProcess || IsChild(number) ? asked(number)
            : Error(LinuxErrno.NoProcess);
    }

    // ---- Signals ----

    /// <summary>
    /// <c>kill</c> of another process than the program's own, or null for one that is for the program too, which then sends
    /// it to itself.
    /// </summary>
    private long? SendSignal(long process, long signal)
    {
        int to = (int)process;
        if (to == _processId)
        {
            return null;
        }

        if (!HostKernel.HasProcesses)
        {
            return to is 0 or -1 ? null : Error(LinuxErrno.NoProcess);
        }

        if (to is 0 or -1 || (to < 0 && HostKernel.GetGroup(0) == -(long)to))
        {
            // All of the user's (-1) are none of the program's business, and neither are those of its group that it has not started
            foreach (int child in ChildrenOf(to))
            {
                HostKernel.SendSignal(child, (int)signal);
            }

            return null;
        }

        return to != int.MinValue && (IsTheProcess || IsChild(Math.Abs(to))) ? HostKernel.SendSignal(to, (int)signal) : Error(LinuxErrno.NoProcess);
    }
}
