using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

public sealed unsafe partial class LinuxSyscallHost
{
    public Action<long, long>? StartIsolated { get; set; }
    public void SetGuestPid(int pid) => _processId = pid;

    // A worker holds a read lease whenever it can change the snapshot.
    // Only drop it at a point where the wait touches no guest data.
    public readonly ReaderWriterLockSlim Snapshot = new();
    bool UsesWaiters => TakesHostAddresses || StartIsolated != null;

    void* FutexPointer(long address)
    {
        if (TakesHostAddresses) return (void*)address;
        // Guarded linear memory keeps the same base while growing.
        var bytes = _memory.GetSpan(address, sizeof(int));
        return Unsafe.AsPointer(ref MemoryMarshal.GetReference(bytes));
    }

    int WaitForWord(long address, int value, long timeout, ThreadSignals thread, uint bits)
    {
        int* ptr = (int*)FutexPointer(address);
        bool worker = Snapshot.IsReadLockHeld;
        if (worker) Snapshot.ExitReadLock();
        try { return AtomicWaiters.Wait32(ptr, value, timeout, thread.Waits, bits); }
        finally { if (worker) Snapshot.EnterReadLock(); }
    }

    public long Reserve(long length)
    {
        lock (_lock)
        {
            long result = Map(length, ProtectionReadWrite, MapPrivate | MapAnonymous, -1, 0);
            if (result < 0) throw new OutOfMemoryException("guest thread memory");
            return result;
        }
    }

    public void Release(long address, long length)
    {
        lock (_lock) Unmap(address, length);
    }
}
