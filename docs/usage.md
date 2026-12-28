<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Usage

This guide covers common workflows and public APIs for compiling and running Arm64 Linux
(`aarch64-unknown-linux-musl`) programs and libraries with Rilica. For architecture and internals, see
[design.md](design.md); for supported features and limitations, see [support-status.md](support-status.md).

> **Note:** `--executable`, `--hosted`, and C#-callable library hosting are experimental; CLI flags and APIs may change.

## Prerequisites

Build the AArch64 musl bitcode sysroot once (and add LLVM `libc++` / `libc++abi` if compiling C++):

```sh
eng/musl/build.sh
# Outputs to artifacts/musl-sysroot/aarch64

# Optional, for C++ (re-run whenever eng/musl/build.sh rebuilds the sysroot):
eng/libcxx/build.sh
```

Compile source files to LLVM bitcode for `aarch64-unknown-linux-musl`:

```sh
MUSL=artifacts/musl-sysroot/aarch64

# C
clang --target=aarch64-unknown-linux-musl -nostdinc -isystem "$MUSL/include" \
    -isystem "$(clang -print-resource-dir)/include" -O2 -c -emit-llvm app.c -o app.bc

# C++ (headers in include/c++/v1 must come before musl headers)
clang++ --target=aarch64-unknown-linux-musl -nostdinc -isystem "$MUSL/include/c++/v1" \
    -isystem "$MUSL/include" -isystem "$(clang -print-resource-dir)/include" \
    -O2 -c -emit-llvm app.cpp -o app.bc

# AArch64 assembly (.S) is compiled to ELF objects and lifted automatically by rilica
clang --target=aarch64-unknown-linux-musl -O2 -c asm_helper.S -o asm_helper.o
```

Prebuilt AArch64 static libraries (`.a`) can be passed directly to `rilica compile` alongside `.bc` and `.o` inputs.
For C++ programs, link `"$MUSL/lib/libc++.a"` and `"$MUSL/lib/libc++abi.a"` before `"$MUSL/lib/libc.a"`.

## Standalone executables (`--executable`)

Link a program with `main`, `crt1.o`, and `libc.a`:

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o app.dll
dotnet app.dll arg1 arg2
```

- Embeds the used parts of `Rilica.Runtime` and `Rilica.LinuxSyscalls` and writes `app.runtimeconfig.json` beside it.
- Uses `--address-model host` by default on Arm64 Linux (pass `--address-model isolated` for isolated linear memory).
- Runs on Linux, Windows, and macOS using the host process's arguments, environment, standard streams, files, and exit
  code. Use `--main TYPE,ASSEMBLY` (with `--reference`) to supply a custom `Run` entry point.
- Runs the program's signal handlers for signals sent to the process (Ctrl+C, `SIGTERM`, `SIGHUP`, `SIGCHLD`, ...);
  without a handler they have their usual effect. See
  [Signals of other processes](design/linux-syscalls.md#signals-of-other-processes) for differences from native behavior.

Publish as a standalone native binary with no .NET runtime:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=app.dll -o out -p:PublishAot=true
out/app arg1 arg2
```

For assemblies built **only** for Native AOT, pass `--whole-functions --widest-vector 128` to `rilica compile`. On x64,
add `-p:IlcInstructionSet=x86-64-v3` (or `x86-64-v3%2caes` for AES-heavy code); on Apple Silicon, add
`-p:IlcInstructionSet=apple-m1%2caes` for AES-heavy code and `-mtune=apple-m1` to `clang`.

## Rust programs

`eng/rust/rilica-cc.sh` serves as rustc's linker. It needs `rilica` on `PATH` (or `RILICA` naming the command) and the
musl sysroot (or `RILICA_MUSL_SYSROOT` naming another). It is a shell script, tested on Linux.

```sh
# Rust 1.98 is the newest version whose LLVM is not newer than Rilica's
rustup toolchain install 1.98.0 --component rust-src

# In Rilica's directory ($PWD)
export RUSTC_BOOTSTRAP=1
export RUSTFLAGS="-Clinker=$PWD/eng/rust/rilica-cc.sh -Clinker-plugin-lto -Ctarget-feature=-outline-atomics"

# In the crate's directory
cargo +1.98.0 run --release --target aarch64-unknown-linux-musl \
    -Zbuild-std=std,panic_unwind -Zbuild-std-features=
```

- **Output:** `target/aarch64-unknown-linux-musl/release/deps/NAME-<hash>.dll`, which runs on every OS like any other
  `--executable` assembly. `target/.../release/NAME` is a shell script that starts it.
- **Tests:** `cargo test` takes the same options.
- **`panic=abort`:** set it in the Cargo profile and use `-Zbuild-std=std,panic_abort`.
- **Whole-program optimization:** set `lto = "fat"` in the Cargo profile, which makes quiche's assembly 30% smaller.
  `rilica compile --lto` has no effect on crates, because they are archive members.
- **Source lines in stack traces:** set `debug = 1` in the Cargo profile and add `-Clink-arg=--debug=embedded` to
  `RUSTFLAGS`. The script passes options that start with `--` on to `rilica compile`; options for a native linker
  (`-Wl,OPTION`) are handled [separately](design/linux-syscalls.md#rust-programs-engrust).
- **Libraries for C#:** build a `staticlib` crate with the same options and pass `libNAME.a` to `rilica compile` as in
  [Calling libraries from C#](#calling-libraries-from-c). The script is not involved. Exported functions must catch their
  panics (`catch_unwind`): a panic that leaves one aborts, and C# receives a `LinuxExitException` with exit code 134.

Crates that compile C or C++ in a build script need clang and the sysroot's headers:

```sh
SYSTEM="-isystem $MUSL/include -isystem $(clang -print-resource-dir)/include"      # $MUSL as an absolute path
export CC_aarch64_unknown_linux_musl=clang CXX_aarch64_unknown_linux_musl=clang++
export AR_aarch64_unknown_linux_musl=llvm-ar
export CFLAGS_aarch64_unknown_linux_musl="-emit-llvm -nostdinc $SYSTEM"
export CXXFLAGS_aarch64_unknown_linux_musl="-emit-llvm -nostdinc -isystem $MUSL/include/c++/v1 $SYSTEM"
```

See [design/linux-syscalls.md](design/linux-syscalls.md#rust-programs-engrust) for how it works, and
[support-status.md](support-status.md#c-c-and-rust) for what is missing.

## In-process hosted programs (`--hosted`)

`--hosted NAMESPACE.CLASS` wraps an Arm64 Linux program with `main` as a static C# class that runs inside your .NET
process without spawning a subprocess. Multiple runs can execute concurrently, each with its own data, descriptors, and
threads.

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.App -o Tools.App.dll
```

Reference `Tools.App.dll` and `Rilica.LinuxSyscalls.dll` (with `Rilica.Runtime.dll` beside it) from your .NET project.

> **Safety:** Hosted programs always use `--address-model host`. A memory fault or unbounded recursion in the compiled
> program affects the host process just as in native code.

### Generated class API

The generated `NAMESPACE.CLASS` exposes:

- `public static HostedProgram Program { get; }`
- `public static Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)`
- `public static Task<int> RunAsync(ProgramOptions options, CancellationToken cancellationToken = default)`
- `public static RunningProgram Start(ProgramOptions options)`

```csharp
using Rilica.LinuxSyscalls;

// One-shot run
int exitCode = await Tools.App.RunAsync(["--version"]);

// Configured run with streams and cancellation
using var input = File.OpenRead("in.txt");
using var output = new MemoryStream();
int code = await Tools.App.RunAsync(new ProgramOptions
{
    Arguments = ["process"],
    WorkingDirectory = "/srv/data",
    StandardInput = input,
    StandardOutput = output,
    HasNetwork = false,
}, cancellationToken);
```

### `ProgramOptions`

Defaults match `System.Diagnostics.Process` unless noted:

| Property | Type | Default | Description |
|---|---|---|---|
| `Arguments` | `IReadOnlyList<string>` | `[]` | Command-line arguments (excluding `argv[0]`). |
| `ProgramName` | `string?` | `null` | Custom `argv[0]`; `null` uses `HostedProgram.Name`. |
| `EnvironmentVariables` | `IDictionary<string, string>` | Host process copy | Per-run environment variables; mutating it affects only this run. |
| `WorkingDirectory` | `string?` | `null` | Initial working directory; `null` inherits the host process's current directory. Throws `DirectoryNotFoundException` if missing. |
| `StandardInput` | `Stream` | `Stream.Null` | Async-read input stream; never closed by Rilica. |
| `StandardOutput` | `Stream?` | `null` | Async-written stdout stream; `null` uses the host process's stdout. Never closed by Rilica. |
| `StandardError` | `Stream?` | `null` | Async-written stderr stream (may be the same instance as `StandardOutput`); `null` uses the host process's stderr. |
| `HasNetwork` | `bool` | `true` | Allows outbound OS network connections. |
| `Network` | `ProgramNetwork?` | `null` | Private in-process TCP loopback network (see below); `null` uses the OS network directly. |
| `StartsProcesses` | `bool` | `false` | Allows `posix_spawn`/`system`/`popen` to launch OS child processes (non-Windows). |
| `StopSignal` | `ProgramSignal` | `ProgramSignal.Terminate` | Signal sent first by `RunningProgram.StopAsync()` / cancellation. |
| `StopTimeout` | `TimeSpan` | `10s` | Grace period after `StopSignal` before escalating to `ProgramSignal.Kill` (`Timeout.InfiniteTimeSpan` waits indefinitely). |
| `Log` | `Action<string>?` | `null` | Receiver for unsupported-syscall warnings (once per syscall); `null` writes to host stderr. |

### `RunningProgram` and lifecycle

`Start(ProgramOptions)` returns a `RunningProgram : IAsyncDisposable`:

| Member | Description |
|---|---|
| `Name` | Program name. |
| `Completion` | `Task<int>` completing with the exit code (or `128 + signal`) once memory is freed and files are closed. Faults with `ProgramFailedException` on fatal traps or stream failures. |
| `SendSignal(ProgramSignal)` | Delivers a Linux signal (`Hangup`, `Interrupt`, `Quit`, `Kill`, `User1`, `User2`, `Terminate`, `WindowChange`). No-op after exit. |
| `StopAsync()` | Sends `StopSignal`, escalates to `Kill` after `StopTimeout`, and returns `Completion`. Throws `TimeoutException` if a thread is stuck computing without making syscalls. |
| `DisposeAsync()` | Calls `StopAsync()` and suppresses exceptions (observe exit status/errors via `Completion`). |
| `ConnectAsync(int port, CancellationToken)` | Connects to a TCP port this program listens on in its `ProgramNetwork`, waiting until ready, and returns a `Stream`. |
| `WaitForListenerAsync(int port, CancellationToken)` | Waits until this program listens on `port` in its `ProgramNetwork`. |

`RunAsync` throws `OperationCanceledException` when stopped via `cancellationToken`, `ProgramFailedException` on fatal
runtime traps or stream errors, and `TimeoutException` if the program cannot be stopped.

### In-process networking (`ProgramNetwork`)

Assigning a shared `ProgramNetwork` to `ProgramOptions.Network` gives hosted programs an isolated TCP loopback
(`127.0.0.1`, `::1`, `localhost`) with no OS ports opened:

- **App → program:** `running.ConnectAsync(port)` (specific program) or `network.ConnectAsync(port)` (any listener).
  Both return a `Stream` and wait until a listener is bound, fitting directly into `SocketsHttpHandler.ConnectCallback`.
- **Program ↔ program:** Programs sharing the same `ProgramNetwork` connect to `localhost:<port>` normally. Call
  `WaitForListenerAsync(port)` to synchronize startup before launching a client program.
- **Program → app:** Call `using var listener = network.Listen(port)` (pass `0` for an ephemeral port, read via
  `listener.Port`) and accept connections with `await listener.AcceptAsync(ct)` (returns `Stream`).
- **Exposing or reaching OS loopback ports:** Set `new ProgramNetwork { SystemPorts = [5432] }`. Listed ports pass
  through to the OS loopback instead of staying private. Non-loopback outbound connections use the OS network when
  `ProgramOptions.HasNetwork` is `true`.

```csharp
using System.Net.Http;
using Rilica.LinuxSyscalls;

var network = new ProgramNetwork();
await using RunningProgram server = Tools.Nginx.Start(new ProgramOptions
{
    Arguments = ["-c", "/srv/nginx.conf"],
    Network = network,
    HasNetwork = false,
});

using var handler = new SocketsHttpHandler
{
    ConnectCallback = (ctx, ct) => server.ConnectAsync(ctx.DnsEndPoint.Port, ct),
};
using var http = new HttpClient(handler);
string body = await http.GetStringAsync("http://localhost:8080/");
```

See [design/linux-syscalls.md](design/linux-syscalls.md#a-network-inside-of-an-application) for socket semantics and
constraints.

## Calling libraries from C#

Compile a C/C++/Rust library without `main` against `crt1-reactor.o` and `libc.a`:

```sh
rilica compile lib.bc "$MUSL/lib/crt1-reactor.o" "$MUSL/lib/libc.a" \
    --export compress --address-model host \
    --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll --static-link -o Library.dll
```

- **Direct calls:** Exports appear as static methods on `Library.Exports` taking `void*` pointers directly (zero-copy
  with `fixed` spans/buffers). The first call runs `_initialize` automatically via `--start`.
- **Freestanding libraries** (no libc): `rilica compile sum.bc --export sum --address-model host -o Sum.dll`.
- **C# callbacks:** Wrap a `static` C# method pointer with `Library.Callbacks.Create(&MyMethod)` and release it with
  `Library.Callbacks.Free(ptr)` (256 slots by default; change with `--callback-slots`).
- **Exported function pointers:** Retrieve a C-callable pointer to an exported function via
  `Library.FunctionPointers.<name>()`.
- **Static link vs. shared host:** `--static-link` produces one self-contained DLL (Native AOT compatible). Omit it to
  share one `Rilica.Runtime` and `Rilica.LinuxSyscalls` across multiple libraries.
- **Customizing the default host:** Set `LinuxSyscallHost.Default` before the first export call. Under `--static-link`,
  keep the type accessible with `--public-type Rilica.LinuxSyscalls.LinuxSyscallHost` (and any exception types you want
  to catch, e.g. `Rilica.Runtime.TrapException`).

See [samples/ZlibFromCSharp](../samples/ZlibFromCSharp) for a complete `Span`-wrapped example.

### Isolated linear memory (`LinuxSyscallHost`)

Omit `--address-model host` to run in a sandboxed `LinearMemory` where invalid pointers cannot reach the host process:

```csharp
using Rilica.LinuxSyscalls;
using Rilica.Runtime;

using var memory = LinearMemory.Allocate(Hello.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;
Hello.Module.Initialize(memory);

using var host = new LinuxSyscallHost(memory, Hello.Module.MemoryMinimum)
{
    Arguments = { "hello", "world" },
    RootDirectory = ".",   // null (default) exposes no files
    HasNetwork = false,    // false by default
};
int exitCode = host.Run(Hello.Exports._start_c);
```

`LinuxSyscallHost` also exposes `EnvironmentVariables`, `StandardInput`, `StandardOutput`, `StandardError`,
`TimeProvider`, `Random`, `Sleep`, and `Log`. For isolated libraries, export `_initialize`, call
`host.Initialize(Lib.Exports._initialize)`, and invoke exports inside `using (host.Enter())`.

## Common CLI options

### `rilica compile`

| Category | Option | Summary |
|---|---|---|
| **Inputs & linking** | `-o, --output FILE` | Output `.dll` path (required). |
| | `--whole-archive FILE` | Link every member of an archive (repeatable). |
| | `-T, --script FILE` | GNU `ld` linker script for data layout. |
| | `--export NAME` / `--export-if-defined NAME` / `--export-all` | Export symbols on `Exports`. |
| **Packaging** | `--executable` | Emit a runnable `.dll` + `.runtimeconfig.json` (implies `--static-link`). |
| | `--main TYPE,ASSEMBLY` | Custom entry point for `--executable`. |
| | `--hosted NAMESPACE.CLASS` | Emit an in-process hosted class for Arm64 Linux. |
| | `--import MODULE=TYPE,ASSEMBLY` | Bind an import module to static methods on `TYPE`. |
| | `--reference FILE` | Validate `--import`/`--start`/`--main` against `FILE` (and merge with `--static-link`). |
| | `--static-link` | Merge used parts of `Rilica.Runtime` and `--reference` assemblies into the output. |
| | `--public-type NAMESPACE.TYPE` | Keep a merged type public under `--static-link`. |
| | `--start TYPE,ASSEMBLY` | Lazy initializer for `--address-model host` libraries. |
| | `--assembly-name NAME` / `--namespace NAME` | Override output assembly name or generated namespace. |
| **Memory & runtime** | `--address-model isolated\|host` | Pointer model (`host` is default for Arm64 `--executable` and required for `--hosted`). |
| | `--state static\|instance` | Store program state in static fields or an explicit state object. |
| | `--atomics` | Emit real atomic operations for multi-threaded execution. |
| | `--callback-slots N` | Callback table capacity (`256` with `--address-model host`, else `0`). |
| | `--stack-size BYTES` / `--base ADDR` / `--max-memory BYTES` | Isolated linear-memory layout and bounds. |
| **Assembly & diagnostics** | `--machine-code lift\|skip` | Lift AArch64 ELF objects (default: `lift`) or skip them. |
| | `--machine-code-missing error\|trap` | Fail compilation (default) or emit traps for unlifted instructions. |
| | `--machine-cpu SPEC` | Override cipher feature flags (`+aes`, `-aes`, `+sha2`, `+crypto`, comma-separated). |
| | `--unsupported-calls warn\|error\|ignore` | Control reporting for calls marked unsupported in headers (e.g., `fork`). |
| **Optimization & debug** | `--lto` | Run LLVM link + `-O2` across input bitcode before compiling. |
| | `--widest-vector 128\|256\|512` | Maximum .NET SIMD vector width (`256` default; `128` for Native AOT / Arm64). |
| | `--whole-functions` / `--no-inlining` | Disable method splitting (for Native AOT) or inline hints. |
| | `--debug none\|portable\|embedded` | Emit source-line PDBs from `clang -g` (`--debug-inlined caller\|callee`). |
| | `-v, --verbose` | Print compilation progress logs. |

### Other subcommands

- `rilica inspect <inputs...>` — Summarize IR instruction and feature counts in bitcode/archives.
- `rilica ld ...` — `wasm-ld`-compatible linker entry point (used by Kbuild for kernel builds; see [kernel.md](kernel.md)).
- `rilica nm`, `rilica map`, `rilica section`, `rilica modules` — Inspect linked bundles, symbol maps, custom sections, and kernel modules.
