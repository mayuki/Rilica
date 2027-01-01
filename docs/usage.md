<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Usage

This guide covers common workflows and public APIs for compiling and running Arm64 Linux (`aarch64-unknown-linux-musl`)
programs and libraries with Rilica, and [WebAssembly programs](#webassembly-programs-wasi). For architecture and
internals, see [design.md](design.md); for supported features and limitations, see
[support-status.md](support-status.md).

> **Note:** `--executable`, `--hosted`, and C#-callable library hosting are experimental; CLI flags and APIs may change.

## Prerequisites

### Installing `rilica` as a .NET tool

The tool contains the sysroot with musl and LLVM's libc++, so it works without the repository.

- **Systems:**
  - x64 Linux with glibc 2.38 or later, such as Ubuntu 24.04 and Debian 13. Ubuntu 22.04, Debian 12, and Alpine cannot
    run it.
  - macOS 15 or later on Apple silicon.
  - x64 Windows, without the commands that [build existing projects](#building-existing-c-projects) and
    [Rust programs](#rust-programs). Instead, [compile with clang](#compiling-to-bitcode), and link with
    `rilica compile` or `rilica library`.
- **Required software:** clang 18 to 22 and the .NET 10 SDK or later (the runtime is enough to run the compiled
  programs). On macOS, install clang with `brew install llvm@22`, because Apple's is not suitable. `rilica` finds it. To
  run `clang` yourself, add `/opt/homebrew/opt/llvm@22/bin` to `PATH`. Linux also needs one of these for LLVM:
  - Ubuntu 24.04 and Debian 13: `apt-get install libz3-4 libxml2 libedit2`.
  - Systems with `libxml2.so.16` instead of `libxml2.so.2`, such as Ubuntu 26.04: `apt-get install libllvm22`. The tool
    uses the system's LLVM 22 whenever it is installed.

Install it from nuget.org. Only prereleases are published so far, so `--prerelease` is needed. In Git Bash on Windows,
the command is `rilica.cmd`:

```sh
dotnet tool install --global Rilica --prerelease
```

#### Packing the tool from the repository

To use a version that is not on nuget.org, pack it. `eng/package/pack.sh` writes the packages to `artifacts/packages`.
The first time, it downloads LLVM's sources (150 MB).

```sh
eng/package/pack.sh
dotnet tool install Rilica --source artifacts/packages --framework net10.0 --tool-path "$HOME/rilica"
export PATH="$HOME/rilica:$PATH"
```

- **On macOS,** `pack.sh` needs `brew install llvm@22`, and the package runs on the version of macOS that made it and on
  later ones. Without `--framework`, `dotnet` looks for a package that is only on nuget.org.
- **On Windows,** `pack.sh` runs in Git Bash and needs Visual Studio's C++ tools for Native AOT. The rest is for
  PowerShell, with `$env:PATH = "$HOME\rilica;$env:PATH"` as the last line.

### Building the sysroot in the repository

If you use [`rilica` from the repository](../README.md#building) instead, build the AArch64 musl bitcode sysroot once
(and add LLVM `libc++` / `libc++abi` if compiling C++):

```sh
eng/musl/build.sh
# Outputs to artifacts/musl-sysroot/aarch64

# Optional, for C++ (re-run whenever eng/musl/build.sh rebuilds the sysroot):
eng/libcxx/build.sh
```

### Compiling to bitcode

Compile source files to LLVM bitcode for `aarch64-unknown-linux-musl`. (In PowerShell, begin with
`$MUSL = rilica sysroot`, and end a line that goes on with a backtick instead of `\`.)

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

These commands need Linux or macOS. On Windows, use them in WSL:

| Build system | Commands |
|---|---|
| Makefile | `rilica make -j4` |
| Autoconf | `rilica env ./configure --host=aarch64-unknown-linux-musl`, then `rilica env make -j4` |
| CMake | `rilica env cmake -S . -B build`, then `cmake --build build` |
| Meson | `rilica env meson setup build --cross-file rilica`, then `ninja -C build` |

They build programs that `dotnet` runs, and [shared libraries that C# calls](#shared-libraries). No wrapper scripts or
configuration files are needed.

**On macOS:**

- **Build `rilica` [in the repository](../README.md#building):** the .NET tool has no package for macOS yet.
- **Install LLVM** with `brew install llvm@22`. `rilica` finds it there, and does not use Apple's clang. The scripts
  that [build the sysroot](#building-the-sysroot-in-the-repository) do not look for it: set
  `RILICA_CLANG=/opt/homebrew/opt/llvm@22/bin/clang` for them.
- **Install the command line tools of Xcode** (`xcode-select --install`), which contain `make`.
- **Use the `ar` of LLVM,** which `rilica make` and `rilica env` put into `PATH`. The `ar` and the `libtool` of macOS
  leave out objects that are not for macOS, and only warn about it. If a Makefile sets `AR` to another program, such as
  `/usr/bin/ar`, pass `AR=ar`.
- **Builds see Linux:** `uname` prints `Linux` and `aarch64` for programs that `rilica make` and `rilica env` start, and
  in a shell after `eval "$(rilica env)"`.

### The compiler

`rilica cc` is a C compiler for existing builds. It runs clang for `aarch64-unknown-linux-musl` with the musl sysroot,
and links with [`rilica ld.lld`](#rilica-ldlld):

```sh
rilica cc -O2 -c main.c util.c
rilica cc main.o util.o -o app
./app arg1 arg2
```

`-o app` writes three files, which belong together:

| File | Content |
|---|---|
| `app.dll` | The program. `dotnet app.dll` runs it on any system. |
| `app.runtimeconfig.json` | What `dotnet` needs to start it. |
| `app` | A shell script that starts `app.dll`, so that a build can run what it has linked. |

- **`-o app.dll`** writes no script, only the assembly and `app.runtimeconfig.json`.
- **`-Wl,--rilica-debug=portable`** adds `app.pdb`.

### Makefiles and `configure`

`rilica make` runs `make` with `rilica cc` as its compiler. All arguments go to `make`:

```sh
rilica make -j4
```

It passes `CC`, `CXX`, and `STRIP` on the command line of `make`, which overrides a `CC = gcc` in the Makefile. An
environment variable would not.

`rilica env` runs any command with this compiler in `CC` and `PATH`, such as a `configure` script made by Autoconf:

```sh
rilica env ./configure --host=aarch64-unknown-linux-musl
rilica env make -j4
```

- **Test programs run:** `configure` starts the programs that it compiles, and uses their results. If you also pass
  `--build=x86_64-pc-linux-gnu`, it cross-compiles and guesses these results instead.
- **Use `rilica env make` afterwards.** The Makefile already names the compiler, possibly with options that `configure`
  added and `rilica make` would replace. Plain `make` does not find tools such as `aarch64-unknown-linux-musl-ar`.
- **For a whole shell session,** run `eval "$(rilica env)"`. Without a command, `rilica env` prints the variables.
- **Installed programs need two more files.** `make install` copies `app`, but not `app.dll` and
  `app.runtimeconfig.json`. Copy them to the same directory yourself, or collect the assemblies with
  [`copyTo`](#settings-for-an-output-rilicajson).

With `rilica env --shims`, the names `gcc`, `cc`, `g++`, `c++`, and `uname` in `PATH` are Rilica's too (on macOS,
`uname` always is). Use it if a build:

- needs the options in `CC = gcc -std=gnu99`, which `rilica make` replaces together with the name, or calls `gcc`
  itself: `rilica env --shims make -j4`.
- chooses sources or options by `uname -m`, which is `aarch64` then. Many `configure` scripts without a `--host` option
  do this, such as nginx's: `rilica env --shims ./configure`. If the project has an option for this, such as
  `make ARCH=aarch64`, you do not need `--shims`.

Tools that a build compiles for the host then need the host's compiler by its path: `HOSTCC=/usr/bin/gcc`.

Both commands set these variables:

| Variable | Value |
|---|---|
| `CC`, `CXX` | The paths of the compilers for C and [C++](#c-projects) |
| `STRIP` | The path of a `strip` that leaves Rilica's files unchanged, because they have no symbols to remove, and runs the system's `strip` for other files |
| `PATH` | Starts with the directory of the compiler, and with `--shims` with that of `gcc` and the other names. `strip` is always Rilica's, for builds that do not use `STRIP` (such as FFmpeg's) and for `install -s`. On macOS, `ar`, `ranlib`, `nm`, and `uname` are [not the system's](#building-existing-c-projects) either |
| `PKG_CONFIG_LIBDIR` | The sysroot's `lib/pkgconfig`, so that `pkg-config` does not find the host's libraries. Not changed if set, and neither is `PKG_CONFIG_PATH` |
| `CMAKE_TOOLCHAIN_FILE` | The [toolchain file](#cmake-and-meson) for CMake. Not changed if set |
| `XDG_DATA_DIRS` | Starts with the directory in which Meson finds the cross file `rilica` |
| `RILICA_TOOLCHAIN` | The toolchain directory |

The compiler is a script in a [toolchain directory](design/toolchain.md#the-directory-of-a-toolchain), which `rilica`
creates:

- **Location:** `~/.local/share/rilica/toolchains/`, or `$RILICA_HOME/toolchains/`. `XDG_DATA_HOME` replaces
  `~/.local/share`. If the path contains spaces or quotes, `CC`, `CXX`, and `STRIP` are only names, with a warning,
  because Makefiles do not quote them. Such a build works only through `rilica make` and `rilica env`.
- **It stays when clang is updated**, so a configured build keeps its compiler. After an update of `rilica` that
  removes the old version, as `dotnet tool update` does, configure the build again.
- **LLVM's `ar`, `ranlib`, and `nm`** are also in it if they are installed and not older than clang (package `llvm` on
  Ubuntu and Debian). On Linux, the host's `ar` works too.

### CMake and Meson

`rilica env` gives CMake a toolchain file and Meson a cross file. They name the compilers and describe the target:

```sh
rilica env cmake -S . -B build
cmake --build build

rilica env meson setup build --cross-file rilica
ninja -C build
```

- **Versions:** CMake 3.23 or later. Older versions would find the host's libraries.
- **Only configuring needs `rilica env`.** The build directory then contains the paths of the compilers.
- **Test programs run**, both those of the configuration (`check_c_source_runs`, `cc.run`) and those of `ctest` and
  `meson test`.
- **Libraries come from the sysroot, not from the host.** CMake also searches `CMAKE_PREFIX_PATH` for libraries that you
  have built with Rilica, and Meson uses `PKG_CONFIG_PATH`.
- **Build static libraries** (CMake: `-DBUILD_SHARED_LIBS=OFF`, Meson: `-Ddefault_library=static`) if programs of the
  project use them, and [shared libraries](#shared-libraries) for C#.

### Libraries that use other libraries

Install each library in the same directory, and name this directory when you configure the next one. This builds
libarchive 3.8.1 with zlib 1.3.1 as one DLL for C#:

```sh
P="$PWD/prefix"
(cd zlib-1.3.1 && rilica env ./configure --static --prefix="$P" && rilica env make install)

rilica env cmake -S libarchive-3.8.1 -B build -DCMAKE_BUILD_TYPE=Release -DCMAKE_PREFIX_PATH="$P" -DENABLE_TEST=OFF
cmake --build build --target archive_static

rilica library build/libarchive/libarchive.a "$P/lib/libz.a" --export-pattern 'archive_*' --export setlocale \
    -o LibArchive.dll
```

- **Autoconf** needs the directory in two variables: `CPPFLAGS="-I$P/include" LDFLAGS="-L$P/lib"`.
- **Projects that use `pkg-config`**, such as those with Meson, need `PKG_CONFIG_PATH="$P/lib/pkgconfig"`.
- **`rilica library`** links several archives into one DLL ([Calling libraries from C#](#calling-libraries-from-c)).
  libarchive needs `setlocale` for [file names that are not ASCII](#text-that-is-not-ascii).

### Common changes to a build

- **Linux kernel headers** (`linux/*.h`, `asm/*.h`) are not in the sysroot. On Ubuntu and Debian, install the package
  `linux-libc-dev-arm64-cross` and add `-idirafter /usr/aarch64-linux-gnu/include` to `CFLAGS`, which searches that
  directory after the sysroot.

  ```sh
  rilica env ./configure --host=aarch64-unknown-linux-musl CFLAGS="-O2 -idirafter /usr/aarch64-linux-gnu/include"
  ```

- **Servers that `fork`:** `fork` is not supported and returns an error (`ENOSYS`). Run a server in the foreground and
  in one process. For nginx, that is `-g 'daemon off; master_process off;'`.
- **Other calls to `fork` and `vfork`** fail too, such as those of `find -exec` in BusyBox. The linker warns about each
  one, but some builds hide its output: BusyBox's build writes it to `busybox_unstripped.out`.
- **Programs that choose their command by the name of a link**, like BusyBox, need the command as an argument
  (`./busybox ls`), because `argv[0]` is the path of the `.dll`.

### C++ projects

`rilica c++` compiles C++ like `rilica cc` compiles C:

```sh
rilica c++ -std=c++20 -O2 main.cc -o app
```

The C++ standard library is LLVM's libc++ in the sysroot:

- **The .NET tool contains libc++ 20** for all supported versions of clang.
- **In the repository,** `eng/libcxx/build.sh` builds it into the sysroot. Without it, only code without its headers
  compiles. `#include <string>` ends in an error that says so, and `configure` scripts and CMake projects that look for
  a C++ compiler still find one.

### Shared libraries

With `-shared`, `rilica cc` makes a .NET class library, so the Makefile of a C library also builds it for C#. For zlib
1.3.1:

```sh
rilica env ./configure
rilica env make libz.so.1.3.1
```

This writes the same assembly twice: `libz.so.1.3.1`, which the Makefile expects, and `libz.dll`, which a C# project can
reference. The `.dll` needs no other files of Rilica. C# calls its functions as `libz.Exports.compress2(...)`
([Calling libraries from C#](#calling-libraries-from-c)).

- **Public functions** are those that a shared library would export: all that are not `static`, hidden
  (`-fvisibility=hidden`), or `local` in the version script (`--version-script`). Functions of an archive (`.a`) are
  public only if it is linked with `--whole-archive`. Functions in assembly files (`.S`) and names that C# cannot write
  are left out. To choose them yourself, use [`--rilica-export`](#rilica-ldlld).
- **Types:** name the library's headers to get the types and structures of C in the assembly, too
  ([Types from C headers](#types-from-c-headers)). Without them, pointers are `void*`.
- **Projects that use Autoconf need `--host`**, unlike zlib, whose `configure` is its own:
  `rilica env ./configure --host=aarch64-unknown-linux-musl`. Without it, `configure` takes the host's processor for the
  target. Libtool writes the `.dll` to `.libs` in the directory of the library.
- **Programs cannot link against it.** They need the static library (`libz.a`), so build only the library, as above, or
  configure the project without shared libraries. With libtool:
  - For the library, build only its directory (`rilica env make -C lib`).
  - For the programs, pass `--disable-shared` to `configure`.
- **All functions that it uses must be linked into it**, except those of the C library, which is included. An undefined
  function is an error, so a plugin cannot call functions of the program that loads it.
- **`make install` does not copy the `.dll`.** Copy it yourself, or with
  [`copyTo`](#settings-for-an-output-rilicajson).
- **A program and a library with the same name** (`foo` and `foo.so`) both need `foo.dll`. The program gets it, and the
  library is only in `foo.so`. `-Wl,--rilica-assembly-name=NAME` gives the library another name.

### Settings for an output (`rilica.json`)

A build needs no settings. To give one output another name, fewer public functions, the types of its headers, or a copy
outside the build directory without changing the Makefile, write a `rilica.json` in the project's directory:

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

The names in `targets` are the paths of the outputs (the files after `-o`, not the `.dll`), relative to `rilica.json`.
If `make -C src` links with `-o app`, the name is `src/app`. With libtool, it is `lib/.libs/libexpat.so.1.10.2`. A name
that matches no output has no effect. `RILICA_VERBOSE=1` shows whether an output has settings.

All paths in the file are relative to `rilica.json`.

| Item | Effect |
|---|---|
| `copyTo` | After the link, copy the assembly to this path, which ends in `.dll` |
| `assemblyName` | As `--rilica-assembly-name` of [`rilica ld.lld`](#rilica-ldlld). Only for libraries |
| `exports` | As `--rilica-export`, a list. Only for libraries |
| `headers` | Give the public functions the [types of these headers](#types-from-c-headers), a list. Only for libraries |
| `headerFlags` | Options for the clang that reads the headers, a list: `["-DNAME", "-Iinclude"]`. Only for libraries |
| `types` | A [type description](#rilica-types) to use instead of `headers`. Only for libraries |
| `untyped` | With `headers` or `types`: functions that keep the types of the program, and structures that get no fields, a list. Only for libraries |
| `namespace` | As `--rilica-namespace` |
| `lto` | `true` or `false`. As `--rilica-lto` |
| `debug` | `"embedded"` (or `true`), `"portable"`, or `"none"` (or `false`). As `--rilica-debug`. Also needs `-g` in `CFLAGS` |

- **`copyTo`** creates the directory. An existing file is overwritten. For a program, `.runtimeconfig.json` is copied
  too, so that `dotnet dist/app.dll` works, and with portable debug information the `.pdb`. For a library, the file name
  must be that of the assembly (`ZLib.dll` for `ZLib`), and `ZLib.types.json` is copied too if there are `headers`.
- **`defaults`** applies to all outputs, including the test programs of `configure`. It can contain `namespace`, `lto`,
  and `debug`.
- **Precedence:** options on the command line (`-Wl,--rilica-...`), then `targets`, then `defaults`. If the command line
  contains `--rilica-header` or `--rilica-types`, `headers`, `headerFlags`, and `types` have no effect.
- **Which file:** the nearest `rilica.json` in the directory where the linker runs or in one above it, or the file that
  `RILICA_SETTINGS` names. `RILICA_SETTINGS` should be an absolute path, because `make -C` changes the directory.
- **Only links by `rilica cc` and `rilica ld.lld` read it**, not `rilica compile`, `rilica ld`, or `rilica library`.
- **Changes need a new link.** `make` does not know this file, so delete the output first.
- **Comments and trailing commas are allowed.** An unknown item is an error.

### How options are handled

All options go to clang unchanged, except these:

| Option | Effect |
|---|---|
| `-flto=thin`, `-flto=auto`, `-flto=jobserver` | Compiled as `-flto=full` |
| `-no-pie` | Ignored: an assembly is the same with and without it |
| `-fno-lto`, `-ffat-lto-objects` | Ignored with a warning: objects compiled from C are always LLVM bitcode |
| `--target=...`, `-mbig-endian`, `-EB` | An error, except `--target` for AArch64 Linux with musl |
| `-fuse-ld=...`, `--ld-path=...` | Ignored |
| `--sysroot=DIR` | Used instead of [the default sysroot](#where-the-sysroot-is-found). Ignored if `DIR` is empty |
| `-print-prog-name=ld` | Prints the path of Rilica's linker |

- **Host directories are kept out.** clang sees neither its configuration files nor variables such as `CPATH`,
  `C_INCLUDE_PATH`, and `LIBRARY_PATH`. Name directories for the target with `-I` and `-L`.
- **Objects compiled from C are not ELF files.** GNU `nm` and `objdump` cannot read them. Use LLVM's tools.
- **Not supported:** programs that link against a `.so`, and builds on Windows.

### Environment variables

| Variable | Effect |
|---|---|
| `RILICA_CLANG` | The clang to use, as a name or a path. Default: `clang`, then `clang-22` to `clang-18`, and on macOS then Homebrew's `llvm@22` to `llvm@18` |
| `RILICA_MUSL_SYSROOT` | The [sysroot](#where-the-sysroot-is-found) |
| `RILICA_HOME` | Where compilers for builds are created |
| `RILICA_MAKE` | The `make` that `rilica make` runs |
| `RILICA_SETTINGS` | The file to use instead of [`rilica.json`](#settings-for-an-output-rilicajson) |
| `RILICA_VERBOSE=1` | Print the commands that run, ignored linker arguments, and progress logs |
| `RILICA_LOG=FILE` | Append all of this and warnings to a file instead, also without `RILICA_VERBOSE`. Errors go to the file and to standard error. Useful if a `configure` script takes such a message for a failure |
| `DOTNET_ROOT` | The .NET directory for the scripts that start programs, if `dotnet` is not on `PATH` |

## Standalone executables (`--executable`)

Link a program with `main`, `crt1.o`, and `libc.a`:

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o app.dll
dotnet app.dll arg1 arg2
```

- Writes `app.dll` and `app.runtimeconfig.json`. The program needs no other files of Rilica.
- For Arm64 Linux, `app.dll` also contains a class that
  [runs the program inside a .NET application](#executables-in-an-application).
- Uses `--address-model host` by default on Arm64 Linux (pass `--address-model isolated` for isolated linear memory).
- Runs on Linux, Windows, and macOS using the host process's arguments, environment, standard streams, files, and exit
  code. On Windows, paths such as `C:\data` in arguments and environment variables are translated, `HOME`, `USER`, and
  `LOGNAME` have defaults ([Windows paths and console](design/linux-syscalls.md#windows-paths-and-console)), and the
  program finds [some files that Windows does not have](design/linux-syscalls.md#files-that-linux-programs-expect), such
  as `/etc/passwd` and `/etc/localtime`.
- Runs the program's signal handlers for signals sent to the process (Ctrl+C, `SIGTERM`, `SIGHUP`, `SIGCHLD`, ...);
  without a handler they have their usual effect. See
  [Signals of other processes](design/linux-syscalls.md#signals-of-other-processes) for differences from native behavior.

### Publishing with the .NET SDK

`eng/executable/Executable.csproj`, which is not in the .NET tool, turns the assembly into a native executable. Run it
in a clone of the repository. With Native AOT, the executable needs no .NET runtime:

```sh
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=app.dll -o out -p:PublishAot=true
out/app arg1 arg2
```

- **Other publish modes** (framework-dependent, self-contained, single-file, ReadyToRun) work too.
  [Files that the system starts](design/compiler-packaging.md#files-that-the-system-starts) compares their size, startup
  time, and requirements.
- **Other platforms:** pass `-r RID` (`win-x64`, `osx-arm64`). Native AOT must run on the target OS.
- **Options for Native AOT:** see [Performance options](#performance-options).
- **On Windows**, Native AOT requires Visual Studio's C++ tools. If linking exits with code 123 (MSB3073), add
  `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` to `PATH`, so that `vswhere.exe` is found.
- **On macOS**, the SDK signs the binary for the local machine only. To distribute it,
  [sign it with a Developer ID and notarize it](https://learn.microsoft.com/dotnet/core/deploying/macos).

### Custom entry point (`--main`)

`--main TYPE,ASSEMBLY` replaces `--executable` and calls `TYPE.Run` instead of the built-in start code, for example to
restrict the files that the program sees:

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

The assembly of `TYPE` is merged into the output. This is the signature of `Run` for host-addressed programs.
[A program that starts by itself](design/compiler-packaging.md#a-program-that-starts-by-itself) lists the ones for
isolated linear memory and WASI.

## Rust programs

`rilica cargo` runs Cargo so that it builds crates to .NET assemblies. It needs Linux or macOS, clang 18 to 22, a C
compiler for the host (`cc`, which links build scripts), and, installed with [rustup](https://rustup.rs), Rust 1.98 or
older with the sources of its standard library:

```sh
# Rust 1.98 is the newest version whose LLVM is not newer than Rilica's
rustup toolchain install 1.98.0 --component rust-src

# In the crate's directory
rilica cargo +1.98.0 run --release -- arg1 arg2
rilica cargo +1.98.0 test
```

All arguments go to Cargo. Neither the crate nor `.cargo/config.toml` needs a change. `+1.98.0` selects the version of
Rust, as it does for Cargo with rustup; `export RUSTUP_TOOLCHAIN=1.98.0` does the same for a whole shell session.

- **Output:** for a program `my-tool`, `target/aarch64-unknown-linux-musl/release` contains the assembly `MyTool.dll`,
  `MyTool.runtimeconfig.json`, and the shell script `my-tool`, which starts the assembly. The assembly runs on every OS
  like any other `--executable` assembly.
- **The script needs the other two files beside it.** `rilica cargo install` copies only the script. With
  `build.build-dir` in Cargo's configuration, the two files are in that directory, so `rilica cargo run` fails.
- **In a .NET application:** reference `MyTool.dll` and call `await MyTool.RunAsync(["--version"])`
  ([details](#executables-in-an-application)).
- **`MyTool.dll` is the program that Cargo linked last.** If you switch back to settings that Cargo has built before,
  such as features, it does not link again, and only the script changes. `touch src/main.rs` before the build makes it
  link.
- **Crates with C and C++** work without further settings if their build scripts use the crates `cc` or `cmake`. C for
  the build scripts themselves is compiled by the host's compiler.
- **Flags for rustc** in `RUSTFLAGS` or in `.cargo/config.toml` stay in effect. As always in Cargo, `RUSTFLAGS` replaces
  those of `.cargo/config.toml`.
- **[Options of the linker](#rilica-ldlld)** are passed on by rustc. For example,
  `RUSTFLAGS="-Clink-arg=-Wl,--rilica-namespace=Tools"` puts the class into a namespace.
- **Source lines in stack traces:** set `debug = 1` in the Cargo profile, and pass `--rilica-debug` in the same way
  (`RUSTFLAGS="-Clink-arg=-Wl,--rilica-debug"`).
- **Whole-program optimization:** set `lto = "fat"` in the Cargo profile, which makes quiche's assembly 30% smaller.
  `--rilica-lto` has no effect on crates, because they are archive members.
- **Without optimization** (`opt-level = 0`), only the `dev` profile and those that inherit from it (`test`) work,
  because `rilica cargo` optimizes the standard library for them. Cargo does not pass this setting on to commands that
  are installed separately, such as `cargo nextest`, which need an optimized profile (`--release`).

To call a Rust library from C#, set `crate-type = ["staticlib"]` under `[lib]` in `Cargo.toml`, and make a class library
from the result ([`rilica library`](#rilica-library)). For a crate `calc` whose functions begin with `calc_`:

```sh
rilica cargo +1.98.0 build --release
rilica library target/aarch64-unknown-linux-musl/release/libcalc.a --export-pattern 'calc_*' -o Calc.dll
```

In this assembly, pointers are `void*`, and `u32` and `u8` are `int`, as for any library
[without its headers](#types-of-exported-functions). [cbindgen](https://github.com/mozilla/cbindgen) writes a C header
from the source. With it, the functions have [the types of the header](#types-from-c-headers) (`uint`, `byte`),
including structures and enumerations with `#[repr(C)]`:

```sh
cargo install cbindgen
cbindgen --lang c -o calc.h .
rilica library target/aarch64-unknown-linux-musl/release/libcalc.a --header calc.h -o Calc.dll
```

Exported functions must catch their panics (`catch_unwind`): a panic that leaves one aborts, and C# receives a
`LinuxExitException` with exit code 134.

See [design/toolchain.md](design/toolchain.md#rilica-cargo) for what Cargo is told, and
[support-status.md](support-status.md#c-c-and-rust) for what is missing.

## In-process hosted programs (`--hosted`)

`--hosted NAMESPACE.CLASS` wraps an Arm64 Linux program with `main` as a static C# class that runs inside your .NET
process without spawning a subprocess. Multiple runs can execute concurrently, each with its own data, descriptors, and
threads.

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.App -o Tools.App.dll
```

Reference `Tools.App.dll` and the package `Rilica.LinuxSyscalls` from your .NET project:

```sh
dotnet add package Rilica.LinuxSyscalls --prerelease
```

```xml
<ItemGroup>
  <Reference Include="path/to/Tools.App.dll" />
</ItemGroup>
```

- **Version:** the command adds the newest version. Use the version of the `rilica` that compiled the program
  (`rilica --version`, without the part after `+`) or a newer one. A newer one may need the program to be compiled
  again. To add a certain version, replace `--prerelease` with `--version 0.1.0-preview.1`.
- **Without NuGet:** `--hosted` also copies `Rilica.LinuxSyscalls.dll` and `Rilica.Runtime.dll` to the directory of
  `Tools.App.dll`. Reference the former instead of the package.
- **To distribute the program as a NuGet package,** depend on `Rilica.LinuxSyscalls` and do not add its DLL. If several
  packages each contain a copy, the build of an application takes one of them without a warning, and that can be the
  older one. Add the license notices of [what the assembly contains](../README.md#license).

**A program with a Makefile or `configure`** already has such a class when you
[build it](#building-existing-c-projects), so you can [use it as it is](#executables-in-an-application). Only to choose
the name of the class, link its objects and its own archives again with `--hosted`: they are the files on the link
command that `make` prints (with `V=1` if it prints only `CCLD`). For GNU sed:

```sh
rilica env ./configure --host=aarch64-unknown-linux-musl
rilica env make -j4
MUSL="$(rilica sysroot)"
rilica compile sed/*.o lib/libsed.a "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --hosted Tools.Sed -o Tools.Sed.dll
```

> **Safety:** Hosted programs always use `--address-model host`. A memory fault or unbounded recursion in the compiled
> program affects the host process just as in native code.

### Executables in an application

An Arm64 Linux program compiled with `--executable`, or built with `rilica make`, `rilica env`, `rilica cc`, or
`rilica cargo`, contains the class too. The same assembly starts by itself and runs inside an application:

```sh
rilica compile app.bc "$MUSL/lib/crt1.o" "$MUSL/lib/libc.a" --executable -o Tools.App.dll
dotnet Tools.App.dll arg1 arg2
```

- **The class has the name of the assembly in PascalCase:** `Tools.App` for `Tools.App.dll`, and, without a namespace,
  `App` for `app.dll` and `MyTool` for `my-tool.dll`. Dots separate namespaces if C# allows the name with them.
  Otherwise, they separate words, as all other characters do that are neither letters nor digits (`Tools.App-2` →
  `ToolsApp2`). A `_` separates two numbers (`lua5.4` → `Lua5_4`) and precedes a digit at the start (`7z` → `_7z`).
  `--namespace Tools` puts the class of `app.dll` in a namespace (`Tools.App`), and `--hosted Tools.App` sets its whole
  name.
- **Names to avoid:**
  - The class of `file.dll` or `console.dll` hides .NET's `File` or `Console` in the application, and the application's
    own `Program` hides the class of `program.dll`. Choose another name with `--hosted`, or a namespace.
  - An assembly with the name of one of .NET's, such as `system.dll` or `netstandard.dll`, may not start, because .NET
    can load its own instead.
  - The application's assembly needs another name than the program's: in a project `MyTool` that references
    `MyTool.dll`, set another `AssemblyName`. Otherwise, it compiles, but ends with a `TypeLoadException`.
- **In a build**, the name is the one that the program was linked as, also if the Makefile renames the file afterwards.
  With `rilica cargo`, it is the name of the program in Cargo. `-Wl,--rilica-namespace=Tools` sets the namespace.
- **To run it in an application**, reference it and the package `Rilica.LinuxSyscalls`, as for
  [`--hosted`](#in-process-hosted-programs---hosted). The DLLs of the package are the same for all programs. Without
  NuGet, take those of any program that the same version of Rilica has compiled with `--hosted`.
- **To start it**, only `Tools.App.dll` and `Tools.App.runtimeconfig.json` are needed. The assembly contains compressed
  copies of the two DLLs ([how it works and what it
  costs](design/compiler-packaging.md#one-assembly-for-both-uses)). If the DLLs are beside it, they are used instead.
  They must not be older than the copies, or the program can end with a `MissingMethodException`.
- **Assemblies of `--import`** are also included, so `--reference` must name their files, and those of the assemblies
  that they use. An application must reference these assemblies too.
- **Native AOT and trimming:** an application that uses the class can be published in this way; the compressed copies
  are left out. The program itself [can be published](#publishing-with-the-net-sdk) too.

`--static-link` leaves the class out. The assembly then contains the used parts of `Rilica.LinuxSyscalls` instead of the
compressed copies, and exposes only `Exports`. With `dotnet`, it starts sooner (by about 10 ms on Linux and 25 ms on
Windows), and a few programs run faster (QuickJS by 6%). With the two DLLs beside the default form, the difference in
start time is 1 to 3 ms. With Native AOT, there is no difference.

Options that the class does not support have the same effect as `--static-link`: `--main`, `--address-model isolated`,
`--state static`, `--callback-slots`, `--public-type`, `--export`, and an `--import` for the module `env`. WebAssembly
programs never have the class.

A program linked by a build has the class. To leave it out, link the program again: with `RILICA_VERBOSE=1`, the
build prints the `rilica compile` command that does the same, and you add `--static-link` to it. The command needs the
object files of the build. If one command compiles and links (`rilica cc a.c -o a`), they are temporary, so compile with
`-c` first.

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
| `EnvironmentVariables` | `IDictionary<string, string>` | Host process copy (on Windows, `HOME` defaults to `USERPROFILE`, and `USER` and `LOGNAME` to `USERNAME`) | Per-run environment variables; mutating it affects only this run. If the host may run with `LC_ALL=C`, set `LC_ALL` to `C.UTF-8` for programs that process UTF-8 text. |
| `WorkingDirectory` | `string?` | `null` | Initial working directory; `null` inherits the host process's current directory, or is `/` if `Mounts` has an entry for `/`. Throws `DirectoryNotFoundException` if missing. With `Mounts`, a path that starts with `/` is one of the program's. |
| `Mounts` | `IDictionary<string, ProgramFileSystem>` | Empty | File systems by the path at which the program finds them (see [File systems](#file-systems-mounts)). |
| `StandardInput` | `Stream` | `Stream.Null` | Async-read input stream; never closed by Rilica. |
| `StandardOutput` | `Stream?` | `null` | Async-written stdout stream; `null` uses the host process's stdout. Never closed by Rilica. |
| `StandardError` | `Stream?` | `null` | Async-written stderr stream (may be the same instance as `StandardOutput`); `null` uses the host process's stderr. |
| `HasNetwork` | `bool` | `true` | Allows outbound OS network connections. |
| `Network` | `ProgramNetwork?` | `null` | Private in-process TCP loopback network (see below); `null` uses the OS network directly. |
| `StartsProcesses` | `bool` | `false` | Allows `posix_spawn`/`system`/`popen` to launch OS child processes (non-Windows). [Programs as files](#programs-as-files) do not need it. |
| `StopSignal` | `ProgramSignal` | `ProgramSignal.Terminate` | Signal sent first by `RunningProgram.StopAsync()` / cancellation. |
| `StopTimeout` | `TimeSpan` | `10s` | Grace period after `StopSignal` before escalating to `ProgramSignal.Kill` (`Timeout.InfiniteTimeSpan` waits indefinitely). |
| `Log` | `Action<string>?` | `null` | Receiver for unsupported-syscall warnings (once per syscall) and failures of [started programs](#programs-as-files) and of [custom file systems](#custom-file-systems); `null` writes to host stderr. |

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

### File systems (`Mounts`)

By default, a hosted program uses the files of the OS. `ProgramOptions.Mounts` places other file systems at paths of your
choice. Paths outside of them still lead to the files of the OS:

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

| Type | Content |
|---|---|
| `MemoryFileSystem()` | Files in memory, empty at first. They exist until nothing refers to the object. |
| `DirectoryFileSystem(string directory, bool isReadOnly = false)` | An existing directory of the OS. With `isReadOnly`, changes fail (`EROFS`). |
| `OverlayFileSystem(ProgramFileSystem upper, params ReadOnlySpan<ProgramFileSystem> lowers)` | Several file systems combined into one. All changes are kept in `upper` (see [Overlays](#overlays)). |
| A class derived from `CustomFileSystem` | Files that your own code provides, such as those in a ZIP archive or a database (see [Custom file systems](#custom-file-systems)). |

- **Where to mount:** The path must start with `/`. The directory does not have to exist, and missing parent directories
  appear as empty, read-only directories. A mount hides what the OS has at that path. An invalid path, a second mount at
  the same place, or a path at or below a file throws `ArgumentException`.
- **Replacing all files:** A mount at `/` hides all files of the OS. The program then finds only the mounts,
  `/proc/self/fd`, and these entries of `/dev`, as far as the OS has them (macOS has no `full`, and Windows no `ptmx` or
  `pts`): `null`, `zero`, `full`, `random`, `urandom`, `tty`, `ptmx`, `pts`, `fd`, `stdin`, `stdout`, `stderr`, and an
  empty `shm`. It starts in `/` unless `WorkingDirectory` is set.
- **Sharing:** Several programs can use the same file system, at the same time and at different paths.
- **Access from the application:** All types have `OpenRead`, `Open`, `ReadAllBytes`, `WriteAllBytes`, `FileExists`,
  `DirectoryExists`, `CreateDirectory`, `Delete`, and `EnumerateFiles`. Their paths start at the root of the file
  system: `/work/out.mp3` of the program above is `/out.mp3` of `work`. You can call them while programs run. `Delete`
  removes a file or an empty directory. Changes to a read-only file system throw `UnauthorizedAccessException`. Links
  are followed inside the file system, so a link to `/work/a` that a program made leads nowhere here.
- **Memory:** A `MemoryFileSystem` has no size limit, so a program can use up your application's memory.
- **Not a sandbox:** Mounts select what a program finds by a path. A hosted program still runs with the rights of your
  process ([limitations](design/linux-syscalls.md#a-program-inside-of-an-application)).
- **OS child processes** (`StartsProcesses`) do not see mounts. With a mount at `/`, a program cannot start any
  (`EACCES`). [Programs as files](#programs-as-files) see the mounts.

See [design/linux-syscalls.md](design/linux-syscalls.md#file-systems-that-an-application-provides) for details and
constraints.

#### Overlays

An `OverlayFileSystem` shows a program the files of several layers and leaves all layers but the upper one unchanged. In
this example, the program can change files below `/srv/site`, but the changes exist only in `changes`:

```csharp
var changes = new MemoryFileSystem();
var site = new OverlayFileSystem(changes, new DirectoryFileSystem("/srv/site"));
await Tools.Generator.RunAsync(new ProgramOptions { WorkingDirectory = "/site", Mounts = { ["/site"] = site } });

foreach (string path in changes.EnumerateFiles(recursive: true))
{
    Console.WriteLine(path); // Such as "/index.html", or the mark "/.wh.old.html" of a deleted "/old.html"
}
```

- **Layers:** `upper` covers the first lower layer, which covers the second, and so on. Directories with the same path
  are merged. A lower layer can be an overlay itself; `upper` cannot. The same object as two layers throws
  `ArgumentException`.
- **Changes:** Before a program changes a file of a lower layer, its mode, or its times, or opens it for writing, the
  overlay copies the whole file to `upper`.
- **Deletions:** When a file or directory `name` of a lower layer is deleted or renamed, `upper` gets an empty file
  `.wh.name`, as in the layers of container images. This mark can stay when the program creates `name` again, so `name`
  is deleted only if `upper` has `.wh.name` but not `name`. Programs do not see marks and cannot create files with such
  names (`EPERM`).
- **Keeping changes:** Use a `DirectoryFileSystem` as `upper` to keep the changes on disk. A new overlay with the same
  layers continues from there.
- **Read-only:** If `upper` is read-only, so is the overlay.
- **Changing layers directly:** Do not change a layer while a program uses the overlay. Between runs you can.
- **Renaming directories:** Renaming a directory that exists in a lower layer fails with `EXDEV`, as with `overlayfs` on
  Linux. Commands such as `mv` then copy it.

#### Programs as files

`MemoryFileSystem.AddProgram` makes a hosted program an executable file. Other hosted programs start it by its path with
`posix_spawn`, `system`, or `popen`, or replace themselves with it (`execve`). It runs inside your application, so it
needs neither an OS process nor `StartsProcesses`, and it works on Windows too:

```csharp
var bin = new MemoryFileSystem();
bin.AddProgram("/ls", Tools.Ls.Program);
bin.AddProgram("/gzip", Tools.Gzip.Program);

// Can start /bin/ls and /bin/gzip
await Tools.Backup.RunAsync(new ProgramOptions { Mounts = { ["/bin"] = bin } });
```

- **Mount point:** The mount hides the directory of the OS. Where `/bin` is a link to `/usr/bin`, as on Ubuntu, a mount
  at `/bin` hides all of `/usr/bin`. If the program also starts programs of the OS, use another mount point, such as
  `/tools`, and add it to `PATH`.
- **Path:** `AddProgram` creates missing parent directories. It throws `IOException` if the path exists. You can
  register a program at several paths. `Delete` removes it, and runs that have started continue. Programs can rename or
  delete the file, but not write to it (`ETXTBSY`).
- **What a started program gets:** the mounts, network, streams, and user of the program that starts it, the same
  permissions (`HasNetwork`, `StartsProcesses`), and the arguments, environment, working directory, and descriptors that
  a child process gets on Linux.
- **Child process:** For the programs, a started program is an ordinary child. It has its own process ID, `waitpid`
  returns its exit code, `kill` reaches it, and its end sends `SIGCHLD`.
- **Overlays:** Programs in a layer of an `OverlayFileSystem` can be started too, for example to add `/bin/ls` to a
  directory of the OS.
- **Shells:** `system` and `popen` run `/bin/sh -c COMMAND`, so a program must exist there. No existing shell is known
  to work for this: `dash`, for example, starts each command with `fork`, which
  [is not supported](design/linux-syscalls.md#other-programs), and can run only its built-in commands. For simple
  commands, a small program of your own that starts them with `posix_spawn` is enough.
- **Scripts:** A file that starts with `#!`, including a file of the OS, can be started if its interpreter is a
  registered program. In memory and in overlays, other interpreters do not work (`EACCES`).
- **End:** When the program that your application started ends, all programs started from it are killed. `Completion`
  waits for them. A program in an endless loop without system calls cannot be killed, so `Completion` then never
  completes.
- **Failures:** If a started program fails, such as by a null access, it ends as if by a signal (`SIGSEGV`), and `Log`
  gets the exception. Your application does not get a `ProgramFailedException` for it.
- **Replacing a program (`execve`):** Launchers such as `env` and `nice` need this. The new program continues with the
  same process ID, descriptors, and child processes. If the program that your application started calls `execve`, its
  `RunningProgram` stays valid, and `Completion` returns the exit code of the new program. If the new program fails, the
  `ProgramFailedException` has its name. Only registered programs, and scripts for them, can replace a program. For
  programs of the OS, `execve` fails with `EACCES`, and `Log` gets a message.
- **Not supported:** stopping a started program with `SIGSTOP`.

See [design/linux-syscalls.md](design/linux-syscalls.md#programs-as-files) for details.

#### Custom file systems

Derive a class from `CustomFileSystem` to provide files from another source, such as an archive, a database, or a
service. Three methods are enough for files that programs only read. This class shows the files in a ZIP archive:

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

            // Many archives do not list their directories.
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
        // Threads cannot share a ZipArchive, so each file opens its own. The copy in memory can seek.
        using var archive = ZipFile.OpenRead(_path);
        using var entry = archive.GetEntry(path[1..])!.Open();
        var contents = new MemoryStream();
        entry.CopyTo(contents);
        contents.Position = 0;
        return contents;
    }
}
```

Mount it like any other file system. With an overlay, programs can also change the files, and the archive stays as it
is:

```csharp
var archive = new ZipFileSystem("/srv/site.zip");
var site = new OverlayFileSystem(new MemoryFileSystem(), archive);
await Tools.Generator.RunAsync(new ProgramOptions { Mounts = { ["/archive"] = archive, ["/site"] = site } });
```

| Method | Description |
|---|---|
| `GetInfo(string path)` | Information about a file or directory (`ProgramFileInfo`), or `null` if it does not exist. |
| `GetNames(string path)` | Names in a directory. |
| `OpenFile(string path, FileAccess access)` | Opens an existing file as a `Stream`. The host closes the stream when the program closes the file. |
| `CreateFile(string path, FileAccess access, UnixFileMode mode)` | Creates a file, or empties an existing one, and opens it. |
| `MakeDirectory(string path, UnixFileMode mode)` | Creates a directory. |
| `Remove(string path)` | Deletes a file or an empty directory. |
| `Move(string from, string to)` | Renames a file or directory. Replaces a file or an empty directory at the new path. |
| `SetMode(string path, UnixFileMode mode)`, `SetLastWriteTime(string path, DateTimeOffset time)` | Change the information that `GetInfo` returns. |

- **`ProgramFileInfo`** has `IsDirectory`, `Length`, `LastWriteTime` (default: 1970), `Mode` (default: `0755` for
  directories, `0644` for files), and `LinkTarget` for a symbolic link. Always set `Length` for files. A link target
  that starts with `/` is a path of the program, not of this file system, and can lead to files of the OS.
- **Files that programs write:** Pass `isReadOnly: false` to the constructor of the base class and override the methods
  from `CreateFile` on as needed. By default, `CreateFile`, `MakeDirectory`, and `Remove` fail with `EPERM`, `Move`
  fails with `EXDEV` (commands such as `mv` then copy the file), and `SetMode` and `SetLastWriteTime` do nothing.
  With `isReadOnly: false`, `OpenFile` is also called for writing. Its stream should support `SetLength` (`ftruncate`)
  and must store its content at the latest when it is closed. If that fails, throw an `IOException`, so that `close`
  returns the error.
- **Paths** start at the root of the file system and are normalized (`/a/b.txt`, without `.` or `..`). `GetInfo` is not
  called for the root, which always exists. Names come from the program and can contain any character except `/` and
  NUL. If you map them to paths of the OS, check them first: on Windows, for example, a name can contain `\` or `:`.
- **Performance:** The host does not cache anything. It calls `GetInfo` for each directory in a path, on every access.
  Keep this information in memory if the source is slow.
- **Streams:** If a stream can seek, programs can read and write at any position. Otherwise, they can only read or
  write from start to end, or map a file that is open only for reading before they read it. Other accesses fail with
  `ESPIPE`. A stream must stay usable after its file has been removed, moved, or replaced, as on Linux.
- **Several streams of a file:** A file can be open several times at once, each time with its own stream. What is
  written to one must be visible in the others at once, so storing the content only when a stream is closed is not
  enough then. If you use a `FileStream`, open it with `FileShare.ReadWrite | FileShare.Delete` and `bufferSize: 0`.
- **Threads:** Methods are called on the threads of the programs, several at once. Only `CreateFile`, `MakeDirectory`,
  `Remove`, and `Move` are called one at a time. Do not wait in them for a program that uses the same file system, which
  causes a deadlock. The host uses each stream from one thread at a time. A program that is stopped waits until a
  running method returns, so use timeouts.
- **Errors:** The program gets `ENOENT` for a `FileNotFoundException` or `DirectoryNotFoundException`, `EACCES` for an
  `UnauthorizedAccessException`, `EPERM` for a `NotSupportedException` (`EXDEV` from `Move`), and `EIO` for an
  `InvalidDataException` or another `IOException`. `ProgramOptions.Log` gets the exception for `EIO`. An `IOException`
  caused by the OS keeps its error, such as `ENOSPC`.
- **Other exceptions** end the program with a `ProgramFailedException`. Catch those of a database or network client,
  such as `DbException`, `HttpRequestException`, and `TimeoutException`, and throw an `IOException` instead.
- **Not supported:** creating links (`GetInfo` can return existing symbolic links), `mmap` with `MAP_SHARED` of a file
  that is open for writing (`ENODEV`), and passing such a file to an OS child process (it is closed there). Programs
  that need this can use the files through an overlay with a `MemoryFileSystem` on top.

See [design/linux-syscalls.md](design/linux-syscalls.md#custom-file-systems) for details.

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

`rilica library` turns a C library (`.a` archives or objects) into one DLL. Its header says which functions become
public and which types they have, or you name the functions yourself:

```sh
clang --target=aarch64-unknown-linux-musl --sysroot="$(rilica sysroot)" -flto=full -O2 -g -c compress.c

rilica library compress.o --header compress.h -o Library.dll   # the functions of the header, with its types
rilica library compress.o --export compress -o Library.dll     # or only the named functions, without C types
rilica library compress.o --list                               # the functions that can be named
```

It links `crt1-reactor.o` and `libc.a` from the [sysroot](#where-the-sysroot-is-found) and sets the options for a
library that C# calls. `-flto=full` makes clang write LLVM bitcode; `--list` does not show functions of machine code.
With `-g`, the structures of the header are [compared](#types-from-c-headers) with those of the library.
See [`rilica library`](#rilica-library) for all options. Pass `-v` to see the equivalent `rilica compile` command, with
the paths of the two DLLs for `--reference`. You need it for other languages and options:

```sh
rilica compile lib.bc "$MUSL/lib/crt1-reactor.o" "$MUSL/lib/libc.a" \
    --export compress --address-model host \
    --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls \
    --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls \
    --reference Rilica.LinuxSyscalls.dll --static-link -o Library.dll
```

Exports appear as static methods on `Library.Exports` and take pointers directly, so buffers are not copied. The project
needs a reference to the `.dll` and `AllowUnsafeBlocks`:

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
</PropertyGroup>
<ItemGroup>
  <Reference Include="path/to/Library.dll" />
</ItemGroup>
```

For `size_t compress(void *to, size_t to_size, const void *from, size_t from_size);` and the DLL made with `--header`:

```csharp
static unsafe int Compress(ReadOnlySpan<byte> input, Span<byte> output)
{
    fixed (byte* from = input, to = output)
    {
        return (int)Library.Exports.compress(to, (ulong)output.Length, from, (ulong)input.Length);
    }
}
```

- **Types:** with `--header`, the functions have the [types of C](#types-from-c-headers): `size_t` is `ulong`. Without
  it, they have [these](#types-of-exported-functions): `size_t` is `long`, and the lengths above need no cast.
- **Text:** a library that converts UTF-8 needs [`setlocale`](#text-that-is-not-ascii).
- **Initialization:** `--start` makes the first call run `_initialize` automatically.
- **The first calls are slow under the JIT,** because .NET compiles the code that they use. For Zstandard on an Intel
  Xeon, the library's start takes 21 ms, the first compression 28 ms, and the first decompression 11 ms. Publishing the
  application with [ReadyToRun](https://learn.microsoft.com/dotnet/core/deploying/ready-to-run)
  (`-p:PublishReadyToRun=true -r RID`) compiles most of it in advance, and reduces these times to 8, 1, and 0.3 ms. With
  .NET 10, functions that use 128-bit integers, `long double` (such as musl's `printf`), or 256-bit vectors are still
  left to the JIT. Native AOT compiles everything in advance.
- **Freestanding libraries** (no libc): `rilica compile sum.bc --export sum --address-model host -o Sum.dll`.
- **Static link vs. shared host:** `--static-link` puts the used parts of `Rilica.Runtime` and `Rilica.LinuxSyscalls`
  into one self-contained DLL (Native AOT compatible). With `rilica compile`, omit it to share one copy of both across
  multiple libraries ([One assembly with all that it uses](design/compiler-packaging.md#one-assembly-with-all-that-it-uses)).
- **Customizing the default host:** Set `LinuxSyscallHost.Default` before the first export call to change I/O or the
  files that the library sees. Under `--static-link`, keep the type accessible with
  `rilica compile --public-type Rilica.LinuxSyscalls.LinuxSyscallHost` (and any exception types you want to catch, e.g.
  `Rilica.Runtime.TrapException`).

If the library has a Makefile that builds a shared library, the Makefile can also build the `.dll`
([Shared libraries](#shared-libraries)).

[samples/ZlibFromCSharp](../samples/ZlibFromCSharp) is a complete example: zlib 1.3.1 behind safe `Span` and `Stream`
APIs, with the types of `zlib.h`.

### Types of exported functions

Without its headers, a library becomes an assembly that contains only functions: write the constants, enumerations, and
structures in C# yourself, or name [the headers](#types-from-c-headers). The parameters and results of the functions
have these types:

| C | C# |
|---|---|
| Pointers, arrays, and function pointers | `void*` |
| `long`, `size_t`, `int64_t`, `uint64_t` | `long` |
| `int`, `unsigned`, `enum` | `int` |
| `bool` | `int`, which is 0 or 1 in a result |
| `char`, `short` | `int`. The upper bits of a result have no defined value: cast it to the type of the same size, such as `(byte)` or `(short)` |
| `float`, `double` | `float`, `double` |
| A structure by value | One to four `float` or `double` members of the same type: one parameter for each. Otherwise one or two `long` that contain its bytes, or `void*` to a copy if it is larger than 16 bytes. If a result does not fit in one value, the method returns `void` and has an additional first parameter `void*` for it |
| `...` (variable arguments) | One `void*` |

**Variable arguments** are passed as the address of an area with 8 bytes per argument (16 bytes at a multiple of 16 for
`long double` and `__int128`). It must have at least 64 bytes, and be larger for more than eight arguments. C# also
accepts a pointer that is itself an argument, such as `url` below, but the function then reads its arguments from the
text. [With the headers](#variable-arguments), C# passes the arguments as C does, without an area.

```csharp
// curl_easy_setopt(handle, CURLOPT_URL, url)
long* arguments = stackalloc long[8];
arguments[0] = (long)url;                        // integers and pointers. For a double: *(double*)&arguments[0] = 1.5
int code = libcurl.Exports.curl_easy_setopt(handle, 10002, arguments);
```

### Types from C headers

Name the headers of the library, and its functions get the types that the headers declare. `rilica library` makes all
functions public that the headers declare and the library defines (also hidden ones), unless you name some with
`--export`. For zlib, in its source directory ([other build systems](#building-existing-c-projects)):

```sh
rilica env ./configure --static
rilica env make libz.a
rilica library libz.a --header zlib.h -o Zlib.dll
```

On Windows, where `rilica env` does not run, `rilica library` takes a `libz.a` that was built on Linux or macOS, or the
files that clang compiles there, as in [samples/ZlibFromCSharp](../samples/ZlibFromCSharp).

If a Makefile builds the library ([Shared libraries](#shared-libraries)), name the headers in
[`rilica.json`](#settings-for-an-output-rilicajson):

```json
{ "targets": { "libz.so.1.3.1": { "namespace": "Zlib", "headers": ["zlib.h"] } } }
```

Write `rilica.json` before the first `make`, or delete `libz.so.1.3.1` first: `make` does not know this file. If the
build links only one shared library, `rilica env make libz.so.1.3.1 LDFLAGS=-Wl,--rilica-header=zlib.h` works without
the file. The namespace is then the name of the assembly, `libz`.

C# uses the names and types of C ([project settings](#calling-libraries-from-c)):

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
| Pointers, and arrays as parameters | A pointer to the type: `z_stream*`, `byte**` |
| Function pointers | A type for each type of function. `new(&Method)` makes a value of it from a C# method ([Callbacks](#callbacks-and-function-pointers)) |
| `struct` and `union` (also by value), `enum` | A type in the library's namespace, named after its typedef, or its tag if it has none |
| An array in a structure | A structure that C# can index: `s.name[3]` |
| Macros with a value (`#define Z_OK 0`), and enumerators without a type | Constants of the class `Constants` |
| `...` (variable arguments) | The arguments as in C ([Variable arguments](#variable-arguments)) |
| `va_list` as a parameter | `void*` to a `va_list`, which only C can fill |
| A variable that is exported | A method that returns a pointer to it |

- **The headers are not read with the options of the build.** Repeat those that change the declarations or the macros
  with `--header-flag` (`"headerFlags"`): `-D` and `-I`, and also `-fsigned-char`, `-fshort-enums`, `-fpack-struct`,
  and `-fshort-wchar`. `-D_GNU_SOURCE` also changes structures of the C library, such as `struct tcphdr`.
- **A header that does not match is an error** if it declares another number of parameters, a parameter or a result of
  another size or kind (pointer, integer, floating point, or structure), or a variable of another size. Some
  differences, such as signs and the values of constants,
  [are never found](design/typed-exports.md#the-comparison-with-the-program).
- **Compile the library with `-g`** to have its structures compared too: a different size, or fields of other sizes or
  offsets, are then an error. Without `-g`, such a difference is found only in some structures passed by value, and C
  can write past the end of a structure that C# has created. Autoconf uses `-g` by default. Otherwise, set it before the
  first build, for example with `CFLAGS="-g -O2" rilica env ./configure`. `-v` says how many structures were compared.
  `-g` alone does not change the assembly.
- **To build in spite of such an error,** name the function or the structure with `--untyped` (`"untyped"`). The
  function then keeps the types of the program. The structure has no fields, so C# can only use pointers to it that the
  library returns, and functions that take or return it by value keep the types of the program too. If a function and a
  structure have the same name, both are meant.
- **A header that declares none of the public functions is an error too.** Therefore, pass header options to `make`, not
  to `configure`, which links test libraries. If a build links several shared libraries, use `rilica.json`: `LDFLAGS`
  would give all of them the same headers.
- **Some functions keep the types of the [table above](#types-of-exported-functions):** those that the headers do not
  declare, those with a type that has no equivalent in C#, such as `long double`, and those with
  [a few kinds of structures by value](design/typed-exports.md#structures-by-value), such as one of 16 bytes that is
  aligned to 16 bytes. `-v` (`RILICA_VERBOSE=1` in a build) lists all of them. `--untyped` (`"untyped"`) adds others.
- **Some fields are missing:** bit-fields, arrays without a length, and types that C# does not have
  ([list](design/typed-exports.md#what-has-no-description)). They are zero if C# creates the structure. A structure that
  C# received from C keeps them.
- **`NAME.types.json`** is written beside the `.dll`. It contains the types and constants, and the functions
  (`skipped`) and fields (`omitted`) that have no C# type. The next link replaces the file. To change a type, copy the
  file to another name, edit it, and use it as `--types` (`"types"`) instead of the headers.
- **Arrays of pointers** in a structure need a cast, because C# cannot index them: `((byte**)&s.names)[i]`.
- **Structures aligned to more than 8 bytes** (`_Alignas(64)`) need memory from `NativeMemory.AlignedAlloc` if C gets a
  pointer to them: .NET does not guarantee more than 8 bytes for its arrays and local variables. By value, they can be
  anywhere.
- **If the namespace is the name of a type** (`cJSON`), C# takes `cJSON` for the namespace. Choose another one with
  `--namespace` (`"namespace"`).
- **A macro is a constant** if it has no parameters and its value is an integer, a string literal, or a floating-point
  literal. Others are missing, such as `1.0 / 4`, `1.5L`, pointers, and names of types, and so are names that C reserves
  (`_A`, `__a`). Some constants need a conversion as an argument:
  - Strings are `string`. For a `byte*`, write the text again (`fixed (byte* text = "text"u8)`), or use a function such
    as `zlibVersion()`.
  - Floating-point numbers are `double`, also `1.1f`. For a `float`, write `(float)SCALE`.
  - Integers are not converted to an enumeration: write `(color)DEFAULT_COLOR`.

#### Variable arguments

With headers, C# passes the values themselves, as C does. For `curl.h`:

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

The parameter is `params ReadOnlySpan<VariableArgument>`. Pointers, integers, `bool`, `float` (as a `double`, like in
C), `double`, and the enumerations and [callbacks](#callbacks-and-function-pointers) of the headers convert to
`VariableArgument`. Others are an error of the C# compiler: pass a text as a `byte*`, a method as a callback, and
another enumeration as its integer type.

- **C# code that passes an [area](#types-of-exported-functions) still compiles, but is wrong,** for example after you
  add `--header`: C gets the address of the area as the first argument. Pass the arguments instead of the area.
- **Nothing checks that an argument has the type that the function reads**, because the header does not say which one
  that is. Only the size of integers does not matter: `1` is right where C needs `1L`.
- **`long double` and `__int128`** have 16 bytes: pass them as two `ulong`, the lower half first. The first one has to
  be at an even position among the variable arguments, counted from 0. Pass a `0` before it if it is not.
- **If the number of arguments is known only at run time,** pass a `VariableArgument[]`.

### Callbacks and function pointers

C# can give its `static` methods to C. With [the types of the headers](#types-from-c-headers), write `new(&Method)`
where C expects a function pointer. The method needs the same parameters and the same result as the C function. For
`sqlite3.h`:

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

- **Write the name of the type** where C# does not know it, as in [variable arguments](#variable-arguments) or after
  `var`. It is the name of the typedef (`curl_write_callback`). If there is none, it comes from the place:
  `<function>_<parameter>` (`sqlite3_exec_callback`) or `<structure>_<field>` (`sqlite3_module_xOpen`). Names of
  parameters can change in a new version of a library, so prefer `new(&Method)` where it is possible.
- **Nothing needs to be freed.** `new(&Method)` can be used for each call, because a method is registered only once.
  There is room for 256 methods (`--callback-slots`). Methods of an assembly that is unloaded (a collectible
  `AssemblyLoadContext`) stay registered: for them, use `new(Callbacks.Create(&Method))`, and `Free` at the end.
- **`null` is a null pointer.** `new(pointer)` takes a `void*` that C can use as a function pointer, such as
  `new((void*)-1)` for `SQLITE_TRANSIENT` or `new(FunctionPointers.sqlite3_free())` for a function of the library. Any
  other address is an error (`ArgumentException`), for example one of `Marshal.GetFunctionPointerForDelegate`.
- **C# cannot call a function pointer that it gets from C.** It is not the address of code, but C# can pass it back to
  C.
- **Some types do not accept methods:** those with variable arguments, with a structure by value, or with a type that C#
  does not have ([list](design/typed-exports.md#types-of-functions)). `-v` names them. For these, C# can only use
  pointers from C and `new(pointer)`, and `default` instead of `null`.

Without headers, or for a pointer that has to be freed, `Library.Callbacks.Create` turns a method into a `void*`:

```csharp
static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);

fixed (int* p = values)
{
    Library.Exports.sort(p, values.Length, s_compare);
}
```

- **Error CS0121 (ambiguous call):** the library has callbacks whose types differ only in the size of integers. Name the
  type: `Library.Callbacks.Create((delegate*<void*, void*, int>)&Compare)`.
- There are 256 slots by default (`--callback-slots`). `Library.Callbacks.Free(pointer)` releases one.

With and without headers:

- `Library.FunctionPointers.<name>()` returns the C pointer to an exported function, for example
  `Library.FunctionPointers.sqlite3_free()` (with headers, in `new(…)`) as an argument of `sqlite3_bind_text`.
  [Pointers to exported functions](design/compiler-memory-and-calls.md#pointers-to-exported-functions) describes which
  functions are available.
- [Callbacks](design/compiler-memory-and-calls.md#callbacks) describes state, small integer parameters, and exceptions.

### Text that is not ASCII

A C library starts in the `C` locale, in which functions such as `mbstowcs` do not understand UTF-8. For example,
libarchive then writes `*` instead of the Japanese characters of a file name. If the library converts text, also make
`setlocale` public (`--export setlocale`) and call it first:

```csharp
fixed (byte* locale = "C.UTF-8\0"u8)
{
    Library.Exports.setlocale(6, locale); // LC_ALL
}
```

### Memory that a library allocates

- Blocks from the library's `malloc`, `calloc`, `realloc`, or `strdup` come from .NET's `NativeMemory`: C# can release
  them with `NativeMemory.Free`, and the library can `free` blocks from `NativeMemory.Alloc`.
- **Aligned blocks are different** (`aligned_alloc`, `memalign`, and `posix_memalign` for more than 16 bytes). Return
  them to the library's own `free` (`--export free`), and never pass it a block from `NativeMemory.AlignedAlloc`.
- To use musl's allocator instead of .NET's, pass `--malloc musl` to `rilica library`, or link
  `"$MUSL/lib/malloc-musl.o"` with `rilica compile`.

See [A `malloc` that is .NET's](design/linux-syscalls.md#a-malloc-that-is-nets) for details and measurements.

### Ending a library

Nothing calls `exit` in a library, so its `stdout` stays buffered until the buffer is full, and `atexit` handlers do not
run. Call `fflush(NULL)` in an exported function, or pass `--export exit` and end the library explicitly. No function of
the library may be called afterward:

```csharp
// The host that `--start` gave the library at its first call
int exitCode = LinuxSyscallHost.Default!.Run(_ => Library.Exports.exit(0));
```

Under `--static-link`, `LinuxSyscallHost` is only accessible with `--public-type Rilica.LinuxSyscalls.LinuxSyscallHost`.

### Isolated linear memory (`LinuxSyscallHost`)

Without `--address-model host`, a library or a program runs in a sandboxed `LinearMemory`, where invalid pointers cannot
reach the host process. Export the entry point, and run it on a `LinuxSyscallHost`, in an application that references
`Hello.dll` and the package [`Rilica.LinuxSyscalls`](#in-process-hosted-programs---hosted):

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
    HasNetwork = false,    // false by default, whatever RootDirectory is
};
int exitCode = host.Run(Hello.Exports._start_c);
```

`LinuxSyscallHost` also exposes `EnvironmentVariables`, `StandardInput`, `StandardOutput`, `StandardError`,
`StartsProcesses`, `TimeProvider`, `Random`, `Sleep`, and `Log`
([The host of Linux system calls](design/linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)). For
isolated libraries, export `_initialize`, call `host.Initialize(Lib.Exports._initialize)`, and invoke exports inside
`using (host.Enter())`.

## Assembly and prebuilt libraries

AArch64 `.S` files compiled to `.o`, inline `asm` and `asm goto`, and prebuilt AArch64 static libraries (`.a`) are
linked with bitcode and translated to IR automatically. Pass them to `rilica compile` like any other input.

- `--machine-code-missing trap` compiles past instructions that are not supported; running one ends the program.
- `--machine-code skip` ignores machine-code objects, for programs that have the same functions in C.

Two runtime settings apply to this code. Set them in the project that uses the assembly, or by `AppContext.SetData`
before the first call:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="Rilica.MachineCpu" Value="+sha2" />
  <RuntimeHostConfigurationOption Include="Rilica.MachineStackSize" Value="16777216" />
</ItemGroup>
```

| Setting | Meaning |
|---|---|
| `Rilica.MachineCpu` | The optional CPU features that the program finds: `+aes`, `+sha2`, `+crypto`, and the same with `-`, separated by commas ([The processor that a program finds](design/aarch64.md#the-processor-that-a-program-finds)). For executables, use `--machine-cpu`, or `-p:MachineCpu=...` when publishing |
| `Rilica.MachineStackSize` | Bytes of the stack that each thread has for machine code in host-addressed programs. The default is 8 MiB, and 1 MiB on Windows |

[Machine code for AArch64](design/aarch64.md#machine-code-for-aarch64-rilicaaarch64) describes how this works, and
[support-status.md](support-status.md) which instructions and libraries are supported.

## Performance options

- **CRC-32:** pass `-march=armv8-a+crc` to clang. Libraries such as zlib then use the CPU's CRC instructions on Arm64
  and an equivalent method on x64.
- **Whole-program optimization:** `--lto` optimizes all bitcode inputs together before compiling them to CIL.
- **Assemblies built only for Native AOT:** pass `--whole-functions --widest-vector 128` to `rilica compile`. Leave out
  `--whole-functions` for cryptography such as libsodium, whose long products
  [run faster in several methods](design/compiler-codegen.md#a-function-as-several-methods).
- **Native AOT on x64:** publish with `-p:IlcInstructionSet=x86-64-v3` (or `x86-64-v3%2caes` for AES-heavy code), which
  improves floating-point, cipher, and compression throughput.
- **Apple Silicon:** publish with `-p:IlcInstructionSet=apple-m1%2caes` for AES-heavy code, and pass `-mtune=apple-m1`
  to clang for longer vector loops.
- **Native AOT with a profile:** [count a typical run](#native-aot-with-a-profile) first.

[Vector width](design/compiler-codegen.md#vector-width) explains the choice of width, and
[programs-benchmark.md](programs-benchmark.md) has the measurements.

### Native AOT with a profile

Native AOT cannot know which paths of a program are taken often. It reads that from a profile (`.mibc`) of a run in
which the JIT counted them, made by .NET's own tools:

```sh
DOTNET_TieredPGO_InstrumentOnlyHotCode=0 DOTNET_TC_OnStackReplacement=0 DOTNET_TC_CallCounting=0 \
    dotnet-trace collect --providers Microsoft-Windows-DotNETRuntime:0x1E000080018:5 -o app.nettrace \
    -- dotnet app.dll input.txt
dotnet-pgo create-mibc --trace app.nettrace --output app.mibc \
    -r RILICA/Rilica.Runtime.dll -r RILICA/Rilica.LinuxSyscalls.dll
dotnet publish eng/executable/Executable.csproj -p:RilicaAssembly=app.dll -p:RilicaProfile=app.mibc \
    -o out -p:PublishAot=true
```

With counts of the same input, which is the best case, the measured programs took 0.87 to 1.00 of their time on an x64
PC and 0.89 to 1.00 on an Apple M4. Some paths became slower, by up to 6%
([measurements](programs-benchmark.md#compiled-ahead-with-a-profile)).

- **The tools:** `dotnet-trace` is on nuget.org.
  [`dotnet-pgo`](https://github.com/dotnet/runtime/blob/release/11.0/docs/design/features/dotnet-pgo.md) is not: build
  it in dotnet/runtime, or install it from the feed of .NET's own builds, for .NET 11
  `https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet11-transport/nuget/v3/index.json`.
- **The settings** have every method count from its first call and to the end of the run, long loops included.
- **The run must come to its end.** .NET writes the counts when the process ends: none when it is killed or crashes, or
  when `dotnet-trace` stops first. Add `--show-child-io` to `dotnet-trace collect` for a program that reads its standard
  input, or to see its output.
- **`-r`** names the assemblies that `app.dll` carries in it, as an executable does. They are in the directory of
  `rilica` (`RILICA`), which for a tool from NuGet is below `.store` in the directory of its command. Without them,
  `dotnet-pgo` leaves out the methods that use them. It finds the files of an application by itself.
- **Libraries:** count a run of an application that uses the library. Name the profile in the project of the
  application: `<MibcFile Include="app.mibc" />` in an `ItemGroup`. When only the profile has changed, delete the
  application's `obj` directory before publishing: Native AOT does not notice that it has. (`Executable.csproj` does.)
- **Input:** choose one that is typical of the use. In the methods that the run reaches, Native AOT takes paths without
  counts for paths that are never taken. For the other methods it guesses, as without a profile.
- **Several runs,** such as one that compresses and one that decompresses: make a profile of each, and name them by a
  pattern (`"-p:RilicaProfile=*.mibc"`, or `Include="*.mibc"`). Native AOT adds up their counts.
- **Other systems and processors:** the assembly is the same everywhere, so counts made on x64 also serve Arm64.
- **The counts belong to one build of the assembly.** Make them again when it changes: Native AOT does not warn about
  counts that are of another build. (The same version of `rilica` always compiles the same inputs and options to the
  same assembly.)

## WebAssembly programs (WASI)

`wasm32-wasip1` programs in C, and in C++ without exceptions, use the same CLI with the LTO bitcode of `wasi-sdk`'s
sysroot:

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

To run a program with your own files, streams, or clock, export `_start` with `--import
wasi_snapshot_preview1=Rilica.Wasi.WasiSnapshotPreview1,Rilica.Wasi` instead of passing `--executable`, and call it through `WasiHost.Run`
([The host of WASI](design/runtime-and-wasi.md#the-host-of-wasi-rilicawasi)).

## Common CLI options

### `rilica compile`

| Category | Option | Summary |
|---|---|---|
| **Inputs & linking** | `-o, --output FILE` | Output `.dll` path (required). |
| | `--no-archive-index` | Ignore [archive indexes](#archive-indexes) during this compilation. |
| | `--whole-archive FILE` | Link every member of an archive (repeatable). |
| | `-T, --script FILE` | GNU `ld` linker script for data layout. |
| | `--export NAME` / `--export-if-defined NAME` / `--export-all` | Export symbols on `Exports`. |
| **Packaging** | `--executable` | Emit a runnable `.dll` + `.runtimeconfig.json`. For Arm64 Linux, it [also runs in an application](#executables-in-an-application). |
| | `--main TYPE,ASSEMBLY` | Custom entry point; replaces `--executable`. |
| | `--hosted NAMESPACE.CLASS` | Emit an in-process hosted class for Arm64 Linux, and the DLLs that it needs. With `--executable`, it names the class that [such a program has anyway](#executables-in-an-application). |
| | `--import MODULE=TYPE,ASSEMBLY` | Bind an import module to static methods on `TYPE`. |
| | `--reference FILE` | Validate `--import`/`--start`/`--main` against `FILE` (and merge with `--static-link`). |
| | `--static-link` | Merge used parts of `Rilica.Runtime` and `--reference` assemblies into the output. With `--executable`, leave out [the class for applications](#executables-in-an-application). |
| | `--public-type NAMESPACE.TYPE` | Keep a merged type public under `--static-link`. |
| | `--start TYPE,ASSEMBLY` | Lazy initializer for `--address-model host` libraries. |
| | `--assembly-name NAME` / `--namespace NAME` | Override output assembly name or generated namespace. |
| **C types** | `--types FILE` | Give the exported functions the types of their C headers, as [a type description](design/typed-exports.md#the-type-description) of [`rilica types`](#rilica-types) lists them, and define its structures, enumerations, and constants ([Types from C headers](#types-from-c-headers)). Only for host-addressed Arm64 Linux libraries. |
| | `--untyped NAME` | Only with `--types`, for a name in the description: leave the types of an exported function or variable as they are without a description, or a structure without fields (repeatable). |
| **Memory & runtime** | `--address-model isolated\|host` | Pointer model (`host` is default for Arm64 `--executable` and required for `--hosted`). |
| | `--state static\|instance` | Store program state in static fields or an explicit state object. |
| | `--atomics` | Emit real atomic operations for multi-threaded execution. |
| | `--callback-slots N` | Callback table capacity (`256` for host-addressed libraries, else `0`). |
| | `--stack-size BYTES` / `--base ADDR` / `--max-memory BYTES` | Isolated linear-memory layout and bounds. `--stack-size` defaults to 1 MiB (8 MiB with `--executable`), and `--base` to 65536 (0 with `--address-model host`). |
| **Assembly & diagnostics** | `--machine-code lift\|skip` | Lift AArch64 ELF objects (default: `lift`) or skip them. |
| | `--machine-code-missing error\|trap` | Fail compilation (default) or emit traps for unlifted instructions. |
| | `--machine-cpu SPEC` | Override cipher feature flags (`+aes`, `+sha2`, `+crypto`, and the same with `-`, comma-separated). Requires `--executable` or `--main`; for libraries and hosted programs, set [`Rilica.MachineCpu`](#assembly-and-prebuilt-libraries) instead. |
| | `--unsupported-calls warn\|error\|ignore` | Control reporting for calls marked unsupported in headers (e.g., `fork`). |
| **Optimization & debug** | `--lto` | Run LLVM link + `-O2` across input bitcode before compiling. |
| | `--widest-vector 128\|256\|512` | Maximum .NET SIMD vector width (`256` default; `128` for Native AOT / Arm64). |
| | `--whole-functions` / `--no-inlining` | Disable method splitting (for Native AOT) or inline hints. |
| | `--debug none\|portable\|embedded` | Show C source files and lines in .NET stack traces: write a `.pdb` file or embed it (compile with `clang -g`; `--debug-inlined caller\|callee`). |
| | `-v, --verbose` | Print compilation progress logs. |

### `rilica library`

`rilica library INPUT... -o NAME.dll` makes a class library from archives and objects of LLVM bitcode or AArch64 machine
code. Name at least one function or a header, or use `--list`.

| Option | Summary |
|---|---|
| `--export FUNCTION` | Make a function public as `<namespace>.Exports.FUNCTION` (repeatable). |
| `--export-file FILE` | Read function names from a file, one per line (repeatable). `#` begins a comment. |
| `--export-pattern GLOB` | Make every function public that `--list` prints and that matches (`*`, `?`, `[a-z]`; repeatable). |
| `--header FILE` | Give the public functions the [types that they have in this header](#types-from-c-headers) (repeatable). Without an `--export` option, make all functions public that the headers declare and the inputs define, also hidden ones. |
| `--header-flag=FLAG` | An option for the clang that reads the headers, such as `-DNAME` or `-Iinclude` (repeatable). |
| `--types FILE` | A [type description](#rilica-types) to use instead of `--header`. It selects functions in the same way. |
| `--untyped NAME` | With `--header` or `--types`: leave this function the types of the program, or this structure without fields (repeatable). |
| `--clang PATH` | The clang that reads the headers ([default](#environment-variables)). |
| `--list` | Print the functions that the inputs define for other files, and write nothing. `-v` adds the file of each function. |
| `--namespace NAME` | Namespace of the generated types. |
| `--sysroot DIR` | The C library to link ([default](#where-the-sysroot-is-found)). |
| `--whole-archive` | Link every member of the archives, not only those that the public functions need. |
| `--malloc host\|musl` | Back `malloc` with .NET's `NativeMemory` (default) or use musl's allocator. |
| `--lto`, `--debug none\|portable\|embedded` | As for `rilica compile`. |
| `-v, --verbose` | Print progress logs and the equivalent `rilica compile` command. |

- **Listed functions:** `--list` omits functions that are `static`, hidden (`-fvisibility=hidden`), inline, or machine
  code, and names that C# cannot write (`foo.bar`). `--export` accepts hidden functions, and machine code that the
  library's C code declares and uses. For a variable, it makes a method that returns the variable's address.
- **Functions defined twice:** as in other linkers, the first archive that defines a function supplies it. If it is
  hidden there, `--list` omits it.
- **Namespace:** the default is the file name without `.dll` (`My.Lib.dll` → `My.Lib`). If that is not a valid
  C# namespace, each character that a C# name cannot contain, including `.`, becomes `_`, and a name that starts with a
  digit gets a `_` in front (`lua5.4.dll` → `lua5_4`, `7z.dll` → `_7z`).
- **The command that `-v` prints** makes the same assembly, unless it contains `--whole-archive`: `rilica compile` links
  these archives before all other files, which can select another definition of a weak function.

### `rilica types`

`rilica types HEADER... [-o NAME.types.json] [-- CLANG-OPTION...]` writes a
[type description](design/typed-exports.md#the-type-description) of C headers for the option `--types` of
`rilica compile` and `rilica library`. Without `-o`, it prints the description. Use it to see what
[the headers](#types-from-c-headers) give, or to write a description that you then change.

```sh
rilica types include/foo.h -o foo.types.json -- -Iinclude -DFOO_WIDE=1
```

| Option | Summary |
|---|---|
| `-o, --output FILE` | The file to write. |
| `--sysroot DIR` | The C library whose headers are used ([default](#where-the-sysroot-is-found)). |
| `--clang PATH` | The clang that reads the headers, version 18 to 22. Default: `RILICA_CLANG`, or the one on `PATH`. |
| `-v, --verbose` | Say which functions, variables, and fields are not described, and why. Also print the commands that start clang. |
| `-- OPTION...` | Options for clang. Pass those with which the library is compiled if they change the header: `-D`, `-U`, `-I`, `-include`, `-std`, and options such as `-fshort-enums`. Options for what clang writes (`-c`, `-o`, `-MMD`, `-P`) and for another target (`--target`, `--sysroot`) have no effect. A file with options (`@FILE`) is an error. |

- **Functions** are described if they are declared in the headers that you name, or in files that these include and
  that are not system headers. Use `-isystem DIR` instead of `-I DIR` for the headers of other libraries. Files in the
  sysroot are system headers. If a library is installed there, name each of its headers.
- **Types** that these files declare are all described, and types of other libraries and of the C library if the others
  need them (`struct timeval`).
- **Functions and fields that have no C# type** are in the items `skipped` and `omitted` of the description, with the
  reason. Only `-v` names the variables that have none.

### `rilica ld.lld`

`rilica ld.lld` is the linker of [`rilica cc`](#building-existing-c-projects). It takes the command line of GNU ld and
lld for AArch64 Linux, and writes a .NET assembly together with a shell script that starts it, or with `-shared` a class
library. clang can also use it directly:

```sh
printf '#!/bin/sh\nexec rilica ld.lld "$@"\n' > ld.lld && chmod +x ld.lld    # the file must have this name
clang --target=aarch64-unknown-linux-musl --sysroot="$(rilica sysroot)" -flto=full --ld-path="$PWD/ld.lld" hello.c -o hello
./hello                                                                     # runs `dotnet hello.dll`
```

| Option | Summary |
|---|---|
| `-Wl,--rilica-namespace=NAME` | Namespace of the generated types. |
| `-Wl,--rilica-lto` | As `--lto` of `rilica compile`. |
| `-Wl,--rilica-debug[=embedded\|portable\|none]` | As `--debug` of `rilica compile`. Without a value: `embedded`. |

With `-shared` only. They are an error for a program, so do not pass them to `configure` in `LDFLAGS`:

| Option | Summary |
|---|---|
| `-Wl,--rilica-export=FUNCTION` | Make only the named functions public (repeatable). They may be hidden or in an archive, as with `--export` of [`rilica library`](#rilica-library). A version script has no effect then. |
| `-Wl,--rilica-export-file=FILE` | The same with names from a file, one per line. `#` begins a comment. |
| `-Wl,--rilica-assembly-name=NAME` | Name of the assembly and of the `.dll`. Default: the file name up to `.so` (`libz.so.1.3.1` → `libz`). |

Also for `-shared`, but without effect for a program, so that `LDFLAGS` can contain them for `make`:

| Option | Summary |
|---|---|
| `-Wl,--rilica-header=FILE` | Give the public functions the [types that they have in this header](#types-from-c-headers) (repeatable). |
| `-Wl,--rilica-header-flag=FLAG` | An option for the clang that reads the headers (repeatable). |
| `-Wl,--rilica-types=FILE` | A [type description](#rilica-types) to use instead of headers. |
| `-Wl,--rilica-untyped=NAME` | Leave this function the types of the program, or this structure without fields (repeatable). |
| `-Wl,--rilica-clang=PATH` | The clang that reads the headers. `rilica cc` passes the one that compiles. |

- **For builds that you cannot change,** [`rilica.json`](#settings-for-an-output-rilicajson) sets these options for
  single outputs, and can also copy the assembly.
- **`-r`** joins objects into one file, which only a later link of Rilica can read.
- **Not supported:** a `.so` as an input, and linker scripts.
- **An undefined function is an error** even if only unused functions call it. `--gc-sections` does not change that.
- **`argv[0]` is the path of the `.dll`** ([Common changes to a build](#common-changes-to-a-build)).
- **Diagnostics:** see [Environment variables](#environment-variables). The equivalent `rilica compile` command is
  among what `RILICA_VERBOSE=1` prints (with the same exception as for [`rilica library`](#rilica-library)).

See [Building C projects](design/toolchain.md) for how arguments, start files, and libraries are handled.

### Where the sysroot is found

The commands that use a sysroot take the first of these:

1. `--sysroot DIR`
2. The environment variable `RILICA_MUSL_SYSROOT`
3. The sysroot in the [.NET tool](#installing-rilica-as-a-net-tool)
4. `artifacts/musl-sysroot/aarch64` of the repository that `rilica` was built in (written by `eng/musl/build.sh`)

`rilica sysroot` prints the directory, so that clang can use it: `clang --sysroot="$(rilica sysroot)"`. With `-v` it
also prints, on standard error, which musl and clang the sysroot was built from.

If a GCC for AArch64 Linux is installed (`gcc-aarch64-linux-gnu`), some versions of clang, such as 18, take its headers
before those of the sysroot. `--gcc-toolchain="$(rilica sysroot)"` prevents that.

These commands reject a sysroot in two cases:

- Its interface version differs from that of `rilica`: run the `eng/musl/build.sh` of the same version of Rilica. For
  C++, run `eng/libcxx/build.sh` again too, because the first script removes libc++.
- Its clang is newer than Rilica's LLVM: set `RILICA_CLANG` to an older clang and run the script again.

### Archive indexes

When building many programs against the same library, run `rilica index path/to/lib.a` once. For musl,
`eng/musl/build.sh --index` runs this step after creating `libc.a`. Set `RILICA` to the path of the CLI executable
if it is outside your `PATH`. The ordinary sysroot build still works without the CLI.

Keep the generated `lib.a.rilica-index` next to the archive. Use the same commands as before. The compiler reads the
archive bytes, checks the index against them, and parses only selected bitcode members. Use `-v` to see the member
count. Compilation never creates or refreshes indexes. Regenerate them when you replace an archive or change tool
versions.

Treat the index as a build input with the same trust requirements as the archive. Checksums detect stale or
damaged files but do not authenticate their origin. Use `--no-archive-index` to ignore adjacent indexes.
Missing, incompatible or damaged indexes fall back to the ordinary reader.

Indexing supports regular archives containing only AArch64 Linux bitcode. Thin archives, machine-code members,
`--whole-archive` inputs, link bundles, `--machine-code skip` and `--lto` use the ordinary reader.

### Other subcommands

- `rilica cc`, `rilica c++`, `rilica make`, `rilica env`, `rilica strip` — Compilers for existing builds, commands that
  run a build with them, and a `strip` that knows their files (see
  [Building existing C projects](#building-existing-c-projects)).
- `rilica cargo` — Run Cargo to build [Rust programs](#rust-programs).
- [`rilica types`](#rilica-types) — Describe the C headers of a library for `rilica compile --types`.
- `rilica sysroot` — Print [the directory of the sysroot](#where-the-sysroot-is-found).
- `rilica index <archive>` — Write an [archive index](#archive-indexes) next to an AArch64 Linux bitcode archive.
- `rilica inspect <inputs...>` — Summarize IR instruction and feature counts in bitcode/archives.
- `rilica ld ...` — `wasm-ld`-compatible linker entry point (used by Kbuild for kernel builds; see [kernel.md](kernel.md)).
- `rilica nm`, `rilica map`, `rilica section`, `rilica modules` — Inspect linked bundles, symbol maps, custom sections, and kernel modules.
