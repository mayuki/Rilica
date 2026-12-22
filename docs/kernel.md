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

Nothing of the kernel's sources and nothing of upstream's wrapper is changed.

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
   ([design.md](design.md), The state), so that a host can run each CPU as an instance on one memory.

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

## How the pieces of the build are answered

| The build asks | Answer |
|---|---|
| An object for each C file | Bitcode: clang with `-emit-llvm`, added by the `clang` of the toolchain directory for a compilation of C to an object for WebAssembly. Not for `-S` (Kbuild reads constants from that assembly), not for `scripts/mod` (Kbuild reads the target's format from `empty.o`), not for another target (the vDSO) |
| The linker's kind and version | `Rilica 0.1.0 LLD 22.1.8`: Kbuild knows GNU ld and LLD, and takes the word after `LLD` as the version |
| Whether the linker has an option (`ld-option`) | An option that wasm-ld does not have is refused, as wasm-ld refuses it |
| `vmlinux.o` (`ld -r`) | An empty WebAssembly object. modpost and `nm` take it; the final link does not use it (no LTO) |
| The final link | Links, so that an undefined symbol or a misplaced section stops the build, and writes the bundle |
| `System.map` (`nm -n vmlinux`) | The bundle's symbol map: data and the script's symbols with their addresses; a function with its number in the table |
| `vmlinux` from `vmlinux.unstripped` (`objcopy`) | A copy: a bundle has no section to strip |
| The files of assembly (`entry.S`, `head.S`, `usr/initramfs_data.S`, the vDSO's image) | Assembled as before; the linker reads the objects ([design.md](design.md), Objects of assembly) |
| `global.get current` in inline assembly | A register global of the compiled program |
| `--shared-memory` (the SMP kernel) | Kept in the bundle: atomic operations are compiled as such |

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
  both. Other addresses differ by what another version of clang makes of the same sources; the same objects linked
  by wasm-ld and by Rilica have not been compared.
- The JIT compiles every method of both kernels. No method reaches a limit at which the JIT stops optimizing
  (60,000 bytes of IL, 2,000 locals), so none is split.
- The tool compiled ahead of time and the tool run by the JIT write the same file, byte for byte.
- Both kernels boot on `samples/KernelBoot` until `Run /init as init process` and the first call of the CPU
  contract's `Run`: the UP kernel with 24 tasks and 155 switches in 0.5 s. The SMP kernel is compiled with its
  state as an object and atomic operations as `Interlocked` ones, and boots on 1, 2 and 4 CPUs
  (`--cpus 4 --cmdline "console=hvc0 kw.smp=boot"`: `smp: Brought up 1 node, 4 CPUs`), each CPU an instance of
  the kernel's code on the one memory with tasks of its own, in 0.6 s; twelve boots of twelve on 4 CPUs got there.

## What is left for Rulidot's host to start it

The assembly's shape is Rilica's own ([design.md](design.md), The assembly). Rulidot's host starts a kernel through
the shape its own compiler writes, and the study's third step is an assembly of that shape, so that the host does
not change:

1. **The types the host asks for by name**: `Wasm.State` with the literal fields that say what was compiled,
   `Wasm.Binding` (a `WasmBinding` of `Rulidot.Runtime` with its fourteen members: memory, imports as delegates or
   providers, globals by number, the table's fill, exports by position), `Wasm.F{n}`.
2. **The description beside the code**: the resource `Wasm.Module`, a WebAssembly module without code that the
   linker writes: the types in the order of the compiler's type numbers, the imports and exports in the order of
   the binding's numbers, the table's size, the globals, the data image as segments.
3. **The state as an object** for the SMP kernel is there (`--state instance`), in Rilica's shape: every function
   takes the state as its last argument, as Rulidot's compiler has it. What is left is the names and the binding
   of the first two points.
4. **What Rulidot's module linker adds to the WebAssembly module** (`--link-builtins`: for each C# module the
   imports `Option`, `Text`, `Close` and the exports `<module>_words`, `_option`, `_text`, `_close`) as C compiled
   with the kernel, since nothing rewrites sections any more.
5. **The fingerprint**: a banner that differs from the WebAssembly kernel's, so that a snapshot of one is not
   restored into the other. The linker's name in the banner already makes it so.

None of it needs a change of the kernel: the entry points and `current` work as they are.
