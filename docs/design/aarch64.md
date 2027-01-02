<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# Machine code for AArch64 (`Rilica.AArch64`)

*Part of the [Rilica design documentation](../design.md).*

C libraries often contain AArch64 assembly functions—FFmpeg, dav1d, and OpenSSL implement entire inner loops this way.
Their builds produce ELF objects alongside C bitcode. These objects are linked like any other input, and every function
the program uses is translated: integer and floating-point arithmetic in general-purpose and vector registers, cipher
instructions, concurrency primitives, and system instructions ([What is translated](#what-is-translated-of-it)).

**Machine-code objects can be skipped at link time** (`rilica compile --machine-code skip`, also supported by `rilica ld`).
The linker reports how many functions each skipped object contains; any function defined only there becomes undefined,
which matters only if the program calls it. This helps when an object prevents linking, such as when C code defines a
symbol already present in an object. When a function contains an untranslated instruction, `--machine-code-missing trap`
is the narrower fallback: the rest of the objects remain in the program. Machine-code-only errors name the relevant
option.

**Precompiled C libraries**, such as those from a musl-based Linux distribution (`libz.a`), consist entirely of machine
code and work the same way. Precompiled zlib, bzip2, expat, SQLite, and mbedTLS from such a distribution produce the
same results as on hardware. This mode is for when source code is unavailable: the generated CIL is 17 to 45 times
larger than the machine code, because every call passes registers explicitly and compiler type information is gone.
Unsupported features of such libraries are listed under
[Objects of other compilers](../support-status.md#objects-of-other-compilers).

As with any linker, a machine-code object carries the same weight as a C module, silently following standard resolution
rules: its definitions override weak C definitions, an earlier machine-code archive member beats a later C member, and
weak references resolve to it (`if (fast) fast();`).

Always excluded (with a diagnostic message):

- AArch64 objects mixed into a WebAssembly program, and objects for any other architecture
- compiler-inserted startup/teardown objects (`crti.o`, `crtbegin.o`, `crtend.o`, `crtn.o`, and their variants),
  recognized by filename. They contain function prologues and epilogues that a native linker stitches together for
  machine-code startup; here, startup belongs to the C library, which calls constructors directly.

`rilica inspect` counts instructions in these objects by encoding name and reports the required CPU features, showing what
a library demands.

Assembly written inside C files is handled the same way ([Assembly in C](#assembly-in-c)).

Rilica reads assembled machine code rather than assembly source text, because assembly comes in multiple dialects and
expanding macros and conditionals is the assembler's job—already completed by the build.

## Reading it

- **Object parsing** (`ElfObject`): reads sections, symbols, and relocations using the names from the AArch64 ELF
  supplement. Corrupted files throw `ElfException` explaining what is wrong, as do relocations without addends (`SHT_REL`)
  and LLVM's compact relocations (`SHT_CREL`), which builds emit only when explicitly instructed—reading an object without
  them would silently produce a different program.
- **Identifying code** (`MachineCode`): constants and tables can sit between instructions, marked by assembler mapping
  symbols (`$x`, `$d`). Bytes before the first mark are treated as code.
- **Instruction representation** (`A64Instruction`): holds an instruction word, its encoding, and its fields under Arm's
  field names (`add.Rn`). Requesting a field absent from the encoding throws an exception, indicating a bug in the caller.

**The encoding table is generated from Arm's own specification.** `eng/aarch64/encodings.sh` generates `A64Encodings.g.cs`
from Arm's machine-readable architecture specification (AARCHMRS, open-source edition under the BSD license; notice in
[THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)). For each of the 4,485 encodings, it records the fixed bits and
required CPU features, plus field definitions for all encodings except SVE and SME (which are only named). The 118 MB
specification is fetched by the script; the generated output is committed to the repository, so builds need neither the
specification nor network access.

The open-source edition omits instruction semantics, and therefore lacks details Arm documents only in those sections:
reserved field values and value-dependent feature requirements (such as `scvtf` for half-precision floats and `smstart` as
a value of `msr`). `eng/aarch64/encodings/omitted.txt` records these by hand for the target processor's instruction set:

| | |
|---|---|
| Always | Armv8.0 with FP and AdvSIMD, and CRC32, LSE, RDM, DotProd, I8MM, FP16 |
| Where the host has it | AES, PMULL, SHA1, SHA256 |
| Not | All else, SVE and SME among it: a program asks for these before it uses them |

For unsupported extensions, the decoder still recognizes their encodings so diagnostics can name them, though it may
decode a reserved word as an instruction. That makes no difference, since the processor implements neither.

`Rilica.AArch64.Tests` cross-checks the decoder against LLVM's independently derived disassembler table: 1,000 words per
encoding plus two million arbitrary words must decode to the same instruction in both, or fail in both. The few word
patterns where LLVM is less strict are listed in the test (`IsLessStrict`), along with loads and stores with overlapping
registers whose behavior Arm leaves unspecified.

## Machine code as a part of a program

A machine-code object becomes a linker module like any other (`MachineCodeObject`): its data become variables, its names
become symbols, and its functions start without bodies. Archive resolution, weak definitions, and aliases apply as usual.
Unsupported constructs are not errors at this stage, because most archive members are never linked into a program.

**Functions are translated during linking** (`MachineCodeBinder`, passed to the linker via `LinkOptions.MachineCode` and
called after symbol resolution, before the function table is built). Translation cannot run earlier because machine code
is untyped—only the calling C declarations specify which registers hold arguments and whether there is a return value—and
cannot run later because the compiler reads the function table.

- Each function is translated to IR once per **C signature it is declared with**. Arguments are read from and results
  written to the locations AAPCS64 specifies for that type, so the translated function directly matches C's signature with
  no wrapper between caller and callee. For unprototyped (`int f();`) or variadic (`int f(int, ...);`) declarations
  located elsewhere, signatures are taken from the call sites.
- **A function comprises everything reachable by branches** from its entry point. Code shared by multiple functions (such
  as a common tail jumped to by several entries) is translated into each of them. However, a target function of 200 or
  more instructions branched to by other functions (`SeparateFunctions`) remains separate, and branches to it become a call
  and a return: OpenSSL's `bn_mul_mont` branches to four such functions, and combining them into one method causes the JIT
  to keep little in registers. Equivalence is verified once both are translated (`FunctionLifter.FindParts`). The split is
  rejected—and the large target becomes part of the caller—when a path leads back (causing infinite mutual recursion); when
  the caller has left data on the stack, a non-return value in `x30`, or an unmatched exclusive load; or when the target
  depends on caller-only context, such as the caller's frame base.
- **Registers and flags are SSA values**, not memory: entry register values come from the arguments, and differing values
  at control-flow merges become phi nodes. Each function is translated in two passes because a register's value inside a
  loop is unknown until the whole loop is translated (even though most registers keep their pre-loop value), preventing
  recognition of constants or half-formed addresses. The second pass uses the first pass to identify loop-invariant
  registers and checks at the end whether its output matches; if not, it re-runs with a phi node there.
- **A vector register is a 128-bit value** (`FunctionLifter.Vectors.cs`) whose element type depends on each instruction.
  All vectors therefore share one canonical type, `<2 x i64>`, to which computed vectors are cast. Readers look through
  that cast: if an instruction asks for the element type that was computed, it receives that vector directly so the
  compiler sees consecutive operations cleanly. Bitwise instructions (`eor`) operate on whatever element type was computed.
  Instructions writing 64 bits or a single scalar zero the upper bits as a separate step (a shuffle with zero, matching
  clang's lowering of `vcombine_u8`), and subsequent reads of only those lower bits take them from before that step.
- **Vector instructions lower to the same IR** that clang emits for `arm_neon.h`: standard IR instructions where
  available (`add`, `icmp` and `sext`, `shufflevector`), and LLVM intrinsics otherwise (`llvm.aarch64.neon.ld3`), which
  the compiler [already supports](compiler-codegen.md#vectors).
- **A comparison and its consuming condition fold into one comparison** (`Flags`): the flag-setting operands are kept
  alongside the flags, turning `cmp` followed by `b.lo` into `icmp ult`. Numeric flag values are materialized only when
  needed (`mrs` of `nzcv`, or adding a carry), and unused flags are not emitted. Carry-out for add/subtract with carry
  (`adcs`, `sbcs`) is computed from the most significant bits of the operands and result, taking fewer steps than two
  comparisons.
- **Addresses.** `adrp` yields a page base, which does not exist here. Instead, the address-forming instruction pair is
  tracked across intervening instructions and collapsed into a single constant referencing the variable. A function's
  address is that function, as in C.
- **Prefetch hints.** `prfm` and `prfum` for data (`pld…`, `pst…`) become
  [`llvm.prefetch`](compiler-memory-and-calls.md#memory) with the cache level as its locality (L1 → 3, L2 → 2, L3 → 1),
  so the hint reaches the host processor where .NET has an instruction for it (x64). The streaming policy (`pldl1strm`)
  is not carried over, because LLVM's equivalent is locality 0, `prefetchnta` on x64. Intel processors keep such data out
  of the second-level cache, so data requested well ahead of its use can be evicted before it is read. FFmpeg's H.264
  decoder requests reference blocks four macroblocks ahead with `pldl1strm`. Compared with no hint, it took 2% less time
  with `prefetchnta` and 10% less with `prefetcht0` (Native AOT, one thread, a Xeon with AVX-512). C's
  `__builtin_prefetch(p, 0, 0)` still becomes `prefetchnta`, as it does when clang compiles the same source for x64.
  Hints for instructions (`pli…`), for the system-level cache (`pldslc…`, `pstslc…`), and reserved operations are
  dropped.
- **Instruction semantics** are hand-written from Arm's documentation; no emulator code was used.

If a linked function contains an untranslated instruction, compilation fails with an error naming each unsupported
instruction kind once, along with the functions containing it and the first offset in each (`memchr+0x18`).
`--machine-code-missing trap` turns those instructions into traps that terminate the program, for programs that link the
function without calling it. Instructions belonging to features absent from [the processor](#reading-it) are always
emitted as traps with a warning, because libraries include code for optional extensions guarded by feature probes.

## Its calls and its stack

**Machine-code functions call each other via registers** (`FunctionLifter.Calls.cs`). Internal assembly calls need not
follow any calling convention (dav1d's follow none), so nothing is assumed: any function called from machine code gets an
additional translation that accepts a register block in memory (`Function.TakesRegisters`). Only the registers needed for
a given call are transferred. Each callee has a summary (`CallSummary`) of registers it reads before writing and registers
it may modify on return; the caller writes the inputs before the call, reads the outputs afterward, and keeps all other
registers as local values. Registers a function saves and restores are excluded when value tracking proves they are
preserved. Callers rarely use everything a callee modifies: once all functions are translated, `PassedRegisters` prunes
callee outputs that no caller reads and removes the corresponding unread inputs and dead computations (mostly flags) from
callers. Address-taken functions retain all registers.

- The register block is allocated as a local variable of the entry function called from C and passed down through nested
  machine-code calls. In the isolated model, internal machine-code functions therefore have no stack-allocated locals of
  their own, which would otherwise lie on the stack used by machine code itself.
- For mutually recursive calls, a function queried before its summary exists is assumed to read and modify all registers.
  This is always sound, since unmodified registers retain their values in the block.
- **The return address** (`x30`) holds a sentinel marker. Returning via `x30` returns to the caller, assuming whatever is
  loaded into `x30` matches what was saved. Returning via another register—used when assembly stashes `x30` (`mov x15, x30`,
  `ret x15`)—is an error if that register may hold anything else. Reloads from the stack into `x30` are assumed to yield
  the saved value: code that writes a custom address to the stack and returns via it will instead return to its caller.
- **Calling a C function** passes arguments from registers and the stack per its signature; caller-saved state
  (`x0`–`x18`, `v0`–`v7`, `v16`–`v31`, and flags) is clobbered afterward. The signature comes from its definition, or from a
  C declaration for host functions. Calling a symbol with neither a definition nor a C declaration is an error.
- **Calling a variadic C function** (`printf`, `open`) leaves variadic arguments in the remaining registers and on the
  stack, and only the callee knows their types. They cannot be packed sequentially the way C callers pass them here
  ([Aggregates](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64)). Instead, the callee
  receives the address of a `va_list` laid out like a register-save area—the register block stores registers in that exact
  order. The pointer's lowest bit is set so `va_start` distinguishes it from stack-packed arguments and copies the
  `va_list`. This check is emitted only in programs where machine code calls a variadic C function.
- **A branch to another function** lowers to a call followed by a return. It is not a tail call, though it does not grow
  the machine stack.
- **Indirect calls through a register** (`blr`) to a known address become direct calls, and calls through a table of the
  object's own functions become a `switch` of direct calls, as described later in this section. For any other indirect
  call, neither whether the target is C or machine code nor its calling shape is known statically. The function-table
  type ID alone is insufficient: a pointer in `x0` and a struct-return pointer in `x8` share the same type ID. Every
  address-taken C function therefore records a call-shape ID—capturing its type and parameter attributes—in its table
  entry (`Function.CallShape`), and one program-wide dispatcher invokes the target using a typed call for each C shape
  or the register-block ABI for machine code. Assembly functions declared in C get the call shape of that declaration,
  so values returned in other registers are lost. Callbacks from C# have no call shape, so a call from machine code to
  one traps; calls from C reach them.
- **Indirect C calls to undeclared machine-code functions**: OpenSSL's assembly selects a CPU-specific function and stores
  its address in a C struct. Hardware relies solely on the caller's signature, so each such call signature gets an adapter
  (`CallInst.ForMachineCode`) that marshals arguments into registers and onto the stack. It runs when the table entry's
  type does not match the call's type and the entry is machine code. This adds a second branch on the indirect-call check,
  adding slight overhead to other indirect calls (`qsort` slows by 1–3% with host addresses and 5–7% in the isolated
  model), so it is emitted only when the program takes the address of such a function. Functions declared in C as
  `void f(void)` and never called directly by name count as undeclared; FFmpeg uses such declarations for functions that
  take arguments and casts the function pointer.
- **A function declared with different signatures in two C files** produces a separate translated function per signature,
  so its address differs between the two files. Sharing one address would force calls under one signature to marshal
  registers through memory; no program encountered so far compares them.

**The stack** (`FunctionLifter.Stack.cs`). Stack-using machine-code functions read data left by callers, allocate dynamic
sizes, and pass stack addresses around. All machine-code functions therefore share one contiguous stack region, with the
stack pointer tracked like any other register. In the isolated model, it is the program's own stack below the C-called
entry function's frame. With host addresses, each thread lazily allocates its own stack (`Rilica.Runtime.MachineStack`),
bracketed by unmapped guard pages; one readable page sits above the initial stack pointer, where a caller's frame would
reside on hardware.

- **Default size is 8 MiB (1 MiB on Windows).** Linux and macOS allocate physical memory on demand, whereas Windows counts
  the entire reservation against the system commit limit (100 threads at 8 MiB each would commit 800 MiB). Only
  machine-code frames reside on this stack, and observed library usage is at most tens of KB (all FFmpeg tests pass with
  64 KiB). Override it in bytes via `Rilica.MachineStackSize`, set as a `RuntimeHostConfigurationOption` or via
  `AppContext.SetData` before the first call. Exceeding the stack terminates the process: 64 MiB of unmapped guard space
  sits below the stack, since a function allocates its whole frame in one step and may write to the far end first.
- Four compiler-internal IR functions represent stack and dispatch operations (`MachineCodeFunctions`): starting stack
  use, reading the current stack pointer, updating it, and performing an indexed table call. The stack pointer is written
  back only before calls that may inspect it.
- Any C-callable function that uses the machine stack (or calls one that does) restores the stack pointer in a `finally`
  block so exceptions and `longjmp` do not leak stack space.
- **Private frames stay off the machine stack** (`FunctionLifter.Frame.cs`). Most functions adjust the stack pointer by
  compile-time constants and call nothing that inspects the stack. Such functions neither query nor restore the machine
  stack pointer. Fixed-offset stores followed by loads forward the stored value directly, eliminating spill/reload traffic
  for callee-saved registers. Remaining frame storage becomes a local variable under host addresses; in the isolated
  model, functions needing storage stay on the program's stack since a local variable would reside there anyway. On x64,
  calling a function that saves four registers and performs two operations takes about 0.5 ns with frame promotion, versus
  2.6 to 3.6 ns using the machine stack.
- **Functions stay on the machine stack whenever the difference would be observable.** This applies when a callee may
  inspect the stack (an assembly function expecting stack arguments, an indirect call, or a mutually recursive cycle—known
  because callees are translated first); when the stack pointer is adjusted by a register or aligned dynamically (e.g., to
  a multiple of 64); or when a frame address is used beyond constant-offset loads and stores (passed on, returned, stored,
  compared, or indexed dynamically). Interpreters compare stack addresses to measure call depth, which requires a single
  unified stack.
  **Limitation:** such depth measurements omit intervening functions not on the machine stack—under host addresses, both C
  functions and assembly functions whose frame is a local variable or empty. When one assembly function calls another via
  C with only such frames between them, both observe the same stack pointer (impossible on hardware), though no two frames
  overlap.
- **C arguments passed on the stack** stay SSA values when the function only reads them (the common case); otherwise they
  are written to the expected stack locations.
- Recursive machine-code functions also consume .NET stack space—about 280 bytes per call—so an 8 MiB thread stack
  overflows after roughly 29,000 nested calls regardless of remaining machine-stack space.
- The stack pointer must only hold values derived from its initial value or saved on the stack itself. Loading a stack
  pointer from elsewhere indicates a stack switch (such as resuming a coroutine) and is an error.

**Indirect jumps through a register** (`FunctionLifter.Jumps.cs`) represent `switch` statements backed by tables of
relative offsets or absolute addresses. The lifter inspects how the target address is computed from a table entry and
applies that calculation to every entry in the table, yielding code targets and turning the jump into a `switch` on the
entry index (out-of-range indices terminate the program). Newly discovered targets extend the function, so translation
iterates until a fixed point is reached. A table ends at its symbol's end, before the next symbol, or at the first entry
that is neither a valid code target nor `0` (which may mark an unused slot).

- **Unnamed tables** are emitted back-to-back by C compilers, so entries past a table's end can still look like valid code
  targets belonging to another `switch` or function. Their bounds are inferred from index checks preceding the jump: a
  comparison on every path to the jump, or a bitmask. (Unoptimized code spills the index to the frame before comparing it
  and reloads it for the jump; these represent the same index only if no call or indirect store intervenes. Because a
  plain load does not reveal whether C read a `volatile` or relaxed atomic variable, another thread modifying a frame
  variable between a function's own store and reload before a `switch` can cause the program to terminate.) A comparison
  bounds the table only if it covers all bits of the index: `if ((signed char)x > 5) return;` before `switch (x)` says
  nothing about cases above 255. Without a bound, trailing entries merely enlarge the translated function.
- **Table addresses hoisted across calls**: compilers often compute a table's base address once before a loop and keep it
  in a callee-saved register or frame slot. Indirect calls have unknown effects on both. When a jump cannot be resolved
  otherwise, the lifter speculatively assumes calls preserve ABI callee-saved state (`x19`–`x29` and the last value stored
  to the frame slot on all paths). This speculation is checked at run time: after the call, the register is compared
  against its prior value and any reloaded frame slot against the expected address, terminating the program on mismatch;
  beyond that check, the value is known. If newly discovered code writes a different table address to the same frame slot,
  the function is retranslated without this assumption and the jump becomes an inter-function call—splitting code pieces
  into standalone functions, which is slower but correct.
- **The base address for relative-offset tables** points into the middle of a function rather than a real function, yet
  still flows to other functions in registers like any other value. It therefore gets a trap address instead of lifting
  mid-function code with uninitialized registers. Only if data also references that address (such as an address table) is
  the code there treated as a function.
- **Functions referenced only from data** are translated before data sections are emitted, because only jump-table
  analysis determines which table entries are internal branch targets rather than standalone functions.
- A jump target register may come from multiple sources—such as two tables or a conditional choice between two locations.
  Each target gets a numeric ID, and those IDs are merged the same way as the addresses. The same applies when the table
  entry's address itself comes from multiple sources.
- **Calls through a table** (`blr`; dav1d keeps small functions of a few instructions in one) are resolved the same way,
  lowering to a branch to a block containing a direct call per target. This preserves each callee's register summary and
  supports offset-based call tables, which cannot be called directly at run time. Because an unresolved call could clobber
  every register—including the table base used on the next loop iteration—call tables are analyzed assuming such calls
  preserve registers, then verified by retranslating with the resolved callees. If that fails, if any entry is not a
  function in the object, or if an address table contains non-function entries or exceeds 16,384 elements, it falls back
  to an indirect call through a pointer.
- Jump-table entries are zeroed in memory (since machine code has no runtime address), as are relative offsets used for
  table calls. (Function addresses in call tables remain intact in case the program reads them for other purposes.) Other
  data containing relative offsets to code is also zeroed, with a warning.
- When a table has no clear end, bytes after it may be unrelated data such as function pointers called from C. Entries are
  therefore zeroed only where they certainly belong to the jump: up to the first `0` and before the next address
  referenced elsewhere in the object. Later entries stay intact even though the jump could target them. An address table
  is likewise preserved if the function contains another unresolved indirect jump through a loaded address, which may use
  that table.
- `adr x30, 1f` followed by a `ret` elsewhere in the function is handled as an indirect jump of this kind.
- **Code after noreturn calls is unreachable**: calls to `abort`, `exit`, and similar functions (unless overridden by the
  program), `__stack_chk_fail`, functions declared noreturn in C, or functions whose every path ends in such a call.
  Compilers emit nothing after them, so the following bytes may belong to another function or a `switch` case with
  different register state.
- **A jump to another function** lowers to an indirect call followed by a return when the target address comes from the
  caller, another function, a variable, or constant tables of function addresses: as with direct branches, all arguments
  (including stack arguments) stay in place. A target loaded from memory might instead be the caller's return address,
  saved on the stack and reloaded into any register. Since that is known only at run time, the jump first checks for the
  return-address marker and returns if it matches.
- An unrecognized jump is an error—such as jumping to a computed address or loading from an unrecognized read-only table.
  Across 12 assembly libraries (including dav1d's 169 tables), the only one is musl's `longjmp`, which is
  [handled separately](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp). Across 21 precompiled C
  libraries from a distribution (including SQLite, curl, zstd, mbedTLS, and ncurses), there are none either. One was
  encountered in Oniguruma's matcher, which writes addresses of its own code into a table in memory.

**Unsupported processor instructions** notify the program when possible: if the program defines `void
__rilica_fault(int signal, int code)`, it is called with `SIGILL` and `ILL_ILLOPC`. Libraries probe CPU features by
executing an instruction and escaping the signal handler via `longjmp`. Without such a handler, or if it returns, the
program terminates with an exception explaining why.

## Assembly in C

An IR module can contain assembly in three forms. When the module is loaded, LLVM's own assembler compiles each form to
machine code (`AssemblyOutliner` in `Rilica.Llvm`), and the rest proceeds as described above: the machine code becomes a
sibling module alongside the IR (`Module.AssemblyPart`), and since both came from one file, the linker includes either
both or neither.

- **Inline assembly** (`asm`): each block is outlined into a single-statement function compiled by LLVM and called from
  the IR module. Register allocation from operand constraints and clobbers is handled by LLVM as in a native build, with
  arguments and results placed according to AAPCS64. (Outputs may exceed what C itself can return: values in both register
  kinds, or more than eight of one kind. LLVM places the former in registers of each kind and returns the latter in memory
  via the address passed in `x8`.) Identical blocks within a module share one outlined function, except blocks that emit
  into another section (where each occurrence defines a separate variable).
- **Compile-time constant operands** (constraints `i`, `n`, `S`, and immediate-range constraints) are baked into the
  outlined function because LLVM does not accept runtime arguments for them. The call omits those arguments, and the same
  template with a different constant becomes a separate function.
- **Short outlined functions** are compiled as part of their caller (`AssemblyInPlace`, before code generation), so
  their results stay in registers. A call returns several values through memory, even when the JIT inlines it, unless
  they are [a pair of integers or
  pointers](compiler-memory-and-calls.md#aggregates-and-the-calling-convention-of-aarch64). Mbed TLS's bignum
  multiplication uses one block per word, each returning a carry and two pointers, so every word waited for three stores
  and loads. An RSA signature takes 0.56 times as long as with calls on an Apple M4. Forward branches are allowed: the
  assembly's basic blocks then split the caller's basic block at the call. FFmpeg reads each context-coded CABAC bit of
  H.264 with such assembly, which returns seven values. Decoding with one thread under Native AOT takes 0.86 times as
  long as with calls on an Apple M4, and 0.92–0.94 times on a Xeon with AVX-512. These blocks stay functions:
  - Blocks that branch backward or to C labels (`asm goto`), call another function, or have more than 200 IR
    instructions, and further blocks once their caller would exceed 3,000. Limits of 4,000 and 12,000 did not make
    FFmpeg's decoder faster.
  - Blocks that load but do not store, unless all their loads are volatile, which `WaitingLoops` ensures only for up to
    four loads ([spin-wait loops](#other-threads-and-the-system-in-machine-code)). The JIT could hoist the loads out of
    a loop that waits for another thread.
  - All blocks with `--no-inlining`.
- **`asm goto`** can branch to C labels. Its outlined function returns a target index, and the caller dispatches via a
  `switch`.
- **A `"memory"` clobber** is kept as an empty template after the call, which is a [compiler
  barrier](compiler-codegen.md#thread-and-synchronization-instructions) where multiple threads can call the program.
  Without it, `while (!*flag) asm("nop" ::: "memory")` would never end: once the block is part of the loop, the JIT sees
  that it stores nothing and hoists the load out of the loop.
- **`naked` functions** (whose body is pure assembly) are compiled as-is, preserving their own returns.
- **Module-level assembly** (top-level `asm`) defines symbols like a standalone assembly file and is linked the same way.
  `--machine-code skip` skips it, except for `.set` directives that the linker reads directly
  ([The linker](ir-and-linker.md#the-linker-rilicalinker)). Shared-library symbol versions (`.symver`) are always skipped,
  as they have no meaning in whole-program linking.

File-local symbols may appear in both halves of a translation unit. The LLVM-assembled object references IR locals as
external symbols; to keep them invisible to other files, the linker renames them with a suffix derived from the file's
hash. Source line info maps to the call site.

Templates the compiler recognizes directly (`Compiler.IsCompiled`) stay in the IR and compile inline instead of as a
call: empty templates, barriers and a few others
([Thread and synchronization instructions](compiler-codegen.md#thread-and-synchronization-instructions)), and
[CRC instructions](compiler-codegen.md#crc-instructions).

Assembly rejected by LLVM reports LLVM's own error message; untranslated instructions include the assembly text in the
diagnostic. Unsupported cases:

- Taking the address of a C label (`&&label`) as an operand, and inline assembly inside an `invoke` (where an exception may
  unwind out).
- Assembly that records its own code address in another section (the kernel's tables of alternatives), because machine
  code has no runtime address here.

mbedTLS (bignum multiplication and constant-time selection) and PHP's engine arithmetic (which detects overflow via
`asm goto`) have been tested this way and match native builds in both address models.

## What is translated of it

- **General-purpose registers**: loads and stores, arithmetic, bitwise logic, bitfield operations, multiplication and
  division, conditional operations, branches, calls, jump tables, stack operations, memory barriers, CRC32 instructions,
  and address, literal, and branch relocations.
- **Atomic instructions**: ordered loads and stores, load/store-exclusives, and atomic read-modify-write instructions
  (`cas`, `swp`, `ldadd`, and similar) from 1 to 8 bytes ([below](#other-threads-and-the-system-in-machine-code)).
- **Vector registers**: all load and store forms (`ldr`, `ldp`, `ld1`–`ld4` and `st1`–`st4` for full registers and single
  elements, `ld1r`–`ld4r`), element moves and cross-register-file transfers, constants, bitwise logic, comparisons,
  element permutations (`zip1`, `uzp1`, `trn1`, `ext`, `rev64`, and similar), and integer arithmetic: addition and
  multiplication (including by-element variants), saturating and rounding operations, shifts, widening and narrowing
  operations, horizontal sums and min/max, table lookups (`tbl`, `tbx`), and byte dot-product/matrix operations (`sdot`,
  `usdot`, `smmla`, and similar). Supported C arguments and results in vector registers include floating-point scalars,
  vectors, and structs of up to four elements of one kind.
- **Floating point**: 16-, 32-, and 64-bit scalar and vector operations ([below](#floating-point-in-machine-code)).
- **Cipher instructions**: AES, SHA-1, and SHA-256 rounds, and GCM carryless multiplication
  ([below](#the-processor-that-a-program-finds)).
- **System calls** (`svc`) and **system registers**: condition flags, thread pointer, virtual timer count and frequency
  (`cntvct_el0`, `cntfrq_el0`, backed by `Stopwatch`), `fpcr` and `fpsr` (always 0), and processor identification/feature
  registers.
- Not yet supported: source line debug info (`.debug_line`).

Behavior dictated by the runtime model:

- C cannot call an undeclared machine-code function through a variadic signature; such a call terminates the program.
- Machine code cannot call C functions that return twice (`setjmp`, `vfork`), or variadic host functions (of which
  `Rilica.LinuxSyscalls` has none; an indirect call to one terminates the program).
- For `v8`–`v15`, C callees must preserve only the lower halves and callers may not rely on the upper halves; here the
  upper halves remain unchanged.
- `ABS32` and `ABS16` address relocations take the lower bits without the range check an ELF linker performs, because host
  addresses are unknown at link time.
- Sticky floating-point and saturation status flags are not tracked: `fpsr` is always 0.
- A PC-relative data reference to a function (`R_AARCH64_PREL32`) is an error when targeting another object, and emits `0`
  with a warning for code in the same object.

`Rilica.AArch64.Tests` tests each instruction across all operand kinds using small functions—1,570 integer tests
(`Instructions/IntegerInstructions.cs`), 2,715 vector tests (`VectorInstructions.cs`, `VectorArithmeticInstructions.cs`),
1,121 floating-point tests (`FloatingPointInstructions.cs`), 386 atomic tests (`AtomicInstructions.cs`), 55 cipher tests
(`CipherInstructions.cs`), and 47 stack, call, and jump tests (`CallInstructions.cs`)—running each both translated and on
a processor with boundary values and comparing all results and flags. When no suitable processor is available (Linux QEMU
user mode or an AArch64 host supporting the instructions), results are checked against a recorded run.

## Floating point in machine code

`FunctionLifter.FloatingPoint.cs` implements each instruction once for scalars and all vector widths: IR instructions
cover both, and operations without an IR instruction emit the corresponding AArch64 vector LLVM intrinsic already
supported for `arm_neon.h`. Assembly functions and equivalent intrinsic-based C code therefore compile to the same code.

- **Register value tracking** retains the type last written to a register and reinterprets it only when a subsequent
  instruction reads a different type. A scalar accumulation loop keeps its value in one typed local, and an FFT loop keeps
  its `float` vectors as `float` vectors.
- **`fmla` and `fmadd` round once** via `llvm.fma`, lowering to one instruction on Arm64 and on x64 with FMA, or to
  multiple instructions / the C library function otherwise ([Vectors](compiler-codegen.md#vectors)).
- **Comparisons** (`fcmp`) record their operands alongside the four flags so conditional branches compare the numbers
  directly, as with integers (`fcmp` + `b.gt` becomes a floating-point conditional branch). `NumberFlags` maps each
  condition code, including NaN behavior (`b.lt` is taken on NaN; `b.mi` is not).
- **Min and max**: `fmax` returns NaN if either operand is NaN, while `fmaxnm` returns the non-NaN operand. For a
  signaling NaN, `fmaxnm` returns NaN on AArch64 hardware but returns the other operand here.
- **Which NaN** arithmetic produces is host-dependent: x64 produces negative NaNs, AArch64 produces positive ones, and
  given two NaNs they select different operands. The tests treat all NaNs as equal.
- **Half-precision (`fp16`)** values are computed as `float`, one operation at a time
  ([Values](compiler-codegen.md#values)). Fixed-point conversions between `fp16` and 32- or 64-bit integers
  (`scvtf h0, x0, #12`) go through `double`; integers wider than 53 bits are first adjusted to have trailing zero bits so
  they round to the same `fp16` value.
- **Rounding mode and FP control** cannot be set. `mrs` of `fpcr` returns `0` (round to nearest, no flush-to-zero, NaNs
  preserved as-is). `msr` of `0` or of a value previously read from `fpcr` is a no-op; any other constant is rejected at
  translation time (libraries enabling flush-to-zero for speed must be built without it). Non-constant writes (such as
  restoring a value saved on the stack) are checked at run time and terminate the program if non-zero.

OpenBLAS (its Neoverse N1 kernels) passes its C-interface tests, and FFmpeg's audio and transform functions pass
`checkasm`. Vector loops run as fast as a 128-bit x64 build, and matrix multiplications take 1.1 to 1.3 times as long.
Each kernel unrolls all block sizes (around 2,400 instructions) and is split into
[several methods](compiler-codegen.md#a-function-as-several-methods); as a single method it exceeded what the JIT
optimizes and took 4 to 9 times as long.

## Other threads and the system in machine code

- **Load/store-exclusives** (`ldxr`, `FunctionLifter.Atomics.cs`): `ldxr` loads the value and records both address and
  value in two hidden register-like slots (so load and store may be in different basic blocks); the following `stxr`
  lowers to a compare-and-exchange against that value. Unlike hardware, if another thread changes the value and changes it
  back in between, the store succeeds whereas hardware would fail it—algorithms relying on that (such as popping from a
  list using only `ldxr` and `stxr`) can break. Storing to a different address than the recorded load fails, and an `stxr`
  with no preceding `ldxr` in its function is an error. `clrex` clears only the current function's recorded state, not its
  caller's.
- **Memory orderings** are not distinguished: `ldar` and `stlr` are sequentially consistent, and atomic read-modify-write
  operations (`Interlocked`) order all accesses before and after them.
- **16-byte exclusive/CAS pairs** (`ldxp x0, x1`, `casp x0, x1`) are unsupported because .NET has no 16-byte atomic
  operation. 8-byte pairs are handled as a single 64-bit integer.
- **Spin-wait loops** waiting on another thread may use plain loads; if a loop performs no stores and the address is
  invariant, the JIT hoists the load out of the loop and the loop never terminates. `WaitingLoops` makes such loads
  volatile, including loads in tiny helper functions (at most four loads) that a caller may loop around—a C loop calling a
  helper that follows more than four pointers to the flag will hang. Loops may also wait on a
  [signal](linux-syscalls.md#signals) handler, which is polled before volatile loads. In a loop that performs stores, a
  load becomes volatile if a loop branch depends only on it and on nothing else varying in the loop (such as a loop
  counter in a register or memory); making every loop-bound load volatile (`i < c->limit`) would double execution time. In
  a storing helper function, loads whose values it returns are marked volatile for a spinning caller. A storing loop
  misses signal-handler writes if it checks a different address each iteration (e.g., through a table of flags) or
  combines the flag with a varying value (`stop & mask`, where `mask` changes).
- **System calls** (`svc #0`) call the C library's `__rilica_call_host`, or `__rilica_syscall` when there is no C library
  ([The host of Linux system calls](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)), passing `w8`
  and `x0`–`x5` while leaving all other registers unchanged.
- **Thread pointer** (`tpidr_el0`) returns `__builtin_thread_pointer`. It can be read, not written.
- **`dc zva`** zeroes 64 bytes, matching `dczid_el0`. Other cache operations are no-ops, as they are meant for
  dynamically generated code, which programs cannot write here.
- System registers and operations requiring unsupported features (`dit`, `rndr`, `dc cvap`) trap as illegal instructions
  like other unsupported-feature instructions (`A64Processor`), as does the cycle counter, which Linux does not let
  programs read.

## The processor that a program finds

Libraries ship multiple implementations of the same algorithm: a baseline version and variants using optional extensions.
They probe available features in two ways that must agree: querying the OS (`getauxval(AT_HWCAP)`), or—when that is
unavailable—executing an instruction and catching `SIGILL` (OpenSSL does this on C libraries other than glibc and a few
others). `Rilica.Runtime.MachineCpu` determines the feature set for the process, and both the auxiliary vector and
translated machine code query it.

- **Always enabled**: features that cost little without dedicated instructions—vectors, CRC32, rounding multiply-add
  (`sqrdmlah`), and byte dot-product/matrix operations (DotProd, I8MM).
- **Cipher instructions**: enabled when the host CPU has equivalent instructions—AES and GCM carryless multiplication on
  Arm64 and nearly all x64 CPUs (AES-NI, `pclmulqdq`), and SHA-1/SHA-256 on Arm64 only (as .NET lacks x64 SHA methods).
  Without hardware support, the library's fallback is faster: software SHA-256 is slower than OpenSSL's vector code.
- **Slow features are not advertised**: FP16 arithmetic is supported by the processor, but each half-precision vector is
  converted to `float` and back; probing code has an alternative with fewer conversions. SHA-512 is not advertised
  either, because .NET has no intrinsic for it on any CPU. The C and Rust intrinsics still compile, and run in software:
  a crate such as `sha2` contains one version with these instructions and one without, and picks one at run time, so an
  unsupported intrinsic would fail the whole build.
- **CPU identification registers** (`id_aa64isar0_el1` and siblings) match the auxiliary vector (`MachineCpu.Identity`),
  as Linux emulates reads of them for user space. `midr_el1` reports implementer `0` so no library assumes a specific
  microarchitecture's speed profile.
- **Process configuration** via `Rilica.MachineCpu` enables or disables features using comma-separated tokens (`+crypto`,
  `+aes`, `+sha2`, and their `-` counterparts; the last token wins). `rilica compile --executable --machine-cpu=+sha2`
  writes it into `runtimeconfig.json`, and `eng/executable` exposes it as `MachineCpu`. For a library, set it via
  `RuntimeHostConfigurationOption` in the consuming program or `AppContext.SetData` before the first call. Code compiled
  unconditionally for SHA-2 needs `+sha2` on x64 and runs there in software.

**Cipher instructions** lower to methods on `Ops` (`Ops.Ciphers.cs`), shared with `arm_neon.h` intrinsics
(`FunctionLowering.Ciphers.cs`): machine-code translation emits the same LLVM intrinsics. On Arm64, each maps directly
to itself, except SHA-512, which only the C and Rust intrinsics use and `SoftCiphers` always computes. Because x64 AES
rounds XOR the key at the end whereas AArch64 XORs it at the start, `aese` lowers to x64's final round with the key
XORed beforehand and a zero key argument, and the standard `aese` + `aesmc` pair fuses into one x64 round instruction
(`FusedOperations.WholeRound`). When rounds follow one another in a basic block—or a value is XORed after the last
round—that key (or trailing operand) is folded into x64's round key (`CipherRounds`), eliminating both the zero key and
the separate key XOR on every round after the first. Between rounds, the state carries the next round's key XORed in on
x64 versus the bare state on Arm64, known only inside `Ops`. For 64-bit carryless products, x64 has one instruction for
any combination of halves, leaving vector halves in place rather than extracting them as C does. Where the host lacks
hardware support, `SoftCiphers` computes the same results without lookup tables or data-dependent branches so timing
does not leak keys. (This holds whenever .NET has vector support, as on all x64 and Arm64 hosts; without it, .NET
compares element by element and may branch.) Software fallback is slow (12 MB/s for AES, 90 MB/s for SHA-256), and no
probing library reaches it.

**Feature checks** (`FunctionLifter.Ciphers.cs`) run before the first cipher instruction in a function and are not
repeated along paths already checked. The check calls a small helper so surrounding code stays in one block, reading a
write-once field that the JIT treats as a constant. If the feature is absent, the program raises `SIGILL` (with the
current machine stack pointer) when signal handling is enabled, or otherwise terminates with an exception naming
`Rilica.MachineCpu`. C intrinsics omit this check: compiling for a CPU with AES already asserts its presence.

Instructions the processor never supports (SVE, `rndr`) trap as illegal instructions the same way, and code following them
is not translated.

OpenSSL 3.5 tests (ciphers, hashes, elliptic curves, RSA, and TLS), wolfSSL's `testwolfcrypt`, mbedTLS cipher and hash
tests, and libgcrypt and BoringSSL cipher and hash functions all pass with these instructions and match native builds;
cipher tests were run in both address models and with the setting toggled both ways where the library probes. On x64,
OpenSSL AES-128-GCM is 12 times faster with hardware support than without (1.9 GB/s on 16 KB blocks; native x64 AVX-512
reaches 15.6 GB/s). Under Native AOT, pass `-p:IlcInstructionSet=x86-64-v3%2caes` on x64 or
`-p:IlcInstructionSet=apple-m1%2caes` on Apple Silicon when publishing code that encrypts; otherwise the generated code
checks before every round whether AES is supported (BoringSSL AES-128-GCM for 1,350 bytes takes 1.9 µs by default on x64,
0.7 µs with `x86-64-v3`, and 0.4 µs with both; on an Apple M4 it drops from 0.42 µs to 0.18 µs, while `apple-m1` alone
changes nothing).
