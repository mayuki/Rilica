<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Building C projects (`Rilica.Cli/Toolchain`)

*Part of the [Rilica design documentation](../design.md).*

An existing build calls a C compiler, and the compiler calls a linker. For AArch64 Linux, Rilica takes the linker's
place: clang compiles as usual, and `rilica ld.lld` makes a .NET assembly instead of an ELF file.

```text
hello.c
  │ clang -flto=full -c
  ▼
hello.o (LLVM bitcode)
  │ clang --ld-path=.../ld.lld      starts the linker with the command line of GNU ld
  │ rilica ld.lld                   maps arguments, start files, and libraries, then compiles
  ▼
hello.dll, hello.runtimeconfig.json, and hello (a script that starts the assembly)
```

- **clang stays the compiler driver.** It decides which files are compiled, which start files and libraries a link
  needs, and what `-nostdlib`, `-pthread`, or `-static` mean. Rilica only reads the resulting link command.
- **The linker must be named `ld.lld`.** With any other name, clang adds `-plugin LLVMgold.so`.
- **`rilica ld.lld` is not `rilica ld`.** `rilica ld` reads the command line of `wasm-ld`, which kernel builds use. The
  same option can mean something else there: `--export-dynamic` exports every function, and `-r` writes an object.
- **The result is that of `rilica compile --executable`**, byte for byte, for the same inputs.

## Arguments of the linker

`GnuLdArguments` sorts every argument of GNU ld and lld into one of three groups:

| Group | Examples | Handling |
|---|---|---|
| Used | `-o`, `-L`, `-l`, `--sysroot`, `--whole-archive`, `--push-state` | Changes the link |
| Without effect | `-z relro`, `--build-id`, `-dynamic-linker`, `-rpath`, `--gc-sections`, `-s`, `-Map`, `-E` | Describes only the ELF file. Ignored, and listed with `RILICA_VERBOSE=1` |
| Refused | `-shared`, `-r`, `-T`, `--defsym`, `--wrap`, `-u`, `-e`, `--unresolved-symbols` | An error: ignoring it would make another program than the one requested |

An argument in none of the groups is an error (`unknown argument '--foo'`, lld's wording). `configure` scripts try
options to learn what a linker supports, so accepting everything would give them wrong answers. `--version` and `--help`
contain the words that Autoconf, libtool, and Meson look for (`GNU`, `LLD`, `supported targets: elf`).

`--rilica-*` options are Rilica's own ([usage](../usage.md#rilica-ldlld)). A build passes them through clang with
`-Wl,`.

## Start files and libraries

clang names start files for ELF and libraries of its own runtime. `GnuLdInputs` replaces or drops them:

| On the command line | Linked |
|---|---|
| `crt1.o`, `Scrt1.o`, `rcrt1.o`, `gcrt1.o` | The sysroot's `crt1.o`, before all other inputs |
| `crti.o`, `crtn.o`, and `crtbegin*.o` and `crtend*.o` with or without `clang_rt.` in front | Nothing: they frame constructors and unwind tables in ELF files |
| `-lgcc`, `-lgcc_s`, `-lgcc_eh`, `-lcompiler_rt`, `-lclang_rt.*`, `libclang_rt.*.a` | Nothing: the compiler generates these operations itself |
| `-latomic`, `-lunwind`, `-lssp`, `-lssp_nonshared` | The archive if there is one, otherwise nothing |
| `-lc++`, `-lstdc++` | libc++ and libc++abi |
| `-lNAME` | `libNAME.a` from the `-L` directories in order, then from the sysroot |

- **Nothing is added that the command line lacks.** clang implements `-nostartfiles` and `-nolibc` by leaving files out.
  Without a start file the link fails, unless the program defines `_start_c` itself. If a symbol is undefined and `-lc`
  is missing, the error says so.
- **A program's own `crt1.o`, `crti.o`, or `crtn.o` is linked as an ordinary object.** clang passes a bare name when the
  sysroot lacks the file, so these names mean the toolchain's files only if the path does not exist or is in the
  sysroot.
- **An archive named twice is linked once**, as a whole if either mention is inside `--whole-archive`.

`rilica compile` skips an input that it cannot read, with a warning, because archives often have members that nothing
needs. `NamedInput` makes that an error for a file on the command line: a shared object, a GNU ld script (glibc's
`libc.so`), an object for another processor, or a .NET assembly that an earlier link made. Without this check, the build
would report hundreds of undefined symbols instead of the cause.

## Files that a link writes

`ProgramOutput` writes three files for `-o app`:

| File | Content |
|---|---|
| `app.dll` | The assembly |
| `app.runtimeconfig.json` | Its runtime configuration |
| `app` | A shell script that starts `app.dll`, so that the build finds the file it asked for and can run it |

- **`-o app.dll` and `-o app.exe` write no script**, only the assembly and `app.runtimeconfig.json`.
- **`--rilica-debug=portable`** adds `app.pdb`.
- **Old files are deleted before the link**, and a failed link leaves none of them. Otherwise a new script could
  start an old assembly.
- **An `app.dll` that is not an assembly named `app` made by Rilica is an error.** The build does not know that this
  file is written, so another rule may have made it. `ProgramOutput` recognizes Rilica's assemblies by their types.
- **`-o /dev/null` links completely and discards the result**, because `configure` scripts use it to test whether a link
  works.

### The script

The script (`Launcher`) looks for the assembly beside itself, first under its own name and then under the name it was
linked as. If it is a symbolic link, it looks beside the target too.

- **Two names:** Makefiles often link to a temporary name and rename the result (`cc -o app.tmp && mv app.tmp app`),
  which leaves `app` beside `app.tmp.dll`.
- **A renamed script checks the assembly.** `app.dll` may be from an earlier link, and `app.tmp.dll` from a later one, so
  the script contains the output of `cksum` for its assembly and starts no other. A script that still has its original
  name skips this check, because the linker replaces both files together.
- **No absolute path:** with one, a copied build directory would start the assembly of the original directory.

It is meant for running programs during a build. To distribute a program, use `eng/executable/Executable.csproj`
([how executables are published](compiler-packaging.md#files-that-the-system-starts)).

## `rilica` as a .NET tool

`eng/package/pack.sh` makes [a tool with one package per system](https://learn.microsoft.com/dotnet/core/tools/rid-specific-tools):
`Rilica`, which only names the others, and `Rilica.linux-x64` (62 MB), which contains:

| Files | Size in the package | Why |
|---|---|---|
| `rilica` | 6 MB | The CLI, compiled by Native AOT: linking a small program takes 0.1 s instead of 1 s, and a build links often |
| `libLLVM.so`, `libLLVMSharp.so` | 54 MB | Read the bitcode |
| `Rilica.Runtime.dll`, `Rilica.LinuxSyscalls.dll`, `Rilica.Wasi.dll` | 0.3 MB | Merged into the assemblies that `rilica` writes |
| `sysroot/aarch64-linux-musl` | 1.4 MB | The musl sysroot with an [index](../usage.md#archive-indexes) of `libc.a` |
| `LICENSE`, `THIRD-PARTY-NOTICES.md`, `licenses` | | |

- **One sysroot for every clang:** the user's clang only reads the headers. The bitcode of `libc.a` is read by `rilica`,
  whose LLVM must be at least as new as the clang that compiled it.
- **Built on Ubuntu 24.04:** a Native AOT binary runs on the Linux version it was built on
  [and newer ones](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#publish-native-aot-using-the-cli).
  `libLLVM.so` from NuGet needs glibc 2.38, so `rilica` itself must not need a newer one. `eng/package/check.sh` checks
  this.
- **No package for other systems:** build `rilica` from the repository there. There is no package for all systems
  either, because it would have to contain libLLVM for each of them.
- **Ordinary builds are unaffected:** the project sets the properties of the package only with `-p:RilicaTool=true`, which
  the script passes.
