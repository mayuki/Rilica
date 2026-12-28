<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Building Rulidot's kernel

The kernel is Linux with unkernel's `arch/wasm` port: [pithings/unkernel](https://github.com/pithings/unkernel) at the
commit that [Rulidot](https://github.com/mayuki/Rulidot) pins (`upstream/manifest.json`, `kernel.commit`), with
Rulidot's patches (`kernel/patches`) on top. Upstream builds it as a WebAssembly module. Here the C compiler stops at
LLVM IR, and Rilica links and compiles from there.

```text
Kbuild, through unkernel's wrapper (kernel/tools/fake-llvm) and the tools of eng/kbuild/setup-toolchain.sh
  clang --target=wasm64 ... -emit-llvm   → *.o: LLVM bitcode (the .S files: WebAssembly objects, as before)
  llvm-ar                                → the archives, as they are
  rilica ld -r                           → vmlinux.o: an empty object (modpost asks nothing more of it)
  rilica ld --script=vmlinux.lds ...     → vmlinux: the link's bundle; System.map has its addresses
rilica compile vmlinux                   → unkernel.cil.dll
```

Nothing of the kernel's sources and nothing of upstream's wrapper is changed. The assembly is one that Rulidot's
host starts as it is ([For Rulidot's host](#for-rulidots-host)), or one of Rilica's own shape for a host of
Rilica's runtime (the steps below).

## Steps

What a kernel build needs (make, gcc for the host's tools, flex, bison, bc, perl; python3 for upstream's wrapper),
clang with the WebAssembly target (and AArch64, for the vDSO of Rulidot's patch `0010`), and the .NET SDK.

1. **The sources.** unkernel at the pinned commit with Rulidot's patches applied (`git apply`, as Rulidot's
   `eng/build-kernel.sh` does), and Linux at unkernel's base with the series of `kernel/patches/linux` applied
   (`git am`, in the order of `series`). Copy `include/kw_emu.h` over `arch/wasm/include/asm/kw_emu.h`.
2. **The CPU's imports.** Rulidot's module linker generates them from the contract's header; they are compiled to
   bitcode like the kernel's own files, for each variant:

   ```sh
   dotnet KernelModules.dll --emit-cpu include/kw_emu.h imports.c
   clang --target=wasm64-unknown-unknown -O2 -ffreestanding -fno-builtin -nostdlib -I include -c -emit-llvm imports.c -o up/imports.o
   clang ... -matomics -mbulk-memory -o smp/imports.o        # for the SMP kernel
   llvm-ar rcsD up/libcpu.a up/imports.o
   ```

3. **The build.**

   ```sh
   eng/kernel/build.sh --linux LINUX --fake-llvm UNKERNEL/kernel/tools/fake-llvm --out OUT --kwemu up/libcpu.a
   eng/kernel/build.sh --linux LINUX --fake-llvm UNKERNEL/kernel/tools/fake-llvm --out OUT-SMP --kwemu smp/libcpu.a --smp
   ```

   `--smp` builds `kw_defconfig` with `kw_smp.config`, and compiles with the state as an object
   ([compiler-packaging.md](design/compiler-packaging.md#the-state), The state), so that a host can run each CPU as an instance on one memory.

   `--debug portable` (or `embedded`) builds a kernel whose frames in a stack trace name their C file and line
   ([compiler-codegen.md](design/compiler-codegen.md#the-lines-of-the-source), The lines of the source): the C files are compiled with clang's `-g`, and the lines
   are written beside the assembly (`OUT/unkernel.cil.pdb`) or into its file.

   The stamps of the banner (`KBUILD_BUILD_USER`, `_HOST`, `_VERSION`, `_TIMESTAMP`, `LOCALVERSION`) are taken from
   the environment, as Rulidot's script sets them. The result is `OUT/unkernel.cil.dll`
   (`OUT-SMP/unkernel.smp.cil.dll`), and `OUT/vmlinux`, the bundle it was compiled from.

4. **Again after a change of the compiler**, without the build tree: `rilica compile OUT/vmlinux -o unkernel.cil.dll`.

5. **A boot**, as far as a host without devices and without a CPU for user code takes it:

   ```sh
   dotnet run --project samples/KernelBoot -- OUT/unkernel.cil.dll [--initrd initramfs.cpio] [--cmdline "..."]
   dotnet run --project samples/KernelBoot -- OUT-SMP/unkernel.smp.cil.dll --cpus 4 --cmdline "console=hvc0 kw.smp=boot"
   ```

   `Rilica.Runtime.dll` has to be beside the kernel's assembly.

## For Rulidot's host

```sh
eng/kernel/rulidot/build.sh --rulidot RULIDOT --unkernel UNKERNEL --linux LINUX --out OUT --sections RULIDOT/kernel/unkernel.wasm
rulidot --kernel OUT/kernel/unkernel.wasm            # a file that need not be there: the assembly beside it is the kernel
rulidot --kernel OUT/kernel/unkernel.wasm --cpus 4

# The same kernels with libraries of C# linked into them (Libraries of C#, below)
eng/kernel/rulidot/build.sh ... --module Rulidot.Kernel.Samples.dll --module Other.dll

# Kernels whose stack traces name the C file and line (With the lines of the source, below)
eng/kernel/rulidot/build.sh ... --debug

# Kernels for machines of at most 4 GiB, which run 4% fewer instructions (Speed, below)
eng/kernel/rulidot/build.sh ... --max-memory 4294967296

# Kernels that LLVM optimized as one module, which run 2.6% fewer instructions and are 40% more code (Speed, below)
eng/kernel/rulidot/build.sh ... --lto
```

`OUT/kernel/unkernel.cil.dll` and `OUT/kernel/unkernel.smp.cil.dll` are what Rulidot's `kernel/` has under those
names: the kernel's saved assemblies, which keep the kernel's description, so that a machine starts from them
alone. Rulidot finds them where it looks for `kernel/unkernel.wasm`, or is told where the file would be. The
sources (`UNKERNEL`, `LINUX`) are those of the steps above; `RULIDOT` is a checkout of Rulidot.

The script does what Rulidot's `eng/build-kernel.sh` and `eng/update-kernel.sh` do, with Rilica where those have
`wasm-ld`, `wasm-opt`, the module linker's rewriting and Rulidot's compiler of WebAssembly:

| Step | |
|---|---|
| Rulidot's side | `dotnet build eng/kernel-modules`: its runtime, its module linker, and the assemblies of the kernel's CPU for guest code and of the input, Ethernet and vsock drivers |
| The libraries (`--module`) | `rilica modules`: the providers of their hooks and of their input driver, and the list of the hooks for the kernel's side |
| The CPU's imports | The module linker's `--emit-cpu`, compiled as one with [modules.c](../eng/kernel/rulidot/modules.c) to bitcode, for each kernel; with libraries that have hooks, their list and [hooks.c](../eng/kernel/rulidot/hooks.c) too |
| The kernels | `eng/kernel/build.sh` twice, with `rilica compile --host rulidot --rulidot-runtime Rulidot.Runtime.dll --provider Rulidot.Kernel.Cpu.dll --provider Rulidot.Kernel.Modules.dll --custom-section unkernel.initrd=...` (and a `--provider` for each that the libraries have); the SMP kernel with `--state instance` |
| The merge | ILRepack (Rulidot's own tool for it) puts the provider assemblies, the libraries and `Rilica.Runtime` into each kernel's assembly |

What [compiler-packaging.md](design/compiler-packaging.md#an-assembly-for-rulidots-host) says of the assembly's shape (An assembly for Rulidot's host) is what the host needs of
it. Of the kernel, the host needs three things more, and none is a change of the kernel's sources:

- **The functions by which the host speaks with the parts of the kernel's side.** For each of the import modules
  `rulidot_cpu`, `rulidot_input`, `rulidot_net` and `rulidot_vsock` the kernel exports `M_words`, `M_option`,
  `M_text` and `M_close`, which call the part's `Option`, `Text` and `Close` with a page of the kernel's memory.
  Rulidot's module linker writes them into the WebAssembly module (`--link-builtins`). Here they are C
  ([modules.c](../eng/kernel/rulidot/modules.c)), compiled into the object of the CPU's imports, so that the
  linker takes them with it.
- **The initramfs, the command line and the data disk**, which a kernel file carries in custom sections
  (`unkernel.initrd`, `unkernel.cmdline`, `unkernel.datadisk`) and the description carries the same way. The script
  takes them from files, or out of a kernel file (`--sections`; `rilica section FILE NAME` writes one).
- **A banner of its own.** A snapshot is tied to the kernel by `linux_banner`, and the linker's name in it
  (`Rilica 0.1.0 LLD 22.1.8`) makes it another than that of the WebAssembly kernel of the same sources.

The assemblies are made for the `Rulidot.Runtime` of the checkout as it is: its host takes a kernel's assembly only
as one of its own compiler's source, whose hash the runtime carries. After a change of that source they are made
again, which is the last two steps (`rilica compile OUT/up/vmlinux ...`, the merge) and takes seconds.

### Libraries of C#

Rulidot links libraries of C# into a kernel (its `docs/kernel-modules.md`). A public static method
`int M(Span<byte> output, long monotonicNanoseconds)` with `[KernelInit]` runs once while the kernel initializes,
and what it writes is a line of the kernel's log; one with `[ProcFile("name")]` is the content of the read-only
file `/proc/name`; a class with `[KernelInput]` is the kernel's input driver in place of the standard one.
Rulidot's module linker (`eng/kernel-modules --module FILE.dll`) rewrites the kernel's WebAssembly module for
them. Here the same libraries, unchanged, are given to the build with `--module FILE.dll` (repeatable), and are
linked by providers and by C:

```sh
rilica modules LIBRARY.dll... --api Rulidot.Kernel.Modules.dll --output DIR
```

| It writes | |
|---|---|
| `DIR/Rulidot.Kernel.Hooks.dll` | The provider of the import module `rulidot_modules` (`Rulidot.Kernel.Generated.Hooks`): its `Open()` gives Rulidot's `ModuleImports` with a delegate for each hook. Written when a library has a hook |
| `DIR/hooks.h` | The hooks for the kernel's side: the size of a hook's buffer, and a macro that names every hook with its number, a file with its name |
| `DIR/Rulidot.Kernel.InputFactory.dll` | The provider of `rulidot_input` that opens Rulidot's `InputImports` with the library's driver (`Rulidot.Kernel.Generated.InputFactory`). Written when a library has the driver |

- **What a library has is found as Rulidot's linker finds it**, so that a library has the same files whichever
  way its kernel is made: the libraries in the order given, their types by name, a type's methods as they are
  declared; a hook's number is its place in that order. The libraries are read, not loaded, and what cannot be
  linked is an error that names it: a hook of another shape or on a type that code outside cannot name, a file's
  name that procfs would not take or that is given twice, two drivers, a library with nothing to link.
- **The providers are what Rulidot's linker generates**, by the same names, and they open classes of
  `Rulidot.Kernel.Modules.dll`, not of their own assembly: a provider's `Open()` may give an object of a class of
  another assembly, which is given as a provider's assembly too or lies beside the provider's. Each carries the
  hashes of the libraries it was made of, so that other code in a library is another compilation
  (`rulidot.modules`).
- **The driver's provider follows the standard one's.** `Rulidot.Kernel.Modules.dll` names the provider of the
  standard driver for `rulidot_input`; a later `--provider` answers a module in place of an earlier one, so the
  factory is given after it and nothing else changes.
- **The kernel's side is C** ([hooks.c](../eng/kernel/rulidot/hooks.c), compiled after `hooks.h` into the object
  of the CPU's imports), where Rulidot's linker writes functions into the module and puts one of them in the
  table in place of `proc_version_init`. It is an initcall of its own in `.initcall5s.init`
  (`fs_initcall_sync`), which the kernel's linker script places like any other: after every initcall of the level
  at which the kernel makes its own files of procfs, whatever the order of the link, and before the initramfs is
  unpacked. It runs the hooks of the initialization in the order of their numbers
  (`rulidot_modules.Invoke(number, buffer, ktime_get())` with a buffer on the stack, and `_printk("%s\n", buffer)`
  for a line), then makes the files (`proc_create_single_data(name, 0444, ...)`); a file that is read calls its
  hook and gives what it wrote to `seq_write`. Every file has a function of its own, so no structure of the
  kernel is looked into, and no header of the kernel is read: the four functions are declared as the kernel
  declares them. `rulidot_modules_words`, `_option`, `_text` and `_close` are there as for the other parts.
- **A file's name is a string of the kernel's data.** Rulidot's linker has the kernel ask its host for it
  (`rulidot_modules.Name`); the provider has the names all the same, and the kernel does not ask.
- **The build number is the libraries'.** Rulidot's linker rewrites the number in the linked module's data. Here
  it is given to Kbuild: `KBUILD_BUILD_VERSION` is twelve digits of a hash of the environment's value, the list of
  the hooks and the libraries, so that the banner, by which a snapshot is matched, is another than that of the
  kernel without libraries or with others.

## How the pieces of the build are answered

| The build asks | Answer |
|---|---|
| An object for each C file | Bitcode: clang with `-emit-llvm`, added by the `clang` of the toolchain directory for a compilation of C to an object for WebAssembly. Not for `-S` (Kbuild reads constants from that assembly), not for `scripts/mod` (Kbuild reads the target's format from `empty.o`), not for another target (the vDSO) |
| The linker's kind and version | `Rilica 0.1.0 LLD 22.1.8`: Kbuild knows GNU ld and LLD, and takes the word after `LLD` as the version |
| Whether the linker has an option (`ld-option`) | An option that wasm-ld does not have is refused, as wasm-ld refuses it |
| `vmlinux.o` (`ld -r`) | An empty WebAssembly object. modpost and `nm` take it; the final link does not use it (no LTO) |
| The final link | Links, so that an undefined symbol or a misplaced section stops the build, and writes the bundle |
| `System.map` (`nm -n vmlinux`) | The bundle's symbol map: data and the script's symbols with their addresses; a function with its number in the table |
| `vmlinux.map` (`-Map=`, with `CONFIG_VMLINUX_MAP`) | The map of the link, with the columns of wasm-ld's: every piece of data with its module and its symbols ([ir-and-linker.md](design/ir-and-linker.md#the-linker-rilicalinker), The map) |
| `vmlinux` from `vmlinux.unstripped` (`objcopy`) | A copy: a bundle has no section to strip |
| The files of assembly (`entry.S`, `head.S`, `usr/initramfs_data.S`, the vDSO's image) | Assembled as before; the linker reads the objects ([ir-and-linker.md](design/ir-and-linker.md#objects-of-webassembly-rilicawasm), Objects of WebAssembly) |
| `global.get current` in inline assembly | A register global of the compiled program |
| `--shared-memory` (the SMP kernel) | Kept in the bundle: atomic operations are compiled as such, and the link defines `__wasm_init_memory_flag`, the word that guards the memory's initialization, after the kernel's data (the kernel asks its host where it is, and reserves it) |
| `--max-memory` | Kept in the bundle, for the description of the program that a host reads |

## What was measured

On one x64 Linux host (4 cores), clang 18.1.3, .NET 11, in December 2026; Linux 7.3.8, unkernel `8a09fc1`, Rulidot's
patches of `6c645e2`.

| | UP | SMP |
|---|---|---|
| Modules linked | 1,159 | 1,207 |
| Functions compiled | 23,412 | 25,082 |
| Functions in the table | 7,646 | 8,145 |
| Imports | 99 | 103 |
| Data up to (`_end`) | 0x1e43d0 | 0x27b750 |
| CIL | 11.0 MB | 12.5 MB |
| The assembly | 13.3 MB | 15.0 MB |
| Locals of a method, at most (on average) | 165 (8.6) | 165 (8.4) |
| Link and compile (`rilica compile vmlinux`) | 7 s; 4.6 s with the tool compiled ahead of time | 8 s; 5.2 s |

- The table's 7,646 functions and the 99 imports are what the WebAssembly kernel of the same sources has (its
  element segment, and its imports less the twelve that Rulidot's module linker adds). `.rodata` begins at 0x1c000 in
  both. Other addresses differ by what another version of clang makes of the same sources: with the same clang they
  are the same ([Built by clang 22](#built-by-clang-22)).
- The JIT compiles every method of both kernels. No method reaches a limit at which the JIT stops optimizing
  (60,000 bytes of IL, 2,000 locals), so none is split.
- The tool compiled ahead of time and the tool run by the JIT write the same file, byte for byte, of either shape.
- Both kernels boot on `samples/KernelBoot` until `Run /init as init process` and the first call of the CPU
  contract's `Run`: the UP kernel with 24 tasks and 155 switches in 0.5 s. The SMP kernel is compiled with its
  state as an object and atomic operations as `Interlocked` ones, and boots on 1, 2 and 4 CPUs
  (`--cpus 4 --cmdline "console=hvc0 kw.smp=boot"`: `smp: Brought up 1 node, 4 CPUs`), each CPU an instance of
  the kernel's code on the one memory with tasks of its own, in 0.6 s; twelve boots of twelve on 4 CPUs got there.

## Built by clang 22

Rulidot builds its kernel by clang 22. The same was done here: clang 22.1.8 (apt.llvm.org's, the commit that
unkernel pins for its own toolchain), `eng/kernel/rulidot/build.sh --llvm-bin /usr/lib/llvm-22/bin`, on the same
machine, with unkernel `8a09fc1` and Rulidot at `6a1170a`.

| | UP | SMP |
|---|---|---|
| Modules linked | 1,159 | 1,207 |
| Pieces of data (of them placed; the others the script discards) | 22,423 (22,262) | 24,098 (23,922) |
| Functions compiled | 23,438 | 25,109 |
| Functions in the table | 7,646 | 8,145 |
| Imports (of them the twelve of `modules.c`) | 111 | 115 |
| Exports | 87 | 90 |
| Data up to (`_end`) | 0x1e4fb0 | 0x27b730 |
| CIL | 10.6 MB | 11.9 MB |
| The assembly, merged | 15.9 MB | 17.4 MB |

- **One thing of the compiler was missing**, and nothing of the kernel's: clang 19 and later write a three-way
  comparison as one intrinsic (`llvm.ucmp`, `llvm.scmp`), of which the kernel has seven calls. Rilica's tests pass
  with either clang (`RILICA_CLANG` names the one they compile with).
- **Against Rulidot's own kernel file** (`kernel/unkernel.wasm`, built by Debian's clang 22): the same imports, the
  same exports but the table's own, the same size of the memory and of the table, and the addresses that the
  kernel exports are the same five (`linux_banner` 0xe80b0, `kw_tcp_relay_v1` 0xe67a8, `kw_prof` 0xf3d80,
  `wasm_host_irqs` 0x193200, `_end` 0x1e4fb0).

### Against wasm-ld

The same sources were built twice with the same clang, the same configuration and the same stamps: by unkernel's
own build (`kernel/build.sh`: WebAssembly objects, linked by its wasm-ld, LLVM 22.1.8 with the patches that give it
linker scripts), and by Rilica's. Both links wrote a map (`CONFIG_VMLINUX_MAP=y`), and the two were compared:

```sh
rilica map OUT/up/vmlinux --compare WASM/kernel/vmlinux.map      # exits with 1 when the layouts differ
```

| | UP | SMP |
|---|---|---|
| Pieces of data in both maps (a module's section) | 22,262 | 23,922 |
| ... at the same address with the same size | 22,262 | 23,922 |
| Symbols in both maps | 24,004 | 25,988 |
| ... at the same address | 24,004 | 25,988 |
| The end of the memory that is laid out | 0x1e4fb0 | 0x27b734 |
| Bytes of the memory before the kernel runs | 1,986,480 | 2,602,804 |
| ... that differ | 6,119 | 6,533 |
| ... in pointers to functions | 5,180 (5,092 pointers) | 5,594 (5,456) |
| ... in the BPF interpreter's table of labels | 405 | 405 |
| ... in the banners | 534 | 534 |

- **Every piece of data and every symbol is where wasm-ld puts it**, in both kernels. Only wasm-ld lists a piece
  without a size (`.globals` of `entry.o`) and the labels inside the two pieces that come from files of assembly
  (`kw_vdso_start`, `__irf_start` and their ends), which Rilica lists under a name of its own.
- **The memory is the same but for three things.** A pointer to a function is the function's number in the table,
  and the two linkers number the same 7,646 (8,145) functions in another order
  ([ir-and-linker.md](design/ir-and-linker.md#the-linker-rilicalinker), The function table): every pointer that differs names the same function in both. The
  BPF interpreter's jump table holds the addresses of labels, which each compiler numbers for itself. The banners
  name the linker. (The memory was compared by a script of the moment: wasm-ld's data segments at the addresses of
  its map against `rilica map --image`.)
- **The banner's length is part of the layout.** `linux_banner` names the linker, and wasm-ld's name is 71
  characters longer than `Rilica 0.1.0 LLD 22.1.8`. For the comparison the host's name of Rilica's build
  (`KBUILD_BUILD_HOST`) was made longer by as much; without that, what follows the banner lies elsewhere.
- **Two differences were found by it and are gone** ([ir-and-linker.md](design/ir-and-linker.md#the-linker-rilicalinker), Sections, Layout as wasm-ld's). At
  first 2,068 of the UP kernel's pieces were at other addresses: the patterns of one list
  (`*(.init.rodata .init.rodata.*)`) were taken one after the other and not as one, and the kernel's empty locks,
  which clang writes as undef, were data where LLVM's back end makes them zeroed data.

## On Rulidot's host

Checked with Rulidot at `6c645e2`, unchanged, on the same machine, with the two assemblies that
`eng/kernel/rulidot/build.sh` made (both kernels from nothing in 8 minutes; with the C files compiled, a kernel is
linked, compiled and merged in 20 seconds).

| | UP | SMP |
|---|---|---|
| Imports (of them the twelve of `modules.c`) | 111 | 115 |
| Exports | 87 | 90 |
| The description (of it the initramfs: 1.6 MB) | 3.0 MB | 3.1 MB |
| The assembly, merged | 16.2 MB | 18.0 MB |

- **Rulidot's CLI** runs a machine from the assembly alone (`--kernel OUT/kernel/unkernel.wasm`, no such file):
  the kernel boots, `/init` and the base shell run on the kernel's CPU for guest code, and `--exec` runs a program
  over vsock (`Linux unkernel 7.3.8-rilica ... aarch64 Linux`). With `--cpus 4` the SMP kernel's assembly is
  taken and four CPUs run guest programs. With `--precompile`, crossgen2 compiles the assembly and the machine
  runs the image.
- **Rulidot's integration tests** (`tests/Rulidot.Test`, 177 tests). On Rulidot's own kernel: 160 pass, 17 are
  skipped (what they need is not on the machine). On a copy of the checkout whose `kernel/` has the two assemblies
  of this build and no kernel file: **131 pass**, 15 fail, 31 are skipped. The 15 that fail and the 14 more that
  are skipped are tests of the WebAssembly kernel file and of Rulidot's compiler of it: they read
  `kernel/unkernel.wasm`, compile from it (a kernel compiled at start-up, checked memory, functions split), or
  look for what that compiler marks in its assembly. Everything that runs a machine on a saved kernel assembly
  passes: guest programs and the shell, the devices, host commands, input, the managed devices, file systems and
  network, sound, snapshots, the machine's lifecycle, more than 4 GiB of memory, and the SMP kernel on several
  CPUs. (In that copy, four checks that read the kernel file only to tell whether it carries an SMP kernel, has a
  64-bit memory or is current were taken out, so that the tests behind them ran: programs on every CPU, a snapshot
  of several CPUs, a machine of more than 4 GiB, a kernel taken over by the next machine.)
- **Rulidot's runtime** opens the description and binds the assembly (`WasmCompiler.OpenKeptModule`, `Load`), finds
  every function's method by its number (23,538 and 25,213), has the types' numbers as their positions, and its
  JIT compiles every method of the generated types (23,637 and 25,398, none refused).
- **Libraries of C#** (with Rulidot at `6a1170a`). Both kernels built with `--module Rulidot.Kernel.Samples.dll`,
  Rulidot's own example (115 and 119 imports, 91 and 94 exports: the four of `rulidot_modules` more), boot on
  Rulidot's CLI on one CPU and on two: `/proc/rulidot_hello` and `/proc/rulidot_clock` are there with mode 444
  and are read, the clock goes on, and the kernel's log has `Rulidot C# example initialized` once. Rulidot's own
  test of such a kernel (`KernelModuleTests.ProcFilesRunInTheSavedKernelAndSurviveRestore`, for one CPU and for
  two) passes unchanged with the two assemblies at `artifacts/kernel-modules/`: what the assembly binds, the
  files, a snapshot and its restore. The build number is `#21010b79fb4b` where the kernel without libraries has
  `#1`, and that kernel refuses the snapshot (`saved by another kernel build`), while the kernel with the
  library restores it. Linking the library into kernels whose C files are compiled takes a minute for both.
  With a second library beside the example, one that has a hook of each kind and an input driver of its own (a
  keyboard under another name), the files and the log's lines of both libraries are there, and a machine with
  input has that one keyboard where the other kernels have Rulidot's keyboard, mouse and tablet; a key that the
  host sends is read from its `/dev/input/event0`, on one CPU and on two.
- **Native AOT.** Rulidot's CLI published as a native executable with the kernels linked into it
  (`dotnet publish src/Rulidot.Cli -r linux-x64 -p:RulidotAot=true`, in the copy of the checkout that has these
  assemblies in `kernel/`) builds, and runs machines of one CPU and of four with no file beside it. An
  application links a kernel by its assembly's name, which is its file's with the extension
  (`unkernel.cil.dll`): the merge names it so.

### With the kernels of clang 22

Checked again with Rulidot at `6a1170a` and the kernels of [Built by clang 22](#built-by-clang-22), on the same
machine. Rulidot's own kernel (the checkout as it is) was run beside it.

- **Rulidot's integration tests** (`tests/Rulidot.Test`, now 180). On Rulidot's own kernel: 160 pass, 20 are
  skipped. On these kernels: **131 pass**, 15 fail, 34 are skipped: the same 131 and the same 15 as with the
  kernels of clang 18, with the same four checks of the kernel file taken out of the copy.
- **Rulidot's container tests** (`tests/Rulidot.Containers.Test`, 236: sandboxes, images, the Docker API and CLI,
  Testcontainers, bundles, networks, storage, the resident agent). On Rulidot's own kernel 235 pass. On these
  kernels **235 pass** and one is skipped (it compares with the kernel file), after one change of Rulidot: its
  containers library takes the data disk's template and the kernel's release from the kernel file or from a kernel
  linked into the application, and not yet from a saved assembly alone, so that every test that starts a sandbox
  failed for want of `kernel/unkernel.wasm` (88 of 236). With `SandboxKernel.Module` and `Release` reading the
  module that the saved assembly keeps (`KernelHost.KeptModule`, nine lines), they pass. One test that measures
  time (a first container of two CPUs within 10 s) fails now and then when all run at once on the machine's four
  cores, with either kernel, and passes alone.
- **The distro images, with the network** (`rulidot --distro alpine|debian [--cpus 4]`, the images downloaded by
  the CLI; Alpine 3.24 and Debian 13), each on one CPU and on four, and the same on Rulidot's own kernel:

  | | |
  |---|---|
  | The address | DHCP gives `10.0.2.15/24`, the route and the name server |
  | The host through the NAT | A file fetched from a server on the host's `127.0.0.1` (`wget http://10.0.2.2:PORT/`) |
  | Names | `getent hosts example.com` through `10.0.2.3` |
  | The world | `http://example.com`, and `https://example.com` over TLS with certificates from a mounted directory of the host (`--mount`, 9P) |
  | A package | `apk add tree` and `apt-get update && apt-get install tree` from the distributions' repositories, and the program run |
  | A forwarded port | A server in the guest answers the host on `--forward HOSTPORT:GUESTPORT` |

  All of it works on these kernels as on Rulidot's own. A run of all of it took 3.0 s with Alpine on one CPU
  (3.4 s on Rulidot's own kernel), 3.8 s on four (4.1 s), and 12 s and 15 s with Debian (11 s and 14 s); one run
  each, most of it the network.
## With the lines of the source

`eng/kernel/rulidot/build.sh --debug` builds both kernels with their lines ([compiler-codegen.md](design/compiler-codegen.md#the-lines-of-the-source), The lines of
the source): the kernel's C files are compiled with clang's `-g`, `rilica compile --debug embedded` puts the PDB
into the assembly's file, and ILRepack carries it into the merged assembly, with the lines of the C# parts. Rulidot
is unchanged: the runtime's stack traces then name the C file and line of the kernel's frames. The kernel's own
dump of its stack asks the host for one (`show_stack`, by the import `wasm_dump_stacktrace`). After
`echo t > /proc/sysrq-trigger`, in `dmesg` (`LINUX` for the directory of the tree):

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
| Points (a run of code of one line) | 271,783 | 295,978 |
| Source files | 1,272 | 1,351 |
| The PDB | 1.65 MB | 1.79 MB |
| The assembly, merged: with the lines (without) | 16.8 MB (15.8 MB) | 18.4 MB (17.4 MB) |

- Every line of the trace above is that of the call the frame is at: `sysrq.c:611` is `op_p->handler(key);`,
  `core.c:8564` is `sched_show_task(p);`, `inode.c:342` is `rv = pde_write(pde, file, buf, count, ppos);`.
- The trace is the same on the SMP kernel with two CPUs, and with the kernel precompiled by crossgen2
  (`--precompile`), which keeps the lines.
- The compiler does not change the kernel's code for it: of the same bitcode, the methods compiled with
  `--debug` and without are the same bytes, all of them, and the compilation has the same identity.
- What `-g` does to the C compiler's own output is another matter. With clang 22.1.8 the kernel's IR has the same
  functions, blocks and instructions of each kind with `-g` and without (`rilica inspect vmlinux.a`). With clang
  18.1.3 it has two functions and eleven instructions fewer: a dozen of 23,400 functions come out differently
  (`add_grhead` is inlined into `add_grec`, the LZ4 decompressor's code is laid out another way), so a kernel
  with lines built by clang 18 is not instruction for instruction the kernel without them. The data is the same,
  every symbol at the same address.
- The kernel's buffer for the host's trace is 2,000 bytes (`WASM_STACKTRACE_MAX_SIZE`), which the full paths fill
  after about ten frames. clang's `-fdebug-prefix-map=LINUX=.` makes the paths relative to the tree (seen with a
  small program; a kernel was not built so).
- The lines are off by default. They are a megabyte in each assembly, and the bitcode the build keeps is ten
  times the size (a bundle of 253 MB for 26 MB), which `rilica compile` takes 3 s longer to read (10.2 s for 7.2 s
  for the UP kernel; writing the lines is at most 0.3 s of it).

## Speed

Against Rulidot's own kernel of the same sources (clang 22, `wasm-opt`, Rulidot's compiler), on the same machine.

**Start.** A machine booted to the base shell and one program run (`--exec true`, the median of seven or nine
runs): 1.01 s with this kernel and 1.13 s with Rulidot's own where the JIT compiles them (1.60 s and 1.88 s on four
CPUs); 71 ms and 66 ms as Native AOT executables (133 ms and 144 ms on four CPUs), which is what one run differs
from the next by.

**The kernel's own work** is measured by [eng/bench/kbench.sh](../eng/bench/kbench.sh): a program for the guest
without a C library that times twelve paths (`getppid`, `read` and `write` of a byte, `stat`, `open` and `close`,
`mmap`, page faults, a pipe, a switch between two processes, `fork`, a file on tmpfs), run in the base shell of
each subject in turns. The time of this kernel as a multiple of Rulidot's own (the geometric mean over the twelve;
of the least of nine runs, and of their medians):

| | Least | Median | Before functions were inlined |
|---|---|---|---|
| Native AOT with a profile of each kernel, one CPU | 0.97 | 0.96 | 0.98, 0.98 |
| Native AOT with a profile of each kernel, two CPUs | 0.98 | 0.98 | 0.99, 0.98 |
| Native AOT without profiles, one CPU | 0.96 | 0.96 | 1.00, 1.00 |

A run differs from the next by a few percent on a quiet machine and by more on a busy one (an earlier round of
these numbers had 0.85 for a least and 0.97 for its median), and one build of an executable from another by as
much. So: this kernel is as fast as Rulidot's own, and a few percent faster in page faults (0.84), `mmap` (0.95), a
switch between processes (0.89) and opening a file (0.95). These were found on the way:

- **Functions are inlined when the methods say so** ([compiler-codegen.md](design/compiler-codegen.md#inlining), Inlining). The JIT inlined 1% of the
  calls from one function of the kernel to another. With small functions and those with one call marked to be
  inlined, the twelve paths take 4% less without a profile (page faults 13%, `open` and `close` 9%, `fork` 8%) and
  1 to 2% less with one (`fork` and `open` 7%), since a profile lets the JIT inline more of what runs often by
  itself. A start under the JIT is 3 to 11% shorter. The executable with both kernels is 5 MB larger (56 MB).
- **The profile is the kernel's.** Rulidot compiles its Native AOT executables with a profile of what the code
  does (`eng/aot-pgo.mibc`), counted on its own kernel's methods. With that profile this kernel was 8 to 15%
  slower than Rulidot's own, which the profile makes 8% faster. Rulidot's `eng/aot-pgo.cs` makes the profile of
  whatever kernel assemblies are in `kernel/`, these as well, unchanged: it is to be run after the kernels are
  put there, as `eng/update-kernel` does.
- **A field's offset belongs after the mask** ([compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#memory), Memory). Each field's address was masked on
  its own, which cost 11% over the twelve paths (1.16 times Rulidot's own before, 1.03 after, without profiles).
- **A memory of at most 4 GiB needs no mask** ([compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#the-width-of-a-pointer), The width of a pointer). The kernel's link
  says that its memory may be 1 TiB, and so every pointer is masked to what the memory reserves. A machine of at
  most 4 GiB has a mask of the low 32 bits: built with `--max-memory 4294967296`, the kernels take those of a
  pointer and load no mask, which is 3.9% fewer instructions over the twelve paths ([Counted](#counted)). Rulidot
  gives such a kernel no more than 4 GiB (`--mem 8192`: "this kernel has from 1 MiB to 4096 MiB of memory"), so it
  is a kernel beside the one for any memory, and not the default.
- **LLVM can optimize the kernel as one module** ([ir-and-linker.md](design/ir-and-linker.md#link-time-optimization), Link-time optimization). The kernel's
  files are compiled one by one, and a function is inlined only into callers in its own file. Built with `--lto`,
  LLVM links the 1,154 modules of the kernel into one and runs its `-O2` passes over that before the kernel is
  compiled: 2.6% fewer instructions over the twelve paths, and fewer in each ([Counted](#counted)). The kernel is
  40% more CIL and each of the two takes over a minute longer to compile, so it is asked for. It starts and runs
  the twelve paths on one CPU and on two; nothing else of it was tried.
- **A branch on two conditions is a jump for each** ([compiler-codegen.md](design/compiler-codegen.md#a-branch-on-two-conditions), A branch on two conditions). C's
  `a && b` reaches the compiler as one branch on both comparisons where the second costs little, and the JIT makes
  a value of each, combines the two and tests the result. As two jumps the kernels run 1.5 to 1.8% fewer
  instructions over the twelve paths, and the one for at most 4 GiB runs them in 2% fewer cycles
  ([Counted](#counted)).
- **A branch on a comparison compares and jumps, and an exchange on one CPU is one comparison**
  ([compiler-codegen.md](design/compiler-codegen.md#a-branch-on-a-comparison), A branch on a comparison). These were found by reading the code that the JIT makes of
  the whole kernel (every method compiled fully optimized, .NET 10 on x64: 3,043,633 instructions for one CPU) in
  place of counting what twelve paths run, and are counted the same way:

  | | CIL | Instructions of the JIT's code |
  |---|---|---|
  | A comparison and its jump as one instruction, one jump where the true target follows | 5.1% less | the same (0.03% more) |
  | Whether an exchange happened is a jump and a constant, and such flags are not masked | the same | 0.97% fewer |
  | A rotation is the processor's | the same | 0.18% fewer |
  | All of them, with the functions marked to be inlined as before | 5.2% less | 1.12% fewer |

  With 106 more functions at most 100 bytes of CIL and so inlined, the kernel's code is 0.3% more instructions
  than before in all (1.0% more for several CPUs), as it is with any function more that is inlined. Of what the
  twelve paths run it is less than of the code ([Counted](#counted), Three more, counted apart): 0.5% fewer
  instructions (the exchange is 0.3 to 0.7% of most paths, the rotation 1.6% of `fork`, a comparison that jumps
  none), in cycles that are 0.3 to 0.6% fewer by the least of fifteen runs, which is at the edge of what the
  cycles tell.
- **The offset of a masked pointer is kept** ([compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#memory), The offset of a masked pointer is kept). Two
  in three of the accesses that mask a pointer mask one that an access before them in the function has masked,
  and the JIT finds some of those. With a local for the offset, the kernel that masks runs 0.8% fewer instructions
  in up to 1% fewer cycles. A pointer that is cut to 32 bits has none: with it the kernel for at most 4 GiB ran
  1.6% fewer instructions in as many cycles as without ([Counted](#counted), Instructions that take no time).
- **A page that is new is written to first** ([compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#memory), Memory). A page fault took 1.4 times as
  long on this kernel as on Rulidot's own, with fewer instructions. The time was the host's own page faults: one
  for every fourth page fault of the guest on this kernel, and one for two thousand on Rulidot's own. The kernel
  clears a page before it maps it, and .NET reads the first byte of a block that long before it clears it, so
  the host's kernel saw a page that nothing had touched read first: it gave the large page of zeroes for the
  2 MiB around it, and then small pages one by one as each was written (Rulidot asks for large pages, and gives
  the memory that the guest reports free back every two seconds, so the guest's free pages are new again and
  again). With the first byte written before the block, the page fault takes 0.97 of the time on Rulidot's own
  (599 ns for 616 ns, the least of nine runs; 874 ns before), and the host faults as seldom as for Rulidot's own.
  A copy is checked the same way, and so was a page that is copied to first, which is how a file is written:
  `dd` of 128 MiB from `/dev/zero` to a new file wrote 0.77 to 0.80 GB/s before and 1.7 to 1.8 GB/s with it (three
  runs each; written again over the same pages, which are large ones now, 4.2 to 4.3 for 3.9 to 4.0 GB/s), with
  16,000 page faults of the host over the run for 49,000. Rulidot's own kernel fills by a loop that only writes,
  and copies as this kernel did: 0.61 to 0.73 GB/s, 54,000 faults. The copies that are long take a call more:
  1.7% more instructions for the 32 KiB through a pipe and 0.6% for the page of a file, none for the other ten
  paths. (The host was Linux 6.6 under WSL2; one that gives no large pages has two faults for one at each page.)
- **Barriers** ([compiler-codegen.md](design/compiler-codegen.md#atomic-operations), Atomic operations). `Interlocked.MemoryBarrier()` is twice as slow in a
  small function as the atomic operation on a word of the stack that the kernel writes its barriers as; a full
  barrier is now an atomic operation on a word of the state. The kernel can also be built without Rulidot's patch
  `0012`: its fences are then compiled as what they are, and the read and write barriers cost nothing on x64. It
  boots and runs on four CPUs so; the twelve paths showed no difference.

### With Rulidot's workloads

Whether a machine is slower with this kernel than with the one compiled from WebAssembly is told by what Rulidot
measures itself with: its own suite (`eng/bench` of Rulidot: the start of a machine and of containers, loops of
integers and of SIMD, system calls, the shell, Redis, Node.js, .NET, PostgreSQL, a build by the .NET SDK, VP9, the
network, 9p and ext4). [eng/bench/suite.sh](../eng/bench/suite.sh) runs it on Rulidot's own kernel and on this one
in turns, for one CPU of guest code and one kind of executable at a time. The two are worktrees of one commit of
Rulidot that differ in `kernel/` alone, each built by the suite's runner, and a Native AOT executable is compiled
with the profile of the kernel that it has.

Measured for Rulidot `4608f4a` with the kernels of Rilica `4733e4a` (clang 22.1.8) against the kernel in
Rulidot's repository, on virtual machines of four cores that have no counters to read, each pair of kernels on one
machine. The suite's standard tier is 29 workloads. The time of this kernel as a multiple of Rulidot's own is the
geometric mean over the values of a run that are times or rates (a rate the other way up), each the median of
its rounds:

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

(`il` does not run in a Native AOT executable, the hypervisor needs KVM, which these machines have not, and five
of the workloads are for `jit` alone. The kernel is precompiled by crossgen2 for Rulidot's containers and for its
command-line tool with `--precompile`, and left to the JIT by the tool without it.) Every workload ran on both
kernels in every run. So: a machine is as fast with this kernel as with Rulidot's own, with each CPU of guest
code and each executable, and somewhat faster where the JIT compiles the kernel. What the other runs are apart by
is what one run is apart from the next by on such a machine: a value's median of five rounds differs by a tenth
between two runs of one kernel.

- **What the runner marked with the kernel compiled ahead did not come again.** It marks a value whose medians
  are apart by more than the value's threshold and twice the spread, and by a rank test. Marked slower, apart from
  `count` below: a pipe of two programs on Debian with two CPUs (1.09), and with Native AOT a loop of Node.js's
  zlib (1.12) and two of .NET's vector loops (1.66 and 1.91). Ten rounds of those workloads alone had 0.99, 0.97,
  1.00 and 0.99, none marked: the vector loops take one of two times from run to run on either kernel (95 or
  155 ms), and the slower fell on this kernel four times in five in the one run and on Rulidot's own in the
  other. Marked faster were a build by the SDK (0.93), an echo through the relay (0.91), small files over 9p
  (0.88), `stat` (0.88) and the first start of a container (0.89). Three rounds mislead more: the string loops of
  `kv` were 1.24 with the interpreter and Native AOT, by two slow rounds of the three, and 0.99 to 1.05 in ten.
- **`count` with two CPUs is not a value.** The workload counts the host's instructions of a guest program, and
  its report reads the line of the first CPU: with two, the program is on the second in some rounds, and the
  value is 400 million for 13,912 million. Two of the marks with two CPUs are those, one each way.
- **Over the seven runs with the kernel compiled ahead**, a value's ratios have a geometric mean with a median of
  1.001 over the values. Faster in every run: the start of a machine with Ethernet (0.85, the four runs that
  have it), `stat` (0.90) and the removal of files on ext4 (0.91). Slower in every run: `sort` and `uptime` in the
  base shell (1.07 both) and what a machine sends over its Ethernet (8% less). With the rounds of all the runs
  together a rank test tells each of the six from chance (p 0.0001 to 0.03). Measured again on one machine, the
  three that were slower were not: ten rounds of the two shell commands had 1.10 and 0.93 with rounds a quarter
  apart, and twice ten of the Ethernet had 3% and 1% more sent. The shell's two are what to measure where a
  machine is quiet.
- **Where the JIT compiles the kernel** (the third row: Rulidot's command-line tool without `--precompile`),
  system calls take 0.84 of their time (`fork` 32 for 50 µs, `stat` 323 for 479 ns; `mmap` and `sched_yield`
  marked, and a string loop of `kv` that is none of the kernel's work), Redis 0.83 and the start of a machine
  0.86 (0.96 s for 1.12 s). Rulidot's own kernel is slower there than precompiled, where `fork` takes 39 µs: its
  largest functions are past what the JIT optimizes and are compiled in parts, and this kernel has none that
  large ([What was measured](#what-was-measured)). Two values are slower, and were again in ten rounds: the
  first snapshot that a process takes of a machine, 36 ms for 24 ms (compiled ahead it is 20 for 19 ms, and 10
  for 10), and `npm --version` in Node.js's container, 1.15 and then 1.14 (0.93 to 1.06 in the seven other
  runs). The transfers over the network, 1.11 and 1.14 in the run, were 0.92 and 0.98 in ten rounds.
- **Right after the start the JIT has more of this kernel to compile.** A run of the twelve paths
  ([eng/bench/kbench.sh](../eng/bench/kbench.sh)) in a machine that has just started, four seconds from the
  start of the process to its end, took 1.09 times as long with this kernel at the median of 69 starts of each in
  turns (p 0.007 by a rank test), and the least of them much the same (0.98 to 1.07 in the five sets that the 69
  are). Precompiled, the same run has 1.00 for the least and 0.99 for the medians, and with the JIT's tiers off
  1.02 for both. The JIT compiled 7,216 methods in such a run for 6,423 with Rulidot's own kernel (whose Wasm
  has been through `wasm-opt`, which inlines), and had brought 845 of them to its optimizing tier by the end
  for 1,172: more of the code is still as the JIT first made it. A start is fast or slow as a whole on either
  kernel, so a few starts say little: with the paths run three times in one start the medians were 1.07, 1.20
  and 1.15 (eight starts each; the least 1.02, 1.00 and 0.99), and with twelve times in one start they were
  between 0.76 and 1.25, below 1 in eight of the twelve (six starts each).

### Counted

A change of a few percent is not told by those times. It is told by the instructions that the processor runs:
`eng/bench/kbench.sh --count` runs each subject through [eng/bench/count.c](../eng/bench/count.c), which reads the
processor's counters (`perf_event_open`: Linux, and a machine that lets a user read them, which many virtual
machines do not) for every thread of the host, in user mode, and counts each line of the benchmark when it
arrives. For each path it prints the instructions of an operation, its cycles, its branches and the branches
mispredicted: every subject's median, how far its runs are apart (the most less the least, as a part of the
median), and the ratio to the first subject.

On another machine (a Ryzen 7 255 with 16 threads; Ubuntu 26.04 under WSL2, whose guests have the counters;
Ubuntu's clang 22.1.2 and .NET 10.0.16), with Rulidot at `6a1170a` and the JIT's tiers off: seven runs in turns of
this build's kernel, of the same kernel once more, and of Rulidot's own.

| | Instructions for an operation | Its runs apart | The same kernel again | Rulidot's own |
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
| The geometric mean | | | 1.000 | 1.046 |
| The whole run, with the start and the warm-up (millions) | 29,652 | 0.09% | 1.000 | 1.100 |

- **What the counts tell.** The same kernel against itself is 1.000 in the instructions of every path but `fork`,
  and so is another build of the same sources from nothing (three runs). A change of a tenth of a percent shows in
  the instructions of nine paths, and one of a percent in those of the larger pipe and of the switch. `fork` is 3
  to 5% apart from run to run on this kernel (0.4% on Rulidot's own). The branches are as steady as the
  instructions. The cycles of a path are 1 to 69% apart and its mispredicted branches 6 to 74%: what a layout of
  the code does to those takes many runs to see.
- **What the times tell of the same two builds**, not counted and with the JIT as it is by default, in seven runs:
  the medians of a path are 0.92 to 1.04 of each other, and `stat` and `open` have two speeds (`stat` took 288 ns
  in one run of the fourteen and about 500 ns in the others).
- **Instructions are not the time.** Rulidot's own kernel runs 4.6% more instructions over the twelve paths, and
  31% more for a switch between two processes, which takes 3% longer on it (8,109 ns for 7,882 ns, the least of
  seven runs that were not counted). The page fault was the other way: 876 ns on this kernel for 623 ns on
  Rulidot's own, with 2% fewer instructions. What made it 1.4 times as slow was not in what the host runs in user
  mode: it was the host's own page faults, of which the processor's counters for user mode show nothing and the
  kernel's count of a thread's faults shows all (A page that is new is written to first, under Speed).
- **The times of a counted run are longer**, and its table says that they are: counted, a switch between two
  processes took 52 µs for 8 µs, `fork` 108 µs for 25 µs and this kernel's page fault 1.6 µs for 0.9 µs. The
  processor's counters are saved and restored with each of the host's threads, which is presumably what is slow
  under WSL2; the paths that stay in one thread take what they took.
- **The JIT's tiers are off when it counts** (`DOTNET_TieredCompilation=0`, unless the environment has the
  variable). With them, five runs of a path were up to 68% apart in their instructions (`read` 37% and `write`
  41% on Rulidot's own kernel, `stat` 68% on this one), and within 1% for three of the twelve paths on Rulidot's
  own kernel and for five on this one: the JIT compiles a method again in the background when it has been called
  for a while, and that work, and the slower code before it, fall into one path or another. With the tiers off a
  method is compiled once, in full, when it is first called, which the warm-up has done. The times are not worse
  for it, and some are better: `getppid` took 36 ns for 46 ns, and `stat` its faster speed in every run.
- **The program rests after each line** (`kbench 20`: 20 ms). A line is counted when it has arrived, a moment
  after it was written, and without the rest whatever the next path has done by then is counted with the path
  before. A machine that sleeps runs about 25 million instructions a second (a run that sleeps for 8 s against one
  that sleeps for 4 s), so a rest is half a million of them, where a path is 160 to 2,000 million.

**Three changes by the counts** (before the first byte of a long block was written first, which the pipe's and the
file's rows are 1.7% and 0.6% more with). The same linked kernel compiled four ways, as a multiple of Rulidot's own kernel's
instructions for an operation (five runs in turns, on that machine): as above; with the methods saying what to
inline ([compiler-codegen.md](design/compiler-codegen.md#inlining), Inlining); with that for a memory of at most 4 GiB (`--max-memory 4294967296`:
[compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#the-width-of-a-pointer), The width of a pointer); and with both and LLVM's passes over the kernel as one module
(`--lto`: [ir-and-linker.md](design/ir-and-linker.md#link-time-optimization), Link-time optimization).

| | Rulidot's own | As above | Functions inlined | And at most 4 GiB | And `--lto` |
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
| The geometric mean | | 0.956 | 0.943 | 0.906 | 0.882 |
| The whole run, with the start and the warm-up (millions) | 32,629 | 0.908 | 0.949 | 0.920 | 0.946 |

- **Inlining is 1.3% of the instructions** over the twelve paths where the JIT has no profile and compiles each
  method once: 7.7% of `fork`, 1.5 to 1.7% of `stat`, `open`, `mmap` and the page fault, and nothing of the paths
  that are mostly the CPU for guest code (`getppid`, `read`, `write`, the pipes). The same kernel with
  `--no-inlining` is 1.000 of the one above in every path but `fork` (1.001). The whole run has 4.5% more
  instructions for it, presumably the JIT's own: it compiles what is inlined again in each caller, and most of a
  run is the start.
- **Without the mask it is 3.9% more**: 6% of `stat` and `open`, 4 to 5% of `mmap`, `fork`, the pipes and the file,
  2 to 3% of `read`, `write`, the page fault and the switch, and half a percent of `getppid`. The CIL of the kernel
  is 7% smaller (9.8 MB for 10.6 MB), and 172 functions more are within the sizes that are inlined.
- **With LLVM's passes over the whole kernel it is 2.6% more**, and every path has its part: 3.7 to 3.9% of
  `getppid` and the file, 2.5 to 3.0% of `read`, `stat`, `open`, `mmap`, the page fault and the pipes, 1.9% of
  `fork`, 1.4% of `write` and the switch. The paths that the files' own inlining and the JIT's left alone are among
  them. The CIL is 41% larger (13.8 MB for 9.8 MB), of which the JIT compiles what runs: the whole run, most of
  which is the start, has 2.9% more instructions. The same module made by LLVM's own tools (`llvm-link`, `opt`)
  and compiled is as many bytes of CIL and has the same counts; and the modules only linked, without the passes,
  have the counts of the kernel that LLVM does not link.
- **Where the instructions are**, by a sampling of the same counter over the twelve paths (the kernel with the
  functions inlined): 58% in the kernel's code on average (22% of `getppid`, 88% of `stat`), and the rest in the
  CPU for guest code and in the runtime. A tenth of all of them is `kw_user_addr`, the kernel's walk of a
  process's page table for every access to its memory (42% of `stat`, and as much on Rulidot's own kernel); after
  it `user_mode_loop` (4%), and then some three hundred functions of 2.3% and less. No one function is left that
  a path's instructions are in.
- **`kw_user_addr` is the kernel's to make shorter.** Its code for the access that needs nothing done (the page
  is there, and marked as accessed) is in one function with the walk that faults, which calls and has a variable
  on the stack, so every access pays for a frame and for the registers that the calls must not lose. With the
  walk that faults in a function of its own (a change of `arch/wasm/mm/fault.c` that was tried in a copy of the
  tree, and is not part of any kernel here), the twelve paths have 2.2% fewer instructions: 9.6% of `stat`, 5.5%
  of `open`, 3.9% of the 32 KiB through a pipe, 2.7% of `read`. Nothing the compiler does to the one function
  came near: with the variables of the stack that are only written to not stored and given no place (184 in the
  kernel; `READ_ONCE()` of a structure leaves one), the paths had 1.000 of their instructions.
- **What gained nothing**, each as a multiple of the kernel for at most 4 GiB: more inlining by the methods (150,
  200 and 300 bytes of CIL in place of 100: 0.998, 0.995 and 0.996, the last two with 8 and 16% more instructions
  in the whole run; 2,000 in place of 1,000 for a function with one call: 0.999); an edge that goes around a block which only branches on a
  phi (1.000); a `select` between a condition and a constant as an `or` or an `and` in place of the helper
  (1.001); the state in an object in place of static fields, as the SMP kernel has it (1.019); a pointer that is
  only ever an address loaded as its low 32 bits (1.000), the flag of a `cmpxchg` taken for the 0 or 1 it is
  (1.000), and the locals of the methods that keep offsets left as the stack has them, where they are zeroed
  (1.000). And the order of the blocks cannot gain much in instructions: a jump that is no call, return or
  condition is 1.2 to 3.0% of them (61 of the 4,976 of `stat`, 3,317 of the 134,685 of `fork`), and a third to a
  half of the conditional branches are taken as the blocks lie now. What it would gain is in the time of a
  branch, which the counts do not show.

**Two more, by the counts and by the cycles.** A branch on two conditions as a jump for each, and the offset of a
masked pointer kept ([compiler-codegen.md](design/compiler-codegen.md#a-branch-on-two-conditions), A branch on two conditions; [compiler-memory-and-calls.md](design/compiler-memory-and-calls.md#memory), The offset of a masked pointer is kept):
three kernels before and with them, as a multiple of Rulidot's own kernel's instructions for an operation (five
runs in turns, on that machine). The kernels before are those of the table above with the first byte of a long
block written first: the one that masks (Functions inlined), the one for at most 4 GiB, and that one with `--lto`.

| | Rulidot's own | Masked | Its offsets kept | And two jumps | At most 4 GiB | Two jumps | And `--lto` | Two jumps |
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
| The geometric mean | | 0.944 | 0.937 | 0.923 | 0.908 | 0.892 | 0.884 | 0.868 |
| The whole run, with the start and the warm-up (millions) | 32,625 | 0.949 | 0.939 | 0.930 | 0.921 | 0.911 | 0.947 | 0.936 |

What those instructions are in time is asked of the cycles, which take more runs to tell: a kernel with a change
against the one without, in fifteen runs in turns, by the geometric mean over the twelve paths of the least of a
path's runs and of their median, and by the median of the whole run. Two numbers are two such sets of runs.

| Against the kernel without | Instructions | Cycles: the least | The median | The whole run |
|---|---|---|---|---|
| At most 4 GiB: two jumps | 0.983 | 0.976 | 0.980 | 0.988 |
| At most 4 GiB: the offsets of cut pointers kept (which is not done) | 0.984 | 1.006 | 1.004 | 1.001 |
| At most 4 GiB: both (not done) | 0.967 | 0.998, 0.993 | 0.994, 0.980 | 0.991, 0.989 |
| Masked: two jumps | 0.986 | 1.003 | 1.003 | 0.997 |
| Masked: the offsets kept | 0.992 | 0.994, 0.988 | 0.995, 0.992 | 0.989, 0.991 |
| Masked: both | 0.978 | 0.991, 0.985 | 1.000, 0.990 | 0.988, 0.985 |

- **Two jumps are 1.5 to 1.8% of the instructions**: 3.6% of the file's, 2.2 to 2.7% of those of `stat` and the
  pipes, 1.4 to 1.9% of `read`, `write`, `open` and the switch, 1% of `mmap`, the page fault and `fork`, half a
  percent of `getppid` (of the kernel for at most 4 GiB; where the kernel masks, less of most). The branches are
  1.3% more, and the mispredicted ones of the whole run 0.98 to 1.00 of what they were. In the kernel for at most
  4 GiB the two jumps are 2% of the cycles as well, in two sets of runs (the five of the table above have 0.981).
  In the kernel that masks the cycles show nothing of them.
- **The masks kept are 0.8% of the instructions**: 1.5 to 1.7% of `read` and `write`, 1.1 to 1.4% of the byte
  through a pipe and the file, 0.3 to 0.8% of the others, nothing of `stat`. The cycles are 0.5 to 1.2% fewer,
  which is no more than two sets of runs differ by.
- **Instructions that take no time.** A pointer that is cut to 32 bits was given the same local for its offset:
  the kernel for at most 4 GiB then ran 1.6% fewer instructions, twice what the masks are, and no fewer cycles
  (1.006 and 1.004). What was saved is `mov eax, edi`, a move from one register to another, which the processor
  makes where it renames its registers and never runs; what was added is a local, in a register that a call
  keeps or on the stack. So it is not done, and the instructions of the tables are not all time: LLVM's passes
  over the whole kernel are 2.6% of the instructions and 3% of the cycles (2.6 to 3.7% in two sets of five runs),
  the two jumps of the kernel for at most 4 GiB are as much of the one as of the other, and the cut pointers'
  1.6% were nothing.
- **What the cycles tell.** The geometric mean of twelve paths, each by the least of fifteen runs, was 0.5% apart
  between two sets of runs of the same two kernels, and by the median 1.4%. A percent is at the edge of it.
- **Where the cycles are**, by a sampling of the cycle counter over the twelve paths (the kernel for at most
  4 GiB, before these two): 53% in the kernel's code, 27% in the CPU for guest code, 15% in native code and 5%
  elsewhere, half of that in .NET's own library (of the instructions: 54, 30, 13 and 4%). The native code is the
  copies of long blocks (5.6% of all cycles under `Ops.CopyLong`, most of it the C library's `memmove`, for the
  pipe and the file), the runtime and the dynamic linker's `__tls_get_addr` under the loop of the CPU for guest
  code (`CpuEngine.RunBlocks`, 3.0%), the switch between tasks (`TaskSwitcher.SwitchTo`, 1.8%) and the clearing
  of new pages (1.3%). Those are the host's and the C library's, and nothing that the compiler makes shorter.

**Three more, counted apart.** A comparison that jumps, the exchange of one CPU as one comparison and a rotation
([compiler-codegen.md](design/compiler-codegen.md#a-branch-on-a-comparison), A branch on a comparison; Values, A rotation), which were found in the code of the whole
kernel and not on these paths. The kernel that masks, before and with them, was compiled five more ways from the
same linked kernel: with the three and the functions marked to be inlined as before (the smaller CIL marks 106
more), with only the marks moved, and with each of the three alone. The instructions of an operation as a multiple
of the kernel before (fifteen runs in turns of the seven, on that machine):

| | Before | The three | The marks as before | Only the marks | Only the jumps | Only the exchange | Only the rotation |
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
| The geometric mean | | 0.995 | 0.996 | 0.999 | 1.000 | 0.997 | 0.999 |
| The whole run, with the start and the warm-up (millions) | 30,353 | 0.996 | 0.992 | 1.004 | 0.999 | 0.997 | 0.997 |

And the cycles as in the table before this one; the three were counted against the kernel before in three sets
of runs for one CPU, and once each with two CPUs and for at most 4 GiB:

| Against the kernel without | Instructions | Cycles: the least | The median | The whole run |
|---|---|---|---|---|
| Masked: the three | 0.995 | 0.996, 0.997, 0.994 | 0.978, 0.996, 0.994 | 0.991, 0.993, 0.998 |
| Masked, two CPUs: the three | 0.998 | 0.996 | 1.001 | 0.997 |
| At most 4 GiB: the three | 0.997 | 0.999 | 0.997 | 0.994 |
| Masked: the three, the marks as before | 0.996 | 0.997 | 1.007 | 0.992 |
| Masked: only the marks | 0.999 | 1.008 | 1.006 | 1.006 |
| Masked: only the jumps | 1.000 | 0.998 | 0.993 | 0.994 |
| Masked: only the exchange | 0.997 | 1.001 | 1.000 | 0.998 |
| Masked: only the rotation | 0.999 | 0.994 | 0.991 | 0.994 |

- **The exchange is 0.2 to 0.7% of the instructions of eight paths** (0.7% of the byte through a pipe, 0.5% of the
  switch, 0.4% of the page fault and the file, 0.3% of `open`, `mmap` and the larger pipe, 0.2% of `fork`), **the
  rotation 1.6% of `fork`** and of nothing else, and **a comparison that jumps none**: the JIT made the same code
  of the comparison and the branch after it, and what the instruction gives is the CIL, 5% less. The moved marks
  are 0.1 to 0.2% fewer on seven paths and 0.4% more in the whole run, where the three with the marks held are
  0.8% fewer. Of the code of the whole kernel the three were 1.12%: what runs on these paths has less of them
  than what is there.
- **The cycles are 0.3 to 0.6% fewer by the least** in each of three sets of runs for one CPU, and that is at the
  edge of what they tell. `fork` has 1 to 4% fewer wherever the rotation is (0.962, 0.976 and 0.978 here; 0.990,
  0.964 and 0.981 in the other sets of one CPU).
- **Where the code lies is several percent of `open` and `close`.** With the three its cycles were more in every
  set, with fewer instructions: 1.3 to 4.3% by the least of a set's fifteen runs, and 1.3% by the least and 0.9%
  by the median of all 65 runs of the kernel that masks. No change is the cause. Alone, the exchange has 5.5% more by the least and the moved marks 4.9%
  (2.0% and 1.8% by the median), the two together with the rest 1.8%, and the three with the marks held none. And
  with the rotation alone the path runs the very instructions of the kernel before (6,507.5 of them, 915.7
  branches) and has 14% fewer of its operations from the decoder in place of the cache of decoded operations
  (1,186 of 6,856 for 1,375 of 6,840), with 18% fewer misses of that cache; with the exchange alone 16% more come
  from the decoder, the cache misses 32% more often and the instruction cache is filled from the second level
  twice as often (41 times an operation for 20). This path is the one that does not fit: a fifth of its
  operations come from the decoder, for 8% of `stat`'s and nearly none of `getppid`'s. What differs with the
  rotation alone is where the code lies (a method that rotates is shorter, and the methods compiled after it
  presumably lie that much earlier), so a few percent of this path's cycles are that, and any change moves it. A
  difference of that size in one path is not read as a change's; the mean of the twelve is, and over the whole
  run the two kernels have the same misses (of the instruction cache, of the first level of its TLB and of the
  cache of decoded operations: within a percent). The processor's own events were counted for this by `count.c`
  with two of its counters set to them, five runs of each kernel.
- **A path has two speeds, and a median is which half the runs fell in.** In every one of the kernels `getppid`
  takes about 173 cycles in some runs and about 190 in others, and `read` 316 or 330, both slow in the same runs;
  26 of 65 runs of the kernel before were slow and 19 of 65 with the three, and in one set of fifteen nine or
  more of one kernel's, which is the 0.978 above. The larger pipe mispredicts 0.9 or 1.5 branches an operation by
  the run, in every kernel, and its median was 1.5 times the other's where more than half fell on one side. The
  least is not moved by it, and is moved by one or two fast runs instead: for a percent, more runs of both.

## What is left

- **There is no kernel file.** Whatever of Rulidot compiles a kernel when a machine starts has nothing to compile
  from: a checked memory (`--checked-memory`, or a process that cannot reserve the address space of the guard),
  and a start with `UseKernelAssembly` off. The study has the list (What is lost). Rulidot's own tools that read
  `kernel/unkernel.wasm` (`eng/update-kernel`, the tests of the kernel file) do not apply to these assemblies.
- **An assembly is for one build of Rulidot.Runtime's source**, as Rulidot's own saved assemblies are, and is made
  again when that changes. The study's answer is helpers with a version of their own.
- **Rulidot's containers** need the nine lines of [With the kernels of clang 22](#with-the-kernels-of-clang-22)
  in Rulidot to run on a saved assembly alone
  ([the patch](../eng/bench/rulidot/containers-saved-assembly.patch), which `eng/bench/suite.sh` applies to its
  copies).
- **The numbers of functions** are not wasm-ld's ([Against wasm-ld](#against-wasm-ld)). Nothing reads them from
  outside; a memory that is byte for byte wasm-ld's but for the banner would need the order of its relocations.
- **Debug information beyond the lines of the source**: see [design.md](design.md).
