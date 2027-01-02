<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# IR model, WebAssembly objects, and linker

*Part of the [Rilica design documentation](../design.md).*

## A model of the IR of its own (`Rilica.IR`, `Rilica.Llvm`)

Everything downstream of the reader operates on a managed IR model: modules, global variables with initializers,
functions, basic blocks, instructions, constants, and types carrying resolved layout (size, alignment, and struct field
offsets).

- **libLLVM only parses** unless `--lto` is requested ([Link-time optimization](#link-time-optimization)). `Rilica.Llvm`
  reads bitcode or textual IR via LLVM's C API, converts each module completely, and releases LLVM objects immediately.
  Each read uses its own LLVM context so modules load in parallel—the kernel's 1,150 files take ~4 seconds on 4 cores.
- **Pure C# linker and compiler.** Both are tested without native code, isolating the native dependency to one project;
  a managed bitcode reader could replace `Rilica.Llvm` without touching downstream code.
- **Precomputed layout.** The reader queries LLVM's data layout once per type, so later stages never parse data layout
  strings.
- **Uniform block terminators.** Every block ends in a branch, `switch`, or `return`. LLVM's `invoke`—which both
  produces a value and branches on unwind—is lowered during reading to a normal call bracketed by two markers and a
  plain branch (`Unwinding`) inside the same block:

  ```llvm
  call void @llvm.rilica.unwind.begin()
  %result = call i32 @callee(i32 %x)
  %landed = call i1 @llvm.rilica.unwind.landed()
  br i1 %landed, label %pad, label %normal
  ```

  Control-flow analyses therefore need no exception-specific logic: the landing pad is reached via a normal branch, and
  values it uses stay live through the call block. `landed` emits no code. Optimization passes treat both markers as
  opaque memory-reading/writing calls, preventing loads or stores from moving across them; anything a pass appends at
  the end of the block runs after the call and is skipped on unwind, which the compiler handles. `landingpad`
  (`LandingPadInst`) and `resume` remain in the model until the linker lowers them
  ([Exceptions](compiler-memory-and-calls.md#exceptions-of-the-programs-language)).
- **libLLVM version.** libLLVM must be at least as new as the `clang` that produced the bitcode.
  `Directory.Packages.props` pins the version. `LlvmLibrary` makes the library from NuGet load, or finds another one:
  - On x64 Linux, it needs `libxml2.so.16`, which Ubuntu 24.04 and Debian 13 lack. LLVM uses libxml2 only for the
    manifests of Windows programs, so the build compiles a stand-in of that name whose functions only abort
    (`src/Rilica.Llvm/libxml2.c`). If the system has no such library, `LlvmLibrary` loads the stand-in before libLLVM,
    and the system's loader then takes it for the one that libLLVM names. If the build finds no C compiler, it only
    warns, and the system must have the real library.
  - On Linux, LLVMSharp loads the system's LLVM first if the same major version is installed. If no libLLVM can be
    loaded, `LlvmLibrary` reports the missing library and the packages to install.
  - On macOS, the NuGet package fails to load because it links a Homebrew `z3` version no longer shipped. There,
    `LlvmLibrary` tries these places in order, and prints install instructions if all of them fail:
    1. Beside the program, where [the .NET tool](toolchain.md#rilica-as-a-net-tool) has its libLLVM. Native AOT does not
       look there itself.
    2. Homebrew's LLVM of the same major version (`llvm@23`).
    3. Wherever .NET and macOS find `libLLVM.dylib` by its name. This comes last because rustup makes macOS look in
       rustc's `lib` directory too (`DYLD_FALLBACK_LIBRARY_PATH`), and the LLVM there has the same name but can be of
       another version.

### Link-time optimization

C compilers optimize one file at a time. `rilica compile --lto` links bitcode modules into one via LLVM
(`ModuleLoader.LoadLinked`, equivalent to `llvm-link`) and runs `-O2` (`default<O2>`, equivalent to `opt`) before
reading into the managed model. Cross-file inlining and follow-on simplifications cut kernel instruction counts by 2.6%
across twelve measured paths, reducing every path ([Counted](../kernel.md#counted)).

- **Included modules.** Only modules unconditionally part of the program: standalone objects and `--whole-archive`
  members. Regular archive members are pulled on demand by the linker, so they are still read individually, as are
  assembly objects (not IR). The combined module replaces the first included module in link order as `lto.o`.
- **Unchanged linker.** `lto.o` passes through `Rilica.Linker` alongside the remaining inputs. LLVM resolves
  inter-module conflicts among its inputs (strong over weak, mergeable definitions, duplicate-strong errors) and
  disambiguates file-local symbols with colliding names.
- **Differences from per-file linking.** LLVM refuses modules with mismatched module flags (e.g., `-fshort-wchar` vs.
  not) and fails compilation naming the offender. Linker scripts matching sections by filename see only `lto.o`. Data
  layout and function indices change, so symbol lists or maps from non-LTO links (`rilica map`, `rilica nm`,
  `System.map`) do not match LTO builds.
- **Target info.** Passes query LLVM's target machine for operation costs and features, so the module's triple is
  resolved against libLLVM's registered targets. Without it, LLVM assumes an unknown target and may emit vector ops
  for scalar targets; modules with missing or unknown triples are still optimized under that fallback.
- **Module-level assembly for several processors.** clang 23 also stores the processor that such assembly is for
  (`-mcpu`, `-march`). When LLVM links modules, it keeps the assembly apart for each processor, but its C API ends the
  process when asked for more than one. `ModuleLoader` therefore removes the processors before the link. It cannot do so
  in a module that `llvm-link` has already made from several.
- **Debug information from clang 18 and older.** For a local variable that the optimizer has removed from memory, these
  versions write an address that crashes LLVM when it links the module or inlines the function. For modules that can
  contain such an address, `ModuleLoader` therefore reads the
  [layouts of structures](typed-exports.md#structures-in-the-debug-information) first and then removes all debug
  information except the lines. With `--debug`, code that is included in the middle of a function
  (`#include "table.h"`) then has the name of the function's file.
- **Error handling.** LLVM diagnostics are routed through a context handler so errors fail compilation instead of
  printing and aborting the process.
- **Why `-O2` only.** `-O3` brought no net kernel win (`fork` ran 4% more instructions, mean unchanged, code 8%
  larger). LLVM's `lto<O2>` pipeline left an unsupported struct `insertvalue` in one kernel function and assumes all
  non-exported symbols are internal, whereas Rilica does not pass export lists to LLVM. Both are skipped.
- **Cost.** LTO adds ~80 seconds of LLVM time on a kernel that otherwise links and compiles in under 10 seconds (on the
  machine of [Counted](../kernel.md#counted) in kernel.md) and grows kernel CIL by 41% (13.8 MB vs. 9.8 MB) because
  inlined functions remain emitted for other callers and address-taken references. It is therefore opt-in.

## Objects of WebAssembly (`Rilica.Wasm`)

Non-bitcode WebAssembly objects—a kernel port's assembly files from clang's assembler, or shipped library objects such
as `wasi-sdk`'s `atexit.o` inside `libc.a`—are read into the same IR model, requiring no source or build changes:

- Data segments (`.incbin`, tables) become globals in their section; internal symbols become the global or an offset
  alias; relocations become symbolic constants.
- Functions are translated in a single pass from WebAssembly's stack machine and structured control flow (`block`,
  `loop`, `if`, branches) to SSA IR values and basic blocks. Value stack and locals are tracked as IR values; at merge
  points (block/`if` ends), diverging locals and block results become phis. Loop headers create phis for loop-modified
  locals and populate back-edge operands at loop end. Unreachable code after a branch up to the block end is skipped.
- WebAssembly global accesses (`__stack_pointer`, a port's `current`) lower to `rilica.global.get.NAME` /
  `rilica.global.set.NAME` calls. Indirect calls through the table become function-pointer calls, using table indices
  as function addresses for both.
- Supported instructions cover WebAssembly 1.0, sign-extension ops, non-trapping float-to-int conversions, bulk memory
  copy/fill (everything clang emits by default for C/C++), and tail calls (`return_call`, `return_call_indirect` under
  `-mtail-call`), which lower to [mandatory tail calls](compiler-memory-and-calls.md#calls-that-must-be-tail-calls).
  WebAssembly semantics are preserved where LLVM IR is weaker: shift counts wrap modulo bit width, signed remainder by
  -1 yields 0, float min/max use IR `minimum`/`maximum`, and out-of-range float-to-int conversions do not trap (as in
  bitcode).
- Functions using unsupported features (vectors, threads, exceptions, reference types, multi-value/parameterized blocks)
  are marked uncompilable; the object still loads, and the compiler reports them only if linked into the program.
- Object init functions become `llvm.global_ctors` for the linker.
- The object's memory section determines 32-bit vs. 64-bit addressing.

Conformance tests also run from WebAssembly objects (compiled by clang's backend instead of bitcode) against native
runs.

For port assembly this serves as a bridge; the long-term direction is C with built-ins, which can already access the
same register globals via `asm` labels for `rilica.global.get.NAME`.

## The linker (`Rilica.Linker`)

`Rilica.Linker` performs object linking up to code relocation: no code is patched because the compiler runs afterward
and embeds every address as a constant. (With `--address-model host`, addresses are fixed up to one base—the data
segment's runtime address—recorded in relocations; see "Relocations" later in this section.)

- **Archives.** Supports GNU `ar`, LLVM `ar` (including thin archives), and BSD `ar` (used on macOS, where member names
  precede contents). Archive symbol indices are ignored; every member is read directly to determine its definitions.
- **Symbols.** Resolves strong, weak, and local definitions, declarations, aliases, and on-demand archive members. Done
  in Rilica rather than LLVM's linker because LLVM rejects mismatched module flags (the kernel uses `-fshort-wchar`
  while CPU imports do not) and drops per-module provenance. (With `--lto`, LLVM pre-links eligible modules into one
  input; see [Link-time optimization](#link-time-optimization).)
  When two archives define the same symbol, the earlier archive wins regardless of which member referenced it, matching
  `wasm-ld` (so a library placed before `libc`, such as `wasi-libc`'s long-double `printf`, overrides it).
  Weak references (`extern_weak`) do not pull archive members: checking `if (hook)` tests linkage without causing `hook`
  to be linked, matching `lld`, and resolves to null unless another reference pulls the member. The same applies to
  linker-synthesized replacements (`setjmp` and friends). Because `wasi-libc` weakly declares `main` with arguments, an
  archive containing `main` must be passed with `--whole-archive`, as with `wasm-ld`.
  Exported symbols (`--export`, `--export-if-defined`) pull their defining archive members even if unreferenced by code.
  Dependencies of a pulled member on earlier archives are resolved before later archives; among competing weak
  definitions, the first pulled wins, matching `lld`.
  Tentative definitions (`-fcommon`) take the maximum size and alignment across files; any initialized strong definition
  overrides them regardless of size, while a weak one does not.
- **[Archive indexes](../usage.md#archive-indexes).** The index stores each member's defined symbols and address
  model in archive order. A member's position distinguishes duplicate file names. The linker uses the same candidate
  ordering and priority queue for eager and deferred inputs. Only selection materializes the module, including its
  assembly, so the linker discovers transitive references in the same order. The first target triple lets an
  archive supply the startup target even before selection. The format version, archive SHA-256 and metadata checksum
  are checked before using any entry. Bump the version when the reader or symbol selection rules change.
- **Address-model-specific modules.** Module-level assembly `.ident "rilica.address-model=host"` (or `isolated`) tags a
  module for one address model (`Linker.ModelOf`). A single archive can ship variants for both: non-matching members are
  skipped, and matching members take precedence over model-agnostic ones. Passing a mismatched standalone object is an
  error naming it. [musl's `malloc`](linux-syscalls.md#a-malloc-that-is-nets) uses this mechanism.
- **Target.** Module triples determine the calling convention (`ProgramTarget`): WebAssembly (`wasm32-*`, `wasm64-*`)
  or AArch64 Linux (`aarch64-*-linux-*`). Unsupported or mixed triples error naming the module; triple-less modules
  inherit the others' target.
- **Intrinsic libcalls.** Compilers lower `sin` to `llvm.sin.f64`, which targets without a hardware instruction lower
  back to a `sin` call. `Libcalls` (trig, exp, `pow`, `ldexp`) pull matching archive members just like explicit calls
  when a C library is linked, without failing when none is present. `llvm.sincos.*` (emitted by clang 21+) pulls both
  `sin` and `cos` since C has no dual-return function; `llvm.modf.*` needs no libcall (just subtraction). The thread
  pointer is pulled from musl the same way for both the intrinsic and assembly reads
  ([Thread and synchronization instructions](compiler-codegen.md#thread-and-synchronization-instructions)).
- **Sections.** Bitcode globals without explicit sections are named like LLVM's backend: `.rodata.NAME`, `.data.NAME`,
  `.bss.NAME`. A global goes to `.bss.NAME` if its initializer is zero, `undef`, or an aggregate solely of those
  (clang emits empty structs as `undef`, including kernel locks without lock debugging). `-0.0` has non-zero bits and
  stays in `.data`.
- **Linker scripts.** Implements the GNU `ld` data-layout subset: assignments, `PROVIDE`, output sections with input
  rules (`KEEP`, `SORT`, `EXCLUDE_FILE`, character-class patterns), `ALIGN`, `ADDR`, `SIZEOF`, `/DISCARD/`, `ASSERT`,
  and `BYTE`–`QUAD`. Without a script, the default layout places stack, constants, data, BSS, and the remainder of the
  final 64 KiB page for heap startup, exporting `wasm-ld` symbols (`__stack_low`, `__stack_high`, `__data_end`,
  `__heap_base`, `__heap_end`, and `__dso_handle` for C++ destructor registration).
- **Near-variable ordering in host-addressed programs** (`NearVariables`). Host-addressed code holds the data base in a
  local and adds each global's offset. x64 encodes arbitrary offsets, but Arm64 immediates cover only 4 KiB (1-byte
  access / address computation) and 32 KiB (8-byte access); offsets up to 64 KiB cost one extra instruction and larger
  ones cost two every time, since the JIT does not cache them in registers. Unlike isolated memory (which reserves low
  addresses for null), host-addressed data starts at offset 0 for free. Globals ≤ 4 KiB referenced by name are placed
  first—mixing constants, data, and BSS—sorted by weighted uses per byte (in-loop uses weigh 8× by block order alone;
  memory accesses weigh 8× arguments, which are mostly string literals), analogous to `.sdata` in native linkers. BSS
  globals stay unmoved if the program references `edata` or `__bss_start`, and explicitly sectioned globals keep their
  sections. In isolated memory, the stack precedes data so all globals are far, keeping link order.
- **Program end symbols.** `etext`, `edata`, `end` (with or without leading `_`), and `__bss_start` are synthesized
  when referenced as variables without definitions. `mruby` uses `etext`/`edata` to test whether a string is a constant
  avoiding a copy. Since text has no address, `etext` marks the start of constants. Thread-local variables follow
  `edata` (as in native binaries), as do custom-section globals (which native linkers place before `edata`).
- **Stack placement.** The stack sits before data (`wasm-ld`'s `--stack-first`) and grows downward unchecked. Overflowing
  it (1 MiB default, 8 MiB for executables, or `--stack-size`) crosses a 64 KiB empty gap and exits linear memory,
  hitting the guard page and terminating with the recursing function in the stack trace instead of silently corrupting
  data.
- **Section bounds.** `__start_NAME` and `__stop_NAME` are defined for C-identifier section names used to build
  cross-file tables. When referenced without a definition, the default layout groups all modules' pieces of `NAME`
  together (otherwise custom-section globals stay in module order). Under a linker script, they bound the matching
  output section unless defined by the script. Weak references to absent sections resolve to null; strong ones error.
  Thread-local sections have no bounds under `--address-model host`.
- **`wasm-ld` layout parity.** To match `unkernel`'s patched `wasm-ld`: a module's globals in a named section form one
  chunk; adjacent patterns (`*(.data .data.*)`) form one group matching in link order while `SORT` and `EXCLUDE_FILE`
  start separate groups (`*(.a SORT(.b.*) .c)` is three); `SORT` sorts as one stable group preserving link order on
  ties; each rule aligns to its most-aligned chunk; program-defined symbols keep their definitions; unplaced sections
  are appended with a warning (`LinkOptions.PlaceOrphans`). Kernels thus get exact `wasm-ld` addresses
  ([Against wasm-ld](../kernel.md#against-wasm-ld)).
- **Link map.** `LinkedProgram.Chunks` records every placed chunk with its module, section, and members. `LinkMap`
  emits `wasm-ld -Map` columns—output section, chunks, winning symbols (losing definitions keep their space without a
  symbol), and the indexed function table. `rilica ld -Map=FILE` writes it during linking (`CONFIG_VMLINUX_MAP`);
  `rilica map BUNDLE` inspects a saved link, including its initial memory image (`--image`) and diffs against another
  linker's map (`--compare`).
- **Text has no address.** Functions occupy no sections, so text-bounding symbols span empty ranges (as in `wasm-ld`).
  The exception is `__start_NAME`/`__stop_NAME` for function sections compared against function pointers (e.g., `libc++`
  places its `operator new` in a section to detect overrides and disable `new (std::nothrow)`): those functions receive
  contiguous trailing table indices bounded by the two symbols.
- **Function table.** Address-taken functions receive indices starting at 1 in encounter order (module by module, data
  before code)—or starting at 3 for Linux programs, since Linux reserves 1 and 2 for `SIG_IGN` and `SIG_HOLD`.
  Numbering is deterministic for memory snapshots. Indices differ in order from `wasm-ld` (which follows per-object
  relocations, code before data), though both contain the same functions and nothing external inspects raw indices.
  Under `--address-model host`, a function pointer is the address of its table entry
  ([Pointers to functions](compiler-memory-and-calls.md#pointers-to-functions)), with the index selecting that entry.
- **Image.** Initializers evaluate to bytes; zero runs are omitted across all sections since uninitialized memory is
  zero.
- **Relocations** (host-addressed programs only; `LinkOptions.AddressModel`,
  [Addresses of the host](compiler-memory-and-calls.md#addresses-of-the-host)). The image stores layout-relative
  addresses, and `LinkedProgram.Relocations` records words that must have the data base added at initialization.
  `ConstantEvaluator` tracks each constant as `(offset, base_count)` modulo bit width: `base_count == 1` produces a
  relocation; address differences cancel to `base_count == 0` (including 32-bit truncated jump/offset tables emitted by
  clang for AArch64); null has `base_count == 0`. Function table entries precede data, so function pointers relocate
  with negative offsets. Unrepresentable expressions in static initializers (32-bit truncated addresses, sums of two
  addresses, addresses modified by `xor`) fail linking naming the variable; in runtime code they evaluate normally once
  the base is added. Relocated words may be unaligned (e.g., in packed structs).
- **Constructors.** `llvm.global_ctors` (C `constructor` attributes, C++ static initializers) are invoked by a
  linker-generated `__wasm_call_ctors` sorted by priority then link order, matching `wasm-ld`, except that
  `rilica compile` links the archives given with `--whole-archive` before all other files. Only C-library startup or the
  host calls it; programs with constructors and neither caller receive a warning. Functions named by a variable in the
  `.init_array` or `.init_array.N` section (priority 65535 or N) are constructors too: Rust has no other way to declare
  one (the `ctor` crate does this). `llvm.global_dtors` (C `destructor` attributes) and the functions named in
  `.fini_array`, `.preinit_array`, `.ctors`, and `.dtors` are not called and trigger a warning. With a linker script all
  of these sections are left alone, because the script places them where the program's own startup code looks for them,
  as in a kernel.
- **Imports and exports.** Undefined functions become imports using `"wasm-import-module"` and `"wasm-import-name"`
  (defaulting to `env` and the symbol name); undefined variables error. C declarations without prototypes
  (`int sched_yield()`, as in `wasi-libc`) appear in WebAssembly IR as variadic with `no-prototype`; as imports they
  adopt a typed declaration's signature or else the first call site's signature (matching `wasm-ld`), since hosts
  cannot implement variadic imports. Exports come from CLI flags and `"wasm-export-name"` attributes.
