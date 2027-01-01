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
| [C types in the exports](design/typed-exports.md) | How clang reads a library's C headers (`rilica types`), the type description, the types that become part of the assembly, and the comparison with the program |
| [Building C projects](design/toolchain.md) | `Rilica.Cli/Toolchain`: `rilica cc` (clang as a cross compiler), `rilica ld.lld` (its linker), and `rilica env`, `rilica make`, and `rilica cargo` (builds with them): arguments, start files, the public functions of a library, output files, the directory that builds call, and the .NET tool |
| [Runtime and WASI host](design/runtime-and-wasi.md) | `Rilica.Runtime` helpers and `Rilica.Wasi` preview 1 host |
| [musl and Linux system calls](design/linux-syscalls.md) | `eng/musl` (including .NET-backed `malloc`), `eng/libcxx` (LLVM `libc++`/`libc++abi`), Rust programs, and `Rilica.LinuxSyscalls` (signals, sockets, process spawning, hosted runs, `ProgramNetwork`, `Mounts`, and non-Linux hosts) |

## What is not there yet

[support-status.md](support-status.md) lists the C, C++, Rust, AArch64, and system-call features that programs cannot
use, and how the compiler reports them. Missing in the compiler itself:

- **Rulidot kernels**: a kernel that needs no merge, and one with checked memory. See [kernel.md](kernel.md).
- **Debug info beyond source lines.** PDBs record source lines ([The lines of the
  source](design/compiler-codegen.md#the-lines-of-the-source)); C variables and types are not emitted.
- **Branch weights.** `!prof` branch metadata guides function splitting ([A function as several
  methods](design/compiler-codegen.md#a-function-as-several-methods)) only; blocks are emitted in IR order.
- **Parallel codegen.** Module reading is parallel; code generation is single-threaded (4 seconds for the kernel).
- **Per-thread TLS in isolated or instance-state programs.** Thread-local variables compile as a single shared variable
  across threads. (Hosted programs, whose state is also an object, do give each thread its own.)
- **Unsplittable oversized functions.** Large functions are split at single-entry dominated regions ([A function as
  several methods](design/compiler-codegen.md#a-function-as-several-methods)). A single long basic block has no such
  regions and stays one method. The JIT does not optimize it if it exceeds the JIT's limits (none of the benchmarked
  programs contain one), and helpers past the limit for inlining stay calls (`ge25519_elligator2` in libsodium).
