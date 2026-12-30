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
        public readonly LinearMemory Mem = memory;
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
    static MethodInfo? replay, auxiliary, connection, backgroundSave;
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
        backgroundSave = exports.GetMethod("poc_rdb");
        auxiliary = exports.GetMethod("poc_aux");
        connection = exports.GetMethod("poc_conn");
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
        root.State = Invoke(module.GetMethod("Initialize")!, root.Mem);
        using var host = root.Host = new LinuxSyscallHost(root.Mem, min);
        if (Environment.GetEnvironmentVariable("FORKLAB_PORTABLE") == "1") host.UsePortableDescriptors();
        if (rootDirectory != null) host.RootDirectory = rootDirectory;
        if (backgroundSave != null || Environment.GetEnvironmentVariable("FORKLAB_PG") == "1")
        {
            host.HasNetwork = true;
            host.EnvironmentVariables["LC_ALL"] = "C";
        }
        EnableThreads(root);
        host.Arguments.AddRange(args);
        // Test harness only: deliver a fast-shutdown request to the virtual
        // postmaster, never to an OS process or process group.
        using var stop = new CancellationTokenSource();
        if (auxiliary != null && Environment.GetEnvironmentVariable("FORKLAB_STOP") is string trigger)
        {
            var token = stop.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (File.Exists(trigger)) { Send(1, root.Pid, 2); return; }
                    await Task.Delay(25, token);
                }
            }, token);
        }
        int result = RunMain(root, () => host.Run(ptr => Invoke(start, ptr, root.State)));
        stop.Cancel();
        CheckFinished(root);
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
        if (p.Children.Count != 0) throw new NotSupportedException("PoC requires waiting for all children");
    }

    static int MainBody(Process p) => (int)(entry.GetParameters().Length == 1
        ? Invoke(entry, p.State) : Invoke(entry, p.Argc, p.Argv, p.State));

    // Both PG child paths exit without returning to the postmaster. A host
    // boundary here also works when the caller is a signal handler.
    public static int StartChildProcess(int type) => EnterBoundary(auxiliary!, type);
    public static int BackendStartup(long port) => EnterBoundary(connection!, port);

    public static int rdbSaveBackground(int request, long name, long info, int flags) =>
        EnterBoundary(backgroundSave!, request, name, info, flags);

    static int EnterBoundary(MethodInfo method, params object[] arguments)
    {
        Process p = current;
        var old = (p.Boundary, p.EntrySP);
        p.Boundary = (method, arguments);
        p.EntrySP = (long)sp.GetValue(p.State)!;
        try { return (int)Invoke(method, [.. arguments, p.State]); }
        finally { (p.Boundary, p.EntrySP) = old; }
    }

    // Called once by a tiny main wrapper after musl's normal initialization.
    public static int poc_begin(int argc, long argv)
    {
        if (current.Saved != null) throw new InvalidDataException("must not restart musl");
        current.Host.BindGuest(current.Pid);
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
        if ((auxiliary != null || backgroundSave != null) && p.Boundary == null) return -38;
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
            $"fork parent={p.Pid} child={child.Pid} legacy_frames={path.Length} bytes={count} snapshot_ms={ms:F3}"));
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
            using var host = child.Host;
            child.State = Invoke(attach, child.Mem);
            sp.SetValue(child.State, child.EntrySP);
            pointer.SetValue(child.State, child.MainTP);
            tlsDelta.SetValue(child.State, child.MainDelta);
            if (replay != null && child.Saved!.Length == 0) Invoke(replay, 1, child.State);
            Invoke(request, 0, child.State);
            int rc = RunMain(child, () => host.Run(_ =>
            {
                host.BindGuest(child.Pid);
                host.BindSignalFiles();
                live[child.Pid] = child;
                child.Started.SetResult();
                if (child.Boundary is { } boundary)
                {
                    Invoke(boundary.Entry, [.. boundary.Arguments, child.State]);
                    if (child.StackHigh == 0) throw new InvalidDataException("child returned to server");
                    Invoke(exit, 0, child.State);
                    return;
                }
                int result = MainBody(child);
                Invoke(exit, result, child.State);
            }));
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
        172 => current.Pid,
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
}
