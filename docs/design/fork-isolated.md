# Resuming an isolated guest after fork

The [experiment](../../eng/experiments/fork-isolated/README.md) ran PostgreSQL 16.6
as a CIL server, serviced two simultaneous libpq connections, and recovered the
committed data after a clean restart. Valkey 8.0.2 completed `BGSAVE`, an
AOF rewrite and diskless synchronization between two CIL servers. nginx 1.28.0
served static files with two workers, replaced a worker, reloaded its
configuration and ran with guest daemonization enabled. Git 2.50.0 ran its
own subcommands by replacing the calling guest image and forked again for
detached maintenance. These builds use
control flow to find replay entries. Neither
the compiler nor the runner needs a list of application functions. A separate
test runs zstd 1.5.7 with a live pthread pool across a fork.

The experiment builds private copies of the compiler and syscall host. The
CLI, production assemblies and default build are unchanged. Existing host-addressed
applications keep the same code path.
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
before final linking. The harness links the two musl fork objects into the input module
and redirects the specific AArch64 `clone(SIGCHLD, 0)` operation in `_Fork` to
`poc_clone`. Intercepting `fork` itself skipped the handlers registered by
`pthread_atfork`. Keeping musl's wrappers lets them run on the correct sides of
the snapshot.

1. Walk calls backwards from the bridge to the selected entry points.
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

The ordinary replay entry is the application's `main` after musl startup. The
experiment cannot infer arbitrary indirect calls, unknown callbacks, signal frames,
dynamic allocas, variadic frames or all ABI argument shapes. It rejects several
unsupported cases at build time. The path checks are diagnostics. They cannot establish that
arbitrary IR is safe to replay. Use only trusted programs.

## Finding replay entries

The original server tests named the enclosing functions in the build scripts
and provided matching signatures in the runner. That worked for two PostgreSQL
paths and one Valkey path. Each new use of fork needed another adapter.
There is a shorter way to resume a child if it always exits before returning
to the event loop. Its callers above that function never run in the child.

With `FORKLAB_PASS=auto`, [ExitRoots.cs](../../eng/experiments/fork-isolated/ExitRoots.cs)
starts from musl's `fork` and `_Fork` and visits their direct callers.
For each call, it assumes the child received zero and follows the control flow.
It tracks zero through non-escaping integer stack slots and phi inputs, takes
known equality tests and switches, and intersects facts at merges.

- If every reachable return yields zero, continue up to the callers of
  that PID wrapper.
- If the child cannot reach a return at any tracked site in the function,
  select the function as a replay entry. A call marked as non-returning or
  a definition without a return ends that path.
- A possible return of another value prevents selection. With no suitable
  entries the build fails. The original direct-call pass remains available
  for children that return through their callers.

An indirect call through a function argument may also end a child path.
The pass tries that assumption and looks for non-returning functions
supplied as that argument at direct call sites. It emits a pointer comparison
against those targets in the entry wrapper. On a mismatch the caller can still
execute, but a fork on this path gets `ENOSYS`. This permits the same callback
to be loaded dynamically later, as happens when a server replaces a worker.
The [callback test](../../eng/experiments/fork-isolated/cases/callback.c)
also supplies a returning function to check that the guard refuses it.

With `FORKLAB_PASS=hybrid`, the pass also traces calls from remaining
fork sites up to `main`, stopping at proven exit boundaries. The extra
entry `poc_main_resume` can return a status to libc's exit path. This
preserves a child that returns from a helper and needs the rest of `main`.
The [return test](../../eng/experiments/fork-isolated/cases/returns.c)
checks the child's computed result and the parent's copy of a global.

Each selected function retains its original name and signature, including
references held in function pointers. A generated wrapper saves the guest
stack pointer, entry index and up to six integer or pointer arguments on
the calling thread. It calls the moved body through a uniform export
(`poc_auto_N`). A child starts at the same export and follows the recorded
sites down to the clone bridge. A callback or signal handler above this
entry does not have to be replayed. Returning from the entry in the child
is an error.

The runner checks the expected function ID along the recorded edges. A call
through an untracked fork pointer inside an otherwise valid callback gets
`ENOSYS`. Entry wrappers accept nonvariadic signatures with a scalar or
void result and pointer or 1-, 8-, 16-, 32- or 64-bit integer arguments.

### Static libraries and indirect calls

The [link helper](../../eng/experiments/fork-isolated/link-objects) combines
the direct bitcode objects, including `main`. By default it uses `auto` and
leaves archives to the final link. In hybrid mode with additional inputs,
[Build.cs](../../eng/experiments/fork-isolated/Build.cs) first runs the normal
Rilica linker on the unmodified inputs. The pass walks the selected application
modules using the linker's symbol bindings. This includes members pulled in by
other archives and skips overridden weak definitions. The startup code and
the sysroot archive stay outside the transformation. The final link includes
the new imports and exports and checks that the selected application modules
have stayed the same. This costs an extra link and still requires reading the
bitcode members. A production pass could run after symbol resolution and
before layout in a single link.

[Dispatch.cs](../../eng/experiments/fork-isolated/Dispatch.cs) follows an indirect
callee back through loads, stores, aggregate initializers, pointer arithmetic,
phi nodes, selects and arguments of direct calls. It also follows a local
output slot whose address is stored in a table alongside callbacks. It treats
fields of the same table as a set and filters candidates by fixed pointer and
integer signatures. This can include extra targets. An additional potentially
returning path invalidates a short exit boundary even when a direct fork in
the same function has a child that always exits.

At a selected site the pass compares the actual function pointer with the
addresses of the resumable candidates and records the corresponding function
ID. A miss disables snapshots on that edge. The original call still runs.
The callee is separate from the IR argument list, so the spill pass also
saves the target if replay can bypass its definition. Re-reading a mutable
table could call a different function in the child. The analysis does not
track arbitrary aliases, pointer values returned from opaque calls, dynamic
stack frames or nonlocal jumps. A different build can change what it recognizes.

The [archive test](../../eng/experiments/fork-isolated/cases/archive) links
two archives in dependency-reversed order. One member calls through a table
with two returning fork targets. A strong definition replaces a weak fallback.
One target overwrites its table entry before forking. Both children return
through the caller and `main` with distinct computed statuses. An unused member
stays out of the graph, an ordinary callback runs, and a hidden fork target
supplied by an opaque function gets `ENOSYS`. The test matches GCC output
at Clang `-O0` and `-O2`.

## Several threads in one isolated guest

[GuestThreads.cs](../../eng/experiments/fork-isolated/GuestThreads.cs) attaches
one generated state per worker to the process's guarded linear memory. The
threads share C globals, heap, descriptors and signal dispositions. Each gets a
guest stack (at least 512 KiB), thread pointer, TLS block and signal mask. The
host reserves guest stack and TLS storage before publishing the worker to musl
and releases it when the worker finishes. The harness replaces musl's method
address with a fixed token and exports its start routine. The host accepts only
this token for the isolated thread entry.

The private compiler enables atomic operations and exposes the initial TLS
image, size and alignment. Each thread starts with a copy of that image. Its
`llvm.threadlocal.address` adds the thread's offset to the template address.
This covers the tested Clang output. Other ways to address TLS and arbitrary
thread entry points still need validation.

A direct `pthread_create` with a statically known, fork-capable start routine
creates another replay entry. The pass substitutes a trampoline for the start
routine. After musl initializes the thread, the trampoline records the argument,
guest stack pointer and generated state and calls an export for that routine.
The child re-enters that export with the caller's stack bounds, thread pointer,
TLS offset and signal mask. It never repeats thread creation. A test checks the
argument, a side effect that must run only once, the child's new TID and exit
code, and the surviving parent's TLS. Function pointers chosen at runtime and
the legacy frame-tracking pass do not support this case.

Each thread holds a read lock while running guest code. The caller requests a
snapshot, drops its read lock, then takes the write lock to copy memory and
resource tables. Other threads yield at syscall checkpoints. For a module with
direct pthread creation the default pass also inserts a check on loop back
edges. The automatic mode currently relies on syscall checkpoints alone.
The normal path reads an atomic guest flag. A pending request takes the thread
into the host to yield. The child clears the copied request before replay.
Musl runs the fork handlers on each side. Only the caller resumes in the child.

Futex waits use a checked address in the guarded allocation. Child waits and
descriptor polls can also release the read lock while waiting. A blocking
single-buffer transfer on a system descriptor or an epoll wait can write to
guest memory. [Blocking.cs](../../eng/experiments/fork-isolated/host/Blocking.cs)
uses a temporary host buffer for up to 1 MiB and copies results back under the
read lock. The test starts workers blocked in `read`, `poll` and `epoll_wait`.
The child wakes all three through inherited pipes. The child's copies of the
parent's result buffers remain untouched.

If the writer cannot acquire the lock within 500 ms, the bridge returns
`EAGAIN`. This can happen with uninstrumented archives, large or vectored I/O,
other blocking syscalls, or loop polls disabled. The timeout covers lock
acquisition only. It cannot bound time spent in musl or application handlers.
The harness cannot repair locks held by threads absent in the child.
Process-shared futex waits at different virtual addresses and fully general
thread cancellation remain unverified.

## A separate process view over shared resources

[Program.cs](../../eng/experiments/fork-isolated/Program.cs) coordinates guest
processes and [host/](../../eng/experiments/fork-isolated/host/) extends a private
build of the syscall host. The build script stages the affected upstream files
under `work/`. Its source substitutions and the musl IR rewrite depend on the
versions in this checkout.

| Resource | Observed behavior and limits |
|---|---|
| Open files | Each child gets an independent descriptor table, close-on-exec bits and working directory. Aliases share the file position. Parent, child and parent wrote `ABC` in sequence, including a duplicate at FD 44. |
| Pipes and sockets | Retaining each endpoint before returning to the parent prevents premature EOF or `EPIPE`. Tests exercised `dup2`, redirected stdout, `socketpair`, independent close and EOF. They also passed with Rilica's emulated descriptors forced on Linux. |
| Epoll | A fork retains the same system descriptor object and watched FD identity. An explicit `dup` still creates a distinct key. A child consumes a one-shot event, rearms the watch with new data and closes its FDs. The parent sees the new data. A second child deletes the watch. Both descriptor implementations passed on Linux. |
| Private and shared memory | Private writes stayed local. A child write to shared pages changed the parent's value from 1 to 9. A shared file mapping remained usable after closing the FD. A private unlinked backing file gives anonymous shared pages a second mapping at the same guest offset. |
| System V segments | One registry per guest process tree owns keys, IDs and backing files. Each process tracks its own attachments. A child inherited writable and read-only views. A sibling attached by key to a segment created after both processes forked. `IPC_RMID` releases the key immediately. The last detach releases the removed segment. |
| Event and signal descriptors | Duplicates of an `eventfd` share a semaphore counter. A `signalfd` shares its mask and `O_NONBLOCK` across duplicates and children. Each process has a separate readiness counter observing its own pending signals. The test checks `poll`, changes the mask through a duplicate and closes it. |
| Signals and wait | The child inherits dispositions and the calling thread's mask. It starts with no pending signals. The bridge publishes the PID before returning to the parent so an immediate `kill` reaches the child. Tests cover `SIGUSR1`, `SIGUSR2`, `SIGCHLD`, session and parent-death settings, and `WNOHANG`. When two threads wait for one child, only one receives its status. The other gets `ECHILD`. |

Epoll watches on rebound signal counters, process-local stream channels, signal deaths,
orphan handling and general process groups remain incomplete. System V IPC is
local to the guest tree. It does not connect independent harness runs or native
processes and implements a subset of permission and control operations.

Shared mappings here require readable ranges and a compatible host page
size. File mappings use Linux descriptor duplication. Partial unmaps, protection
changes and unreadable pages during a full snapshot need more work. Memory use
grows with the number and size of snapshots. A large guest can exhaust memory.
The harness reserves 64 slots across the process tree. Reaping releases a
slot. A test creates and waits for 80 children in sequence. Guest PIDs increase
monotonically below the separate range for worker TIDs. On parent exit the
runner closes the parent's descriptors and by default gives remaining children
up to six seconds to finish. This lets a logging child observe EOF on its pipe.
`FORKLAB_WAIT_CHILDREN=1` keeps the runner alive until they finish. General
reparenting is still missing. The harness provides no security boundary
between guest and host.

## Running Git subcommands

The [Git experiment](../../eng/experiments/fork-isolated/gittest/prepare)
compiled the original Git 2.50.0 sources at `-O1` for AArch64 musl with
Clang 19 and linked zlib 1.3.1. The build omits curl, OpenSSL, gettext,
iconv, Expat and the scripting language tools. It uses Git's bundled
regular expression implementation. The build passes `libgit.a`, `xdiff/lib.a`,
`reftable/libreftable.a` and `libz.a` separately. The linker selected 287
of 299 application modules, counting the combined direct objects as one.
The hybrid pass rewrote 11 of 6,078 definitions. Both `start_command` and
`daemonize` came from `libgit.a`. No Git function names are configured in
the transformation.

The two fork sites have different child behavior.

- `start_command` gives the short replay path through `fork` and `_Fork`.
  Its child replaces its image or exits.
- `daemonize` returns to the Git command in the child. After a commit,
  the self-executed `maintenance` process forks again. Its child resumes
  nine frames, from `main` through `cmd_main`, `handle_builtin`, `run_builtin`,
  `cmd_maintenance`, `maintenance_run`, `daemonize`, `fork` and `_Fork`. The
  two indirect calls use the built-in command table and a subcommand
  selected by the options parser. Detached GC uses the same first table
  to reach `cmd_gc`.

Before the new exec path, `git commit` could succeed even while its automatic
maintenance subprocess failed. `git repack -ad` failed to execute
`pack-objects`. The [runner](../../eng/experiments/fork-isolated/SelfExec.cs)
now has an opt-in self-exec mode (`FORKLAB_EXEC_SELF=1`). It recognizes
the exact absolute path of the loaded assembly. Other paths return
`ENOENT`. It never delegates that request to a host executable.

1. Read the pathname, argument vector and environment from the old guest.
   The test supports bounded UTF-8 strings and unique environment keys.
   An unsupported pathname leaves the caller and its descriptors intact.
2. Allocate new linear memory and initialize fresh C globals and runtime
   state from the same loaded assembly. Retain the guest working directory,
   signal mask, ignored signals and descriptors without `FD_CLOEXEC`.
   Reset caught signal handlers. Closing the old table releases the exec
   notification pipe so the Git parent can proceed.
3. Unwind the managed frames to the runner, discard the old guest memory,
   and enter musl startup with new arguments and environment. The same
   virtual process keeps its PID, parent, child table and wait status channel.

The [C test](../../eng/experiments/fork-isolated/cases/selfexec.c) compares
native and CIL behavior across a failed exec followed by a successful one.
It checks PID and parent PID, a different argv[0], environment replacement,
working directory, signal dispositions and mask, inherited pipe output, a
closed descriptor and exit status 23. It also modifies a private file mapping
before and after fork. Git exposed this case while merging packed history.
With readable private mappings on 4 KiB pages the child keeps the copied
bytes and restores read-only page protections. It does not reopen the
backing file or keep the original file mapping after fork.

The [integration test](../../eng/experiments/fork-isolated/gittest/run.py)
ran three times on x86-64 Linux with fresh disposable repositories and
64 MiB initial guest memory. Each run issued 33 CIL Git commands. Of 58
forks, 47 matched an exec of the same PID and a successful wait. The
remaining 11 were detached children and finished with status zero.

| Operation | Evidence |
|---|---|
| Init, add, commit and log | Two commits appeared in order. With the default configuration each automatic maintenance subprocess forked its own child. |
| Detached maintenance and GC | `maintenance run --detach --task=pack-refs` started `pack-refs` in the detached child and wrote the expected HEAD to `packed-refs`. The detached child of `gc --detach` launched `repack`, produced a pack index and left no `gc.pid`. |
| Repack and garbage collection | Native Git verified the pack index and objects. During GC the child running `repack` spawned its own `pack-objects` children. |
| Merge and stash | The merge commit had two parents. Stashing a change restored the original file and popping restored the edit. |
| Local clone | `remote-ext` started `upload-pack`, which started `pack-objects`. The receiving side ran `index-pack`. Both HEADs matched. |
| Local push and fetch | Each side created a new commit. The other repository received the expected object ID and file contents. Native `git fsck --full` passed in both repositories. |

The test checks each detached child's parent and completion separately.
The guest can close its standard descriptors and continue after the parent
guest exits. The runner still waits for outstanding children during teardown
(six seconds by default). This verifies the guest control flow and resulting
files. It does not provide an independent daemon that can outlive the runner.

A plain local clone also tries `/bin/sh`, which this mode refuses. For
the three transfers the test uses a private `ext::git %s <path>` URL so
Git's own helper launches the same assembly directly. Only this disposable
test enables that protocol per command. No user remote, network, host
shell, SSH, external hook or credential helper participates in the transfer.

Self-exec requires the sole remaining main guest thread. Other binaries,
execveat, arbitrary byte strings, preservation of pending signals and full
System V IPC behavior across exec remain outside the test. Fork still
copies the guest before exec allocates the replacement image. The stock CLI
and standalone exec path are unchanged.

## nginx workers and daemonization

The [build](../../eng/experiments/fork-isolated/nginx/prepare) uses upstream
nginx 1.28.0 C sources, Clang 19 at `-O1`, AArch64 musl and a 32 MiB initial
guest on x86-64 Linux. The original experiment could serve a static file with
the fork pass disabled and `master_process off`. Its automatic pass failed to
find a child exit boundary because the worker entry is a function pointer.
With the new callback check it rewrote three of 1,171 functions. Hybrid mode
rewrote five, using two different paths in the same assembly.

| Path | Resumed calls | Result |
|---|---|---|
| Start or replace a worker | `ngx_spawn_process → fork → _Fork` | The child enters the worker loop through the checked callback. |
| Detach the master | `main → ngx_daemon → fork → _Fork` | The original guest exits. The child returns from `ngx_daemon` into `main`, then starts workers of its own. |

The first worker launch failed before fork at `ioctl(FIOASYNC)`. With two
workers, HTTP responses alone hid a failed `sendmsg` for the new worker's
control socket. Parallel requests also exposed a race in the epoll watch list
for the inherited listener. Each guest has its own descriptor table lock.
The private build now serializes watch-list updates and duplication on the
shared descriptor itself.

The opt-in [channel experiment](../../eng/experiments/fork-isolated/host/Channels.cs)
tracks `FIOASYNC` and `F_SETOWN` for guest Unix stream socket pairs. It can
signal the guest owner with SIGIO on a peer's `sendmsg`. Payload and readiness
use the underlying socket. A queue associates the byte count with one
duplicated guest socket. The receiver installs that right in its own table.
The [separate test](../../eng/experiments/fork-isolated/cases/rights.c) creates
a socket pair **after** fork, sends one end to the parent and verifies a
reply through it. This subset requires nonblocking control channels using
only `sendmsg` and `recvmsg`, one buffer and no flags. Mixing other reads or
writes, general descriptor passing and all sources of asynchronous I/O
notifications remain outside its scope.

The [HTTP test](../../eng/experiments/fork-isolated/nginx/run.py) ran three
times from fresh temporary directories. All 384 loopback requests returned
200 with the expected body, worker PID and configuration generation. Each
batch used eight client threads. The request counts describe these runs and
are not throughput measurements.

| Configuration | Checks in each run | Responses across three runs |
|---|---|---:|
| No master | The initial guest served the file using epoll. | 48 |
| One worker | A child served the file. The master reaped it with status zero. | 48 |
| Two workers | Both responded. After SIGTERM a replacement responded. After SIGHUP two new workers served the updated configuration. | 144 |
| Guest daemon and two workers | The same sequence passed after a seven-second wait beyond the usual drain deadline. | 144 |

Each two-worker test observed seven matching descriptor transfers and five
workers reaped with status zero. SIGQUIT requested graceful shutdown. Signals
target guest PIDs inside the runner. The .NET process remains in the foreground
even after the initial guest exits. This does not test a detached host service,
TLS, upstream proxying, binary upgrades or uninterrupted requests during reload.
The generated feature header disables the optional `PR_SET_DUMPABLE` call
that gave `ENOSYS` in the first run. The host's dump policy is unchanged.

## Saving and restoring a Valkey database

Valkey 8.0.2 dispatches commands through callbacks. The
[link script](../../eng/experiments/fork-isolated/valkey/link) used the
original server sources built at `-O1`. The pass rewrote 7 of 3,615 definitions,
including `serverFork`, `fork`, `_Fork` and the four entries below.

| Discovered entry | Observed in the [test](../../eng/experiments/fork-isolated/valkey/run.py) |
|---|---|
| `rdbSaveBackground` | `BGSAVE` saved the pre-update value. |
| `rewriteAppendOnlyFileBackground` | `BGREWRITEAOF` completed. The manifest contained base and incremental files. Restart restored both an unchanged key and the later update. |
| `rdbSaveToReplicasSockets` | A second CIL server loaded the initial key by diskless full synchronization. It received a later write, and `WAIT 1 5000` returned 1 on the primary. |
| `sentinelRunPendingScripts` | Detected only. The test did not start Sentinel or execute scripts. |

The replication test used a single authenticated loopback connection for
replication. It did not test failover, partial resynchronization, dual-channel
replication or sustained traffic. Daemonization and arbitrary module forks
remain outside the tested paths.

The stock syscall host silently accepts most memory advice. This guest has no
lazy page reclamation that can be cancelled by a subsequent store. The
experimental host reports `EINVAL` for unsupported `MADV_FREE` while preserving
`MADV_DONTNEED`. Valkey's AArch64 startup check recognizes that response and
skips its Linux copy-on-write probe. It no longer requires
`--ignore-warnings ARM64-COW-BUG`. No kernel check or `/proc` result is
fabricated. Fork copies the whole private guest memory. Valkey's reported
copy-on-write numbers are not measurements of that operation.

With a 96 MiB guest and four I/O threads configured, the test saved the value
`before`, immediately wrote `after` in the parent and waited for the RDB child
to exit successfully. The live parent returned `after`. A fresh CIL server
loaded `before` from disk after `SHUTDOWN NOSAVE`. Three consecutive runs
passed. This checks a small database and a clean shutdown. It does not measure
write throughput, crash recovery or behavior under memory pressure.

<a id="why-the-server-needs-two-entry-points"></a>

## PostgreSQL server processes

The stock executable in either address model answered `SELECT 40+2` in single-user
mode. In server mode it opened the Unix socket, then failed to start the
checkpointer, background writer and startup process because syscall 220 returned
`ENOSYS`. After the first three children resumed, the next failures were `setsid`
and `prctl(PR_SET_PDEATHSIG)`. The original per-process System V tables
also failed to find a dynamically created segment. With the shared registry,
the following server checks passed with both `dynamic_shared_memory_type=posix`
and `dynamic_shared_memory_type=sysv`, each starting from a fresh cluster.

Even the first "ready to accept connections" message was insufficient. Replaying
the original startup call chain failed for the WAL writer started by the child-exit
signal handler and for the backend started by the connection loop. Both child
paths exit without returning to the postmaster. That makes the code above their
entry points unnecessary in a child.

[pgtest/link](../../eng/experiments/fork-isolated/pgtest/link) now passes the
object list to the common helper. For PostgreSQL 16.6 at `-O0`, the pass
rewrote 9 of 23,527 definitions. Six were entries. Each child resumed one
entry and the three shared frames `fork_process`, `fork` and `_Fork`.

The [client](../../eng/experiments/fork-isolated/pgtest/client.c) runs as a
separate native process. The baseline uses 64 MiB initial guest memory per
process, 4 MiB shared buffers, ten connection slots, one worker slot, no TCP,
autovacuum, WAL senders or logical replication workers. The native bootstrap
server is only used by `initdb`.

| Check | Result |
|---|---|
| Run two connections with distinct `pg_backend_pid()` values | A's uncommitted insert was invisible to B. After commit B read 42. Rolling back another insert left 42. |
| Hold an update in A and send a competing update from B | `pg_locks` showed B waiting. Rolling back A let B see 43. Rolling back B restored 42. |
| Deliver a virtual SIGINT and wait for fast shutdown | A shutdown checkpoint completed. All six children exited with status zero. |
| Restart the CIL server against the same directory | A new client read 42. The second shutdown reaped all five children successfully. |

The extended test (`pgtest/run auto`) uses the same assembly. It enables
autovacuum, two worker slots, one WAL sender and a logical replication
worker slot. It passed with POSIX dynamic shared memory and also with
System V dynamic shared memory and the logging collector enabled. The latter
trace exercised all six entries.

| Discovered entry | Evidence |
|---|---|
| `StartChildProcess` | Startup, checkpointer, background writer and WAL writer ran. |
| `BackendStartup` | Two libpq sessions observed distinct backend PIDs. |
| `StartAutoVacLauncher` | The launcher appeared in `pg_stat_activity`. |
| `StartAutoVacWorker` | After 200 inserts the test table's automatic vacuum and analyze counters both increased. |
| `do_start_bgworker` | The logical replication launcher appeared in `pg_stat_activity`. No publications or subscriptions were tested. |
| `SysLogger_Start` | The collector wrote server messages to a file and exited with status zero after the parent closed its descriptors. |

On fast shutdown the logical replication launcher exited with status 1 on
both native and CIL PostgreSQL 16.6. The test accepts that status only for
the PID identified by the server's shutdown log. The collector run accounted
for ten children before restart and eight on the second shutdown. The number
of autovacuum workers can vary with timing. Crash recovery, sustained load
and production defaults remain untested.

## Costs when the process never forks

The original measurements predate the pthread changes. They used the source
tree of `284f2d2`, musl 1.2.6, Clang 19.1.7 targeting AArch64 Linux,
and .NET 10.0.16 on Linux x86-64 with two CPU slots and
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

The same workload at `543e9cc`, before adding loop polls and worker replay,
gave these medians, again in milliseconds.
No workers run during this measurement.

| Configuration | 5M leaf calls | 1M calls with a fork branch | zlib 1.3.1, 32 × 64 KiB |
|---|---:|---:|---:|
| Stock CLI, host | 7.829 | 1.603 | 50.705 |
| Stock CLI, isolated | 7.818 | 1.849 | 61.867 |
| Experimental runner, isolated, no transformation | 7.703 | 2.412 | 62.706 |
| Same runner, managed entry and exit tracking | 7.765 | 10.697 | 62.598 |
| Same runner, guest flag and selective spills | 7.683 | 3.105 | 63.032 |

Within the new runner, turning on the fork pass added 0.693 ms per million
calls to the short function (+28.7%). The zlib difference (+0.5%) fell within
the spread of the samples. Even with the pass disabled, the short function
took 2.412 ms compared with 1.849 ms in stock isolated mode. This comparison
includes changes to code generation, linking and the runner. It does not
isolate the cost of any one change or measure contention during a fork.

## Validation and remaining work

The harness compares 21 C examples with GCC across five Clang configurations
(105 comparisons). Four use `-O0` through `-O3` with inlining and sibling calls
disabled, plus a normal `-O2` build. It also checks rejection of an indirect
fork by the direct pass and its successful replay in hybrid mode, the
emulated descriptor path, threads without the fork pass, and recovery
after refusing a snapshot with loop polls disabled. With automatic entry
selection, [automatic.c](../../eng/experiments/fork-isolated/cases/automatic.c)
checks a renamed callback reached from the main thread, a signal handler
and a pthread at `-O0` and `-O2`. It also checks rejection of an untracked
indirect fork in that callback. A separate negative test verifies that the
pass declines a child returning a computed value to the caller.

The stock host model runs pthreads. Stock isolated mode returned `EAGAIN` from
`pthread_create`. In the experiment four workers used distinct thread IDs, TLS
addresses, `errno` values and signal masks separate from the main thread's.
They waited on a condition variable during fork, then completed 2,000 updates
under a mutex and joined. Another case exercised all three atfork handlers.
The [zstd test](../../eng/experiments/fork-isolated/cases/zstd-workers.c)
built unmodified multithreaded library sources, compressed and decompressed
4 MiB, forked with a live three-worker pool, then repeated the round trip in
the parent with the same pool. Both outputs matched the inputs byte for byte.

The [portable suite](../../eng/experiments/fork-isolated/portable.py) packages
15 precompiled CIL examples and the runtime-only runner. It forces emulated
descriptors and omits tests requiring shared mapping support. A Linux run
cannot establish Windows or macOS behavior. In particular, shared page aliases
require compatible host page sizes and system mapping support.
