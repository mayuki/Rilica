using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Rilica.LinuxSyscalls;

// Programs that an application has put into a file system of its own (MemoryFileSystem.AddProgram), and that a program of the
// application's starts by their paths, as any other. Each runs in this process, with a host of its own, beside the one that
// has started it: no process of the system's is made for it, so that this needs no right to start any.
//
// To the programs they are processes all the same: each has a number, the descriptors that it was given, a parent that is told of
// its end and waits for it, and a group that signals are sent to.
public sealed partial class LinuxSyscallHost
{
    /// <summary>The program that the application has started, and all that were started by it and by each other.</summary>
    /// <param name="first">That one, which the others end with.</param>
    private sealed class ProgramFamily(LinuxSyscallHost first)
    {
        private readonly List<LinuxSyscallHost> _others = [];
        private bool _isOver;

        public LinuxSyscallHost First => first;

        /// <summary>Takes one that is about to begin, unless the first one has ended.</summary>
        public bool TryAdd(LinuxSyscallHost other)
        {
            lock (_others)
            {
                if (!_isOver)
                {
                    _others.Add(other);
                }

                return !_isOver;
            }
        }

        /// <summary>Is told that nothing of one runs any more, and that it has given everything back.</summary>
        public void Remove(LinuxSyscallHost other)
        {
            lock (_others)
            {
                _others.Remove(other);
                Monitor.PulseAll(_others);
            }
        }

        public LinuxSyscallHost? Find(int process) => FindAll(host => host._processId == process) is [var found, ..] ? found : null;

        public List<LinuxSyscallHost> FindAll(Predicate<LinuxSyscallHost> isMeant)
        {
            lock (_others)
            {
                var found = _others.FindAll(isMeant);
                if (!_isOver && isMeant(first))
                {
                    found.Insert(0, first);
                }

                return found;
            }
        }

        /// <summary>
        /// Has the others end, since the first one has: as the system does it with a container whose first process ends. The application has its
        /// streams for itself after that.
        /// </summary>
        public void KillOthers()
        {
            LinuxSyscallHost[] others;
            lock (_others)
            {
                _isOver = true;
                others = [.. _others];
            }

            foreach (var other in others)
            {
                other.SendToHosted(SignalSet.Kill);
            }
        }

        /// <summary>The same, and waits until they have.</summary>
        public void EndOthers()
        {
            KillOthers();
            lock (_others)
            {
                while (_others.Count > 0)
                {
                    Monitor.Wait(_others);
                }
            }
        }
    }

    /// <summary>One that this program has started in this process, and has not waited for.</summary>
    private sealed class StartedProgram(int number, long group, long session)
    {
        public int Number => number;
        public long Group => group;
        public long Session => session;

        /// <summary>What became of it, once it has ended.</summary>
        public SignalInfo? End { get; set; }
    }

    /// <summary>Those that run in this process: null where this program is not of an application's (<see cref="HostedProgram"/>).</summary>
    private ProgramFamily? _family;

    /// <summary>The number of the program that has started this one, or 0 where the application has.</summary>
    private int _parent;

    private bool HasParent => _parent != 0;

    /// <summary>The group of processes that the program is in, and its session. One that the application has started is in those of the application's process.</summary>
    private long _group, _session;

    private long OwnGroup => _family is not null ? _group : HostKernel.HasProcesses ? HostKernel.GetGroup(0) : _processId;

    /// <summary>Is told that the program has ended.</summary>
    private void EndStartedPrograms()
    {
        if (_family?.First == this)
        {
            _family.KillOthers();
        }
    }

    /// <summary>With the lock of <see cref="_children"/>.</summary>
    private readonly Dictionary<int, StartedProgram> _startedPrograms = [];

    /// <summary>Is done as soon as one of them has ended, or there is another process to wait for. With their lock.</summary>
    private TaskCompletionSource _newsOfStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Has all look again that wait for what this program has started. With the lock of <see cref="_children"/>.</summary>
    private void TellOfStarted()
    {
        _newsOfStarted.SetResult();
        _newsOfStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The arguments and the environment that another program has given this one, each string with the zero at its end.</summary>
    private (byte[][] Arguments, byte[][] Variables)? _given;

    // ---- Which file is one ----

    /// <summary>How much of a script is looked at for what it is read by.</summary>
    private const int LongestStart = 256;

    /// <summary>
    /// Finds what is to be started at a path: 0, or an error where there is nothing, or nothing that may be.
    /// </summary>
    /// <param name="program">The program that an application has put there, or null for any other file.</param>
    /// <param name="hostPath">What the system calls the file, if it knows it (<see cref="IsElsewhere(string)"/>).</param>
    /// <param name="isMounted">Whether the path has to do with a file system of the application's, so that it means nothing to the system.</param>
    /// <param name="start">The first bytes of any other file, which say whether it is a script.</param>
    private unsafe long FindToStart(string[] directory, byte[] path, out HostedProgram? program, out string hostPath, out bool isMounted, out byte[] start)
    {
        (program, hostPath, isMounted, start) = (null, "", false, []);
        string text = Encoding.UTF8.GetString(path);
        var end = EndOf(text);
        lock (_lock)
        {
            var errno = Walk(directory, text, follows: true, out string[] parts, ref end);
            if (errno != LinuxErrno.None)
            {
                return Error(errno);
            }

            // (a script is told the path that it was started by, and so that is kept where it can be)
            string[] asked = [.. text.StartsWith('/') ? [] : directory, .. text.Split('/').Where(static name => name is not ("" or "."))];
            hostPath = HostPathOf(parts);
            isMounted = asked.Contains("..") || _mounts!.Find(asked) is not null || _mounts.Find(parts) is not null;
        }

        byte[] bytes = new byte[LongestStart];
        int length = 0;
        if (IsElsewhere(hostPath, out var files, out string[] names))
        {
            long result = files.GetStatus(names, out var status);
            if (result != 0 || (status.Mode & ModeKind) != ModeRegularFile || end != PathEnd.Name || !MayDo(in status, MayExecute))
            {
                return result != 0 ? result : Error(end != PathEnd.Name && !status.IsDirectory ? LinuxErrno.NotDirectory : LinuxErrno.Access);
            }

            program = files.FindProgram(names);
            if (program is not null || (result = files.Open(names, FileMode.Open, FileAccess.Read, 0, out var file)) < 0)
            {
                return program is not null ? 0 : result;
            }

            using (file)
            {
                fixed (byte* first = bytes)
                {
                    length = (int)Math.Max(file!.Read([new HostKernel.Buffer(first, LongestStart)], 0), 0);
                }
            }
        }
        else if (!File.Exists(hostPath))
        {
            return Error(Directory.Exists(hostPath) ? LinuxErrno.Access : MissingEntry(hostPath));
        }
        else if (!HostKernel.HasStatus
            || (HostKernel.GetStatus(hostPath, 0, out var status) == 0 && (status.Mode & ModeKind) == ModeRegularFile && MayDo(in status, MayExecute)))
        {
            try
            {
                using var file = File.OpenHandle(hostPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                length = RandomAccess.Read(file, bytes, 0);
            }
            catch (UnauthorizedAccessException)
            {
                // (the system may start what it lets nobody read)
            }
        }

        start = bytes[..length];
        return 0;
    }

    /// <summary>Whether a file says what it is to be read by, and what that is: a path, and one argument for it at most.</summary>
    private static bool IsScript(ReadOnlySpan<byte> start, [NotNullWhen(true)] out byte[]? interpreter, out byte[]? argument)
    {
        (interpreter, argument) = (null, null);
        if (!start.StartsWith("#!"u8))
        {
            return false;
        }

        int end = start.IndexOf((byte)'\n');
        var line = start[2..(end < 0 ? start.Length : end)].Trim(" \t"u8);
        int length = line.IndexOfAny((byte)' ', (byte)'\t');
        if (length < 0 && end < 0 && start.Length == LongestStart)
        {
            // (the path goes on after that)
            return false;
        }

        interpreter = (length < 0 ? line : line[..length]).ToArray();
        argument = length < 0 ? null : line[length..].Trim(" \t"u8).ToArray();
        return interpreter.Length > 0;
    }

    // ---- Starting ----

    /// <summary>Starts what is at a path of the program's: one that the application has put there in this process, and any other as one of the system's.</summary>
    private unsafe long StartInMounts(in AskedProgram asked, in PreparedProgram prepared, ReadOnlySpan<byte> path, List<IDisposable> used)
    {
        long result = FindToRun(prepared.Directory, path, asked.Arguments, out var inside, out string? outside);
        if (result != 0 || inside is not var (program, arguments))
        {
            return result != 0 ? result : StartOutside(in asked, in prepared, outside!, used);
        }

        byte[][] environment = StringsAt(asked.Variables);
        return HasRoomFor(arguments, environment) ? StartInside(program, arguments, environment, in asked, in prepared) : Error(LinuxErrno.TooManyArguments);
    }

    /// <summary>Finds what runs for a path of the program's, by way of what scripts are read by: 0 and one of the two, or an error.</summary>
    /// <param name="list">The arguments, where the program has them.</param>
    /// <param name="inside">One that the application has put there, and the arguments for it.</param>
    /// <param name="outside">A file of the system's, by what the system calls it.</param>
    private unsafe long FindToRun(string[] directory, ReadOnlySpan<byte> path, long list, out (HostedProgram Program, byte[][] Arguments)? inside, out string? outside)
    {
        const int MostScripts = 4;
        byte[] name = path.ToArray();
        byte[][]? arguments = null;
        (inside, outside) = (null, null);
        for (int depth = 0; ; depth++)
        {
            long result = FindToStart(directory, name, out var program, out string hostPath, out bool isMounted, out byte[] start);
            if (depth == 0 && result == 0 && program is null && !IsElsewhere(hostPath))
            {
                outside = isMounted ? hostPath : Encoding.UTF8.GetString(name);
            }

            if (result == 0 && program is not null)
            {
                // (a program has its own name at least, if an empty one: many read it without a look at their number)
                (inside, outside) = ((program, arguments ?? (StringsAt(list) is [_, ..] given ? given : [[0]])), null);
                return 0;
            }

            if (result == 0 && IsScript(start, out byte[]? interpreter, out byte[]? argument))
            {
                if (depth == MostScripts)
                {
                    outside = null;
                    return Error(LinuxErrno.TooManyLinks);
                }

                // (what it is read by has the name that the script says, and is told what the program calls the script)
                arguments =
                [
                    [.. interpreter, 0], .. argument is null ? [] : (byte[][])[[.. argument, 0]], [.. name, 0], .. (arguments ?? StringsAt(list)).Skip(1),
                ];
                name = interpreter;
                continue;
            }

            if (outside is not null)
            {
                // (the system finds by itself what a script of its own is read by)
                return 0;
            }

            if (result == 0)
            {
                LogOnce(depth == 0
                    ? $"{Encoding.UTF8.GetString(path)} is not to be started (ENOEXEC): of what is in memory or in an overlay that is only what {nameof(MemoryFileSystem)}.{nameof(MemoryFileSystem.AddProgram)} has put there, and scripts for that"
                    : $"the script {Encoding.UTF8.GetString(path)} is not to be started (EACCES): {Encoding.UTF8.GetString(name)}, which is to read it, would not find it, since that is no program of {nameof(MemoryFileSystem)}.{nameof(MemoryFileSystem.AddProgram)}");
            }

            return result != 0 ? result : Error(depth == 0 ? LinuxErrno.NotExecutable : LinuxErrno.Access);
        }
    }

    /// <summary>
    /// Puts a program that the application has put into its files in the place of this one (<c>execve</c>): only an error comes back.
    /// </summary>
    /// <remarks>
    /// This host stays, as it is what the process is to all others: its number, its parent, what it has started, its descriptors and its locks.
    /// The program's threads end as they do with the program, and the first of them goes on with the other one (<see cref="RunHosted"/>).
    /// </remarks>
    private long ReplaceInside(ReadOnlySpan<byte> path, long arguments, long variables)
    {
        string[] directory;
        lock (_lock)
        {
            directory = _currentDirectory;
        }

        long result = FindToRun(directory, path, arguments, out var inside, out string? outside);
        if (outside is not null)
        {
            LogOnce($"the program asks for {outside} in its place, which is a program of the system's (EACCES): only one of {nameof(MemoryFileSystem)}.{nameof(MemoryFileSystem.AddProgram)} can be there");
            return Error(LinuxErrno.Access);
        }

        if (inside is not var (program, given))
        {
            return result;
        }

        byte[][] environment = StringsAt(variables);
        if (!HasRoomFor(given, environment))
        {
            return Error(LinuxErrno.TooManyArguments);
        }

        var own = CurrentSignals;
        if (own.Group.EndFor(new ThreadGroup(this) { Program = program }, own))
        {
            (_given, _blockedAtStart) = ((given, environment), own.Mask);
        }

        throw new LinuxExitException(0);
    }

    /// <summary>Starts a program of the system's, which has none of the mounts.</summary>
    private unsafe long StartOutside(in AskedProgram asked, in PreparedProgram prepared, string path, List<IDisposable> used)
    {
        long refusal = Refusal();
        if (refusal < 0)
        {
            return refusal;
        }

        if (_mounts!.Find([]) is not null)
        {
            LogOnce("the program is not to start another one that would have the files of the system, which it does not have itself (EACCES): there is a file system for /");
            return Error(LinuxErrno.Access);
        }

        var process = new HostKernel.NewProgram();
        lock (_lock)
        {
            long result = Complete(process, in asked, in prepared, used);
            if (result < 0)
            {
                return result;
            }
        }

        fixed (byte* name = Encoding.UTF8.GetBytes(path + '\0'))
        fixed (byte** arguments = PointersTo(asked.Arguments), variables = PointersTo(asked.Variables))
        {
            return Start(process, in asked, name, arguments, variables);
        }
    }

    /// <summary>
    /// Whether Linux gives a program as much: there is room here for more, but whoever has more to say than there is room for finds out by the
    /// error, and starts several programs then.
    /// </summary>
    private static bool HasRoomFor(byte[][] arguments, byte[][] environment)
    {
        // (a quarter of the stack, which has 8 MB where nobody has said otherwise)
        const long LongestString = 1 << 17, Most = 1 << 21;
        long size = 0;
        foreach (byte[] text in (IEnumerable<byte[]>)[.. arguments, .. environment])
        {
            if (text.Length > LongestString)
            {
                return false;
            }

            size += sizeof(long) + text.Length;
        }

        return size <= Most;
    }

    private unsafe byte[][] StringsAt(long list)
    {
        byte*[] pointers = PointersTo(list);
        byte[][] strings = new byte[pointers.Length - 1][];
        for (int i = 0; i < strings.Length; i++)
        {
            strings[i] = [.. System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(pointers[i]), 0];
        }

        return strings;
    }

    private unsafe long StartInside(HostedProgram program, byte[][] arguments, byte[][] variables, in AskedProgram asked, in PreparedProgram prepared)
    {
        if ((asked.Flags & HostKernel.NewProgram.HasGroup) != 0 && (int)asked.Group is not 0 and var group && group != _group && !HasGroup(group))
        {
            return Error(LinuxErrno.NotPermitted);
        }

        var child = new LinuxSyscallHost(new HostProgramMemory(), readsProcessInput: false, hasProcessOutput: false);
        StartedProgram? known = null;
        bool isStarted = false;
        try
        {
            (child._given, child._hosted) = ((arguments, variables), new ThreadGroup(child));
            lock (_lock)
            {
                long result = child.TakeFromParent(this, in asked, in prepared);
                if (result < 0)
                {
                    return result;
                }
            }

            known = new StartedProgram(child._processId, child._group, child._session);
            lock (_children)
            {
                _startedPrograms.Add(known.Number, known);
            }

            if (!_family!.TryAdd(child))
            {
                return Error(LinuxErrno.Again);
            }

            isStarted = child.TryBegin(program.Name, program.Create, (exitCode, error) =>
            {
                // (in this order: who has waited for it does not find it any more)
                var end = child.HowEnded(child.NameOfLatest ?? program.Name, exitCode, error);
                _family.Remove(child);
                NoteEnd(known, end);
            });
            return isStarted ? known.Number : Error(LinuxErrno.Again);
        }
        finally
        {
            if (!isStarted)
            {
                if (known is not null)
                {
                    lock (_children)
                    {
                        _startedPrograms.Remove(known.Number);
                        TellOfStarted();
                    }
                }

                _family!.Remove(child);
                child.Dispose();
            }
        }
    }

    /// <summary>Gives a program what one has of its parent, and what that says of it: 0, or an error. With the parent's lock.</summary>
    private long TakeFromParent(LinuxSyscallHost parent, in AskedProgram asked, in PreparedProgram prepared)
    {
        (_family, _parent, _processId) = (parent._family, parent._processId, NextHostedProcess());
        (_toldOfPrograms, _unknown) = (parent._toldOfPrograms, parent._unknown);
        (HasOwners, HasSurroundings, HasNetwork, StartsProcesses, HasOwnNamedMemory) =
            (parent.HasOwners, parent.HasSurroundings, parent.HasNetwork, parent.StartsProcesses, parent.HasOwnNamedMemory);
        (_user, _creationMask, _maskOfProcess, _priority, _limitOfCore) =
            (parent._user, parent._creationMask, parent._maskOfProcess, parent._priority, parent._limitOfCore);
        (_descriptorLimit, _highestDescriptorLimit) = (parent._descriptorLimit, parent._highestDescriptorLimit);
        (_root, _hostRoot, _mounts, _currentDirectory) = (parent._root, parent._hostRoot, parent._mounts, prepared.Directory);
        (Log, Random, Sleep, _time, _started) = (parent.Log, parent.Random, parent.Sleep, parent._time, parent._started);

        // (the descriptors know each other, and who waits for them)
        SystemDescriptors.StandardInput = parent.SystemDescriptors.StandardInput;
        SystemDescriptors = parent.SystemDescriptors;
        Network = parent.Network;

        int flags = (int)asked.Flags;
        _session = (flags & HostKernel.NewProgram.HasSession) != 0 ? _processId : parent._session;
        _group = (flags & HostKernel.NewProgram.HasSession) != 0 || ((flags & HostKernel.NewProgram.HasGroup) != 0 && (int)asked.Group == 0) ? _processId
            : (flags & HostKernel.NewProgram.HasGroup) != 0 ? (int)asked.Group
            : parent._group;
        ulong defaults = (flags & HostKernel.NewProgram.HasDefaults) != 0 ? (ulong)parent._memory.ReadInt64(asked.Defaults) : 0;
        _blockedAtStart = ((flags & HostKernel.NewProgram.HasMask) != 0 ? (ulong)parent._memory.ReadInt64(asked.Mask) : parent.CurrentSignals.Mask) & ~SignalSet.Unblockable;
        for (int signal = 1; signal <= SignalSet.Count; signal++)
        {
            if (parent._signalActions[signal].IsIgnored && (defaults & SignalSet.Of(signal)) == 0)
            {
                _signalActions[signal] = SignalAction.OfIgnored;
            }
        }

        foreach (var (number, open) in prepared.Given)
        {
            if (prepared.Closed.Contains(number))
            {
                continue;
            }

            if (open is SystemDescriptor { Signals: not null })
            {
                LogOnce($"the descriptor {number} is of the signals of the program that has it (signalfd), and is closed in the one that it starts");
                continue;
            }

            Descriptor? own = open;
            if (open is SystemDescriptor or StreamDescriptor { Channel: not null })
            {
                long result = Another(open, out own);
                if (result < 0)
                {
                    return result;
                }
            }
            else if (!_descriptors.Contains(open))
            {
                open.Share();
            }

            while (_descriptors.Count <= number)
            {
                _descriptors.Add(null);
            }

            _descriptors[number] = own;
        }

        return 0;
    }

    // ---- The end ----

    /// <summary>What a program that has ended is to the one that has started it.</summary>
    private SignalInfo HowEnded(string name, int exitCode, Exception? error)
    {
        const int WrongAccess = 11, WrongNumber = 8;
        if (error is not null)
        {
            try
            {
                Log($"Rilica.LinuxSyscalls: the program {name} (process {_processId}) failed, which ends it as a signal does: {error}");
            }
            catch (Exception)
            {
                // (nothing is below this on the thread, so it would end the application)
            }
        }

        int signal = error is ArithmeticException ? WrongNumber : error is not null ? WrongAccess : _hosted!.EndedBy;
        return new(SignalSet.Child, signal != 0 ? SignalInfo.ChildWasKilled : SignalInfo.ChildEnded, _processId, _user.User, signal != 0 ? signal : exitCode);
    }

    /// <summary>Tells the program that one has ended which it has started.</summary>
    private void NoteEnd(StartedProgram child, in SignalInfo end)
    {
        lock (_children)
        {
            child.End = end;
            if (_signalActions[SignalSet.Child].LeavesNobodyToWaitFor)
            {
                _startedPrograms.Remove(child.Number);
            }

            // (with the lock: a thread that waits for the end is not to go on before the signal is there, whose handler has run then as on Linux)
            if (_hosted is { IsOver: false } program)
            {
                Raise(end, program);
            }

            TellOfStarted();
        }
    }

    /// <summary>What <c>wait4</c> tells of an end.</summary>
    private static int StatusOf(in SignalInfo end) => end.Code == SignalInfo.ChildEnded ? ((int)end.Value & 0xff) << 8 : (int)end.Value;

    /// <summary>Looks for one that has ended in this process: its number, or 0.</summary>
    /// <param name="hasStarted">Whether there are any such as the program asks for.</param>
    /// <param name="news">Is done once another one has ended.</param>
    /// <inheritdoc cref="WaitForChild" path="/param"/>
    private int FindEnded(int process, Action<SignalInfo>? tell, bool stays, out bool hasStarted, out Task news)
    {
        lock (_children)
        {
            (hasStarted, news) = (false, _newsOfStarted.Task);
            long group = process == 0 ? _group : -(long)process;
            foreach (var child in _startedPrograms.Values)
            {
                bool isMeant = process > 0 ? child.Number == process : process == -1 || child.Group == group;
                hasStarted |= isMeant && (tell is not null || child.End is null);
                if (!isMeant || tell is null || child.End is not { } end)
                {
                    continue;
                }

                tell(end);
                if (!stays)
                {
                    _startedPrograms.Remove(child.Number);
                }

                return child.Number;
            }

            return 0;
        }
    }

    // ---- Numbers and signals ----

    /// <summary>
    /// The number of the program that has started this one, or of the first one where that has ended: nobody waits for this one then. It is 0
    /// for one that the application has started.
    /// </summary>
    private int ParentOfHosted => !HasParent ? 0 : (_family!.Find(_parent) ?? _family.First)._processId;

    /// <summary>Whether something is in a group that a program can be put in: one that runs in this process, or a child, also after its end.</summary>
    private bool HasGroup(long group)
    {
        lock (_children)
        {
            if (_startedPrograms.Values.Any(child => child.Group == group) || _children.Values.Any(child => child.Group == group))
            {
                return true;
            }
        }

        return _family!.FindAll(host => host._group == group && host._session == _session).Count > 0;
    }

    /// <summary>The group and the session of a program that runs in this process, or null for any other.</summary>
    /// <param name="process">Its number, or 0 for this one.</param>
    private (long Group, long Session)? FindInFamily(int process)
    {
        if (process == 0 || process == _processId)
        {
            return _family is null ? null : (_group, _session);
        }

        lock (_children)
        {
            if (_startedPrograms.TryGetValue(process, out var child))
            {
                return (child.Group, child.Session);
            }
        }

        return _family?.Find(process) is { } found ? (found._group, found._session) : null;
    }

    /// <summary>
    /// Sends a signal to others that run in this process, as <c>kill</c> names them: 0, an error, or null where there are none such.
    /// </summary>
    private long? SendToFamily(int to, in SignalInfo signal)
    {
        if (_family is null)
        {
            return null;
        }

        long group = to == 0 ? _group : -(long)to;
        int number = signal.Number;
        var meant = _family.FindAll(host => host != this && (to > 0 ? host._processId == to : to == -1 || host._group == group));
        if (meant.Count == 0)
        {
            // (one that has ended is there until somebody has waited for it)
            lock (_children)
            {
                return (to > 0 ? _startedPrograms.ContainsKey(to) : _startedPrograms.Values.Any(child => child.Group == group)) ? 0 : null;
            }
        }

        if (number is < 0 or > SignalSet.Count)
        {
            return Error(LinuxErrno.Invalid);
        }

        if (number != 0 && meant.Exists(host => host._signalActions[number].EffectOf(number) == SignalEffect.Stop))
        {
            LogOnce($"the signal {number} is not sent: a program cannot be stopped here");
            return Error(LinuxErrno.NotImplemented);
        }

        foreach (var host in number == 0 ? [] : meant)
        {
            host.SendToHosted(in signal);
        }

        return 0;
    }
}
