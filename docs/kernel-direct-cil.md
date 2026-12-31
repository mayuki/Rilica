<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The kernel straight to CIL: Research & Design

> This is a copy of `docs/kernel-direct-cil.md` of [mayuki/Rulidot](https://github.com/mayuki/Rulidot) with its
> links made absolute. Paths that it names without a link are of that repository at commit
> [`7f3b2cc`](https://github.com/mayuki/Rulidot/tree/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15), or, where it
> says upstream's, of [pithings/unkernel](https://github.com/pithings/unkernel) at commit
> [`8a09fc1`](https://github.com/pithings/unkernel/tree/8a09fc177abc18a8b5b92dba0ddb2f1ee2a0ae2f).
>
> The study precedes the implementation: where it says that nothing is built, that was true when it was written. Rilica
> is what was built from it. [design.md](design.md) describes the result, and [kernel.md](kernel.md) the kernels built
> with it.

Rulidot's kernel is built as upstream unkernel builds it, as a WebAssembly module, and Rulidot compiles that module to
CIL ([architecture.md](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/docs/architecture.md), Wasm-to-CIL compiler). This document asks what it would take to leave
WebAssembly out: to compile Linux to CIL from the C compiler's own intermediate form, with nothing in between.

It is a study. Nothing of it is built. What it says of a way not tried is an estimate, and says so.

The measurements are of December 2026: this repository at `7f3b2cc`, upstream at the pinned commit `8a09fc1`
(Linux 7.3.8), on one x64 Linux host (4 cores, a Xeon at 2.1 GHz) with clang 18.1.3 and the .NET SDK 11.0.101.
[Reproducing the census](#reproducing-the-census) has the steps.

## In short

- **"Straight to CIL" means LLVM IR to CIL.** Only clang and GCC compile Linux, so the input is clang's IR
  (`-emit-llvm`). A linker and a compiler of Rulidot's own take it from there.
- **Five things have to be built:**
  1. a linker of LLVM bitcode, in place of upstream's patched `wasm-ld`;
  2. a compiler from IR to CIL, in place of LLVM's Wasm back end, `wasm-opt` and `WasmCompiler`;
  3. replacements for what `arch/wasm` has of Wasm itself: three files of assembly and one inline assembly;
  4. a format for the kernel's image and its instantiation in the host, in place of `WasmModule`, `WasmInstance`
     and `KernelPatch`;
  5. tests: conformance of the new compiler, and the same kernel run by both paths.
- **The first two are the core, and neither is a part of LLVM.** clang is given the `wasm64` triple as today and
  stops at IR. The linker links that IR, not CIL: when it runs there is no CIL yet. The compiler runs once, after
  the link, over the whole kernel.
- **The kernel's IR is a small language.** Measured on the UP kernel: 36 kinds of instruction, 32 intrinsics, no
  floating point, no vectors, no dynamic `alloca`, one inline assembly that means anything, 3 files of assembly.
  Linked into one module, 126 symbols stay undefined: 43 of the linker script, 79 of the host, 4 of the assembly.
- **Kbuild nearly works with bitcode objects as it is.** All 1,150 C files compiled, the archives, `ld -r` and
  modpost passed. Two steps stopped: `mk_elfconfig`, and the final link, which wants a linker script.
- **The generated code keeps today's conventions at first.** Much of them comes out the same unasked: clang's
  `wasm64` front end decides the C ABI, and CIL has `int` and `long`. The rest (the assembly's shape, the image's
  description) is chosen to be today's, so that the host starts the new kernel unchanged and the two are compared
  like for like.
- **What goes:** the patched `wasm-ld` (20 minutes to build), Binaryen, the patch that turns the UP kernel into the
  SMP one, and the rewriting of Wasm sections that links the C# modules in.
- **What is lost:** Wasm is also the form in which a machine compiles its kernel at start-up, in C# alone. Checked
  memory, whole functions for crossgen2, another kernel file and a stale saved assembly all fall back on it today.
  Without it each flavour is built ahead, and nothing falls back.
- **Speed:** there is room that is the CLR's own, as levers of a few percent each and some large ones in particular
  paths. The costs that dominate (the mask of a pointer, a task switch by threads, the JIT's code) are not Wasm's.
  Two of the larger levers can be measured on today's path first.
- **The risks:** the semantics of IR are Rulidot's to get right where LLVM's Wasm back end got them right; the IL
  must keep a method's locals few, which LLVM and `wasm-opt` do today; and the kernel drifts further from upstream.

## Today's path, and what WebAssembly does in it

```text
Linux C (arch/wasm)
  │ clang --target=wasm64, through upstream's wrapper (kernel/tools/fake-llvm)
  ▼
*.o (Wasm objects)
  │ wasm-ld with upstream's patches: GNU ld linker scripts, which the kernel's link needs
  ▼
vmlinux (wasm64)
  │ wasm-opt -g -O2
  │ eng/kernel-modules --link-builtins: imports and exports for the C# modules, by rewriting sections
  │ upstream's bundle.mjs: initramfs, command line, disk template, and the SMP kernel as a patch (KWP1)
  ▼
kernel/unkernel.wasm
  │ WasmCompiler (Reflection.Emit), then ILRepack with the C# modules
  ▼
kernel/unkernel.cil.dll, unkernel.smp.cil.dll
```

Wasm has seven roles in this, and each needs an answer:

| Role | Today | Straight to CIL |
|---|---|---|
| Code of a C function | LLVM's Wasm back end | clang stops at IR; Rulidot's compiler makes the CIL |
| Linking and the layout of data | `wasm-ld`, patched for linker scripts | a linker of bitcode with the script's layout |
| Optimizing the whole kernel | `wasm-opt -O2` | LLVM's own passes over the linked module |
| Linking C# to the kernel | imports and exports, added by rewriting Wasm sections | symbols bound to C# methods by name |
| The SMP kernel | a patch to the UP module (`KernelPatch`) | a second assembly, which the repository has already |
| What a machine reads of the kernel at run time | the module without its code, kept in the assembly | an image format of Rulidot's own |
| What a machine compiles at start-up | the module with its code | nothing: see [What is lost](#what-is-lost) |

## The kernel as LLVM IR: a census

### Method

Upstream's patch series was applied to Linux 7.3.8 and the UP kernel (`kw_defconfig`) was built with upstream's
toolchain wrapper changed in one place: a compilation of a C file to an object gets `-emit-llvm`, so the object is
LLVM bitcode. The objects were disassembled (`llvm-dis`) and counted by a script, then linked into one module
(`llvm-link`).

Three things make the numbers approximate, none of them by much:

- The compiler was clang 18, not the clang 22 that builds the repository's kernel.
- The tree had upstream's series without Rulidot's patches (`kernel/patches`), and upstream's stub in place of the
  kernel's CPU.
- The IR is as each file's `-O2` leaves it, before anything is optimized across files.

### What the kernel's IR is made of

1,146 objects hold 23,372 functions of about 1.48 million instructions (106 MB as text).

| | |
|---|---|
| Kinds of instruction | 36 |
| Floating point, vectors, `va_arg`, `invoke`, `callbr` | none |
| Intrinsics | 32 |
| Inline assembly | 23,861 calls of 5 templates, 4 of them empty |
| Module-level assembly | `.globaltype` declarations, and 48 weak aliases of `kernel/sys_ni.c` |
| Files of assembly | 3: `arch/wasm/kernel/entry.S`, `head.S`, `usr/initramfs_data.S` |
| `alloca` | 10,319, every one of a constant size |
| Largest function | 3,746 instructions (`sock_ops_convert_ctx_access`); 55 have more than 1,000, none 5,000 |
| Most basic blocks | 703 (`l2cap_recv_frame`) |
| Debug information | none in this configuration (`CONFIG_DEBUG_INFO_NONE`) |
| Branch weights (`likely`, `unlikely`) | present, as `!prof` metadata |

The instructions, by count:

| Instruction | Count | Instruction | Count |
|---|---|---|---|
| `br` | 251,516 | `lshr` | 8,288 |
| `getelementptr` | 227,857 | `ptrtoint` | 7,769 |
| `load` | 223,947 | `atomicrmw` | 7,533 |
| `icmp` | 168,574 | `sext` | 6,738 |
| `call` | 160,822 | `xor` | 4,699 |
| `store` | 107,393 | `inttoptr` | 3,675 |
| `phi` | 71,418 | `switch` | 3,466 |
| `and` | 48,315 | `mul` | 2,710 |
| `add` | 35,835 | `extractvalue` | 2,708 |
| `zext` | 27,676 | `unreachable` | 1,515 |
| `ret` | 23,326 | `ashr` | 1,209 |
| `select` | 15,987 | `udiv`, `sdiv` | 1,047, 947 |
| `or` | 15,644 | `freeze` | 875 |
| `sub` | 11,940 | `cmpxchg` | 752 |
| `trunc` | 11,459 | `urem`, `srem` | 280, 73 |
| `alloca` | 10,319 | `fence` | 35 |
| `shl` | 9,717 | `indirectbr` | 1 (`___bpf_prog_run`) |

Of the calls, 79,385 name their function, 19,828 go through a pointer, 37,748 are of intrinsics and 23,861 of inline
assembly. 409 call sites pass a structure by value (`byval`) and 308 take one back through a pointer (`sret`). 108
functions are variadic.

The intrinsics:

| Intrinsic | Count | Intrinsic | Count |
|---|---|---|---|
| `llvm.lifetime.end`, `.start` | 11,600, 10,160 | `llvm.umul.with.overflow` | 65 |
| `llvm.memset` | 5,183 | `llvm.ptrmask` | 50 |
| `llvm.memcpy` | 2,379 | `llvm.prefetch` | 44 |
| `llvm.fshl` | 2,005 | `llvm.ctlz` | 40 |
| `llvm.umin`, `umax` | 1,857, 896 | `llvm.ctpop` | 33 |
| `llvm.bswap` | 872 | `llvm.uadd.sat` | 27 |
| `llvm.smin`, `smax` | 552, 461 | `llvm.cttz` | 14 |
| `llvm.uadd.with.overflow` | 358 | `llvm.va_copy` | 13 |
| `llvm.usub.with.overflow` | 323 | `llvm.sadd.with.overflow` | 12 |
| `llvm.memmove` | 278 | `llvm.experimental.noalias.scope.decl` | 11 |
| `llvm.usub.sat` | 144 | `llvm.smul.with.overflow` | 9 |
| `llvm.abs` | 126 | `llvm.bitreverse` | 3 |
| `llvm.va_end`, `va_start` | 121, 109 | `llvm.wasm.memory.size`, `.grow` | 1, 1 |
| | | `llvm.ssub.with.overflow` | 1 |

The inline assembly:

| Template | Count | What it is |
|---|---|---|
| empty, clobbering memory | 21,423 | `barrier()` |
| `global.get current; local.set $0` | 2,273 | `get_current()` of `arch/wasm` |
| empty, output tied to its input | 120 | `OPTIMIZER_HIDE_VAR()`, `RELOC_HIDE()` |
| empty, with an input, clobbering memory | 41 | `barrier_data()` |
| empty, output in memory tied to its input | 4 | |

Integers are of 32, 64, 1, 8 and 16 bits, in that order of use. Other widths are rare: `i24` 1,975 times (bit
fields), `i128` 37, and `i56`, `i40`, `i3`, `i9`, `i48`, `i12`, `i61` a few times each. 5,236 loads wider than a byte
are of alignment 1. 25,836 loads and 17,689 stores are volatile (`READ_ONCE()`, `WRITE_ONCE()`).

Globals and functions name 42 sections, the kernel's linker sets among them: `.data..once` (1,739 globals),
`.init.text` (882 functions), `.modinfo` (577), `.initcall*.init` (281), `.data..ro_after_init` (155),
`.init.rodata`, `.init.setup`, `.init.data`, `__param`, `.sched.text`, the five `__*_sched_class` and others.

### Linked into one module

`llvm-link` makes one module of the 1,144 bitcode members of `vmlinux.a` in 7 seconds (19.2 MB of bitcode). It has
23,241 functions and 24,600 variables, 16,800 of them string constants, and `@llvm.used` keeps 1,283 symbols. 126
symbols are undefined:

| Undefined | Count | Which |
|---|---|---|
| The linker script's | 43 | `__initcall0_start` to `__initcall7_start`, `__start___param`, `__setup_start`, `__bss_start`, `_end`, `_stext`, `_etext`, `init_stack`, `jiffies`, `__sched_class_highest` and the like |
| The host's | 79 | 13 of WASI, 64 `wasm_driver_*`, `wasm_dump_stacktrace`, `wasm_snapshot_point` |
| The assembly's | 4 | `wasm_arch_switch`, `__initramfs_start`, `__initramfs_size`, and `sys_ni_syscall`, which only module-level assembly names |

Each of the 79 carries its import's module and name as attributes of the declaration (`"wasm-import-module"`,
`"wasm-import-name"`), which a linker can read.

With everything but the entry points made internal, removing what nothing reaches (`internalize`, `globaldce`)
leaves 19,103 functions, 18% fewer. The list of entry points was made by hand and may lack some, so the number is a
rough one. The Wasm link keeps everything (`-no-gc-sections`).

### Kbuild with bitcode objects

The build ran through upstream's wrapper with the one change, and stock tools:

- 1,150 compilations, 526 archives (`llvm-ar` takes bitcode), the three files of assembly, `ld -r` for `vmlinux.o`
  and modpost all passed.
- `scripts/mod/mk_elfconfig` reads the first bytes of `scripts/mod/empty.o` and takes ELF or, by upstream's patch,
  Wasm: "not ELF, nor Wasm". The census left that one file a Wasm object.
- The final link failed, as it must: stock `wasm-ld` has no `--script`.

So Kbuild's side of the work is the wrapper's `ld.lld`, and a few lines in `mk_elfconfig`.

### Beside the Wasm kernel

`Rulidot.Tools.Inspect` on `kernel/unkernel.wasm`, the UP kernel as the repository has it:

| | |
|---|---|
| Functions defined, imported | 14,262, 107 (63 `unkernel`, 15 `rulidot_cpu`, 13 WASI, 10 `rulidot_net`, 6 `rulidot_input`) |
| Function table | 7,647 entries |
| Exports | 67 |
| Code | 6.08 MB, 2.98 million instructions |
| Data | 35 segments, 1.56 MB |
| Locals of a function, at most | 76 |
| Block depth, at most | 407 |
| `global.get`, `global.set` | 8,949, 13,785 (the stack pointer and `current`) |

Two of these matter below. A function has at most 76 locals, because LLVM's back end colours them and `wasm-opt`
merges them: the JIT is given little to track. And of the four functions past the JIT's limits today (`_start`,
`kernel_clone`, `ZSTD_decompressBlock_internal`, `dev_ioctl`: [architecture.md](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/docs/architecture.md), Huge functions)
none is among the fifteen largest of the IR. That points to `wasm-opt`'s inlining as what made them so large
(`_start` is a few instructions of assembly that call `start_kernel()`); it was not looked into further.

## What has to be built

### Where the two tools sit

Two tools are the core of the work: the linker, and the compiler from IR to CIL.

```text
Inside Kbuild, through upstream's wrapper (kernel/tools/fake-llvm)
  clang --target=wasm64 -emit-llvm  → *.o: LLVM bitcode, one for each C file
  llvm-ar                           → the archives, as they are
  ld.lld                            → the linker: one module, the script's layout, the data image
                                      vmlinux is the linked bitcode with its layout

In Rulidot's tools, where eng/update-kernel compiles the Wasm today
  LLVM's passes over the module, then the compiler → unkernel.cil.dll
```

- **clang is a front end and no more.** It is given the `wasm64` triple as today and stops at IR, so LLVM's Wasm
  back end never runs. The triple decides the C ABI: sizes, the layout of structures, how arguments are passed.
  What the compiler takes in is therefore IR as it is made for `wasm64`, and it has to read a structure passed by
  value, variadic arguments and 128-bit integers as the Wasm back end does.
- **The compiler is a tool beside LLVM, not a target inside it.** A back end registered with LLVM, which clang or
  `llc` would run for a triple of its own, is not proposed:
  - LLVM's frame for a back end (instruction selection, register allocation, an object writer) is made for
    register machines, and a stack machine with typed locals goes around most of it.
  - CIL for one C file has no object format to be written in and none to be linked from: a format and a linker of
    Rulidot's own would be needed after all.
  - It would be a fork of LLVM, in C++, to carry. A tool beside it takes stock clang and libLLVM.
- **It runs once, after the link**, as link-time optimization does. The address of a variable and the number of a
  function in the table are known only when everything is laid out, and the code has them as constants.
- **Kbuild is steered in the wrapper, in two places.** Kbuild runs every tool through upstream's
  `llvm-wrapper.py`, which rewrites the arguments of `clang` and `ld.lld` today. A compilation of a C file gets
  `-emit-llvm` (the census did this, and nothing else, to build the kernel as bitcode), and `ld.lld` is the linker
  of this document in place of `wasm-ld`.
- **The compiler stays outside Kbuild.** Kbuild makes `vmlinux` today and Rulidot's own tools make the CIL of it.
  Kept so, a change of the compiler makes the CIL again without the kernel being built: the linked bitcode is what
  `unkernel.wasm` is today.

After the final link Kbuild runs `nm` over `vmlinux` for `System.map` and `objcopy` to take `.modinfo` out of it
(`scripts/link-vmlinux.sh`, `scripts/Makefile.vmlinux`). `llvm-nm` reads bitcode, and the wrapper answers some calls
of `objcopy` itself already; whether the linker's output passes both is to be checked.

A change of one C file links and compiles the whole kernel again. The link took seconds in the census and today's
compiler takes 2 s for the kernel; what the new compiler takes is not measured.

### A linker of bitcode

It takes the objects in Kbuild's order and gives one module, a layout, and the image of the kernel's data.

**It links IR, not CIL.** When it runs, no CIL has been made.

- Addresses end up in the code. Compiled first, each file's CIL would have holes for them (relocations), in an
  object format of Rulidot's own, and the linker would rewrite IL. Linked first, there are no relocations at all.
- LLVM links IR already: strong, weak and internal symbols are resolved by what link-time optimization uses. Stock
  `wasm-ld` took the kernel's bitcode itself for `vmlinux.o` in the census.
- What is optimized across files (inlining, removing what nothing reaches) is optimized as IR, after the link and
  before the compiler.
- A layout does not depend on the form of the code. The linker script asks for a variable's section, size and
  alignment, which the IR and its data layout have.

| | `wasm-ld` today | The linker of bitcode |
|---|---|---|
| Takes | Wasm objects: code already generated, with relocations | bitcode: no code yet |
| Symbols | its own resolution | LLVM's linking of modules |
| Layout | the linker script (upstream's patch) | the linker script (Rulidot's own) |
| Addresses in the code | rewrites the relocations | nothing: the compiler emits them as constants afterwards |
| Gives | a Wasm module | the linked IR, the addresses, the data image |

Two things are still linked as CIL, both as today. A symbol the kernel leaves undefined (`kw_run`, the host's
functions) becomes a `call` of a C# method when the code is generated, as `StaticImports` are. And the generated
assembly is merged with the C# modules' assemblies by ILRepack.

- **Symbols.** Strong, weak and internal definitions, and the weak aliases of module-level assembly. LLVM's own
  linking of modules does the first three.
- **The linker script.** Kbuild makes `arch/wasm/kernel/vmlinux.lds` by the C preprocessor from
  `asm-generic/vmlinux.lds.h`. The linker reads it: the subset of GNU ld's language that this kernel uses, which is
  what Joel Severin's patch gave `wasm-ld` (a lexer and a parser of 1,400 lines, and changes to the writer). A layout
  written by hand for the 42 sections would be less code, and would have to follow every change of Linux.
- **Layout.** An address for every variable, from its section, alignment and size by the module's data layout, and
  the script's symbols (`__start_*`, `__stop_*`, `_end`). Within a section the order of the inputs is kept: the
  order of initcalls of one level is the order of the link.
- **The data image.** Initializers evaluated to bytes: integers, arrays, structures with their padding, addresses
  of variables with offsets, constant expressions, addresses of functions as their numbers in the table, and one
  table of block addresses (the BPF interpreter's). Zero-initialized sections are not stored.
- **The function table.** A number for every function whose address is taken, the same numbers for the same
  build: a snapshot's memory holds them.
- **Text.** Code has no address in the kernel's memory, on this path as on today's. The symbols that bound text
  (`_stext`, `_etext`, `__sched_text_start`) bound empty ranges. What `wasm-ld` gives them is to be checked and
  matched.
- **Data that is not C.** `usr/initramfs_data.S` is an `.incbin` and two symbols: the linker takes a file as a
  section.
- **Kbuild.** The wrapper's `ld.lld` calls it: merging for `-r`, the layout for the final link.

A strong check is at hand: the same objects in the same order linked by `wasm-ld` and by this linker should give
the same addresses.

### The compiler, from IR to CIL

**What it takes the place of.** The tool that does this for Wasm is LLVM's WebAssembly back end: `llc` as a
command of its own (`llc -mtriple=wasm64`), and otherwise a part of clang, which runs it for every
`clang --target=wasm64 -c`. On today's path the way from IR to CIL is three tools, and the compiler replaces all
three:

| Step | Tool | Its work |
|---|---|---|
| IR to Wasm | LLVM's WebAssembly back end (in clang; `llc`) | selecting instructions, assigning locals, the shadow stack, structured control flow |
| Wasm to Wasm | Binaryen's `wasm-opt -O2` | optimizing the linked module, merging locals |
| Wasm to CIL | Rulidot's `WasmCompiler` | the CIL, the form of a memory access, splitting functions |

The passes the back end runs for `wasm64` at `-O2` (`llc -debug-pass=Structure`, LLVM 18) say what the compiler
has to do itself and what it is spared:

- **To be done by the compiler.** `WebAssembly Instruction Selection` (for CIL close to a table);
  `phi-node-elimination` and `register-coalescer` (copies for `phi`, and the copies that are not needed removed);
  `WebAssembly Register Stackify` (a value used once stays on the stack); `WebAssembly Register Coloring` (values
  whose lifetimes do not overlap share a local: with `wasm-opt`, why a function of the kernel has at most 76);
  `stack-coloring` and the layout of the frame (slots of the shadow stack shared by lifetimes);
  `Expand indirectbr instructions`; and atomic instructions made plain ones where the kernel is built without
  atomics (a pass of the back end that has no name in that list, before `Expand Atomic instructions`).
- **Not needed for CIL.** `WebAssembly Fix Irreducible Control Flow`, `CFG Sort` and `CFG Stackify`, which are for
  Wasm's structured control flow, where CIL branches anywhere; `WebAssembly Explicit Locals` and
  `Register Numbering`; the assembly printer and the object writer, in whose place is `PersistedAssemblyBuilder`.
- **LLVM's own, as they are.** The passes over IR that the back end's pipeline begins with (`codegenprepare`,
  `lower-constant-intrinsics`, `loop-reduce` and others) can be run by `opt`. Whether `loop-reduce` should be is to
  be measured: it turns an index into a pointer that is stepped, and a mask is cheaper for a base and an index.

**Reading.** LLVM's C API reads bitcode, the data layout, instructions and their operands, attributes and debug
locations. From C# that is libLLVM by a binding (LLVMSharp), of a version at least the clang's that wrote the
bitcode. The tools of `eng/` are C# already.

**Passes of LLVM's own, first.** Over the linked module: inlining across files with a limit on a function's size,
removal of dead functions, constant propagation. They are LLVM's to get right, not Rulidot's.

**From SSA to a stack and locals.** This decides how good the JIT's code is.

- `phi` becomes copies on the edges, critical edges split.
- A value with one use, which follows it with nothing in between that matters, stays on the evaluation stack.
- The others share locals by their lifetimes (a colouring by type).

The JIT tracks 1,024 locals of a method ([architecture.md](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/docs/architecture.md), Huge functions). The IR has about a
million values; the Wasm kernel has at most 76 locals a function. Matching that is the goal.

**Instructions.**

| IR | CIL |
|---|---|
| `add`, `sub`, `mul`, `and`, `or`, `xor`, `shl`, `lshr`, `ashr` | the opcodes; a value narrower than its CIL type is normalized where its high bits matter |
| `udiv`, `sdiv`, `urem`, `srem` | `div.un`, `div`, `rem.un`, `rem`; the CLR's exceptions are traps, as today |
| `icmp` | `ceq`, `clt`, `cgt` and their unsigned forms, or the branch that tests it |
| `zext`, `sext`, `trunc` | `conv.*` |
| `ptrtoint`, `inttoptr` | nothing: a pointer is a 64-bit offset into the memory |
| `getelementptr` | offsets from the data layout; the constant part becomes the access's displacement |
| `load`, `store` | `base + (address & mask) + displacement`, then `ldind.*`, `stind.*`; `unaligned.` and `volatile.` where the IR says so |
| `alloca` | a slot of the function's frame on the shadow stack |
| `select` | a helper without a branch, or branches |
| `br`, `switch` | branches; `switch` for dense cases, compares for sparse ones |
| `indirectbr` | a `switch` over the blocks' numbers, which `blockaddress` then is |
| `call` | `call`; through a pointer, the table's entry, its type checked, and `calli` |
| `unreachable` | a throw of the trap |
| `extractvalue` | the second result of an overflow intrinsic or a `cmpxchg`, computed beside the first |
| `freeze` | nothing (an undefined value is 0) |
| `atomicrmw`, `cmpxchg`, `fence`, atomic loads and stores | plain operations in the UP kernel; `Interlocked` and `Volatile` in the SMP one |

**Intrinsics.** `memcpy` and `memset` are `cpblk` and `initblk` with `unaligned.`, or the runtime's copy and fill as
today, so that a constant size becomes a few stores. `memmove` is a helper: `cpblk` of areas that overlap is
unspecified. `bswap` is `BinaryPrimitives.ReverseEndianness`, `fshl` a rotation where its operands are one value,
`ctlz`, `cttz` and `ctpop` are `BitOperations`, the minimums and maximums `Math.Min` and `Math.Max`. The overflow
and saturating ones are an operation and a compare, or `Math.BigMul`. The lifetimes say which slots of a frame may
share memory, and are then dropped with `prefetch` and the scope declarations.

**Inline assembly.** The empty templates are nothing. `global.get current` is replaced in the kernel's source
(below).

**Calls and the stack.**

- A variadic call builds its arguments in the caller's frame and passes their address as one more argument;
  `va_start` stores that address. clang has lowered `va_arg` to loads already: the IR has no such instruction.
  One area of the frame can serve every variadic call of a function, where LLVM's Wasm back end gives each call a
  slot of its own (upstream's `FRAME_WARN` note in `kw_defconfig`). LLVM's pass for this (`ExpandVariadics`) appears
  to have Wasm only as a 32-bit target for its tests; that is from a summary of its source and is to be checked.
- `byval` is a copy into the caller's frame. `sret` is a pointer and needs nothing.
- The frame is as the Wasm back end makes it: the stack pointer less the frame's size at entry. Every frame's size
  is a constant.

**Emitting.** `PersistedAssemblyBuilder` as today: static methods named after the symbols, 2,048 to a class. It
writes a portable PDB too, with sequence points (`MarkSequencePoint`), so a kernel built with debug information
(`-gline-tables-only` is enough) gives stack traces with C files and lines.

**What today's compiler gives it.** The state in static fields or in an object (`WasmStateMode`), the binding type,
import wrappers that call C# directly (`StaticImports`), `FunctionTable`, `LinearMemory`, `AtomicWaiters`, the
helpers of `WasmOps`, the splitting of functions past the JIT's limits with its estimate of IL (`ILCost`), and all of
loading a saved assembly, crossgen2 and Native AOT. What it does not give: reading Wasm, and compiling a stack
machine's instructions.

### The kernel's side

`arch/wasm` is tied to Wasm in a few places, and the census found all of them:

| Where | What | Instead |
|---|---|---|
| `arch/wasm/kernel/entry.S` | `wasm_arch_switch`, `ret_from_fork`, `kw_resume`, `kw_secondary_entry`, `kw_secondary_resume`, in Wasm instructions: they set the stack pointer and `current` and call on | C with built-ins that the compiler knows (the stack pointer, `current`), or methods the compiler emits |
| `arch/wasm/kernel/head.S` | `_start`: the same, and the memory's size | the same |
| `asm/current.h` | `global.get current` in inline assembly, 2,273 sites | a built-in |
| `asm/irqflags.h` (SMP) | the Wasm globals `kw_irq_flags` and `kw_irq_word` in inline assembly | built-ins |
| `asm/asm.h`, `entry.S` | `.globaltype` declarations | nothing |
| `usr/initramfs_data.S` | `.incbin` | the linker's |
| `kernel/sys_ni.c` | 48 weak aliases in module-level assembly | the linker reads `.weak` and `.set`, or C |
| `wasm_memory_size`, `wasm_memory_grow` | `memory.size`, `memory.grow` | the host's |
| `arch/wasm/kernel/wait.c` (SMP) | `memory.atomic.wait32`, `notify` | `AtomicWaiters`, as today |

Three things become unnecessary:

- `kernel/patches/0012` (barriers that `wasm-opt` keeps): the IR's `fence` is compiled as what it is.
- The memory's maximum in the linker's wrapper (`0016`).
- `arch/wasm/lib/multi3.c`: a 128-bit multiplication is `Math.BigMul`.

The front end can stay `wasm64-unknown-unknown`: clang then only decides sizes, alignments and how a structure is
passed, and the kernel's port stays `arch/wasm` with small changes. A triple of Rulidot's own with an `arch/clr`
would be cleaner and would be a fork of clang to carry. See [Design decisions](#design-decisions).

### The runtime and the host

- **The kernel's image.** What a machine reads of the kernel besides its code: the host's imports and what serves
  them, the entry points, the addresses the host uses (`wasm_host_irqs`, `linux_banner`, `_end`, `kw_prof`,
  `kw_tcp_relay_v1`), the memory's least size, the data image, the table's size, the initramfs, the command line
  and the disk template, and an identity. Today that is the module without its code, kept in the saved assembly
  (`WasmCompilerOptions.KeepModule`).
- **Instantiation.** Allocate the memory, copy the data image, fill the table, make the state, enter. Today
  `WasmInstance.Instantiate`.
- **Imports.** A symbol the kernel leaves undefined is bound to a C# method by its name, as `rulidot_cpu` is bound
  today. The 13 imports of WASI can stay as they are, or go: the kernel's own wrappers (`wasm_cpu_clock_get_monotonic()`
  and the others in `arch/wasm/kernel/wasi.c`) could be bound instead, without preview 1's 32-bit pointers and
  static buffers.
- **Identity.** A saved assembly is known today by a hash of the module and of `Rulidot.Runtime`'s source, and a
  stale one is replaced by compiling at start-up. With nothing to compile from, the assembly must not go stale by a
  change of the runtime: the helpers that generated code calls need a version of their own, or are emitted into the
  assembly.
- **What is untouched.** The devices, 9P, vsock, the network stack, the task switcher, the kernel's CPU and the C#
  drivers reach the guest through `LinearMemory` and signatures of `long` and `int`. No code outside
  `Rulidot.Runtime` uses the function table.

### Build and artifacts

- `eng/build-kernel.sh` loses the build of `wasm-ld`, Binaryen, upstream's bundler and the SMP patch. It gains the
  linker and libLLVM.
- The repository carries `kernel/unkernel.wasm` (12 MB) so that the CIL can be made again on any machine with .NET
  alone. The counterpart is the linked bitcode (19 MB for the UP kernel, before compression) with libLLVM, which
  NuGet has for each platform; or the CIL alone, made again only where the kernel is built.
- The generated assemblies stay the kernel translated, GPL-2.0, and `kernel/SOURCE.md` says how they are made.

### Tests

- **Conformance.** The 170 tests of `Rulidot.Runtime.Test` build Wasm modules by hand. The new compiler needs its
  own: small C programs compiled by both clang natively and this compiler, results compared; and the cases IR has
  that C rarely shows (odd widths, `freeze`, alignment).
- **Both paths.** The same sources built to Wasm and to CIL: the linker's addresses against `wasm-ld`'s, then the
  boot, upstream's kwtest, the integration tests and [eng/bench](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/eng/bench/README.md).

### What stays, changes and goes

In the end, that is. At first nothing of the host changes
([The conventions of the generated code](#the-conventions-of-the-generated-code-todays-at-first)).

| | |
|---|---|
| Stays | `LinearMemory`, `FunctionTable`, `AtomicWaiters`, the state modes, loading saved assemblies, crossgen2, Native AOT, every device and driver, the task switcher, snapshots |
| Changes | `KernelHost` and `SecondaryCpu` (instantiation, imports, exports), `LinuxMachine` and `KernelAssembly` (finding and identifying a kernel), `eng/kernel-modules` (binding by symbol instead of rewriting sections), `eng/build-kernel.sh`, `eng/update-kernel` |
| Goes | `WasmModule` and its reader, `FunctionCompiler` as a compiler of Wasm, `KernelPatch`, `KernelLinker`'s and `HookLinker`'s Wasm, `Rulidot.Tools.Inspect`, compiling a kernel at start-up, a kernel given as a `.wasm` file |

## Design decisions

| Question | Proposed | Why |
|---|---|---|
| The input | LLVM IR | Only clang and GCC compile Linux. The C compilers that target .NET do not take GNU C. A back end inside LLVM (instruction selection, an object format) is built around register machines and gives nothing here: the translators that exist work on IR |
| The front end's triple | `wasm64`, at first | Stock clang, and the smallest change to upstream's series. A triple of Rulidot's own is a fork of clang |
| Where the compiler lives | C# with libLLVM | The repository's tools are C#, and the emitter exists |
| A pointer | an offset into the linear memory, masked, as today | A host address would tie a machine to one place: a process runs several machines, a container template is restored many times in one process, and a snapshot moves between processes. The mask and the guard are also what keeps a wild pointer of the kernel inside the guest |
| A function pointer | a number in the table, with the type checked, as today | Snapshots hold them, and `calli` does not check a signature |
| Address-taken locals | the shadow stack in the memory, as today | Their addresses are pointers like any other |
| The stack pointer | in the state, as today | Passing it as an argument measured no faster ([below](#measured-shapes)) |
| Tasks | a thread each, as today | Nothing here changes it |
| Compiling at start-up | none | See below |

### The conventions of the generated code: today's, at first

How the generated CIL looks to the host, and what it and the host agree on, has three layers.

**What comes out the same without being chosen.** While the front end is `wasm64`, clang decides the C ABI as it
does today: sizes, the layout of every structure, a structure passed by a pointer, 64-bit pointers. CIL's evaluation
stack has two integer types, so a function's parameters are `int` and `long` either way. A pointer is an offset into
the memory and a function pointer a number in the table, by the decisions above. So the signature of every function
is the one the Wasm compiler gives it today: the 79 imports the host serves, the methods of the kernel's CPU
(`KernelCpu.Seat.Run(long, long)`), the exports the C# drivers call, and the offsets that `kernel/cpu` has for
`struct kw_cpu` and `struct kw_regs`.

**What is chosen, and should be today's exactly, at first.** The shape of the assembly: `Wasm.State` with its fields
static or in an object passed last, `Wasm.F{n}`, the generated `Wasm.Binding` (a `WasmBinding`), the literal fields
that say what was compiled, wrappers of imports that call a provider's methods, the table's 16-byte entries with a
type ID. `WasmCompiler.Load` asks an assembly for these by name and for nothing else, and
`WasmInstance.Instantiate` does its work from the module's description (imports, exports, elements, data), not
from its code. So an assembly of the same shape, with a description beside it, is a kernel the host starts as it is:

- The description can be what it is today, a Wasm module without its code (`WasmModule.WithoutCode`), which the
  linker writes. Wasm stays for a while as the container of the image, not as the form of the code.
- `KernelHost`, `SecondaryCpu`, snapshots, the saved assembly's loading, crossgen2, Native AOT and ILRepack with the
  C# modules need no change, and every integration test runs.
- `eng/bench` compares two kernels as two subjects of one build of Rulidot already (`RULIDOT_KERNEL`). With the
  same conventions a difference is the code's and nothing else's.
- The Wasm kernel stays the fallback until the other is its equal.

**What Wasm's ways have to be imitated for.** A few things in that agreement are `wasm-ld`'s, not the kernel's, and
the first compiler would copy them only to be a kernel the host knows:

- The SMP kernel's data are passive segments that the module's start function (`__wasm_init_memory`) copies once,
  under a flag that then reads 2; `SecondaryCpu` checks the flag before it makes an instance for another CPU. The
  compiler emits a start method that does the same.
- The table is filled from an element segment by function index, and the compilation ID is made of the digests
  of the kernel file and the hash of the compiler's source: the new tool writes digests of its own input in their
  place.

They are cheap to imitate and are the first to go afterwards.

Two things must not be taken over as they are:

- **The fingerprint.** A snapshot is tied to the kernel by `linux_banner`. The two paths lay the data out
  differently, so their banners must differ, or a snapshot of one would be restored into the other.
- **The frames.** A task's shadow stack is 16 KiB and its overflow is not detected (upstream's notes). The frames
  this compiler makes must be no larger than the Wasm back end's, function by function, or measured to fit: slots
  shared by their lifetimes, one area for the arguments of variadic calls.

After parity the conventions move one at a time, each measured: the barriers, the host's services without WASI, the
SMP kernel's start, a description of Rulidot's own in place of the Wasm one, and only then what the benchmarks ask
for.

### What is lost

A machine compiles its kernel at start-up today in five cases, and each needs another answer:

| Case | Today | Without Wasm |
|---|---|---|
| The saved assembly is stale (a change of `Rulidot.Runtime`) | compile | a versioned helper interface, so that it does not go stale |
| Checked memory (`--checked-memory`, or no address space for the guard) | compile | a second flavour built ahead, or not supported |
| Whole functions for crossgen2 (`KernelPrecompiler`) | save again from the module | one flavour for both: LLVM's inliner keeps every function within the JIT's limits, so nothing is split |
| A UP kernel whose state is an object, or other options | compile | built ahead if wanted |
| Another kernel (`--kernel FILE.wasm`) | compile | an assembly is given instead |

A kernel in an intermediate form of Rulidot's own, which the runtime compiles in C#, would keep all five. It would
also be a second compiler and a second format, which is what this study set out to remove.

## What it gives, and what it costs

It gives:

- A toolchain of stock clang and Rulidot's own tools: no patched linker, no Binaryen, no patch between two kernels.
- Addresses as the compiler knew them. Today the Wasm compiler reads ahead to find the access that a constant
  belongs to (`FunctionCompiler.Addresses.cs`), because `(p + 8)` arrives as an addition.
- The control flow as it was: no blocks nested 407 deep, no dispatch loops to recognize.
- The size of functions in LLVM's hands, and with it one assembly for the JIT and for crossgen2.
- C files and lines in stack traces and in a debugger.
- C# and C calling each other by symbol, checked against the IR's types, with no import or export to add.
- What Wasm cannot say: see the next section.

It costs:

- The compiler's correctness. LLVM's Wasm back end is mature and every engine checks its output; the semantics of
  IR (poison and undefined values, odd widths, alignment, atomics) become Rulidot's to implement. A miscompiled
  kernel is hard to debug.
- The quality of the IL, until the locals are as few as today's.
- A native dependency (libLLVM) in the build, tied to clang's version.
- Distance from upstream, which is Wasm: its series is followed today with eleven patches on top.
- Everything in [What is lost](#what-is-lost).

## Room for speed that is the CLR's own

In short: yes, as several levers of a few percent and some large ones in particular paths. Not a kernel several
times faster: what dominates is not Wasm's doing.

### Measured shapes

Micro-benchmarks of code shapes on the x64 host (.NET 11, 200 million iterations each). A single value is of a run
with tiered compilation off; a range is over runs with it on and off. They say what one operation costs, not what the
kernel gains.

| Shape | As today's path makes it | As CIL could have it |
|---|---|---|
| A loop of one addition with a memory barrier (0.5 ns without one) | 8.1 ns (`Interlocked.Or` on a word of the stack, the kernel's barrier since `0012`) | 0.5 ns (`Volatile.ReadBarrier()`, `WriteBarrier()`); 5.8 ns (`Interlocked.MemoryBarrier()`) |
| A byte swap of 64 bits | 3.0 ns (shifts and masks: Wasm has no such instruction) | 1.3 ns (`BinaryPrimitives.ReverseEndianness`) |
| The high half of 64 × 64 bits | 3.6 ns (four multiplications of 32 bits) | 1.9 ns (`Math.BigMul`) |
| A call that makes a frame on the shadow stack | 2.5 to 4.4 ns with the stack pointer in a static field, 2.8 to 3.4 in the state object | 2.7 to 3.3 ns with it as an argument: no difference beyond the runs' spread |

### The levers

1. **Barriers and atomics of the SMP kernel.** Wasm has one fence, and `wasm-opt` removes it, so `smp_mb()`,
   `smp_rmb()` and `smp_wmb()` are all an atomic read-modify-write now: 6,869 sites before the lowering
   (`kernel/SOURCE.md`, `0012`). IR keeps which barrier each is. A read or write barrier as `Volatile.ReadBarrier()`
   or `WriteBarrier()` cost nothing on x64 in the measurement above; what the JIT makes of them on arm64 is to be
   looked at. In the same way an atomic access need not check its alignment as Wasm's must, and an ordering weaker
   than sequentially consistent can be a plain access.
2. **Routines by symbol.** The kernel is built without SIMD, so its string and memory compares, checksums,
   ciphers and decompressors are scalar loops. One such routine was moved to the host's processor already: CRC-32C,
   a fifth to two thirds of the kernel's time where a file system is busy
   ([guest-cpu-engine.md](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/docs/guest-cpu-engine.md), The kernel's CRC-32C). That took a contract version and a kernel
   patch. With a linker of symbols it is a table: this C function is that C# method. Which routines are worth it is
   a question for a profile, not answered here.
3. **Operations Wasm lacks.** Byte swaps (872 sites, the network stack mostly) and 128-bit arithmetic (36
   instructions, in time keeping among others) become one instruction of the host's. Local gains.
4. **Branch weights.** `likely()` and `unlikely()` do not survive Wasm. From IR they can order the IL's blocks and
   move cold paths out of a method, which is what the JIT lays code out by without a profile. Not measured.
5. **Fewer masks.** The mask of a pointer costs system calls 4 to 7% ([architecture.md](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/docs/architecture.md), Guarded
   memory). With the IR's addresses a mask can serve an indexed access and stay out of a loop. It cannot go: it is
   the sandbox.
6. **The whole program.** 18% fewer functions by the rough measurement above, and inlining across files under
   Rulidot's control.

### What does not change

- The mask itself, and the table's lookup and check at a call through a pointer.
- A task switch, which is two threads handing over: a tenth of a loop of process starts
  ([architecture.md](https://github.com/mayuki/Rulidot/blob/7f3b2cce771413cefd9b3ca4b6a516c9822ebd15/docs/architecture.md), Task switching). .NET 11's runtime async could in principle suspend a
  kernel stack in place of a thread. Every function that can reach the scheduler would have to be compiled for
  it, and a switch would unwind and rebuild a stack of frames. It is not proposed.
- The stack pointer's place, by the measurement above.
- The JIT.

### On today's path first

The two larger levers do not need the new compiler to be measured:

- **Barriers.** Make the kernel's read and write barriers an import of their own and bind it to nothing on x64:
  `eng/bench` on several CPUs then shows the most that lever can give.
- **Routines.** A profile of the kernel's time in the workloads of `eng/bench` says which routines a C# version
  would have to replace, and one of them can be tried as an import, as CRC-32C was.

If speed is the only reason, these come first. The levers that need information Wasm drops (3, 4 and 5) need the
direct path.

## A way to proceed

1. **The compiler on small programs.** IR to CIL for freestanding C, with the conformance tests. This is where
   correctness and the count of locals are settled.
2. **The linker.** The kernel's objects linked, and every symbol's address compared with `wasm-ld`'s.
3. **A boot, as a kernel the host knows.** An assembly of today's shape with a description beside it
   ([The conventions of the generated code](#the-conventions-of-the-generated-code-todays-at-first)), with the entry
   points and `current` replaced in the kernel. The UP kernel to a shell, then the SMP kernel, then a snapshot. The
   host does not change.
4. **A decision.** `eng/bench` on both paths. The Wasm path stays until the direct one is as fast and as correct.
5. **Then the host.** The image's own format, instantiation without a Wasm module, and the removal of what
   [goes](#what-stays-changes-and-goes).

## Open questions

- Does the IL reach today's count of locals, and how much does the JIT's code depend on it?
- What do `wasm-ld` and the kernel make of the symbols that bound text?
- Which version of libLLVM, and does LLVM's C API give everything (it lacks some of the C++ API)?
- Does the linker's `vmlinux` pass what Kbuild does after the final link (`nm` for `System.map`, `objcopy`)?
- How long does the compiler take for the whole kernel, which every change of a C file runs again?
- Does the kernel build with clang 22 to the same IR in kind as with 18? (The census used 18.)
- What do `Volatile.ReadBarrier()` and `WriteBarrier()` become on arm64?
- Is checked memory still wanted, once a flavour of its own is its price?
- How much of upstream's series changes, and how is it followed afterwards?

## Prior art

- LLVM had a back end for MSIL until 2010, working on IR; it was removed as unmaintained.
- Translators of LLVM IR or bitcode to CIL: Eric Sink's Llama (`bc2cil`, a preview, not open source), CLILL, and
  AssetRipper's translation of IR. None was found that has compiled a kernel.
- `rustc_codegen_clr` compiles Rust's MIR to CIL, without LLVM.
- `llvm-cbe` translates IR to C: the same shape of work, a translator of IR beside LLVM and not a target inside it.

Sources read for this study:

- [ExpandVariadics.cpp](https://llvm.org/docs/doxygen/ExpandVariadics_8cpp_source.html) and
  [IndirectBrExpandPass.cpp](https://llvm.org/docs/doxygen/IndirectBrExpandPass_8cpp_source.html) (LLVM)
- [Llama: bc2cil preview](https://ericsink.com/entries/llama_bc2cil_preview.html) (Eric Sink)
- [MSIL backend](https://discourse.llvm.org/t/msil-backend/8480) (LLVM Discourse)
- [CLILL](https://github.com/tgjones/CLILL)
- [rustc_codegen_clr](https://fractalfir.github.io/generated_html/rustc_codegen_clr_v0_0_1.html)
- [Building Linux with Clang/LLVM](https://docs.kernel.org/kbuild/llvm.html)
- [PersistedAssemblyBuilder](https://learn.microsoft.com/dotnet/api/system.reflection.emit.persistedassemblybuilder),
  [OpCodes.Cpblk](https://learn.microsoft.com/dotnet/api/system.reflection.emit.opcodes.cpblk),
  [OpCodes.Unaligned](https://learn.microsoft.com/dotnet/api/system.reflection.emit.opcodes.unaligned),
  [OpCodes.Calli](https://learn.microsoft.com/dotnet/api/system.reflection.emit.opcodes.calli),
  [Volatile.ReadBarrier](https://learn.microsoft.com/dotnet/api/system.threading.volatile.readbarrier) and
  [Runtime async](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-11/runtime#runtime-async) (Microsoft Learn)

## Reproducing the census

The scripts were not kept. The steps:

1. Linux at upstream's base (`5c986616994`, v7.3.8) with upstream's series applied
   (`git am $(sed "s|^|$U/|" $U/series)`, where `U` is upstream's `kernel/patches/linux`).
2. A copy of upstream's `kernel/tools/fake-llvm` in which `llvm-wrapper.py` appends `-emit-llvm` to a clang command
   that has `-c` and a `.c` file, has neither `-S` nor `-E`, and does not name `scripts/mod/`. The tool names beside
   it link to the wrapper.
3. `make -C linux O=out ARCH=wasm LLVM=<wrapper>/ REAL_LLVM=<llvm>/bin/ CROSS_COMPILE=wasm64-unknown-unknown-
   HOSTCC=gcc kw_defconfig`, then the same with `-j4 -k vmlinux`. The build ends at the final link.
4. The objects under `out` that begin with the bitcode magic (`BC 0xC0DE`), each through `llvm-dis`, and the text
   counted: the first word of an instruction, the names after `@llvm.`, the strings of `asm`, the lines of
   `module asm`, `section "..."`.
5. `llvm-ar t out/vmlinux.a`, its bitcode members to `llvm-link`, and `llvm-nm` on the result for the undefined
   symbols.
6. `opt -passes=internalize,globaldce -internalize-public-api-list=<entry points>` for the functions that nothing
   reaches.

The micro-benchmarks were loops of 200 million iterations around each shape in a C# program, run with
`DOTNET_TieredCompilation=0`.
