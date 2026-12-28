# Design

Rilica takes a program as LLVM IR and makes a .NET assembly of it. This says how, and why it is the way it is.
[kernel-direct-cil.md](kernel-direct-cil.md) is the study the design follows; [kernel.md](kernel.md) is how a kernel
is built with it.

```text
C files
  │ clang --target=wasm64 -emit-llvm          (a front end and no more; or wasm32, or aarch64 for Linux)
  ▼
*.o (LLVM bitcode), archives, and a few objects of assembly
  │ (--lto)        LLVM links the modules into one and optimizes them as one
  │ rilica ld      symbols, the linker script's layout, the function table, the data image
  │ rilica compile every function to a method; the assembly
  ▼
Program.dll  →  Rilica.Runtime (the memory, the table, the helpers), or in itself what it uses of it (--static-link)
                and, for a program with a C library, Rilica.Wasi or Rilica.LinuxSyscalls (the hosts of WASI and of
                Linux system calls)
                or, compiled for it, Rulidot's host (an assembly for Rulidot's host)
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
| [musl and Linux system calls](design/linux-syscalls.md) | `eng/musl` (including .NET-backed `malloc`) and `Rilica.LinuxSyscalls` (signals, sockets, process spawning, hosted runs, `ProgramNetwork`, and non-Linux hosts) |

## What is not there yet

- **For a program of Linux on AArch64**: threads in a program with a memory of its own (`pthread_create` fails with
  `EAGAIN`), signals from other processes, `fork`, [other programs](design/linux-syscalls.md#other-programs) on Windows, `timerfd` and `inotify`,
  dynamic loading, a libc++ that comes with the sysroot, and most functions in assembly: of their
  machine code only a part is translated ([What is translated of it](design/aarch64.md#what-is-translated-of-it)). The compiler tells a call
  of what is not there ([Calls that cannot work](design/compiler-packaging.md#calls-that-cannot-work)). Functions that C marks `destructor` are not
  called at the end, which the linker warns of; those of `atexit` are.

- **For a library that is compiled already**: calls of `setjmp` from machine code, constructors in `.init_array`, variables
  of each thread (`.tdata`), sections of which the linker takes one of several (C++), and the functions that compilers call
  by themselves (`__udivti3`, `__floatditf`, `__clear_cache`, `__aarch64_ldadd8_rel`). What was compiled with the headers
  of glibc also calls functions that musl does not have, such as `__printf_chk`.

- **For a program that starts by itself**: the settings of its terminal (`tcgetattr`), so that no program reads keys
  as they are pressed, and names of files that are not UTF-8.

- **For a program with addresses of the host**: destructors of a thread's keys when a thread of the caller's ends. On
  macOS with a processor of Intel's, locks on files that other processes see (the host gives every lock that is asked
  for, which is right while no other process has the file open) and files in memory (SQLite refuses
  `PRAGMA journal_mode=WAL` with an I/O error).

- **A kernel for Rulidot's host that needs no merge**, and one for a checked memory. See [kernel.md](kernel.md).
- **Debug information beyond the lines.** A PDB says which line code is from ([The lines of the
  source](design/compiler-codegen.md#the-lines-of-the-source)); the variables and types of C are not read.
- **Branch weights.** `!prof` metadata of branches says which part of a large function is a method of its own ([A function as several methods](design/compiler-codegen.md#a-function-as-several-methods))
  and nothing else; blocks are emitted in the IR's order.
- **Parallel compilation.** Reading is parallel; code generation is one thread (4 seconds for the kernel).
- **A thread-local variable for each thread in a program with a memory of its own**, or with its state in an object. It
  is compiled as one variable, which all threads have. (Those of a program that an application runs, whose state is an
  object too, do have their own.)
- **For WebAssembly, exceptions and threads**: they are reported as not compiled, in bitcode and in an object of WebAssembly
  alike. So are the instructions of vectors in an object of WebAssembly (`v128`); in bitcode they are compiled
  ([Vectors](design/compiler-codegen.md#vectors)).
- **Functions past what the JIT optimizes that have no parts.** A function is compiled as several methods where
  blocks that one block dominates can be taken out of it ([A function as several
  methods](design/compiler-codegen.md#a-function-as-several-methods)). One that is a single long block has no such parts and stays one method, which
  the JIT does not optimize. None of the programs that are measured has such a function.
