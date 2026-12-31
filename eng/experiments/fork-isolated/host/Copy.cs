namespace Rilica.LinuxSyscalls;

public sealed partial class LinuxSyscallHost
{
    // dup and fork share the mask and O_NONBLOCK, but readiness and consumption
    // belong to the reading thread group. Never call Tell under the mask lock.
    sealed class SignalFile(ulong initial, bool nonBlocking)
    {
        readonly HashSet<SignalQueue> queues = [];
        public volatile bool NonBlocking = nonBlocking;
        ulong value = initial;
        public ulong Value => Volatile.Read(ref value);
        public void Add(SignalQueue queue) { lock (queues) queues.Add(queue); }
        public void Remove(SignalQueue queue) { lock (queues) queues.Remove(queue); }
        public void Change(ulong signals)
        {
            SignalQueue[] snapshot;
            lock (queues)
            {
                Volatile.Write(ref value, signals);
                snapshot = [.. queues];
            }
            foreach (var queue in snapshot) queue.Tell(0);
        }
    }

    readonly List<(int Fd, SignalFile Shared)> pendingSignals = new();

    // Bind after Run has installed the child thread group.
    public void BindSignalFiles()
    {
        Dictionary<SignalFile, SystemDescriptor> bound = [];
        foreach (var (fd, shared) in pendingSignals)
        {
            if (bound.TryGetValue(shared, out var first))
            {
                if (Another(first, out var other) < 0) throw new IOException("signalfd alias");
                _descriptors[fd] = other;
                continue;
            }
            if (SystemDescriptors.CreateCounter(0, (int)OpenNonBlocking, out var counter) < 0) throw new IOException("counter");
            if (counter!.Duplicate(out var own) < 0)
            {
                counter.Close();
                throw new IOException("signal counter dup");
            }
            Keep(shared.Value);
            var queue = new SignalQueue(this, own, CurrentSignals.Group, shared);
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _signalQueues,
                static (queues, queue) => queues.Add(queue), queue);
            shared.Add(queue);
            queue.Tell(0);
            _descriptors[fd] = bound[shared] = new SystemDescriptor(counter, signals: queue);
        }
        pendingSignals.Clear();
    }

    ThreadGroup? guest;
    public void BindGuest(int pid)
    {
        _processId = pid;
        guest = CurrentSignals.Group;
        _segments ??= new FamilySegments(this, (LinearProgramMemory)_memory);
    }
    public bool SendGuest(int sender, int signal)
    {
        if (guest == null) return false;
        if (signal != 0) Raise(new SignalInfo(signal, SignalInfo.ByUser, sender, _user.User), guest);
        return true;
    }

    public void ChildExited(int pid, int status)
    {
        if (guest != null)
            RaiseForChild(new SignalInfo(SignalSet.Child, SignalInfo.ChildEnded, pid, _user.User, status & 255), guest);
    }

    public void UsePortableDescriptors() => SystemDescriptors = new EmulatedDescriptors(SystemSockets.OfThisSystem);

    // Called synchronously before either side of a fork may close its files.
    // Each table owns one reference per distinct file, including aliases.
    public void Inherit(LinuxSyscallHost parent, bool exec = false)
    {
        lock (parent._lock)
        {
            if (!exec)
            {
                ((LinearProgramMemory)_memory).CopyLayout((LinearProgramMemory)parent._memory);
                _segments = new FamilySegments(this, (LinearProgramMemory)_memory, (FamilySegments)parent.Segments);
            }
            for (int i = 1; i <= SignalSet.Count; ++i)
                _signalActions[i] = !exec || parent._signalActions[i].IsIgnored ? parent._signalActions[i] : default;
            _blockedAtStart = parent.CurrentSignals.Mask;
            RootDirectory = parent.RootDirectory;
            _currentDirectory = [.. parent._currentDirectory];
            _descriptorLimit = parent._descriptorLimit;
            _descriptors.Clear();
            HashSet<FileDescriptor> seen = new();
            foreach (var open in parent._descriptors)
            {
                if (exec && parent._closedOnExecute.Contains(_descriptors.Count))
                {
                    _descriptors.Add(null);
                    continue;
                }
                switch (open)
                {
                    case SystemDescriptor { Signals: { } queue }:
                        pendingSignals.Add((_descriptors.Count, queue.Shared));
                        _descriptors.Add(null);
                        break;
                    case StreamDescriptor { Channel: not null }:
                        throw new NotSupportedException("process-local descriptor");
                    case SystemDescriptor system:
                        // Keep the exact watched descriptor identity across fork.
                        // An explicit dup still creates a distinct epoll key.
                        system.Retain();
                        _descriptors.Add(system);
                        break;
                    case FileDescriptor file:
                        if (!file.StaysOpen && seen.Add(file)) file.Retain();
                        _descriptors.Add(file);
                        break;
                    default:
                        _descriptors.Add(open);
                        break;
                }
            }
            _lowestFree = exec ? 0 : parent._lowestFree;
            if (!exec) _closedOnExecute.UnionWith(parent._closedOnExecute);
        }
    }
}
