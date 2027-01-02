<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Building C projects (`Rilica.Cli/Toolchain`)

*Part of the [Rilica design documentation](../design.md).*

An existing build calls a C compiler, and the compiler calls a linker. Rilica has both for AArch64 Linux: `rilica cc` is
clang with a few options set, and `rilica ld.lld` makes a .NET assembly instead of an ELF file.

```text
hello.c
  │ rilica cc -c                    becomes clang --target=... --sysroot=... -flto=full -c
  ▼
hello.o (LLVM bitcode)
  │ rilica cc -o hello              becomes clang --ld-path=.../ld.lld ...
  │ clang                           starts the linker with the command line of GNU ld
  │ rilica ld.lld                   maps arguments, start files, and libraries, then compiles
  ▼
hello.dll, hello.runtimeconfig.json, and hello (a script that starts the assembly)
```

- **clang stays the compiler driver.** It decides which files are compiled, which start files and libraries a link
  needs, and what `-nostdlib`, `-pthread`, or `-static` mean. Rilica only reads the resulting link command.
- **The linker must be named `ld.lld`.** With any other name, clang adds `-plugin LLVMgold.so`.
- **`rilica ld.lld` is not `rilica ld`.** `rilica ld` reads the command line of `wasm-ld`, which kernel builds use. The
  same option can mean something else there: `--export-dynamic` exports every function, and `-r` writes an object.
- **The result is that of `rilica compile`** with `--executable`, or with the options that `rilica library` sets, byte
  for byte, for the same inputs.

## The compiler

`CcCommand` passes clang's own options through and changes only what would make output that Rilica cannot link: the
target, the object format, and the linker ([usage](../usage.md#how-options-are-handled)). `CcArguments` reads the
command line, including response files, only to find these options.

- **`-flto=full` makes objects bitcode.** It is not set where no object is made (`-S`, `-E`, `-M`, `-fsyntax-only`):
  `-S` would write LLVM IR instead of assembly. An assembly file (`.S`) becomes an ELF object, which the linker lifts
  ([Machine code](aarch64.md)).
- **The added options are between `--start-no-unused-arguments` and `--end-no-unused-arguments`.** Otherwise,
  `-c -Werror` fails because clang does not use `--ld-path`.
- **`--no-default-config` and the removed environment variables** (`CPATH` and others) keep the host's headers out.
  clang searches the directories of these variables even with `--sysroot`. `--gcc-toolchain` names the sysroot, which
  has no GCC, because clang 18 otherwise finds the host's cross compiler and searches its glibc first.

**`rilica cc` replaces itself with clang (`execve`)** instead of waiting for a child process. The build sees one
process, so a signal reaches clang directly, and nothing keeps running after a build was stopped. Before that, `Exec`
restores `SIGPIPE`, which the .NET runtime ignores: an ignored signal would stay ignored in clang. If an option is
removed from a response file, clang gets the rest as an anonymous file (`memfd_create`, `/dev/fd/N`), because nobody
would be left to delete a temporary one. macOS has no such files. There, clang gets the rest on its command line, or,
above 256 KB, in a file in the temporary directory, which the system empties.

**`ClangLocator` does not take Apple's clang:** the number of its version is not that of the LLVM it contains. On macOS,
it also looks for Homebrew's `llvm@23` to `llvm@18`, which are not on `PATH`.

### The directory of a toolchain

A build calls its compiler by a path and stores that path (in `config.status`, for example). `ToolchainDirectory`
creates one with scripts that call `rilica` with the clang and the sysroot that were found:

| Path | Content |
|---|---|
| `bin/aarch64-unknown-linux-musl-clang`, `-cc` | `rilica cc` |
| `bin/aarch64-unknown-linux-musl-clang++`, `-c++` | `rilica c++` |
| `bin/aarch64-unknown-linux-musl-strip`, `bin/strip` | `rilica strip`, which leaves Rilica's files unchanged and runs the system's `strip` for others |
| `bin/aarch64-unknown-linux-musl-ld` | `rilica ld.lld` with the sysroot, for a build that links without the compiler |
| `bin/aarch64-unknown-linux-musl-ar`, `-ranlib`, `-nm` | Links to LLVM's tools, if they are installed. Tools older than clang are not used, because they may not read its bitcode |
| `shims/gcc`, `cc`, `g++`, `c++` | The same commands under the names that a Makefile may contain |
| `shims/uname` | The system's `uname`, with `aarch64` in place of `x86_64` in its output |
| `macos/ar`, `ranlib`, `nm`, `uname` (only on macOS) | Links to LLVM's tools, and the system's `uname` with `Linux` and `aarch64` in its output |
| `libexec/ld.lld` | `rilica ld.lld`, which clang gets as `--ld-path` |
| `libexec/no-c++` | A header for each header of the C++ standard library. All contain only an error message |
| `share/cmake/rilica.cmake`, `share/meson/cross/rilica` | The description of the toolchain for CMake and Meson |
| `toolchain.json` | What the directory was created from, for information only. The file marks the directory as a toolchain |

- **The names have the target as a prefix**, so that adding `bin` to `PATH` does not hide the host's tools. With
  `--host=aarch64-unknown-linux-musl`, Autoconf finds `ar`, `ranlib`, and `nm` by these names. The compiler must be
  given as `CC`, because Autoconf prefers the host's `gcc` to a prefixed `cc` or `clang`.
- **`strip` is the exception**, because builds also call it without a variable: FFmpeg's `configure` ignores `STRIP`,
  and `install -s` runs the `strip` of `PATH`. The host's fails for Rilica's files. Hiding it is safe, because
  `rilica strip` passes other files to the `strip` that `PATH` has without the toolchain, or else to the one in
  `/usr/local/bin`, `/usr/bin`, or `/bin`. Every object for AArch64 counts as Rilica's, so on an Arm64 host the
  host's own objects and archives stay unstripped too.
- **On macOS, `rilica env` and `rilica make` also add `macos` to `PATH`.** The `ar` of macOS leaves out every object
  that is not for macOS, only warns about it, and exits with 0. So both commands require LLVM's `ar`, and the linker
  names the cause when an archive is empty. With the `uname` of macOS, `configure` scripts without `--host` and
  Makefiles such as Lua's would choose sources and options for macOS. `rilica cargo` does not add `macos`, because build
  scripts run on the host.
- **On macOS, the directory is in `~/.local/share/rilica`, as on Linux.** Makefiles do not quote the space in
  `~/Library/Application Support`.
- **The directory name contains a hash of everything it depends on**: the scripts, the version of `rilica`, clang's
  path, size, and date, and the sysroot's description. A different clang gets a different directory, and an existing
  directory never changes, so old build trees keep working as long as that `rilica` exists. The exception is a link to a
  tool that was installed later: `rilica env`, `rilica make`, and `rilica cargo` add it.
- **It is created under a temporary name and then renamed**, because `make -j` may start several first compilers at
  once.
- **The scripts contain no logic**, except `uname`, which replaces one word. Everything else is in C#, where it can be
  tested.

### `rilica env` and `rilica make`

Both set the variables of a build ([usage](../usage.md#makefiles-and-configure)) and replace themselves with the
command, like `rilica cc`: `make` keeps the file descriptors and `MAKEFLAGS` of a `make` that started it.

- **`rilica make` only adds `CC=`, `CXX=`, and `STRIP=`**, before the user's arguments, so that a `CC=` of the user
  wins. `AR`, `HOSTCC`, and others keep the values of the Makefile: the `ar` of `PATH` can store bitcode, and host tools
  need a host compiler. The host's `strip` rejects bitcode and scripts, so BusyBox would not build.
- **`CC`, `CXX`, and `STRIP` are paths**, because `configure` and Makefiles may store them and run later without `PATH`.
  If the path contains characters that a shell would interpret, they are only names, with a warning.
- **libLLVM is loaded before the build starts**, also by `rilica cargo`. This takes a few milliseconds. If a library
  that it needs is missing, every link fails, but a `configure` script hides the linker's message: SQLite's only
  reports `Cannot find libm functions`. So these commands stop with the names of the packages to install. `rilica cc`
  does not check, because it runs once per file, and clang passes the linker's message on.
- **Replacing `gcc` and `uname` is optional (`--shims`)**, because it also affects programs that the build compiles for
  the host. The `uname` script does not affect scripts that ask the system without this command (Perl's `Config`).

### `rilica cargo`

`rilica cargo` sets environment variables for Cargo and then replaces itself with Cargo
([usage](../usage.md#rust-programs)). Cargo builds for `aarch64-unknown-linux-musl` and calls the compiler of the
toolchain directory as its linker.

| Setting | Reason |
|---|---|
| `-Clinker-plugin-lto` | rustc leaves its output as bitcode |
| `-Clink-self-contained=no` | The C library, start files, and unwinder that come with rustc are machine code |
| `-Csplit-debuginfo=off` | rustc would take `packed` debug information out of an ELF file, and there is none |
| `-Zbuild-std=std,panic_unwind,panic_abort` | The standard library that rustup installs is [machine code](linux-syscalls.md#rust-programs). Both panic strategies are built, for whichever the profile names |
| `-Zbuild-std-features=panic-unwind` | Cargo's default also includes the `backtrace` feature, and the unwinder reports no frames. Without `panic-unwind`, Cargo from Rust 1.100 on does not tell rustc where the crate `panic_unwind` is |
| `RUSTC_BOOTSTRAP=1` | `-Zbuild-std` is an option of nightly versions |
| `opt-level = 3` for `core`, `alloc`, `std`, and `compiler_builtins` in the `dev` profile | Without optimization, `core` contains 16-byte atomic operations and `compiler_builtins` landing pads, which are not supported. The library that rustup installs is optimized too |
| `CC_aarch64_unknown_linux_musl` and others like it | The crates `cc` and `cmake` look for these first. A plain `CC` would also compile the C of build scripts, which run on the host. One that `eval "$(rilica env)"` has set is removed |

- **Variables instead of arguments or files**, because they also reach the Cargo that another tool starts. The
  optimization of single crates has no variable, so it is passed as `--config`. Cargo ignores a `--config` before its
  subcommand if there is one behind it, so the position depends on the user's arguments.
- **Variables that the user has set are kept**, such as `CARGO_BUILD_TARGET` and `CC_aarch64_unknown_linux_musl`. Only
  the linker is always Rilica's.
- **`PATH` loses the directories of `rilica env --shims`**: their `cc` compiles for the target, and rustc links build
  scripts with `cc`.
- **Flags are added to the user's.** Cargo takes flags from one source only: `CARGO_ENCODED_RUSTFLAGS`, `RUSTFLAGS`, the
  configuration of the target, or that of the build, in this order. `rilica cargo` adds its own to the first that
  exists, or to the target's if there is none. It runs `cargo config get`, with the user's `--config` and `-C`, to see
  which configuration has flags. The flags themselves stay in the files: Cargo joins them with the variables
  `CARGO_TARGET_<TARGET>_RUSTFLAGS` and `CARGO_BUILD_RUSTFLAGS`.
- **Flags under a condition** (`[target.'cfg(unix)']`) replace those of the build if the condition is true.
  `rilica cargo` does not evaluate conditions, so it adds its flags to each of them by `--config` as well.
- **rustdoc gets the same flags** (`RUSTDOCFLAGS`), because it compiles and links the tests in the documentation.
- **The version of rustc is checked first** (`rustc -vV`) for Cargo's own commands that compile. With a newer LLVM than
  Rilica's, the build would fail only after minutes, when Rilica links the first program and cannot read the bitcode.
- **Names without Cargo's hash.** Cargo links `build/<package>/<hash>/out/my_tool`, or before Rust 1.100
  `deps/my_tool-<hash>`, and then creates a hard link `my-tool` above `build` or `deps`. The hash changes with the
  crate's version, among other things, and a .NET application finds an assembly only by the name that it was built with.
  So the assembly and its class are named after the program (`MyTool`), and the link puts a copy `MyTool.dll` beside
  the hard link (`CargoProgram`).
  - **The linker recognizes a program of Cargo** by the variable `CARGO_BIN_NAME` and the form of the path. Cargo also
    sets the variable for the unit tests of a program. Their link contains `libtest-<hash>.rlib` or, with
    `lto = "fat"`, an object with names of the crate `test`, and they keep the name with the hash.
  - **Cargo's hard link to an example is in `release/examples`,** and so is the copy. From Rust 1.100 on, only a file
    that Cargo writes before the link (`build/<package>/<hash>/fingerprint/output-example-<name>`) tells an example from
    a program.
  - **A program with the name of an assembly of .NET** (`system`) has the hash in its name (`system-<hash>.dll`),
    because .NET would load its own `System.dll`.
  - **The assembly where Cargo links the program stays**, because Cargo switches between earlier builds by only
    replacing the hard link. The script looks for both files and starts the one that it was linked with.
  - **Cargo does not know the copy**: `cargo clean` with `-p` leaves it.

### CMake and Meson

Both need a file that names the compilers and the target. `rilica env` passes it to CMake as `CMAKE_TOOLCHAIN_FILE`.
Meson has no such variable, but finds the name after `--cross-file` in `meson/cross` of the directories in
`XDG_DATA_DIRS`.

- **CMake cross-compiles, but starts programs** by `CMAKE_CROSSCOMPILING_EMULATOR`. It is `env`, because the script of a
  program needs no emulator. Without it, `check_c_source_runs` ends in an error.
- **CMake reads sizes of types from the file of a program that it does not start.** It searches for strings such as
  `INFO:size[0008]`. `Launcher` copies them from the assembly into comments of the script, which is the file that CMake
  reads. Without them, `CMAKE_SIZEOF_VOID_P` would be empty.
- **CMake searches the sysroot instead of the host's directories** (`/usr`, `/usr/local`, and on macOS those of Homebrew
  and MacPorts) for libraries, headers, and packages, and `CMAKE_PREFIX_PATH` as usual.

### C++

`rilica c++` is `rilica cc` with clang's `--driver-mode=g++` and the headers of libc++ in the sysroot. Projects often
ask for a C++ compiler and compile little or nothing with it, and CMake does so by default. Without a `CXX`, such a
build takes the host's compiler and produces x86-64 objects without any message.

- **If the sysroot has no libc++**, the directory `libexec/no-c++` takes the place of its headers, so that the first
  `#include` of a file reports the cause. Otherwise, the error would be `'string' file not found`.
- **A link then skips `-lc++`**, which clang adds to every C++ link. Programs that do not use the library work, and for
  others, the error about undefined symbols contains a note.

## Arguments of the linker

`GnuLdArguments` sorts every argument of GNU ld and lld into one of three groups:

| Group | Examples | Handling |
|---|---|---|
| Used | `-o`, `-L`, `-l`, `--sysroot`, `--whole-archive`, `--push-state`, `-shared`, `-r`, `--version-script`, `--exclude-libs` | Changes the link |
| Without effect | `-z relro`, `--build-id`, `-dynamic-linker`, `-rpath`, `--gc-sections`, `-s`, `-Map`, `-E` | Describes only the ELF file. Ignored, and listed with `RILICA_VERBOSE=1` |
| Refused | `-T`, `--defsym`, `--wrap`, `-u`, `-e`, `--unresolved-symbols` | An error: ignoring it would make another program than the one requested |

An argument in none of the groups is an error (`unknown argument '--foo'`, lld's wording). `configure` scripts try
options to learn what a linker supports, so accepting everything would give them wrong answers. `--version` and `--help`
contain the words that Autoconf, libtool, and Meson look for (`GNU`, `LLD`, `supported targets: elf`).

**`-r` makes one object of several** (BusyBox: `built-in.o`). `JoinedObjects` writes an `ar` archive with a marker as
its first member, and a later link takes all objects in it, as it does for an ELF object. They are not linked into one
bitcode module, because some may be machine code, and clang's tools may be older than Rilica's LLVM and unable to read
what it writes. Such a file inside another archive is an error: the link would take its objects one by one and leave out
those that nothing refers to.

`--rilica-*` options are Rilica's own ([usage](../usage.md#rilica-ldlld)). A build passes them through clang with
`-Wl,`. A program ignores `--rilica-header` and the options that belong to it, because `LDFLAGS` reaches all links of a
build, and these options only add types. `--rilica-export` is an error for a program: whoever names public functions
wants a library.

## Start files and libraries

clang names start files for ELF and libraries of its own runtime. `GnuLdInputs` replaces or drops them:

| On the command line | Linked |
|---|---|
| `crt1.o`, `Scrt1.o`, `rcrt1.o`, `gcrt1.o` | The sysroot's `crt1.o`, before all other inputs |
| `crti.o` with `-shared` | The sysroot's `crt1-reactor.o`, before all other inputs. It starts the C library on the first call from C# |
| `crti.o`, `crtn.o`, and `crtbegin*.o` and `crtend*.o` with or without `clang_rt.` in front | Nothing: they frame constructors and unwind tables in ELF files |
| `-lgcc`, `-lgcc_s`, `-lgcc_eh`, `-lcompiler_rt`, `-lclang_rt.*`, `libclang_rt.*.a` | Nothing: the compiler generates these operations itself |
| `-latomic`, `-lunwind`, `-lssp`, `-lssp_nonshared` | The archive if there is one, otherwise nothing |
| `-lc++`, `-lstdc++` | libc++ and libc++abi, or nothing if the sysroot does not contain them |
| `-lNAME` | `libNAME.a` from the `-L` directories in order, then from the sysroot |

- **Nothing is added that the command line lacks.** clang implements `-nostartfiles` and `-nolibc` by leaving files out.
  Without a start file the link fails, unless a program defines `_start_c` itself, or a library does not use the C
  library. If a symbol is undefined and `-lc` is missing, the error says so.
- **A program's own `crt1.o`, `crti.o`, or `crtn.o` is linked as an ordinary object.** clang passes a bare name when the
  sysroot lacks the file, so these names mean the toolchain's files only if the path does not exist or is in the
  sysroot.
- **An archive named twice is linked once**, as a whole if either mention is inside `--whole-archive`.

`rilica compile` skips an input that it cannot read, with a warning, because archives often have members that nothing
needs. `NamedInput` makes that an error for a file on the command line: a shared object, a GNU ld script (glibc's
`libc.so`), an object for another processor, or a .NET assembly that an earlier link made. Without this check, the build
would report hundreds of undefined symbols instead of the cause.

## Public functions of a library

With `-shared`, the functions on `Exports` should be those that the ELF file would have in its dynamic symbol table.
`LibraryExports` determines them before the link:

1. `ExportCandidates`, which `rilica library --list` also uses, reads the functions and aliases that the objects on the
   command line define, without `static`, hidden, and machine-code functions and names that C# cannot write. A function
   is hidden if any of these objects declares it so. Of the archives, it reads only those inside `--whole-archive` that
   `--exclude-libs` does not name.
2. `VersionScript` removes the names that are `local` in the version script.

`--rilica-export` and `--rilica-export-file` replace both steps.

- **Before the link:** `--lto` merges the objects with the C library into one module, where the origin of a function is
  lost. The inputs are therefore read twice, which takes 0.4 s of the 3.2 s for SQLite.
- **A version script only hides functions.** `global:` does not make a hidden function public, a name that the script
  does not mention stays public, and a name without a function is no error. This is how lld behaves. Many scripts end
  with `local: *`, which hides all others.
- **Order of matches in a version script, also as in lld:** exact names, then patterns, then `*`. Of several patterns,
  the one in the last version wins.
- **A library without public functions is no error.** The `configure` scripts of libtool link one that defines only a
  variable to test how shared libraries are made.

## Files that a link writes

For `-o app`, `ProgramOutput` writes the assembly `app.dll`, its runtime configuration, and a script named `app`
([usage](../usage.md#building-existing-c-projects)). The script exists because a build expects the file that it asked
for, and may run it.

- **Old files are deleted before the link**, and a failed link leaves none of them. Otherwise a new script could
  start an old assembly. A `.pdb` that does not belong to the assembly (which contains its ID) is kept, unless the
  link writes one itself.
- **An `app.dll` that is not an assembly named `app` made by Rilica is an error.** The build does not know that this
  file is written, so another rule may have made it. `LinkOutput` recognizes Rilica's assemblies by their types, also
  for the `.dll` of a library.
- **Only `.dll` in the requested name prevents the script.** Meson links its test programs as `sanitycheckc.exe` on
  every system and starts them, so `-o app.exe` writes `app.exe.dll` and a script.
- **`-o /dev/null` links completely and discards the result**, because `configure` scripts use it to test whether a link
  works.

### The script

The script (`Launcher`) looks for the assembly beside itself, first under its own name and then under the name it was
linked as. For a program of Cargo, it also looks for the copy and where [Cargo linked the program](#rilica-cargo). If it
is a symbolic link, it looks beside the target too.

- **Two names:** Makefiles often link to a temporary name and rename the result (`cc -o app.tmp && mv app.tmp app`),
  which leaves `app` beside `app.tmp.dll`.
- **The script checks the assembly.** `app.dll` may be from an earlier link, for example if `make install` replaced only
  the script of an older installation, and `app.tmp.dll` from a later link. The script contains the output of `cksum`
  for its assembly and starts no other.
- **No absolute path:** with one, a copied build directory would start the assembly of the original directory.

The script is meant for running programs during a build. To distribute a program, use `eng/executable/Executable.csproj`
([how executables are published](compiler-packaging.md#files-that-the-system-starts)).

### The files of a library

For `-shared -o libfoo.so.1.2`, `LibraryOutput` writes the assembly under that name and copies it to `libfoo.dll`
([usage](../usage.md#shared-libraries)). The name of the assembly is the file name up to `.so`.

- **Two files instead of a link:** a Makefile copies or renames the file that it asked for, and creates links to it
  (`libfoo.so.1` → `libfoo.so.1.2`), without knowing about the other one.
- **A failed link keeps the `.dll` of another version.** `libfoo.dll` is only deleted together with the `.so` file that
  it is a copy of, so `libfoo.so.2` keeps its copy if the link of `libfoo.so.1` fails.
- **`libfoo.types.json` is written if the library has headers** ([C types in the exports](typed-exports.md)). A link
  without them removes it, because it no longer describes the assembly. Somebody may have written a description of that
  name by hand. `DescriptionFile` therefore only touches files whose `source` says that a link of this library made
  them (`"library": "libfoo"`): any other is an error if the link has to write there.
- **The `.dll` of a program is not overwritten.** The `configure` script of zlib links `ztest.so` and then `ztest` in
  one directory, and takes any output of the linker as a failure. The conflict is therefore neither an error nor a
  warning: the program has the `.dll`, in either order, and `RILICA_VERBOSE=1` shows it.

## Settings of an output

`TargetSettings` reads `rilica.json` ([usage](../usage.md#settings-for-an-output-rilicajson)) at the start of each link.
`GnuLdArguments` takes its values for everything that the command line does not contain.

- **An output is identified by its path, not by its file name**, because projects often have the same name in several
  directories, such as `test/app` and `src/app`. Both paths are compared without symbolic links: `$PWD` in
  `RILICA_SETTINGS` can contain one, but the working directory of a process does not.
- **Every link checks the whole file.** An unknown item, a wrong type, or two outputs with the same `copyTo` then stops
  the build at the first link. A wrong path in `targets` cannot be found this way, because a link knows only its own
  output.
- **`headers` for a program is an error**, unlike [on the command line](#arguments-of-the-linker), because the file
  names the output.
- **`copyTo` replaces any file**, unlike the outputs beside a program, because the user named the path. Only an input of
  the link and a type description that no link made are errors. A failed link leaves the previous copy, just as a failed
  build leaves installed files. All files are first copied under temporary names and then renamed, so that a full disk
  does not leave a mix of old and new files.

## `rilica` as a .NET tool

`eng/package/pack.sh` makes [a tool with one package per
system](https://learn.microsoft.com/dotnet/core/tools/rid-specific-tools): `Rilica`, which only names the others, and
`Rilica.linux-x64` (70 MB), `Rilica.osx-arm64` (77 MB), and `Rilica.win-x64` (44 MB), which contain:

| Files | Size in the package | Purpose |
|---|---|---|
| `rilica` (`rilica.exe`) | 8 MB | The CLI, compiled by Native AOT: linking a small program takes 0.1 s instead of 1 s, and a build links often |
| Linux: `libLLVM.so`, `libLLVMSharp.so`, `libxml2.so.16`. macOS: `libLLVM.dylib`, `libz3.*.dylib`, `libzstd.1.dylib`. Windows: `LLVM-C.dll`, `libLLVMSharp.dll` | Linux: 57 MB. macOS: 64 MB. Windows: 32 MB | Read the bitcode |
| `Rilica.Runtime.dll`, `Rilica.LinuxSyscalls.dll`, `Rilica.Wasi.dll` | 0.3 MB | Merged into or embedded in the assemblies that `rilica` writes. With `--hosted`, copied beside them |
| `sysroot/aarch64-linux-musl` | 4.6 MB | The sysroot: musl with an [index](../usage.md#archive-indexes) of `libc.a` (1.4 MB), and libc++ (3.2 MB) |
| `LICENSE`, `THIRD-PARTY-NOTICES.md`, `licenses` | | |

- **One sysroot for every clang:** the user's clang only reads the headers. The bitcode of the archives is read by
  `rilica`, whose LLVM must be at least as new as the clang that compiled it.
- **libc++ 20:** its headers compile with clang 18 to 23, although LLVM supports them only with clang 18 to 20. Those of
  libc++ 21 and later fail with clang 18, and libc++ 18 and 19 lack `std::jthread`. `linux-toolchain.yml` tries the
  package with each version of clang.
- **Built on Ubuntu 24.04:** a Native AOT binary runs on the Linux version it was built on
  [and newer ones](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#publish-native-aot-using-the-cli).
  `libLLVM.so` from NuGet needs glibc 2.38, so `rilica` itself must not need a newer one. `eng/package/check.sh` checks
  this.
- **Each package is made on its own system,** because Native AOT cannot compile for another one. Those for Windows and
  macOS take the sysroot of the Linux package (`pack.sh --sysroot`), which contains nothing that depends on the system.
- **On macOS, libLLVM is Homebrew's.** NuGet's
  [cannot be loaded](ir-and-linker.md#a-model-of-the-ir-of-its-own-rilicair-rilicallvm), and LLVM's own release has only
  static libraries of bitcode. Homebrew's needs only Z3 and Zstandard besides the libraries of macOS. `pack.sh` puts
  these two beside it, changes their paths in libLLVM, and signs all three again. `libLLVMSharp.dylib` is left out:
  `rilica` has what it uses compiled in.
- **The macOS package is built on macOS 15,** the oldest version that GitHub has: Homebrew builds LLVM for each version
  of macOS, and the package does not run on older ones than it was built on. `eng/package/check.sh` checks that the tool
  needs no later version, and no library outside the package except those of macOS.
- **No package for other systems:** build `rilica` from the repository there. There is no package for all systems
  either, because it would have to contain libLLVM for each of them.
- **`Rilica.LinuxSyscalls` and `Rilica.Runtime` are also packages of their own,** for applications that run a compiled
  program but do not have the tool. Packages that each contained a copy of these DLLs would not work together: with the
  same assembly version in all copies, a build takes one of them without a warning, and that can be the older one. As a
  dependency, NuGet takes one version, the newest that any of them needs. That a newer version runs programs which an
  older `rilica` compiled is not promised yet.
- **The two libraries must have the same version,** because `Rilica.LinuxSyscalls` uses internal members of
  `Rilica.Runtime`. NuGet does not ensure that when another package needs a newer `Rilica.Runtime`, and even an exact
  dependency only leads to a warning. So each `LinuxSyscallHost` compares the versions when it is created and throws an
  exception that names both (`RuntimeBuild`).
- **Ordinary builds are unaffected:** the project of the tool sets the properties of the package only with
  `-p:RilicaTool=true`, which the script passes.
