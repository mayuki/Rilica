using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Rilica.LinuxSyscalls;
using Rilica.Runtime;

#if !RUN_ONLY
if (args is ["build", var sysroot, var rootObject, var app, var output])
{
    try
    {
        Build.Compile(sysroot, rootObject, app, output);
        return 0;
    }
    catch (NotSupportedException ex)
    {
        Console.Error.WriteLine($"Unsupported in ForkLab: {ex.Message}");
        return 2;
    }
}
#endif
if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine("Usage: dotnet ForkLab.dll run GUEST.dll [args...]");
    return 2;
}
return Bridge.Run(Assembly.LoadFrom(args[1]), args[1..]);

public static partial class Bridge
{
    readonly record struct Frame(int Id, long Address, int Site);
    sealed partial class Process(int pid, int ppid, LinearMemory memory, Frame[]? path = null) : IDisposable
    {
        public readonly int Pid = pid, Parent = ppid;
        public LinearMemory Mem = memory;
        public LinuxSyscallHost Host = null!;
        public object State = null!;
        public int Argc;
        public long Argv, EntrySP, Minimum;
        public Frame[]? Saved = path;
        public readonly List<Frame> Active = new();
        // Tasks own their own memory. Reaping only needs their final status.
        public readonly ConcurrentDictionary<int, Task<int>> Children = new();
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long ForkBegin, LeafSP;
        public (MethodInfo Entry, object[] Arguments)? Boundary;
        public int Depth;
        public int SessionId = 1;
        public volatile int ParentSignal;
        public readonly object Gate = new();
        public bool Done;
        public void Dispose()
        {
            Host?.Dispose();
            Mem.Dispose();
        }
    }

    static readonly ConcurrentDictionary<int, Process> live = new();
    // Limit unreaped children, not the lifetime number of server requests.
    static readonly SemaphoreSlim childSlots = new(64, 64);
    static int lastPid = 100;
    [ThreadStatic] static Process current = null!;
    static readonly string? rootDirectory = Environment.GetEnvironmentVariable("FORKLAB_DIR");
    static readonly bool timed = Environment.GetEnvironmentVariable("FORKLAB_TIMING") == "1";
    static MethodInfo? replay;
    static MethodInfo[] roots = [];
    static MethodInfo start = null!, entry = null!, attach = null!, exit = null!;
    static FieldInfo sp = null!;
    static bool trace = Environment.GetEnvironmentVariable("FORKLAB_TRACE") == "1";
    static object Invoke(MethodInfo method, params object[] args) =>
        method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null)!;

    static LinearMemory Allocate(long size)
    {
        var m = LinearMemory.TryAllocateGuarded(size) ?? throw new OutOfMemoryException("needs guarded LinearMemory");
        m.Maximum = m.Capacity;
        return m;
    }

    public static int Run(Assembly user, string[] args)
    {
        Type module = user.GetType("Guest.Module", true)!;
        Type exports = user.GetType("Guest.Exports", true)!;
        sp = user.GetType("Guest.State", true)!.GetField("__stack_pointer")!;
        ConfigureThreads(module, sp.DeclaringType!, exports);
        attach = module.GetMethod("Attach")!;
        roots = exports.GetMethods().Where(m => m.Name == "poc_main_resume" || m.Name.StartsWith("poc_auto_", StringComparison.Ordinal))
            .OrderBy(m => m.Name == "poc_main_resume" ? -1 : int.Parse(m.Name["poc_auto_".Length..])).ToArray();
        replay = exports.GetMethod("poc_set_replay");
        entry = exports.GetMethod("poc_app")!;
        exit = exports.GetMethod("exit")!;
        start = exports.GetMethod("_start_c")!;
        long min = Convert.ToInt64(module.GetField("MemoryMinimum")!.GetValue(null));
        long size = long.Parse(Environment.GetEnvironmentVariable("FORKLAB_MIB") ?? "8") << 20;
        if (size < min || size > (512L << 20)) throw new ArgumentOutOfRangeException(nameof(size));
        using var root = current = new Process(lastPid, 1, Allocate(size));
        if (timed) root.Mem.GetSpan(0, checked((int)size)).Clear();
        root.Minimum = min;
        initialize = module.GetMethod("Initialize")!;
        root.State = Invoke(initialize, root.Mem);
        var host = root.Host = new LinuxSyscallHost(root.Mem, min);
        if (Environment.GetEnvironmentVariable("FORKLAB_PORTABLE") == "1") host.UsePortableDescriptors();
        if (rootDirectory != null) host.RootDirectory = rootDirectory;
        if (Environment.GetEnvironmentVariable("FORKLAB_NET") == "1")
        {
            host.HasNetwork = true;
            host.EnvironmentVariables["LC_ALL"] = "C";
        }
        EnableThreads(root);
        ConfigureExec(host, args[0]);
        host.Arguments.AddRange(args);
        // Test harness only: deliver a fast-shutdown request to the virtual
        // guest, never to an OS process or process group.
        using var stop = new CancellationTokenSource();
        if (Environment.GetEnvironmentVariable("FORKLAB_STOP") is string trigger)
        {
            var token = stop.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (File.Exists(trigger)) { Send(1, root.Pid, 2); return; }
                    // Tests atomically rename a "pid signal" file into place.
                    var signal = trigger + ".signal";
                    if (File.Exists(signal))
                    {
                        string[] fields = File.ReadAllText(signal).Trim().Split(' ');
                        if (fields.Length == 2 && int.TryParse(fields[0], out int pid) && int.TryParse(fields[1], out int number))
                            Console.Error.WriteLine($"signal pid={pid} signo={number} result={Send(1, pid, number)}");
                        File.Delete(signal);
                    }
                    await Task.Delay(25, token);
                }
            }, token);
        }
        int result = RunImages(root, ptr => Invoke(start, ptr, root.State));
        CheckFinished(root);
        stop.Cancel();
        return result;
    }

    static void CheckFinished(Process p)
    {
        p.Running.Signal();
        p.Running.Wait();
        lock (p.Gate)
        {
            p.Done = true;
            live.TryRemove(p.Pid, out _);
        }
        foreach (var child in live.Values)
            if (child.Parent == p.Pid && child.ParentSignal is > 0 and var sig)
                Send(p.Pid, child.Pid, sig);
        if (p.Saved != null) throw new InvalidDataException("child never reached its saved fork");
        if (p.Children.IsEmpty) return;
        // A child may rely on EOF from a pipe held until its parent exits.
        // Drop this process's descriptors before draining outstanding tasks.
        p.Host.Dispose();
        var timeout = Environment.GetEnvironmentVariable("FORKLAB_WAIT_CHILDREN") == "1"
            ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(6);
        if (!Task.WhenAll(p.Children.Values).Wait(timeout))
            throw new TimeoutException("unreaped children still running after parent exit");
        foreach (var (pid, child) in p.Children)
        {
            childSlots.Release();
            if (trace) Console.Error.WriteLine($"drain pid={pid} exit={child.Result}");
        }
        p.Children.Clear();
    }

    static int MainBody(Process p) => (int)(entry.GetParameters().Length == 1
        ? Invoke(entry, p.State) : Invoke(entry, p.Argc, p.Argv, p.State));

    // An untransformed callback may run inside a selected entry. Allow a
    // snapshot only when every edge to clone belongs to the recorded path.
    [ThreadStatic] static int expected;
    public static int poc_edge(int from, int to)
    {
        int previous = expected;
        expected = previous == from ? to : 0;
        return previous;
    }
    public static void poc_restore(int previous) => expected = previous;

    public static long poc_invoke(int index, long a, long b, long c, long d, long e, long f)
    {
        object[] args = [a, b, c, d, e, f];
        var p = current;
        var w = worker;
        var method = roots[index < 0 ? ~index : index];
        int previous = expected;
        expected = index < 0 ? 0 : index + 1;
        object state = w?.State ?? p.State;
        var saved = w == null ? (p.Boundary, p.EntrySP) : (w.Boundary, w.EntrySP);
        long stack = (long)sp.GetValue(state)!;
        if (w == null) (p.Boundary, p.EntrySP) = ((method, args), stack);
        else (w.Boundary, w.EntrySP) = ((method, args), stack);
        try { return (long)Invoke(method, [.. args, state]); }
        finally
        {
            expected = previous;
            if (w == null) (p.Boundary, p.EntrySP) = saved;
            else (w.Boundary, w.EntrySP) = saved;
        }
    }

    // Called once by a tiny main wrapper after musl's normal initialization.
    public static int poc_begin(int argc, long argv)
    {
        if (current.Saved != null) throw new InvalidDataException("must not restart musl");
        current.Host.BindGuest(current.Pid);
        current.Host.BindSignalFiles();
        live[current.Pid] = current;
        current.EntrySP = (long)sp.GetValue(current.State)!;
        current.Argc = argc;
        current.Argv = argv;
        return MainBody(current);
    }

    // Only transformed functions push records. Check the reconstructed layout
    // at every step, even for several activations of the same recursive call.
    public static int poc_enter(int id, long pc)
    {
        Process p = current;
        int site = 0;
        if (p.Saved is { } saved)
        {
            site = p.Mem.ReadInt32(pc);
            if (p.Active.Count >= saved.Length || saved[p.Active.Count] != new Frame(id, pc, site) || site <= 0)
                throw new InvalidDataException($"frame mismatch depth={p.Active.Count} fn={id} pcslot={pc:x} site={site}");
            if (trace) Console.Error.WriteLine($"resume pid={p.Pid} depth={p.Active.Count} fn={id} pcslot={pc:x} site={site}");
        }
        p.Active.Add(new Frame(id, pc, site));
        return site;
    }

    public static void poc_leave() => current.Active.RemoveAt(current.Active.Count - 1);

    public static int poc_resume(int id, long pc, long marker, int sites)
    {
        var p = current;
        int site = p.Mem.ReadInt32(pc);
        if (p.Saved == null || p.Mem.ReadInt32(marker) != id || site <= 0 || site > sites)
            throw new InvalidDataException($"unexpected resume in {id} at {site}");
        if (trace) Console.Error.WriteLine($"resume pid={p.Pid} depth={p.Depth} fn={id} pcslot={pc:x} site={site}");
        p.Depth++;
        return site;
    }

    public static long poc_clone()
    {
        Process p = current;
        if (p.Saved is { } saved)
        {
            if (saved.Length != p.Active.Count) throw new InvalidDataException("premature fork on resume");
            if (p.LeafSP != (long)sp.GetValue(p.State)!) throw new InvalidDataException("different leaf stack pointer");
            if (replay != null) Invoke(replay, 0, p.State);
            p.Saved = null;
            return 0;
        }
        if (roots.Length != 0 && expected != -1) return -38;
        if (!childSlots.Wait(0)) return -11;
        long pid = -1;
        try { return pid = Snapshot(p); }
        finally { if (pid < 0) childSlots.Release(); }
    }

    static long ForkStopped(Process p, object state)
    {
        // Reserve the high half of the usable TID range for pthreads.
        int pid = Interlocked.Increment(ref lastPid);
        if (pid is <= 0 or >= 0x20000000) return -11;
        if (timed) p.ForkBegin = Stopwatch.GetTimestamp();
        Frame[] path = p.Active.Select(f => f with { Site = p.Mem.ReadInt32(f.Address) }).ToArray();
        long begin = Stopwatch.GetTimestamp();
        var memory = Allocate(p.Mem.Size);
        int count = checked((int)p.Mem.Size);
        p.Mem.GetSpan(0, count).CopyTo(memory.GetSpan(0, count));
        var ms = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        var child = new Process(pid, p.Pid, memory, path) { EntrySP = worker?.EntrySP ?? p.EntrySP, Argc = p.Argc, Argv = p.Argv };
        child.Boundary = worker?.Boundary ?? p.Boundary;
        child.StackLow = worker?.Base ?? p.StackLow;
        child.StackHigh = worker?.StackTop ?? p.StackHigh;
        child.LeafSP = (long)sp.GetValue(state)!;
        child.SessionId = p.SessionId;
        if (trace || timed) Console.Error.WriteLine(FormattableString.Invariant(
            $"fork parent={p.Pid} child={child.Pid} entry={child.Boundary?.Entry.Name ?? "main"} legacy_frames={path.Length} bytes={count} snapshot_ms={ms:F3}"));
        child.MainTP = (long)pointer.GetValue(state)!;
        child.MainDelta = (long)tlsDelta.GetValue(state)!;
        child.Minimum = p.Minimum;
        child.Host = new LinuxSyscallHost(child.Mem, child.Minimum);
        try
        {
            if (Environment.GetEnvironmentVariable("FORKLAB_PORTABLE") == "1") child.Host.UsePortableDescriptors();
            EnableThreads(child);
            child.Host.HasNetwork = p.Host.HasNetwork;
            child.Host.Inherit(p.Host);
        }
        catch
        {
            child.Host.Dispose();
            child.Dispose();
            throw;
        }
        var task = Task.Factory.StartNew(() =>
        {
            try { return RunChild(child); }
            catch (Exception ex)
            {
                child.Started.TrySetException(ex);
                Console.Error.WriteLine($"child {child.Pid}: {ex}");
                throw;
            }
        },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        // The PID is usable by kill immediately on return from fork.
        child.Started.Task.GetAwaiter().GetResult();
        if (!p.Children.TryAdd(child.Pid, task)) throw new InvalidOperationException("duplicate PID");
        _ = task.ContinueWith(t =>
        {
            lock (p.Gate)
            {
                if (!p.Done && t.IsCompletedSuccessfully) p.Host.ChildExited(child.Pid, t.Result);
            }
        }, TaskContinuationOptions.ExecuteSynchronously);
        return child.Pid;
    }

    static int RunChild(Process child)
    {
        using (child)
        {
            // Keep the inherited stack, arguments and existing mappings intact.
            // The child has a separate allocator with its parent's layout.
            current = child;
            var host = child.Host;
            child.State = Invoke(attach, child.Mem);
            sp.SetValue(child.State, child.EntrySP);
            pointer.SetValue(child.State, child.MainTP);
            tlsDelta.SetValue(child.State, child.MainDelta);
            if (replay != null && child.Saved!.Length == 0) Invoke(replay, 1, child.State);
            Invoke(request, 0, child.State);
            int rc = RunImages(child, _ =>
            {
                host.BindGuest(child.Pid);
                host.BindSignalFiles();
                live[child.Pid] = child;
                child.Started.SetResult();
                if (child.Boundary is { } boundary)
                {
                    expected = Array.IndexOf(roots, boundary.Entry) + 1;
                    object code = Invoke(boundary.Entry, [.. boundary.Arguments, child.State]);
                    if (roots.Length != 0 && boundary.Entry.Name != "poc_main_resume")
                        throw new InvalidDataException("child returned from an exit boundary");
                    Invoke(exit, roots.Length == 0 ? 0 : unchecked((int)(long)code), child.State);
                    return;
                }
                int result = MainBody(child);
                Invoke(exit, result, child.State);
            });
            CheckFinished(child);
            return rc;
        }
    }

    // No guest memory is accessed until the caller writes the exit status.
    static T AwaitChild<T>(Task<T> task)
    {
        if (task.IsCompleted) return task.GetAwaiter().GetResult();
        var gate = current.Host.Snapshot;
        gate.ExitReadLock();
        try { return task.GetAwaiter().GetResult(); }
        finally { gate.EnterReadLock(); }
    }

    // Just the successful-exit subset of AArch64 wait4, including WNOHANG.
    static long Wait(int pid, long status, int options, long usage)
    {
        if (options is not (0 or 1) || usage != 0 || pid == 0 || pid < -1) return -22;
        Process parent = current;
        bool any = pid == -1;
        int rc;
        while (true)
        {
            Task<int> task;
            if (any)
            {
                var children = parent.Children.ToArray();
                if (children.Length == 0) return -10;
                if (options == 1 && !children.Any(pair => pair.Value.IsCompleted)) return 0;
                task = AwaitChild(Task.WhenAny(children.Select(pair => pair.Value)));
                pid = children.First(pair => pair.Value == task).Key;
            }
            else if (!parent.Children.TryGetValue(pid, out task!)) return -10;
            if (!task.IsCompleted && options == 1) return 0;
            rc = AwaitChild(task);
            if (parent.Children.TryRemove(pid, out _)) break;
            if (!any) return -10; // another waiter reaped this child
        }
        childSlots.Release();
        if (trace) Console.Error.WriteLine($"wait pid={pid} exit={rc}");
        if (status != 0) parent.Mem.WriteInt32(status, (rc & 255) << 8);
        // The cost sample has one child at a time and immediately waits.
        if (timed) Console.Error.WriteLine(FormattableString.Invariant(
            $"wait pid={pid} elapsed_ms={Stopwatch.GetElapsedTime(parent.ForkBegin).TotalMilliseconds:F3}"));
        return pid;
    }

    static long Send(int sender, long pid, long signal)
    {
        if ((ulong)signal > 64) return -22;
        if (pid <= 0 || pid > int.MaxValue || !live.TryGetValue((int)pid, out var target)) return -3;
        lock (target.Gate)
            return !target.Done && target.Host.SendGuest(sender, (int)signal) ? 0 : -3;
    }

    static long SetParentSignal(long signal)
    {
        if ((ulong)signal > 64) return -22;
        current.ParentSignal = (int)signal;
        return 0;
    }

    static long ReadParentSignal(long address)
    {
        current.Mem.WriteInt32(address, current.ParentSignal);
        return 0;
    }

    public static long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f) => n switch
    {
        199 when channels && (b & 15) == 1 && a == 1 => TrackPair(a, b, c, d),
        29 when channels && b == 0x5452 => current.Host.SetChannelAsync(a, c),
        25 when channels && b is 8 or 9 => current.Host.ChannelOwner(a, b, c, current.Pid),
        211 or 212 when channels => ChannelMessage(n, a, b, c),
        172 => current.Pid,
        221 when self != null => SelfExec(a, b, c),
        long.MinValue + 2 => StackBounds(a),
        long.MinValue + 3 => CreateWorker(a, b, c),
        157 when current.SessionId != current.Pid => current.SessionId = current.Pid,
        157 => -1,
        156 when a == 0 || a == current.Pid => current.SessionId,
        167 when a == 1 => SetParentSignal(b),
        167 when a == 2 => ReadParentSignal(b),
        129 when a != current.Pid => Send(current.Pid, a, b),
        173 => current.Parent,
        260 => Wait((int)a, b, (int)c, d),
        _ => CallHost(n, a, b, c, d, e, f)
    };

    static readonly bool channels = Environment.GetEnvironmentVariable("FORKLAB_CHANNELS") == "1";

    static long ChannelMessage(long syscall, long fd, long header, long flags)
    {
        if (current.Host.PairMessage(fd, header, flags, syscall == 211, out int notify, out int right) is not long result)
            return CallHost(syscall, fd, header, flags, 0, 0, 0);
        if (trace && right >= 0) Console.Error.WriteLine($"rights pid={current.Pid} syscall={syscall} fd={right}");
        if (notify != 0) Send(current.Pid, notify, 29);
        return result;
    }

    static long TrackPair(long family, long type, long protocol, long addresses)
    {
        var result = CallHost(199, family, type, protocol, addresses, 0, 0);
        if (result == 0) current.Host.TrackPair(current.Mem.ReadInt32(addresses), current.Mem.ReadInt32(addresses + 4));
        return result;
    }
}
