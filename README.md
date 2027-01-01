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
- **Host programs in-process** (`--hosted`) with managed `Stream` I/O, cancellation, concurrent instances, in-memory
  files (`MemoryFileSystem`), and optional in-process networking (`ProgramNetwork`), without spawning subprocesses.
  A program can start others that the application registers as files (`AddProgram`).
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
  `NativeMemory`), `<math.h>`, `<complex.h>`, `atexit`, sockets, pipes, `poll`, `epoll`, `eventfd`, `timerfd`,
  `setjmp`/`longjmp`, threads (`pthread_create` / C11 threads with `--address-model host`), signals (`signalfd`,
  `setitimer`, and in standalone executables also those from other processes, such as Ctrl+C and `SIGTERM`), and
  `posix_spawn`/`system`/`popen` (on Windows only for programs that the application registers); `fork` is not planned.
  Runs real programs including nginx, Lua, and busybox.
- **C, C++, and Rust.** C compiles broadly. C++ works on Arm64 Linux with LLVM's `libc++` and `libc++abi` built as
  bitcode (`eng/libcxx/build.sh`) and with exceptions
  ([docs/design/compiler-memory-and-calls.md](docs/design/compiler-memory-and-calls.md#exceptions-of-the-programs-language)),
  running llama.cpp with native-matching output and passing the 18 tested cases (C++ without exceptions also works on
  WebAssembly). Rust works on Arm64 Linux with its standard library built as bitcode, including unwinding panics
  (`catch_unwind`); `rilica cargo` builds and runs programs and their tests
  ([docs/usage.md](docs/usage.md#rust-programs)). Rust's own `core` and `alloc` tests pass, as do all 1,292 tests of
  quiche, which includes BoringSSL. Unsupported IR and missing symbols are reported upfront per function rather than
  silently miscompiled.
- **Standalone executables and Native AOT.** `rilica compile --executable` emits a single assembly runnable with
  `dotnet program.dll` (e.g., 413 KB for a program that prints its arguments). Published via
  `eng/executable/Executable.csproj` with Native AOT, it becomes a standalone native binary with no .NET runtime (3.7
  MB, ~5 ms startup).
  *(Experimental; CLI/API may change.)*
- **In-process hosted execution.** `rilica compile --hosted` emits a .NET class (`RunAsync` / `Start`) accepting any
  `Stream` for stdin/stdout/stderr, with cancellation and concurrent instances in one process. Servers such as nginx can
  run on an application-private `ProgramNetwork` without opening an OS port, and programs can read and write files that
  exist only in memory. An Arm64 Linux program compiled with `--executable` has this class as well, so one assembly
  serves both uses. *(Experimental; CLI/API may change.)*
- **C#-callable libraries.** With `--address-model host`, `--start`, and `--static-link`, a C library shares the process
  address space and .NET's `NativeMemory` heap
  ([docs/design/linux-syscalls.md](docs/design/linux-syscalls.md#a-malloc-that-is-nets)), supports multi-threaded calls
  and `_Thread_local`, accepts C# static methods as callbacks, and exposes exported function pointers via
  `FunctionPointers`. If you name the library's headers, its functions have the types of C, and C# can use its
  structures, enumerations, function types, and constants ([docs/usage.md](docs/usage.md#types-from-c-headers),
  [samples/ZlibFromCSharp](samples/ZlibFromCSharp)). *(Experimental; CLI/API may change.)*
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

The sections below show what Rilica can do. [docs/usage.md](docs/usage.md) describes each use in more detail and lists
the [CLI options](docs/usage.md#common-cli-options).

The commands below need `rilica`. On x64 Linux or Windows, or a Mac with Apple silicon, install
[the .NET tool](docs/usage.md#installing-rilica-as-a-net-tool). Only prereleases are published so far:

```sh
dotnet tool install --global Rilica --prerelease
```

On other systems, [build it in the repository](#building).

### 1. Build the musl sysroot

If you use the .NET tool, skip this step: it contains the sysroot (`MUSL="$(rilica sysroot)"`).

In the repository, build the AArch64 musl bitcode sysroot once before compiling Arm64 Linux targets. The repository
includes the musl 1.2.6 source archive, so this step works offline.

```sh
eng/musl/build.sh
# Outputs to artifacts/musl-sysroot/aarch64 ($MUSL)
```

For repeated links, run `eng/musl/build.sh --index` with `rilica` on your path, or run
`rilica index artifacts/musl-sysroot/aarch64/lib/libc.a` once after building the sysroot.
[Archive indexes](docs/usage.md#archive-indexes) let the compiler parse just the bitcode members it needs.

### 2. Compile a standalone executable

On Linux and macOS, `rilica cc` compiles and links like any C compiler. It takes clang's options:

```sh
rilica cc -O2 hello.c -o hello
./hello world                                   # or: dotnet hello.dll world
```

`rilica make` and `rilica env` build existing projects with it, such as Lua in its source directory:

```sh
rilica make -j4
src/lua -e 'print("Hello from " .. _VERSION)'
```

See [Building existing C projects](docs/usage.md#building-existing-c-projects) for Makefiles, `configure` scripts,
CMake, and Meson. To run the steps yourself, on any system, compile C to LLVM bitcode for `aarch64-unknown-linux-musl`,
link with `crt1.o` and `libc.a`, and pass `--executable`:

```sh
MUSL=artifacts/musl-sysroot/aarch64             # with the .NET tool: MUSL="$(rilica sysroot)"

clang --target=aarch64-unknown-linux-musl -nostdinc -isystem "$MUSL/include" \
    -isystem "$(clang -print-resource-dir)/include" -O2 -c -emit-llvm hello.c -o hello.bc

rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o hello.dll
dotnet hello.dll world
```

For C++, link LLVM's `libc++` and `libc++abi` before `libc.a`. The .NET tool contains them. In the repository, build
them into the sysroot first:

```sh
eng/libcxx/build.sh                             # once, and again after rebuilding the musl sysroot

clang++ --target=aarch64-unknown-linux-musl -nostdinc -isystem "$MUSL/include/c++/v1" \
    -isystem "$MUSL/include" -isystem "$(clang -print-resource-dir)/include" \
    -O2 -c -emit-llvm shapes.cpp -o shapes.bc

rilica compile shapes.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc++.a" "$MUSL/lib/libc++abi.a" \
    "$MUSL/lib/libc.a" --executable -o shapes.dll
```

`rilica cargo` builds Rust programs, and runs them and their tests (on Linux and macOS; see
[Rust programs](docs/usage.md#rust-programs)). In the crate's directory:

```sh
rustup toolchain install 1.98.0 --component rust-src
rilica cargo +1.98.0 run --release
```

For a program `my-tool`, this makes `target/aarch64-unknown-linux-musl/release/MyTool.dll`.

`hello.dll` contains everything it needs from Rilica. It needs only `hello.runtimeconfig.json` beside it, and runs on
Linux, Windows, and macOS with the host process's arguments, environment, streams, files, and exit code. Pointers
default to the host address model (pass `--address-model isolated` for isolated linear memory). Use
`--main TYPE,ASSEMBLY` for a custom entry point; see
[A program that starts by itself](docs/design/compiler-packaging.md#a-program-that-starts-by-itself) and
[Windows path rules](docs/design/linux-syscalls.md#windows-paths-and-console).

Publish as a standalone native binary with no .NET runtime, in a clone of this repository:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=hello.dll -o out -p:PublishAot=true
out/hello world
```

Other SDK publish modes (framework-dependent or self-contained) also work; see
[Files that the system starts](docs/design/compiler-packaging.md#files-that-the-system-starts).

### 3. Run a program inside a .NET application

`--hosted` generates a managed class that runs the program in-process without spawning a subprocess:

```sh
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.Hello -o Tools.Hello.dll
```

```csharp
int exitCode = await Tools.Hello.RunAsync(["world"]);

using var input = File.OpenRead("in.txt");
using var output = new MemoryStream();
await using RunningProgram hello = Tools.Hello.Start(new ProgramOptions
{
    Arguments = ["world"],
    StandardInput = input,
    StandardOutput = output,
    WorkingDirectory = "/srv/data",
});
exitCode = await hello.Completion;
```

`Mounts` gives a program files in memory, a directory under another path, or an overlay, which keeps the program's
changes apart and leaves the directory unchanged:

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

To provide files from another source, such as an archive or a database, derive a class from `CustomFileSystem`
([docs/usage.md](docs/usage.md#custom-file-systems)).

`AddProgram` makes a hosted program an executable file, which other hosted programs start by its path. Both run inside
your application:

```csharp
var bin = new MemoryFileSystem();
bin.AddProgram("/ls", Tools.Ls.Program);
await Tools.Report.RunAsync(new ProgramOptions { Mounts = { ["/bin"] = bin } }); // Can start /bin/ls
```

Reference the generated assembly and the package `Rilica.LinuxSyscalls`:

```sh
dotnet add package Rilica.LinuxSyscalls --prerelease
```

Without NuGet, reference `Rilica.LinuxSyscalls.dll`: `rilica` writes it and `Rilica.Runtime.dll`, which it needs, to the
same directory. Multiple instances run concurrently with isolated state and threads, and stop via
`StopAsync` or a `CancellationToken`. Setting `Network = new ProgramNetwork()` lets a server listen on any port solely
inside the application—opening no OS port—and accept `Stream` connections via `hello.ConnectAsync(80)`
([A network inside of an application](docs/design/linux-syscalls.md#a-network-inside-of-an-application)). Because
pointers are host addresses, memory errors in the compiled program can still affect the host process
([docs/design/linux-syscalls.md](docs/design/linux-syscalls.md#a-program-inside-of-an-application)).

A program compiled with `--executable` has such a class too, so the same assembly runs in an application and starts by
itself. The class has the name of the assembly in PascalCase, here `Hello`:

```sh
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o hello.dll
dotnet hello.dll world
```

```csharp
int exitCode = await Hello.RunAsync(["world"]);
```

Started by itself, it needs only `hello.dll` and `hello.runtimeconfig.json`. An application also references
the package `Rilica.LinuxSyscalls` ([details](docs/usage.md#executables-in-an-application)).

### 4. Call a C library from C#

If a library's Makefile builds a shared library, `rilica env` makes it write a .NET assembly instead (on Linux and
macOS; see [Shared libraries](docs/usage.md#shared-libraries)). For zlib 1.3.1, this creates `libz.dll`:

```sh
rilica env ./configure
rilica env make libz.so.1.3.1
```

`rilica library` turns a static library or object files into one DLL with the functions you name:

```sh
clang --target=aarch64-unknown-linux-musl --sysroot="$(rilica sysroot)" -flto=full -O2 -c library.c
rilica library library.o --export compress -o Library.dll
```

It is a short form of the following `rilica compile` command, which you need for other options (`rilica library -v`
prints it with the paths of the two DLLs for `--reference`). The command links `crt1-reactor.o` (for libraries without
`main`), uses `--address-model host` to pass caller buffers without copying, and initializes the library on the first
call via `--start`. `--static-link` embeds the used parts of `Rilica.Runtime` and `Rilica.LinuxSyscalls` so consumers
reference only one DLL (Native AOT compatible):

```sh
rilica compile library.bc "$MUSL/lib/crt1-reactor.o" "$MUSL/lib/libc.a" \
    --export compress --address-model host \
    --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll --static-link -o Library.dll
```

The C# project needs a reference to the DLL and `AllowUnsafeBlocks`
([project settings](docs/usage.md#calling-libraries-from-c)):

```csharp
static unsafe long Compress(ReadOnlySpan<byte> input, Span<byte> output)
{
    fixed (byte* from = input, to = output)
    {
        return Library.Exports.compress(to, output.Length, from, input.Length);
    }
}
```

If you name a header instead of functions, the functions that it declares become public and have the types of C. Its
structures, enumerations, and constants are in the DLL too ([Types from C
headers](docs/usage.md#types-from-c-headers)). For zlib again, in its source directory on Linux or macOS (on
Windows, the [sample](samples/ZlibFromCSharp) builds zlib without its Makefile):

```sh
rilica env ./configure --static
rilica env make libz.a
rilica library libz.a --header zlib.h -o Zlib.dll
```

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

Complete example wrapping zlib 1.3.1 behind safe `Span` and `Stream` APIs, with the types of `zlib.h`:
[samples/ZlibFromCSharp](samples/ZlibFromCSharp).

- **Freestanding libraries** (no C library): `rilica compile sum.bc --export sum --address-model host -o Sum.dll`.
- **C# callbacks.** With the library's headers, pass a C# static method where C takes a function pointer:
  `sqlite3_exec(db, sql, new(&OnRow), null, null)`
  ([docs/usage.md](docs/usage.md#callbacks-and-function-pointers)). Without headers, wrap it as a C function pointer
  with `Callbacks.Create` (256 slots by default; configure with `--callback-slots`,
  [docs/design/compiler-memory-and-calls.md](docs/design/compiler-memory-and-calls.md#callbacks)):

  ```csharp
  static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
  static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);

  fixed (int* p = values)
  {
      Library.Exports.sort(p, values.Length, s_compare);
  }
  ```

- **Exported function pointers.** Pass an exported function back into C via `FunctionPointers`
  (e.g., `Library.FunctionPointers.sqlite3_free()`,
  [docs/design/compiler-memory-and-calls.md](docs/design/compiler-memory-and-calls.md#pointers-to-exported-functions)).
- **Host configuration & sharing.** Omit `--static-link` to share one `Rilica.Runtime` and `Rilica.LinuxSyscalls` across
  multiple libraries
  ([docs/design/compiler-packaging.md](docs/design/compiler-packaging.md#one-assembly-with-all-that-it-uses)). Set
  `LinuxSyscallHost.Default` before the first call (exposed under `--static-link` via `--public-type`) to customize I/O
  or file visibility.

### 5. Isolated memory and custom hosts

To sandbox a program in isolated linear memory (preventing out-of-bounds pointers from touching the host process) or
restrict file and network access, omit `--address-model host` and drive `LinuxSyscallHost` directly:

```sh
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --export _start_c \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls -o Hello.dll
```

The application references `Hello.dll` and the package `Rilica.LinuxSyscalls`:

```csharp
using var memory = LinearMemory.Allocate(Hello.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;
Hello.Module.Initialize(memory);

using var linux = new LinuxSyscallHost(memory, Hello.Module.MemoryMinimum)
{
    Arguments = { "hello", "world" },
    RootDirectory = ".",
};
int exitCode = linux.Run(Hello.Exports._start_c);
```

Without `RootDirectory`, the program sees no files; `linux.HasNetwork` controls network access independently
([docs/design/linux-syscalls.md](docs/design/linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)). For
isolated libraries, export `_initialize` and use `LinuxSyscallHost.Initialize` / `Enter`.

### 6. Assembly, prebuilt libraries, and compiler options

- **AArch64 assembly & static libraries.** `.S` files, inline `asm`/`asm goto`, and prebuilt AArch64 `.a` archives are
  linked and lifted automatically (`--machine-code lift`, the default). Use `--machine-code-missing trap` to compile
  past unimplemented instructions (trapping only if reached) or `--machine-code skip` to ignore machine-code objects
  ([docs/design/aarch64.md](docs/design/aarch64.md#machine-code-for-aarch64-rilicaaarch64)).
- **LTO, inspection, and debug info.**
  - `--lto` optimizes multiple bitcode inputs together before compiling to CIL.
  - `rilica inspect program.bc` summarizes a module's IR.
  - Compile with `clang -g` and pass `--debug portable` (separate `.pdb`) or `--debug embedded` for C source file names
    and line numbers in .NET stack traces.
  - `--unsupported-calls error|warn|ignore` controls reporting of unsupported API calls (such as `fork`).
- **CPU features and Native AOT tuning.**
  - Pass `-march=armv8-a+crc` to clang so libraries like zlib use hardware CRC32 on Arm64 and folded equivalents on x64;
    override runtime CPU feature reporting with `--machine-cpu` (together with `--executable` or `--main`)
    ([docs/design/aarch64.md](docs/design/aarch64.md#the-processor-that-a-program-finds)).
  - For assemblies built **only** for Native AOT, pass `--whole-functions` (except for cryptography, which runs faster
    without it) and `--widest-vector 128` to `rilica compile`. On x64 Native AOT, `-p:IlcInstructionSet=x86-64-v3` (or
    `x86-64-v3%2caes` for AES-heavy code) improves FP and cipher throughput; on Apple Silicon, pass
    `-p:IlcInstructionSet=apple-m1%2caes` for AES-heavy code and `-mtune=apple-m1` to clang for longer vector loops
    ([docs/design/compiler-codegen.md](docs/design/compiler-codegen.md#vectors),
    [docs/programs-benchmark.md](docs/programs-benchmark.md)).

### WebAssembly (WASI) and Linux kernel

`wasm32-wasip1` programs (C and C++ without exceptions) use the same CLI with `wasi-sdk`'s LTO bitcode sysroot
(`lib/wasm32-wasip1/llvm-lto/<version>`):

```sh
eng/wasi/fetch-sysroot.sh                       # once
SYSROOT=artifacts/wasi-sysroot/wasi-sysroot-25.0
LTO="$(echo "$SYSROOT"/lib/wasm32-wasip1/llvm-lto/*)"

clang --target=wasm32-wasip1 --sysroot="$SYSROOT" -O2 -c -emit-llvm hello.c -o hello.bc
rilica compile hello.bc "$LTO/crt1-command.o" "$LTO/libc.a" --executable -o hello.dll

# C++ without exceptions
clang++ --target=wasm32-wasip1 --sysroot="$SYSROOT" -O2 -fno-exceptions -c -emit-llvm shapes.cpp -o shapes.bc
rilica compile shapes.bc "$LTO/crt1-command.o" "$LTO/libc++.a" "$LTO/libc++abi.a" "$LTO/libc.a" --executable -o shapes.dll
```

For custom WASI hosting, export `_start` with `--import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi`
and run via `WasiHost`.

Rulidot's `wasm64` Linux kernel (`rilica ld`, `rilica compile --host rulidot`, `rilica modules`, and
[samples/KernelBoot](samples/KernelBoot)): see [docs/kernel.md](docs/kernel.md).

## Documentation

| Document | Topic |
|---|---|
| [docs/usage.md](docs/usage.md) | Usage guide: CLI options, `--executable`, Rust, `--hosted` (`ProgramOptions`, `RunningProgram`, `Mounts`, `ProgramNetwork`), C libraries called from C#, assembly, performance options, and WASI |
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
| `Rilica.Cli` | The `rilica` CLI (`cc`, `c++`, `make`, `env`, `strip`, `compile`, `library`, `types`, `sysroot`, `index`, `inspect`, `ld`, `ld.lld`, `nm`, `map`, `section`, `modules`) |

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
  - **Linux:** NuGet `libLLVM` needs other libraries (`apt-get install libz3-4 libxml2 libedit2`). On Ubuntu 26.04,
    which has only a later libxml2, install `libllvm22` instead.
  - **macOS:** Apple's clang lacks WebAssembly and NuGet `libLLVM` fails to load; install `brew install llvm@22` and set
    `RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang`.
- **Whole-program tests.** Require the musl sysroot (`eng/musl/build.sh`), `wasi-sdk` sysroot
  (`eng/wasi/fetch-sysroot.sh`), for C++ tests `eng/libcxx/build.sh`, and for Rust tests rustc 1.98 with `rust-src`
  ([docs/Guidelines.md](docs/Guidelines.md#building-and-testing)); skipped automatically when absent.

Publish `rilica` itself with Native AOT, and put it in `PATH`:

```sh
SYSTEM=linux-x64                                # on a Mac with Apple silicon: osx-arm64
dotnet publish src/Rilica.Cli -c Release -r $SYSTEM -p:PublishAot=true
export PATH="$PWD/src/Rilica.Cli/bin/Release/net10.0/$SYSTEM/publish:$PATH"
```

Package it as a [.NET tool](docs/usage.md#packing-the-tool-from-the-repository) for x64 Linux or Windows or Arm64 macOS,
with musl and libc++ inside:

```sh
eng/package/pack.sh
dotnet tool install Rilica --source artifacts/packages --framework net10.0 --tool-path "$HOME/rilica"
```

## License

MIT License ([LICENSE](LICENSE)). Third-party notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

An output assembly translates its input program and stays under that program's license (e.g., GPL-2.0 for a Linux
kernel). The C shims for Rulidot's kernel host ([eng/kernel/rulidot/modules.c](eng/kernel/rulidot/modules.c),
[hooks.c](eng/kernel/rulidot/hooks.c)) are MIT-licensed. Assemblies made with `--static-link`, `--executable`, or
`--hosted` contain parts of Rilica and must include Rilica's copyright and permission notice.

Output assemblies also contain what the program uses of linked libraries under their respective licenses, which
redistributors must follow: musl is under the MIT License ([notice](eng/musl/COPYRIGHT)), and LLVM's `libc++` and
`libc++abi` are under the [Apache License 2.0 with LLVM Exceptions](https://llvm.org/LICENSE.txt).
