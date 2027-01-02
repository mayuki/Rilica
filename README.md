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

- **Compile C, C++, and Rust libraries for C#** (`rilica library`, `rilica env`) with zero-copy buffers, C-matched
  header types, callbacks, and threads—no P/Invoke or native binaries required.
- **Build .NET executables** (`rilica make`, `rilica cc`, `rilica cargo`, `--executable`) that run via `dotnet` or
  publish as self-contained Native AOT binaries on Linux, Windows, and macOS.
- **Host programs in-process** (`--hosted` or `--executable`) with managed `Stream` I/O, cancellation, concurrent
  instances, in-memory files (`MemoryFileSystem`), and optional in-process networking (`ProgramNetwork`), without
  spawning OS subprocesses. Hosted programs can also launch other programs registered as files (`AddProgram`).

Rilica began as a way to compile [Rulidot](https://github.com/mayuki/Rulidot)'s Linux kernel (`arch/wasm` from
[unkernel](https://github.com/pithings/unkernel)) straight from LLVM IR to CIL instead of through WebAssembly
([docs/kernel-direct-cil.md](docs/kernel-direct-cil.md)). `wasm32-wasip1` (WASI) and Rulidot's `wasm64` Linux kernels
remain supported alongside the primary Arm64 Linux workflow.

## Highlights

See [docs/support-status.md](docs/support-status.md) for the full support matrix and limitations.

- **Arm64 Linux with musl (`aarch64-unknown-linux-musl`).** Links against bitcode musl and runs on
  `Rilica.LinuxSyscalls` across Linux, Windows, and macOS. Supports files, directories, `malloc` (backed by .NET
  `NativeMemory`), `<math.h>`, `<complex.h>`, `atexit`, sockets, pipes, `poll`, `epoll`, `eventfd`, `timerfd`,
  `setjmp`/`longjmp`, threads (`pthread_create` / C11 threads in host-addressed mode), signals (`signalfd`, `setitimer`,
  and process signals like Ctrl+C/`SIGTERM` in standalone executables), and `posix_spawn`/`system`/`popen` (on Windows,
  for registered programs only; `fork` is not planned). Runs real-world programs including nginx, Lua, and BusyBox.
- **C, C++, and Rust.** C compiles broadly. C++ works for the Arm64 Linux target with LLVM's `libc++` and `libc++abi`
  bitcode and exceptions (running llama.cpp with native-matching output; C++ without exceptions also works on WASI).
  Rust works for the Arm64 Linux target with its standard library built as bitcode, including unwinding panics
  (`catch_unwind`), via `rilica cargo` ([Rust programs](docs/usage.md#rust-programs))—passing Rust's `core`/`alloc`
  tests and all 1,292 tests of quiche (including BoringSSL). Unsupported IR and missing symbols are reported upfront per
  function rather than silently miscompiled.
- **Standalone executables and Native AOT.** `rilica compile --executable` emits a single assembly runnable with
  `dotnet program.dll` (413 KB for a small argument-printing program). Published via `eng/executable/Executable.csproj`
  with Native AOT, it becomes a standalone native binary with no .NET runtime (3.7 MB, ~5 ms startup).
  *(Experimental; CLI/API may change.)*
- **In-process hosted execution.** `rilica compile --hosted` emits a .NET class (`RunAsync` / `Start`) accepting any
  `Stream` for stdin/stdout/stderr, with cancellation, concurrent isolated instances, virtual mounts, and
  application-private `ProgramNetwork` networking (opening no OS ports). Arm64 Linux `--executable` assemblies also
  include this class, so one assembly serves both standalone and in-process use. *(Experimental; CLI/API may change.)*
- **C#-callable libraries.** Host-addressed libraries share the process address space and .NET's `NativeMemory` heap,
  support multi-threaded calls and `_Thread_local`, accept C# static methods as callbacks, and expose exported function
  pointers via `FunctionPointers`. Pass `--header` to generate C-typed signatures, structs, enums, function types, and
  constants ([Types from C headers](docs/usage.md#types-from-c-headers),
  [samples/ZlibFromCSharp](samples/ZlibFromCSharp)). *(Experimental; CLI/API may change.)*
- **AArch64 assembly and prebuilt static libraries.** `.S` files, inline `asm`/`asm goto`, and prebuilt AArch64 `.a`
  archives from gcc or clang are lifted to IR automatically—covering scalar, FP, NEON, CRC32, and AES/SHA cipher
  instructions (tested with FFmpeg, dav1d, x264, OpenSSL, OpenBLAS, GMP, mbedTLS, PHP, and 26 of 39 Alpine static
  libraries).
- **Performance.** Across 11 benchmarked C programs (zlib, Zstandard, LZ4, bzip2, SQLite, libwebp, Lua, QuickJS, Opus,
  vector loops, and image filters), host-addressed Arm64 Linux builds run at ~1.1–1.2× native speed under .NET JIT and
  Native AOT on x64 and Apple M4; `wasm32` builds match or beat Wasmtime and Node.js (~1.30× native). See
  [docs/programs-benchmark.md](docs/programs-benchmark.md) and
  [docs/native-aot-comparison.md](docs/native-aot-comparison.md).
- **WebAssembly and Linux kernels.** `wasm32-wasip1` programs run on `Rilica.Wasi` with `wasi-libc` and `libc++`.
  Rulidot's UP and SMP Linux kernels build through Kbuild with `rilica ld` and run on Rulidot's host (`--host rulidot`)
  or standalone on [samples/KernelBoot](samples/KernelBoot); see [docs/kernel.md](docs/kernel.md).

## Usage

The examples below cover Rilica's main workflows. See [docs/usage.md](docs/usage.md) for full details and the
[CLI reference](docs/usage.md#common-cli-options).

Install [the .NET tool](docs/usage.md#installing-rilica-as-a-net-tool) on x64 Linux, x64 Windows, or Apple Silicon
macOS (only prereleases are published so far). It bundles the Arm64 Linux musl and LLVM `libc++` sysroot, so no
repository clone or sysroot build is required:

```sh
dotnet tool install --global Rilica --prerelease
```

On other platforms or when working from a clone, [build from source](#building).

### 1. Call a C, C++, or Rust library from C#

Build an existing C library with `rilica env`, then package its static archive with `rilica library`. Passing
`--header` exports all header-declared functions with C-matched types, along with the header's structs, enums, and
constants ([Types from C headers](docs/usage.md#types-from-c-headers)). For zlib 1.3.1 on Linux or macOS (on Windows,
see [samples/ZlibFromCSharp](samples/ZlibFromCSharp)):

```sh
rilica env ./configure --static
rilica env make libz.a
rilica library libz.a --header zlib.h -o Zlib.dll
```

Reference the generated DLL in C# with `AllowUnsafeBlocks` enabled
([Calling libraries from C#](docs/usage.md#calling-libraries-from-c)):

```csharp
using Zlib;
using static Zlib.Constants;
using static Zlib.Exports;

static unsafe int Compress(ReadOnlySpan<byte> input, Span<byte> output)
{
    fixed (byte* from = input, to = output)
    {
        z_stream stream = new()
        {
            next_in = from, avail_in = (uint)input.Length,
            next_out = to, avail_out = (uint)output.Length,
        };
        int error = deflateInit_(&stream, Z_BEST_COMPRESSION, zlibVersion(), sizeof(z_stream));
        if (error == Z_OK) error = deflate(&stream, Z_FINISH);
        deflateEnd(&stream);
        if (error == Z_OK) throw new ArgumentException("the output is too small");
        return error == Z_STREAM_END ? (int)stream.total_out : throw new InvalidDataException($"zlib gave {error}");
    }
}
```

See [samples/ZlibFromCSharp](samples/ZlibFromCSharp) for a complete example wrapping zlib 1.3.1 behind safe `Span` and
`Stream` APIs.

- **Shared libraries from Makefiles.** When a project builds a `.so`, `rilica env` also emits a ready-to-reference
  `.dll` directly (for zlib: `rilica env ./configure && rilica env make libz.so.1.3.1` creates `libz.dll`; see
  [Shared libraries](docs/usage.md#shared-libraries)).
- **Explicit exports without headers.** Export individual functions with `--export` (pointers become `void*`, `size_t`
  becomes `long`):

  ```sh
  rilica library library.o --export compress -o Library.dll
  ```

  ```csharp
  static unsafe long Compress(ReadOnlySpan<byte> input, Span<byte> output)
  {
      fixed (byte* from = input, to = output)
      {
          return Library.Exports.compress(to, output.Length, from, input.Length);
      }
  }
  ```

- **Rust libraries.** Build with `crate-type = ["staticlib"]` and `rilica cargo +1.98.0 build --release`, then run
  `rilica library` on `target/aarch64-unknown-linux-musl/release/lib<crate>.a` (optionally with a header from
  `cbindgen`; see [Rust programs](docs/usage.md#rust-programs)).
- **C# callbacks.** With headers, pass a static C# method directly:
  `sqlite3_exec(db, sql, new(&OnRow), null, null)`. Without headers, register it with `Callbacks.Create` (256 slots by
  default; configure with `--callback-slots`;
  [Callbacks and function pointers](docs/usage.md#callbacks-and-function-pointers)):

  ```csharp
  static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
  static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);

  fixed (int* p = values)
  {
      Library.Exports.sort(p, values.Length, s_compare);
  }
  ```

- **Exported function pointers.** Pass a library's own exported function back into C via `FunctionPointers` (e.g.,
  `Library.FunctionPointers.sqlite3_free()`).
- **Freestanding and shared-host libraries.** For libraries without libc:
  `rilica compile sum.bc --export sum --address-model host -o Sum.dll`. `rilica library` statically links used parts of
  `Rilica.Runtime` and `Rilica.LinuxSyscalls` into one Native AOT-compatible DLL; use `rilica compile` without
  `--static-link` to share one runtime copy across multiple libraries, or configure `LinuxSyscallHost.Default` before
  the first call (exposed under `--static-link` via `--public-type`).

### 2. Build standalone executables

On Linux and macOS (or WSL on Windows), build existing C, C++, and Rust projects directly into .NET assemblies:

```sh
# Existing Makefile project (e.g., Lua in its source directory)
rilica make -j4
src/lua -e 'print("Hello from " .. _VERSION)'

# Autoconf, CMake, and Meson projects
rilica env ./configure --host=aarch64-unknown-linux-musl && rilica env make -j4
rilica env cmake -S . -B build && cmake --build build
rilica env meson setup build --cross-file rilica && ninja -C build

# Single C or C++ files
rilica cc -O2 hello.c -o hello
rilica c++ -std=c++20 -O2 shapes.cpp -o shapes
./hello world                                   # or: dotnet hello.dll world
```

For Rust crates, `rilica cargo` builds binaries and runs programs and tests
([Rust programs](docs/usage.md#rust-programs)):

```sh
rustup toolchain install 1.98.0 --component rust-src
rilica cargo +1.98.0 run --release
```

A binary crate named `my-tool` produces `target/aarch64-unknown-linux-musl/release/MyTool.dll`.

The output `.dll` needs only its `.runtimeconfig.json` beside it and runs on Linux, Windows, and macOS using the host
process's arguments, environment, streams, files, and exit code. See
[Building existing C projects](docs/usage.md#building-existing-c-projects) and
[Standalone executables](docs/usage.md#standalone-executables---executable) for `rilica.json`, custom entry points
(`--main`), and Windows behavior.

To publish a standalone native binary with no .NET runtime (from a repository clone):

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=hello.dll -o out -p:PublishAot=true
out/hello world
```

Framework-dependent, self-contained, single-file, and ReadyToRun publish modes also work
([Publishing with the .NET SDK](docs/usage.md#publishing-with-the-net-sdk)).

### 3. Run a program inside a .NET application

Any Arm64 Linux executable built above (`rilica make`, `rilica cc`, `rilica cargo`, or `rilica compile --executable`)
already contains a hosted C# class named after the assembly in PascalCase (e.g., `Hello` for `hello.dll`), so the same
assembly runs both standalone and in-process without spawning an OS subprocess
([Executables in an application](docs/usage.md#executables-in-an-application)):

```csharp
int exitCode = await Hello.RunAsync(["world"]);

using var input = File.OpenRead("in.txt");
using var output = new MemoryStream();
await using RunningProgram hello = Hello.Start(new ProgramOptions
{
    Arguments = ["world"],
    StandardInput = input,
    StandardOutput = output,
    WorkingDirectory = "/srv/data",
});
exitCode = await hello.Completion;
```

Use `Mounts` to provide in-memory files, remapped host directories, copy-on-write overlays, or a
[`CustomFileSystem`](docs/usage.md#custom-file-systems) (archive, database, or service):

```csharp
var files = new MemoryFileSystem();
files.WriteAllBytes("/in.wav", wave);
await Tools.Ffmpeg.RunAsync(new ProgramOptions
{
    Arguments = ["-i", "/work/in.wav", "/work/out.mp3"],
    Mounts =
    {
        ["/work"] = files,
        ["/presets"] = new DirectoryFileSystem("/srv/presets", isReadOnly: true),
        ["/data"] = new OverlayFileSystem(new MemoryFileSystem(), new DirectoryFileSystem("/srv/data")),
    },
});
byte[] mp3 = files.ReadAllBytes("/out.mp3");
```

Use `AddProgram` to expose another hosted program as an executable file so hosted programs can launch each other
in-process:

```csharp
var bin = new MemoryFileSystem();
bin.AddProgram("/ls", Tools.Ls.Program);
await Tools.Report.RunAsync(new ProgramOptions { Mounts = { ["/bin"] = bin } }); // Can start /bin/ls
```

Reference the generated assembly and the `Rilica.LinuxSyscalls` NuGet package:

```sh
dotnet add package Rilica.LinuxSyscalls --prerelease
```

Multiple instances run concurrently with isolated state and threads and stop via `StopAsync` or a `CancellationToken`.
Set `Network = new ProgramNetwork()` to run servers such as nginx on an application-private TCP loopback without opening
OS ports, connecting with `hello.ConnectAsync(80)`
([In-process networking](docs/usage.md#in-process-networking-programnetwork)). Because hosted programs use host
addresses, memory errors in compiled code can affect the host process.

To pick an explicit class name or omit the standalone entry point, compile with `--hosted` (which also copies
`Rilica.LinuxSyscalls.dll` and `Rilica.Runtime.dll` beside the output for non-NuGet use):

```sh
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.Hello -o Tools.Hello.dll
```

### 4. Manual compilation, isolated memory, and compiler options

On Windows (where `rilica env` / `rilica make` are unavailable outside WSL) or when customizing linker/runtime flags,
compile to LLVM bitcode with `clang` and invoke `rilica compile` directly (`rilica library -v` also prints its
equivalent `rilica compile` command):

```sh
MUSL="$(rilica sysroot)"                        # in a repository clone: artifacts/musl-sysroot/aarch64

# Standalone executable (for C++, add "$MUSL/lib/libc++.a" "$MUSL/lib/libc++abi.a" before libc.a)
clang --target=aarch64-unknown-linux-musl -nostdinc -isystem "$MUSL/include" \
    -isystem "$(clang -print-resource-dir)/include" -O2 -c -emit-llvm hello.c -o hello.bc
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o hello.dll

# Host-addressed library without `main` (crt1-reactor.o)
rilica compile library.bc "$MUSL/lib/crt1-reactor.o" "$MUSL/lib/libc.a" \
    --export compress --address-model host \
    --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll --static-link -o Library.dll
```

**Isolated linear memory (`LinuxSyscallHost`).** To sandbox a program so invalid pointers cannot reach host memory, or
to restrict file and network access, omit `--address-model host` and drive `LinuxSyscallHost` directly
([Isolated linear memory](docs/usage.md#isolated-linear-memory-linuxsyscallhost)):

```sh
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --export _start_c \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls -o Hello.dll
```

```csharp
using var memory = LinearMemory.Allocate(Hello.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;
Hello.Module.Initialize(memory);

using var linux = new LinuxSyscallHost(memory, Hello.Module.MemoryMinimum)
{
    Arguments = { "hello", "world" },
    RootDirectory = ".",   // null (default) exposes no files; HasNetwork defaults to false
};
int exitCode = linux.Run(Hello.Exports._start_c);
```

**Assembly, prebuilt libraries, and tuning options:**

- **AArch64 assembly and static libraries.** `.S` files, inline `asm`/`asm goto`, and prebuilt AArch64 `.a` archives
  are lifted automatically (`--machine-code lift`, default). Use `--machine-code-missing trap` to compile past
  unimplemented instructions (trapping only if reached) or `--machine-code skip` to ignore machine-code objects
  ([Assembly and prebuilt libraries](docs/usage.md#assembly-and-prebuilt-libraries)).
- **LTO, inspection, and debug info.** Use `--lto` for whole-program bitcode optimization, `rilica inspect program.bc`
  for an IR summary, `clang -g` with `--debug portable|embedded` for C source file/line stack traces, and
  `--unsupported-calls warn|error|ignore` to control unsupported API diagnostics.
- **CPU features and Native AOT tuning.** Pass `-march=armv8-a+crc` to clang for hardware/folded CRC32; override CPU
  feature flags with `--machine-cpu` or `Rilica.MachineCpu`. For Native AOT-only assemblies, pass `--whole-functions`
  (except cryptography) and `--widest-vector 128`, plus `-p:IlcInstructionSet=x86-64-v3` (or `x86-64-v3%2caes`) on x64
  or `-p:IlcInstructionSet=apple-m1%2caes` and `-mtune=apple-m1` on Apple Silicon
  ([Performance options](docs/usage.md#performance-options),
  [docs/programs-benchmark.md](docs/programs-benchmark.md)).

### WebAssembly (WASI) and Linux kernel

- **WebAssembly (`wasm32-wasip1`).** C and exception-free C++ programs compile against `wasi-sdk`'s LTO sysroot
  (`eng/wasi/fetch-sysroot.sh`) using the same `rilica compile --executable` workflow or custom `WasiHost` hosting; see
  [WebAssembly programs (WASI)](docs/usage.md#webassembly-programs-wasi).
- **Linux kernel (`wasm64`).** Rulidot's UP and SMP Linux kernels build through Kbuild with `rilica ld`,
  `rilica compile --host rulidot`, and [samples/KernelBoot](samples/KernelBoot); see [docs/kernel.md](docs/kernel.md).

## Documentation

### User guides

| Document | Topic |
|---|---|
| [docs/usage.md](docs/usage.md) | Complete usage guide: CLI reference, C/C++/Rust project builds, `--executable`, `--hosted` (`ProgramOptions`, `Mounts`, `ProgramNetwork`), C# library interop, assembly, performance tuning, and WASI |
| [docs/support-status.md](docs/support-status.md) | Supported and unsupported IR, C/C++/Rust features, AArch64 NEON/assembly, prebuilt `.a` libraries, and system calls |
| [docs/programs-benchmark.md](docs/programs-benchmark.md) | Benchmarks across 11 C programs (Arm64 musl, WASI, JIT, ReadyToRun, Native AOT, x64, and Arm64) |
| [docs/kernel.md](docs/kernel.md) | Building and running Rulidot's UP and SMP Linux kernels with Rilica |

### Internals and contributing

| Document | Topic |
|---|---|
| [docs/design.md](docs/design.md) | Internal architecture of the IR model, AArch64 lifter, linker, CIL compiler, runtime, and syscall hosts |
| [docs/native-aot-comparison.md](docs/native-aot-comparison.md) | Side-by-side x86-64 codegen comparison between Native AOT output and clang |
| [docs/kernel-direct-cil.md](docs/kernel-direct-cil.md) | Original study on compiling unkernel directly from LLVM IR to CIL |
| [docs/Guidelines.md](docs/Guidelines.md) | Repository conventions, build/test workflow, CI, and release process |

## Repository layout

| Project | Description |
|---|---|
| `Rilica.IR` | Shared LLVM IR model used by the linker and compiler |
| `Rilica.Llvm` | Loads LLVM bitcode via `libLLVM` / LLVMSharp and assembles inline C assembly |
| `Rilica.AArch64` | Reads AArch64 ELF objects (`.S` and prebuilt `.a`) and lifts scalar, FP, NEON, atomic, and cipher instructions to IR |
| `Rilica.LinuxSyscalls` | Linux syscall host for Arm64 musl programs and libraries (files, memory, sockets, in-process networking, `epoll`, signals, threads) |
| `Rilica.Linker` | Symbol resolution, linker scripts, data layout, relocations, and initial memory image |
| `Rilica.Compiler` | Compiles linked IR to CIL assemblies using `System.Reflection.Metadata` |
| `Rilica.Runtime` | Linear memory, function table, soft-float/vector/cipher helpers, and runtime support |
| `Rilica.Wasm` | Reads WebAssembly objects (kernel assembly and non-bitcode archive members) into the IR model |
| `Rilica.Wasi` | WASI preview 1 host for `wasm32-wasip1` programs linked with `wasi-libc` |
| `Rilica.Cli` | The `rilica` CLI (`cc`, `c++`, `make`, `env`, `cargo`, `strip`, `compile`, `library`, `types`, `sysroot`, `index`, `inspect`, `ld`, `ld.lld`, `nm`, `map`, `section`, `modules`) |

## Building

```sh
dotnet build
dotnet test
```

- **SDK and runtime.** Requires the .NET 10 SDK or later. Run tests on .NET 10.0.16+ or 11.0.1+ (10.0.0–10.0.15 and
  11.0.0 can intermittently fail with *"was called on another thread"* due to a .NET runtime bug).
- **Clang and LLVM.** Tests compile C with `clang` on `PATH` (or `RILICA_CLANG`) with AArch64 and WebAssembly targets.
  - **Linux:** NuGet `libLLVM` needs `apt-get install libz3-4 libxml2 libedit2`. On Ubuntu 26.04 (which lacks
    `libxml2.so.2`), install `libllvm22` instead.
  - **macOS:** Apple's clang lacks WebAssembly and NuGet `libLLVM` fails to load; run `brew install llvm@22` and set
    `RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang`.
- **Sysroot (without the .NET tool).** Build the bundled AArch64 musl bitcode sysroot once with `eng/musl/build.sh`
  (works offline; add `--index` for faster repeated links via [archive indexes](docs/usage.md#archive-indexes), and run
  `eng/libcxx/build.sh` for C++; see
  [Building the sysroot in the repository](docs/usage.md#building-the-sysroot-in-the-repository)).
- **Whole-program tests.** Require the musl sysroot (`eng/musl/build.sh`), `wasi-sdk` sysroot
  (`eng/wasi/fetch-sysroot.sh`), `eng/libcxx/build.sh` for C++ tests, and Rust 1.98 with `rust-src` for Rust tests
  ([docs/Guidelines.md](docs/Guidelines.md#building-and-testing)); skipped automatically when absent.

Publish `rilica` with Native AOT and add it to `PATH`:

```sh
SYSTEM=linux-x64                                # on Apple Silicon macOS: osx-arm64
dotnet publish src/Rilica.Cli -c Release -r $SYSTEM -p:PublishAot=true
export PATH="$PWD/src/Rilica.Cli/bin/Release/net10.0/$SYSTEM/publish:$PATH"
```

Or pack it as a [.NET tool](docs/usage.md#packing-the-tool-from-the-repository) (with musl and `libc++` bundled) for
x64 Linux, x64 Windows, or Arm64 macOS:

```sh
eng/package/pack.sh
dotnet tool install Rilica --source artifacts/packages --framework net10.0 --tool-path "$HOME/rilica"
```

## License

MIT License ([LICENSE](LICENSE)). Third-party notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

An output assembly translates its input program and stays under that program's license (e.g., GPL-2.0 for a Linux
kernel). The C shims for Rulidot's kernel host ([eng/kernel/rulidot/modules.c](eng/kernel/rulidot/modules.c),
[hooks.c](eng/kernel/rulidot/hooks.c)) are MIT-licensed. Assemblies built with `--static-link`, `--executable`, or
`--hosted` embed parts of Rilica and must include Rilica's copyright and permission notice.

Output assemblies also contain used parts of linked libraries under their respective licenses, which redistributors must
follow: musl is MIT-licensed ([notice](eng/musl/COPYRIGHT)), and LLVM's `libc++` and `libc++abi` are under the
[Apache License 2.0 with LLVM Exceptions](https://llvm.org/LICENSE.txt).
