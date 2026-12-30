namespace Rilica.LinuxSyscalls;

public sealed partial class LinuxSyscallHost
{
    readonly List<(int Fd, ulong Mask, int Flags)> pendingSignals = new();

    // A signalfd must read from the child's thread group. This subset
    // creates a new queue for each entry; it does not recreate epoll watches.
    public void BindSignalFiles()
    {
        foreach (var (fd, mask, flags) in pendingSignals)
        {
            if (SystemDescriptors.CreateCounter(0, flags, out var counter) < 0) throw new IOException("counter");
            if (counter!.Duplicate(out var own) < 0)
            {
                counter.Close();
                throw new IOException("signal counter dup");
            }
            Keep(mask);
            var queue = new SignalQueue(this, own, CurrentSignals.Group, mask);
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _signalQueues,
                static (queues, queue) => queues.Add(queue), queue);
            _descriptors[fd] = new SystemDescriptor(counter, signals: queue);
        }
        pendingSignals.Clear();
    }

    ThreadGroup? guest;
    public void BindGuest(int pid)
    {
        _processId = pid;
        guest = CurrentSignals.Group;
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
    public void Inherit(LinuxSyscallHost parent)
    {
        lock (parent._lock)
        {
            ((LinearProgramMemory)_memory).CopyLayout((LinearProgramMemory)parent._memory);
            if (parent._segments is OwnSegments existing) ((OwnSegments)Segments).ImportExisting(existing);
            for (int i = 1; i <= SignalSet.Count; ++i) _signalActions[i] = parent._signalActions[i];
            _blockedAtStart = parent.CurrentSignals.Mask;
            RootDirectory = parent.RootDirectory;
            _currentDirectory = [.. parent._currentDirectory];
            _descriptorLimit = parent._descriptorLimit;
            _descriptors.Clear();
            HashSet<FileDescriptor> seen = new();
            foreach (var open in parent._descriptors)
            {
                switch (open)
                {
                    case SystemDescriptor { Signals: { } queue } signal:
                        if (signal.Underlying.GetFlags() is < 0) throw new IOException("signalfd flags");
                        pendingSignals.Add((_descriptors.Count, queue.Signals, (int)(signal.Underlying.GetFlags() & OpenNonBlocking)));
                        _descriptors.Add(null);
                        break;
                    case StreamDescriptor { Channel: not null }:
                        throw new NotSupportedException("process-local descriptor");
                    case SystemDescriptor system:
                        if (Another(system, out var copy) < 0) throw new IOException("dup");
                        _descriptors.Add(copy);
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
            _lowestFree = parent._lowestFree;
            _closedOnExecute.UnionWith(parent._closedOnExecute);
        }
    }
}
