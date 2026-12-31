<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Building Rulidot's kernel

Rulidot's kernel is Linux with unkernel's `arch/wasm` port: [pithings/unkernel](https://github.com/pithings/unkernel) at
the commit that [Rulidot](https://github.com/mayuki/Rulidot) pins (`upstream/manifest.json`, `kernel.commit`), with
Rulidot's patches (`kernel/patches`) applied. Upstream builds it as a WebAssembly module. Here the C compiler stops at
LLVM IR, and Rilica links and compiles from there.

```text
Kbuild, through unkernel's wrapper (kernel/tools/fake-llvm) and the tools of eng/kbuild/setup-toolchain.sh
  clang --target=wasm64 ... -emit-llvm   → *.o: LLVM bitcode (the .S files: WebAssembly objects, as before)
  llvm-ar                                → the archives, unchanged
  rilica ld -r                           → vmlinux.o: an empty object (modpost needs nothing more)
  rilica ld --script=vmlinux.lds ...     → vmlinux: the link's bundle; System.map has its addresses
rilica compile vmlinux                   → unkernel.cil.dll
```

Neither the kernel's sources nor upstream's wrapper are changed. The result is either an assembly that Rulidot's host
starts directly ([For Rulidot's host](#for-rulidots-host)), or one in Rilica's own format for a host built on Rilica's
runtime (the steps below).

## Steps

Prerequisites: the tools of a kernel build (make, gcc for the host's tools, flex, bison, bc, perl; python3 for
upstream's wrapper), clang with the WebAssembly target (and AArch64, for the vDSO of Rulidot's patch `0010`), and the
.NET SDK.

1. **Get the sources.** unkernel at the pinned commit with Rulidot's patches applied (`git apply`, as Rulidot's
   `eng/build-kernel.sh` does), and Linux at unkernel's base with the series of `kernel/patches/linux` applied
   (`git am`, in the order of `series`). Copy `include/kw_emu.h` over `arch/wasm/include/asm/kw_emu.h`.
2. **Compile the CPU's imports.** Rulidot's module linker generates them from the contract's header. Compile them to
   bitcode like the kernel's own files, once per variant:

   ```sh
   dotnet KernelModules.dll --emit-cpu include/kw_emu.h imports.c
   clang --target=wasm64-unknown-unknown -O2 -ffreestanding -fno-builtin -nostdlib -I include -c -emit-llvm imports.c -o up/imports.o
   clang ... -matomics -mbulk-memory -o smp/imports.o        # for the SMP kernel
   llvm-ar rcsD up/libcpu.a up/imports.o
   ```

3. **Build.**

   ```sh
   eng/kernel/build.sh --linux LINUX --fake-llvm UNKERNEL/kernel/tools/fake-llvm --out OUT --kwemu up/libcpu.a
   eng/kernel/build.sh --linux LINUX --fake-llvm UNKERNEL/kernel/tools/fake-llvm --out OUT-SMP --kwemu smp/libcpu.a --smp
   ```

   `--smp` builds `kw_defconfig` with `kw_smp.config` and compiles with the
   [state](design/compiler-packaging.md#the-state) as an object, so that a host can run each CPU as an instance on one
   memory.

   `--debug portable` (or `embedded`) builds a kernel whose stack-trace frames name their C file and line
   ([The lines of the source](design/compiler-codegen.md#the-lines-of-the-source)): the C files are compiled with
   clang's `-g`, and the line information is written beside the assembly (`OUT/unkernel.cil.pdb`) or into its file.

   The banner's stamps (`KBUILD_BUILD_USER`, `_HOST`, `_VERSION`, `_TIMESTAMP`, `LOCALVERSION`) come from the
   environment, as Rulidot's script sets them. The result is `OUT/unkernel.cil.dll` (`OUT-SMP/unkernel.smp.cil.dll`) and
   `OUT/vmlinux`, the bundle it was compiled from.

4. **Recompile after a compiler change**, without the build tree: `rilica compile OUT/vmlinux -o unkernel.cil.dll`.

5. **Boot**, as far as possible on a host without devices and without a CPU for user code:

   ```sh
   dotnet run --project samples/KernelBoot -- OUT/unkernel.cil.dll [--initrd initramfs.cpio] [--cmdline "..."]
   dotnet run --project samples/KernelBoot -- OUT-SMP/unkernel.smp.cil.dll --cpus 4 --cmdline "console=hvc0 kw.smp=boot"
   ```

   `Rilica.Runtime.dll` must be beside the kernel's assembly.

## For Rulidot's host

```sh
eng/kernel/rulidot/build.sh --rulidot RULIDOT --unkernel UNKERNEL --linux LINUX --out OUT --sections RULIDOT/kernel/unkernel.wasm
rulidot --kernel OUT/kernel/unkernel.wasm            # this file does not need to exist: the assembly beside it is the kernel
rulidot --kernel OUT/kernel/unkernel.wasm --cpus 4

# The same kernels with C# libraries linked into them (Libraries of C#, below)
eng/kernel/rulidot/build.sh ... --module Rulidot.Kernel.Samples.dll --module Other.dll

# Kernels whose stack traces name the C file and line (With the lines of the source, below)
eng/kernel/rulidot/build.sh ... --debug

# Kernels for machines of at most 4 GiB, which run 4% fewer instructions (Speed, below)
eng/kernel/rulidot/build.sh ... --max-memory 4294967296

# Kernels that LLVM optimized as one module, which run 2.6% fewer instructions and have 40% more code (Speed, below)
eng/kernel/rulidot/build.sh ... --lto
```

`OUT/kernel/unkernel.cil.dll` and `OUT/kernel/unkernel.smp.cil.dll` correspond to the files of the same names in
Rulidot's `kernel/`: saved kernel assemblies that contain the kernel's description, so a machine starts from them alone.
Rulidot finds them where it looks for `kernel/unkernel.wasm`, or where `--kernel` says that file would be. The sources
(`UNKERNEL`, `LINUX`) are those of the steps above; `RULIDOT` is a checkout of Rulidot.

The script does what Rulidot's `eng/build-kernel.sh` and `eng/update-kernel.sh` do, with Rilica in place of `wasm-ld`,
`wasm-opt`, the module linker's rewriting, and Rulidot's WebAssembly compiler:

| Step | What it does |
|---|---|
| Rulidot's side | `dotnet build eng/kernel-modules`: Rulidot's runtime, its module linker, and the assemblies of the kernel's CPU for guest code and of the input, Ethernet, and vsock drivers |
| The libraries (`--module`) | `rilica modules`: the providers of their hooks and of their input driver, and the list of the hooks for the kernel's side |
| The CPU's imports | The module linker's `--emit-cpu`, compiled as one with [modules.c](../eng/kernel/rulidot/modules.c) to bitcode, for each kernel; for libraries with hooks, also their list and [hooks.c](../eng/kernel/rulidot/hooks.c) |
| The kernels | `eng/kernel/build.sh` twice, with `rilica compile --host rulidot --rulidot-runtime Rulidot.Runtime.dll --provider Rulidot.Kernel.Cpu.dll --provider Rulidot.Kernel.Modules.dll --custom-section unkernel.initrd=...` (and a `--provider` for each one that the libraries have); the SMP kernel with `--state instance` |
| The merge | ILRepack (Rulidot's own tool for it) merges the provider assemblies, the libraries, and `Rilica.Runtime` into each kernel's assembly |

[An assembly for Rulidot's host](design/compiler-packaging.md#an-assembly-for-rulidots-host) describes the format that
the host requires. The host also needs three things from the kernel, none of which changes the kernel's sources:

- **The functions through which the host talks to the kernel's side of each part.** For each of the import modules
  `rulidot_cpu`, `rulidot_input`, `rulidot_net`, and `rulidot_vsock`, the kernel exports `M_words`, `M_option`,
  `M_text`, and `M_close`, which call the part's `Option`, `Text`, and `Close` with a page of the kernel's memory.
  Rulidot's module linker writes them into the WebAssembly module (`--link-builtins`). Here they are C
  ([modules.c](../eng/kernel/rulidot/modules.c)), compiled into the object of the CPU's imports so that the linker
  includes them.
- **The initramfs, the command line, and the data disk.** A kernel file carries them in custom sections
  (`unkernel.initrd`, `unkernel.cmdline`, `unkernel.datadisk`), and so does the description. The script takes them from
  files or from a kernel file (`--sections`; `rilica section FILE NAME` writes one).
- **Its own banner.** A snapshot is tied to the kernel by `linux_banner`. The linker's name in it
  (`Rilica 0.1.0 LLD 22.1.8`) distinguishes it from the WebAssembly kernel of the same sources.

The assemblies only work with the `Rulidot.Runtime` of the same checkout: the host accepts a kernel's assembly only if
it matches the source of its own compiler, whose hash the runtime contains. After a change to that source, repeat the
last two steps (`rilica compile OUT/up/vmlinux ...` and the merge), which takes seconds.

### Libraries of C#

Rulidot links C# libraries into a kernel (its `docs/kernel-modules.md`):

- A public static method `int M(Span<byte> output, long monotonicNanoseconds)` with `[KernelInit]` runs once while the
  kernel initializes, and what it writes becomes a line of the kernel's log.
- The same kind of method with `[ProcFile("name")]` provides the content of the read-only file `/proc/name`.
- A class with `[KernelInput]` replaces the kernel's standard input driver.

Rulidot's module linker (`eng/kernel-modules --module FILE.dll`) rewrites the kernel's WebAssembly module for them. Here
the same libraries, unchanged, are given to the build with `--module FILE.dll` (repeatable) and linked through providers
and C:

```sh
rilica modules LIBRARY.dll... --api Rulidot.Kernel.Modules.dll --output DIR
```

| Output | Content |
|---|---|
| `DIR/Rulidot.Kernel.Hooks.dll` | The provider of the import module `rulidot_modules` (`Rulidot.Kernel.Generated.Hooks`): its `Open()` returns Rulidot's `ModuleImports` with a delegate for each hook. Written if a library has a hook |
| `DIR/hooks.h` | The hooks for the kernel's side: the size of a hook's buffer, and a macro that lists every hook with its number, and a file with its name |
| `DIR/Rulidot.Kernel.InputFactory.dll` | The provider of `rulidot_input` that opens Rulidot's `InputImports` with the library's driver (`Rulidot.Kernel.Generated.InputFactory`). Written if a library has the driver |

- **Hooks are discovered in the same way as by Rulidot's linker**, so a library has the same files whichever way its
  kernel is built: libraries in the given order, their types by name, and a type's methods in declaration order. A
  hook's number is its position in that order. The libraries are read, not loaded. Anything that cannot be linked is an
  error that names it: a hook with a different signature or on an inaccessible type, a file name that procfs would
  reject or that is used twice, two drivers, or a library with nothing to link.
- **The providers are the same as those that Rulidot's linker generates**, with the same names. They open classes of
  `Rulidot.Kernel.Modules.dll`, not of their own assembly: a provider's `Open()` may return an object whose class is in
  another assembly, which is also given as a provider's assembly or lies beside the provider's. Each contains the hashes
  of the libraries it was made from, so changed code in a library results in a different compilation
  (`rulidot.modules`).
- **The driver's provider comes after the standard one.** `Rulidot.Kernel.Modules.dll` names the standard driver's
  provider for `rulidot_input`, and a later `--provider` for a module replaces an earlier one.
- **The kernel's side is C** ([hooks.c](../eng/kernel/rulidot/hooks.c), compiled after `hooks.h` into the object of the
  CPU's imports), where Rulidot's linker writes functions into the module and puts one of them in the table in place of
  `proc_version_init`.
  - It is a separate initcall in `.initcall5s.init` (`fs_initcall_sync`), which the kernel's linker script places like
    any other: after every initcall of the level at which the kernel creates its own procfs files, regardless of link
    order, and before the initramfs is unpacked.
  - It runs the initialization hooks in numeric order (`rulidot_modules.Invoke(number, buffer, ktime_get())` with a
    buffer on the stack, and `_printk("%s\n", buffer)` for a line), then creates the files
    (`proc_create_single_data(name, 0444, ...)`). Reading a file calls its hook and passes the output to `seq_write`.
  - Every file has its own function, so the code depends on no kernel structure and no kernel header: the four functions
    are declared as the kernel declares them. `rulidot_modules_words`, `_option`, `_text`, and `_close` exist as for the
    other parts.
- **A file's name is a string in the kernel's data.** With Rulidot's linker the kernel asks its host for it
  (`rulidot_modules.Name`). The provider still has the names, but the kernel does not ask.
- **The build number depends on the libraries.** Rulidot's linker rewrites the number in the linked module's data. Here
  it is passed to Kbuild: `KBUILD_BUILD_VERSION` is twelve digits of a hash of the environment's value, the list of the
  hooks, and the libraries. The banner, which snapshots are matched by, therefore differs from that of a kernel without
  libraries or with others.

## How the pieces of the build are answered

| The build needs | Answer |
|---|---|
| An object for each C file | Bitcode: the `clang` of the toolchain directory adds `-emit-llvm` when compiling C to a WebAssembly object. Not for `-S` (Kbuild reads constants from that assembly), not for `scripts/mod` (Kbuild reads the target's format from `empty.o`), and not for other targets (the vDSO) |
| The linker's kind and version | `Rilica 0.1.0 LLD 22.1.8`: Kbuild recognizes GNU ld and LLD, and takes the word after `LLD` as the version |
| Whether the linker has an option (`ld-option`) | An option that wasm-ld does not have is refused, as wasm-ld does |
| `vmlinux.o` (`ld -r`) | An empty WebAssembly object. modpost and `nm` accept it; the final link does not use it (no LTO) |
| The final link | Links, so that an undefined symbol or a misplaced section stops the build, and writes the bundle |
| `System.map` (`nm -n vmlinux`) | The bundle's symbol map: data and the script's symbols with their addresses, and functions with their numbers in the table |
| `vmlinux.map` (`-Map=`, with `CONFIG_VMLINUX_MAP`) | The map of the link, with the columns of wasm-ld's: every piece of data with its module and its symbols ([The linker](design/ir-and-linker.md#the-linker-rilicalinker)) |
| `vmlinux` from `vmlinux.unstripped` (`objcopy`) | A copy: a bundle has no section to strip |
| The assembly files (`entry.S`, `head.S`, `usr/initramfs_data.S`, the vDSO's image) | Assembled as before; the linker reads the objects ([Objects of WebAssembly](design/ir-and-linker.md#objects-of-webassembly-rilicawasm)) |
| `global.get current` in inline assembly | A register global of the compiled program |
| `--shared-memory` (the SMP kernel) | Kept in the bundle: atomic operations are compiled as such, and the link defines `__wasm_init_memory_flag`, the word that guards the memory's initialization, after the kernel's data (the kernel asks its host for its address and reserves it) |
| `--max-memory` | Kept in the bundle, for the program description that a host reads |

## What was measured

On one x64 Linux host (4 cores) with clang 18.1.3 and .NET 11, in December 2026; Linux 7.3.8, unkernel `8a09fc1`, and
Rulidot's patches of `6c645e2`.

| | UP | SMP |
|---|---|---|
| Modules linked | 1,159 | 1,207 |
| Functions compiled | 23,412 | 25,082 |
| Functions in the table | 7,646 | 8,145 |
| Imports | 99 | 103 |
| End of the data (`_end`) | 0x1e43d0 | 0x27b750 |
| CIL | 11.0 MB | 12.5 MB |
| The assembly | 13.3 MB | 15.0 MB |
| Locals per method, maximum (average) | 165 (8.6) | 165 (8.4) |
| Link and compile (`rilica compile vmlinux`) | 7 s; 4.6 s with the tool compiled ahead of time | 8 s; 5.2 s |

- The table's 7,646 functions and the 99 imports match the WebAssembly kernel of the same sources (its element segment,
  and its imports without the twelve that Rulidot's module linker adds). `.rodata` begins at 0x1c000 in both. Other
  addresses differ because a different version of clang compiled the sources; with the same clang they are identical
  ([Built by clang 22](#built-by-clang-22)).
- The JIT compiles every method of both kernels. No method reaches a limit at which the JIT stops optimizing (60,000
  bytes of IL, 2,000 locals), so none is split.
- The tool writes the same file, byte for byte, whether it was compiled ahead of time or runs under the JIT, for either
  format.
- Both kernels boot on `samples/KernelBoot` until `Run /init as init process` and the first call of the CPU contract's
  `Run`.
  - The UP kernel gets there in 0.5 s with 24 tasks and 155 switches.
  - The SMP kernel is compiled with its state as an object and with `Interlocked` atomic operations. It boots on 1, 2,
    and 4 CPUs (`--cpus 4 --cmdline "console=hvc0 kw.smp=boot"`: `smp: Brought up 1 node, 4 CPUs`) in 0.6 s. Each CPU is
    an instance of the kernel's code with its own tasks on the one memory. Twelve of twelve boots on 4 CPUs succeeded.

## Built by clang 22

Rulidot builds its kernel with clang 22. The same was done here: clang 22.1.8 (from apt.llvm.org, the commit that
unkernel pins for its own toolchain), `eng/kernel/rulidot/build.sh --llvm-bin /usr/lib/llvm-22/bin`, on the same
machine, with unkernel `8a09fc1` and Rulidot at `6a1170a`.

| | UP | SMP |
|---|---|---|
| Modules linked | 1,159 | 1,207 |
| Pieces of data (placed ones; the script discards the others) | 22,423 (22,262) | 24,098 (23,922) |
| Functions compiled | 23,438 | 25,109 |
| Functions in the table | 7,646 | 8,145 |
| Imports (including the twelve of `modules.c`) | 111 | 115 |
| Exports | 87 | 90 |
| End of the data (`_end`) | 0x1e4fb0 | 0x27b730 |
| CIL | 10.6 MB | 11.9 MB |
| The assembly, merged | 15.9 MB | 17.4 MB |

- **One compiler feature was missing**: clang 19 and later emit a three-way comparison as one intrinsic (`llvm.ucmp`,
  `llvm.scmp`), which the kernel uses seven times. The kernel needed no change. Rilica's tests pass with either clang
  (`RILICA_CLANG` names the one they compile with).
- **Compared with Rulidot's own kernel file** (`kernel/unkernel.wasm`, built by Debian's clang 22), it has the same
  imports, the same exports except the table's own, the same memory and table sizes, and the same five exported
  addresses (`linux_banner` 0xe80b0, `kw_tcp_relay_v1` 0xe67a8, `kw_prof` 0xf3d80, `wasm_host_irqs` 0x193200, `_end`
  0x1e4fb0).

### Against wasm-ld

The same sources were built twice with the same clang, configuration, and stamps: by unkernel's own build
(`kernel/build.sh`: WebAssembly objects, linked by its wasm-ld, LLVM 22.1.8 with the patches that give it linker
scripts), and by Rilica's. Both links wrote a map (`CONFIG_VMLINUX_MAP=y`), and the two were compared:

```sh
rilica map OUT/up/vmlinux --compare WASM/kernel/vmlinux.map      # exits with 1 when the layouts differ
```

| | UP | SMP |
|---|---|---|
| Pieces of data in both maps (a module's section) | 22,262 | 23,922 |
| ... at the same address with the same size | 22,262 | 23,922 |
| Symbols in both maps | 24,004 | 25,988 |
| ... at the same address | 24,004 | 25,988 |
| The end of the laid-out memory | 0x1e4fb0 | 0x27b734 |
| Bytes of memory before the kernel runs | 1,986,480 | 2,602,804 |
| ... that differ | 6,119 | 6,533 |
| ... in pointers to functions | 5,180 (5,092 pointers) | 5,594 (5,456) |
| ... in the BPF interpreter's table of labels | 405 | 405 |
| ... in the banners | 534 | 534 |

- **Every piece of data and every symbol is where wasm-ld puts it**, in both kernels. Only wasm-ld lists one zero-size
  piece (`.globals` of `entry.o`) and the labels inside the two pieces that come from assembly files (`kw_vdso_start`,
  `__irf_start`, and their ends), which Rilica lists under a separate name.
- **The memory is the same except for three things.** (It was compared by a throwaway script: wasm-ld's data segments at
  the addresses of its map against `rilica map --image`.)
  - A function pointer is the function's number in the table, and the two linkers number the same 7,646 (8,145)
    functions in a different order ([The linker](design/ir-and-linker.md#the-linker-rilicalinker)). Every pointer that
    differs names the same function in both.
  - The BPF interpreter's jump table holds label addresses, which each compiler numbers for itself.
  - The banners name the linker.
- **The banner's length affects the layout.** `linux_banner` names the linker, and wasm-ld's name is 71 characters
  longer than `Rilica 0.1.0 LLD 22.1.8`. For the comparison, the host name of Rilica's build (`KBUILD_BUILD_HOST`) was
  lengthened by the same amount; otherwise everything after the banner moves.
- **The comparison found two differences, both fixed** ([The linker](design/ir-and-linker.md#the-linker-rilicalinker)).
  At first 2,068 of the UP kernel's pieces were at other addresses: the patterns of one list
  (`*(.init.rodata .init.rodata.*)`) were processed one after another instead of as one, and the kernel's empty locks,
  which clang emits as undef, were placed in data, while LLVM's back end puts them in zeroed data.

## On Rulidot's host

Checked with an unchanged Rulidot at `6c645e2` on the same machine, with the two assemblies from
`eng/kernel/rulidot/build.sh`. Building both kernels from scratch takes 8 minutes; with the C files already compiled,
linking, compiling, and merging a kernel takes 20 seconds.

| | UP | SMP |
|---|---|---|
| Imports (including the twelve of `modules.c`) | 111 | 115 |
| Exports | 87 | 90 |
| The description (including 1.6 MB of initramfs) | 3.0 MB | 3.1 MB |
| The assembly, merged | 16.2 MB | 18.0 MB |

- **Rulidot's CLI** runs a machine from the assembly alone (`--kernel OUT/kernel/unkernel.wasm`, a file that does not
  exist): the kernel boots, `/init` and the base shell run on the kernel's CPU for guest code, and `--exec` runs a
  program over vsock (`Linux unkernel 7.3.8-rilica ... aarch64 Linux`). With `--cpus 4` it uses the SMP kernel's
  assembly, and four CPUs run guest programs. With `--precompile`, crossgen2 compiles the assembly and the machine runs
  the image.
- **Rulidot's integration tests** (`tests/Rulidot.Test`, 177 tests).
  - On Rulidot's own kernel, 160 pass and 17 are skipped (this machine lacks what they need).
  - On a copy of the checkout whose `kernel/` has the two assemblies of this build and no kernel file, **131 pass**, 15
    fail, and 31 are skipped. The 15 failures and the 14 additional skips are tests of the WebAssembly kernel file and
    of Rulidot's compiler for it: they read `kernel/unkernel.wasm`, compile from it (a kernel compiled at startup,
    checked memory, functions split), or look for marks that that compiler leaves in its assembly.
  - Everything that runs a machine on a saved kernel assembly passes: guest programs and the shell, the devices, host
    commands, input, the managed devices, file systems and network, sound, snapshots, the machine's lifecycle, more than
    4 GiB of memory, and the SMP kernel on several CPUs.
  - In that copy, four checks were removed that read the kernel file only to determine whether it contains an SMP
    kernel, has 64-bit memory, or is current, so that the tests behind them ran: programs on every CPU, a snapshot of
    several CPUs, a machine of more than 4 GiB, and a kernel taken over by the next machine.
- **Rulidot's runtime** opens the description and binds the assembly (`WasmCompiler.OpenKeptModule`, `Load`), finds
  every function's method by its number (23,538 and 25,213), and has the types' numbers as their positions. Its JIT
  compiles every method of the generated types (23,637 and 25,398, none refused).
- **C# libraries** (with Rulidot at `6a1170a`).
  - Both kernels were built with `--module Rulidot.Kernel.Samples.dll`, Rulidot's own example (115 and 119 imports, 91
    and 94 exports: four more, those of `rulidot_modules`), and boot on Rulidot's CLI on one CPU and on two.
    `/proc/rulidot_hello` and `/proc/rulidot_clock` exist with mode 444 and are readable, the clock advances, and the
    kernel's log has `Rulidot C# example initialized` once.
  - Rulidot's own test of such a kernel (`KernelModuleTests.ProcFilesRunInTheSavedKernelAndSurviveRestore`, for one CPU
    and for two) passes unchanged with the two assemblies at `artifacts/kernel-modules/`. It covers the assembly's
    bindings, the files, and a snapshot with its restore.
  - The build number is `#21010b79fb4b`, against `#1` for the kernel without libraries. That kernel refuses the snapshot
    (`saved by another kernel build`), while the kernel with the library restores it.
  - Linking the library into kernels whose C files are already compiled takes a minute for both.
  - With a second library beside the example, one that has a hook of each kind and its own input driver (a keyboard
    under another name), the files and log lines of both libraries exist. A machine with input has that one keyboard
    where the other kernels have Rulidot's keyboard, mouse, and tablet, and a key that the host sends is read from its
    `/dev/input/event0`, on one CPU and on two.
- **Native AOT.** Rulidot's CLI, published as a native executable with the kernels linked into it (`dotnet publish
  src/Rulidot.Cli -r linux-x64 -p:RulidotAot=true`, in the copy of the checkout with these assemblies in `kernel/`),
  builds and runs machines with one CPU and with four, without any other file. An application links a kernel by its
  assembly name, which is the file name including the extension (`unkernel.cil.dll`); the merge names it that way.

### With the kernels of clang 22

Checked again with Rulidot at `6a1170a` and the kernels of [Built by clang 22](#built-by-clang-22), on the same machine,
with Rulidot's own kernel (the unchanged checkout) for comparison.

- **Rulidot's integration tests** (`tests/Rulidot.Test`, now 180). On Rulidot's own kernel, 160 pass and 20 are skipped.
  On these kernels, **131 pass**, 15 fail, and 34 are skipped: the same 131 and 15 as with the kernels of clang 18, with
  the same four checks of the kernel file removed from the copy.
- **Rulidot's container tests** (`tests/Rulidot.Containers.Test`, 236: sandboxes, images, the Docker API and CLI,
  Testcontainers, bundles, networks, storage, the resident agent).
  - On Rulidot's own kernel, 235 pass. On these kernels, **235 pass** and one is skipped (it compares with the kernel
    file), after one change to Rulidot.
  - The change: Rulidot's containers library reads the data disk's template and the kernel's release from the kernel
    file or from a kernel linked into the application, but not yet from a saved assembly alone. Every test that starts a
    sandbox therefore failed because `kernel/unkernel.wasm` was missing (88 of 236). They pass if `SandboxKernel.Module`
    and `Release` read the module that the saved assembly contains (`KernelHost.KeptModule`, nine lines).
  - One timing test (a first container of two CPUs within 10 s) occasionally fails with either kernel when all tests run
    at once on the machine's four cores, and passes alone.
- **The distro images, with the network** (`rulidot --distro alpine|debian [--cpus 4]`, with the images downloaded by
  the CLI; Alpine 3.24 and Debian 13), each on one CPU and on four, and the same on Rulidot's own kernel:

  | Check | Details |
  |---|---|
  | The address | DHCP assigns `10.0.2.15/24`, the route, and the name server |
  | The host through the NAT | A file fetched from a server on the host's `127.0.0.1` (`wget http://10.0.2.2:PORT/`) |
  | Names | `getent hosts example.com` through `10.0.2.3` |
  | The internet | `http://example.com`, and `https://example.com` over TLS with certificates from a mounted host directory (`--mount`, 9P) |
  | A package | `apk add tree` and `apt-get update && apt-get install tree` from the distributions' repositories, and running the program |
  | A forwarded port | A server in the guest answers the host on `--forward HOSTPORT:GUESTPORT` |

  All of it works on these kernels as on Rulidot's own. A run of everything took:

  | | These kernels | Rulidot's own kernel |
  |---|---|---|
  | Alpine, one CPU | 3.0 s | 3.4 s |
  | Alpine, four CPUs | 3.8 s | 4.1 s |
  | Debian, one CPU | 12 s | 11 s |
  | Debian, four CPUs | 15 s | 14 s |

  These are single runs, and most of the time is the network.

## With the lines of the source

`eng/kernel/rulidot/build.sh --debug` builds both kernels with source lines
([The lines of the source](design/compiler-codegen.md#the-lines-of-the-source)): the kernel's C files are compiled with
clang's `-g`, `rilica compile --debug embedded` puts the PDB into the assembly's file, and ILRepack carries it into the
merged assembly with the lines of the C# parts. Rulidot is unchanged: the runtime's stack traces then name the C file
and line of the kernel's frames. For its own stack dump the kernel asks the host for one (`show_stack`, through the
import `wasm_dump_stacktrace`). For example, `dmesg` shows this after `echo t > /proc/sysrq-trigger` (`LINUX` is the
kernel source tree):

```
Call trace (host):
   at System.Environment.get_StackTrace()
   at Rulidot.Host.KernelHost.DumpStackTrace(Int64 buf, Int64 max) in RULIDOT/src/Rulidot.Host/KernelHost.cs:line 1397
   at Wasm.State.wasm_dump_stacktrace(Int64, Int64)
   at Wasm.F0.show_stack(Int64, Int64, Int64) in LINUX/arch/wasm/kernel/process.c:line 525
   at Wasm.F0.sched_show_task(Int64) in LINUX/kernel/sched/core.c:line 8519
   at Wasm.F0.show_state_filter(Int32) in LINUX/kernel/sched/core.c:line 8564
   at Wasm.F5.sysrq_handle_showstate(Int32) in LINUX/drivers/tty/sysrq.c:line 305
   at Wasm.F5.__handle_sysrq(Int32, Int32) in LINUX/drivers/tty/sysrq.c:line 611
   at Wasm.F5.write_sysrq_trigger(Int64, Int64, Int64, Int64) in LINUX/drivers/tty/sysrq.c:line 1228
   at Wasm.F3.proc_reg_write(Int64, Int64, Int64, Int64) in LINUX/fs/proc/inode.c:line 342
   at Wasm.F2.vfs_write(Int64, Int64, Int64, Int64) in LINUX/fs/read_write.c:line 687
   ...
```

Checked with Rulidot at `6a1170a`, clang 18.1.3 and .NET 11 on x64 Linux:

| | UP | SMP |
|---|---|---|
| Methods with lines | 23,421 | 25,089 |
| Sequence points (runs of code from one line) | 271,783 | 295,978 |
| Source files | 1,272 | 1,351 |
| The PDB | 1.65 MB | 1.79 MB |
| The assembly, merged: with lines (without) | 16.8 MB (15.8 MB) | 18.4 MB (17.4 MB) |

- Every line in the trace above is that of the call that the frame is at: `sysrq.c:611` is `op_p->handler(key);`,
  `core.c:8564` is `sched_show_task(p);`, `inode.c:342` is `rv = pde_write(pde, file, buf, count, ppos);`.
- The trace is the same on the SMP kernel with two CPUs, and with the kernel precompiled by crossgen2 (`--precompile`),
  which keeps the lines.
- Source lines do not change the code that Rilica generates: from the same bitcode, all methods are byte-identical with
  and without `--debug`, and the compilation has the same identity.
- clang's `-g`, however, can change the bitcode. With clang 22.1.8 the kernel's IR has the same functions, blocks, and
  instructions of each kind with `-g` and without (`rilica inspect vmlinux.a`). With clang 18.1.3 it has two functions
  and eleven instructions fewer: a dozen of 23,400 functions differ (`add_grhead` is inlined into `add_grec`, the LZ4
  decompressor's code is laid out differently). A kernel with lines built by clang 18 is therefore not identical,
  instruction for instruction, to the kernel without them. The data is the same, with every symbol at the same address.
- The kernel's buffer for the host's trace is 2,000 bytes (`WASM_STACKTRACE_MAX_SIZE`), which full paths fill after
  about ten frames. clang's `-fdebug-prefix-map=LINUX=.` makes the paths relative to the tree (tested with a small
  program, not with a kernel).
- Source lines are off by default. They add a megabyte to each assembly and make the bitcode that the build keeps ten
  times larger (a bundle of 253 MB instead of 26 MB), which `rilica compile` takes 3 s longer to read (10.2 s instead of
  7.2 s for the UP kernel; writing the lines takes at most 0.3 s of that).

## Speed

Compared with Rulidot's own kernel of the same sources (clang 22, `wasm-opt`, Rulidot's compiler), on the same machine.

**Startup.** A machine booted to the base shell that runs one program (`--exec true`, median of seven or nine runs). The
differences between the Native AOT times are within the variation between runs:

| | This kernel | Rulidot's own |
|---|---|---|
| Compiled by the JIT, one CPU | 1.01 s | 1.13 s |
| Compiled by the JIT, four CPUs | 1.60 s | 1.88 s |
| Native AOT executable, one CPU | 71 ms | 66 ms |
| Native AOT executable, four CPUs | 133 ms | 144 ms |

**The kernel's own work** is measured by [eng/bench/kbench.sh](../eng/bench/kbench.sh): a guest program without a C
library that times twelve paths (`getppid`, `read` and `write` of a byte, `stat`, `open` and `close`, `mmap`, page
faults, a pipe, a switch between two processes, `fork`, a file on tmpfs), run in the base shell of each subject in
turns. The table shows the time of this kernel relative to Rulidot's own (geometric mean over the twelve paths, of the
minimum of nine runs and of their medians):

| | Minimum | Median | Before functions were inlined |
|---|---|---|---|
| Native AOT with a profile of each kernel, one CPU | 0.97 | 0.96 | 0.98, 0.98 |
| Native AOT with a profile of each kernel, two CPUs | 0.98 | 0.98 | 0.99, 0.98 |
| Native AOT without profiles, one CPU | 0.96 | 0.96 | 1.00, 1.00 |

One run differs from the next by a few percent on a quiet machine and by more on a busy one (an earlier round of these
numbers had a minimum of 0.85 with a median of 0.97), and two builds of an executable differ by as much. This kernel is
therefore as fast as Rulidot's own, and a few percent faster in page faults (0.84), `mmap` (0.95), switching between
processes (0.89), and opening a file (0.95).

### What made it faster

[Counted](#counted) has the measurements behind these changes.

| Change | Effect on the twelve paths | Details |
|---|---|---|
| [Inlining](design/compiler-codegen.md#inlining) of small functions and of those with one call | 4% less time without a profile, 1 to 2% less with one | [Inlining, at most 4 GiB, and `--lto`](#inlining-at-most-4-gib-and---lto) |
| [Field offsets added after the mask](design/compiler-memory-and-calls.md#displacements-and-masked-pointers) | 11% less time: from 1.16 times Rulidot's own to 1.03, without profiles | |
| [Offsets of masked pointers kept](design/compiler-memory-and-calls.md#displacements-and-masked-pointers) | 0.8% fewer instructions in up to 1% fewer cycles, in the kernel that masks | [Two jumps and kept offsets](#two-jumps-and-kept-offsets) |
| [A branch on two conditions](design/compiler-codegen.md#a-branch-on-two-conditions) as two jumps | 1.5 to 1.8% fewer instructions; 2% fewer cycles in the kernel for at most 4 GiB | [Two jumps and kept offsets](#two-jumps-and-kept-offsets) |
| [A branch on a comparison](design/compiler-codegen.md#a-branch-on-a-comparison), the exchange on one CPU, and rotations | 0.5% fewer instructions, 5% less CIL | [Comparisons, exchanges, and rotations](#comparisons-exchanges-and-rotations) |
| Writing the first byte of a new page before clearing or copying it | A page fault takes 599 ns instead of 874 | [Page faults of the host](#page-faults-of-the-host) |

Two options make the kernel faster still, at a price:

- **`--max-memory 4294967296`: a memory of at most 4 GiB needs no mask**
  ([The width of a pointer](design/compiler-memory-and-calls.md#the-width-of-a-pointer)). The kernel's link says that
  its memory may be 1 TiB, so every pointer is masked to what the memory reserves. For a machine of at most 4 GiB the
  mask is the low 32 bits: the kernels truncate the pointer and load no mask, which is 3.9% fewer instructions. Rulidot
  then gives the kernel at most 4 GiB (`--mem 8192`: "this kernel has from 1 MiB to 4096 MiB of memory"), so this is an
  additional kernel beside the one for any memory, and not the default.
- **`--lto`: LLVM optimizes the kernel as one module**
  ([Link-time optimization](design/ir-and-linker.md#link-time-optimization)). The kernel's files are compiled one by
  one, and a function is only inlined into callers in its own file. With `--lto`, LLVM links the kernel's 1,154 modules
  into one and runs its `-O2` passes over it before Rilica compiles the kernel: 2.6% fewer instructions, and fewer in
  each path. The kernel has 40% more CIL, and each of the two takes over a minute longer to compile, so it is optional.
  It starts and runs the twelve paths on one CPU and on two; nothing else was tested.

Also relevant for speed:

- **The profile must come from the same kernel.** Rulidot compiles its Native AOT executables with a profile
  (`eng/aot-pgo.mibc`) counted on its own kernel's methods. With that profile this kernel was 8 to 15% slower than
  Rulidot's own, which the profile makes 8% faster. Rulidot's `eng/aot-pgo.cs` creates the profile of whatever kernel
  assemblies are in `kernel/`, including these, unchanged. Run it after putting the kernels there, as
  `eng/update-kernel` does.
- **Barriers** ([Atomic operations](design/compiler-codegen.md#atomic-operations)). In a small function,
  `Interlocked.MemoryBarrier()` takes twice as long as the atomic operation on a stack word that the kernel uses for its
  barriers, so a full barrier is now an atomic operation on a word of the state. The kernel can also be built without
  Rulidot's patch `0012`: its fences are then compiled as fences, and the read and write barriers cost nothing on x64.
  It boots and runs on four CPUs that way; the twelve paths showed no difference.

### With Rulidot's workloads

Rulidot's own benchmark suite shows whether a machine is slower with this kernel than with the one compiled from
WebAssembly. The suite (`eng/bench` of Rulidot) covers the start of a machine and of containers, integer and SIMD loops,
system calls, the shell, Redis, Node.js, .NET, PostgreSQL, a build by the .NET SDK, VP9, the network, 9p, and ext4.
[eng/bench/suite.sh](../eng/bench/suite.sh) runs it on both kernels in turns, for one CPU of guest code and one kind of
executable at a time. The two are worktrees of one Rulidot commit that differ only in `kernel/`, each built by the
suite's runner. A Native AOT executable is compiled with the profile of the kernel that it contains.

The measurement used Rulidot `4608f4a` with the kernels of Rilica `4733e4a` (clang 22.1.8) against the kernel in
Rulidot's repository, on virtual machines of four cores without readable performance counters, each pair of kernels on
one machine. The suite's standard tier has 29 workloads. "This kernel's time" is relative to Rulidot's own: the
geometric mean over all values of a run that are times or rates (rates inverted), each the median of its rounds:

| CPU of guest code | Executable | Guest's CPUs | Rounds | Values | This kernel's time | Marked slower, faster |
|---|---|---|---|---|---|---|
| `jit` | CoreCLR, the kernel precompiled | 1 | 5 | 137 | 1.007 | 0, 1 |
| `jit` | CoreCLR, the kernel precompiled | 2 | 5 | 137 | 0.973 | 2, 2 |
| `jit` | CoreCLR, the kernel left to the JIT | 1 | 5 | 137 | 0.948 | 2, 3 |
| `jit` | Native AOT | 1 | 5 | 137 | 0.990 | 3, 1 |
| `jit` | Native AOT | 2 | 5 | 137 | 1.011 | 1, 1 |
| `il` | CoreCLR, the kernel precompiled | 1 | 5 | 130 | 0.985 | 0, 2 |
| `interpreter` | CoreCLR, the kernel precompiled | 1 | 3 | 130 | 1.007 | 0, 0 |
| `interpreter` | Native AOT | 1 | 3 | 130 | 1.010 | 0, 0 |

(`il` does not run in a Native AOT executable, the hypervisor needs KVM, which these machines lack, and five of the
workloads are for `jit` only. Rulidot's containers use a kernel precompiled by crossgen2, and so does its command-line
tool with `--precompile`; without it the tool leaves the kernel to the JIT.)

Every workload ran on both kernels in every run. A machine is as fast with this kernel as with Rulidot's own, with each
CPU of guest code and each executable, and somewhat faster where the JIT compiles the kernel. The other differences are
within the variation between runs on such a machine: a value's median of five rounds differs by a tenth between two runs
of one kernel.

- **What the runner marked for precompiled kernels was not reproducible.** It marks a value whose medians differ by more
  than the value's threshold and twice the spread, and by a rank test.
  - Marked slower, apart from `count` below: a pipe of two programs on Debian with two CPUs (1.09), and with Native AOT
    a loop of Node.js's zlib (1.12) and two of .NET's vector loops (1.66 and 1.91). Ten rounds of only those workloads
    gave 0.99, 0.97, 1.00, and 0.99, none marked. The vector loops take one of two times (95 or 155 ms), varying between
    runs, on either kernel: the slower one occurred on this kernel four times in five in the first run, and on Rulidot's
    own in the other.
  - Marked faster: a build by the SDK (0.93), an echo through the relay (0.91), small files over 9p (0.88), `stat`
    (0.88), and the first start of a container (0.89).
  - Three rounds mislead more: the string loops of `kv` were 1.24 with the interpreter and Native AOT, because of two
    slow rounds of the three, and 0.99 to 1.05 in ten.
- **`count` with two CPUs is not a valid value.** The workload counts the host's instructions of a guest program, and
  its report reads the line of the first CPU. With two, the program runs on the second in some rounds, and the value is
  400 million instead of 13,912 million. Two of the marks with two CPUs come from this, one in each direction.
- **Over the seven runs with a precompiled kernel**, the median over the values of the geometric mean of each value's
  ratios is 1.001.
  - Faster in every run: the start of a machine with Ethernet (0.85, in the four runs that have it), `stat` (0.90), and
    removing files on ext4 (0.91).
  - Slower in every run: `sort` and `uptime` in the base shell (1.07 both) and sending over Ethernet (8% less).
  - With the rounds of all runs combined, a rank test distinguishes each of the six from chance (p 0.0001 to 0.03).
    Measured again on one machine, the three slower ones were not slower: ten rounds of the two shell commands gave 1.10
    and 0.93, with rounds a quarter apart, and Ethernet sent 3% and 1% more in two sets of ten. The two shell commands
    should be measured again on a quiet machine.
- **Where the JIT compiles the kernel** (the third row: Rulidot's command-line tool without `--precompile`):
  - System calls take 0.84 of their time (`fork` 32 instead of 50 µs, `stat` 323 instead of 479 ns; `mmap` and
    `sched_yield` are marked, and a string loop of `kv` that does no kernel work), Redis 0.83, and the start of a
    machine 0.86 (0.96 s instead of 1.12 s).
  - Rulidot's own kernel is slower there than precompiled, where `fork` takes 39 µs: its largest functions exceed what
    the JIT optimizes and are compiled in parts, while this kernel has none that large
    ([What was measured](#what-was-measured)).
  - Two values are slower, and were again in ten rounds: the first snapshot that a process takes of a machine, 36 ms
    instead of 24 ms (compiled ahead, 20 against 19 ms, and 10 against 10), and `npm --version` in Node.js's container,
    1.15 and then 1.14 (0.93 to 1.06 in the seven other runs).
  - The network transfers, 1.11 and 1.14 in the run, were 0.92 and 0.98 in ten rounds.
- **Right after startup, the JIT has more of this kernel to compile.**
  - A run of the twelve paths ([eng/bench/kbench.sh](../eng/bench/kbench.sh)) in a machine that has just started, four
    seconds from the start of the process to its end, took 1.09 times as long with this kernel at the median of 69
    starts of each in turns (p 0.007 by a rank test), with nearly equal minimums (0.98 to 1.07 in the five sets that
    make up the 69).
  - Precompiled, the same run gives 1.00 for the minimum and 0.99 for the medians, and with the JIT's tiers off 1.02 for
    both.
  - The JIT compiled 7,216 methods in such a run, against 6,423 with Rulidot's own kernel (whose WebAssembly was
    processed by `wasm-opt`, which inlines), and had promoted 845 of them to its optimizing tier by the end, against
    1,172: more of the code is still in its first version.
  - A start is fast or slow as a whole on either kernel, so a few starts say little. With the paths run three times per
    start the medians were 1.07, 1.20, and 1.15 (eight starts each; minimums 1.02, 1.00, and 0.99). With twelve times
    per start they were between 0.76 and 1.25, below 1 in eight of the twelve (six starts each).

### Counted

Those times cannot resolve a change of a few percent, but the number of instructions that the processor runs can.
`eng/bench/kbench.sh --count` runs each subject through [eng/bench/count.c](../eng/bench/count.c). It reads the
processor's counters (`perf_event_open`: Linux, and a machine that lets a user read them, which many virtual machines do
not) for every thread of the host, in user mode, and attributes the counts to each line of the benchmark when it
arrives. For each path it prints the instructions of an operation, its cycles, its branches, and the mispredicted
branches: every subject's median, its spread between runs (the maximum minus the minimum, relative to the median), and
the ratio to the first subject.

The measurements in this section ran on another machine (a Ryzen 7 255 with 16 threads; Ubuntu 26.04 under WSL2, whose
guests have the counters; Ubuntu's clang 22.1.2 and .NET 10.0.16), with Rulidot at `6a1170a` and the JIT's tiers off.
First, seven runs in turns of this build's kernel, of the same kernel once more, and of Rulidot's own:

| | Instructions per operation | Spread between runs | The same kernel again | Rulidot's own |
|---|---|---|---|---|
| `getppid` | 783 | 0.01% | 1.000 | 1.012 |
| `read` of a byte | 1,290 | 0.01% | 1.000 | 1.003 |
| `write` of a byte | 1,008 | 0.01% | 1.000 | 1.003 |
| `stat` | 5,400 | 0.01% | 1.000 | 1.033 |
| `open` and `close` | 6,752 | 0.01% | 1.000 | 1.032 |
| `mmap`, a touch and `munmap` | 18,082 | 0.09% | 1.000 | 1.094 |
| A page fault | 4,957 | 0.05% | 1.000 | 1.025 |
| A byte through a pipe | 3,664 | 0.01% | 1.000 | 0.999 |
| 32 KiB through a pipe | 27,625 | 0.60% | 1.000 | 1.025 |
| A switch between two processes | 24,642 | 0.51% | 1.000 | 1.308 |
| `fork`, `exit` and `wait` | 152,531 | 4.77% | 1.001 | 1.059 |
| A page of a file on tmpfs | 5,052 | 0.04% | 1.000 | 0.998 |
| Geometric mean | | | 1.000 | 1.046 |
| Whole run, with startup and warm-up (millions) | 29,652 | 0.09% | 1.000 | 1.100 |

- **What the instruction counts can resolve.** The same kernel against itself gives 1.000 in the instructions of every
  path but `fork`, and so does another build of the same sources from scratch (three runs). A change of a tenth of a
  percent shows in nine paths, and one of a percent in the larger pipe and the switch. `fork` varies by 3 to 5% between
  runs on this kernel (0.4% on Rulidot's own). Branch counts are as stable as instruction counts. The cycles of a path
  vary by 1 to 69% and its mispredicted branches by 6 to 74%, so the effect of code layout on them takes many runs to
  see.
- **What the times can resolve.** For the same two builds, not counted and with the JIT's default settings, the medians
  of a path in seven runs are 0.92 to 1.04 of each other. `stat` and `open` have two speeds (`stat` took 288 ns in one
  run of the fourteen and about 500 ns in the others).
- **Instructions are not time.** Rulidot's own kernel runs 4.6% more instructions over the twelve paths, and 31% more
  for a switch between two processes, which takes 3% longer on it (8,109 against 7,882 ns, the minimum of seven runs
  that were not counted). The page fault was the opposite: 876 ns on this kernel against 623 ns on Rulidot's own, with
  2% fewer instructions. The cause was not in what the host runs in user mode but in the
  [host's own page faults](#page-faults-of-the-host): the processor's user-mode counters do not show them, but the
  kernel's count of a thread's faults does.
- **Counting makes the times longer**, which the script's table says: a switch between two processes took 52 µs instead
  of 8 µs, `fork` 108 µs instead of 25 µs, and this kernel's page fault 1.6 µs instead of 0.9 µs. The processor's
  counters are saved and restored with each of the host's threads, which is presumably slow under WSL2; paths that stay
  in one thread take as long as before.
- **The JIT's tiers are off when counting** (`DOTNET_TieredCompilation=0`, unless the environment sets the variable).
  With tiers, five runs of a path differed by up to 68% in their instructions (`read` 37% and `write` 41% on Rulidot's
  own kernel, `stat` 68% on this one), and stayed within 1% for only three of the twelve paths on Rulidot's own kernel
  and five on this one. The JIT recompiles a method in the background after it has been called for a while, and that
  work, and the slower code before it, fall into one path or another. With the tiers off a method is compiled once,
  fully, at its first call, which happens in the warm-up. The times are not worse, and some are better: `getppid` took
  36 instead of 46 ns, and `stat` ran at its faster speed in every run.
- **The program pauses after each line** (`kbench 20`: 20 ms). A line is counted when it arrives, a moment after it was
  written; without the pause, whatever the next path has done by then is attributed to the previous path. A sleeping
  machine runs about 25 million instructions a second (measured by comparing a run that sleeps for 8 s with one that
  sleeps for 4 s), so a pause is half a million of them, while a path is 160 to 2,000 million.

#### Inlining, at most 4 GiB, and `--lto`

The same linked kernel compiled four ways: as above; with inlining ([Inlining](design/compiler-codegen.md#inlining));
with inlining and for at most 4 GiB of memory (`--max-memory 4294967296`,
[The width of a pointer](design/compiler-memory-and-calls.md#the-width-of-a-pointer)); and with both and LLVM's passes
over the kernel as one module (`--lto`, [Link-time optimization](design/ir-and-linker.md#link-time-optimization)).
Instructions per operation relative to Rulidot's own kernel (five runs in turns). These kernels predate
[writing the first byte of a long block first](#page-faults-of-the-host), which makes the rows of the larger pipe and of
the file 1.7% and 0.6% higher:

| | Rulidot's own | As above | Inlined | And at most 4 GiB | And `--lto` |
|---|---|---|---|---|---|
| `getppid` | 792 | 0.989 | 0.991 | 0.986 | 0.948 |
| `read` of a byte | 1,294 | 0.997 | 0.998 | 0.971 | 0.943 |
| `write` of a byte | 1,011 | 0.997 | 0.998 | 0.977 | 0.963 |
| `stat` | 5,576 | 0.968 | 0.952 | 0.893 | 0.866 |
| `open` and `close` | 6,967 | 0.969 | 0.954 | 0.894 | 0.870 |
| `mmap`, a touch and `munmap` | 19,788 | 0.914 | 0.900 | 0.851 | 0.829 |
| A page fault | 5,081 | 0.976 | 0.960 | 0.927 | 0.900 |
| A byte through a pipe | 3,662 | 1.001 | 1.000 | 0.962 | 0.933 |
| 32 KiB through a pipe | 28,318 | 0.976 | 0.976 | 0.936 | 0.912 |
| A switch between two processes | 32,228 | 0.764 | 0.758 | 0.738 | 0.728 |
| `fork`, `exit` and `wait` | 161,733 | 0.943 | 0.870 | 0.833 | 0.818 |
| A page of a file on tmpfs | 5,040 | 1.002 | 0.993 | 0.943 | 0.908 |
| Geometric mean | | 0.956 | 0.943 | 0.906 | 0.882 |
| Whole run, with startup and warm-up (millions) | 32,629 | 0.908 | 0.949 | 0.920 | 0.946 |

- **Inlining saves 1.3% of the instructions** over the twelve paths, where the JIT has no profile and compiles each
  method once: 7.7% of `fork`, 1.5 to 1.7% of `stat`, `open`, `mmap`, and the page fault, and nothing in the paths that
  consist mostly of the CPU for guest code (`getppid`, `read`, `write`, the pipes). The same kernel with `--no-inlining`
  gives 1.000 relative to the one above in every path but `fork` (1.001). The whole run has 4.5% more instructions,
  presumably the JIT's own: it compiles inlined code again in each caller, and most of a run is startup.
  - The JIT alone inlined 1% of the calls between functions of the kernel. With small functions and those with one call
    marked, the paths take 4% less time without a profile (page faults 13%, `open` and `close` 9%, `fork` 8%). With a
    profile they take 1 to 2% less (`fork` and `open` 7%), because a profile already lets the JIT inline more of the
    frequently used code.
  - Startup under the JIT is 3 to 11% shorter. The executable with both kernels is 5 MB larger (56 MB).
- **Omitting the mask saves another 3.9%**: 6% of `stat` and `open`, 4 to 5% of `mmap`, `fork`, the pipes, and the file,
  2 to 3% of `read`, `write`, the page fault, and the switch, and half a percent of `getppid`. The kernel's CIL is 7%
  smaller (9.8 MB instead of 10.6 MB), and 172 more functions are small enough to be inlined.
- **LLVM's passes over the whole kernel save another 2.6%**, spread over every path: 3.7 to 3.9% of `getppid` and the
  file, 2.5 to 3.0% of `read`, `stat`, `open`, `mmap`, the page fault, and the pipes, 1.9% of `fork`, and 1.4% of
  `write` and the switch. This includes the paths that did not benefit from inlining within a file or by the JIT.
  - The CIL is 41% larger (13.8 MB instead of 9.8 MB), of which the JIT compiles what runs: the whole run, most of which
    is startup, has 2.9% more instructions.
  - The same module made by LLVM's own tools (`llvm-link`, `opt`) results in the same number of bytes of CIL and the
    same counts. Linking the modules without the passes gives the counts of the kernel that LLVM does not link.
- **Where the instructions are**, sampled with the same counter over the twelve paths (the kernel with inlining): 58% in
  the kernel's code on average (22% of `getppid`, 88% of `stat`), and the rest in the CPU for guest code and in the
  runtime. A tenth of all of them is `kw_user_addr`, the kernel's walk of a process's page table for every access to its
  memory (42% of `stat`, and as much on Rulidot's own kernel). After it come `user_mode_loop` (4%) and some three
  hundred functions of 2.3% and less. No other single function dominates a path.
- **`kw_user_addr` could be shortened in the kernel's source.** Its fast path (the page is present and marked as
  accessed) is in one function with the walk that faults, which makes calls and has a stack variable, so every access
  pays for a frame and for saving registers across the calls.
  - Moving the walk that faults into its own function (a change of `arch/wasm/mm/fault.c` tried in a copy of the tree,
    not part of any kernel here) saves 2.2% of the instructions of the twelve paths: 9.6% of `stat`, 5.5% of `open`,
    3.9% of the 32 KiB through a pipe, 2.7% of `read`.
  - No compiler change to the one function came close: eliminating stack variables that are only written (184 in the
    kernel; `READ_ONCE()` of a structure leaves one) left the paths at 1.000 of their instructions.
- **These changes gained nothing** (instructions relative to the kernel for at most 4 GiB):

  | Change | Instructions |
  |---|---|
  | Methods marked for inlining up to 150, 200, and 300 bytes of CIL instead of 100 | 0.998, 0.995, and 0.996; the last two with 8 and 16% more in the whole run |
  | 2,000 bytes instead of 1,000 for a function with one call | 0.999 |
  | An edge that bypasses a block which only branches on a phi | 1.000 |
  | A `select` between a condition and a constant as an `or` or an `and` instead of the helper | 1.001 |
  | The state in an object instead of static fields, as in the SMP kernel | 1.019 |
  | Loading a pointer that is only used as an address as its low 32 bits | 1.000 |
  | Using the flag of a `cmpxchg` as the 0 or 1 that it is | 1.000 |
  | Not zeroing the locals of methods that keep offsets | 1.000 |

- **Block order cannot save many instructions either**: jumps other than calls, returns, and conditional branches are
  1.2 to 3.0% of them (61 of the 4,976 of `stat`, 3,317 of the 134,685 of `fork`), and a third to a half of the
  conditional branches are taken in the current order. It could only save branch time, which these counts do not show.

#### Two jumps and kept offsets

A [branch on two conditions](design/compiler-codegen.md#a-branch-on-two-conditions): C's `a && b` reaches the compiler
as one branch on both comparisons where the second is cheap, and the JIT computes a value for each, combines them, and
tests the result. Rilica now emits a jump for each.
[Kept offsets](design/compiler-memory-and-calls.md#displacements-and-masked-pointers): two in three of the accesses that
mask a pointer mask one that an earlier access in the function has already masked, and the JIT detects only some of
those, so the masked offset now has its own local.

The table compares three kernels before and after, as instructions per operation relative to Rulidot's own kernel (five
runs in turns). The kernels before are those of the previous table with the first byte of a long block written first:
the one that masks ("Inlined"), the one for at most 4 GiB, and that one with `--lto`.

| | Rulidot's own | Masked | Offsets kept | And two jumps | At most 4 GiB | Two jumps | And `--lto` | Two jumps |
|---|---|---|---|---|---|---|---|---|
| `getppid` | 792 | 0.991 | 0.988 | 0.983 | 0.986 | 0.981 | 0.948 | 0.943 |
| `read` of a byte | 1,294 | 0.998 | 0.983 | 0.972 | 0.971 | 0.955 | 0.943 | 0.927 |
| `write` of a byte | 1,011 | 0.998 | 0.981 | 0.972 | 0.977 | 0.963 | 0.963 | 0.949 |
| `stat` | 5,576 | 0.952 | 0.952 | 0.932 | 0.892 | 0.868 | 0.866 | 0.843 |
| `open` and `close` | 6,967 | 0.954 | 0.949 | 0.934 | 0.894 | 0.877 | 0.870 | 0.852 |
| `mmap`, a touch and `munmap` | 19,787 | 0.899 | 0.895 | 0.886 | 0.851 | 0.842 | 0.828 | 0.820 |
| A page fault | 5,080 | 0.961 | 0.955 | 0.946 | 0.927 | 0.919 | 0.900 | 0.890 |
| A byte through a pipe | 3,662 | 0.999 | 0.988 | 0.968 | 0.961 | 0.940 | 0.932 | 0.910 |
| 32 KiB through a pipe | 28,314 | 0.989 | 0.986 | 0.963 | 0.952 | 0.928 | 0.926 | 0.904 |
| A switch between two processes | 32,233 | 0.758 | 0.753 | 0.744 | 0.738 | 0.728 | 0.727 | 0.716 |
| `fork`, `exit` and `wait` | 161,712 | 0.870 | 0.863 | 0.856 | 0.833 | 0.825 | 0.818 | 0.810 |
| A page of a file on tmpfs | 5,040 | 0.998 | 0.984 | 0.951 | 0.949 | 0.915 | 0.914 | 0.883 |
| Geometric mean | | 0.944 | 0.937 | 0.923 | 0.908 | 0.892 | 0.884 | 0.868 |
| Whole run, with startup and warm-up (millions) | 32,625 | 0.949 | 0.939 | 0.930 | 0.921 | 0.911 | 0.947 | 0.936 |

Cycles show what those instructions mean in time, but need more runs. The next table compares a kernel with a change to
the one without, in fifteen runs in turns: the geometric mean over the twelve paths of the minimum and of the median of
a path's runs, and the median of the whole run. Two numbers are two such sets of runs.

| Relative to the kernel without the change | Instructions | Cycles: minimum | Cycles: median | Cycles: whole run |
|---|---|---|---|---|
| At most 4 GiB: two jumps | 0.983 | 0.976 | 0.980 | 0.988 |
| At most 4 GiB: offsets of truncated pointers kept (not adopted) | 0.984 | 1.006 | 1.004 | 1.001 |
| At most 4 GiB: both (not adopted) | 0.967 | 0.998, 0.993 | 0.994, 0.980 | 0.991, 0.989 |
| Masked: two jumps | 0.986 | 1.003 | 1.003 | 0.997 |
| Masked: offsets kept | 0.992 | 0.994, 0.988 | 0.995, 0.992 | 0.989, 0.991 |
| Masked: both | 0.978 | 0.991, 0.985 | 1.000, 0.990 | 0.988, 0.985 |

- **Two jumps save 1.5 to 1.8% of the instructions**: 3.6% of the file's, 2.2 to 2.7% of those of `stat` and the pipes,
  1.4 to 1.9% of `read`, `write`, `open`, and the switch, 1% of `mmap`, the page fault, and `fork`, and half a percent
  of `getppid` (in the kernel for at most 4 GiB; mostly less where the kernel masks). There are 1.3% more branches, and
  the mispredicted ones of the whole run are 0.98 to 1.00 of what they were. In the kernel for at most 4 GiB the two
  jumps also save 2% of the cycles, in two sets of runs (the five of the table above give 0.981). In the kernel that
  masks they do not affect the cycles.
- **Kept offsets save 0.8% of the instructions**: 1.5 to 1.7% of `read` and `write`, 1.1 to 1.4% of the byte through a
  pipe and the file, 0.3 to 0.8% of the others, and nothing of `stat`. They save 0.5 to 1.2% of the cycles, which is no
  more than the difference between two sets of runs.
- **Some instructions take no time.** When a pointer truncated to 32 bits also got a local for its offset, the kernel
  for at most 4 GiB ran 1.6% fewer instructions, twice what the masks save, in as many cycles (1.006 and 1.004).
  - The saved instruction is `mov eax, edi`, a move between registers, which the processor handles during register
    renaming and never executes. The cost is a local, in a callee-saved register or on the stack. This was therefore not
    adopted.
  - Not every instruction in these tables is time: LLVM's passes over the whole kernel save 2.6% of the instructions and
    3% of the cycles (2.6 to 3.7% in two sets of five runs), the two jumps of the kernel for at most 4 GiB save as much
    of either, and the 1.6% of the truncated pointers saved nothing.
- **What the cycles can resolve.** The geometric mean of the twelve paths, each by the minimum of fifteen runs, differed
  by 0.5% between two sets of runs of the same two kernels, and by the median 1.4%. One percent is the limit.
- **Where the cycles are**, sampled with the cycle counter over the twelve paths (the kernel for at most 4 GiB, before
  these two changes): 53% in the kernel's code, 27% in the CPU for guest code, 15% in native code, and 5% elsewhere,
  half of that in .NET's own library (of the instructions: 54, 30, 13, and 4%). The native code is:
  - copies of long blocks for the pipe and the file (5.6% of all cycles under `Ops.CopyLong`, most of it the C library's
    `memmove`);
  - the runtime and the dynamic linker's `__tls_get_addr` under the loop of the CPU for guest code
    (`CpuEngine.RunBlocks`, 3.0%);
  - the switch between tasks (`TaskSwitcher.SwitchTo`, 1.8%);
  - clearing new pages (1.3%).

  This is the host's and the C library's code, which the compiler cannot shorten.

#### Comparisons, exchanges, and rotations

Three changes were found by reading the JIT's code for the whole kernel (every method fully optimized, .NET 10 on x64:
3,043,633 instructions for one CPU) instead of counting what twelve paths run: a comparison and its jump as one CIL
instruction, the exchange on one CPU as one comparison
([A branch on a comparison](design/compiler-codegen.md#a-branch-on-a-comparison)), and rotations as the processor's
instruction ([Values](design/compiler-codegen.md#values), "Rotations"). Their effect on the code of the whole kernel:

| | CIL | Instructions of the JIT's code |
|---|---|---|
| A comparison and its jump as one instruction, one jump where the true target follows | 5.1% less | the same (0.03% more) |
| The result of an exchange as a jump and a constant, without masking such flags | the same | 0.97% fewer |
| A rotation as the processor's instruction | the same | 0.18% fewer |
| All of them, with the same functions marked for inlining as before | 5.2% less | 1.12% fewer |

With 106 more functions of at most 100 bytes of CIL, which are therefore inlined, the kernel's code has 0.3% more
instructions than before overall (1.0% more for several CPUs), as happens whenever more functions are inlined.

For the twelve paths, the kernel that masks, before and with these changes, was compiled five more ways from the same
linked kernel: with the three and the functions marked for inlining as before, with only the changed marks, and with
each of the three alone. Instructions per operation relative to the kernel before (fifteen runs in turns of the seven):

| | Before | All three | Marks as before | Only the marks | Only the comparisons | Only the exchange | Only the rotation |
|---|---|---|---|---|---|---|---|
| `getppid` | 779 | 1.000 | 1.000 | 1.000 | 1.000 | 1.000 | 1.000 |
| `read` of a byte | 1,258 | 1.000 | 1.000 | 1.000 | 1.000 | 1.000 | 1.000 |
| `write` of a byte | 983 | 1.000 | 1.000 | 1.000 | 1.000 | 1.000 | 1.000 |
| `stat` | 5,198 | 0.999 | 1.000 | 0.999 | 1.000 | 1.000 | 1.000 |
| `open` and `close` | 6,508 | 0.995 | 0.998 | 0.999 | 1.001 | 0.997 | 1.000 |
| `mmap`, a touch and `munmap` | 17,528 | 0.996 | 0.997 | 0.998 | 1.001 | 0.997 | 1.000 |
| A page fault | 4,807 | 0.995 | 0.996 | 0.998 | 1.000 | 0.996 | 1.000 |
| A byte through a pipe | 3,544 | 0.993 | 0.993 | 1.000 | 0.999 | 0.993 | 1.000 |
| 32 KiB through a pipe | 27,273 | 0.995 | 0.997 | 0.998 | 1.000 | 0.997 | 1.000 |
| A switch between two processes | 23,991 | 0.995 | 0.995 | 1.000 | 1.000 | 0.995 | 1.000 |
| `fork`, `exit` and `wait` | 138,407 | 0.982 | 0.983 | 0.999 | 1.001 | 0.998 | 0.984 |
| A page of a file on tmpfs | 4,794 | 0.995 | 0.995 | 0.999 | 1.000 | 0.996 | 1.000 |
| Geometric mean | | 0.995 | 0.996 | 0.999 | 1.000 | 0.997 | 0.999 |
| Whole run, with startup and warm-up (millions) | 30,353 | 0.996 | 0.992 | 1.004 | 0.999 | 0.997 | 0.997 |

Cycles, as in the table before this one. The three changes were compared with the kernel before in three sets of runs
for one CPU, and once each with two CPUs and for at most 4 GiB:

| Relative to the kernel without the change | Instructions | Cycles: minimum | Cycles: median | Cycles: whole run |
|---|---|---|---|---|
| Masked: the three | 0.995 | 0.996, 0.997, 0.994 | 0.978, 0.996, 0.994 | 0.991, 0.993, 0.998 |
| Masked, two CPUs: the three | 0.998 | 0.996 | 1.001 | 0.997 |
| At most 4 GiB: the three | 0.997 | 0.999 | 0.997 | 0.994 |
| Masked: the three, marks as before | 0.996 | 0.997 | 1.007 | 0.992 |
| Masked: only the marks | 0.999 | 1.008 | 1.006 | 1.006 |
| Masked: only the comparisons | 1.000 | 0.998 | 0.993 | 0.994 |
| Masked: only the exchange | 0.997 | 1.001 | 1.000 | 0.998 |
| Masked: only the rotation | 0.999 | 0.994 | 0.991 | 0.994 |

- **Instructions:**
  - The exchange saves 0.2 to 0.7% on eight paths (0.7% of the byte through a pipe, 0.5% of the switch, 0.4% of the page
    fault and the file, 0.3% of `open`, `mmap`, and the larger pipe, 0.2% of `fork`).
  - The rotation saves 1.6% of `fork` and nothing elsewhere.
  - The comparison saves none: the JIT already generated the same code for the comparison and the branch after it. Its
    benefit is 5% less CIL.
  - The changed marks save 0.1 to 0.2% on seven paths and add 0.4% to the whole run, where the three with unchanged
    marks save 0.8%.
  - Of the whole kernel's code the three saved 1.12%, so these paths contain fewer such places than the kernel as a
    whole.
- **The cycles are 0.3 to 0.6% fewer by the minimum** in each of three sets of runs for one CPU, which is at the limit
  of what they can resolve. `fork` has 1 to 4% fewer wherever the rotation is included (0.962, 0.976, and 0.978 here;
  0.990, 0.964, and 0.981 in the other sets for one CPU).
- **Code placement accounts for several percent of `open` and `close`.**
  - With the three changes, the cycles of this path increased in every set, with fewer instructions: 1.3 to 4.3% by the
    minimum of a set's fifteen runs, and 1.3% by the minimum and 0.9% by the median of all 65 runs of the kernel that
    masks.
  - No single change is the cause. Alone, the exchange gives 5.5% more by the minimum and the changed marks 4.9% (2.0%
    and 1.8% by the median), the two together with the rest 1.8%, and the three with unchanged marks none.
  - With the rotation alone, the path runs exactly the instructions of the kernel before (6,507.5 of them, 915.7
    branches), but 14% fewer of its operations come from the decoder instead of the cache of decoded operations (1,186
    of 6,856 against 1,375 of 6,840), with 18% fewer misses of that cache. With the exchange alone, 16% more come from
    the decoder, that cache misses 32% more often, and the instruction cache is filled from the second level twice as
    often (41 times per operation against 20).
  - This path is the one that does not fit the cache: a fifth of its operations come from the decoder, against 8% of
    `stat`'s and almost none of `getppid`'s. The rotation alone only changes where the code lies (a method that rotates
    is shorter, and the methods compiled after it presumably lie that much earlier). A few percent of this path's cycles
    therefore depend on placement, and any change moves them.
  - Do not attribute a difference of that size in one path to a change; use the mean of the twelve. Over the whole run
    the two kernels have the same misses (of the instruction cache, of the first level of its TLB, and of the cache of
    decoded operations: within a percent). `count.c` counted these processor events with two of its counters set to
    them, in five runs of each kernel.
- **A path has two speeds, and the median depends on which one most runs had.** In every kernel, `getppid` takes about
  173 cycles in some runs and about 190 in others, and `read` 316 or 330, both slow in the same runs. 26 of 65 runs of
  the kernel before were slow and 19 of 65 with the three changes; in one set of fifteen, nine or more runs of one
  kernel were slow, which explains the 0.978 above. The larger pipe mispredicts 0.9 or 1.5 branches per operation,
  varying between runs, in every kernel, and its median was 1.5 times the other's where more than half fell on one side.
  This does not affect the minimum, but one or two fast runs do. To resolve one percent, make more runs of both.

#### Page faults of the host

A page fault took 1.4 times as long on this kernel as on Rulidot's own, with fewer instructions. The time went to the
host's own page faults: one for every four page faults of the guest on this kernel, and one for two thousand on
Rulidot's own.

- **Cause.** The kernel clears a page before it maps it, and .NET reads the first byte of a block of that length before
  clearing it. The host's kernel therefore saw a read of an untouched page first. It mapped the large zero page for the
  surrounding 2 MiB, and then small pages one by one as each was written. (Rulidot requests large pages, and every two
  seconds returns the memory that the guest reports as free, so the guest's free pages become untouched again and
  again.)
- **Fix.** The first byte is written before the block ([Memory](design/compiler-memory-and-calls.md#memory)). The page
  fault then takes 0.97 of the time on Rulidot's own kernel (599 against 616 ns, minimum of nine runs; 874 ns before),
  and the host faults as rarely as for Rulidot's own.
- **Copies** also write first: .NET checks the destination of a copy the same way, and a new file is written by copying
  to untouched pages. `dd` of 128 MiB from `/dev/zero` to a new file wrote 0.77 to 0.80 GB/s before and 1.7 to 1.8 GB/s
  now (three runs each), with 16,000 page faults of the host over the run instead of 49,000. Writing again over the same
  pages, which are now large ones, reaches 4.2 to 4.3 GB/s instead of 3.9 to 4.0. Rulidot's own kernel fills with a loop
  that only writes, and copies as this kernel did: 0.61 to 0.73 GB/s, 54,000 faults.
- **Cost.** Long copies take one more call: 1.7% more instructions for the 32 KiB through a pipe and 0.6% for the page
  of a file, and none for the other ten paths.

The host was Linux 6.6 under WSL2. A host without large pages has two faults instead of one for each page.

## What is left

- **There is no WebAssembly kernel file.** Whatever part of Rulidot compiles a kernel when a machine starts has nothing
  to compile from: checked memory (`--checked-memory`, or a process that cannot reserve the address space of the guard),
  and a start with `UseKernelAssembly` off. The study lists [what is lost](kernel-direct-cil.md#what-is-lost). Rulidot's
  own tools that read `kernel/unkernel.wasm` (`eng/update-kernel`, the tests of the kernel file) do not work with these
  assemblies.
- **An assembly only works with one version of Rulidot.Runtime's source**, like Rulidot's own saved assemblies, and must
  be rebuilt when that changes. The study proposes helpers with their own version.
- **Rulidot's containers** need the nine lines of [With the kernels of clang 22](#with-the-kernels-of-clang-22) in
  Rulidot to run on a saved assembly alone ([the patch](../eng/bench/rulidot/containers-saved-assembly.patch), which
  `eng/bench/suite.sh` applies to its copies).
- **The function numbers** differ from wasm-ld's ([Against wasm-ld](#against-wasm-ld)). Nothing outside reads them;
  memory that matches wasm-ld's byte for byte except the banner would require the order of its relocations.
- **Debug information beyond source lines** and other limits of the compiler: see
  [What is not there yet](design.md#what-is-not-there-yet).
