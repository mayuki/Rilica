<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The runtime and WASI host (`Rilica.Runtime`, `Rilica.Wasi`)

*Part of the [Rilica design documentation](../design.md).*

## The runtime (`Rilica.Runtime`)

- `LinearMemory`: linear memory, guarded where the platform can reserve virtual address space. Guarded memory grows
  in place up to the host-configured `Maximum`: `memory.grow` (used by C allocators) queries the memory and
  `memory.size` reads its current size, so all sharing instances observe growth. `Maximum` defaults to the initial size
  until raised by the host; a kernel receives all of its memory upfront and cannot grow. On Rulidot's host, size is
  stored in state and growth requests are refused.
- `FunctionTable`: 16-byte entries storing a method address and its type ID. After the program's functions, trailing
  slots hold exported functions whose pointers only the caller takes, plus host callbacks (`AddCallback`,
  `RemoveCallback`) allocated under a lock.
- `Ops`: small, inlined helpers called by generated code. Their names and signatures form the ABI between the compiler
  and compiled assemblies: methods may be added, never changed. Copies or fills exceeding the guarded region (4 GiB)
  trap: shorter out-of-bounds operations hit the guard, whereas longer ones could reach host memory. `CreateImage`,
  `CopyBlock`, and `FillBlock` support host-addressed programs.
- `ProgramLock`: lock held by exports of a host-addressed program when execution is serialized to one thread at a time.
- `LongJumpException`: thrown by `longjmp` until caught by the matching `setjmp`
  ([`setjmp` and `longjmp`](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp)). Callers see it only
  if that frame is no longer active.
- `UnwindException`: carries a C++ exception or Rust panic through or out of the program
  ([Exceptions of the program's language](compiler-memory-and-calls.md#exceptions-of-the-programs-language)).
- `MachineCpu`: exposes optional AArch64 CPU features visible to the program
  ([The processor that a program finds](aarch64.md#the-processor-that-a-program-finds)).
- `TrapException`, `AtomicWaiters`.

## The host of WASI (`Rilica.Wasi`)

`wasi-libc` targets WASI (`wasi_snapshot_preview1`), importing 45 functions. `wasi-sdk` ships it as bitcode archives
(`lib/wasm32-wasip1/llvm-lto`), linked and compiled alongside the program (`crt1-command.o` for startup, `libc.a` for
the rest). `Rilica.Wasi` implements those imports.

- **Static import methods.** `WasiSnapshotPreview1` exposes static methods matching the import names
  (`--import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi`). Each resolves its `WasiHost` from
  thread-local state set by `WasiHost.Run`/`Enter`, falling back to `WasiHost.Default` (static methods have no instance
  parameter, and static-state assemblies have one instance per load anyway).
- **Configurable environment.** Arguments, environment variables, standard streams (defaulting to the host process's),
  `TimeProvider` for clocks, random source, and sleep behavior are all injectable, enabling deterministic runs.
- **Files.** Accessible paths live under host-opened `Preopen` directories, matched by longest prefix in `wasi-libc`.
  Paths are resolved component by component and traversal outside the directory fails with `ENOTCAPABLE`. Existing host
  symlinks are followed regardless of target, and creating symlinks is disallowed—the host does not sandbox directories
  containing outward symlinks. Directory `path_rename` matches the
  [host of Linux system calls](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls).
- **Errors.** Host failures (missing files, out-of-bounds pointers) return `WasiErrno`. Sockets and signals return
  `ENOTSUP`.
- **Exit.** `proc_exit` throws `WasiExitException`, which `WasiHost.Run` converts into the returned exit code without
  running further program code or terminating the host process.

Libraries without `main` link with `crt1-reactor.o`; the host calls `_initialize` once and then exports inside
`WasiHost.Enter`.

`long double` is 128-bit IEEE quad precision ([Values](compiler-codegen.md#values)). `wasi-libc`'s `printf` and `scanf`
convert `long double` only when `libc-printscan-long-double.a` is linked before `libc.a` (a `wasi-libc` convention, not
Rilica's). `sinl`, `cosl`, and `sqrtl` compute all 113 significand bits; `expl`, `logl`, and `powl` alias the `double`
versions on all runtimes.

`wasi-sdk`'s `libc.a` includes one non-bitcode member, `atexit.o`—intentionally kept out of LTO because LLVM's
WebAssembly backend emits `__cxa_atexit` calls after LTO. Rilica reads it as a WebAssembly object (`Rilica.Wasm`), so
`atexit` callbacks and C++ static destructors run in LIFO order when `main` returns or `exit` is called.

C++ programs link `libc++.a` and `libc++abi.a` before `libc.a` and compile with `-fno-exceptions` (matching the
sysroot): containers, strings, streams, virtual dispatch, and static objects work. Exceptions are supported only for
Linux programs
([Exceptions of the program's language](compiler-memory-and-calls.md#exceptions-of-the-programs-language)).
