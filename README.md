<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Rilica

Rilica (**A**ssorted tools for **CIL** and **IR**, spelled backwards) links and compiles LLVM IR directly to CIL
(.NET IL). It turns C, C++, and Rust built for Arm64 Linux (`aarch64-unknown-linux-musl`)—along with AArch64 assembly
and prebuilt static libraries—into .NET assemblies, without WebAssembly or native shared libraries.

```text
C / C++ / Rust (aarch64-unknown-linux-musl)
  └─ clang / rustc (-emit-llvm) ──▶ LLVM bitcode (+ .S / .a)
                                      └─ rilica compile ──▶ .NET assembly (JIT / ReadyToRun / Native AOT)
```

Use it to:

- **Build .NET executables** (`--executable`) that run via `dotnet` or publish as self-contained Native AOT binaries on
  Linux, Windows, and macOS.
- **Host programs in-process** (`--hosted`) with managed `Stream` I/O, cancellation, concurrent instances, and optional
  in-process networking (`ProgramNetwork`), without spawning subprocesses.
- **Compile C/C++/Rust libraries for C#** (`--address-model host`, `--static-link`) with zero-copy buffers, callbacks,
  threads, and no P/Invoke or native binaries.

Rilica started as a way to compile [Rulidot](https://github.com/mayuki/Rulidot)'s Linux kernel (`arch/wasm` from
[unkernel](https://github.com/pithings/unkernel)) straight from LLVM IR to CIL instead of through WebAssembly
([docs/kernel-direct-cil.md](docs/kernel-direct-cil.md)). `wasm32-wasip1` (WASI) and Rulidot's `wasm64` Linux kernels
remain supported alongside the primary Arm64 Linux workflow.

## Highlights

Full support matrix and limitations: [docs/support-status.md](docs/support-status.md).

- **Arm64 Linux with musl (`aarch64-unknown-linux-musl`).** Links against bitcode musl (`eng/musl/build.sh`) and runs on
  `Rilica.LinuxSyscalls` across Linux, Windows, and macOS. Supports files, directories, `malloc` (backed by .NET
  `NativeMemory`), `<math.h>`, `<complex.h>`, `atexit`, sockets, pipes, `poll`, `epoll`, `eventfd`, `setjmp`/`longjmp`,
  threads (`pthread_create` / C11 threads with `--address-model host`), signals (`signalfd`, `setitimer`, and in
  standalone executables also those from other processes, such as Ctrl+C and `SIGTERM`), and
  `posix_spawn`/`system`/`popen` (non-Windows); `fork` is not planned. Runs real programs including nginx, Lua, and
  busybox.
- **C, C++, and Rust.** C compiles broadly. C++ works on Arm64 Linux with LLVM's `libc++` and `libc++abi` built as
  bitcode (`eng/libcxx/build.sh`) and with exceptions
  ([docs/design/compiler-memory-and-calls.md](docs/design/compiler-memory-and-calls.md#exceptions-of-the-programs-language)),
  running llama.cpp with native-matching output and passing the 18 tested cases (C++ without exceptions also works on
  WebAssembly). Rust works on Arm64 Linux with its standard library built as bitcode, including unwinding panics
  (`catch_unwind`); `cargo run` and `cargo test` work through a linker wrapper script
  ([docs/usage.md](docs/usage.md#rust-programs)). Rust's own `core` and `alloc` tests pass, as do all 1,292 tests of
  quiche, which includes BoringSSL. Unsupported IR and missing symbols are reported upfront per function rather than
  silently miscompiled.
- **Standalone executables and Native AOT.** `rilica compile --executable` emits a single assembly runnable with
  `dotnet program.dll` (e.g., busybox with 34 applets in 534 KB). Published via `eng/executable/Executable.csproj` with
  Native AOT, it becomes a standalone native binary with no .NET runtime (3.0 MB, ~6 ms startup for `echo`).
  *(Experimental; CLI/API may change.)*
- **In-process hosted execution.** `rilica compile --hosted` emits a .NET class (`RunAsync` / `Start`) accepting any
  `Stream` for stdin/stdout/stderr, with cancellation and concurrent instances in one process. Servers such as nginx can
  run on an application-private `ProgramNetwork` without opening an OS port. *(Experimental; CLI/API may change.)*
- **C#-callable libraries.** With `--address-model host`, `--start`, and `--static-link`, a C library shares the process
  address space and .NET's `NativeMemory` heap
  ([docs/design/linux-syscalls.md](docs/design/linux-syscalls.md#a-malloc-that-is-nets)), supports multi-threaded calls
  and `_Thread_local`, accepts C# static methods via `Callbacks`, and exposes exported function pointers via
  `FunctionPointers` ([samples/ZlibFromCSharp](samples/ZlibFromCSharp)). *(Experimental; CLI/API may change.)*
- **AArch64 assembly and prebuilt static libraries.** `.S` files, inline `asm`/`asm goto`, and prebuilt AArch64 `.a`
  archives from gcc or clang are lifted to IR automatically—covering scalar, FP, NEON vector, CRC32, and AES/SHA cipher
  instructions (FFmpeg, dav1d, x264, OpenSSL, OpenBLAS, GMP, mbedTLS, PHP, and 26 of 39 Alpine static libraries tested).
- **Performance.** Across 11 benchmarked C programs (zlib, Zstandard, LZ4, bzip2, SQLite, libwebp, Lua, QuickJS, Opus,
  vector loops, and image filters), Arm64 Linux builds with `--address-model host` run around 1.1–1.2× native speed
  under .NET JIT and Native AOT on x64 and Arm64 (Apple M4); `wasm32` builds match or beat Wasmtime and Node.js
  (~1.30× native). See [docs/programs-benchmark.md](docs/programs-benchmark.md) and
  [docs/native-aot-comparison.md](docs/native-aot-comparison.md).
- **WebAssembly and Linux kernels.** `wasm32-wasip1` programs run on `Rilica.Wasi` with `wasi-libc` and `libc++`.
  Rulidot's UP and SMP Linux kernels build through Kbuild with `rilica ld` and run unmodified on Rulidot's host
  (`--host rulidot`) or standalone on [samples/KernelBoot](samples/KernelBoot); see [docs/kernel.md](docs/kernel.md).

## Usage

Build the AArch64 musl sysroot once. Then compile C to LLVM bitcode, and link it with `crt1.o` and `libc.a`:

```sh
eng/musl/build.sh                               # once
MUSL=artifacts/musl-sysroot/aarch64

clang --target=aarch64-unknown-linux-musl -nostdinc -isystem "$MUSL/include" \
    -isystem "$(clang -print-resource-dir)/include" -O2 -c -emit-llvm hello.c -o hello.bc

rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o hello.dll
dotnet hello.dll world
```

`hello.dll` runs on Linux, Windows, and macOS with the arguments, environment, streams, files, and exit code of its
process. The .NET SDK turns it into a native binary that needs no .NET runtime:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=hello.dll -o out -p:PublishAot=true
out/hello world
```

[docs/usage.md](docs/usage.md) covers everything else:

| To | See |
|---|---|
| Compile C++ | [Prerequisites](docs/usage.md#prerequisites) |
| Run Rust programs with `cargo run` and `cargo test` | [Rust programs](docs/usage.md#rust-programs) |
| Publish in other ways, or supply a custom entry point | [Standalone executables](docs/usage.md#standalone-executables---executable) |
| Run a program inside a .NET application, with `Stream` I/O and an in-process network | [In-process hosted programs](docs/usage.md#in-process-hosted-programs---hosted) |
| Call a C library from C#, with callbacks | [Calling libraries from C#](docs/usage.md#calling-libraries-from-c) |
| Sandbox a program in isolated linear memory, or restrict its files and network | [Isolated linear memory](docs/usage.md#isolated-linear-memory-linuxsyscallhost) |
| Use `.S` files, inline assembly, and prebuilt `.a` libraries | [Assembly and prebuilt libraries](docs/usage.md#assembly-and-prebuilt-libraries) |
| Tune for a CPU or for Native AOT | [Performance options](docs/usage.md#performance-options) |
| Compile `wasm32-wasip1` programs | [WebAssembly programs](docs/usage.md#webassembly-programs-wasi) |
| Look up a CLI option | [Common CLI options](docs/usage.md#common-cli-options) |
| Build and run Rulidot's Linux kernels | [docs/kernel.md](docs/kernel.md) |

## Documentation

| Document | Topic |
|---|---|
| [docs/usage.md](docs/usage.md) | Usage guide: CLI options, `--executable`, Rust, `--hosted` (`ProgramOptions`, `RunningProgram`, `ProgramNetwork`), C libraries called from C#, assembly, performance options, and WASI |
| [docs/support-status.md](docs/support-status.md) | Supported and unsupported IR, C/C++/Rust features, AArch64 NEON/assembly, prebuilt `.a` libraries, and system calls |
| [docs/design.md](docs/design.md) | Architecture and internals of the IR model, AArch64 lifter, linker, CIL compiler, runtime, and syscall hosts |
| [docs/programs-benchmark.md](docs/programs-benchmark.md) | Benchmarks across 11 C programs (AArch64 musl, WASI, JIT, ReadyToRun, Native AOT, x64, and Arm64) |
| [docs/native-aot-comparison.md](docs/native-aot-comparison.md) | Side-by-side x86-64 codegen comparison between Native AOT output and clang |
| [docs/kernel.md](docs/kernel.md) | Building and running Rulidot's UP/SMP Linux kernel with Rilica |
| [docs/kernel-direct-cil.md](docs/kernel-direct-cil.md) | Original study on compiling unkernel directly from LLVM IR to CIL |
| [docs/Guidelines.md](docs/Guidelines.md) | Repository conventions, build/test workflow, and contributor guidelines |

## Repository layout

| Project | Description |
|---|---|
| `Rilica.IR` | In-memory LLVM IR model shared by the linker and compiler |
| `Rilica.Llvm` | Loads LLVM bitcode via libLLVM / LLVMSharp and assembles inline C assembly |
| `Rilica.AArch64` | Reads AArch64 ELF objects (`.S` and prebuilt `.a`) and lifts scalar, FP, NEON, atomic, and cipher instructions to IR |
| `Rilica.LinuxSyscalls` | Linux syscall host for Arm64 musl programs and libraries (files, memory, sockets, in-process networking, `epoll`, signals, threads) |
| `Rilica.Linker` | Symbol resolution, linker scripts, data layout, relocations, and initial memory image |
| `Rilica.Compiler` | Compiles linked IR to CIL assemblies using `System.Reflection.Metadata` |
| `Rilica.Runtime` | Linear memory, function table, soft-float/vector/cipher helpers, and runtime support |
| `Rilica.Wasm` | Reads WebAssembly objects (kernel assembly and non-bitcode archive members) into the IR model |
| `Rilica.Wasi` | WASI preview 1 host for `wasm32-wasip1` programs linked with `wasi-libc` |
| `Rilica.Cli` | The `rilica` CLI (`compile`, `inspect`, `ld`, `nm`, `map`, `section`, `modules`) |

## Building

```sh
dotnet build
dotnet test
```

- **SDK & runtime.** Requires .NET 10 SDK or later. Run tests on .NET 10.0.16+ or 11.0.1+ (10.0.0–10.0.15 and 11.0.0 can
  intermittently fail with *"was called on another thread"* due to a
  [runtime bug](docs/design/compiler-memory-and-calls.md#addresses-of-the-host)).
- **Clang & LLVM.** Tests compile C with `clang` on `PATH` (or `RILICA_CLANG`), requiring AArch64 and WebAssembly
  targets.
  - **Linux:** NuGet `libLLVM` requires `libz3.so.4` (`apt-get install libz3-4`).
  - **macOS:** Apple's clang lacks WebAssembly and NuGet `libLLVM` fails to load; install `brew install llvm@22` and set
    `RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang`.
- **Whole-program tests.** Require the musl sysroot (`eng/musl/build.sh`), `wasi-sdk` sysroot
  (`eng/wasi/fetch-sysroot.sh`), for C++ tests `eng/libcxx/build.sh`, and for Rust tests rustc 1.98 with `rust-src`
  ([docs/Guidelines.md](docs/Guidelines.md#building-and-testing)); skipped automatically when absent.

Publish `rilica` itself with Native AOT:

```sh
dotnet publish src/Rilica.Cli -c Release -r linux-x64 -p:PublishAot=true
```

## License

MIT License ([LICENSE](LICENSE)). Third-party notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

An output assembly translates its input program and stays under that program's license (e.g., GPL-2.0 for a Linux
kernel). The C shims for Rulidot's kernel host ([eng/kernel/rulidot/modules.c](eng/kernel/rulidot/modules.c),
[hooks.c](eng/kernel/rulidot/hooks.c)) are MIT-licensed. Statically linked assemblies (`--static-link`, `--executable`)
embed parts of Rilica and must include Rilica's copyright and permission notice.

Output assemblies also contain what the program uses of linked libraries under their respective licenses, which
redistributors must follow: musl is under the MIT License ([notice](eng/musl/COPYRIGHT)), and LLVM's `libc++` and
`libc++abi` are under the [Apache License 2.0 with LLVM Exceptions](https://llvm.org/LICENSE.txt).
