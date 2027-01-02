<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Usage

This guide covers common workflows and public APIs for compiling and running Arm64 Linux (`aarch64-unknown-linux-musl`)
programs and libraries with Rilica, as well as [WebAssembly programs](#webassembly-programs-wasi). For supported
features and limitations, see [support-status.md](support-status.md).

> **Note:** `--executable`, `--hosted`, and C#-callable library hosting are experimental; CLI flags and APIs may change.

## Prerequisites

### Installing `rilica` as a .NET tool

The .NET tool bundles the musl and LLVM `libc++` sysroot, so no repository clone is required.

- **Supported platforms:**
  - x64 Linux with glibc 2.38 or later (e.g., Ubuntu 24.04, Debian 13; Ubuntu 22.04, Debian 12, and Alpine are not
    supported).
  - macOS 15 or later on Apple Silicon.
  - x64 Windows (without the commands for [building existing C projects](#building-existing-c-projects) and
    [Rust programs](#rust-programs); instead, [compile with clang](#compiling-to-bitcode) and link with
    `rilica compile` or `rilica library`).
- **Required software:** clang 18–22 and the .NET 10 SDK or later (the .NET runtime alone suffices to run compiled
  programs).
  - **macOS:** Install Homebrew LLVM (`brew install llvm@22`); Apple's clang is not supported. `rilica` detects it
    automatically. To invoke `clang` directly, add `/opt/homebrew/opt/llvm@22/bin` to `PATH`.
  - **Ubuntu 24.04 / Debian 13:** Install `apt-get install libz3-4 libxml2 libedit2` for `libLLVM`.
  - **Linux with `libxml2.so.16` instead of `libxml2.so.2` (e.g., Ubuntu 26.04):** Install `apt-get install libllvm22`
    instead; `rilica` prefers the system LLVM 22 whenever present.

Install from nuget.org (only prereleases are published so far; in Git Bash on Windows, invoke `rilica.cmd`):

```sh
dotnet tool install --global Rilica --prerelease
```

#### Packing the tool from the repository

To install a build not yet on nuget.org, pack it locally (`eng/package/pack.sh` writes packages to `artifacts/packages`;
the first run downloads ~150 MB of LLVM sources):

```sh
eng/package/pack.sh
dotnet tool install Rilica --source artifacts/packages --framework net10.0 --tool-path "$HOME/rilica"
export PATH="$HOME/rilica:$PATH"
```

- **macOS:** Requires `brew install llvm@22`. The resulting package runs on the macOS version it was built on and newer.
  Omit `--framework` only when installing from nuget.org; locally it prevents `dotnet` from querying nuget.org.
- **Windows:** Run `pack.sh` in Git Bash (requires Visual Studio C++ tools for Native AOT), then run the install
  commands in PowerShell with `$env:PATH = "$HOME\rilica;$env:PATH"`.

### Building the sysroot in the repository

If you [build `rilica` from source](../README.md#building), build the AArch64 musl bitcode sysroot once (and optionally
LLVM `libc++` / `libc++abi` for C++). On macOS, set `RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang` first because
these scripts do not auto-detect Homebrew clang:

```sh
eng/musl/build.sh
# Outputs to artifacts/musl-sysroot/aarch64

# Optional, for C++ (re-run whenever eng/musl/build.sh rebuilds the sysroot):
eng/libcxx/build.sh
```

### Compiling to bitcode

Compile source files to LLVM bitcode for `aarch64-unknown-linux-musl`. (In PowerShell, start with
`$MUSL = rilica sysroot` and use `` ` `` for line continuations instead of `\`.)

```sh
MUSL=artifacts/musl-sysroot/aarch64    # with the .NET tool: MUSL="$(rilica sysroot)"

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

For C++ programs, link `"$MUSL/lib/libc++.a"` and `"$MUSL/lib/libc++abi.a"` before `"$MUSL/lib/libc.a"`:

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc++.a" "$MUSL/lib/libc++abi.a" "$MUSL/lib/libc.a" \
    --executable -o app.dll
```

## Building existing C projects

These commands require Linux or macOS (on Windows, use WSL):

| Build system | Commands |
|---|---|
| Makefile | `rilica make -j4` |
| Autoconf | `rilica env ./configure --host=aarch64-unknown-linux-musl`, then `rilica env make -j4` |
| CMake | `rilica env cmake -S . -B build`, then `cmake --build build` |
| Meson | `rilica env meson setup build --cross-file rilica`, then `ninja -C build` |

They produce .NET executables runnable with `dotnet` and [shared libraries callable from C#](#shared-libraries) without
custom wrapper scripts or configuration files.

**macOS notes:**

- **Xcode Command Line Tools** (`xcode-select --install`) are required for `make`.
- **Use LLVM's `ar`**, which `rilica make` and `rilica env` place on `PATH`. macOS `ar` and `libtool` silently drop
  non-macOS objects with only a warning. If a Makefile hardcodes `AR=/usr/bin/ar`, override it with `AR=ar`.
- **Simulated Linux host:** `uname` reports `Linux` and `aarch64` inside `rilica make`, `rilica env`, and after
  `eval "$(rilica env)"`.

### The compiler

`rilica cc` wraps clang for `aarch64-unknown-linux-musl` with the musl sysroot and links via
[`rilica ld.lld`](#rilica-ldlld):

```sh
rilica cc -O2 -c main.c util.c
rilica cc main.o util.o -o app
./app arg1 arg2
```

Linking with `-o app` produces three files that must stay together:

| File | Content |
|---|---|
| `app.dll` | Compiled assembly; run on any OS with `dotnet app.dll`. |
| `app.runtimeconfig.json` | Runtime configuration required by `dotnet`. |
| `app` | Shell wrapper that launches `app.dll`, allowing builds to run linked binaries directly. |

- **`-o app.dll`** omits the shell wrapper and writes only `app.dll` and `app.runtimeconfig.json`.
- **`-Wl,--rilica-debug=portable`** also writes `app.pdb`.

### Makefiles and `configure`

`rilica make` invokes `make` with `CC`, `CXX`, and `STRIP` passed on the `make` command line (overriding assignments
like `CC = gcc` inside the Makefile, which environment variables cannot). All arguments are forwarded to `make`:

```sh
rilica make -j4
```

`rilica env` runs any command with Rilica's compiler in `CC` and `PATH`, such as an Autoconf `configure` script:

```sh
rilica env ./configure --host=aarch64-unknown-linux-musl
rilica env make -j4
```

- **Configure test programs execute:** `configure` runs compiled test programs rather than guessing feature checks.
  (Passing `--build=x86_64-pc-linux-gnu` switches to cross-compile guessing instead.)
- **Use `rilica env make` after `configure`:** The generated Makefile already records the compiler and any flags
  `configure` added (which `rilica make` would overwrite), while plain `make` cannot find prefixed tools like
  `aarch64-unknown-linux-musl-ar`.
- **Whole shell session:** Run `eval "$(rilica env)"` (without a command, `rilica env` prints shell exports). In `set -e`
  scripts, split it into `variables="$(rilica env)"` followed by `eval "$variables"` so failures are not masked by
  `eval`.
- **`make install`:** Copies only the wrapper `app`, not `app.dll` or `app.runtimeconfig.json`. Copy those alongside it
  or use [`copyTo`](#settings-for-an-output-rilicajson).

Pass `--shims` (`rilica env --shims ...`) to also expose `gcc`, `cc`, `g++`, `c++`, and `uname` on `PATH` (on macOS,
`uname` is always shimmed). Use `--shims` when a build:

- Keeps flags inside `CC = gcc -std=gnu99` (which `rilica make` would replace) or invokes `gcc` directly
  (`rilica env --shims make -j4`).
- Detects architecture via `uname -m` (such as nginx's `configure` without `--host`: `rilica env --shims ./configure`).
  Prefer explicit project options like `make ARCH=aarch64` when available.

If the build also compiles host tools under `--shims`, point it to the system compiler explicitly (e.g.,
`HOSTCC=/usr/bin/gcc`).

Environment variables set by `rilica make` and `rilica env`:

| Variable | Value |
|---|---|
| `CC`, `CXX` | Paths to Rilica's C and [C++](#c-projects) compiler wrappers |
| `STRIP` | `rilica strip` wrapper: leaves Rilica assemblies unchanged and delegates other files to the system `strip` |
| `PATH` | Prepends the toolchain `bin` directory (and shim directory with `--shims`). `strip` always resolves to Rilica's wrapper for builds that ignore `STRIP` (e.g., FFmpeg) or run `install -s`. On macOS, `ar`, `ranlib`, `nm`, and `uname` also resolve to the toolchain wrappers |
| `PKG_CONFIG_LIBDIR` | Sysroot `lib/pkgconfig` so `pkg-config` ignores host libraries (preserved if already set; `PKG_CONFIG_PATH` is untouched) |
| `CMAKE_TOOLCHAIN_FILE` | [CMake toolchain file](#cmake-and-meson) (preserved if already set) |
| `XDG_DATA_DIRS` | Prepends the directory containing Meson's `rilica` cross file |
| `RILICA_TOOLCHAIN` | Path to the generated toolchain directory |

`rilica` generates its compiler wrapper scripts in a persistent toolchain directory:

- **Location:** `~/.local/share/rilica/toolchains/` (respects `XDG_DATA_HOME`, overridden by `RILICA_HOME`). If the path
  contains spaces or quotes, `CC`, `CXX`, and `STRIP` fall back to bare command names with a warning (since Makefiles do
  not quote them), so builds must be invoked through `rilica make` or `rilica env`.
- **Upgrades:** Configured builds keep working across clang updates. After updating `rilica` in a way that removes the
  old tool version (such as `dotnet tool update`), re-run configuration.
- **Binutils:** Links LLVM's `ar`, `ranlib`, and `nm` into the toolchain directory when installed and at least as new as
  clang (`llvm` package on Ubuntu/Debian). On Linux, host `ar` also works.

### CMake and Meson

`rilica env` provides a CMake toolchain file and a Meson cross file targeting `aarch64-unknown-linux-musl`:

```sh
rilica env cmake -S . -B build
cmake --build build

rilica env meson setup build --cross-file rilica
ninja -C build
```

- **CMake version:** Requires CMake 3.23 or later (older versions find host libraries).
- **Configure only:** Only the configure step needs `rilica env`; the build directory stores the compiler paths.
- **Tests run:** Configure probes (`check_c_source_runs`, `cc.run`) and test suites (`ctest`, `meson test`) execute
  normally.
- **Dependency discovery:** System libraries resolve from the sysroot, not the host. Point CMake to libraries built with
  Rilica via `CMAKE_PREFIX_PATH`, and Meson via `PKG_CONFIG_PATH`.
- **Library type:** Build static libraries (`-DBUILD_SHARED_LIBS=OFF` / `-Ddefault_library=static`) for linking into
  programs, and [shared libraries](#shared-libraries) for calling from C#.

### Libraries that use other libraries

Install prerequisite libraries into a shared prefix and pass that prefix when configuring dependents. For example,
building libarchive 3.8.1 with zlib 1.3.1 as a single C# DLL:

```sh
P="$PWD/prefix"
(cd zlib-1.3.1 && rilica env ./configure --static --prefix="$P" && rilica env make install)

rilica env cmake -S libarchive-3.8.1 -B build -DCMAKE_BUILD_TYPE=Release -DCMAKE_PREFIX_PATH="$P" -DENABLE_TEST=OFF
cmake --build build --target archive_static

rilica library build/libarchive/libarchive.a "$P/lib/libz.a" --export-pattern 'archive_*' --export setlocale \
    -o LibArchive.dll
```

- **Autoconf:** Pass `CPPFLAGS="-I$P/include" LDFLAGS="-L$P/lib"`.
- **`pkg-config` / Meson:** Pass `PKG_CONFIG_PATH="$P/lib/pkgconfig"`.
- **`rilica library`** links multiple static archives into one DLL ([Calling libraries from C#](#calling-libraries-from-c)).
  Export `setlocale` when a library needs [non-ASCII text conversion](#text-that-is-not-ascii) (such as libarchive
  filenames).

### Common changes to a build

- **Linux kernel headers (`linux/*.h`, `asm/*.h`):** Not included in the musl sysroot. On Ubuntu/Debian, install
  `linux-libc-dev-arm64-cross` and add `-idirafter /usr/aarch64-linux-gnu/include` to `CFLAGS`:

  ```sh
  rilica env ./configure --host=aarch64-unknown-linux-musl CFLAGS="-O2 -idirafter /usr/aarch64-linux-gnu/include"
  ```

- **Forking servers:** `fork` is not supported and returns `ENOSYS`. Configure servers to run single-process in the
  foreground (for nginx: `-g 'daemon off; master_process off;'`).
- **Other `fork` / `vfork` calls:** Also fail (e.g., BusyBox `find -exec`). The linker warns for each call site, though
  some builds redirect linker output (BusyBox writes it to `busybox_unstripped.out`).
- **Multi-call binaries:** Programs that dispatch on `argv[0]` symlink names (like BusyBox) must receive the applet name
  as an argument (`./busybox ls`), because `argv[0]` is the `.dll` path.

### C++ projects

`rilica c++` compiles C++ using the same workflow as `rilica cc`:

```sh
rilica c++ -std=c++20 -O2 main.cc -o app
```

The C++ standard library is LLVM's `libc++` in the sysroot:

- **With the .NET tool:** Bundles `libc++` 20, compatible with all supported clang versions (18–22).
- **In a repository clone:** Build it with `eng/libcxx/build.sh`. Without it, header-free C++ still compiles (so
  `configure` and CMake detect a working C++ compiler), while `#include <string>` fails with a diagnostic explaining how
  to build `libc++`.

### Shared libraries

Passing `-shared` to `rilica cc` emits a .NET class library so existing Makefiles build libraries directly for C#. For
zlib 1.3.1:

```sh
rilica env ./configure
rilica env make libz.so.1.3.1
```

This writes the assembly to both `libz.so.1.3.1` (satisfying the Makefile) and `libz.dll` (for C# references). The `.dll`
is self-contained and exposes functions as `libz.Exports.compress2(...)`
([Calling libraries from C#](#calling-libraries-from-c)).

- **Exported functions:** Matches shared-library visibility—all non-`static`, non-hidden (`-fvisibility=hidden`) functions
  not marked `local` in a `--version-script`. Archive (`.a`) members are exported only with `--whole-archive`. Functions
  from `.S` assembly files and symbols that are not valid C# identifiers are excluded. Override selection with
  [`--rilica-export`](#rilica-ldlld).
- **C header types:** Specify headers to generate typed signatures, structs, enums, and constants
  ([Types from C headers](#types-from-c-headers)); otherwise pointers default to `void*`.
- **Autoconf projects:** Pass `--host=aarch64-unknown-linux-musl` (unlike zlib's custom `configure`) so Autoconf does
  not assume the host architecture. Libtool places the `.dll` under `.libs/`.
- **Cannot be linked into programs:** Programs must link against static archives (`libz.a`). With libtool, either build
  only the library directory (`rilica env make -C lib`) or configure programs with `--disable-shared`.
- **Self-contained linking:** All referenced symbols outside libc must be linked in; undefined symbols fail the link, so
  plugins cannot call back into host executables.
- **`make install`:** Does not copy `.dll` files; copy them manually or use
  [`copyTo`](#settings-for-an-output-rilicajson).
- **Name collisions:** If a build links both `foo` and `foo.so`, the executable claims `foo.dll` and the library remains
  only in `foo.so`. Rename the library with `-Wl,--rilica-assembly-name=NAME`.

### Settings for an output (`rilica.json`)

Builds require no configuration file. To customize output names, exports, C headers, or copy destinations without
modifying Makefiles, add `rilica.json` in the project directory:

```json
{
  "defaults": { "lto": true },
  "targets": {
    "libz.so.1.3.1": {
      "assemblyName": "ZLib",
      "exports": ["compress2", "compressBound", "uncompress"],
      "headers": ["zlib.h"],
      "copyTo": "dist/ZLib.dll"
    },
    "src/app": { "copyTo": "dist/app.dll" }
  }
}
```

Keys under `targets` match the `-o` output path (not the `.dll` name), relative to `rilica.json` (e.g., `src/app` for
`make -C src` linking `-o app`, or `lib/.libs/libexpat.so.1.10.2` with libtool). Unmatched keys are ignored; set
`RILICA_VERBOSE=1` to verify which targets matched. All file paths in `rilica.json` are resolved relative to
`rilica.json`.

| Key | Effect |
|---|---|
| `copyTo` | Copy the output assembly to this `.dll` path after linking |
| `assemblyName` | Equivalent to [`--rilica-assembly-name`](#rilica-ldlld) (libraries only) |
| `exports` | List of exported symbols; equivalent to `--rilica-export` (libraries only) |
| `headers` | List of C headers for [typed exports](#types-from-c-headers) (libraries only) |
| `headerFlags` | List of clang flags for header parsing, e.g. `["-DNAME", "-Iinclude"]` (libraries only) |
| `types` | Path to a [type description](#rilica-types) JSON file instead of `headers` (libraries only) |
| `untyped` | List of functions to keep untyped or structs to emit without fields when using `headers`/`types` (libraries only) |
| `namespace` | Equivalent to `--rilica-namespace` |
| `lto` | `true` or `false`; equivalent to `--rilica-lto` |
| `debug` | `"embedded"` (`true`), `"portable"`, or `"none"` (`false`); equivalent to `--rilica-debug` (also requires `-g` in `CFLAGS`) |

- **`copyTo`:** Creates parent directories and overwrites existing files. For executables, also copies
  `.runtimeconfig.json` (and `.pdb` for portable debug info). For libraries, the filename must match the assembly name
  (`ZLib.dll` for `ZLib`), and `ZLib.types.json` is copied alongside when `headers` is set.
- **`defaults`:** Applies to all link outputs (including `configure` test programs). Supports `namespace`, `lto`, and
  `debug`.
- **Precedence:** Command-line `-Wl,--rilica-...` flags override `targets`, which override `defaults`. Passing
  `--rilica-header` or `--rilica-types` on the command line disables `headers`, `headerFlags`, and `types` from
  `rilica.json`.
- **Discovery:** Uses the nearest `rilica.json` in or above the linker's working directory, or the path in
  `RILICA_SETTINGS` (use an absolute path for `RILICA_SETTINGS`, since `make -C` changes directories).
- **Scope and rebuilds:** Read only by `rilica cc` and `rilica ld.lld` (not `rilica compile`, `rilica ld`, or
  `rilica library`). `make` does not track `rilica.json`, so remove the output file to trigger a relink after edits.
- **Syntax:** Comments and trailing commas are allowed; unknown keys are errors.

### How options are handled

`rilica cc` forwards clang options unchanged except for the following:

| Option | Effect |
|---|---|
| `-flto=thin`, `-flto=auto`, `-flto=jobserver` | Normalized to `-flto=full` |
| `-no-pie` | Ignored (no effect on .NET assemblies) |
| `-fno-lto`, `-ffat-lto-objects` | Ignored with a warning (C objects are always LLVM bitcode) |
| `--target=...`, `-mbig-endian`, `-EB` | Rejected, except AArch64 Linux musl `--target` values |
| `-fuse-ld=...`, `--ld-path=...` | Ignored |
| `--sysroot=DIR` | Overrides [the default sysroot](#where-the-sysroot-is-found) (ignored if `DIR` is empty) |
| `-print-prog-name=ld` | Prints the path to Rilica's linker |

- **Host isolation:** clang ignores default config files and host search variables (`CPATH`, `C_INCLUDE_PATH`,
  `LIBRARY_PATH`). Pass target include/library directories via `-I` and `-L`.
- **Bitcode objects:** C objects are LLVM bitcode rather than ELF, so use LLVM tools (`llvm-nm`, `llvm-objdump`) instead
  of GNU binutils.
- **Unsupported:** Linking programs against `.so` files, and running these build commands natively on Windows.

### Environment variables

| Variable | Effect |
|---|---|
| `RILICA_CLANG` | Clang binary name or path (default: `clang`, then `clang-22`..`clang-18`, and on macOS Homebrew `llvm@22`..`llvm@18`) |
| `RILICA_MUSL_SYSROOT` | Overrides [sysroot discovery](#where-the-sysroot-is-found) |
| `RILICA_HOME` | Directory where toolchain wrapper directories are created |
| `RILICA_MAKE` | `make` binary invoked by `rilica make` |
| `RILICA_SETTINGS` | Path to settings file used instead of [`rilica.json`](#settings-for-an-output-rilicajson) |
| `RILICA_VERBOSE=1` | Prints executed commands, ignored linker flags, and progress logs |
| `RILICA_LOG=FILE` | Appends verbose logs and warnings to `FILE` (even without `RILICA_VERBOSE`); errors still go to both `FILE` and stderr—useful when `configure` treats warnings as failures |
| `DOTNET_ROOT` | .NET installation directory used by generated launch scripts when `dotnet` is not on `PATH` |

## Standalone executables (`--executable`)

Link a program containing `main` with `crt1.o` and `libc.a`:

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o app.dll
dotnet app.dll arg1 arg2
```

- Writes `app.dll` and `app.runtimeconfig.json` with no external Rilica DLLs needed.
- On Arm64 Linux, `app.dll` also includes a hosted class so the same assembly can
  [run inside a .NET application](#executables-in-an-application).
- Uses `--address-model host` by default on Arm64 Linux (pass `--address-model isolated` for isolated linear memory).
- Runs on Linux, Windows, and macOS using the host process's arguments, environment, standard streams, files, and exit
  code.
- **Windows behavior:** Absolute paths in CLI arguments and environment variables (`C:\data`, `\\server\share`) are
  translated to `/C:/data` and `/UNC/server/share`, and relative Windows paths are translated when they match existing
  files or parent directories (write server arguments with `/` when serving the startup directory). `HOME` defaults to
  `USERPROFILE`, and `USER`/`LOGNAME` default to `USERNAME`. `/tmp`, standard `/dev` entries (`null`, `zero`, `full`,
  `random`, `urandom`, `tty`, `stdin`, `stdout`, `stderr`), and virtual `/etc/passwd`, `/etc/localtime`, `/etc/services`,
  `/etc/resolv.conf`, and `/proc/self/exe` are provided automatically.
- **Signals:** Delivers process signals (Ctrl+C, `SIGTERM`, `SIGHUP`, `SIGCHLD`, etc.) to installed handlers or applies
  default actions; see [support-status.md](support-status.md#by-system) for OS-specific signal behavior.

### Publishing with the .NET SDK

From a repository clone, `eng/executable/Executable.csproj` (not included in the .NET tool) publishes a compiled assembly
as a native platform executable. With Native AOT, no .NET runtime is required:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=app.dll -o out -p:PublishAot=true
out/app arg1 arg2
```

- **Publish modes:** All standard .NET SDK modes work. For a small 413 KB assembly on x64 Linux (.NET 11), typical size
  and startup times are:
  - Framework-dependent single-file (`-p:PublishSingleFile=true --self-contained false`): ~0.5 MB, ~77 ms (or ~2.7 MB /
    ~42 ms with `-p:PublishReadyToRun=true`; requires .NET).
  - Self-contained single-file (`-p:PublishSingleFile=true`): ~74 MB, ~82 ms (or ~22 MB / ~37 ms with
    `-p:PublishTrimmed=true -p:PublishReadyToRun=true`).
  - Native AOT (`-p:PublishAot=true`): ~3.7 MB, ~5 ms.
- **Target platform:** Pass `-r RID` (`win-x64`, `osx-arm64`, etc.). Native AOT must run on the target OS.
- **Native AOT tuning:** See [Performance options](#performance-options).
- **Windows Native AOT:** Requires Visual Studio C++ build tools. If linking fails with exit code 123 (`MSB3073`), add
  `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` to `PATH` so `vswhere.exe` is found.
- **macOS distribution:** The SDK applies ad-hoc local signing only. Distribute binaries after
  [Developer ID signing and notarization](https://learn.microsoft.com/dotnet/core/deploying/macos).

### Custom entry point (`--main`)

`--main TYPE,ASSEMBLY` replaces `--executable` and invokes `TYPE.Run` instead of the built-in startup host (for example,
to restrict file access):

```csharp
namespace Own;

public static unsafe class Host
{
    public static int Run(string[] arguments, delegate*<void*, void> start) =>
        Rilica.LinuxSyscalls.ProgramStart.Run(arguments, start, static host => host.RootDirectory = "/srv/data");
}
```

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --main Own.Host,Own --reference Own.dll -o app.dll
```

The assembly containing `TYPE` is merged into the output. Expected `Run` signatures by target mode:

| Mode | Required `Run` signature |
|---|---|
| Host-addressed Linux (`--address-model host`) | `int Run(string[] arguments, delegate*<void*, void> start)` |
| Isolated linear memory (Linux) | `int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start)` |
| WASI (`wasm32-wasip1`) | `int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start)` |

## Rust programs

`rilica cargo` wraps Cargo to compile Rust crates to .NET assemblies. It requires Linux or macOS, clang 18–22, a host C
compiler (`cc`, for build scripts), and Rust 1.98 or earlier with `rust-src` installed via
[rustup](https://rustup.rs):

```sh
# Rust 1.98 is the newest release whose LLVM is no newer than Rilica's
rustup toolchain install 1.98.0 --component rust-src

# In the crate's directory
rilica cargo +1.98.0 run --release -- arg1 arg2
rilica cargo +1.98.0 test
```

All arguments pass straight to Cargo; neither `Cargo.toml` nor `.cargo/config.toml` needs changes. Select the toolchain
per command with `+1.98.0` or for a session via `export RUSTUP_TOOLCHAIN=1.98.0`.

- **Output files:** A binary named `my-tool` produces `MyTool.dll`, `MyTool.runtimeconfig.json`, and the wrapper script
  `my-tool` under `target/aarch64-unknown-linux-musl/release/`. The `.dll` runs on any OS like any `--executable`
  assembly.
- **Wrapper caveats:** Keep `MyTool.dll` and `MyTool.runtimeconfig.json` beside the `my-tool` script (`rilica cargo
  install` copies only the script, and setting `build.build-dir` in Cargo config breaks `rilica cargo run` because the
  `.dll` lands in the build directory).
- **In-process hosting:** Reference `MyTool.dll` and call `await MyTool.RunAsync(["--version"])`
  ([Executables in an application](#executables-in-an-application)).
- **Relinking across feature changes:** `MyTool.dll` reflects the last binary Cargo linked. Switching back to previously
  built feature flags may only refresh the wrapper script; run `touch src/main.rs` before building to force a relink.
- **C/C++ dependencies:** Crates using the `cc` or `cmake` build-script crates work automatically (build scripts
  themselves compile with the host C compiler).
- **Compiler and linker flags:** `RUSTFLAGS` and `.cargo/config.toml` flags stay active (`RUSTFLAGS` overrides config,
  as in standard Cargo). Forward [linker options](#rilica-ldlld) with `-Clink-arg=-Wl,...`, e.g.
  `RUSTFLAGS="-Clink-arg=-Wl,--rilica-namespace=Tools"`.
- **Debug info:** Set `debug = 1` in the Cargo profile and pass `RUSTFLAGS="-Clink-arg=-Wl,--rilica-debug"`.
- **Whole-program optimization:** Enable `lto = "fat"` in the Cargo profile (shrinks quiche's assembly by ~30%).
  `--rilica-lto` does not affect crate rlibs because they are archive members.
- **Unoptimized builds (`opt-level = 0`):** Only `dev` and profiles inheriting from it (such as `test`) work, because
  `rilica cargo` optimizes `std` for those profiles. Third-party runners that drop this override (such as
  `cargo nextest`) require an optimized profile (`--release`).

To call a Rust library from C#, set `crate-type = ["staticlib"]` under `[lib]` in `Cargo.toml` and package the archive
with [`rilica library`](#rilica-library). For a crate `calc` exporting `calc_*` symbols:

```sh
rilica cargo +1.98.0 build --release
rilica library target/aarch64-unknown-linux-musl/release/libcalc.a --export-pattern 'calc_*' -o Calc.dll
```

Without a C header, pointers are `void*` and `u32`/`u8` map to `int`
([Types of exported functions](#types-of-exported-functions)). Generate a header with
[cbindgen](https://github.com/mozilla/cbindgen) to expose [typed signatures](#types-from-c-headers) (`uint`, `byte`, and
`#[repr(C)]` structs/enums):

```sh
cargo install cbindgen
cbindgen --lang c -o calc.h .
rilica library target/aarch64-unknown-linux-musl/release/libcalc.a --header calc.h -o Calc.dll
```

Catch panics at FFI boundaries with `catch_unwind`; an unwinding panic crossing an exported function aborts and throws
`LinuxExitException` (exit code 134) in C#.

See [support-status.md](support-status.md#c-c-and-rust) for Rust limitations.

## In-process hosted programs (`--hosted`)

`--hosted NAMESPACE.CLASS` wraps an Arm64 Linux program with `main` as a static C# class that runs in-process without
spawning an OS subprocess. Multiple instances can run concurrently, each with isolated data, file descriptors, and
threads.

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.App -o Tools.App.dll
```

Reference `Tools.App.dll` and the `Rilica.LinuxSyscalls` package in your .NET project:

```sh
dotnet add package Rilica.LinuxSyscalls --prerelease
```

```xml
<ItemGroup>
  <Reference Include="path/to/Tools.App.dll" />
</ItemGroup>
```

- **Package version:** Match or exceed the `rilica` version used to compile the assembly (`rilica --version`, ignoring
  the `+...` metadata); newer versions may require recompiling the assembly. Pin a specific version with
  `--version 0.1.0-preview.1` instead of `--prerelease`.
- **Without NuGet:** `--hosted` also copies `Rilica.LinuxSyscalls.dll` and `Rilica.Runtime.dll` next to `Tools.App.dll`;
  reference `Rilica.LinuxSyscalls.dll` directly.
- **Redistribution as a NuGet package:** Depend on the `Rilica.LinuxSyscalls` package rather than bundling its DLL
  (duplicate bundled copies across packages can silently pick an older version), and include the required
  [license notices](../README.md#license).

**Existing Makefile / `configure` builds** already generate a hosted class
([Executables in an application](#executables-in-an-application)). To assign a custom class name, relink the object
files and local archives from the final link command (run `make V=1` if the build prints only `CCLD`) with `--hosted`.
For GNU sed:

```sh
rilica env ./configure --host=aarch64-unknown-linux-musl
rilica env make -j4
MUSL="$(rilica sysroot)"
rilica compile sed/*.o lib/libsed.a "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.Sed -o Tools.Sed.dll
```

> **Safety:** Hosted programs always use `--address-model host`. Memory corruption or unbounded recursion in compiled
> code affects the host process just like native code.

### Executables in an application

Arm64 Linux assemblies compiled with `--executable` (including those built by `rilica make`, `rilica env`, `rilica cc`,
or `rilica cargo`) also contain a hosted class, so one assembly works both standalone and in-process:

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o Tools.App.dll
dotnet Tools.App.dll arg1 arg2
```

- **Generated class name:** Derived from the assembly name in PascalCase (`Tools.App.dll` → `Tools.App`, `app.dll` →
  `App`, `my-tool.dll` → `MyTool`). Valid dot-separated segments form namespaces; non-alphanumeric characters split
  words (`Tools.App-2` → `ToolsApp2`), `_` separates adjacent digits (`lua5.4` → `Lua5_4`) and prefixes leading digits
  (`7z` → `_7z`). Use `--namespace Tools` to add a namespace or `--hosted Tools.App` to set the full name.
- **Names to avoid:**
  - Names matching common .NET types (`file.dll` → `File`, `console.dll` → `Console`, `program.dll` → `Program`) can
    shadow or collide with types in your application; set a namespace or rename with `--hosted`.
  - Assembly names matching .NET framework assemblies (`system.dll`, `netstandard.dll`) may fail to launch because .NET
    resolves its own assembly first.
  - Do not give the consuming project the same `AssemblyName` as the compiled program (e.g., project `MyTool`
    referencing `MyTool.dll`), or it will compile but throw `TypeLoadException` at runtime.
- **Build-system naming:** Uses the link-time output name (even if a Makefile renames the file later) or the Cargo
  binary name. Set a namespace with `-Wl,--rilica-namespace=Tools`.
- **Running in an application:** Reference the assembly and the `Rilica.LinuxSyscalls` package (same as
  [`--hosted`](#in-process-hosted-programs---hosted)). Without NuGet, reuse the `Rilica.LinuxSyscalls.dll` and
  `Rilica.Runtime.dll` produced by any `--hosted` compilation from the same `rilica` version.
- **Running standalone:** Requires only `Tools.App.dll` and `Tools.App.runtimeconfig.json`; the assembly embeds
  compressed copies of the runtime DLLs. If copies exist beside the assembly, those take precedence and must not be
  older than the embedded ones (otherwise `MissingMethodException` can occur).
- **Custom `--import` assemblies:** Embedded automatically; pass their paths (and dependencies) to `--reference`, and
  also reference them from any hosting application.
- **Native AOT and trimming:** Both hosting applications (which trim out the unused embedded runtime copies) and the
  [standalone executable itself](#publishing-with-the-net-sdk) support trimming and Native AOT.

Pass `--static-link` with `--executable` to omit the hosted class and statically merge only the used parts of
`Rilica.LinuxSyscalls` (exposing only `Exports`). Under `dotnet`, this cuts startup by ~10 ms on Linux / ~25 ms on
Windows (1–3 ms if the runtime DLLs already sit beside the default assembly) and can speed up some programs slightly
(QuickJS by ~6%); under Native AOT there is no difference.

Options incompatible with the hosted class imply `--static-link`: `--main`, `--address-model isolated`,
`--state static`, `--callback-slots`, `--public-type`, `--export`, and `--import env=...`. WebAssembly executables never
emit a hosted class.

To strip the hosted class from a build-system executable, run with `RILICA_VERBOSE=1` to get the equivalent
`rilica compile` command and re-run it with `--static-link` (compile with `-c` first if a single `rilica cc a.c -o a`
invocation used temporary objects).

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
| `EnvironmentVariables` | `IDictionary<string, string>` | Host process copy (on Windows, `HOME` defaults to `USERPROFILE`, `USER`/`LOGNAME` to `USERNAME`) | Per-run environment variables; mutating it affects only this run. Set `LC_ALL=C.UTF-8` for UTF-8 programs if the host may set `LC_ALL=C`. |
| `WorkingDirectory` | `string?` | `null` | Initial working directory; `null` inherits the host's current directory (or `/` if `/` is mounted). Throws `DirectoryNotFoundException` if missing. Leading `/` resolves against `Mounts`. |
| `Mounts` | `IDictionary<string, ProgramFileSystem>` | Empty | Virtual file systems mounted at specified paths ([File systems](#file-systems-mounts)). |
| `StandardInput` | `Stream` | `Stream.Null` | Async-read input stream; never closed by Rilica. |
| `StandardOutput` | `Stream?` | `null` | Async-written stdout stream; `null` uses host stdout. Never closed by Rilica. |
| `StandardError` | `Stream?` | `null` | Async-written stderr stream (may match `StandardOutput`); `null` uses host stderr. |
| `HasNetwork` | `bool` | `true` | Allows outbound OS network connections. |
| `Network` | `ProgramNetwork?` | `null` | Private in-process TCP loopback ([In-process networking](#in-process-networking-programnetwork)); `null` uses the OS network directly. |
| `StartsProcesses` | `bool` | `false` | Allows `posix_spawn`/`system`/`popen` to launch OS child processes (non-Windows). Not required for [programs registered as files](#programs-as-files). |
| `StopSignal` | `ProgramSignal` | `ProgramSignal.Terminate` | Signal sent first by `RunningProgram.StopAsync()` or cancellation. |
| `StopTimeout` | `TimeSpan` | `10s` | Grace period after `StopSignal` before escalating to `ProgramSignal.Kill` (`Timeout.InfiniteTimeSpan` waits indefinitely). |
| `Log` | `Action<string>?` | `null` | Receiver for unsupported-syscall warnings (once per syscall) and failures in [started programs](#programs-as-files) or [custom file systems](#custom-file-systems); `null` writes to host stderr. |

### `RunningProgram` and lifecycle

`Start(ProgramOptions)` returns a `RunningProgram : IAsyncDisposable`:

| Member | Description |
|---|---|
| `Name` | Program name. |
| `Completion` | `Task<int>` completing with the exit code (or `128 + signal`) after memory is freed and files are closed. Faults with `ProgramFailedException` on fatal traps or stream errors. |
| `SendSignal(ProgramSignal)` | Delivers a Linux signal (`Hangup`, `Interrupt`, `Quit`, `Kill`, `User1`, `User2`, `Terminate`, `WindowChange`). No-op after exit. |
| `StopAsync()` | Sends `StopSignal`, escalates to `Kill` after `StopTimeout`, and returns `Completion`. Throws `TimeoutException` if a thread loops indefinitely without making syscalls. |
| `DisposeAsync()` | Calls `StopAsync()` and suppresses exceptions (inspect exit status/errors via `Completion`). |
| `ConnectAsync(int port, CancellationToken)` | Connects to a TCP port this program listens on in its `ProgramNetwork`, waiting until ready, and returns a `Stream`. |
| `WaitForListenerAsync(int port, CancellationToken)` | Waits until this program listens on `port` in its `ProgramNetwork`. |

`RunAsync` throws `OperationCanceledException` on cancellation, `ProgramFailedException` on fatal runtime traps or
stream errors, and `TimeoutException` if the program cannot be stopped.

### File systems (`Mounts`)

By default, a hosted program accesses the host OS filesystem. `ProgramOptions.Mounts` attaches virtual or remapped file
systems at chosen paths while paths outside them still reach the OS filesystem:

```csharp
using Rilica.LinuxSyscalls;

var work = new MemoryFileSystem();
work.WriteAllBytes("/in.wav", wave);

int exitCode = await Tools.Ffmpeg.RunAsync(new ProgramOptions
{
    Arguments = ["-i", "/work/in.wav", "/work/out.mp3"],
    Mounts =
    {
        ["/work"] = work,
        ["/presets"] = new DirectoryFileSystem("/srv/presets", isReadOnly: true),
    },
});

byte[] mp3 = work.ReadAllBytes("/out.mp3");
```

| Type | Behavior |
|---|---|
| `MemoryFileSystem()` | Initially empty in-memory filesystem; persists while referenced. |
| `DirectoryFileSystem(string directory, bool isReadOnly = false)` | Exposes an existing OS directory (`isReadOnly` makes writes fail with `EROFS`). |
| `OverlayFileSystem(ProgramFileSystem upper, params ReadOnlySpan<ProgramFileSystem> lowers)` | Copy-on-write layered filesystem; all writes go to `upper` ([Overlays](#overlays)). |
| Subclass of `CustomFileSystem` | Application-defined backend such as a ZIP archive or database ([Custom file systems](#custom-file-systems)). |

- **Mount points:** Must begin with `/`. Parent directories need not exist (missing ancestors appear as empty, read-only
  directories). Mounts shadow underlying OS paths. Invalid paths, duplicate mount points, or mounting on/under a file
  throw `ArgumentException`.
- **Replacing `/`:** Mounting at `/` hides the entire OS filesystem. The program sees only configured mounts,
  `/proc/self/fd`, and available `/dev` entries (`null`, `zero`, `full`, `random`, `urandom`, `tty`, `ptmx`, `pts`,
  `fd`, `stdin`, `stdout`, `stderr`, plus an empty `shm`; macOS omits `full`, Windows omits `ptmx`/`pts`). The initial
  working directory defaults to `/` unless `WorkingDirectory` is set.
- **Sharing:** Multiple programs can share one filesystem instance concurrently, even at different mount paths.
- **Application API:** All filesystem types expose `OpenRead`, `Open`, `ReadAllBytes`, `WriteAllBytes`, `FileExists`,
  `DirectoryExists`, `CreateDirectory`, `Delete`, and `EnumerateFiles`, safe to call while programs run. Paths are
  relative to the filesystem's own root (e.g., `/work/out.mp3` in the program is `/out.mp3` on `work`). `Delete` removes
  a file or empty directory; mutating a read-only filesystem throws `UnauthorizedAccessException`. Symlinks resolve only
  within that filesystem, so an absolute symlink like `/work/a` created by the program does not resolve here.
- **Memory usage:** `MemoryFileSystem` has no built-in size limit.
- **Security boundary:** Mounts control path resolution only; hosted programs still execute in-process with the host
  process's privileges.
- **Child processes:** OS child processes (`StartsProcesses`) do not see mounts, and mounting `/` disables launching OS
  children (`EACCES`). [Programs registered as files](#programs-as-files) do see mounts.

#### Overlays

`OverlayFileSystem` layers multiple filesystems so all mutations land in `upper` while lower layers remain untouched:

```csharp
var changes = new MemoryFileSystem();
var site = new OverlayFileSystem(changes, new DirectoryFileSystem("/srv/site"));
await Tools.Generator.RunAsync(new ProgramOptions { WorkingDirectory = "/site", Mounts = { ["/site"] = site } });

foreach (string path in changes.EnumerateFiles(recursive: true))
{
    Console.WriteLine(path); // e.g. "/index.html", or whiteout "/.wh.old.html" for a deleted "/old.html"
}
```

- **Layer order:** `upper` overrides the first lower layer, which overrides the next, and so on. Matching directories
  merge. Lower layers may be overlays, but `upper` cannot; reusing the same instance in multiple layers throws
  `ArgumentException`.
- **Copy-up:** Modifying a lower-layer file, its mode, or its timestamps—or opening it for writing—copies the entire
  file into `upper` first.
- **Whiteouts:** Deleting or renaming a lower-layer entry `name` creates an empty `.wh.name` marker in `upper` (matching
  OCI container layers). Because markers can persist if `name` is recreated later, `name` is deleted only when `upper`
  contains `.wh.name` without `name`. Programs cannot see whiteout files or create `.wh.*` names (`EPERM`).
- **Persistence:** Pass a `DirectoryFileSystem` as `upper` to persist changes on disk across runs.
- **Read-only:** If `upper` is read-only, the entire overlay is read-only.
- **External edits:** Do not modify underlying layers while a program is using the overlay (edits between runs are fine).
- **Directory renames:** Renaming a directory that exists in a lower layer returns `EXDEV` (matching Linux `overlayfs`),
  causing tools like `mv` to fall back to copy-and-remove.

#### Programs as files

`MemoryFileSystem.AddProgram` registers a hosted program as an executable file so other hosted programs can launch it
via `posix_spawn`, `system`, `popen`, or `execve`—completely in-process, without `StartsProcesses`, on Linux, macOS, and
Windows:

```csharp
var bin = new MemoryFileSystem();
bin.AddProgram("/ls", Tools.Ls.Program);
bin.AddProgram("/gzip", Tools.Gzip.Program);

// Can start /bin/ls and /bin/gzip
await Tools.Backup.RunAsync(new ProgramOptions { Mounts = { ["/bin"] = bin } });
```

- **Mount point choice:** Mounting at `/bin` shadows the OS `/bin` (and `/usr/bin` where `/bin` is a symlink, as on
  Ubuntu). If the program also invokes OS binaries, mount at another path such as `/tools` and add it to `PATH`.
- **Registration lifecycle:** `AddProgram` creates missing parent directories and throws `IOException` if the path
  already exists. One program can be registered at multiple paths. `Delete` removes the entry while running instances
  continue. Programs can rename or delete the file, but cannot open it for writing (`ETXTBSY`).
- **Inherited environment:** Child programs inherit the parent's mounts, network, streams, user identity, permissions
  (`HasNetwork`, `StartsProcesses`), arguments, environment, working directory, and inherited descriptors.
- **Process semantics:** Appears as a standard Linux child process with its own PID, `waitpid` exit code, `kill`
  targeting, and `SIGCHLD` delivery on exit.
- **Overlays:** Works from any layer of an `OverlayFileSystem` (for instance, layering `/bin/ls` over an OS directory).
- **Shells (`system` / `popen`):** Invoke `/bin/sh -c COMMAND`, which requires a registered program at `/bin/sh`.
  Standard shells such as `dash` rely on `fork` (unsupported) and can only run built-ins; for simple command execution,
  register a small helper compiled with `posix_spawn`.
- **Shebang (`#!`) scripts:** Scripts (including OS files) run if their interpreter is a registered program. In
  `MemoryFileSystem` and overlays, non-registered interpreters fail with `EACCES`.
- **Shutdown:** When the root program exits, all child programs are killed and `Completion` waits for them. A child
  stuck in a syscall-free infinite loop prevents `Completion` from completing.
- **Child crashes:** A fatal trap (e.g., null dereference) terminates only the child as if by `SIGSEGV` and logs the
  exception to `Log` without faulting the parent with `ProgramFailedException`.
- **Program replacement (`execve`):** Supported for launchers like `env` and `nice`, preserving PID, descriptors, and
  children. If the root program calls `execve`, its `RunningProgram` remains valid and `Completion` reports the new
  program's exit code (and name on `ProgramFailedException`). Only registered programs and their scripts are allowed;
  calling `execve` on an OS binary returns `EACCES` and logs a message.
- **Unsupported:** Stopping a started program with `SIGSTOP`.

#### Custom file systems

Subclass `CustomFileSystem` to serve files from archives, databases, or remote services. Implementing three methods
suffices for a read-only filesystem—for example, a ZIP archive:

```csharp
using System.IO.Compression;
using Rilica.LinuxSyscalls;

sealed class ZipFileSystem : CustomFileSystem
{
    private readonly string _path;
    private readonly Dictionary<string, ProgramFileInfo> _infos = [];
    private readonly ILookup<string, string> _names;

    public ZipFileSystem(string path)
    {
        _path = path;
        using var archive = ZipFile.OpenRead(path);
        foreach (var entry in archive.Entries)
        {
            string name = "/" + entry.FullName.TrimEnd('/');
            bool isDirectory = entry.FullName.EndsWith('/');
            var time = entry.LastWriteTime;
            _infos[name] = new() { IsDirectory = isDirectory, Length = entry.Length, LastWriteTime = time };

            // Many archives omit explicit directory entries.
            while ((name = name[..name.LastIndexOf('/')]) != "")
            {
                _infos.TryAdd(name, new() { IsDirectory = true, LastWriteTime = time });
            }
        }

        _names = _infos.Keys.ToLookup(
            name => name[..Math.Max(name.LastIndexOf('/'), 1)], name => name[(name.LastIndexOf('/') + 1)..]);
    }

    protected override ProgramFileInfo? GetInfo(string path) => _infos.TryGetValue(path, out var info) ? info : null;

    protected override IEnumerable<string> GetNames(string path) => _names[path];

    protected override Stream OpenFile(string path, FileAccess access)
    {
        // ZipArchive is not thread-safe, so each open reads into a seekable MemoryStream.
        using var archive = ZipFile.OpenRead(_path);
        using var entry = archive.GetEntry(path[1..])!.Open();
        var contents = new MemoryStream();
        entry.CopyTo(contents);
        contents.Position = 0;
        return contents;
    }
}
```

Mount it directly or wrap it in an overlay so writes stay in memory while the archive remains untouched:

```csharp
var archive = new ZipFileSystem("/srv/site.zip");
var site = new OverlayFileSystem(new MemoryFileSystem(), archive);
await Tools.Generator.RunAsync(new ProgramOptions { Mounts = { ["/archive"] = archive, ["/site"] = site } });
```

| Method | Description |
|---|---|
| `GetInfo(string path)` | Returns `ProgramFileInfo` for a file or directory, or `null` if absent. |
| `GetNames(string path)` | Lists entry names within a directory. |
| `OpenFile(string path, FileAccess access)` | Opens an existing file as a `Stream` (closed automatically when the program closes the descriptor). |
| `CreateFile(string path, FileAccess access, UnixFileMode mode)` | Creates a file (or truncates an existing one) and returns its `Stream`. |
| `MakeDirectory(string path, UnixFileMode mode)` | Creates a directory. |
| `Remove(string path)` | Deletes a file or empty directory. |
| `Move(string from, string to)` | Renames a file or directory, replacing an existing file or empty directory at `to`. |
| `SetMode(string path, UnixFileMode mode)`, `SetLastWriteTime(string path, DateTimeOffset time)` | Updates metadata returned by `GetInfo`. |

- **`ProgramFileInfo`:** Holds `IsDirectory`, `Length` (always set for files), `LastWriteTime` (default: 1970-01-01),
  `Mode` (default: `0755` for directories, `0644` for files), and `LinkTarget` for symlinks. An absolute `LinkTarget`
  starting with `/` resolves in the program's mount namespace and can point to OS files.
- **Writable filesystems:** Pass `isReadOnly: false` to the base constructor and override `CreateFile`, `MakeDirectory`,
  `Remove`, `Move`, `SetMode`, and `SetLastWriteTime` as needed. Unoverridden defaults return `EPERM` (`EXDEV` for
  `Move`, causing `mv` to copy) or no-op (`SetMode`, `SetLastWriteTime`). `OpenFile` is also invoked for writes;
  returned streams should support `SetLength` (`ftruncate`) and persist data no later than `Close`/`Dispose` (throwing
  `IOException` on failure so `close` reports the error).
- **Paths:** Normalized and rooted at `/` (e.g., `/a/b.txt`, without `.` or `..`). `GetInfo` is never called for `/`.
  Entry names come from the program and may contain any byte except `/` and NUL—validate names (e.g., `\` or `:` on
  Windows) before mapping them to OS paths.
- **Caching:** Rilica does not cache metadata and calls `GetInfo` for every path component on every access; cache
  metadata in memory if the backend is slow.
- **Streams:** Seekable streams support random access. Non-seekable streams only allow sequential reads/writes or
  read-only `mmap` before reading (other seeks fail with `ESPIPE`). Open streams must remain valid after their path is
  deleted, moved, or replaced (matching Linux unlink semantics).
- **Concurrent opens:** One file may be opened multiple times simultaneously with separate streams; writes to one stream
  must be immediately visible to others (flushing only on close is insufficient). When returning `FileStream`, open with
  `FileShare.ReadWrite | FileShare.Delete` and `bufferSize: 0`.
- **Thread safety:** Methods run concurrently on program threads, except `CreateFile`, `MakeDirectory`, `Remove`, and
  `Move`, which are serialized. Never wait inside a method on another program using the same filesystem (deadlock). Each
  `Stream` instance is accessed from one thread at a time. Stopping a program waits for in-flight calls to return, so
  use timeouts on I/O.
- **Exception mapping:**
  - `FileNotFoundException` / `DirectoryNotFoundException` → `ENOENT`
  - `UnauthorizedAccessException` → `EACCES`
  - `NotSupportedException` → `EPERM` (`EXDEV` from `Move`)
  - `InvalidDataException` / `IOException` → `EIO` (also logged to `ProgramOptions.Log`; OS-backed `IOException`
    preserves its errno, e.g., `ENOSPC`)
  - Any other exception terminates the program with `ProgramFailedException`. Catch backend exceptions (`DbException`,
    `HttpRequestException`, `TimeoutException`, etc.) and wrap them in `IOException`.
- **Unsupported:** Creating new links (`GetInfo` may expose existing symlinks), `MAP_SHARED` `mmap` of writable files
  (`ENODEV`), and inheriting open handles into OS child processes (closed automatically). Wrap the filesystem in an
  `OverlayFileSystem` with a `MemoryFileSystem` upper layer if programs need those features.

### In-process networking (`ProgramNetwork`)

Assigning a shared `ProgramNetwork` to `ProgramOptions.Network` gives hosted programs an isolated TCP loopback
(`127.0.0.1`, `::1`, `localhost`) without opening OS ports:

- **App → program:** `running.ConnectAsync(port)` (specific program) or `network.ConnectAsync(port)` (any listener)
  waits until a listener binds and returns a `Stream`, plugging directly into `SocketsHttpHandler.ConnectCallback`.
- **Program ↔ program:** Programs sharing a `ProgramNetwork` connect to `localhost:<port>` normally. Use
  `WaitForListenerAsync(port)` before launching a client to synchronize startup.
- **Program → app:** Call `using var listener = network.Listen(port)` (`0` picks an ephemeral port exposed via
  `listener.Port`) and accept connections with `await listener.AcceptAsync(ct)` (returns `Stream`).
- **OS loopback passthrough:** Set `new ProgramNetwork { SystemPorts = [5432] }` to forward specific loopback ports to
  the OS instead of keeping them private. Non-loopback outbound connections use the OS network when `HasNetwork` is
  `true`.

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

## Calling libraries from C#

`rilica library` packages a C library (`.a` archives or object files) into a single .NET DLL. Pass `--header` to export
header-declared functions with C-matched types, or specify functions manually with `--export`:

```sh
clang --target=aarch64-unknown-linux-musl --sysroot="$(rilica sysroot)" -flto=full -O2 -g -c compress.c

rilica library compress.o --header compress.h -o Library.dll   # header-declared functions with C types
rilica library compress.o --export compress -o Library.dll     # named functions only, without C types
rilica library compress.o --list                               # list exportable functions
```

`rilica library` links `crt1-reactor.o` and `libc.a` from the [sysroot](#where-the-sysroot-is-found) with host-addressed
library options (`-flto=full` emits LLVM bitcode; `--list` omits machine-code functions; `-g` enables
[struct layout verification](#types-from-c-headers)). See [`rilica library`](#rilica-library) for all options. Pass `-v`
to print the equivalent `rilica compile` invocation (including `--reference` paths) when you need additional options:

```sh
rilica compile lib.bc "$MUSL/lib/crt1-reactor.o" "$MUSL/lib/libc.a" \
    --export compress --address-model host \
    --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll --static-link -o Library.dll
```

Exported functions appear as static methods on `Library.Exports` accepting raw pointers directly (zero copy). Reference
the DLL and enable `AllowUnsafeBlocks`:

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
</PropertyGroup>
<ItemGroup>
  <Reference Include="path/to/Library.dll" />
</ItemGroup>
```

For `size_t compress(void *to, size_t to_size, const void *from, size_t from_size);` built with `--header`:

```csharp
static unsafe int Compress(ReadOnlySpan<byte> input, Span<byte> output)
{
    fixed (byte* from = input, to = output)
    {
        return (int)Library.Exports.compress(to, (ulong)output.Length, from, (ulong)input.Length);
    }
}
```

- **Parameter types:** With `--header`, exports use [C-matched types](#types-from-c-headers) (`size_t` → `ulong`);
  without it, they use [untyped IR types](#types-of-exported-functions) (`size_t` → `long`, no casts needed above).
- **UTF-8 text:** Libraries converting non-ASCII text need [`setlocale`](#text-that-is-not-ascii).
- **Lazy initialization:** `--start` runs `_initialize` automatically on the first export call.
- **Cold-start JIT latency:** First calls pay JIT compilation time (for Zstandard on an Intel Xeon: 21 ms startup,
  28 ms first compress, 11 ms first decompress). Publishing with
  [ReadyToRun](https://learn.microsoft.com/dotnet/core/deploying/ready-to-run) (`-p:PublishReadyToRun=true -r RID`)
  reduces these to 8 ms, 1 ms, and 0.3 ms (on .NET 10, methods using 128-bit integers, `long double` such as musl's
  `printf`, or 256-bit vectors still JIT at runtime). Native AOT compiles everything ahead of time.
- **Freestanding libraries (no libc):** `rilica compile sum.bc --export sum --address-model host -o Sum.dll`.
- **Static link vs. shared host:** `--static-link` embeds the used parts of `Rilica.Runtime` and `Rilica.LinuxSyscalls`
  into one self-contained, Native AOT-compatible DLL. With `rilica compile`, omit `--static-link` to share one copy of
  both assemblies across multiple libraries.
- **Customizing the default host:** Configure `LinuxSyscallHost.Default` before the first export call to customize I/O
  or filesystem access. Under `--static-link`, keep types visible with
  `rilica compile --public-type Rilica.LinuxSyscalls.LinuxSyscallHost` (and any exception types you catch, such as
  `Rilica.Runtime.TrapException`).

Projects whose Makefile builds a `.so` can produce the `.dll` directly ([Shared libraries](#shared-libraries)). For a
complete example wrapping zlib 1.3.1 behind safe `Span` and `Stream` APIs with `zlib.h` types, see
[samples/ZlibFromCSharp](../samples/ZlibFromCSharp).

### Types of exported functions

Without headers, an assembly exposes only functions (define constants, enums, and structs in C# manually, or use
[C headers](#types-from-c-headers)):

| C | C# |
|---|---|
| Pointers, arrays, function pointers | `void*` |
| `long`, `size_t`, `int64_t`, `uint64_t` | `long` |
| `int`, `unsigned`, `enum` | `int` |
| `bool` | `int` (returns `0` or `1`) |
| `char`, `short` | `int` (upper bits of return values are undefined; cast to `(byte)` or `(short)`) |
| `float`, `double` | `float`, `double` |
| Struct by value | 1–4 `float` or `double` fields of the same type: one parameter per field. Otherwise 1–2 `long` values holding its bytes, or `void*` to a copy when > 16 bytes. Multi-word returns become `void` with an extra leading `void*` output parameter |
| `...` (variadic) | Single `void*` argument buffer |

**Variadic arguments (untyped):** Pass a buffer with 8 bytes per argument (16 bytes, 16-byte-aligned, for `long double`
and `__int128`), sized to at least 64 bytes (larger for more than 8 arguments). Beware: C# will also accept a plain
pointer like `url`, causing C to read arguments from the string itself. [With headers](#variable-arguments), C# passes
arguments directly without a buffer.

```csharp
// curl_easy_setopt(handle, CURLOPT_URL, url)
long* arguments = stackalloc long[8];
arguments[0] = (long)url;                        // integers/pointers; for double: *(double*)&arguments[0] = 1.5
int code = libcurl.Exports.curl_easy_setopt(handle, 10002, arguments);
```

### Types from C headers

Pass C headers to generate C-typed function signatures, structs, unions, enums, callback types, and constants.
`rilica library` exports every function declared in the headers and defined by the inputs (including hidden ones),
unless you also pass `--export`. For zlib on Linux or macOS:

```sh
rilica env ./configure --static
rilica env make libz.a
rilica library libz.a --header zlib.h -o Zlib.dll
```

On Windows (where `rilica env` is unavailable), pass a `libz.a` built on Linux/macOS or objects compiled with clang
([samples/ZlibFromCSharp](../samples/ZlibFromCSharp)).

For Makefile-built [shared libraries](#shared-libraries), list headers in
[`rilica.json`](#settings-for-an-output-rilicajson):

```json
{ "targets": { "libz.so.1.3.1": { "namespace": "Zlib", "headers": ["zlib.h"] } } }
```

Create `rilica.json` before `make` (or delete `libz.so.1.3.1` first, since `make` does not track it). For a build with
a single shared library, `rilica env make libz.so.1.3.1 LDFLAGS=-Wl,--rilica-header=zlib.h` works without `rilica.json`
(namespace defaults to the assembly name, `libz`).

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

| C | C# |
|---|---|
| `char`, `unsigned char`, `signed char` | `byte`, `byte`, `sbyte` |
| `short`, `int`, `long`, `long long` | `short`, `int`, `long`, `long` |
| `unsigned short`, `unsigned`, `unsigned long`, `size_t` | `ushort`, `uint`, `ulong`, `ulong` |
| `bool`, `float`, `double` | `bool`, `float`, `double` |
| Pointers and array parameters | Typed pointer (`z_stream*`, `byte**`) |
| Function pointers | Dedicated callback struct per signature; wrap C# methods with `new(&Method)` ([Callbacks](#callbacks-and-function-pointers)) |
| `struct`, `union` (including by value), `enum` | Type in the library namespace, named by typedef (or tag if untypedef'd) |
| Fixed-size array field in a struct | Indexable `[InlineArray]` struct (`s.name[3]`) |
| Object-like value macros (`#define Z_OK 0`) and anonymous enumerators | Constants on `Constants` |
| `...` (variadic) | Typed `params ReadOnlySpan<VariableArgument>` ([Variable arguments](#variable-arguments)) |
| `va_list` parameter | `void*` (must originate from C) |
| Exported global variable | Method returning a typed pointer to it |

- **Header preprocessor flags:** Headers are parsed separately from the library's build flags. Repeat flags affecting
  declarations or layout via `--header-flag` (`"headerFlags"`): `-D`, `-I`, `-fsigned-char`, `-fshort-enums`,
  `-fpack-struct`, `-fshort-wchar` (note `-D_GNU_SOURCE` also changes libc structs such as `struct tcphdr`).
- **Header verification:** Compilation fails if headers disagree with the compiled bitcode on parameter counts,
  variadic flags, scalar/pointer/struct-by-value ABI kind or width, or variable sizes. Signedness, pointee types, and
  constant/enumerator values are not checked against bitcode.
- **Struct layout checks (`-g`):** Compile the library with `-g` so Rilica also verifies struct/union sizes and field
  offsets against debug info (without `-g`, mismatches are only caught for certain by-value structs and could otherwise
  corrupt memory). Autoconf enables `-g` by default; otherwise pass e.g. `CFLAGS="-g -O2"`. `-v` reports how many
  structs were verified; `-g` alone does not alter the output DLL.
- **Bypassing mismatches (`--untyped`):** Pass `--untyped NAME` (`"untyped"`) to keep a function's IR types or emit a
  struct without fields (making it opaque; functions taking/returning it by value also stay untyped). If a function and
  struct share a name, both are affected.
- **Unmatched headers:** Failing to match any public function is an error. Pass header flags to `make`, not `configure`
  (which links dummy test libraries), and use `rilica.json` when a build produces multiple shared libraries.
- **Functions that remain untyped:** Functions not declared in the headers, functions with unprototyped `int f()`
  (pre-C23), functions using non-C# value types (`long double`, `__int128`, `_BitInt`, `_Float16`, vectors, complex,
  `_Atomic`), transparent unions, empty structs, or certain by-value structs (16-byte structs aligned to 16 bytes, or
  homogenous aggregates of 1–4 `long double`/`_Float16`/vector fields) fall back to
  [untyped signatures](#types-of-exported-functions). Pass `-v` (`RILICA_VERBOSE=1`) to list them.
- **Omitted struct fields:** Bit-fields, flexible/zero-length arrays (`T data[]`, `T data[0]`), empty-struct fields,
  fields > 128 MiB or ending past 128 MiB, and fields of non-C# types (`long double`, `__int128`, `va_list`, etc.) are
  omitted. Struct size and other field offsets remain exact; omitted bytes are zero-initialized when constructed in C#
  and preserved when round-tripped from C.
- **`NAME.types.json`:** Written beside the `.dll` on each link, recording all types, constants, `skipped` functions,
  and `omitted` fields. To customize generated types, copy it to another filename, edit it, and pass it via `--types`
  (`"types"`) instead of `--header`.
- **Pointer arrays in structs:** C# forbids indexing `InlineArray` of pointers directly; cast instead:
  `((byte**)&s.names)[i]`.
- **Over-aligned structs (`_Alignas` > 8):** .NET guarantees only 8-byte alignment for locals and managed arrays.
  Allocate over-aligned structs passed by pointer using `NativeMemory.AlignedAlloc` (by-value calls align automatically).
- **Namespace collisions:** If the namespace matches a type name (e.g., `cJSON`), C# resolves the identifier to the
  namespace; pick a distinct `--namespace` (`"namespace"`).
- **Macro constants:** Parameterless macros expanding to integer, string, or floating-point literals become constants;
  complex expressions (`1.0 / 4`, `1.5L`, pointers, type names) and reserved C identifiers (`_A`, `__a`) are omitted.
  - String constants are `string`; for `byte*` parameters, use UTF-8 literals (`fixed (byte* t = "text"u8)`) or C
    functions like `zlibVersion()`.
  - Floating-point constants are `double` (including `1.1f`); cast to `(float)` when required.
  - Integer constants do not implicitly convert to enums: cast explicitly (`(color)DEFAULT_COLOR`).

#### Variable arguments

With headers, C# passes variadic arguments directly, as in C (`curl.h`):

```csharp
fixed (byte* url = "https://www.example.com\0"u8)
{
    curl_easy_setopt(curl, CURLoption.CURLOPT_URL, url);
}
curl_easy_setopt(curl, CURLoption.CURLOPT_FOLLOWLOCATION, 1);
curl_easy_setopt(curl, CURLoption.CURLOPT_USERAGENT, null);

// static ulong Write(byte* data, ulong size, ulong count, void* user)
curl_easy_setopt(curl, CURLoption.CURLOPT_WRITEFUNCTION, new curl_write_callback(&Write));
```

The variadic parameter is `params ReadOnlySpan<VariableArgument>`, accepting pointers, integers, `bool`, `float`
(promoted to `double` as in C), `double`, and enums/callbacks from the headers. Other types fail at C# compile time
(pass strings as `byte*`, methods as callbacks, and external enums as their underlying integer).

- **Migrating from untyped calls:** Passing a manual [argument buffer](#types-of-exported-functions) still compiles
  after adding `--header`, but passes the buffer's address as the first argument—replace it with the arguments directly.
- **No runtime type checking:** C headers do not declare variadic argument types, so callers must pass what C expects
  (integer width does not matter: `1` works where C reads `1L`).
- **16-byte values (`long double`, `__int128`):** Pass as two `ulong` values (low half first), aligned to an even
  0-based variadic argument index (insert a leading `0` if at an odd index).
- **Dynamic argument counts:** Pass a `VariableArgument[]`.

### Callbacks and function pointers

Pass static C# methods to C as function pointers. With [C headers](#types-from-c-headers), write `new(&Method)` where C
expects a callback matching the C parameter and return types (`sqlite3.h`):

```csharp
static unsafe int OnRow(void* user, int columns, byte** values, byte** names)
{
    Console.WriteLine(Marshal.PtrToStringUTF8((nint)values[0]));
    return 0;
}

fixed (byte* sql = "select name from people\0"u8)
{
    sqlite3_exec(db, sql, new(&OnRow), null, null);
}
```

- **Naming callback types:** Where C# cannot infer the target type (e.g., in [variadic arguments](#variable-arguments)
  or `var`), name the callback struct explicitly—either the C typedef (`curl_write_callback`) or synthesized
  `<function>_<parameter>` (`sqlite3_exec_callback`) / `<struct>_<field>` (`sqlite3_module_xOpen`). Prefer
  target-typed `new(&Method)` because parameter names can change across library versions.
- **Lifetime and slots:** `new(&Method)` deduplicates registrations, so it can be called repeatedly without freeing
  (default capacity: 256 methods; adjust with `--callback-slots`). For collectible `AssemblyLoadContext` assemblies that
  unload, use `new(Callbacks.Create(&Method))` and call `Callbacks.Free` when done.
- **Null and sentinel pointers:** `null` passes a null pointer. `new(pointer)` accepts valid C function pointers from
  this library (e.g., `new(FunctionPointers.sqlite3_free())`) or sentinel integers in `[-4095, 4095]` (e.g.,
  `new((void*)-1)` for `SQLITE_TRANSIENT`); arbitrary addresses (including `Marshal.GetFunctionPointerForDelegate`)
  throw `ArgumentException`.
- **Opaque pointers from C:** Function pointers returned by C are table tokens, not executable addresses—C# cannot
  invoke them directly, only pass them back into C.
- **Callback types that disallow C# methods:** Signatures with variadic arguments, by-value structs, sub-32-bit integer
  parameters after the first 8 integer/pointer parameters, unsupported C# types, or `--callback-slots 0` only support
  `new(pointer)` and `default` (listed with `-v`).

Without headers (or when freeing callbacks explicitly), use `Library.Callbacks.Create` (256 slots by default via
`--callback-slots`; release with `Library.Callbacks.Free(pointer)`):

```csharp
static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);

fixed (int* p = values)
{
    Library.Exports.sort(p, values.Length, s_compare);
}
```

- **Ambiguous overload (`CS0121`):** Cast explicitly when signatures differ only in integer width:
  `Library.Callbacks.Create((delegate*<void*, void*, int>)&Compare)`.
- **Sub-32-bit integer parameters (untyped):** In untyped callbacks, `char` and `short` parameters arrive as `int` with
  undefined upper bits—cast explicitly (`(sbyte)v`, `(ushort)v`). Typed header callbacks take `byte`/`short`/`bool`
  directly.

Common rules (with and without headers):

- **Per-call state:** Delegates and lambdas cannot convert to function pointers; pass managed state through C's `void*`
  user-data parameter via `GCHandle`.
- **Exceptions and re-entrancy:** Callbacks may call library exports re-entrantly. Managed exceptions unwind back to the
  C# caller without running C/C++ cleanup or destructors (similar to `longjmp`, risking leaked locks or resources)—catch
  exceptions inside the callback and signal cancellation to C instead.
- **Exported function pointers:** `Library.FunctionPointers.<name>()` returns the C pointer to an exported function
  (e.g., `Library.FunctionPointers.sqlite3_free()`, or `new(...)` with headers). Only exported functions whose signature
  is called indirectly somewhere in the program appear on `FunctionPointers`. Pointers are valid only within their own
  assembly; to pass an export into a *different* library, register it via `Other.Callbacks.Create(&Lib.Exports.fn)`.

### Text that is not ASCII

C libraries start in the `C` locale, where functions like `mbstowcs` do not decode UTF-8 (for example, libarchive
replaces Japanese characters in filenames with `*`). Export `setlocale` (`--export setlocale`) and initialize UTF-8
before calling into the library:

```csharp
fixed (byte* locale = "C.UTF-8\0"u8)
{
    Library.Exports.setlocale(6, locale); // LC_ALL
}
```

### Memory that a library allocates

- Memory from `malloc`, `calloc`, `realloc`, or `strdup` is backed by .NET's `NativeMemory`: C# can free it with
  `NativeMemory.Free`, and C can `free` blocks from `NativeMemory.Alloc`.
- **Over-aligned allocations** (`aligned_alloc`, `memalign`, and `posix_memalign` with alignment > 16) must be released
  via the library's own `free` (`--export free`); never pass blocks from `NativeMemory.AlignedAlloc` to C's `free`.
- To use musl's allocator instead of `NativeMemory`, pass `--malloc musl` to `rilica library`, or link
  `"$MUSL/lib/malloc-musl.o"` with `rilica compile`.

### Ending a library

Libraries do not run `exit` automatically, so buffered `stdout` stays unflushed and `atexit` handlers do not run. Call
`fflush(NULL)` from an exported function, or export `exit` (`--export exit`) and shut the library down explicitly (do
not call any library functions afterward):

```csharp
// Uses the default host attached by `--start` on the first call
int exitCode = LinuxSyscallHost.Default!.Run(_ => Library.Exports.exit(0));
```

Under `--static-link`, expose `LinuxSyscallHost` with `--public-type Rilica.LinuxSyscalls.LinuxSyscallHost`.

### Isolated linear memory (`LinuxSyscallHost`)

Omit `--address-model host` to run a program or library inside a sandboxed `LinearMemory` where invalid pointers cannot
touch host process memory. Reference `Hello.dll` and the [`Rilica.LinuxSyscalls`](#in-process-hosted-programs---hosted)
package:

```sh
rilica compile hello.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --export _start_c \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls -o Hello.dll
```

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
    HasNetwork = false,    // false by default regardless of RootDirectory
};
int exitCode = host.Run(Hello.Exports._start_c);
```

`LinuxSyscallHost` also exposes `EnvironmentVariables`, `StandardInput`, `StandardOutput`, `StandardError`,
`StartsProcesses`, `TimeProvider`, `Random`, `Sleep`, and `Log`. For isolated libraries, export `_initialize`, call
`host.Initialize(Lib.Exports._initialize)`, and invoke exports inside `using (host.Enter())`.

## Assembly and prebuilt libraries

AArch64 `.S` files compiled to `.o`, inline `asm`/`asm goto`, and prebuilt AArch64 `.a` archives are linked and lifted
to IR automatically—pass them to `rilica compile` like bitcode inputs.

- `--machine-code-missing trap` compiles past unsupported instructions (trapping only if executed).
- `--machine-code skip` ignores machine-code objects (useful when C fallbacks exist).

Two runtime settings control lifted machine code; configure them in the consuming `.csproj` or via `AppContext.SetData`
before the first call:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="Rilica.MachineCpu" Value="+sha2" />
  <RuntimeHostConfigurationOption Include="Rilica.MachineStackSize" Value="16777216" />
</ItemGroup>
```

| Setting | Meaning |
|---|---|
| `Rilica.MachineCpu` | Comma-separated optional CPU features reported to the program: `+aes`, `+sha2`, `+crypto` (or `-` to disable). For executables, pass `--machine-cpu` or `-p:MachineCpu=...` when publishing |
| `Rilica.MachineStackSize` | Per-thread machine-code stack size in bytes for host-addressed programs (default: 8 MiB; 1 MiB on Windows) |

See [support-status.md](support-status.md#aarch64) for supported instructions and prebuilt library limitations.

## Performance options

- **CRC-32:** Pass `-march=armv8-a+crc` to clang so libraries like zlib use hardware CRC instructions on Arm64 and
  folded equivalents on x64.
- **Whole-program optimization:** Pass `--lto` to optimize all bitcode inputs together before CIL generation.
- **Native AOT-only assemblies:** Pass `--whole-functions --widest-vector 128` to `rilica compile`. Omit
  `--whole-functions` for cryptographic libraries such as libsodium, which run faster with split methods.
- **Native AOT on x64:** Publish with `-p:IlcInstructionSet=x86-64-v3` (or `x86-64-v3%2caes` for AES-heavy code) for
  better FP, cipher, and compression throughput.
- **Apple Silicon:** Publish with `-p:IlcInstructionSet=apple-m1%2caes` for AES-heavy code, and pass `-mtune=apple-m1`
  to clang for wider vector loops.
- **Profile-guided Native AOT:** Collect a `.mibc` profile from a representative JIT run
  ([Native AOT with a profile](#native-aot-with-a-profile)).

See [programs-benchmark.md](programs-benchmark.md) for benchmark measurements.

### Native AOT with a profile

Collect a `.mibc` profile from a representative JIT run using .NET's PGO tools so Native AOT optimizes hot paths:

```sh
DOTNET_TieredPGO_InstrumentOnlyHotCode=0 DOTNET_TC_OnStackReplacement=0 DOTNET_TC_CallCounting=0 \
    dotnet-trace collect --providers Microsoft-Windows-DotNETRuntime:0x1E000080018:5 -o app.nettrace \
    -- dotnet app.dll input.txt
dotnet-pgo create-mibc --trace app.nettrace --output app.mibc \
    -r RILICA/Rilica.Runtime.dll -r RILICA/Rilica.LinuxSyscalls.dll
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=app.dll -p:RilicaProfile=app.mibc \
    -o out -p:PublishAot=true
```

Profiling the same workload cuts runtime to 0.87–1.00× on x64 and 0.89–1.00× on Apple M4 (individual paths can regress
by up to 6%; see [measurements](programs-benchmark.md#compiled-ahead-with-a-profile)).

- **Tools:** Install `dotnet-trace` from nuget.org.
  [`dotnet-pgo`](https://github.com/dotnet/runtime/blob/release/11.0/docs/design/features/dotnet-pgo.md) is not on
  nuget.org; build it from `dotnet/runtime` or install from the .NET transport feed (for .NET 11:
  `https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet11-transport/nuget/v3/index.json`).
- **Environment variables:** Ensure every method (including long-running loops) is instrumented from its first call
  through process exit.
- **Clean exit required:** .NET flushes profile counts on normal process exit (none are written if killed, crashed, or
  if `dotnet-trace` stops early). Pass `--show-child-io` to `dotnet-trace collect` when the program reads stdin or when
  you want to see its output.
- **`-r` assemblies:** Point to the runtime DLLs carried inside `app.dll` (in the `rilica` installation directory, under
  `.store` for a NuGet tool install) so `dotnet-pgo` includes methods referencing them. Application assemblies are
  discovered automatically.
- **Libraries:** Profile an application calling the library and reference the `.mibc` file in its `.csproj` via
  `<MibcFile Include="app.mibc" />` in an `ItemGroup`. Delete `obj/` before republishing if only the `.mibc` changed
  (`Executable.csproj` tracks it automatically, standard SDK projects do not).
- **Workload coverage:** Use representative inputs—within executed methods, Native AOT treats zero-count branches as
  cold; unexecuted methods fall back to static heuristics.
- **Multiple workloads:** Combine profiles (e.g., compress + decompress) with a glob (`"-p:RilicaProfile=*.mibc"` or
  `Include="*.mibc"`); Native AOT sums counts across files.
- **Cross-architecture:** The compiled `.dll` is architecture-independent, so profiles collected on x64 also apply on
  Arm64.
- **Rebuild invalidation:** Regenerate profiles whenever the assembly changes; Native AOT does not warn on mismatched
  profiles (identical `rilica` versions, inputs, and options always emit identical assemblies).

## WebAssembly programs (WASI)

`wasm32-wasip1` programs (C, and C++ without exceptions) use the same CLI with `wasi-sdk`'s LTO bitcode sysroot:

```sh
eng/wasi/fetch-sysroot.sh                                   # once
SYSROOT=artifacts/wasi-sysroot/wasi-sysroot-25.0
LTO="$(echo "$SYSROOT"/lib/wasm32-wasip1/llvm-lto/*)"

clang --target=wasm32-wasip1 --sysroot="$SYSROOT" -O2 -c -emit-llvm hello.c -o hello.bc
rilica compile hello.bc "$LTO/crt1-command.o" "$LTO/libc.a" --executable -o hello.dll

# C++ without exceptions
clang++ --target=wasm32-wasip1 --sysroot="$SYSROOT" -O2 -fno-exceptions -c -emit-llvm shapes.cpp -o shapes.bc
rilica compile shapes.bc "$LTO/crt1-command.o" "$LTO/libc++.a" "$LTO/libc++abi.a" "$LTO/libc.a" --executable -o shapes.dll
```

For custom hosting with injected files, streams, or clocks, export `_start` with
`--import wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi` instead of `--executable`, reference
`Rilica.Wasi` and `Rilica.Runtime`, and invoke `WasiHost.Run`:

```csharp
using Rilica.Runtime;
using Rilica.Wasi;

using var memory = LinearMemory.Allocate(Hello.Module.MemoryMinimum);
memory.Maximum = memory.Capacity;
Hello.Module.Initialize(memory);

using var wasi = new WasiHost(memory) { Arguments = { "hello", "world" } };
wasi.Preopen("/data", ".");
int exitCode = wasi.Run(Hello.Exports._start);
```

For WASI libraries without `main`, link `crt1-reactor.o`, export `_initialize`, and call exports inside
`using (wasi.Enter())`.

## Common CLI options

### `rilica compile`

| Category | Option | Summary |
|---|---|---|
| **Inputs & linking** | `-o, --output FILE` | Output `.dll` path (required). |
| | `--no-archive-index` | Ignore [archive indexes](#archive-indexes) during this compilation. |
| | `--whole-archive FILE` | Link every member of an archive (repeatable). |
| | `-T, --script FILE` | GNU `ld` linker script for data layout. |
| | `--export NAME` / `--export-if-defined NAME` / `--export-all` | Export symbols on `Exports`. |
| **Packaging** | `--executable` | Emit a runnable `.dll` + `.runtimeconfig.json` (on Arm64 Linux, also [runs in-process](#executables-in-an-application)). |
| | `--main TYPE,ASSEMBLY` | Custom entry point; replaces `--executable`. |
| | `--hosted NAMESPACE.CLASS` | Emit an in-process hosted class for Arm64 Linux and copy its runtime DLLs. Combined with `--executable`, overrides the generated class name. |
| | `--import MODULE=TYPE,ASSEMBLY` | Bind an import module to static methods on `TYPE`. |
| | `--reference FILE` | Validate `--import`/`--start`/`--main` against `FILE` (and merge with `--static-link`). |
| | `--static-link` | Merge used parts of `Rilica.Runtime` and `--reference` assemblies into the output. With `--executable`, omits the [hosted class](#executables-in-an-application). |
| | `--public-type NAMESPACE.TYPE` | Keep a merged type public under `--static-link`. |
| | `--start TYPE,ASSEMBLY` | Lazy initializer for `--address-model host` libraries. |
| | `--assembly-name NAME` / `--namespace NAME` | Override output assembly name or generated namespace. |
| **C types** | `--types FILE` | Apply a JSON type description from [`rilica types`](#rilica-types) to generate C-typed exports, structs, enums, and constants ([Types from C headers](#types-from-c-headers)). Host-addressed Arm64 Linux libraries only. |
| | `--untyped NAME` | With `--types`, keep a named export untyped or emit a named struct without fields (repeatable). |
| **Memory & runtime** | `--address-model isolated\|host` | Pointer model (`host` is default for Arm64 `--executable` and required for `--hosted`). |
| | `--state static\|instance` | Store program state in static fields or an explicit state object. |
| | `--atomics` | Emit real atomic operations for multi-threaded execution. |
| | `--callback-slots N` | Callback table capacity (`256` for host-addressed libraries, else `0`). |
| | `--stack-size BYTES` / `--base ADDR` / `--max-memory BYTES` | Isolated linear-memory layout and bounds (`--stack-size` defaults to 1 MiB, or 8 MiB with `--executable`; `--base` defaults to 65536, or 0 with `--address-model host`). |
| **Assembly & diagnostics** | `--machine-code lift\|skip` | Lift AArch64 ELF objects (default: `lift`) or skip them. |
| | `--machine-code-missing error\|trap` | Fail compilation (default) or emit traps for unlifted instructions. |
| | `--machine-cpu SPEC` | Override cipher feature flags (`+aes`, `+sha2`, `+crypto`, or `-` to disable, comma-separated). Requires `--executable` or `--main`; for libraries and hosted programs, set [`Rilica.MachineCpu`](#assembly-and-prebuilt-libraries). |
| | `--unsupported-calls warn\|error\|ignore` | Control reporting for calls marked unsupported in headers (e.g., `fork`). |
| **Optimization & debug** | `--lto` | Run LLVM link + `-O2` across input bitcode before compiling. |
| | `--widest-vector 128\|256\|512` | Maximum .NET SIMD vector width (`256` default; `128` for Native AOT / Arm64). |
| | `--whole-functions` / `--no-inlining` | Disable method splitting (for Native AOT) or inline hints. |
| | `--debug none\|portable\|embedded` | Emit C source file/line info for .NET stack traces as a `.pdb` file or embedded (`clang -g` required; `--debug-inlined caller\|callee`). |
| | `-v, --verbose` | Print compilation progress logs. |

### `rilica library`

`rilica library INPUT... -o NAME.dll` packages LLVM bitcode or AArch64 machine-code archives and objects into a C# class
library. Provide at least one `--export*`/`--header`/`--types` option, or `--list`.

| Option | Summary |
|---|---|
| `--export FUNCTION` | Export a function as `<namespace>.Exports.FUNCTION` (repeatable). |
| `--export-file FILE` | Read export names from a file, one per line (`#` comments; repeatable). |
| `--export-pattern GLOB` | Export all `--list`-eligible functions matching a glob (`*`, `?`, `[a-z]`; repeatable). |
| `--header FILE` | Generate [C-typed exports](#types-from-c-headers) from a header (repeatable). Without `--export*`, exports all functions declared in the headers and defined by inputs (including hidden ones). |
| `--header-flag=FLAG` | Forward a clang flag when parsing headers, e.g. `-DNAME` or `-Iinclude` (repeatable). |
| `--types FILE` | Use a JSON [type description](#rilica-types) instead of `--header` (selects exports identically). |
| `--untyped NAME` | With `--header` or `--types`, keep a function untyped or emit a struct without fields (repeatable). |
| `--clang PATH` | Clang binary used to parse headers ([default](#environment-variables)). |
| `--list` | List exportable functions defined by the inputs without writing output (`-v` adds source file names). |
| `--namespace NAME` | Namespace for generated types. |
| `--sysroot DIR` | Musl sysroot to link ([default](#where-the-sysroot-is-found)). |
| `--whole-archive` | Link all archive members, not only those referenced by exports. |
| `--malloc host\|musl` | Back `malloc` with .NET `NativeMemory` (default) or use musl's allocator. |
| `--lto`, `--debug none\|portable\|embedded` | Same as `rilica compile`. |
| `-v, --verbose` | Print progress logs and the equivalent `rilica compile` command. |

- **`--list` filtering:** Excludes `static`, hidden (`-fvisibility=hidden`), inline, and machine-code functions, as well
  as invalid C# identifiers (`foo.bar`). `--export` still accepts hidden functions, machine-code functions declared and
  used by C code, and global variables (exported as pointer-returning methods).
- **Duplicate definitions:** Like standard linkers, the first archive defining a symbol wins (if hidden there, `--list`
  omits it).
- **Default namespace:** Derived from the output filename without `.dll` (`My.Lib.dll` → `My.Lib`). Invalid C# namespace
  characters (including `.`) become `_`, and leading digits gain a `_` prefix (`lua5.4.dll` → `lua5_4`, `7z.dll` →
  `_7z`).
- **`-v` equivalence:** The printed `rilica compile` command produces an identical assembly unless `--whole-archive` is
  used (`rilica compile` links whole archives ahead of other inputs, which can change weak-symbol resolution).

### `rilica types`

`rilica types HEADER... [-o NAME.types.json] [-- CLANG-OPTION...]` generates a JSON type description from C headers for
`rilica compile --types` and `rilica library --types` (prints to stdout when `-o` is omitted). Use it to inspect what
[header parsing](#types-from-c-headers) produces or to create a description you can edit manually.

```sh
rilica types include/foo.h -o foo.types.json -- -Iinclude -DFOO_WIDE=1
```

| Option | Summary |
|---|---|
| `-o, --output FILE` | Output JSON path. |
| `--sysroot DIR` | Sysroot whose C headers are used ([default](#where-the-sysroot-is-found)). |
| `--clang PATH` | Clang binary (versions 18–22; defaults to `RILICA_CLANG` or `PATH`). |
| `-v, --verbose` | Report omitted functions, variables, and fields with reasons, and print clang commands. |
| `-- OPTION...` | Flags forwarded to clang (`-D`, `-U`, `-I`, `-include`, `-std`, `-fshort-enums`, etc.). Output/target flags (`-c`, `-o`, `-MMD`, `-P`, `--target`, `--sysroot`) are ignored; response files (`@FILE`) are rejected. |

- **Header scope:** Describes functions declared in the named headers and non-system headers they include. Pass
  `-isystem DIR` rather than `-I DIR` for dependency headers you want excluded. Sysroot headers count as system headers;
  name them explicitly if a library is installed there.
- **Types:** Includes all types declared in the scoped headers, plus referenced dependency and libc types (such as
  `struct timeval`).
- **Omissions:** Functions and struct fields without C# equivalents appear under `skipped` and `omitted` in the JSON
  with reasons; omitted variables are reported under `-v`.

### `rilica ld.lld`

`rilica ld.lld` is the linker backing [`rilica cc`](#building-existing-c-projects). It accepts GNU `ld` / `lld` flags
for AArch64 Linux and emits a .NET executable + launch script, or a .NET class library with `-shared`. Clang can also
invoke it directly:

```sh
printf '#!/bin/sh\nexec rilica ld.lld "$@"\n' > ld.lld && chmod +x ld.lld    # filename must be ld.lld
clang --target=aarch64-unknown-linux-musl --sysroot="$(rilica sysroot)" -flto=full --ld-path="$PWD/ld.lld" hello.c -o hello
./hello                                                                     # runs `dotnet hello.dll`
```

| Option | Summary |
|---|---|
| `-Wl,--rilica-namespace=NAME` | Namespace for generated types. |
| `-Wl,--rilica-lto` | Same as `rilica compile --lto`. |
| `-Wl,--rilica-debug[=embedded\|portable\|none]` | Same as `rilica compile --debug` (bare flag defaults to `embedded`). |

Shared-library-only options (`-shared`; rejected for executables, so do not put them in `configure`'s `LDFLAGS`):

| Option | Summary |
|---|---|
| `-Wl,--rilica-export=FUNCTION` | Export only named functions (repeatable; allows hidden/archive symbols like [`rilica library --export`](#rilica-library) and overrides version scripts). |
| `-Wl,--rilica-export-file=FILE` | Read export names from a file, one per line (`#` comments). |
| `-Wl,--rilica-assembly-name=NAME` | Override output assembly and `.dll` name (default: filename before `.so`, e.g. `libz.so.1.3.1` → `libz`). |

Header options (active with `-shared`, silently ignored for executables so they are safe in `make`'s `LDFLAGS`):

| Option | Summary |
|---|---|
| `-Wl,--rilica-header=FILE` | Generate [C-typed exports](#types-from-c-headers) from a header (repeatable). |
| `-Wl,--rilica-header-flag=FLAG` | Forward a clang flag when parsing headers (repeatable). |
| `-Wl,--rilica-types=FILE` | Use a [type description](#rilica-types) JSON file instead of headers. |
| `-Wl,--rilica-untyped=NAME` | Keep a function untyped or emit a struct without fields (repeatable). |
| `-Wl,--rilica-clang=PATH` | Clang binary for parsing headers (`rilica cc` passes the active compiler automatically). |

- **Unmodifiable builds:** Use [`rilica.json`](#settings-for-an-output-rilicajson) to configure per-target options and
  `copyTo` without editing Makefiles.
- **Relocatable links (`-r`):** Produces a combined object readable only by a subsequent Rilica link.
- **Unsupported:** `.so` inputs and linker scripts.
- **Undefined symbols:** Always an error, even when referenced only by uncalled functions (`--gc-sections` does not
  suppress this).
- **`argv[0]`:** Resolves to the `.dll` path ([Common changes to a build](#common-changes-to-a-build)).
- **Diagnostics:** Controlled by [environment variables](#environment-variables); `RILICA_VERBOSE=1` also prints the
  equivalent `rilica compile` command (with the same `--whole-archive` caveat as [`rilica library`](#rilica-library)).

### Where the sysroot is found

Commands that use a sysroot check these locations in order:

1. `--sysroot DIR`
2. `RILICA_MUSL_SYSROOT`
3. Sysroot bundled in the [.NET tool](#installing-rilica-as-a-net-tool)
4. `artifacts/musl-sysroot/aarch64` in the repository where `rilica` was built (`eng/musl/build.sh`)

`rilica sysroot` prints the resolved directory (e.g., `clang --sysroot="$(rilica sysroot)"`); `-v` also prints the musl
and clang versions used to build it on stderr.

If `gcc-aarch64-linux-gnu` is installed on the host, some clang versions (such as clang 18) search its headers before
the sysroot; pass `--gcc-toolchain="$(rilica sysroot)"` to prevent this.

A sysroot is rejected if:

- Its interface version does not match `rilica` — rebuild with `eng/musl/build.sh` from the matching Rilica version
  (and re-run `eng/libcxx/build.sh` for C++, since rebuilding musl clears `libc++`).
- It was built with a clang newer than Rilica's LLVM — set `RILICA_CLANG` to an older clang and rebuild.

### Archive indexes

When linking many programs against the same static archive, run `rilica index path/to/lib.a` once (for musl,
`eng/musl/build.sh --index`, setting `RILICA` if the CLI is not on `PATH`; ordinary builds still work without the CLI).

Keep the generated `lib.a.rilica-index` beside the archive and invoke `rilica` as usual: the compiler validates the
index against the archive bytes and parses only selected bitcode members (`-v` prints the member count). Compilation
never creates or refreshes indexes—regenerate them after replacing an archive or upgrading `rilica`.

Treat index files with the same trust level as the archive itself (checksums detect stale or corrupted files, not
malicious tampering). Pass `--no-archive-index` to ignore adjacent indexes; missing, incompatible, or damaged indexes
fall back automatically to full archive reading.

Supported only for regular archives containing exclusively AArch64 Linux bitcode. Thin archives, machine-code members,
`--whole-archive`, link bundles, `--machine-code skip`, and `--lto` use the ordinary reader.

### Other subcommands

- `rilica cc`, `rilica c++`, `rilica make`, `rilica env`, `rilica strip` — Drop-in build wrappers and Rilica-aware
  `strip` ([Building existing C projects](#building-existing-c-projects)).
- `rilica cargo` — Build and run [Rust programs](#rust-programs) with Cargo.
- [`rilica types`](#rilica-types) — Generate a JSON type description from C headers for `--types`.
- `rilica sysroot` — Print the resolved [sysroot path](#where-the-sysroot-is-found).
- `rilica index <archive>` — Generate an [archive index](#archive-indexes) beside an AArch64 Linux bitcode archive.
- `rilica inspect <inputs...>` — Summarize IR instruction and feature counts in bitcode files or archives.
- `rilica ld ...` — `wasm-ld`-compatible linker entry point used by Kbuild for kernel builds ([kernel.md](kernel.md)).
- `rilica nm`, `rilica map`, `rilica section`, `rilica modules` — Inspect linked bundles, symbol maps, custom sections,
  and kernel modules.
