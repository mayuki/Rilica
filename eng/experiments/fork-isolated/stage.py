"""Stage a private build. Stop if a source edit no longer matches the checkout."""
from pathlib import Path
import os

src = Path(os.environ["R"]) / "src"


def stage(source, output, edits):
    text = source.read_text()
    for old, new in edits:
        if old not in text:
            raise RuntimeError(f"missing {old!r} in {source}")
        text = text.replace(old, new)
    if not output.is_file() or output.read_text() != text:
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(text)


compiler = {
    "ModuleCompiler.HostAddresses.cs": [
        ("private bool HasThreads => InitializesItself || IsHosted;",
         "private bool HasThreads => InitializesItself || IsHosted || HasStateArgument;"),
        ("if (!HasThreads || Program.ThreadLocals is null)", """if (!UsesHostAddresses && HasStateArgument)
        {
            ThreadLocalsField = AddThreadField("TlsDelta", SigType.Int64);
            return;
        }

        if (!HasThreads || Program.ThreadLocals is null)"""),
    ],
    "ModuleCompiler.cs": [
        ('module.Fields.Add(Literal(UsesHostAddresses ? "ImageSize"', '''module.Fields.Add(Literal("TlsStart", SigType.Int64, Program.ThreadLocals?.Address ?? 0L));
        module.Fields.Add(Literal("TlsSize", SigType.Int64, Program.ThreadLocals?.Size ?? 0L));
        module.Fields.Add(Literal("TlsAlign", SigType.Int64, (long)(Program.ThreadLocals?.Align ?? 1)));
        module.Fields.Add(Literal(UsesHostAddresses ? "ImageSize"'''),
    ],
    "FunctionCompiler.Intrinsics.cs": [
        ('case "expect" or "expect.with.probability" or "ssa.copy" or "threadlocal.address"',
         '''case "threadlocal.address" when !_module.UsesHostAddresses:
                EmitValue(arguments[0]);
                EmitLoadState(_module.ThreadLocalsField);
                _il.Emit(ILOpCode.Add);
                break;

            case "expect" or "expect.with.probability" or "ssa.copy" or "threadlocal.address"'''),
    ],
}
root = src / "Rilica.Compiler"
for folder in (".", "Emit", "Rulidot", "Merging"):
    for source in (root / folder).glob("*.cs"):
        stage(source, Path("work/compiler") / source.relative_to(root), compiler.get(source.name, []))

syscalls = src / "Rilica.LinuxSyscalls"
stage(syscalls / "LinuxSyscallHost.Files.cs", Path("work/Files.cs"), [
    ("long result = system.Underlying.Duplicate(out var made);",
     "long result; HostDescriptor made;\n        lock (system) result = system.Underlying.Duplicate(out made);"),
    ("private bool _appends;", """private bool _appends;
        private int owners = 1;
        public void Retain() => Interlocked.Increment(ref owners);"""),
    ("HostKernel.EndLocks(Handle, staysOpen: false,", """if (StaysOpen || Interlocked.Decrement(ref owners) != 0) return;
            HostKernel.EndLocks(Handle, staysOpen: false,"""),
    ("case GetStatusFlags when open is SystemDescriptor system:", """case GetStatusFlags when open is SystemDescriptor { Signals: { } queue }:
                return OpenReadWrite | (queue.Shared.NonBlocking ? OpenNonBlocking : 0);

            case GetStatusFlags when open is SystemDescriptor system:"""),
    ("""case SystemDescriptor system:
                        return system.Underlying.SetNonBlocking""", """case SystemDescriptor { Signals: { } changedQueue }:
                        changedQueue.Shared.NonBlocking = (argument & OpenNonBlocking) != 0;
                        return 0;
                    case SystemDescriptor system:
                        return system.Underlying.SetNonBlocking"""),
])

host = {
    "Memory": [
        ("if (advice != AdviceDontNeed)", """// This guest allocator cannot lazily reclaim private pages or
        // cancel that reclamation on the next store (MADV_FREE).
        if (advice == 8) return Error(LinuxErrno.Invalid);
        if (advice != AdviceDontNeed)"""),
    ],
    "Descriptors": [
        # Separate guest descriptor tables have distinct locks, but their
        # inherited descriptor has one shared list of epoll watchers.
        ("long result = !CanBeWaitedFor(watched)", "long result;\n            lock (watched) result = !CanBeWaitedFor(watched)"),
        ("return write ? open.Write(buffers) : open.Read(buffers);",
         "return TransferWhileParked(open, buffers, write);"),
        ("(Epoll: open.Underlying, Found: found,", "(Host: this, Epoll: open.Underlying, Found: found,"),
        ("state.Epoll.WaitForEvents((byte*)state.Found,", "state.Host.WaitForEvents(state.Epoll, (byte*)state.Found,"),
        ("(Descriptors: SystemDescriptors, Asked: asked,", "(Host: this, Descriptors: SystemDescriptors, Asked: asked,"),
        ("state.Descriptors.Poll(state.Asked.AsSpan(0, state.Count), state.Used.AsSpan(0, state.Count), time)",
         "state.Host.PollWhileParked(() => state.Descriptors.Poll(state.Asked.AsSpan(0, state.Count), state.Used.AsSpan(0, state.Count), time), time)"),
        ("public HostDescriptor Underlying { get; } = underlying;", """private int owners = 1;
        public void Retain() => Interlocked.Increment(ref owners);
        public HostDescriptor Underlying { get; } = underlying;"""),
        ("Signals?.Remove();", "if (Interlocked.Decrement(ref owners) != 0) return;\n            Signals?.Remove();"),
    ],
    "SignalDescriptors": [
        ("(open.Underlying.GetFlags() & OpenNonBlocking) != 0", "queue.Shared.NonBlocking"),
        ("ThreadGroup group, ulong signals)", "ThreadGroup group, SignalFile shared)"),
        ("private ulong _signals = signals;", "public SignalFile Shared { get; } = shared;"),
        ("Volatile.Read(ref _signals)", "Shared.Value"),
        ("Volatile.Write(ref _signals, value)", "Shared.Change(value)"),
        ("queue.Signals = asked;\n                        queue.Tell(0);", "queue.Signals = asked;"),
        ("new SignalQueue(this, own, CurrentSignals.Group, asked);",
         "new SignalQueue(this, own, CurrentSignals.Group, new SignalFile(asked, (flags & OpenNonBlocking) != 0));\n        made.Shared.Add(made);"),
        ("                    counter.Close();", "                    Shared.Remove(this);\n                    counter.Close();"),
    ],
    "StartedThreads": [
        ("Host.IsTheProcess || Host._hosted == this", "Host.StartIsolated != null || Host.IsTheProcess || Host._hosted == this"),
        ("if (!TakesHostAddresses)", "if (!TakesHostAddresses && (StartIsolated == null || method != 1))"),
        ("if (_instance is { } program)", """if (!TakesHostAddresses)
            {
                StartIsolated!(argument, method);
            }
            else if (_instance is { } program)"""),
    ],
    "Threads": [
        ("Environment.ProcessId + (long)managedThreadId;", "0x20000000L + managedThreadId;"),
        ("private long ThreadId => TakesHostAddresses ?", "private long ThreadId => TakesHostAddresses || StartIsolated != null ?"),
        ("TakesHostAddresses ? AtomicWaiters.Notify((void*)address", "UsesWaiters ? AtomicWaiters.Notify(FutexPointer(address)"),
        ("return TakesHostAddresses ? WaitForThread", "return UsesWaiters ? WaitForThread"),
        ("AtomicWaiters.Wait32((int*)address, value, left, thread.Waits, bits)",
         "WaitForWord(address, value, left, thread, bits)"),
    ],
    "": [
        ("SystemDescriptors.Dispose();", "(_segments as FamilySegments)?.Dispose();\n        SystemDescriptors.Dispose();"),
        ("IsTheProcess || _hosted is not null ? _processId", "StartIsolated != null || IsTheProcess || _hosted is not null ? _processId"),
    ],
}
for suffix, edits in host.items():
    name = "LinuxSyscallHost" + ("." + suffix if suffix else "") + ".cs"
    stage(syscalls / name, Path("work") / name, edits)
