using System.Collections.Concurrent;
using System.Reflection;
using Rilica.LinuxSyscalls;

public static partial class Bridge
{
    [ThreadStatic] static Worker? worker;
    static FieldInfo pointer = null!, tlsDelta = null!;
    static MethodInfo startWorker = null!;
    static long tlsStart, tlsSize, tlsAlign;

    static MethodInfo request = null!;
    static MethodInfo[] callbacks = [];

    sealed record Worker(long Base, long StackTop, long Length)
    {
        public object State = null!;
        public long EntrySP;
        public (MethodInfo Entry, object[] Arguments)? Boundary;
    }
    sealed partial class Process
    {
        public readonly ConcurrentDictionary<long, Worker> Starting = new();
        public long MainTP, MainDelta, StackLow, StackHigh;
        public int Snapshotters;
        public readonly CountdownEvent Running = new(1);
    }

    static void ConfigureThreads(Type module, Type state, Type exports)
    {
        pointer = state.GetField("ThreadPointer")!;
        tlsDelta = state.GetField("TlsDelta")!;
        request = exports.GetMethod("poc_request")!;
        callbacks = exports.GetMethods().Where(m => m.Name.StartsWith("poc_worker_", StringComparison.Ordinal))
            .OrderBy(m => int.Parse(m.Name["poc_worker_".Length..])).ToArray();
        startWorker = exports.GetMethod("poc_thread_start")!;
        tlsStart = (long)module.GetField("TlsStart")!.GetValue(null)!;
        tlsSize = (long)module.GetField("TlsSize")!.GetValue(null)!;
        tlsAlign = (long)module.GetField("TlsAlign")!.GetValue(null)!;
    }

    static long InitializeTls(Process process, object state, long storage)
    {
        if (tlsSize == 0) return 0;
        long first = (storage + tlsAlign - 1) & -tlsAlign;
        int size = checked((int)tlsSize);
        process.Mem.GetSpan(tlsStart, size).CopyTo(process.Mem.GetSpan(first, size));
        long delta = first - tlsStart;
        tlsDelta.SetValue(state, delta);
        return delta;
    }

    static void EnableThreads(Process p)
    {
        p.Host.SetGuestPid(p.Pid);
        p.Host.StartIsolated = (argument, _) => RunWorker(p, argument);
        if (p.Saved == null && tlsSize > 0)
            p.MainDelta = InitializeTls(p, p.State, p.Host.Reserve(tlsSize + tlsAlign));
    }

    // Reserve before musl publishes the thread, so failure is synchronous.
    static long CreateWorker(long method, long argument, long requested)
    {
        var p = current;
        if (method != 1 || requested < 0 || requested > 64L << 20) return -11;
        long stack = (Math.Max(requested, 512L << 10) + 4095) & ~4095L;
        long length = stack + tlsSize + tlsAlign;
        long address;
        try { address = p.Host.Reserve(length); }
        catch (OutOfMemoryException) { return -11; }
        var allocation = new Worker(address, address + stack, length);
        if (!p.Starting.TryAdd(argument, allocation)) throw new InvalidOperationException("duplicate pthread arguments");
        p.Running.AddCount();
        long result = SyscallImports.__rilica_syscall(long.MinValue + 3, method, argument, requested, 0, 0, 0);
        if (result < 0 && p.Starting.TryRemove(argument, out _))
        {
            p.Host.Release(address, length);
            p.Running.Signal();
        }
        return result;
    }

    static void RunWorker(Process p, long argument)
    {
        current = p;
        var gate = p.Host.Snapshot;
        gate.EnterReadLock();
        try
        {
            if (!p.Starting.TryRemove(argument, out worker)) throw new InvalidOperationException("missing stack");
            object state = worker.State = Invoke(attach, p.Mem);
            sp.SetValue(state, worker.StackTop);
            InitializeTls(p, state, worker.StackTop);
            Invoke(startWorker, argument, state);
        }
        finally
        {
            if (worker != null) p.Host.Release(worker.Base, worker.Length);
            worker = null;
            gate.ExitReadLock();
            p.Running.Signal();
        }
    }

    static long StackBounds(long address)
    {
        long high = worker?.StackTop ?? current.StackHigh;
        if (high == 0) return 0;
        current.Mem.WriteInt64(address, worker?.Base ?? current.StackLow);
        current.Mem.WriteInt64(address + 8, high);
        return 0;
    }

    public static long poc_invoke_worker(int index, long argument)
    {
        var w = worker ?? throw new InvalidOperationException("missing pthread state");
        var method = callbacks[index];
        w.EntrySP = (long)sp.GetValue(w.State)!;
        w.Boundary = (method, [argument]);
        try { return (long)Invoke(method, argument, w.State); }
        finally { w.Boundary = null; }
    }

    static int RunMain(Process p, Func<int> body)
    {
        p.Host.Snapshot.EnterReadLock();
        try { return body(); }
        finally { p.Host.Snapshot.ExitReadLock(); }
    }

    public static void poc_pause()
    {
        var gate = current.Host.Snapshot;
        if (!gate.IsReadLockHeld) return;
        gate.ExitReadLock();
        gate.EnterReadLock();
    }

    static long Snapshot(Process p)
    {
        if (worker is { Boundary: null }) return -38;
        var gate = p.Host.Snapshot;
        object state = worker?.State ?? p.State;
        lock (gate)
        {
            if (++p.Snapshotters == 1) Invoke(request, 1, state);
        }
        gate.ExitReadLock();
        try
        {
            if (!gate.TryEnterWriteLock(500)) return -11;
            try { return ForkStopped(p, state); }
            finally { gate.ExitWriteLock(); }
        }
        finally
        {
            gate.EnterReadLock();
            lock (gate)
            {
                if (--p.Snapshotters == 0) Invoke(request, 0, state);
            }
        }
    }

    static long CallHost(long n, long a, long b, long c, long d, long e, long f)
    {
        if (current.Host.Snapshot.WaitingWriteCount != 0) poc_pause();
        return SyscallImports.__rilica_syscall(n, a, b, c, d, e, f);
    }
}
