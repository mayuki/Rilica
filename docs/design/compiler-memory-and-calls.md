<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# The compiler: memory, host interop, calls, and exceptions (`Rilica.Compiler`)

*Part of the [Rilica design documentation](../design.md).*

## Memory

Programs are linked and compiled for one of two pointer models (`LinkOptions.AddressModel`,
`rilica compile --address-model`). This section and most of this document cover `isolated`, in which a program has its
own linear memory. The other model, `host` ([Addresses of the host](#addresses-of-the-host)), is for C#-callable
libraries, is the default for standalone executables of AArch64 Linux programs, and is the only model for hosted
programs. Everything else defaults to `isolated`.

In `isolated` mode, a pointer is an offset into linear memory. Each memory access computes
`Memory + (pointer & MemoryMask) + displacement` with no bounds check: `LinearMemory` reserves the entire reachable
address space, so out-of-bounds accesses fault instead of reaching host memory. Constant layout addresses are not
masked. `unaligned.` and `volatile.` prefixes are emitted as the IR requires, `unaligned.` also for volatile accesses
(see "Volatile accesses at unaligned addresses" below), and `volatile.` also for some other stores (see "Stores of
values computed from the flags"). Each function loads the memory base address and mask into locals once and caches
masked pointer offsets for subsequent accesses
([Displacements and masked pointers](#displacements-and-masked-pointers)). Programs whose memory never exceeds 4 GiB
omit the mask ([The width of a pointer](#the-width-of-a-pointer)).

**Data prefetch.** For `llvm.prefetch` with cache type 1, the compiler converts the pointer to a host address just like
a load and calls `Ops.Prefetch`. The hint neither reads nor writes program memory, and even a hint past the end of
memory must not trigger a load. On SSE hosts, constant locality values 0 through 3 select `prefetchnta`, `prefetcht2`,
`prefetcht1`, and `prefetcht0`, respectively, bringing a cache line in for a future read or write. Other hosts ignore
the hint, and instruction cache hints are ignored because program instructions do not live in linear memory. In all
cases, the address expression is evaluated once with its side effects. See
[Zstandard level 9](../native-aot-comparison.md#zstandard-level-9-and-prefetch) for measurements.

**Block operations.** `llvm.memset`, `llvm.memcpy`, and `llvm.memmove` emit `initblk` or `cpblk` when the length is
constant and the ranges cannot overlap, and call the runtime (`Ops.MemoryFill`, `Ops.MemoryCopy`) otherwise.

**Multi-byte loads and stores.** C commonly reads big-endian or unaligned integers with expressions like
`p[0] << 24 | p[1] << 16 | p[2] << 8 | p[3]`. LLVM keeps this pattern in IR and combines it in its backends into a
single load plus byte-swap. Because the .NET JIT compiles the IR as given, `BytesAsNumbers` performs this combining
before function lowering: adjacent byte loads within one basic block with no intervening writes, ordered monotonically
with the shifted bits (ascending or descending), become a single load (plus `bswap` when reversed). Partial matches
(such as two flag bytes combined with a byte from elsewhere) remain joined by `|`. Byte-by-byte stores are combined the
same way, including when LLVM vectorized the shifts (`trunc <4 x i32> (lshr (splat x), <24, 16, 8, 0>)`). Volatile and
atomic accesses are left unchanged. SQLite reads page numbers this way in roughly 200 places.

A 16- or 32-bit integer widened to a larger type is byte-swapped at full width and right-shifted into place
(`rev; lsr`), because for `bswap.i16` the JIT emits `rev16` and truncates the result twice.

**Volatile accesses at unaligned addresses.** Some C code casts any pointer to `volatile uint64_t *` and dereferences
it, as LZO does to copy 8 bytes at a time. This is undefined in C, and the IR claims that the address is aligned, but
native code works because it uses an ordinary `ldr` or `str`. For a `volatile.` access to an integer or pointer, the
.NET JIT emits `ldapr` or `stlr` on Arm64, which fault on unaligned addresses (`DataMisalignedException`). Volatile
accesses of more than one byte therefore have the prefix `unaligned. 1`, with which the JIT emits `ldr` or `str` and a
barrier (`dmb`). On x64, the prefix changes nothing. Floating-point accesses need it too: without it, optimized code has
`ldr` and `str`, but tier-0 code has `ldapr` or `stlr`.

On an Apple M4, the second instruction makes no measurable difference: with the prefix on every volatile access, Lua
took 1.003 of its previous time and Mbed TLS 1.005, and the position of the code in memory changes as much. Other Arm64
processors have not been measured. Checking the address at run time and choosing between the two was slower: LZO
decompresses in 0.84 of that time. Integers and pointers keep `ldapr` and `stlr` in atomic accesses, which must be
aligned, and in programs for Rulidot's host, where all volatile accesses are.

**Volatile accesses of other sizes.** Numbers that are not 1, 2, 4, or 8 bytes wide, such as `__int128` and `long
double`, are loaded and stored by helpers that access one part after the other, so such an access is not atomic. A read
barrier follows the load and a write barrier precedes the store, which gives them the order of a `volatile.` access.
Without the read barrier, the JIT, which inlines the helper, can move the load out of a loop that waits for the value to
change.

**Volatile loads whose value is not used.** The JIT drops such a load if the method has already accessed memory through
the same pointer, also at a nearby offset (`device->control = 1; device->status;`). This matters only for memory that
does something when it is read, such as the registers of a device.

**Stores of values computed from the flags.** .NET 10's JIT for Arm64 pairs two stores to adjacent addresses into one
`stp` by moving the computation of the second value ahead of the first store. If that computation reads the processor's
flags, it is moved without the instruction that sets them, and a wrong value is stored
([dotnet/runtime#135521](https://github.com/dotnet/runtime/issues/135521), fixed in .NET 11). C code such as
`p[0] = r; p[1] = a == b && c < d;` triggers it, as do `a % 2` and `(a & 6) == 6`. `ILBuilder.MayReadFlags` detects such
values from the CIL just emitted, and `KeepFromStoreBefore` evaluates them into a local before the store. The local is
read twice (`local & local`), because the JIT substitutes a value back into the store if the local has a single use.
Integers are treated the same way before they are converted to floating point or put into a vector; other floating-point
and vector values get a `volatile.` store instead.

The JIT also substitutes across methods it inlines, so an argument may be the caller's comparison, and a call's result the
callee's. `ComparedValues` therefore finds, over the whole program, the arguments and results that may be built from a
comparison, a remainder, a select, or anything else that may use the flags (`IsComparison`), and stores of these are
treated alike. So are comparisons of an argument or a result with a constant: if the other method computes it as a sum or
as `a & ~b`, Arm64 sets the flags in that computation, and `x == 0` only reads them. Comparisons of two arguments or
results are as well, since the other method may pass a constant.

The compiler does all this for every host and version of .NET, because the same assembly runs on all of them. .NET 10 then
emits two `str` in place of the wrong `stp`, as .NET 11 does without this. On emulated Arm64, SQLite, Lua, and QuickJS run
0 to 0.6% more instructions.

**Narrow loads taken as a `float`.** In optimized code, the JIT of .NET 10 and 11 merges
`BitConverter.Int32BitsToSingle` with the load of its operand without comparing their sizes
([dotnet/runtime#133580](https://github.com/dotnet/runtime/issues/133580), fixed for .NET 12). An 8- or 16-bit integer
in memory whose value becomes the bits of a `float` is then loaded as 4 bytes, and the bytes behind it end up in the
upper bits. The compiler cannot tell where this may happen, because the JIT also narrows the load of `x & 0xffff`, and
finds a load through locals, inlined calls, and operations that cancel each other out. `Ops.Int32BitsToSingle` therefore
always goes through the first element of a vector, whose load the JIT does size correctly. For a value in a register,
that is the same instruction on x64 (`vmovd`), and `dup` instead of `fmov` on Arm64. A 32-bit integer in memory takes
one instruction more than a load of the `float` itself. When .NET 12 is the oldest supported version,
`BitConverter.Int32BitsToSingle` can be used again. Conversions of 64 bits are not affected: the JIT does not merge
across the widening to 64 bits.

**Short comparisons.** Calls to `memcmp` or `bcmp` with a constant length are lowered to inline integer comparisons
(`ShortComparisons`), matching what LLVM backends do after the last IR pass. For equality-only checks, up to 32 bytes
are compared 8 bytes at a time, overlapping the final chunk if needed (e.g., 7 bytes as two 4-byte loads):
`(a ^ b) | (c ^ d)` tests zero with no branches beyond the caller's own. Ordering comparisons handle up to 8 bytes as a
single big-endian integer. Longer comparisons call the runtime
([musl for Linux on AArch64](linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)). String literal bytes are inlined as
constants. Functions are recognized by implementation (`rilica.memory.compare` or a wrapper that only forwards its three
arguments to it), so a program's own `memcmp` stays a regular call.

Together, both passes reduce Arm64 JIT instruction counts by 1.3% on SQLite and 6% on libsodium's SHA-512 (which reads
its message as 64-bit big-endian integers).

**Pre-touching the first byte of large blocks.** .NET validates the destination address before calling into the C
library by reading its first byte — for clears over 1,024 bytes and copies over 2,048 bytes on x64. As a result, a page
first touched by a block operation is read before it is written. This is the common case in a kernel, where the
allocator hands out untouched pages and a reclaiming host (such as Rulidot's) returns freed pages to that state. Linux
maps a read of an untouched page to the shared zero page and allocates a private page only on the write, causing two
page faults instead of one. In huge-page-backed memory (such as Rulidot's), Linux maps the shared huge zero page, and
the write splits it into 512 small pages (Linux 6.6), faulting each individually on write — whereas writing first
allocates a single huge page. Writing the first byte beforehand (for blocks over 512 bytes: the fill byte or first
source byte, omitted for `memmove` when destination starts inside source) makes the first access a write. Fills with a
computed value are left alone because the JIT emits a write-only loop. Kernel gains are reported under
[Speed](../kernel.md#speed) in kernel.md.

### Displacements and masked pointers

**Displacement factoring.** Constant `getelementptr` offsets (such as struct fields) are split out from the base pointer
(`FunctionCompiler.PlanAddresses`), which is masked before adding the displacement:

```text
p->second                     ldarg p; ldloc mask; and; conv.u; ldloc memory; add;  ldc.i4 8; add;  ldind.i8
```

The masked base of `p` is then identical across all fields of `*p`, computed once (the JIT CSEs some cases and the
compiler caches the rest: "Caching masked pointer offsets"), and the displacement folds into the memory-access
instruction. Previously, each field masked `(p + 8) & mask` independently, costing 11% across twelve kernel paths. An
indexed-plus-constant address (`&a[i].field`) used only by memory accesses omits the constant from the base and adds it
at each access. Frame variables sit at constant offsets from the frame address, which is masked once on function entry.

`(p + 8) & mask` and `(p & mask) + 8` differ only when the sum wraps past the memory span: the former wrapped into low
memory, whereas the latter faults in the guard. Displacements are therefore factored out only when below the unmapped
low-memory region (`CompilerOptions.UnusedLowMemory`, `--unused-low-memory`) — by default the lowest address assigned by
the linker, capped at 64 KiB (matching Rulidot's kernel compiler). Negative displacements (e.g., from a field back to
its enclosing struct) and larger ones are still added before masking. Setting 0 disables displacement factoring.

**Caching masked pointer offsets.** `p & mask` is identical for every access through `p`, and functions reuse the same
pointers repeatedly: in a kernel, two out of three masked accesses re-mask a pointer already masked earlier in the same
function, and the JIT misses some in long methods. Any pointer used by two or more loads or stores (an argument or
computed value; constant addresses and frame variables need no mask) receives a local for its masked offset
(`FunctionCompiler.PlanKeptOffsets`): masking accesses write the local, and any access reached with the local written
along all paths reads it instead.

```text
p->first = p->second          ldarg p; ldloc mask; and; conv.u; stloc k;  ldloc k; ldloc memory; add;
                              ldloc k; ldloc memory; add;  ldc.i4 8; add;  ldind.i8;  stind.i8
```

- **Availability analysis.** Standard available-expressions dataflow determines which accesses read the local: a block's
  entry set is the intersection of its predecessors' exit sets (empty at the entry block), and its exit set adds
  pointers masked by its own loads and stores. A pointer defined in a block is killed at block entry (in a loop, the
  local holds the previous iteration's offset). A local is allocated only if at least one access reads it.
- **Kept across calls.** The JIT keeps the local in a callee-saved register or stack slot. Dropping cached offsets at
  calls increased kernel instruction counts by 0.2%.
- **Masking only.** Truncating or zero-extending a 32-bit offset is a register move handled during CPU register renaming
  at zero latency. Caching truncated/widened offsets on a ≤4 GiB kernel ran 1.6% fewer instructions in the same cycles
  while increasing local counts (612 methods exceeded 32 locals — blocking JIT inlining — versus 293). Those offsets are
  therefore recomputed per access.
- **Written by loads and stores only.** Block copies/fills and atomic operations read cached offsets but never write
  them: they are rare and each would require the same soundness checks below.
- **Soundness checks.** Reading an unwritten local would yield an unchecked offset, so emission verifies the plan rather
  than trusting it blindly. An access writes the local only in straight-line code (`ILBuilder.IsStraight`: no prior jump
  skips over it or leaves the block; the second condition of a short-circuit branch is excluded — see
  [A branch on two conditions](compiler-codegen.md#a-branch-on-two-conditions)). Every planned write must execute before
  block exit, or the compiler aborts with an internal error. Methods with cached offsets enable `InitLocals` (unlike
  other methods, where every local is written before read) so any path the JIT cannot prove initialized defaults to
  offset 0 inside linear memory. The JIT omits zeroing for locals it sees written first, adding zero instructions on a
  kernel.

For a masking kernel, offset caching reduces instruction counts by 0.8% and cycles by 0.5–1.2% across its twelve
benchmark paths — at the limit of cycle measurement resolution ([Counted](../kernel.md#counted)).

## Addresses of the host

With `--address-model host`, program pointers are native process addresses, just as in a native library: .NET passes
pointers to its own buffers without copying, and reads returned data in place.

| | `isolated` (default) | `host` |
|---|---|---|
| Pointer | Offset into the program's `LinearMemory` | Process address; null is 0 in both |
| Memory access | `Memory + (pointer & MemoryMask) + displacement` | `pointer + displacement` |
| Global variable address | Constant | `State.Memory` (data base) + constant |
| Program data | Copied into host-supplied memory | Allocated on first export call (or `Module.Initialize()`), page-aligned (or aligned to the most aligned variable), for process lifetime |
| Stack | In linear memory, before the data | Calling thread's stack |
| Function pointer | Index in the function table | Address of its [entry in the table](#pointers-to-functions) |
| 32-bit pointers | Yes | No (link error) |
| Export pointer types | `long` or `int` | `void*` |
| Concurrent calls to exports | Not synchronized (host's responsibility) | Concurrent, like a native library (including its C library) |

**Trade-offs.** Memory isolation is lost: an invalid pointer accesses arbitrary process memory and can corrupt the
process, as in a native library, whereas `isolated` faults or stays inside linear memory. Also unavailable are memory
snapshots (the image contains process-specific addresses), maximum memory limits, and `memory.size` / `memory.grow`
(`llvm.wasm.memory.*`, rejected at compile time because there is no linear memory). A null dereference throws
`NullReferenceException`, like regular .NET code. A stack overflow terminates the process, like regular .NET code
(in `isolated` mode it overflows into data).

**Incompatible options** are rejected by the linker or compiler rather than ignored: linker scripts (`--script`), which
assign fixed addresses; `--max-memory`, `--unused-low-memory`, and `rilica ld --shared-memory`, which configure linear
memory; `--stack-size`, since there is no separate program stack; `--host rulidot`, where the host supplies linear
memory; and `wasm32` modules.

**Initialization.** `Module.Initialize()` allocates the data image (`Ops.CreateImage`), copies the image into it, and
adds the base address to every relocated word recorded by the linker (stored in the assembly as 64-bit offsets; see
"Relocations" under [The linker](ir-and-linker.md#the-linker-rilicalinker)). Calling `Initialize()` again is a no-op,
and concurrent callers block until the single initialization completes: the work runs in the static constructor of a
dedicated `Start` class without `beforefieldinit`, so the CLR runs it exactly once on demand and synchronizes waiting
threads. `Module.Base` holds the data address (null beforehand). With instance state, each `Initialize()` allocates its
own data image in `State.Memory`, and `Attach(State)` creates an instance sharing another's data.

**Automatic initialization on first export call.** Host-addressed programs need no host-provided memory, so `Exports`
has a matching static constructor that calls `Module.Initialize()`: the runtime runs it before the first export call
and blocks concurrent callers until it completes. Programs with a C library also require runtime startup to service
system calls. `rilica compile --start TYPE,ASSEMBLY` (`CompilerOptions.Start`) names a type with:

```csharp
public static unsafe void Start(void* data, long size, delegate*<void*, void> initialize)
```

which the initializer invokes with the data address, data size, and `_initialize` (`crt1-reactor.o`), which the type
calls once ready. `_initialize` is exported internally for this and is not a public method. The assembly references the
type directly by name and signature (just like bound imports), avoiding reflection and remaining Native AOT compatible.
Exceptions from `Start` or constructors surface as `TypeInitializationException` on all subsequent calls, per standard
.NET rules. `Rilica.LinuxSyscalls.LibraryStart` provides this for musl libraries
([The host of Linux system calls](linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)). `--start`
applies only to the `host` model with static state: linear-memory programs receive memory from their host, and
instance-state programs have multiple host-managed instances. With `--reference`, the compiler verifies that the type
defines the method.

**Thread stack.** Function local variables reside in the method's frame on the calling .NET thread's stack
([The stack](#the-stack)), with no separate program stack. Call depth is bounded by the thread stack size, shared with
.NET caller and JIT frames: 8 MB on Linux and 1.5 MB on Windows and macOS unless overridden
(`new Thread(start, maxStackSize)` or `System.Threading.DefaultStackSize` in `runtimeconfig.json` from .NET 10).
Exceeding it terminates the process with an uncatchable "Stack overflow". Exceptions unwinding through program functions
release their frames like any .NET method.

**Concurrency.** Multiple threads execute the program concurrently, just like a native library: only stack frames are
per-thread, and exports directly call program methods (inlined by the JIT when small). Atomic operations and fences
compile as real atomics and fences (as with `--atomics`), so thread-safe libraries work directly. Unsynchronized shared
globals remain the caller's responsibility, as in C.

**C library thread integration.** musl's per-thread state (`errno`, thread ID, locale, TLS key values) sits behind a
single thread pointer (a register on native hardware). Here it is musl's variable `__rilica_thread_pointer`, recognized
by name by the compiler: loads and stores map to a `[ThreadStatic]` field on `State`, initially null on new threads.
musl checks it when needed and initializes the thread on first use just as `pthread_create` would
([musl for Linux on AArch64](linux-syscalls.md#musl-for-linux-on-aarch64-engmusl)); functions that do not need it (like
`strlen`) incur no extra cost. musl's locks are real locks, so `malloc`, `FILE`, `pthread_mutex_lock`, and
`pthread_once` provide full POSIX thread safety, and thread-safe libraries (SQLite in its default configuration,
per-thread zlib streams) work directly from .NET threads. On a 2.1 GHz Xeon, an export call takes 0.4–2 ns (same as
without a C library), an uncontended mutex lock/unlock takes 16 ns (native musl: 16 ns), and `malloc`/`free` takes
180–200 ns (native musl: 200 ns). musl's `malloc` uses a single global lock and slows down under contention; a library
can use .NET's allocator instead ([A `malloc` that is .NET's](linux-syscalls.md#a-malloc-that-is-nets)).

Caller-owned threads do not notify the library when they exit. musl's per-thread memory is reclaimed after thread exit
([Threads](linux-syscalls.md#threads)), but `pthread_key_create` destructors are not called and any mutex still held
stays locked.

**Thread-local variables** (`_Thread_local`, `__thread`) give each thread its own initialized copy on first access, as
natively. No C library is required, and musl's TLS mechanism (`__tls_get_addr`, the block behind the thread pointer) is
not used. The linker packs thread-local variables contiguously with zero-initialized ones at the end
(`LinkedProgram.ThreadLocals`), forming a template relocated with the rest of the data before code runs. `State` has a
`[ThreadStatic]` field pointing to the thread's copy, and each variable's address is that pointer plus its offset.
`State.GetThreadLocals` (JIT-inlined) reads the field and, if null, calls a non-inlined helper (`Ops.CreateThreadLocals`)
to allocate the copy aligned to the largest variable alignment.

Each function fetches the thread-local base at most once per call (a single thread executes a call from start to finish),
placed before the first use and outside loops — in the last dominator block of all uses that has no back-edge. Thus
loops do not re-fetch on each iteration (which the JIT would not hoist), and functions that only record errors in TLS
pay nothing on the error-free path. On Linux, fetching invokes a runtime helper (as in a native shared library): an
export incrementing a TLS variable takes 1.6 ns, versus 3.7 ns for a native library over P/Invoke.

- A TLS variable's address belongs to the thread that took it; other threads may dereference it while that thread is
  alive. Exported TLS variables expose a method returning the calling thread's address.
- Initializers cannot contain TLS addresses (as in C); this is a link error.
- **After an `await`**, execution may resume on a different thread, so per-thread library state from before the `await`
  (last error, scratch buffer) is absent — the same as with a native library.
- Copies are freed after the thread exits (`ThreadMemory`), once the GC collects the thread's statics. Memory pressure
  is reported to the GC so programs spawning many threads do not retain dead copies indefinitely. No exit callbacks run:
  libraries that rely on `pthread_key_create` destructors to free per-thread state (such as mimalloc's heap) retain the
  block unless the thread calls the library's cleanup function (`mi_thread_done`).
- Linear-memory programs and instance-state programs have a single copy of each TLS variable in data like any global,
  since one thread runs an instance at a time. [A hosted program](compiler-packaging.md#a-program-that-an-application-runs)
  is distinct: its state is a per-thread object.

**Collectible `AssemblyLoadContext` caveat.** Under .NET 11.0.0 and 10.0.0–10.0.15, a thread can lose both
`[ThreadStatic]` fields in a collectible `AssemblyLoadContext`, making it appear new to the library (`errno` resets to 0
and TLS variables revert to their initial values). This is a runtime bug affecting any `[ThreadStatic]` field; use
.NET 11.0.1+, 10.0.16+, or later. It occurs when a thread uses an assembly in a collectible context that is then
unloaded; when that thread exits, the next GC can reclaim the slot held by another thread in a subsequently loaded
assembly. Programs with `main` fail with the wrong-thread exception (which is how Rilica's tests encountered it).
Standard, non-collectible assembly loads are unaffected.

**Programs with `main`** start single-threaded on the thread calling `Run`: musl skips locks until a second thread is
created, as natively. Any other caller thread invoking a function that requires musl receives an exception.

**Program-started threads** (`pthread_create`, `thrd_create`) work in both executables and libraries; see
[Threads that the program starts](#threads-that-the-program-starts).

**Serialized execution for shared register globals.** A program with a register global stored in a static field (such as
LLVM's WebAssembly output, which keeps a stack pointer global and places the stack in program data) allows only one
thread at a time. Its exports acquire `ProgramLock` before calling the program method and release it in a `finally`,
serializing concurrent calls. The lock is re-entrant, allowing host callbacks invoked by the program to call back into
exports. (Two libraries calling each other on separate threads can deadlock like any two locks, as can a thread holding
a program mutex outside the library while another waits for it inside.) Partial state left when an exception unwinds
persists, as after `longjmp` in C — the library must tolerate this. The lock adds about 20 ns per call. Under the lock,
atomic operations compile as plain accesses unless `--atomics` is specified. Instance-state programs have neither a lock
nor per-thread thread pointers; the host ensures single-threaded access per instance.

**Code generation.** A layout address as a value is `dataBase + constant` (one addition), with `dataBase` loaded once
per function that needs it. Constant offsets of any size or sign fold into the memory access rather than the pointer,
since nothing is masked between them. Vector constants containing addresses add `dataBase` to the address lanes.
Constants that subtract an address (`constant - dataBase`) are also supported: clang turns `p - table - 4` into
`-4 - table`, and loop trip counts between symbols `first` and `last` into `~first`. Both forms may be truncated
(e.g., `(char)-table` for byte indices) or bitcast to floating-point (e.g., tagged values in a scripting language).
(The data image itself cannot hold subtracted or truncated addresses, since relocations only add the base to full words.)
Other constant address expressions — such as `(uintptr_t)f ^ key`, including inside constant structs, arrays, or
vectors — are computed by instructions emitted before use (`ConstantsOfAddresses.cs`); in global initializers they are
reported as unsupported. Block copies and fills (`Ops.CopyBlock`, `Ops.FillBlock`) are not capped at the 4 GiB guard
limit.

**Exports** without [the types of a C header](typed-exports.md) use `void*` for pointer types in the IR and for
variadic argument list addresses. Small structs lowered by clang to integers per the ABI (e.g., on AArch64 a
two-pointer struct becomes two `long`s) remain integers in exports. A `bool` result (`i1` in the IR) is 0 or 1, and
the upper bits of other results that are smaller than 32 bits are undefined. Internal program methods and bound host
imports use integers in both models. Function pointers are also `void*`, but point to table entries rather than code;
callers obtain them through [`Callbacks`](#callbacks) or [`FunctionPointers`](#pointers-to-exported-functions).

## Pointers to functions

In a linear-memory program, a function pointer is a table index: each indirect call loads the table address, multiplies
the index by entry size, and bounds-checks against table size before reading the entry. In a host-addressed program, the
pointer is the address of the table entry itself, so the call reads only the entry (its type ID and method pointer).
This saves 7 Arm64 instructions and one register per call; Little CMS, which makes two or three small indirect calls per
pixel, executes 0.92–0.96× as many instructions.

- **Table placement.** The table sits immediately before program data in the same allocation and grows downward: entry
  *n* is 16(*n* + 1) bytes before the data (`LinkedProgram.PointerToEntry`, `FunctionTable`). The linker therefore knows
  every entry's offset regardless of how many callback slots the compiler reserves after the program's own functions,
  function pointers in data relocate like any other address, and the distance between a function and a variable is a
  constant offset.
- **Pointer tagging.** Entries are 16-byte aligned, leaving the low 4 bits zero — available for tagging, like the low 2
  bits of native AArch64 code pointers. Table indices had no free bits.
- **Invalid pointers.** Non-function pointers are dereferenced like any invalid host pointer. Null throws
  `NullReferenceException`; unmapped addresses crash the process. Empty or wrong-type entries trap, as do data or raw
  code pointers (e.g., C# `&Method` not registered through `Callbacks`), unless the expected type ID happens to sit 8
  bytes after the pointer, in which case the call jumps to whatever word is stored there. To avoid accidental matches
  (such as a struct of a pointer and a small count), type IDs are odd multiples of 4,096 starting at 3,149,824
  (`ModuleCompiler.TypeId`) — neither small integers nor round sizes — which Arm64 compares in one instruction.
  Signature-agnostic calls ([whatever the function's type is](#threads-that-the-program-starts)) first check that the
  pointer lies inside the table.
- **The state is pushed after the lookup.** With [instance state](compiler-packaging.md#the-state), the last argument
  of every call is an object. The lookup branches, and the JIT spills whatever is on the evaluation stack at a branch
  into temporaries. On method entry it zeroes the temporaries that hold object references and that it does not track:
  the whole stack range from the first to the last, on every call. It tracks no locals in a method that is too large
  for it to optimize, and only the 1,024 most used in any other, so small methods never paid for this. With the state
  pushed before the lookup, FFmpeg's `ff_h264_filter_mb_fast`, which has 22 indirect calls after inlining, zeroed 14
  KiB per macroblock, 12% of the H.264 decoder's time (Native AOT with `--whole-functions`; 5 KiB without). The
  conformance tests check that no compiled method has an object on the stack at a branch (`MethodCode.ObjectsAtJumps`).
- **WebAssembly objects.** `call_indirect` takes a 32-bit operand regardless of address width, so clang truncates the
  pointer beforehand. `Ops.PointerOfLowerHalf` reconstructs the full pointer from the table's address range, since all
  entries span less than 4 GiB.

## Threads that the program starts

Threads created by C code are real .NET threads (`System.Threading.Thread`) that execute program methods directly, just
like caller threads. There is no bridging layer: a musl mutex is a word in memory backed by a host futex regardless of
which threads contend for it. This requires the `host` address model. A linear-memory program shares a single stack
pointer and TLS block, so `pthread_create` returns `EAGAIN` and the compiler
[warns of the call](compiler-packaging.md#calls-that-cannot-work).
[A hosted program](linux-syscalls.md#a-program-inside-of-an-application) also supports threads, with its own shutdown
handling.

**Starting a thread.** `pthread_create` uses musl's implementation except for the kernel call
(`eng/musl/src/thread/pthread_create.c`): it allocates musl's thread structure, adds the thread to musl's list, and
requests a new thread from the host via a synthetic syscall number (`RILICA_START_THREAD`). Two compiler-recognized
intrinsics support this in musl:

- `rilica.method.address` takes a function name and returns its managed method pointer (`ldftn`) so the host can invoke
  it directly. A C function pointer is a table entry address or index, which means nothing to the host. When execution is
  serialized to one thread, this returns 0, signaling `pthread_create` that threads are unsupported.
- `rilica.call.by.registers` invokes a function pointer with trailing arguments regardless of signature mismatch. C
  programs routinely start threads with void-returning or zero-argument functions via casts or missing prototypes (libuv
  does this for all of its threads), and register value-returning functions as cleanup handlers or TLS key destructors
  (`pthread_cleanup_push` with `pthread_mutex_unlock`); ordinary mismatched indirect calls [trap](#calls). Mirroring a
  hardware ABI where arguments sit in separate integer and floating-point register banks and the callee reads only its
  own parameters, this passes integer and floating-point arguments independently, supplies zero for missing arguments,
  and returns a result only if the caller expects one. The compiler generates a dispatcher method per call signature
  with cases for each signature in the function table (`ModuleCompiler.ByRegisters.cs`); functions with more than eight
  parameters of one kind or a 128-bit parameter still trap. Ordinary indirect calls do not use this: enabling it
  globally slowed `qsort` by 10–20% because a non-throwing mismatch path forces the JIT to preserve registers.

The host's side is described under [Threads](linux-syscalls.md#threads): stack sizes, how threads and programs end,
cancellation, and scheduling.

## Callbacks

C libraries accept caller function pointers such as `qsort`'s comparator or `sqlite3_exec`'s row callback. With the
library's headers, each of these types is [a structure that C# makes of a method](typed-exports.md#types-of-functions)
(`new(&Compare)`). Without them, and for callbacks that have to be freed, managed methods are converted through the
assembly's generated `Callbacks` class:

```csharp
static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
static readonly unsafe void* s_compare = Library.Callbacks.Create(&Compare);    // int (*)(const void *, const void *)

fixed (int* p = values)
{
    Library.Exports.sort(p, values.Length, s_compare);
}
```

**Typed `Create` overloads.** `Callbacks` exposes one `Create` overload per function signature called indirectly in the
program, accepting a matching function pointer (`delegate*<void*, void*, int>`), so the C# compiler catches signature
mismatches statically. Signatures never called indirectly have no overload. Parameter and return types match exports
(`void*` for every pointer regardless of pointee type; C# overload resolution requires an exact match) and are derived
from IR call sites rather than C headers: a function that merely stores a callback is covered by the call site
elsewhere, and variadic callbacks are omitted. Passing a callback created for one signature into a call expecting
another (via a C function-pointer cast) traps at the call site, just like a program function.

- **Function-table dispatch.** Callbacks occupy slots in the function table after the program's own functions. `Create`
  writes the method pointer and type ID into a slot, and indirect calls invoke callbacks identically to program
  functions — with zero extra overhead and the same runtime type check.
- **Fixed slot pool.** Slot count is configured at compile time (`rilica compile --callback-slots`,
  `CompilerOptions.CallbackSlots`), defaulting to 256 in the `host` model (4 KiB). The table never grows so existing
  pointers remain valid. Calling `Create` with no free slots throws `InvalidOperationException`. Each `Create` consumes
  a slot even for an already-registered method: static methods are normally registered once into a static field, so slot
  usage matches the number of callback methods in source. `Free` supports temporary callbacks. Freed slots are reused
  oldest-first only after all never-used slots have been consumed; until reused, calling a freed pointer traps. Ensuring
  the library no longer holds a freed pointer is the caller's responsibility, as with a native library. Both `Create`
  and `Free` are thread-safe.
- **Per-call state.** Stateful callbacks use the `void*` context parameter that C APIs provide. Delegates and lambdas
  cannot be converted to function pointers; wrap managed objects in a `GCHandle`, as with P/Invoke:

  ```csharp
  static unsafe int Row(void* user, int columns, void* values, void* names)     // for sqlite3_exec
  {
      var rows = (List<string?>)GCHandle.FromIntPtr((nint)user).Target!;
      rows.Add(Marshal.PtrToStringUTF8(*(nint*)values));
      return 0;
  }
  ```

- **Sub-32-bit integer parameters.** Values narrower than 32 bits arrive as `int` with unspecified upper bits. The
  AArch64 calling convention leaves sign/zero extension of `char` and `short` to the callee, so managed callbacks must
  cast explicitly (`(sbyte)value`, `(ushort)value`). (On WebAssembly, the caller extends.) A `_Bool` is always 0 or 1,
  because the compiler converts it in calls through pointers. The methods of typed callbacks take the small types
  themselves.
- **Exceptions.** Managed exceptions unwind cleanly through intervening C functions back to the caller without crashing
  the process, because those C functions are regular .NET methods. However, no cleanup runs along the way — not even C++
  destructors — leaving resources unreleased as after `longjmp` (held mutexes, allocated memory, or unfinalized SQLite
  statements that prevent closing the database). Callbacks that may fail should catch exceptions, store them via `user`,
  and instruct the library to stop when supported.
- **Re-entrancy.** A callback may call exports on the thread it runs on.
- **`void*` vs `int64` signatures.** Managed callbacks declare `void*` where internal `calli` signatures use `int64`.
  ECMA-335 requires matching signatures, but every 64-bit calling convention passes `void*` and `int64` identically (same
  registers and stack slots, no extension). Both the JIT and Native AOT compile the call as an ordinary function-pointer
  call (verified on both with up to 13 mixed-type arguments and pointer return values).
- **Linear-memory and instance-state programs.** Linear-memory programs include `Callbacks` when `--callback-slots` is
  specified; pointer parameters use `long` (or `int` for 32-bit pointers) as offsets into linear memory, and `Create` is
  called after `Module.Initialize`. With instance state, `Create` and `Free` take `State` as their final argument,
  callbacks belong to that instance, and the callback method receives `State` as its final argument (like every program
  function). Rulidot's host does not support callbacks because it owns its assemblies' function tables.

Calling a .NET method from C costs the same as an indirect function-pointer call in C#: 1.7–2.0 ns on a 2.1 GHz Xeon,
compared to 8.2 ns for native C calling an `UnmanagedCallersOnly` method under the JIT and 3.9 ns under Native AOT.
`Create` and `Free` take 40 ns combined.

## Pointers to exported functions

C libraries often accept pointers to their own functions, such as passing `sqlite3_free` to `sqlite3_bind_text`. The
generated `FunctionPointers` class exposes a method for each exported function that returns its pointer:

```csharp
Sqlite.Exports.sqlite3_bind_text(statement, 1, text, length, Sqlite.FunctionPointers.sqlite3_free());
```

With the types of the headers, the argument is `new(Sqlite.FunctionPointers.sqlite3_free())`.

- **Pointer identity.** Returns the same pointer that C code obtains when taking the function's address (pointer
  equality holds), dispatching directly to the internal function rather than the export wrapper.
  `Callbacks.Create(&Exports.sqlite3_free)` also works, but produces a distinct pointer each time and consumes a
  callback slot.
- **Lazy slot initialization.** Exported functions whose address C code never takes get reserved table slots between the
  program's own functions and callbacks. Each slot's address is fixed from the start, and its entry is populated on first
  request. Unrequested functions are therefore not rooted by the table during trimming and add no startup cost. Nothing
  needs to be freed.
- **Signature filter.** Only functions whose signature is called indirectly somewhere in the program appear in
  `FunctionPointers`, as with `Create`; any other would trap on call.
- **Program-scoped.** Pointers are valid only in their own program; another library has its own table with different
  type IDs. To pass a function to another library, register its export as a callback:
  `Other.Callbacks.Create(&Sqlite.Exports.sqlite3_free)`.
- **Linear-memory and instance-state programs.** In `isolated` mode, `FunctionPointers` is generated when
  `--callback-slots` is enabled and returns `long` or `int`. With instance state, methods take `State` and return an
  instance-specific pointer.

## The width of a pointer

Every program targets either 64-bit or 32-bit pointers, determined by its modules' data layout
(`LinkedProgram.PointerBits`). The linker rejects modules with conflicting pointer widths because struct layouts depend
on pointer size.

| | `wasm64` | `wasm32` |
|---|---|---|
| Pointer, stack pointer, frame address | `int64` | `int32` |
| Memory access | `Memory + (pointer & MemoryMask) + displacement` | `Memory + (native uint)pointer + displacement` |
| Host-memory isolation | Address mask + virtual reservation | Virtual reservation alone |
| Typical use | Kernels (64-bit address space) | Most other programs (4 GiB suffices) |

An unsigned 32-bit pointer is always below 4 GiB, and guarded memory reserves at least 4 GiB plus a 4 GiB guard region
regardless of actual size (`LinearMemory.TryAllocateGuarded`). No masking is required — saving one operation on every
non-constant memory access — and pointers in data are half as large. The displacement is added after zero-extending for
the same reason it is added after masking ([Displacements and masked pointers](#displacements-and-masked-pointers)):
overflow lands in the guard region rather than wrapping to address 0.

All pointer arithmetic uses the target pointer width (`ModuleCompiler.PointerType`): `getelementptr` offsets regardless
of index width, stack frames, dynamic allocas, and variadic argument addresses. Function table indices are widened when
looking up indirect calls.

Assemblies for Rulidot's host require 64-bit pointers: the assembly descriptor models a 64-bit memory, matching
Rulidot's kernels.

**64-bit pointers with a 4 GiB memory limit** also need no mask. The maximum memory is set at link time
(`--max-memory`, forwarded by `rilica compile --max-memory`; `LinkedProgram.MaxMemory`). A guarded memory capped at
4 GiB reserves 4 GiB, so its mask is simply the low 32 bits, and code truncates the pointer instead
(`ModuleCompiler.CutsAddresses`):

```text
p->second                     ldarg p; conv.u4; conv.u; ldloc memory; add;  ldc.i4 8; add;  ldind.i8
```

This produces the same address while eliminating the mask altogether: it is not loaded on function entry, occupies no
register across calls, and replaces `and` with a 32-bit register move that the JIT often folds into the preceding
instruction. A kernel compiled this way executes 3.9% fewer instructions across its twelve benchmark paths and produces
7% smaller CIL ([Counted](../kernel.md#counted)). Pointers remain 64-bit in data and registers; only pointer
dereferencing changes.

The trade-off is the memory ceiling. On a memory larger than 4 GiB, truncation would silently strip high bits and alias
addresses inside the reservation without faulting. Therefore the limit is enforced whenever memory is attached, not just
when configured: `Module.Initialize` and `Attach` reject any memory that exceeds or can grow beyond 4 GiB
(`Ops.CheckMemoryReach`, checking `LinearMemory.Capacity`); Rulidot assemblies record the maximum in their descriptor
so the host refuses to create an oversized machine, and `SetMemory` throws for an oversized memory regardless. Limits
above 4 GiB (or none) have no effect: a kernel's default link sets 1 TiB, so kernels mask unless built for 4 GiB or
less.

## The stack

Address-taken local variables (`alloca`) live in a frame on the program's stack in linear memory, at `__stack_pointer`
(the register global) minus the frame size. The frame also reserves one shared outgoing-argument area for all calls in
the function:

- **Variadic calls.** The caller stores variadic arguments sequentially, each aligned to its type, and passes the
  address of the first as an extra argument; `va_start` records that address. This matches LLVM's WebAssembly backend,
  which clang's lowered `va_arg` code expects. With no variadic arguments, the caller passes null (readable in linear
  memory). In the `host` model, at least 64 readable bytes are always provided, as
  [for AArch64](#aggregates-and-the-calling-convention-of-aarch64).
- **Structures by value.** The caller passes the address of a copy.

A leaf function (one that makes no calls) does not adjust `__stack_pointer`. A function whose frame requires alignment
greater than 16 bytes, or that allocates a dynamic-size local, saves the entry stack pointer to restore on exit.

**Restoring the stack on exceptions.** An exception leaving the program (a trap, or a host exception unwinding through
it) bypasses the epilogues that restore `__stack_pointer`. Exports therefore save `__stack_pointer` before the call and
restore it in a `finally` (`ModuleCompiler.BeginGuard`), so a host that catches the exception and calls the program
again finds the stack intact; without this, every such exception would leak stack space until underflow. On a normal
return, any stack-pointer change is preserved so hosts can allocate argument space on the program's stack
(`stackAlloc`). Exports of leaf functions omit the guard (since they never move `__stack_pointer`), letting the JIT
inline them; guarded exports add up to 1 ns.

`__builtin_frame_address(0)` returns `__stack_pointer`, which programs compare against local or other frame addresses
to bound recursion before overflowing the stack. In the `host` model it returns the address of a zero-initialized local,
terminating frame-chain walks cleanly. Caller frames and return addresses are unavailable and return null.

**Host-addressed stack frames** (`FunctionCompiler.Frame.cs`) live on the calling thread's stack, with no stack pointer.
Each frame is a single method local of a size-only value type (`Frame48`), and addresses inside it are `ldloca` +
`conv.u` + constant, which the JIT folds into a single memory operand (on Arm64 not with a variable index, so [loops
compute the address of an array beforehand](compiler-codegen.md#in-loops)). The local is left uninitialized
(`InitLocals` is off), matching C.

- **Why not `localloc`.** Although `localloc` would provide stack memory, the JIT never inlines methods with more than
  32 bytes of `localloc`, dedicates a register to its address, and checks for buffer overrun on return. A small function
  with a frame took 3.8 ns per call with `localloc` versus 2.9 ns with a struct local (and 3.2 ns with a linear-memory
  stack).
- **Alignment.** The JIT aligns value-type locals to 8 bytes regardless of declared alignment. Frames needing stricter
  alignment over-allocate and round the address up on entry into a local. Variadic argument areas request 16-byte
  alignment only when an argument needs it.
- **Split functions** ([A function as several methods](compiler-codegen.md#a-function-as-several-methods)) allocate the
  frame in the entry method and pass its address to each helper method.
- **Dynamic-size locals** allocate downward from a region. `llvm.stacksave` records the current offset and
  `llvm.stackrestore` rewinds to it, so a VLA in a loop reuses the same bytes on every iteration instead of exhausting
  the stack. When a region fills up, a new region at least twice as large is allocated; restoring to an earlier region
  implicitly reclaims any newer ones.
  - If a function's dynamic-size locals consist only of 16- and 32-bit numbers, the first region is a 512-byte struct
    local. Larger ones come from memory kept per thread (`Rilica.Runtime.VariableStack`) and are given back on return.
    An exception or `longjmp` skips that, so each region is tagged with the address of its function's frame. The stack
    grows downward: a later request reclaims the regions tagged with a lower address than its own, or with the same
    address by an earlier call, because those functions have ended. Such functions are never inlined, because two
    functions in one frame could not be told apart this way.
  - Otherwise regions come from `localloc`. Bytes (`alloca`, `char` arrays) and elements of 8 bytes or more may hold
    pointers, which must stay on the thread's stack for programs whose garbage collector scans it.
  - **Why numbers avoid `localloc`.** With it, the JIT also places the frame pointer above the locals on Arm64
    (`lvaAssignVirtualFrameOffsetsToLocals` in `lclvars.cpp`), where a single instruction reaches 256 bytes instead of
    16 KiB or more, so spilled values farther away take two instructions each. Avoiding it reduces the Arm64
    instructions of Opus (150 VLAs) to 0.973x (speech) and 0.991x (music).
- **Inlining.** Inlining merges the callee's frame into the caller's for the caller's entire execution — and multiplies
  it on recursion. Functions with frames over 1 KiB (`InliningOptions.Frame`) are not inlined, and callers whose
  combined frame would exceed that limit are left to the JIT.

## Calls

- **Defined functions** emit `call`. Where the call signature differs from the callee's (allowed by C), extra arguments
  are dropped, missing arguments default to zero, and integer widths are converted.
- **Aliases** (such as a C library's public name for an internal function, or a weak alias for a default) call the
  target function directly.
- **Imports** call the bound host static method (`CompilerOptions.ImportBindings`) or invoke the function pointer stored
  by the host.
- **Indirect calls** look up the index in the function table, verify that the entry matches the expected signature, and
  emit `calli`. Null, out-of-range indices, and signature mismatches trap (`TrapException`). In the `host` model, the
  pointer is [the entry itself](#pointers-to-functions).
- **Devirtualizing global function pointers (`KnownPointers`).** Libraries with C fallbacks and CPU-specific SIMD
  variants dispatch through global function pointers initialized at startup; compiled for one target, most hold only a
  single function (67 of 75 in libwebp). Because the global, initializer, and call sites span separate files, per-file
  compilers see only an indirect call; Rilica inspects the whole program before compiling. A global word is resolved
  when every reference to the global is a load or store and every value stored to that word is a program function
  (globals whose address escapes, that are exported, or that reside in a custom section are excluded unless constant).
  When a word can hold two functions, the call compares against one and emits direct calls to both, enabling JIT
  inlining. Calling before initialization (undefined in C) invokes the target directly instead of trapping, matching
  LLVM's intra-file `GlobalOpt`. This pass is disabled for Rulidot's host because kernel modules are separate programs
  that may write the kernel's pointers.

### Calls that must be tail calls

Tail-call interpreters assign one function per opcode and dispatch with `__attribute__((musttail)) return` (as in
CPython's `--with-tail-call-interp`). Because such chains run as long as the interpreted program, every frame must be
released before the callee executes. IR calls marked `musttail` therefore emit `tail. call` or `tail. calli` followed
by `ret` (`FunctionCompiler.TailCalls.cs`), releasing any linear-memory stack frame beforehand.

- **JIT vs Native AOT.** The JIT honors `tail.` even in unoptimized large methods and with `DOTNET_JITMinOpts=1`: it
  jumps directly when the callee's stack arguments fit within the caller's (always true for `musttail`, whose parameter
  types match), and otherwise falls back to a slower runtime post-return call helper. **Native AOT falls back to an
  ordinary call** in those cases, overflowing the stack on long chains:
  - in a method using `localloc` (a host-addressed function with a dynamic-size local that may hold pointers);
  - on Windows x64, for calls passing a vector of 128 bits or wider (the calling convention passes a pointer to a copy
    in the caller's frame; measured at 14 ns per call on the JIT versus 0.5 ns otherwise);
  - for a WebAssembly `return_call` whose callee requires more stack space than the caller.
- **Plain `tail` calls omit `tail.`.** They are optimization hints rather than semantic requirements, and `tail.`
  prevents JIT inlining. The inlining planner marks any function containing a `musttail` call as non-inlinable.
- **Forwarded hidden parameters.** The sret output address and variadic argument list are forwarded automatically
  (a `musttail` call can pass its variadic list onward, not extend it).
- **Split functions** execute tail calls in the entry method, since a helper method would only return to the entry
  method.
- **Imports and mismatched return types** emit an ordinary call and return.
- **`byval` structs** (as passed on WebAssembly) live in the caller's frame being discarded and are rejected as
  unsupported (LLVM's own backend rejects the same program).
- **Caller-local addresses** passed to a `musttail` call become dangling pointers when the callee runs. The compiler
  warns ([Calls that cannot work](compiler-packaging.md#calls-that-cannot-work)), because valid C can trigger this: on
  AArch64, clang 22 passes structs larger than 16 bytes by pointer to a copy in the caller's frame even in `musttail`
  calls, leaving native code reading discarded stack memory as well.

Note that clang ignores `musttail` for WebAssembly unless `-mtail-call` is passed.

CPython 3.14 for AArch64 runs a script of loops, calls, and objects in half the time with its tail-call interpreter
compared to its single-function interpreter (0.8 s vs 1.7 s, host addressing).

### Going back to a place: `setjmp` and `longjmp`

C functions save an execution point with `setjmp`, and any nested callee can unwind back to it with `longjmp` — used for
error handling in interpreters (Lua, Duktape) and parsers. Native code saves and restores CPU registers in `jmp_buf`.
Because .NET methods cannot be entered mid-body and only unwind via return or exception, `longjmp` throws a .NET
exception that the `setjmp` function catches and resumes from.

- **Linker synthesis (`Jumps`).** When a program references `setjmp`, `_setjmp`, `sigsetjmp`, `__sigsetjmp`, `longjmp`,
  `_longjmp`, or `siglongjmp` and nothing defines them after searching libraries, the linker generates them in a
  dedicated module. C libraries therefore need not supply them, while user-defined functions of those names remain
  intact. Synthesis matches standard declarations (a pointer, plus a 32-bit integer for `longjmp`); differently declared
  names remain imports. `longjmp` calls `Ops.LongJump` (which throws); `setjmp` has no callable body because it marks a
  site in its caller.
- **Signal masks.** `sigsetjmp` saves the signal mask when its second argument is nonzero and restores it on jump
  return, preventing a signal handler that jumps out from leaving its signal blocked. The rewritten function calls
  musl's `__sigsetjmp_tail` (with 0 on save, nonzero on restore) unless the second argument is constant 0. The linker
  pulls `__sigsetjmp_tail` from musl when `sigsetjmp` is referenced; on targets without it (WASI), the second argument
  is ignored.
- **Headers.** musl's header works unchanged; wasi-libc's requires `-mexception-handling`, though no WebAssembly
  exceptions are used and `libsetjmp.a` is not linked.
- **IR rewriting (`JumpTargets`).** Functions calling `setjmp` directly are rewritten after all other IR passes so those
  passes see standard LLVM IR. Each `setjmp` call becomes `Ops.SaveJump` (recording the invocation ID, `setjmp` site ID,
  and stack depth) followed by 0. A new entry dispatch block branches to the original entry block on normal call, or to
  the target site's resume block on a jump — restoring stack depth and resuming after `setjmp` with the jump value. All
  control-flow paths are now explicit in the IR, so downstream passes need no special handling. Address-taken blocks
  (computed-`goto` tables — MicroPython and mruby call `setjmp` inside their dispatch function) keep their original IDs
  because data layout ran beforehand.
- **CIL emission (`FunctionCompiler.Jumps.cs`).** All blocks of the function sit inside a single `try` with an exception
  filter (`Ops.IsJumpTo`) matching jumps to this invocation. The handler stores the site ID, jump value, and saved stack
  pointer into locals and `leave`s to the dispatch entry block (since CIL `try` blocks can only be entered at their
  first instruction). Every `ret` leaves to a single return block after the `try`.
- **Invocation identity.** Identified by the host address of a frame local — unique across all active calls in this
  program and any other. Saved along with site ID and stack depth in 20 opaque bytes of `jmp_buf` (every `jmp_buf` is
  larger), so copying a `jmp_buf` and jumping through the copy works.
- **Filter before unwind.** A `longjmp` targeting a function that has already returned matches no filter and propagates
  as an unhandled `LongJumpException` (explaining the error) with the stack intact at the `longjmp` call site. In C,
  such a jump is undefined behavior.
- **Preserved locals.** Method locals retain their last value across a catch, and variables in memory are untouched.
  Because a jump can originate from any call, every value live into the dispatch entry block (used along a resume path
  without being recomputed) is assigned its own dedicated local for the entire function and never shared with a phi.
  This satisfies C's guarantee: locals unchanged between `setjmp` and `longjmp` keep their values, while modified
  non-`volatile` locals are unspecified — matching native compilers spilling values across returns-twice calls.
- **Restrictions.** A `setjmp`-calling function compiles as a single method, is never inlined, and has no
  [split parts](compiler-codegen.md#a-function-as-several-methods), since its frame is the jump target. `musttail` calls
  inside it, and `setjmp` calls with non-standard signatures (not taking a pointer or returning a 32-bit integer), are
  reported as unsupported.
- **Intervening frames** unwind like any exception: `finally` blocks run (so exports release `ProgramLock`), whereas C
  functions perform no cleanup, matching `longjmp`. Intervening host code that catches all exceptions would swallow a
  jump and must let `LongJumpException` pass. Reflection (`MethodInfo.Invoke`) wraps thrown exceptions, breaking jumps
  across it.
- **Performance.** Saving a jump stores three values, and entering a `try` is free. Jumping throws and catches a .NET
  exception: 2.7 µs across 1 method, 7 µs across 10, and 43 µs across 100 (.NET 10, x64), compared to nanoseconds
  natively. In Lua 5.4, `pcall(error)` takes 4.5 µs (0.2 natively), coroutine `yield`+`resume` takes 5 µs (0.1 natively,
  since Lua yields via `longjmp`), and a non-error `pcall` takes 0.2 µs (0.05 natively). Programs jumping inside hot
  loops will be slow.

Lua 5.4.7 passes `all.lua` (`_U=true`, excluding lines asking musl for a locale with a non-dot decimal point) in both
`isolated` and `host` models. Duktape 2.7.0 (where every JavaScript `throw` is a `longjmp`) matches native output on all
1,133 non-slow `tests/ecmascript` tests; in `isolated` mode, two tests need more than the default 1 MiB stack
(`--stack-size`) because they recurse to Duktape's maximum depth.

What does not work:

- **Cross-stack jumps.** Coroutines built from `setjmp`/`longjmp` and alternate stacks (`sigaltstack`, `makecontext`)
  cannot work because .NET methods execute on a single stack and jumps only unwind upward.
- **Indirect `setjmp`** (calling through a function pointer) traps (`TrapException`); jump targets require direct calls.
- **`__builtin_setjmp` and `__builtin_longjmp`**: clang supports neither on WebAssembly or Linux/AArch64.
- **WebAssembly objects:** These names remain imports; clang's backend emits either non-working calls or WebAssembly
  exception instructions, which are not read.

### Exceptions of the program's language

A C++ `throw` or Rust unwinding panic unwinds frames until a handler catches it. LLVM represents potentially throwing
calls as `invoke` instructions targeting a landing pad block, which receives `(exception_pointer, selector)` to run
destructors, handle the exception, or both. Natively, an unwinder (libunwind, libgcc) walks hardware frames using
compiler-generated tables. Because no program can walk .NET frames directly, Rilica throws a .NET exception carrying
the native exception pointer (`UnwindException`), caught by functions with landing pads. This is supported for
Linux/AArch64 programs.

**Personality and unwinder bridge.** Matching an exception to a pad is performed by the program's own personality
function from the language runtime (libc++abi, Rust's `std`), compiled alongside the rest of the runtime — so Rilica
needs no knowledge of C++ types. Rilica supplies the two layers in between:

- **Landing tables (`LandingTable`, `Landings`).** Built in Itanium C++ ABI LSDA format at link time, since tables embed
  type-info addresses and data layout happens before compilation. Each call site's offset in the table is simply its pad
  number: the table starts at the function's address, and each call site appears 1 byte long to the personality.
- **Unwinder functions (`Unwinder`).** The linker synthesizes Itanium ABI Level 1 functions (`_Unwind_RaiseException`,
  `_Unwind_GetLanguageSpecificData`, `_Unwind_SetGR`, etc.) when referenced, just like `setjmp`. Each is only a few
  lines: `_Unwind_RaiseException` throws, while the rest read and write state in `__rilica_unwind_land`'s frame, which
  queries the personality for one pad (first whether it matches, then its entry arguments). Linking an unwinder library
  (such as libunwind) in a program with landing pads is an error, because it would find no stack frames.

Cleanup-only pads — the majority (~two-thirds in libc++) — match every exception, requiring no table and no personality
call. C code using the `cleanup` attribute compiled with `-fexceptions` therefore needs no C++ runtime at all.

**CIL emission (`FunctionCompiler.Landings.cs`).** Each `invoke` wraps only the call in a `try` whose
`catch (UnwindException)` saves the exception into a local and `leave`s. Regular method code then delivers the exception
to the pad, restores the program stack pointer, queries the pad, and re-throws if unmatched. Using `rethrow` inside the
catch handler would be shorter, but keeps earlier .NET exception frames on the stack (7–15 KB per frame) until caught,
which overflowed an 8 MB thread stack after a few hundred recursive calls.

- **Zero-throw cost.** Non-throwing calls pay only reduced JIT optimization: values live into a pad stay in memory
  across the call, and methods containing `try` are not inlined unless explicitly requested
  ([Inlining](compiler-codegen.md#inlining)).
- **Throw cost.** Throwing is slow like any .NET exception: 5 µs to the immediate caller plus 1.6 µs per intermediate
  frame whose pads do not match, versus 1.1 µs and 0.2 µs natively (.NET 11, x64).
- **Splitting normal and unwind edges (`WaysToPads`).** Instructions after an `invoke` do not run on the unwind edge,
  which IR passes inserting block-end code (for phis or loop preheaders) do not account for. `WaysToPads` gives each
  outgoing edge its own block beforehand and removes empty ones afterward. Values computed after the call that a pad
  needs are hoisted before the call; if unhoistable (such as a load or the `invoke`'s own result), compilation fails
  with an error rather than silently reading the wrong value.
- **`setjmp` inside `invoke`** has its `try` stripped (`JumpTargets`), since `setjmp` only marks a site and never
  throws.

**Scoping exceptions to a run.** Multiple programs or runs can share a process and call into one another through C#
callbacks, where a raw exception pointer from another run is meaningless. `UnwindException` therefore tags itself with a
per-run identity object (the `LinearMemory`, or the function table in `host` mode) and bypasses other runs' pads. All
other .NET exceptions (`longjmp`, program or thread exit, traps, host exceptions) also bypass landing pads without
running destructors, just like `longjmp` or `exit` (a mutex held by `std::lock_guard` remains locked if the program is
re-entered).

**Uncaught exceptions and entry guards (`EntryGuards`).** An uncaught exception stops at the host-to-program boundary
rather than escaping raw. The linker wraps host-called entry points in guard functions with a catch-all landing pad,
ensuring uniform behavior across all hosts. Internal calls and `FunctionPointers` still target the unwrapped function so
exceptions propagate normally within the program.

- Program/library initialization and thread entry functions terminate the program via `std::terminate` with the active
  exception set, invoking any `std::set_terminate` handler and letting libc++abi report the thrown type (falling back to
  `abort`, or a trap if absent). Natively the process terminates without running destructors; here frames have already
  unwound and run destructors, which C++ permits.
- Exported functions called from C# finalize the exception as an outer `catch` would — destroying the thrown object and
  resetting `std::uncaught_exceptions()` to 0 — and throw an `UnwindException` carrying the C++ mangled type name (e.g.,
  `St12out_of_range`), leaving the library safe to call again. Function-pointer calls from C# and variadic exports let
  the raw exception escape. Intervening C code between a callback and the program has no landing pads, so an exception
  from a `qsort` comparator propagates through it (whereas musl terminates a native program).

Programs that never throw omit all entry guards and compile unchanged.

What does not work:

- **WebAssembly.** clang's `-fexceptions` produces the same IR but sets both personality return register numbers to -1;
  `-fwasm-exceptions` emits different IR (`catchswitch`). Landing pads are
  [reported](compiler-packaging.md#what-is-not-compiled) as unsupported on WebAssembly targets.
- **Extended unwinder APIs.** `_Unwind_Backtrace` sees no frames, `_Unwind_ForcedUnwind` (used by glibc to cancel
  threads) fails, and `_Unwind_RaiseException` never returns on uncaught exceptions (breaking runtimes that expect a
  return to take custom action). musl, libc++abi, and Rust's `std` require none of these.
- **Landing pads in machine code.** Exceptions unwind cleanly through functions from AArch64 machine-code objects, but
  objects with landing pads that run destructors or catch exceptions are an
  [error](../support-status.md#objects-of-other-compilers). One kind of pad is accepted: a filter without types in an
  object whose only personality function is Rust's (`ExceptionTable` recognizes it in the LSDA tables). rustc emits it
  for `extern "C"` functions, which no panic may leave, so Rust's `compiler_builtins` (always machine code, and needed
  even by `f64::cbrt`) links. Natively the pad aborts, after dropping the values of functions inlined into it. Here an
  exception propagates through the function and does neither, which makes no difference to `compiler_builtins`, because
  it calls nothing that throws. C++ objects are rejected: the pad of a C++14 `throw()` function has the same filter and
  may run destructors, and `noexcept` compiles to the same catch-all pad as a handler.

## Aggregates, and the calling convention of AArch64

Clang's IR for WebAssembly and AArch64 is nearly identical: an `aarch64-unknown-linux-musl` program is a 64-bit-pointer
program whose instructions compile just like any other. Front-end ABI differences are lowered into common IR before
compilation (`FunctionLowering`, `Aggregates`); functions without them are untouched, leaving WebAssembly assemblies
byte-for-byte identical.

- **Aggregate values** (`[2 x i64]`, `{ double, double }`), which clang emits on AArch64 for structs passed or returned
  in registers, are scalarized into their leaves: each scalar becomes an independent value. Parameters, loads, stores,
  phis, and `select` instructions expand per leaf; `insertvalue` and `extractvalue` emit no code. This applies to
  WebAssembly as well, where aggregates were previously unsupported.
- **Multi-leaf aggregate returns** are stored by the callee at an address in the caller's frame passed as an extra first
  argument, except for most pairs of integers or pointers (next item). Single-leaf aggregates return directly.
- **Pairs of integers or pointers** are returned in registers, as AArch64 does in `x0` and `x1`: a `JSValue` of QuickJS,
  a slice of Rust, the result of `ldiv`. In host-addressed mode, such a function returns a `UInt128` with one leaf in
  each half (`ResultsInRegisters`), because .NET returns a 16-byte struct in two registers on Arm64, and on x64 except
  on Windows.
  - **No memory access:** the callee writes the halves through the address of a local, and the caller reads them in the
    same way. The JIT treats them as the two fields of the struct. `UInt128`'s constructor and operators would have to
    be inlined, which the JIT does not do in functions with many locals.
  - **Still in memory:** this changes the function's signature, so it applies only to functions that the program itself
    calls by name. Functions that are exported, have their address taken, or are called from machine code keep the
    result in memory, as do both sides of a `musttail` call. So do pairs with a floating-point value.
  - **Effect:** on an Apple M4, QuickJS runs loops and sorts in 0.96 of its previous time, objects, arrays, and strings
    in 0.99, and calls in 1.01.
- **Variadic arguments** are laid out on the stack by the caller per AAPCS64: 8-byte slots, 16-byte-aligned values at
  16-byte boundaries, and structs as in memory. The address of the first slot is passed as an extra final argument.
  `va_start` initializes the 32-byte AArch64 `va_list` with no remaining register slots (`__gr_offs` and `__vr_offs` set
  to 0), so clang's `va_arg` code reads every argument from the stack. `va_copy` copies all 32 bytes. The caller always
  reserves at least 64 bytes regardless of how little it passes: AArch64 functions save all eight argument registers
  before reading the first and may read slots that received no argument (as musl's `fcntl` and `syscall` do). A variadic
  argument marked `byval` is reported as unsupported; clang emits none for this target.
- **Constrained floating-point operations** (`llvm.experimental.constrained.*`, from `-frounding-math` or
  `#pragma STDC FENV_ACCESS`) lower to plain operations. Rounding is always to nearest, and floating-point exception
  flags are unobservable: `fetestexcept` reports none, and musl's `fesetround` for targets without a floating-point
  environment succeeds as a no-op.
- **Relative lookup tables** (used by clang for string tables on AArch64 unless position-independent code is disabled)
  lower `llvm.load.relative` to a load and an addition.

For inline assembly in C, the compiler recognizes specific single-instruction templates used by libraries: `umaddl`
(32×32-bit product added to 64-bit, used by xxHash), [CRC instructions](compiler-codegen.md#crc-instructions) (used by
zlib), and [thread instructions](compiler-codegen.md#thread-and-synchronization-instructions) (used by mimalloc). All
other inline assembly is [translated from machine code](aarch64.md#assembly-in-c). Clang auto-vectorizes for AArch64 by
default — including vectors wider than hardware registers ([Vectors](compiler-codegen.md#vectors)) — with no flag
needed; `-march=armv8-a+nosimd` disables it. Results match, and non-compute libraries perform similarly, whereas
arithmetic loops run several times slower without SIMD ([programs-benchmark.md](../programs-benchmark.md)). Plain `char`
is unsigned, as on all AArch64 targets.
