<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Design

Rilica compiles LLVM IR into a .NET assembly. This documentation explains how it works and why it is designed this way.
[kernel-direct-cil.md](kernel-direct-cil.md) is the underlying study; [kernel.md](kernel.md) covers building a Linux
kernel with it.

```text
C files
  │ clang --target=wasm64 -emit-llvm          (front end only; or wasm32, or aarch64 for Linux)
  ▼
*.o (LLVM bitcode), archives, and assembly objects
  │ (--lto)        LLVM links modules into one and optimizes them together
  │ rilica ld      symbol resolution, linker-script layout, function table, data image
  │ rilica compile compiles each function to a method in the output assembly
  ▼
Program.dll  →  Rilica.Runtime (memory, function table, helpers), or embedded via --static-link
                and, with a C library, Rilica.Wasi or Rilica.LinuxSyscalls (WASI / Linux syscall hosts)
                or, when targeting it, Rulidot's host
```

## Contents

| Document | Covers |
|---|---|
| [IR model, WebAssembly objects, and linker](design/ir-and-linker.md) | `Rilica.IR` / `Rilica.Llvm` (including `--lto`), `Rilica.Wasm` object reader, and `Rilica.Linker` |
| [Machine code for AArch64](design/aarch64.md) | `Rilica.AArch64`: ELF decoding, inline assembly, lifted instructions, FP, threads, and CPU features |
| [Compiler: assemblies, packaging, and diagnostics](design/compiler-packaging.md) | Assembly layout, state, `--static-link`, `--executable`, `--hosted`, Rulidot host, and unsupported IR/calls |
| [Compiler: memory, host interop, calls, and exceptions](design/compiler-memory-and-calls.md) | Linear memory, `--address-model host`, threads, callbacks, pointer width, stack, calls, `setjmp`/C++ exceptions, and AArch64 ABI |
| [Compiler: values, vectors, optimization, and debug info](design/compiler-codegen.md) | Value lowering, SIMD vectors, inlining, atomics, register/loop/interpreter/branch optimizations, JIT tiers, and source line PDBs |
| [Runtime and WASI host](design/runtime-and-wasi.md) | `Rilica.Runtime` helpers and `Rilica.Wasi` preview 1 host |
| [musl and Linux system calls](design/linux-syscalls.md) | `eng/musl` (including .NET-backed `malloc`), `eng/libcxx` (LLVM `libc++`/`libc++abi`), `eng/rust` (rustc's linker), and `Rilica.LinuxSyscalls` (signals, sockets, process spawning, hosted runs, `ProgramNetwork`, and non-Linux hosts) |

## What is not there yet

- **AArch64 Linux programs**: threads in isolated linear memory (`pthread_create` fails with `EAGAIN`), signals from
  other processes, `fork`, [other programs](design/linux-syscalls.md#other-programs) on Windows, `timerfd`, `inotify`,
  dynamic loading, and most assembly functions (only a subset of AArch64 machine code
  is lifted; see [What is translated of it](design/aarch64.md#what-is-translated-of-it)). The compiler reports calls to
  unsupported APIs ([Calls that cannot work](design/compiler-packaging.md#calls-that-cannot-work)). Functions marked
  with C's `destructor` attribute are not run on exit (the linker warns), while `atexit` handlers are.

- **Precompiled libraries**: `setjmp` calls from machine code, `.init_array` constructors, per-thread variables
  (`.tdata`), COMDAT/merged sections (C++), landing pads that catch exceptions or run destructors, and compiler runtime
  helpers (`__udivti3`, `__floatditf`, `__clear_cache`, `__aarch64_ldadd8_rel`). Objects compiled against glibc headers
  also call functions absent from musl, such as `__printf_chk`.

- **Standalone executables**: terminal settings (`tcgetattr`), so programs cannot read raw keypresses, and non-UTF-8
  file names.

- **Host-addressed programs**: thread-key destructors when a caller-created thread exits. On Intel macOS, cross-process
  file locks (the host grants every requested lock, which is safe only while no other process has the file open) and
  in-memory files (SQLite rejects `PRAGMA journal_mode=WAL` with an I/O error).

- **Rulidot kernels**: a kernel that needs no merge, and one with checked memory. See [kernel.md](kernel.md).
- **Debug info beyond source lines.** PDBs record source lines ([The lines of the
  source](design/compiler-codegen.md#the-lines-of-the-source)); C variables and types are not emitted.
- **Branch weights.** `!prof` branch metadata guides function splitting ([A function as several
  methods](design/compiler-codegen.md#a-function-as-several-methods)) only; blocks are emitted in IR order.
- **Parallel codegen.** Module reading is parallel; code generation is single-threaded (4 seconds for the kernel).
- **Per-thread TLS in isolated or instance-state programs.** Thread-local variables compile as a single shared variable
  across threads. (Hosted programs, whose state is also an object, do give each thread its own.)
- **WebAssembly exceptions and threads**: rejected in both bitcode and WebAssembly objects, as are `v128` vector
  instructions in WebAssembly objects (bitcode vectors are compiled; see
  [Vectors](design/compiler-codegen.md#vectors)).
- **Unsplittable oversized functions.** Large functions are split at single-entry dominated regions ([A function as
  several methods](design/compiler-codegen.md#a-function-as-several-methods)). A single long basic block has no such
  regions and stays one method, which the JIT will not optimize. None of the benchmarked programs contain one.
