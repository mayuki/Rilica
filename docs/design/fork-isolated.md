# Resuming an isolated guest after fork

The [experiment](../../eng/experiments/fork-isolated/README.md) ran PostgreSQL 16.6
as a CIL server, serviced two simultaneous libpq connections, and recovered the
committed data after a clean restart. It needed two application-specific entry
points. Each guest process ran a single guest thread.

This branch keeps the experiment out of the CLI, compiler, production syscall host
and default build. Existing host-addressed applications keep the same code path.
The stock [Linux syscall host](linux-syscalls.md) still reports `ENOSYS` for the
clone operation used by musl's `fork`. Finding a reference to `fork` alone would be
a poor reason to change a program's address model. It might never call the function.

## What has to survive a fork

A copy of the guest data and C stack preserves pointers when they are offsets into
linear memory. It does not preserve the CLR call stack, evaluation stack, locals or
return addresses. A child needs to resume at the call site, get zero from `fork`
and continue through the original callers without repeating any earlier effects.
The parent must be able to keep running and see the child's PID.

[ForkPass.cs](../../eng/experiments/fork-isolated/ForkPass.cs) works on Rilica IR
before linking. The harness links the two musl fork objects into the input module
and redirects the specific AArch64 `clone(SIGCHLD, 0)` operation in `_Fork` to
`poc_clone`. Intercepting `fork` itself skipped the handlers registered by
`pthread_atfork`. Keeping musl's wrappers lets them run on the correct sides of
the snapshot.

1. Walk direct calls backwards from the bridge to the selected entry points.
   Split each affected function immediately before each resumable call. Record a
   function ID and a site number in volatile slots in the guest stack frame.
2. A resume edge can bypass an SSA definition. Spill a value when a path from a
   resume block to a use avoids the defining block. Treat a phi input as a use on
   the incoming edge. Static allocas remain at stable offsets on re-entry.
3. The ordinary path checks a guest flag. Only a replay enters the managed host
   to check the copied function ID and site and select the next block. The older
   comparison variant tracked active frames in managed code on every entry and
   return.
4. At the bridge, allocate a new guarded memory and copy the guest bytes. Clone the
   allocation layout and descriptor table before letting the parent continue.
   A separate .NET thread attaches a new instance to the copy, restores the entry
   stack pointer and arguments and follows the recorded calls.
5. On reaching the bridge again, check the leaf stack pointer and clear the replay
   flag. The child now returns zero. It can fork again. The parent's wait collects
   the exit status and removes the child.

The generic test entry is the application's `main` after musl startup. The
experiment cannot infer arbitrary indirect calls, library callbacks, signal frames,
dynamic allocas, variadic frames or all ABI argument shapes. It rejects several
unsupported cases at build time. The path checks are diagnostics. They cannot establish that
arbitrary IR is safe to replay. Use only trusted programs.

## A separate process view over shared resources

[Program.cs](../../eng/experiments/fork-isolated/Program.cs) coordinates guest
processes and [host/](../../eng/experiments/fork-isolated/host/) extends a private
build of the syscall host. The build script stages the affected upstream files
under `work/`. Its source substitutions and the musl IR rewrite depend on the
versions in this checkout.

| Resource | Observed behavior and limits |
|---|---|
| Open files | Each child gets an independent descriptor table, close-on-exec bits and working directory. Aliases share the file position. Parent, child and parent wrote `ABC` in sequence, including a duplicate at FD 44. |
| Pipes and sockets | Duplicating each endpoint before returning to the parent prevents premature EOF or `EPIPE`. Tests exercised `dup2`, redirected stdout, `socketpair`, independent close and EOF. They also passed with Rilica's emulated descriptors forced on Linux. |
| Private and shared memory | Private writes stayed local. A child write to shared pages changed the parent's value from 1 to 9. A shared file mapping remained usable after closing the FD. A private unlinked backing file gives anonymous shared pages a second mapping at the same guest offset. |
| System V segments | A child could look up a pre-existing key, attach, and write a value visible to the parent. The key and attachment metadata are snapshots. Creation and removal across live processes are not coordinated. |
| Signals and wait | Guest PIDs, signal dispositions and masks, a child-local signalfd queue, limited session and parent-death signal support, `SIGUSR1`, `SIGCHLD` and `waitpid` with `WNOHANG` cover the tested paths. Existing epoll registrations, signal deaths, orphan handling and general process groups remain incomplete. |

Shared mappings here require intact read/write ranges and a compatible host page
size. File mappings use Linux descriptor duplication. Partial unmaps, protection
changes and unreadable pages during a full snapshot need more work. Memory use
grows with the number and size of snapshots. A large guest can exhaust memory.
The harness expects every child to be reaped and limits the experiment to 64 child
PIDs. It provides no security boundary between guest and host.

## Why the server needs two entry points

The stock executable in either address model answered `SELECT 40+2` in single-user
mode. In server mode it opened the Unix socket, then failed to start the
checkpointer, background writer and startup process because syscall 220 returned
`ENOSYS`. After the first three children resumed, the next failures were `setsid`
and `prctl(PR_SET_PDEATHSIG)`. A run with System V dynamic shared memory also
failed to look up a segment. The working configuration used POSIX dynamic shared
memory and shared file mappings.

Even the first "ready to accept connections" message was insufficient. Replaying
the original startup call chain failed for the WAL writer started by the child-exit
signal handler and for the backend started by the connection loop. Both child
paths exit without returning to the postmaster. That makes the code above their
entry points unnecessary in a child.

[pgtest/link](../../eng/experiments/fork-isolated/pgtest/link) exposes the bodies
of `StartChildProcess(type)` and `BackendStartup(port)` under new names. Calls to
their original names go through a managed wrapper that saves the method, argument
and guest stack pointer. On restart the child enters that method directly.
Returning from it in the child is an error. Five functions are transformed in
total, the two entry points, `fork_process`, `fork` and `_Fork`. Each child
resumes four of them. The script depends on PostgreSQL 16.6's IR at `-O0`.

The [client](../../eng/experiments/fork-isolated/pgtest/client.c) runs as a
separate native process. PostgreSQL runs with 64 MiB initial guest memory per
process, 4 MiB shared buffers, ten connection slots, one worker slot, no TCP,
autovacuum, WAL senders or logical replication workers. The native bootstrap
server is only used by `initdb`.

| Check | Result |
|---|---|
| Run two connections with distinct `pg_backend_pid()` values | A's uncommitted insert was invisible to B. After commit B read 42. Rolling back another insert left 42. |
| Hold an update in A and send a competing update from B | `pg_locks` showed B waiting. Rolling back A let B see 43. Rolling back B restored 42. |
| Deliver a virtual SIGINT and wait for fast shutdown | A shutdown checkpoint completed. All six children exited with status zero. |
| Restart the CIL server against the same directory | A new client read 42. The second shutdown reaped all five children successfully. |

The original packaged test completed three runs from fresh clusters. The scripts
in this branch also passed the full sequence starting with the upstream source
archive and a new cluster created by the matching native initdb. Crash recovery,
sustained load and production defaults remain untested.

## Costs when the process never forks

The measurements used the source tree of `284f2d2`, musl 1.2.6, Clang 19.1.7
targeting AArch64 Linux, and .NET 10.0.16 on Linux x86-64 with two CPU slots and
4 KiB pages. The [workload](../../eng/experiments/fork-isolated/cases/ordinary.c)
was compiled at `-O2`. A volatile condition kept the fork branch present and
false. zlib came from a separate, untransformed archive.

Times are milliseconds measured inside the guest with `CLOCK_MONOTONIC`. Each
mode ran in ten separate processes in rotating and reversed order with tiered
compilation disabled. Each process ran nine iterations. The table reports the
median of the ten process medians after discarding two warm-up iterations per
process. The scripts check the computation and compression results.

| Configuration | 5M leaf calls | 1M calls with a fork branch | zlib 1.3.1, 32 × 64 KiB |
|---|---:|---:|---:|
| Stock CLI, host | 7.860 | 1.593 | 50.942 |
| Stock CLI, isolated | 8.111 | 1.858 | 63.576 |
| Experimental runner, isolated, no transformation | 7.922 | 1.885 | 63.803 |
| Same runner, managed entry and exit tracking | 7.912 | 11.100 | 63.787 |
| Same runner, guest flag and selective spills | 7.809 | 2.693 | 62.524 |

The stock modes isolate the cost of the address model. Compression took 24.8%
longer in isolated mode on this workload. The last three rows isolate the change
to the IR pass. Compression results overlap across runs. The short function with a
fork branch still cost 0.808 ms extra per million calls (+42.9%). Limiting the
transformed region matters even when the branch is cold. A production design
should preserve the existing host path and make this behavior opt-in.

## Validation and remaining work

The harness compares 11 C examples with GCC across five Clang configurations
(55 comparisons). Four use `-O0` through `-O3` with inlining and sibling calls
disabled, plus a normal `-O2` build. It also checks rejection of a function-pointer
fork, the emulated descriptor path and the known threading limitation.

`pthread_create` and join worked in stock host mode. In isolated mode
`pthread_create` returned `EAGAIN` (11), including in the experimental runner.
The calling thread's TLS value and the three atfork handlers survived the test.
Concurrent guest processes do not establish that a multithreaded guest can fork.
That requires per-thread stack and TLS state, coordination of memory snapshots
with other threads, and rules for locks held by threads absent in the child.
Valkey BGSAVE, Windows and macOS remain unverified.
