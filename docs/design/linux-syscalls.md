<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# musl and the host of Linux system calls (`eng/musl`, `Rilica.LinuxSyscalls`)

*Part of the [Rilica design documentation](../design.md).*

## musl for Linux on AArch64 (`eng/musl`)

Programs that do not target WebAssembly—most target AArch64 Linux—are compiled for
`aarch64-unknown-linux-musl` and linked with musl. `eng/musl/build.sh` builds the sysroot: headers, `crt1.o` (and
`crt1-reactor.o` for libraries), and `libc.a` as a bitcode archive with one member per C file. On each build the
script verifies the SHA-256 digest of `eng/musl/musl-1.2.6.tar.gz` and unpacks it in the build directory.
`RILICA_MUSL_SOURCE` can point to an unpacked tree of the same version instead. The script generates the three
headers and sets the include paths directly, skipping musl's `configure` and `Makefile`. It also writes:

- empty archives for `-lm`, `-lpthread`, and the other libraries that are part of `libc.a`, as musl's Makefile does
- `sysroot.json`, which records the interface version (`eng/musl/INTERFACE`), the musl and clang versions, and a hash of
  `eng/musl`

Files under `eng/musl/arch` and `eng/musl/src` replace musl's AArch64 assembly files of the same name with C
implementations:

- **System calls** (`syscall_arch.h`) invoke `__rilica_syscall(n, a, b, c, d, e, f)`, an undefined imported function and
  the library's only host import unless it uses the host's `malloc`
  ([A `malloc` that is .NET's](#a-malloc-that-is-nets)). All library calls first go through `__rilica_call_host` (which
  lifted machine code can also call by name and signature): it attaches threads new to the library and dispatches
  [signal](#signals) handlers.
- **Signals** (`sigaction.c`, `pthread_cancel.c`, `syscall_cp.c`) use musl's implementations except that the library
  itself invokes handlers when the host indicates one in a syscall result. When musl briefly blocks all signals for
  internal use (`block.c`), it marks the call so the host does not treat it as a request by the program.
- **Atomic operations** (`atomic_arch.h`) use compiler builtins; `a_crash` traps, since address 0 (which musl writes
  to) is valid memory here. **The thread pointer** (`pthread_arch.h`) is stored in `__rilica_thread_pointer`, which is
  thread-local in host-addressed programs. Code that reads the register directly gets the same value via
  `__rilica_get_tp.c`.
- **Program startup** (`crt1.c`): the host calls `_start_c` with the address of the initial Linux stack layout.
  Constructors come from the linker-generated `__wasm_call_ctors`, since only a native linker builds `.init_array`.
  `main` is called directly by name because indirect calls through a mismatched function-pointer type trap here.
- **Library startup** (`crt1-reactor.c`), for programs without `main`: `_initialize` takes the same initial stack
  address, runs the pre-`main` setup of `__libc_start_main` (`__init_libc` and constructors), and returns; subsequent
  calls are no-ops. Like wasi-libc, it is a separate object alongside `crt1.o` rather than a `libc.a` member: `crt1.o`
  references `main`, both define the constructor runner, and whichever is linked determines the program kind.
- **External threads calling a library.** The host sets `RILICA_AT_THREADS` (a Rilica-specific auxiliary vector type)
  when any thread may call in. `_initialize` then performs the setup `pthread_create` normally does before spawning the
  first thread: creating standard-stream locks and setting `libc.need_locks` before constructors run. The thread pointer
  is checked on read and before every syscall; any thread without one joins the library via `__rilica_join_thread`
  (`__set_thread_area.c`), receiving a `struct pthread` with a host thread ID (`gettid`) and room for thread-specific
  key values in memory requested via the synthetic syscall `RILICA_THREAD_AREA`. Because musl's thread list only tracks
  threads started by `pthread_create`, caller threads are not on it. Operations that walk that list miss them:
  `pthread_key_delete` leaves values set by other threads for that key, which a newly created key reusing the same slot
  then starts with on those threads.
- **Uninitialized libraries** report the mistake. Without initialization, there is no thread structure for `errno` and
  no page size, so `errno` would access memory near the end of the address space. When a thread has no thread pointer
  and the library expects no external threads, it invokes the synthetic syscall `RILICA_NOT_STARTED`, causing the host
  to throw an exception stating that `Initialize` was not called or that the program is single-threaded. Functions
  needing neither (`strlen`, and [the host's `malloc`](#a-malloc-that-is-nets)) work without initialization, so
  constructor state is not missed there.
- **Program-started threads** (`pthread_create.c`) are described in
  [Threads that the program starts](compiler-memory-and-calls.md#threads-that-the-program-starts).
- **Spawning other programs** (`posix_spawn.c`), backing `system` and `popen`: passes all arguments to the host in a
  single synthetic syscall (`RILICA_START_PROGRAM`); see [Other programs](#other-programs).
- **Stack bounds** (`pthread_getattr_np`), queried by programs that guard recursion depth themselves (CPython) or scan
  the stack for pointers. musl probes pages below the main thread's stack one by one with `mremap` until it receives an
  error other than `ENOMEM`, which never happens here. Linear-memory programs read bounds from the linker layout
  (`__stack_low`, `__stack_high`). Host-addressed programs run on the host thread's stack and query bounds via a
  synthetic syscall (`RILICA_STACK_BOUNDS`). The OS reports bounds only for the calling thread: program-started threads
  query and cache their bounds on entry, while querying any other thread returns `ENOTSUP`.
- **Host name resolution** (`network/lookup_name.c`, `network/getnameinfo.c`): musl's files modified to query the host
  before DNS servers ([Sockets, and what waits for them](#sockets-and-what-waits-for-them)).
- **Complex multiplication and division** (`__muldc3`, `__divdc3`, plus `float` and `long double` variants), which
  compilers normally take from their runtime library and musl omits.

**Unsupported functions** on the host are marked in sysroot headers so calls are reported at compile time
([Calls that cannot work](compiler-packaging.md#calls-that-cannot-work)). `eng/musl/unsupported.txt` lists unsupported
host operations as warnings: process forking, timers, user switching, system administration, and thread creation in
single-threaded runs (`error:` entries mark functions undefined in the library; currently none). `build.sh` prepends the
annotation to each declaration in the installed headers, preserving conditional guards (`_GNU_SOURCE`); the library
itself compiles against the unmodified headers. The annotation is a section name (`dontcall-warn it cannot work, ...`)
instead of Clang's `warning` attribute, because Clang rejects that attribute if the function was declared before, as
some programs do (BusyBox: `klogctl`) and Clang itself does for `vfork`. Functions declared in two headers (`setgroups`)
must be listed for each. Functions are removed from the list as the host implements them; a test calls every listed
function to check which ones work.

`build.sh` also adds a cast to `CMSG_NXTHDR` in `sys/socket.h`, whose comparison of a signed with an unsigned value
stops programs that are compiled with `-Wextra -Werror` (nginx).

Where musl has both C and assembly versions (`sqrt`, `fma`), the C version is compiled, except for `memcpy`, `memmove`,
`memset`, and `memcmp`: the first three use .NET's block operations, just as Clang lowers calls in user code
([Memory](compiler-memory-and-calls.md#memory), "Block operations"). Because musl is compiled without Clang recognizing
standard library functions, `fwrite` and similar routines call musl's own; musl's C `memcpy` takes about 38 instructions
for short copies with poorly predicted branches. `memcmp` (whose C version compares byte by byte) calls
`rilica.memory.compare`, lowered by the compiler to `Ops.CompareBlocks`: it compares the first byte inline, then up to
15 bytes without data- or length-dependent branches (since comparison branches in sorts are as unpredictable as the
input order), then 16 bytes at a time, and uses .NET SIMD vectors for 64 bytes or more.

The functions for strings (`strlen`, `strnlen`, `strchr`, `strrchr`, `memchr`, `memrchr`, `strcmp`, `strncmp`, `strcpy`,
`strncpy`, `strncat`, `strlcpy`, and what musl builds on them) use the runtime in the same way (`rilica.string.length`
and others, `Ops.Strings.cs`). musl's C looks at 8 bytes at a time at best, and at one for comparisons; glibc and macOS
use vectors. The runtime looks at 16 bytes first and then at up to 128 at a time (64 without AVX2, as on Arm64;
comparisons at up to 32). A string may end anywhere, and the next page need not exist, so 16 bytes are read from any
address only if they are on one page, and longer vectors only at multiples of their size (comparisons stop at the nearer
page end instead). On a Xeon (Emerald Rapids), `strlen` of 2,000 bytes takes 18 ns instead of 144 (glibc: 14), and
`strcmp` 66 instead of 635 (glibc: 29), but `strcpy` of less than 8 bytes takes 0.7 ns longer
([measurements](../programs-benchmark.md#functions-for-strings)).

Programs linked against this library require a Rilica version that recognizes these names. Commands that take a
[sysroot](../usage.md#where-the-sysroot-is-found) check this by its interface version, and `rilica compile` does not.
With `--executable` or `--hosted`, an older version reports the names as missing. Otherwise it compiles the library
without a message, and the first call of such a function traps.

The entire library compiles without warnings; only `setjmp` and `longjmp` remain undefined (musl implements them in
assembly, and [the linker makes](compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp) them).
`long double` is 128-bit, and musl's `printf` and `strtod` compute every number in software 128-bit arithmetic
([Values](compiler-codegen.md#values)): formatting a `double` takes 0.2 µs and parsing one 0.6–1 µs, versus 0.15 µs and
0.06–0.08 µs with glibc on the same x64 CPU. `sinl` and `sqrtl` compute all 113 bits; `expl`, `logl`, and `powl`
delegate to the `double` versions, as in wasi-libc.

### The library of C++ (`eng/libcxx`)

`eng/libcxx/build.sh` adds LLVM's `libc++` and `libc++abi` to the musl sysroot: `libc++.a` and `libc++abi.a` as bitcode
archives, plus headers in `include/c++/v1`, without the separate copy for C++03 (`__cxx03`), which is off by default.
The script fetches LLVM's sources, generates only `__config_site` and compiles each source file directly without running
CMake.

- **Clang version matching.** `libc++` supports its own Clang version and the two prior versions (e.g., `libc++` 22
  cannot be built by Clang 18). The script detects the active Clang major version (18 through 22) and builds the latest
  release of that major version. `RILICA_LIBCXX_VERSION` names another one: the [.NET
  tool](toolchain.md#rilica-as-a-net-tool) contains `libc++` 20 for every Clang.
- **Unmodified sources.** The only Linux kernel header `libc++` includes is a two-constant `linux/futex.h` provided
  under `eng/libcxx/include`; everything else comes from musl.
- **No unwinder.** Exception unwinding is provided by [the linker](compiler-memory-and-calls.md#exceptions-of-the-programs-language).
- **Excluded components.** LLVM's experimental library components are omitted (and undeclared by the headers):
  parallel algorithms (`std::execution::par`), `<chrono>` time zones, `std::osyncstream`, C++20 modules
  (`import std`), and in `libc++` 18–19 `std::jthread`/`std::stop_token` and floating-point `std::from_chars`.

Link C++ programs with `libc++.a`, `libc++abi.a`, and `libc.a` in that order. `std::thread` throws `std::system_error`
in isolated linear-memory programs, where [threads cannot start](compiler-memory-and-calls.md#threads-that-the-program-starts).

### Rust programs (`eng/rust`)

With `-Clinker-plugin-lto` rustc leaves its output as bitcode, and `eng/rust/rilica-cc.sh` acts as its linker
(`-Clinker=`): it passes what rustc would link to `rilica compile --executable`, replacing rustc's C library with the
musl sysroot. The file cargo expects becomes a shell script that starts the assembly beside it, so `cargo run` and
`cargo test` work. See [Rust programs](../usage.md#rust-programs) for the commands.

- **rustc version.** libLLVM reads bitcode from the same or an older LLVM. Rust 1.98 uses LLVM 22, as Rilica does; Rust
  1.99 and later use a newer one.
- **Standard library.** `-Zbuild-std` compiles it with the program, because rustup ships machine code that uses
  thread-local sections and landing pads. Stable rustc accepts the option with `RUSTC_BOOTSTRAP=1`, and the sources come
  from the `rust-src` component. rustc still emits `compiler_builtins` as machine code, which is
  [lifted](aarch64.md#machine-code-as-a-part-of-a-program).
- **Panics** unwind [like C++ exceptions](compiler-memory-and-calls.md#exceptions-of-the-programs-language), using the
  personality function of Rust's `std`. `catch_unwind`, `Drop`, `JoinHandle::join`, and `Mutex` poisoning behave as they
  do natively. A panic also runs the destructors of C++ frames it crosses through `extern "C-unwind"` functions.
- **No unwinder library.** The script drops `-lunwind` and `-lgcc_eh`, since the linker synthesizes the unwinder
  functions. They report no frames, so backtraces are empty, and `-Zbuild-std-features=` omits the `backtrace` feature.
- **C++ library.** Crates that request gcc's library (`-lstdc++`) get [`libc++`](#the-library-of-c-englibcxx) instead.
- **Linker options** (`-Wl,OPTION`, `-Xlinker OPTION`). `--whole-archive` applies to the libraries that follow it, as
  natively, so `+whole-archive` in `#[link]` works. Libraries and objects named there are linked too. An option that
  would change the program and has no equivalent (`-u`, `-T`, `--defsym`, `--wrap`) is an error. Options about machine
  code, such as `--gc-sections`, are ignored.
- **Script name.** rustc infers the linker's option syntax from its file name: the suffix `-cc` selects that of a C
  compiler.
- **Panics leaving an export.** Rust does not allow a panic to escape to foreign callers. An `extern "C"` function
  aborts (`panic in a function that cannot unwind`). An `extern "C-unwind"` export aborts as well, once the entry guard
  finalizes the exception (`Rust panics must be rethrown`). C# receives a `LinuxExitException` with exit code 134 in
  both cases, so exports that report panics must use `catch_unwind`.
- **Child processes.** `std::process::Command` works where `std` uses `posix_spawn` ([Other programs](#other-programs)).
  It falls back to `fork`, which fails with `ENOSYS`, when `uid`, `gid`, `groups`, or `pre_exec` is set, or when the
  command changes `PATH` and names the program without a path.

### A `malloc` that is .NET's

Host-addressed programs (`--address-model host`) allocate memory through .NET's `NativeMemory` (the host process's C
allocator) instead of musl's allocator, automatically selected by the address model:

```sh
rilica compile library.bc sysroot/lib/crt1-reactor.o sysroot/lib/libc.a \
  --address-model host --start Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls ...
```

`libc.a` contains both musl's allocator and host-backed wrappers in `eng/musl/src/host` (`malloc`, `calloc`, `realloc`,
`free`, `aligned_alloc`, `malloc_usable_size`; musl's `reallocarray`, `memalign`, and `posix_memalign` call them). The
host wrappers are tagged for host-addressed programs ([The linker](ir-and-linker.md#the-linker-rilicalinker)), so the
linker prefers them in that mode without hardcoding function names, overriding musl's weak `malloc` (which lives in a
file needed by other musl functions). Linear-memory programs exclude them and keep musl's `malloc`, since host
allocations have no address in linear memory.

musl is designed for allocator replacement: library allocations returned to the program (`strdup`, `getline`, `fopen`)
use these functions, leaving musl's allocator members unlinked. Internal musl allocations (`atexit`, time zones) use
internal names such as `__libc_malloc`, so programs needing those link musl's allocator alongside. The wrappers call
`Rilica.LinuxSyscalls` after checking C-level rules (product overflow, invalid alignment, `errno`); they take no host
lock and bypass the syscall path.

**Custom allocators.** Programs defining any of these functions themselves override them individually, and musl
allocates through them. A program providing only `malloc` and `free` keeps its own blocks, as with musl: `calloc` zeroes
a block from its `malloc`, `aligned_alloc` for alignments over 16 bytes fails to find memory, and `realloc` terminates
the program because only the program knows the block's size. (A program overriding `malloc` without `free` that still
frees blocks passes them to the host `free`, crashing as it would natively.) Linking `sysroot/lib/malloc-musl.o`
explicitly selects musl's own allocator.

| ns for a `malloc` of 100 bytes and its `free`, on each thread | 1 thread | 2 threads | 4 threads |
|---|---|---|---|
| musl's | 180 | 830 | 1,730 |
| .NET's | 19 | 19 | 21 |
| .NET's, aligned to 64 | 70 | 210 | 440 |
| The same C compiled for the host (glibc) | 9 | 11 | 11 |

(Best of three runs on a 4-CPU VM.) On an Apple M4, using macOS's `malloc` instead of glibc's (best of five runs):

| ns for the same on macOS | 1 thread | 2 threads | 4 threads |
|---|---|---|---|
| musl's | 101 | 512 | 1,347 |
| .NET's | 17 | 19 | 19 |
| .NET's, aligned to 64 | 46 | 168 | 347 |
| The same C compiled for the host | 14 | 13 | 14 |

On the VM, zstd's `ZSTD_compress` for 1 KB (which allocates a context per call) takes 142 µs on each of 4 threads with
musl's allocator versus 8 µs with .NET's; SQLite allocates less and takes the same time with both.

**Block ownership.** Blocks from `malloc`, `calloc`, `realloc`, or functions wrapping them (`strdup`) come from
`NativeMemory.Alloc`: .NET code can free them with `NativeMemory.Free` or resize them with `NativeMemory.Realloc`, and
library functions can free blocks from `NativeMemory.Alloc`. This does not apply to **aligned blocks** (`aligned_alloc`,
`memalign`, and `posix_memalign` for alignments over 16 bytes): `NativeMemory` requires `AlignedFree` and documents that
aligned and unaligned APIs must not be mixed. C's `free` and `realloc` distinguish both kinds, so aligned blocks from
the library must be returned to the library's `free` (`--export free`), and blocks from `NativeMemory.AlignedAlloc` must
not be passed to the library. Internal blocks allocated by musl for itself are private to musl either way.

**Distinguishing aligned blocks** (`HostAllocator`): aligned blocks are tracked in a table rather than tagged with a
prefix header, as memory before a `NativeMemory.Alloc` block is not safe for the library to read. Aligned blocks are
allocated at least 64-byte aligned, so three-quarters of unaligned blocks are ruled out by address alone, and no lookup
occurs until the program allocates its first aligned block. Table maintenance is why aligned blocks cost more,
especially across multiple threads.

**Block size** (`malloc_usable_size`) delegates to the C allocator beneath `NativeMemory`: `malloc_usable_size` on
Linux, `malloc_size` on macOS (which .NET itself calls when resizing aligned blocks), and `_msize` in `ucrtbase.dll` on
Windows. On Linux and macOS the symbol is resolved process-wide so preloaded allocators answer for their own blocks.
Aligned blocks return the requested size from the table. On systems without such a function, the call throws
`NotSupportedException`. (Tested on Linux with glibc and musl, and on macOS.) Memory-accounting programs such as QuickJS
query size on every `malloc` and `free`; on Linux, glibc's and musl's implementations read a few words without locking,
taking less time than notifying the GC of a native transition, so they use `SuppressGCTransition` (cutting QuickJS
string-concatenation time by 10%). Windows' `_msize` and macOS's `malloc_size` (for large blocks) acquire a heap lock
and use regular P/Invoke. The two paths live in separate methods because the JIT prepares a P/Invoke frame on entry to
any method containing a regular call, whether or not that call executes.

**Shared heap for C and .NET.** C allocations share the process heap with .NET. Memory errors in C (double free, freeing
an unallocated pointer, writing past a block) corrupt .NET's heap just as in a native library, terminating the process
immediately or causing failures later elsewhere. musl's allocator checks more invariants on `free` and aborts there, and
in linear memory (without `--address-model host`) corruption stays contained within that memory—the right mode for
untrusted libraries.

## The host of Linux system calls (`Rilica.LinuxSyscalls`)

`Rilica.LinuxSyscalls` handles `__rilica_syscall` the way the Linux kernel serves a process that does not fork. It is
named after the ABI it implements (like `Rilica.Wasi`) and is unrelated to the Linux kernels compiled by this toolkit.
It follows the same structure as the WASI host: a static import method called by compiled programs (`--import
env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls`) that looks up the active `LinuxSyscallHost` from the
current thread, and `LinuxSyscallHost.Run` returning the exit code.

- **Syscall numbers and structs** follow AArch64 (Linux's generic ABI; see `LinuxSyscallHost.SystemCalls.cs`). Errors
  are returned as negative errnos, including host-generated errors. Unimplemented syscalls return `ENOSYS` and log
  their number once to `LinuxSyscallHost.Log`.
- **Startup.** `Run` writes arguments, environment variables, and the auxiliary vector (page size, 16 random bytes,
  user ID, [what the processor has](aarch64.md#the-processor-that-a-program-finds)) into pages of program memory and
  invokes the entry point with their address. There is no `AT_PHDR` and no vDSO because the program has no ELF headers
  in memory.
- **Libraries** have no exit point. `LinuxSyscallHost.Initialize` calls `_initialize` once with the same startup block,
  and the caller invokes exports inside `LinuxSyscallHost.Enter` (or on any thread, one at a time, when using
  `LinuxSyscallHost.Default`). Output to `stdout` stays buffered until full because nothing calls `exit`: the library
  must call `fflush(NULL)` in an exported function, or the caller can shut it down by exporting musl's `exit` (always
  linked; add `--export exit`): `linux.Run(_ => Exports.exit(0))` runs `atexit` handlers, flushes buffers, and returns
  the exit code. No library function may be called afterward. A function calling `exit` or `abort` itself throws
  `LinuxExitException` to its caller.
- **Self-starting libraries** (`--address-model host --start
  Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls`) need no setup from the caller. `LibraryStart` creates one
  shared host for all such libraries in the process, assigns it to `LinuxSyscallHost.Default` (where syscalls on any
  thread find it), and calls `_initialize`. The library then behaves like a native library in the process: it sees the
  process's environment variables, standard streams, and filesystem paths (`RootDirectory` is
  `LinuxSyscallHost.FileSystemRoot`, which is `/` everywhere except Windows, and `CurrentDirectory` is the process's
  working directory at startup). A caller wanting tighter restrictions or custom output can assign
  `LinuxSyscallHost.Default` before the first call, and that host is used as-is. (A library that bundles the host into
  its own assembly gets a private host:
  [One assembly with all that it uses](compiler-packaging.md#one-assembly-with-all-that-it-uses).) A thread's active
  host (`Run`, `Enter`) takes precedence over `Default`, so calling a self-starting library from a callback invoked by a
  program running on another host requires entering `LinuxSyscallHost.Default.Enter()` for that call.
- **Start time.** Every program and library pays for the host's start, which under the JIT is mostly the compilation of
  about 160 methods. Code that always runs there therefore avoids what .NET's libraries do not contain precompiled, such
  as LINQ and generic collections over Rilica's own structs. Lists that few programs need are created on first use.
  Random bytes come from `getrandom` (on macOS `arc4random_buf`), because `RandomNumberGenerator` loads OpenSSL on
  Linux, which takes 2 to 3 ms. It is still used on Windows, and on Linux if a sandbox forbids `getrandom`. Without all
  this, on an Intel Xeon, the first call of a library in an application takes 35 ms instead of 21, and a program that
  prints its arguments takes 88 ms instead of 76 with `dotnet`, and 7 ms instead of 5 as Native AOT.
- **Concurrency:** Multiple threads may issue syscalls on one host, since libraries share a host across arbitrary caller
  threads and programs spawn threads. Operations touching host state (descriptor tables, mappings) are serialized.
  Blocking calls run concurrently outside the host lock: sleeps, `sched_yield`, futexes, file locks, all reads and
  writes, and all socket and pipe operations ([Sockets, and what waits for them](#sockets-and-what-waits-for-them)).
  `getrandom` and reads of `/dev/random` and `/dev/urandom` on Windows use a separate lock: an application's source
  (`LinuxSyscallHost.Random`) can be slow, and is called by one thread at a time.
  Clocks (queried frequently) and filesystem/path calls (`stat`, `open`, `close`, `unlink`, `fsync`) also run unlocked.
  On Windows those filesystem calls are slow and .NET locks are not fair: threads repeatedly issuing filesystem calls
  starved the host lock, delaying `getppid` by up to 1.8 s alongside six such threads. Only calls targeting a descriptor
  path (`/dev/fd/5`) hold the lock until completion (except blocking `open`), preventing the descriptor number from
  being reassigned mid-call.

### Memory

- **Memory** is managed via `ProgramMemory`, with one implementation per address model:
  - **Linear-memory programs** use `LinearMemory` above the linker layout (`Module.MemoryMinimum`), growing up to
    `Maximum`. The `brk` heap has 1 MiB to grow into, followed by `mmap` pages: the first sufficiently long free run
    (zeroed) or new pages at the end.
  - **Host-addressed programs** (`new LinuxSyscallHost()`) get pages from the OS, returned to it only once the entire
    allocation is unmapped; partial unmaps are only recorded because Windows cannot release partial ranges and OS pages
    may exceed the 4 KiB page size reported to the program. There is no `brk` heap, as a single break would be shared
    across all libraries in the host and each library's C runtime would claim it; musl's allocator falls back to `mmap`
    when `brk` fails.
  - **Both** support private and shared pages, refuse mappings at a program-specified address, and refuse huge pages
    (`MAP_HUGETLB` returns `ENOMEM`, as on a system with none reserved). `mremap` returns `ENOMEM`, causing musl to fall
    back to copying.
  - **`mprotect`** takes effect on OS-backed file or shared mappings; on all other mappings—and on anonymous shared
    mappings on Windows—it succeeds as a no-op. In host-addressed mode it detects unmapped holes (`ENOMEM`) only within
    a single OS allocation.
- **Invalid pointers** passed to syscalls return `EFAULT` when outside program memory. In host-addressed mode, only
  near-null pointers (below 64 KiB) are caught up front, plus any faults the OS reports during reads or writes; other
  pointers are read and written directly just like program code. In both models the host tracks read/write permissions
  of OS-backed mappings (`mmap`, `mprotect`): touching a protected page in host code would crash the process, so each
  syscall declares read (`ProgramMemory.GetSpan`) or write (`GetWritableSpan`) access and returns `EFAULT` accordingly.
  Partial-transfer calls transfer up to a protected page (`CountAccessible`), including reads from pipes and sockets
  (where Linux may return `EFAULT` and leave data unread). The host does not know which pages lie past a mapped file's
  EOF, so accessing them in host code terminates the process where Linux returns `EFAULT`.
- **Anonymous shared pages** (`mmap` with `MAP_SHARED | MAP_ANONYMOUS`) are for sharing with child processes; on Linux
  (x64 and Arm64) and Apple-silicon macOS they use real OS shared pages so child processes share them. Linear-memory
  programs overlay them onto their linear memory (`MAP_FIXED`) and restore the original memory pages once the entire
  allocation is unmapped. Because an OS page can span multiple program pages (16 KiB on macOS) and is shared as a whole,
  both ends of such a range are aligned to OS pages. Windows cannot fork child processes, so anonymous shared mappings
  are ordinary unshared pages there. `MADV_DONTNEED` preserves contents as on Linux, since another process may still
  read them. The host tracks shared addresses (`ProgramMemory.IsShared`), though futexes at shared addresses remain
  process-local.
- **System V shared memory segments** (`shmget`, `shmat`, `shmctl`, `shmdt`) use OS segments on Linux for programs
  sharing the process environment (standalone executables and self-starting libraries): any authorized process knowing
  the key can attach, `ipcs` lists them, and segments not removed (`IPC_RMID`) persist after exit. PostgreSQL relies on
  this to detect whether another server still uses its data directory. When a program unmaps the middle of a segment,
  Linux counts the remaining parts as two attachments (`shm_nattch`), whereas here the segment stays attached until
  completely unmapped. For isolated programs (which should not see other processes) and on Windows and macOS (which
  ships with a 4 MB system-wide limit), the host manages segments internally (`OwnSegments`) and discards them with the
  host. Attaching such a segment twice maps it to the same address (unlike Linux's two distinct addresses) and requires
  matching `shmdt` calls—or full `munmap`s—to detach. `mprotect` changes on its pages reset on the next attach. Mode
  bits are checked as on Linux, though `SHM_RDONLY` attachments remain writable. Neither implementation accepts a
  caller-specified attach address (`EINVAL`), and `SHM_EXEC` has no effect.
- **File-backed mappings** (`mmap` of a descriptor) are supported on Linux, Apple-silicon macOS, and host-addressed
  programs on Windows, using real OS shared (`MAP_SHARED`) or private mappings. Linear-memory programs overlay them onto
  linear memory just like anonymous shared pages. Writes to a shared mapping immediately appear in the file and in every
  other process mapping it, just as natively—the basis of SQLite's write-ahead log. A mapping may extend past EOF and
  becomes usable once the file grows (`ftruncate`); accessing past the last OS page overlapping the file before then
  terminates the process (`SIGBUS`), as natively. `msync`, `mprotect`, and `madvise` delegate to the OS; when OS pages
  exceed 4 KiB, `MADV_DONTNEED` on part of an OS page in a private mapping returns `EINVAL`, since the OS would discard
  adjacent writes too. Non-4 KiB-aligned file offsets return `EINVAL`, and writable mappings of read-only descriptors
  return `EACCES`. `mremap` stays unsupported, so SQLite falls back to `read`/`write` when `PRAGMA mmap_size` is set and
  the file grows. All other configurations return `ENODEV`: linear-memory programs on Windows (where files can only map
  into dedicated 64 KiB-aligned placeholder regions) and unguarded linear memory anywhere (which is not page-managed).
- **macOS file-mapping differences** and workarounds: OS pages are 16 KiB while program pages are 4 KiB. Each OS page
  grants the union of permissions requested by the program pages within it (`SystemPages`), so writing to a read-only
  `mprotect` page succeeds if a neighbor in the same 16 KiB page is writable. Reading a file into a page mapping the
  same file region—or writing from it—never returns and leaves the process unkillable, so transfers involving mapped
  pages go through a bounce buffer. Because macOS's `MADV_DONTNEED` does not discard modifications in private mappings
  as Linux does, it returns `EINVAL`.
- **Windows file-mapping differences:** Windows only maps files from 64 KiB-aligned offsets, so bytes before the
  requested offset are mapped alongside it. Pages beyond EOF use native kernel calls (`NtCreateSection`,
  `NtMapViewOfSection`) and become backed by the file when extended via `NtExtendSection`—which the host calls on file
  writes, length changes, and `fstat` (for programs checking whether another process grew the file). Accessing them
  beforehand terminates the process there too. The host tracks per-page `mprotect` permissions for beyond-EOF pages
  until they become part of the file, since Windows rejects protection changes on uncommitted pages. Mappings starting
  past EOF map from the last valid 64 KiB offset onward. Three limitations remain: private mappings and mappings of
  read-only descriptors cannot extend past the current file size and return `EINVAL` if starting beyond it; mapping an
  empty file returns `EINVAL`; and truncating a file shorter while any process has it mapped fails with `EBUSY`.
- **Anonymous memory files (`memfd_create`)** use Linux's native syscall with seals on Linux. Elsewhere they use an
  unlinked temporary file, where seal operations fail with `EINVAL` (matching Linux on non-memory files, since nothing
  prevents external access). Newer flags such as `MFD_EXEC` are also rejected there, which programs handle for older
  kernels.
- **Named memory (`shm_open`, `sem_open`).** musl implements both as files in `/dev/shm`. Windows and macOS have no such
  directory, so under `FileSystemRoot` the host creates one in the temporary directory on first use: `rilica-shm` on
  Windows, `rilica-shm-UID` on macOS (Arm64). A user's programs that have the same temporary directory share these
  files. The files persist until they are unlinked, even across a reboot (Linux keeps them in memory), unless the system
  cleans up the temporary directory (macOS may delete files that were not accessed for 3 days). On macOS, where users
  may share `/tmp`, the directory is used only if it belongs to the user and nobody else has access; otherwise
  `/dev/shm` does not exist. Programs unlink such files while they are mapped, as `sem_open` does with the temporary
  name of every semaphore that it creates. This works on Windows because the host deletes files with POSIX semantics. On
  Windows, the names follow [the rules for file names](#windows-paths-and-console): `/Two` and `/two` are the same, and
  a name with `:` or `?` returns `EINVAL`.

### Files and paths

- **Files** live under `RootDirectory` (the program's `/`); without it, no files exist. Paths are resolved lexically,
  and any path escaping the root returns `EACCES`—including `/..`, where Linux stays at `/`. Only when the root is
  `FileSystemRoot` does `/..` stay at `/` as on Linux. As with WASI, host symlinks are followed wherever they point:
  this is not a sandbox against a directory containing outbound symlinks. Directory descriptors store their path: if a
  directory is renamed or replaced by a symlink, `openat` resolves whatever currently occupies that path.
- **Trailing slashes** (`file/`, `file/.`) denote directories and return `ENOTDIR` for anything else per POSIX. Because
  the OS receives paths without trailing slashes, the host checks this itself. A trailing symlink is followed even for
  calls that otherwise operate on the link itself (`lstat`). Only directories can be created (`mkdir`) or renamed to a
  non-existent target via such a path.
- **Links** (`symlink`, `link`) create real filesystem links, and `unlink` and `rename` operate on symlinks themselves
  regardless of target. Because the OS resolves symlinks against host paths (which shift when directories are renamed),
  under a custom `RootDirectory` any symlink target starting with `/` (`/etc`) or containing `..` returns `EPERM` (which
  programs expect from filesystems without symlinks), preventing escape from the root. Under `FileSystemRoot` there is
  nothing to escape, so all symlinks are allowed. Windows restricts symlink creation to certain users (`EACCES`) and
  distinguishes directory symlinks from file symlinks based on the target at creation time: a symlink created before its
  target directory exists stays a file symlink permanently and cannot enter the directory (`stat` returns `EACCES`;
  `opendir` and `chdir` return `ENOTDIR`).
- **File modes** use OS permissions on Linux and macOS (`open`, `mkdir`, `chmod`). `umask` sets the process umask for
  standalone executables so child processes inherit it; elsewhere it is host-local (since the process umask affects all
  threads and .NET): the process umask applies until the program sets one, after which newly created files get the mask
  applied via a subsequent `chmod`. macOS has no way to read the process umask without setting it, so the host reads it
  from the mode of a temporary file (which gives a wrong umask if `TMPDIR` is on a file system without modes, such as
  exFAT). Windows tracks only the read-only attribute via `chmod` (not at creation time), and read-only files can
  still be renamed, replaced, and deleted here as on Linux. `access` delegates to the OS (checking only the read-only
  attribute on Windows). Extended attributes are unsupported (`ENOTSUP`).
- **File metadata (`stat`).** On Linux, `stat` uses `statx` (substituting the program's user as owner), preserving real
  device and inode numbers so programs detect hard links and identical files, and `lstat` identifies symlinks.
  Apple-silicon macOS (`stat`) and Windows (`GetFileInformationByHandleEx`) behave the same. Elsewhere—and with glibc
  before 2.28—inode numbers are synthesized from the path and symlinks are not distinguished.
- **File timestamps** (`utimensat`, backing `utimes` and `touch`) are set at the filesystem's native granularity
  (100 nanoseconds on Windows).
- **Open file offset and `O_APPEND`** are managed by the OS: the host uses OS calls that maintain them directly rather
  than tracking an offset itself. They are therefore shared across all holders of the open file, including other
  processes (such as shell commands sharing redirected output: `{ a; b; } > file`).
  - **Appending on Windows:** Windows also maintains a file offset, but has no open flag combining append-on-write with
    arbitrary-position reads, so the host tracks `O_APPEND` and requests append positioning on each write.
  - **`pread` and `pwrite` on Windows** move the file pointer and restore it afterward; threads in this process never
    see the move, though another process sharing the open file may.
  - **`pwrite` on an `O_APPEND` file** appends to EOF regardless of offset, matching Linux; because Windows and macOS
    would write at the given offset instead, the host writes via `write` and restores the offset. On macOS, another
    thread concurrently using that file's offset may observe the moved offset or have its `read`, `write`, or `lseek`
    update undone.
- **Named pipes** (`mkfifo`) use OS FIFOs with `O_NONBLOCK` support; `open` blocks waiting for the peer end while other
  threads in the program can open it.
  - **On macOS**, a signal that interrupts this wait makes the OS forget a peer that has just opened the pipe: the peer
    gets `SIGPIPE` or end-of-file, and `open` returns `EINTR`, even with `SA_RESTART`. .NET suspends threads for garbage
    collection with such a signal, after which the host would call `open` again and wait for another peer. The host
    therefore blocks signals during `open`. This delays no collection, because .NET does not wait for a thread in a
    system call. The program's own signals still interrupt the wait and can lose the peer, as in native macOS programs.
- **Standard streams backed by files** (`program < file > other`) appear as regular files with length, device/inode
  numbers, and seek offset (`lseek`), and can be mapped and locked whenever the process's own stream is a file.
  Caller-supplied streams (`StandardInput`, etc.) are sequential byte streams only. Process standard descriptors remain
  open when the program closes them. `stdout` and `stderr` redirected to the same open file (`> out 2>&1`) share offset
  and `O_APPEND`, including on Windows where the host checks whether both handles refer to one open file. For terminals
  and pipes, `fstat` reports OS metadata (on Windows, only identifying which of the two it is).
- **Duplicated descriptors** (`dup`, `dup2`, `dup3`, `fcntl` `F_DUPFD`) map multiple descriptor numbers to one host
  object, sharing file offset and `O_APPEND` over a single OS descriptor closed with the last reference. Standard
  streams use the same model, letting programs (such as shells) redirect `stdout` to a file and restore it. Closing any
  duplicate releases the process's POSIX locks on that file, per POSIX. Descriptors marked `FD_CLOEXEC` are omitted when
  spawning child programs ([Other programs](#other-programs)). Programs get Linux's maximum descriptor limit and may
  adjust `RLIMIT_NOFILE`.
- **`/dev` on Linux and macOS** uses the OS directory, but OS descriptor numbers belong to the host process rather than
  the program (OS `/dev/fd/5` may be an internal .NET file). Therefore `/dev/stdin`, `/dev/stdout`, `/dev/stderr`,
  `/dev/fd/N`, and (on Linux) `/proc/self/fd/N` resolve to the program's descriptor `N`, including after `dup2` or when
  C# code supplies a stream (`FindDescriptor`). They open with native OS semantics: reopening the file with a fresh
  offset on Linux, or `dup` on macOS; synthetic host descriptors always `dup`. Subpaths under a directory descriptor
  (`/proc/self/fd/5/name`) resolve through that directory's path, since another file—or that directory itself—may later
  occupy the number. `readlink` returns the open file's path as on Linux—including on macOS, which has no symlinks
  there—and resolves `/dev/stdout` (which points to `/proc/self/fd/1` on Linux). On macOS (Arm64), `/dev/shm` is the
  host's own directory instead ([Memory](#memory)). Under a custom `RootDirectory`, only what exists inside that
  directory is visible.
    - Symlinks to these paths (`FollowToDescriptor`) resolve to the program's descriptor on every symlink-following
      call: container images commonly symlink a server's `access.log` to `/dev/stdout`. Leaving resolution to the OS
      would hit the host process's descriptor, letting `truncate` corrupt a .NET file or JIT code memory. This adds one
      OS lookup per path (`stat` takes 1.6× longer: 0.9 µs vs 0.6 µs). Unresolvable symlink loops return `ELOOP` after
      40 steps and are never passed to the OS.
    - Symlinks to their parent directory (`ln -s /proc/self/fd here`, `here/5`; `/proc/self/root/proc/self/fd/5`,
      `TakeDescriptorBehindLink`) are handled too. Only all-digit filenames can be descriptor numbers, so other paths
      skip the check; numeric names add one check for whether the parent directory lies in `/proc`.
    - A symlink to a directory descriptor with a trailing subpath (`ln -s /proc/self/fd/5 here`, `here/name`) still
      resolves against the host process's descriptor—rarely a directory (`ENOTDIR`)—since intercepting it would require
      inspecting every intermediate component of every path. `openat` and `chdir` on `here` work. Everything else in
      `/proc/self` (`cwd`, `exe`) also reflects the host process.
    - In `posix_spawn`, opening one of these paths resolves against the parent program's descriptors, not changes made
      by earlier file actions (`adddup2`).
    - On macOS, the host queries open descriptors by descriptor number rather than by path (`HostKernel.DescriptorAt`).
      All processes share one vnode per descriptor number there: under concurrent `stat("/dev/fd/1")` calls, macOS
      occasionally reports another process's file type or not-found (3–5% of calls across 12 processes). Querying by
      descriptor also returns the file's real mode (as on Linux) rather than only open flags, and makes `truncate` work
      on writable descriptors where macOS refuses it by path.
- **Concurrent name-mutating calls** (`mkdir`, `unlink`, `rename`, `link`, `symlink`) are serialized across all programs
  in the process so only one thread succeeds on the same path. Linux and macOS guarantee this natively. Windows opens a
  file before renaming or deleting it, allowing two threads to both succeed (other processes on Windows can still
  observe this). Non-mutating calls do not wait on this lock.
- **Atomic replacement (`rename`)** never leaves the path missing for programs in this process. Windows briefly leaves
  neither file present—sometimes for 15 ms—even during single-step file replacement, and cannot atomically replace
  directories at all (requiring two steps). Therefore, on Windows, any lookup returning not-found while a `rename` is
  active waits for in-flight renames to finish and retries once; only other renames wait on it. Other processes may
  still observe a brief gap.
- **Replacing an open file (`rename`)**, as used by atomic rewrite patterns, works on Windows too: existing holders of
  the old file keep it. Because .NET's `File.Move` rejects this, the host calls the OS directly.
- **Replacing an empty directory (`rename`)** also works (which .NET's `Directory.Move` rejects). Linux and macOS call
  the OS directly. On Windows, the host temporarily renames the empty target directory before moving the source into
  place and deleting the temporary (`HostDirectory`), first confirming the target is neither the source itself nor
  inside it: because case (`inner` vs `INNER`), short names, and symlinks defeat path-string checks, identity is
  compared via filesystem file IDs (`GetFileInformationByHandleEx`), falling back to case-insensitive names only when
  IDs are unavailable. Case-only directory renames therefore work regardless of contents. If Windows rejects the move
  (e.g., an open file inside the directory), the empty directory's name is restored. Replacing a symlink with another
  symlink or file uses the same flow.
- **File space allocation and range syncing** are native only on Linux. `fallocate` allocates disk space on Linux so
  subsequent writes succeed; elsewhere it only extends the file size (all a program observes until the disk fills), and
  other flags (`FALLOC_FL_PUNCH_HOLE`, etc.) return `EOPNOTSUPP`, as on filesystems without support. `sync_file_range`
  starts range writeback on Linux; elsewhere it is a no-op unless the caller waits for completion, in which case the
  entire file is flushed.
- **`sendfile` and `copy_file_range`:** `sendfile` transfers through a host buffer to any descriptor type—provided for
  programs that require it (such as nginx's default configuration), saving a syscall though not a copy.
  `copy_file_range` delegates to Linux's native syscall when both descriptors support it (allowing block sharing on
  supporting filesystems) and falls back to buffered copying otherwise.
- **Filesystem statistics** (`statfs`, backing `statvfs` and `df`) report OS values. Linux identifies filesystem types
  by number while other OSes use names, so the host maps names to Linux's magic numbers (or 0). Windows queries
  `NtQueryVolumeInformationFile` directly because higher-level APIs require a volume path or mishandle network shares;
  it does not report total file counts, which are reported as 0 (as on some Linux filesystems). Pipes, sockets, and
  synthetic host descriptors report zero-capacity filesystems, matching Linux.

### File locks

- **POSIX file locks** (`fcntl` `F_SETLK`, `F_SETLKW`, `F_GETLK`, and open-file-description locks `F_OFD_SETLK`, etc.)
  use OS locks on Linux (x64 and Arm64), macOS (Arm64), and Windows against all other processes, in both address models.
  A SQLite database can thus be written concurrently by Rilica programs and native SQLite in both rollback-journal and
  write-ahead-log modes. Waiting for a lock does not block other threads, since another thread may need to release it.
  Locks follow POSIX rules: they belong to the whole process (so two SQLite instances in one process—one native, or two
  separate libraries—do not block each other) and are released when any descriptor for that file is closed in the
  process. SQLite handles its own descriptors and the host opens no extras, but C# code opening and closing the database
  file while in use (`File.ReadAllBytes`) drops SQLite's locks, just as with native SQLite. On other platforms every
  lock succeeds and none is reported held, which is valid only without concurrent external writers. Hosted programs get
  isolated per-run locks ([A program inside of an application](#a-program-inside-of-an-application)).
- **Whole-file locks (`flock`)** bind to the open file description (shared across all its descriptors) and are
  independent of `fcntl` locks. On Linux and macOS they delegate to the OS; on macOS the two lock types conflict, so
  taking both on one file fails the second with `EAGAIN`. Windows has no `flock`: Rilica programs emulate it across
  processes using a byte lock at offset 2<sup>63</sup> (past any real file), briefly releasing a read lock when
  upgrading to write as Linux does.
- **Windows lock differences.** Locks are taken at the exact file offsets requested so native Windows programs see them
  and SQLite locks identical ranges on both OSes. Because Windows locks belong to a handle and unlock only in exact
  matching ranges, the host tracks process-wide POSIX ranges and translates updates to OS locks. Remaining differences:
  reading or writing a range write-locked by another process—or writing a read-locked range—returns `EBUSY`; upgrading a
  read lock to write or partially unlocking a write lock briefly drops the lock, and if another process grabs it in that
  gap the call blocks until released (other threads keep running their locks meanwhile, and requests for the same range
  return `EAGAIN`); and `F_GETLK` on another process's lock reports the queried range with `l_pid = -1`. Blocking waits
  retry every 1 ms after a few initial attempts. Within the process, code opening the file outside the host (C# code or
  native SQLite) acts like an external process: it is blocked by host locks and does not release them on close.
- **.NET's internal file lock.** .NET takes an `flock` lock on every file it opens, which would block `flock`-using
  programs from locking files the program merely has open and prevent opening files locked by other processes. The host
  therefore opens files directly via the OS on Linux and macOS (`HostKernel.Open`). C# code holding a file open
  concurrently (with any `FileShare`) still blocks the program's `flock(LOCK_EX)` across processes and fails to open an
  `flock`-locked file. On macOS, where `flock` and `fcntl` conflict (unlike Linux), C# code opening an active database
  file interferes with `fcntl` locks too.

### Windows paths and console

- **Windows filesystem layout.** Windows has no single root directory, so programs given full filesystem access (such as
  self-starting libraries) use `LinuxSyscallHost.FileSystemRoot`. `/` lists drives, and `C:\Users\x` appears as
  `/C:/Users/x` (as returned by `getcwd`, `realpath`, and `readlink`). `/UNC/server/share` addresses network shares,
  `/tmp` (expected by C libraries) maps to the temporary directory (`TMP`, snapshotted on first lookup), `/dev`
  provides standard device entries, and `/etc`, `/home`, `/proc`, `/usr`, and `/var` contain only
  [what the host supplies](#files-that-linux-programs-expect) and [`/proc/self/auxv`](#process-information). Case
  sensitivity follows the filesystem. Except for `/proc/self/auxv`, none of these virtual paths exist under a custom
  `RootDirectory`.
- **`/dev` on Windows** provides `null`, `zero`, `full`, `random`, `urandom`, `tty`
  ([the console](#the-windows-console), or `ENXIO` if the process has none), `stdin`, `stdout`, and `stderr` (also as
  `fd/0`–`fd/2`), and `shm` for named memory ([Memory](#memory)). Opening `stdin`, `stdout`, or `stderr` duplicates
  (`dup`) the existing descriptor, as on macOS: `access_log /dev/stdout` writes after existing output, and open flags
  (`O_TRUNC`, `O_APPEND`, `O_NONBLOCK`) do not alter the existing descriptor. (Linux opens the underlying file anew and
  overwrites from offset 0.) `stat` reports the same metadata as `fstat`, and none of these entries can be created,
  renamed, or deleted. Other descriptors have no paths, since a descriptor may be someone else's connection and must not
  be reachable by path.
- **`/dev/null`, `zero`, `full`, `random`, and `urandom` on Windows.** Windows has only `NUL`, which answers many calls
  differently (`lseek`, `fsync`, `mmap`), so the host implements these devices (`DeviceFile`).
  - **Random devices:** Some programs need `/dev/urandom` even though the host has `getrandom`: Mbed TLS 3.6 calls
    `getrandom` only with glibc and reads `/dev/urandom` with musl. Both devices use the source of `getrandom`
    (`LinuxSyscallHost.Random`), never block, and discard what is written to them. On Linux and macOS, `Random` has no
    effect on them, because they are the system's own.
  - **As on Linux:** `stat` reports a character device with Linux's device number (some libraries check this before they
    trust `/dev/urandom`), the position is always 0, and `mmap` of `/dev/zero` returns anonymous pages.
  - **Differences from Linux:** Every lock on a device (`flock`, `fcntl`) is granted, even if another descriptor or
    program holds one. The other differences also exist on Linux and macOS, because the host does not distinguish the
    system's devices from files: `epoll` refuses `/dev/random` (`EPERM`), `poll` always reports it as writable, which
    Linux does only until its generator is ready, and the `ioctl` calls of both random devices (`RNDGETENTCNT`) fail
    (`ENOTTY`).
- **Windows-style paths** (`C:\data`, `..\x`) come from users and library callers, but untrusted input can carry the
  same text (a server appending a request path after checking for `..`, or `tar` extracting archive names). To a Linux
  program, `C:` and `..\x` are ordinary names. Windows syntax is therefore parsed only when its origin is known;
  otherwise these strings are treated as literal names that match no file (`ENOENT`) and cannot be created (`EINVAL`).
  - **Programs** (`LinuxSyscallHost.Run`, `--executable`) identify user-written paths from CLI arguments
    (`WindowsUser`). Because starting a server with `--key ..\tls\key.pem` does not grant clients access to
    `/..\tls\key.pem`, paths are translated to Linux syntax up front whenever possible so the host need not remember
    them.
    - Applies to path arguments, option values (`--file=C:\x`, `-oC:\x`), and `@`-prefixed arguments. Absolute paths
      are always converted (`C:\data` → `/C:/data`, `\\server\share` → `/UNC/server/share`) so the program recognizes
      them as absolute (`echo C:\x` prints `/C:/x`). Environment variables are converted the same way.
    - Relative paths (`..\x`) resemble regexes (`.\d`), so they are converted only when a matching file or directory
      exists (`../x`), or when the parent directory exists for a new file with an extension (`hls\a.m3u8`,
      `frames\%03d.png`), including relative to a directory named by another argument (`-p C:\www -c conf\my.conf`; the
      first few such arguments are checked).
    - Other arguments stay unchanged, since the program may extract a path (`if=C:\x`) or send the string elsewhere.
      Opening that exact text parses it as a Windows path. If it spans the whole argument or option value and does not
      escape the directory via `..`, derived names also work (`sub\x-journal`, or `sub\new/x` once `sub\new` exists).
    - A path escaping via `..` that did not exist at startup is recognized only verbatim, preventing clients from
      accessing neighboring files. Thus a program can create `..\out` but cannot open `..\out/x` (`EINVAL`), and SQLite
      can create `..\newdb` but not `..\newdb-journal`. Using `/` (`../out`) works as on Linux.
    - This recognition applies only while the program remains in its startup working directory without calling `chdir`
      (even to the same directory), as servers do before opening request paths. Prefixing that startup directory
      (`/C:/Users/x/..\data`) still works, as SQLite prepends it to relative paths.
    - Incomplete paths (`\`, `C:`, `..\`) and paths starting with a single `\` (typically escaped text) are not treated
      as paths.
    - Remaining caveat: **a server that never calls `chdir` and serves its startup directory** could serve a path passed
      with `\` inside a compound argument (`key=..\x`) or before the file existed, if requested verbatim. Write server
      arguments with `/` so the host needs no special tracking.
    - Paths read from config files or stdin are not treated as user-written; `/C:/data` works everywhere.
    - UNC shares are permitted only for servers named in CLI arguments, environment variables, or the startup directory,
      since Windows automatically sends user credentials to remote SMB servers.
    - CGI programs started by a web server (detected via `GATEWAY_INTERFACE`) carry client input in arguments and
      environment variables. Only absolute paths are translated to Linux syntax there; no filesystem probing runs and no
      UNC servers are trusted from them. (The same will apply to child programs started by this host, which may have
      validated arguments using Linux rules; Windows does not support spawning here yet.)
  - **Libraries** are called by C# code, which joins paths with `\` (`Path.Combine("data/db", "x.db")`). Accordingly, `\`
    separates path components throughout library paths except for `..\` after a `/`, and caller paths may be relative to
    the current directory. Callers passing untrusted names to a library should validate them first (as with any C# code)
    or supply a `RootDirectory`.
  - **Symlinks** (`symlink`) always use `/`; otherwise Windows would follow `..\..` from an archive.

  (`readlink` on a Windows-style path returns the Linux-style path as if it were a symlink, because `realpath` walks
  from `/` to `/` and would otherwise treat the entire string as a single component.)
- **`HOME`, `USER`, and `LOGNAME` on Windows** default to the values of `USERPROFILE` and `USERNAME`, because Windows
  does not set them and Linux programs look for their settings in `HOME`. This applies to standalone executables,
  self-starting libraries, and, by default, hosted programs.
- **Invalid Windows filenames** are rejected regardless of caller: alternate data streams (`file.txt:stream`),
  drive-relative paths (`C:file.txt`), drives outside the root, names containing `<>"|?*` or control characters, and
  names consisting only of dots and spaces.
- **Windows filename aliases.** Windows resolves `x.` and `x ` to `x`, `LONGDI~1` to `long directory`, and `con` to a
  device (in every directory before Windows 11). A server denying `/deny` does not recognize `/deny.` as the same file.
  The host therefore passes extended-length paths (`\\?\C:\data`) so Windows treats names literally and each file has
  one name (apart from filesystem case sensitivity). Short names in program arguments, library calls, or symlink targets
  are expanded to long names—unless the literal short name (`REPORT~1.TXT`) exists in the first directory. Elsewhere,
  short names return `ENOENT`. Creating files with names Windows would alias fails with `EINVAL` (`x.`, and `con` where
  it is a device), since other Windows programs could not even delete them. The host queries `Path.GetFullPath` because
  reserved names vary by Windows version: Windows 11 allows `con` and `con.txt` as ordinary files, though not `nul`.
  Exact `nul` from a user or C# caller maps to `/dev/null`.
- **Windows console encoding.** Windows consoles use UTF-16 while byte streams default to a non-UTF-8 code page. The
  host reads and writes console text directly (`ConsoleStream`, and `ConsoleTerminal` for input) so UTF-8 works
  regardless of code page and lines end with LF as on a terminal. Changing the console code page would be simpler, but
  it affects every program in the console window and persists after exit or termination.
  [WASI](runtime-and-wasi.md#the-host-of-wasi-rilicawasi) does the same.
- **Windows console ANSI escape sequences** (`ESC [1m` and other Linux terminal sequences) print as raw characters until
  `ENABLE_VIRTUAL_TERMINAL_PROCESSING` is enabled—another shared console setting. A program that
  [starts by itself](compiler-packaging.md#a-program-that-starts-by-itself) enables it lazily (`ConsoleEscapes`) on the
  first write containing ESC (leaving programs without escapes untouched) and restores it on normal exit, unhandled .NET
  exception, or Ctrl+C. Each write containing ESC re-checks the flag, because the first program to exit in a pipeline
  (`a | b`) restores the console while the other is still writing (a split sequence straddling that moment prints as raw
  characters). Changes made by other programs meanwhile are preserved. Killed processes or immediate aborts
  (`Environment.FailFast`, access violations) leave the console as-is. In a non-standalone process (a library host or
  caller-created host), the console belongs to the caller with no restore boundary, so the caller manages it. A custom
  host (`--main`) keeping the process alive on Ctrl+C must register its handler when `ProgramStart` supplies the host;
  handlers registered earlier run after console restoration, leaving later sequences raw. Consoles older than Windows 10
  lack the setting and print raw characters.

### Files that Linux programs expect

musl and many programs read facts about the system from fixed paths and assume that these files exist. Without them,
local time is UTC, the user has no name, and `getaddrinfo` does not know the service `http`. The host supplies these
files where the OS does not have them (`SuppliedFiles`). On Linux, programs see the system's own files, so nothing is
supplied there.

| Path | Supplied on | Contents |
|---|---|---|
| `/proc/self/exe` (also with the process ID) | Windows, macOS | A link to the executable file of the process: `app.exe`, or `dotnet` for a DLL |
| `/etc/localtime` | Windows | A link to the file of the local time zone in `/usr/share/zoneinfo` |
| `/usr/share/zoneinfo` | Windows | A file for each time zone |
| `/etc/passwd`, `/etc/group` | Windows | The user (1000), `root`, and `nobody` |
| `/etc/passwd` | macOS | The system's file, with a line for the program's user added |
| `/home/USER` | Windows | A link to the user's profile directory. It is the home directory in `/etc/passwd`, because the `:` of `/C:/Users/x` would end the field there |
| `/etc/hosts`, `/etc/protocols`, `/etc/services` | Windows | Windows's own files, from `System32\drivers\etc`. `hosts` also gets `localhost`, which Windows resolves without an entry |
| `/etc/resolv.conf` | Windows | The DNS servers of the active network interfaces, for programs that query them directly |
| `/var/tmp` | Windows | A link to `/tmp` |

- **Scope.** The files exist under `FileSystemRoot`, but not under a custom `RootDirectory` or a mount at `/`. A mount
  at one of the top-level directories (`/etc`) replaces everything supplied in it: with a mount at `/usr` or
  `/usr/share`, the target of `/etc/localtime` must be in the mounted files, or local time is UTC. A mount at the path
  of a supplied link (`/var/tmp`, `/home/USER`) replaces the link, and its target is unaffected. The files are generated
  when a program asks for them, and cannot be changed (`EROFS`).
- **Selection.** Only files without which programs fail or misbehave are supplied. Most of the others
  (`/etc/os-release`, `/proc/meminfo`, `/etc/mtab`) have a fallback in the programs that read them, or serve one kind of
  tool. They remain missing. CA certificates (`/etc/ssl/certs`) are not supplied either: a program that checks TLS
  certificates must be given a file with them (such as with `curl --cacert`).
- **Users on macOS.** The system's `/etc/passwd` lists only service accounts, and the others are in a directory service
  that musl does not query. When a program opens the file to read it, it gets a temporary copy with the line of the
  program's user added. `fstat` therefore reports another size, inode number, owner, and link count (0) than `stat`. If
  the copy cannot be made (`TMPDIR` is not writable), the program gets the system's file.
- **Time zones.** The files are generated from .NET's `TimeZoneInfo` (`TimeZoneFile`), so local times from 1970 on are
  the same as in .NET.
  - The names for `TZ` (`Asia/Tokyo`) come from Windows's ICU library (`icu.dll`, since Windows 10 version 1903 and
    Windows Server 2022). .NET's own conversion between Windows and IANA names is not available with invariant
    globalization, which standalone executables use. Without the library, only `/etc/localtime` and `UTC` exist. A few
    names have no Windows zone (such as `Asia/Urumqi` and `Antarctica/Troll`). musl uses UTC for a name without a file.
  - Windows does not have short names such as `EST`, so the host contains a table of them, by IANA name where places in
    one Windows zone differ (`Europe/London` and `Europe/Lisbon`). Zones that are not in the table use their offset
    (`+0545`), as many Linux zones do.
  - If automatic adjustment for daylight saving time is off in Windows, `/etc/localtime` leads to a file without it
    (`/usr/share/zoneinfo/localtime`). Zones that a program selects with `TZ` are not affected.
  - Windows has little history of time zones. Older local times can therefore differ from those on Linux, and times
    before 1970 use standard time.
  - musl maps these files with `MAP_SHARED`, which a linear-memory program on Windows cannot do. The host therefore
    gives programs a copy, which is the same for a file that never changes.

### Process information

- **Users.** Standalone executables and self-starting libraries run as the process's user on Linux and macOS (`getuid`,
  `getgroups`, `stat`, and `chown` delegate to the OS) and report the real process ID via `getpid` (on Windows too).
  Isolated programs and all Windows runs use a single non-root user (1000) who owns everything: `chown` to 1000
  succeeds, any other ID returns `EPERM`, and `getpid` returns 1. No program can change its user (`setuid` fails).
- **Priority and scheduling** (`nice`, `setpriority`, `pthread_setschedparam`). On Linux both apply per-thread despite
  documentation describing process scope, so standalone executables and self-starting libraries pass them to the OS
  using the OS thread ID (programs identify threads by .NET IDs, and each thread records its OS thread ID on entry).
  macOS sets priority process-wide with a lowest value of 20 (exposed as 19 to the program), so only standalone
  executables update the OS; libraries only store the value so other code in the process is not slowed down. Windows has
  six priority classes and no numeric scale: a standalone executable maps its value to the nearest class except the
  highest (which can starve user interaction) and reports back the stored value. On both Windows and macOS only normal
  scheduling is available; real-time policies return `EPERM`, as for an unprivileged user on Linux. `sched_setscheduler`
  and its three companion calls fail in musl itself (`ENOSYS`), since they would apply per-thread, and are marked
  unsupported.
- **Machine memory** (`sysinfo`, backing `sysconf(_SC_PHYS_PAGES)`) reports OS memory including container limits, as
  Linux does. Linear-memory programs see no more than their maximum memory size, since programs size buffers from total
  memory. Programs without the process environment do not see machine load or process counts.
- **Core dump limit (`RLIMIT_CORE`).** Servers and secret managers (`ssh-agent`, `gpg-agent`) set this to 0 at startup
  and some abort if refused. Standalone executables update the OS limit (inherited by child processes); other programs
  store it in the host. Other limits (memory, CPU time) would also constrain .NET and return `EPERM` unless set to their
  current values.
- **Hostname** (`gethostname`, `uname`) returns the OS hostname for programs sharing the process environment and
  `rilica` otherwise. Because external DNS does not know `rilica` while servers resolve their own hostname at startup,
  the host resolves it locally to `127.0.0.1` (`::1` when only IPv6 is requested), even without networking.
- **`/proc/self/auxv`** exposes the program's startup auxiliary vector (matching `getauxval`) on every OS, even under a
  custom `RootDirectory` without `/proc`. Libraries read it for CPU features (e.g., libdeflate for CRC-32 and Adler-32),
  whereas Linux's real file would expose the host CPU (x64 `cpuid` bits misread as AArch64, or an Arm CPU with
  instructions Rilica does not compile). It is accessible as `/proc/self/auxv`, via PID/TID paths, and through symlinks
  to those files or their parent directory (on Linux; elsewhere such symlinks are dangling); `stat` and directory
  listings omit it. Underneath is an anonymous read-only file (`memfd_create` on Linux, or an immediately deleted
  temporary file elsewhere).
- **Standard streams, clocks, random bytes, and sleep** default to the host process until overridden. A standard stream
  appears as a terminal when the process's stream is a terminal (enabling line buffering in musl), and has that
  [terminal's settings](#terminals). Writing to a broken pipe returns `EPIPE`, or terminates a program that [starts by
  itself](compiler-packaging.md#a-program-that-starts-by-itself). Standard input is read directly as requested without
  .NET's `Console` buffering full lines and hiding unread bytes from `poll`. `FIONREAD` on stdin returns `ENOTTY` unless
  it is a terminal (on Intel macOS, always). CPU time (`CLOCK_PROCESS_CPUTIME_ID` backing `clock`, thread CPU time,
  `getrusage`, `times`) and `getrusage` memory/resource stats report OS process totals, including .NET and other code in
  the process. Windows reports only peak memory and page faults (using process totals for threads too) and nothing for
  children. On macOS, all thread CPU time is reported as user time. When a `TimeProvider` is set, CPU time comes from it
  and the remaining metrics are 0 for deterministic runs.

### Terminals

Editors, pagers, and shells change their terminal settings (`termios`) to receive each key as it is pressed. On Linux
and Arm64 macOS, the host passes these requests (`ioctl`) to the operating system (`LinuxSyscallHost.Terminals.cs`,
`HostKernel.Terminals.cs`). On Linux, `less`, nano, vim, and busybox's `vi` show the same screens as their native
builds, including after a resize and after Ctrl+Z and `fg`. Windows consoles have only a few such settings, so the host
provides the rest ([The Windows console](#the-windows-console)). On Intel macOS, a program can only tell whether a
stream is a terminal.

This list describes Linux and macOS:

- **Which descriptors are terminals.** The process's standard streams, `/dev/tty`, and any terminal opened by path. On
  Linux programs can also create pseudo-terminals (`openpty`, `posix_openpt`). On macOS, `openpty`, `unlockpt`, and
  `ptsname` fail (`ENOTTY`), because musl's versions rely on Linux's `/dev/pts`. Streams supplied by a caller
  (`StandardInput`, etc.) are never terminals.
- **Settings belong to the terminal, not to the program.** As in a native program, they stay as the program left them
  when it ends, and other programs using the same terminal see them. The host restores nothing. For [hosted
  programs](#a-program-inside-of-an-application) and libraries, the terminal belongs to the application. A hosted
  program can always open it as `/dev/tty`; for a library, the caller's `RootDirectory` decides.
- **.NET must not touch the terminal.** The host bypasses `Console`, which changes the settings itself when it is first
  used for input. From the first `PosixSignalRegistration` on, .NET also restores the settings that it found at that
  point whenever the process continues after Ctrl+Z. The program would lose its own settings, or find them changed a
  moment after it set them. A standalone executable therefore registers for `SIGCONT` before any other signal and
  cancels .NET's action. In a library or a hosted program this is the application's concern.
- **Direct `read` and `write`.** On a terminal, `stdin`, `stdout`, and `stderr` are usually one open file. Programs rely
  on this and read keys from `stdout` or `stderr` when `stdin` is a pipe (`cat file | less`), so any of the three can be
  read and written. A write waits while output is paused (Ctrl+S).
- **`O_NONBLOCK` on a standard stream** applies to the program only. The host does not set it on the stream itself,
  because other processes share the open file. Instead, it opens the terminal a second time for the program's
  nonblocking calls. If it cannot (another user owns the terminal), it checks for input before a read, and writes may
  wait.
- **Background programs.** The OS sends `SIGTTIN` or `SIGTTOU` to a program that reads from or changes a terminal while
  another job is in the foreground, and sends it again each time the call is restarted. .NET reports signals only after
  the interrupted call has returned, and reports more than one for a call if another thread of the process took the
  first. The host therefore:
  - if the program blocks or ignores the signal, blocks it natively for the duration of the call, so the call succeeds
    (or a read fails with `EIO`), as on Linux;
  - if the program has a handler, installs .NET's handler without `SA_RESTART` for these two signals. The interrupted
    thread raises the signal in the program itself, and .NET's reports of it are dropped.

  A program that does none of these is stopped by the OS, as on Linux. One difference remains: if it has a handler for
  `SIGCONT` without `SA_RESTART`, an interrupted `tcsetattr` succeeds after `fg` instead of returning `EINTR`. The
  handler runs slightly later, so the next `read` returns `EINTR`.
- **Requests that affect the whole process** (`TIOCSCTTY`, `TIOCNOTTY`, and `TIOCSPGRP`, used by `tcsetpgrp`) work in
  standalone executables. In other programs they return `EPERM`, because the terminal and its foreground job are the
  application's. For the same reason, a terminal that such a program opens never becomes the controlling terminal of the
  process (`O_NOCTTY`): closing it would end the application with `SIGHUP`.
- **macOS differences.** `struct termios` has a different layout and different bit values, and speeds are plain numbers.
  `MacOSTerminals.cs` translates in both directions; macOS-only settings keep their values. `poll` cannot watch
  `/dev/tty` on macOS (it reports `POLLNVAL`), so the host reopens the terminal by its device path (such as
  `/dev/ttys003`). If a standard stream is `/dev/tty`, or the terminal cannot be reopened, the host checks it every 10
  ms instead. As in native macOS programs, `FIONREAD` reports typed bytes only once there are `VMIN` of them (Linux
  counts them at once), and a nonblocking write to paused output succeeds and is shown later (`EAGAIN` on Linux).
- **Not supported:** simulating typed input (`TIOCSTI`, which many Linux distributions disable), virtual console
  requests (`TIOCLINUX`, `TIOCCONS`), the interface that preceded POSIX (`TCGETA`), and `TIOCGPTPEER`. `TCGETS2` for
  arbitrary speeds works on Linux only. `forkpty` cannot work because it needs [`fork`](#other-programs).

### The Windows console

The host makes a console behave like a Linux terminal (`ConsoleTerminal.cs`). It sets the console's own modes where they
match a setting: Ctrl+C as a signal (`ISIG`), escape sequences for arrow and function keys, and line feeds that return
to the first column (`ONLCR`). It does the rest itself, as the Linux kernel does between the keyboard and a program
(`TerminalInput.cs`): lines, echo, editing keys, and the number of bytes or the time that a read waits for (`VMIN`,
`VTIME`). `less`, nano, and vim show the same screens as native builds on Linux, including after a resize.

- **Who edits a line.** With default settings, the console reads and edits the line itself (`ReadConsoleW`), because it
  offers more than Linux does (cursor keys, history). Only Ctrl+C can interrupt such a read, and it does not show
  whether a line is ready. If the program has a signal handler, uses `O_NONBLOCK`, or has changed how lines work or
  which keys edit or end them (such as `VERASE` and `VEOF`), the host therefore edits the line, with the keys that the
  settings name (by default those of Linux: Backspace, Ctrl+U, Ctrl+W, Ctrl+V, Ctrl+R). It also does so for a line that
  is typed while the program waits in `poll`. By default, both ways end the input at Ctrl+D, as on Linux, and at Ctrl+Z
  at the start of a line followed by Enter, as usual on Windows. In a line that the console edits, Ctrl+U, Ctrl+W,
  Ctrl+V, and Ctrl+R do not have these functions; Ctrl+U and Ctrl+W type a character.
- **When keys take effect.** The console keeps typed keys until the program reads or polls. Only then are they echoed
  and edited, with the settings of that moment, whereas Linux does this as they are typed. For example, a Backspace that
  was typed before a program switched to raw mode without `TCSAFLUSH` reaches that program as a character.
- **Modes are restored at the end.** All programs in a console window share its modes. If another program changes them,
  `tcgetattr` reports it, and modes that a program leaves changed also affect the shell and later programs. A standalone
  executable therefore restores them when it ends, at the same times as for [escape
  sequences](#windows-paths-and-console). After that, changes have no effect.
- **`TERM`** is `xterm-256color` if it is not set and `stdout` is a console, because Windows never sets it and programs
  would otherwise assume a terminal without cursor movement. (Hosted programs find only the variables that the
  application gives them.)
- **Window size.** Windows reports a resize only to a program that reads its input events. While a standalone executable
  handles, blocks, or waits for `SIGWINCH`, the host compares the size every 100 ms. `TIOCSWINSZ` fails (`EINVAL`)
  unless it sets the current size.
- **No job control.** The program is always in the foreground: `tcgetpgrp` and `tcgetsid` return its own process ID, and
  so do `getpgid` and `getsid` for itself. Ctrl+Z does not stop the program, and Ctrl+\\ does not send `SIGQUIT`
  (Ctrl+Break does), so `VSUSP` and `VQUIT` are unset and have no effect.
- **Limits.** Only Ctrl+C can be the interrupt key: with any other `VINTR`, no key interrupts. Ctrl+V before Ctrl+C does
  not make it a character. Of the input and output flags, only `ICRNL`, `INLCR`, `IGNCR`, `OPOST`, and `ONLCR` have an
  effect. `tcflow` succeeds but does not pause output, and no keys are set for that (`VSTOP`, `VSTART`). A line may be
  longer than the 4,095 bytes that Linux allows. `openpty` is not available.
- **Hosted programs and libraries** use the application's console if they have one of the process's standard streams
  (hosted programs have `stdout` and `stderr` by default) or open `/dev/tty`. They change its modes in the same way, but
  nothing restores these at their end.

### Threads

How a program starts them is described under
[Threads that the program starts](compiler-memory-and-calls.md#threads-that-the-program-starts).

**Stack size.** Each thread gets at least 8 MiB; otherwise `min(32 * requested, 256 MiB)`, or `requested` if larger.
musl defaults to 128 KiB and programs request as little as 16 KiB based on native code, whereas managed method frames
are larger (especially before tier-1 optimization) and the JIT itself uses the same stack. Unused stack pages consume
virtual address space rather than physical memory. Under a virtual memory limit (`ulimit -v`), each thread receives
`max(requested, 8 MiB)`: larger stacks would restrict thread count and eventually exhaust address space for .NET itself,
terminating the process. Deeply recursive threads may overflow there where native threads would not. If a larger stack
is refused for another reason — such as Linux `vm.overcommit_memory = 2`, which accounts unused pages — thread creation
retries once with `max(requested, 8 MiB)`; fewer threads can run than natively because earlier threads already hold
large stacks. Caller-allocated stacks (`pthread_attr_setstack`) are ignored except for their size.

**Linux distribution .NET builds.** On Linux distributions that build .NET against the system's libunwind (such as
Ubuntu 26.04; Microsoft's official build bundles its own copy), the process can crash with
`Internal CLR error. (0x80131506)` shortly after starting its first threads. This is not a program bug: libunwind 1.8
has a first-use initialization race triggered by the CLR when handling exceptions or performing on-stack replacement in
loops. To avoid it, the host throws and catches one exception before spawning the first thread
(`LinuxSyscallHost.UnwindOnce`), just as `rilica` does for itself. Without this workaround, 26 of 2,000 runs starting 16
threads simultaneously crashed; with it, none did. It takes about 1 ms and is skipped by single-threaded programs. In a
library, it is not guaranteed to prevent the race if application threads already exist (they can hit the same path
regardless of calling the library); applications running on affected builds that spawn many threads at once can throw
and catch an exception up front.

**Thread exit.** A thread finishes when its start function returns or `pthread_exit` is called at any depth. It runs
cleanup handlers and TLS key destructors, removes itself from musl's list, and wakes joiners. `pthread_exit` unwinds
using a .NET exception (`LinuxExitException`), as `exit` does in a non-process-owning program, so intervening C#
`finally` blocks run. If a caller-owned thread invokes `pthread_exit` inside a library, that exception propagates to the
caller and the thread keeps running.

**Program exit (hosted).** Calling `exit` on any thread, or returning from `main`, terminates the program and causes
`Run` to return the exit code. If the initial thread calls `pthread_exit`, other threads continue and the program exits
when the last thread finishes. .NET threads cannot be killed externally: threads waiting on another thread or a timer
wake and exit immediately, while others exit at their next syscall or [signal](#signals) check. A thread blocked in a
read or accept exits once that completes, and a pure compute loop never exits; program resources stay alive until the
last thread finishes (`LinuxSyscallHost._users`), even after the host is disposed. Unhandled faults on a thread (traps,
null dereferences) surface as exceptions from `Run`.

**Program exit (standalone process, `--executable`, `--main`).** Linux terminates all threads simultaneously, so native
threads may safely access `main`'s stack until exit without joining before `main` calls `exit`. Under .NET, compute
threads continue running for several milliseconds during process shutdown. Therefore no thread unwinds or exits: the
exiting thread and any thread making a subsequent syscall park in place (`HostProcess.Stay`), while the process's
initial thread — which waits exclusively for this — resumes with the exit code (`HostProcess.End`). `ProgramStart.Run`
returns that exit code regardless of which thread or signal ended the program, allowing custom hosts to run post-exit
code (errors flushing host streams on shutdown throw there). (Parked threads and their stack reservations persist for
the lifetime of the process, even if a custom host continues running.) Intervening C# callbacks that call into `exit` do
not run `finally` blocks, matching `Environment.Exit`. A fault on any thread terminates the process immediately with
that thread's stack trace.

**Library threads.** Threads spawned by a library do not belong to any export call: they continue running after the
export returns, as natively, until they exit on their own or the host is disposed. They are background threads and do
not keep the process alive. Calling `exit` or faulting on them raises an unhandled exception and terminates the process.

**Thread cancellation** (`pthread_cancel`) uses musl's own [signal](#signals) (`SIGCANCEL`) to interrupt blocking waits.
Natively, musl's handler inspects the instruction pointer to determine whether the thread is at a POSIX cancellation
point; here, `syscall_cp.c` calls the handler directly and passes a flag instead of an address. Non-cancellation calls
(such as `fread`, or any call while cancellation is disabled) and calls that have already returned partial data continue
so read data is not lost; the next cancellation point terminates the thread. Asynchronous cancellation
(`PTHREAD_CANCEL_ASYNCHRONOUS`) takes effect at the next signal check, since a managed method cannot be asynchronously
interrupted.

**Thread identity and scheduling.** `gettid` derives from .NET's `ManagedThreadId`; the initial thread of a standalone
process uses the process PID, matching programs that check for the main thread that way. Setting the calling thread's
name (`prctl`, `pthread_setname_np`) also sets the .NET thread's name for debuggers; naming another thread relies on
`/proc`, which is not available. Available CPU count (`sched_getaffinity`, `sysconf`, `nproc`) matches what .NET
reports. The current CPU can be queried but not pinned, and scheduling is [left to the OS](#process-information). Each
thread inherits its parent's [signal](#signals) mask.

CPython's `threading`, `queue`, and thread-local test suites pass as natively except for tests calling `fork` or
`setrlimit`. So do the FFmpeg CLI with threads, llama.cpp, Valkey with four I/O threads, and libuv's thread pool.
[Threads and locks](../programs-benchmark.md#threads-and-locks) has measurements.

How the host supports musl's threads:

- **Futexes** back musl's locks: `FUTEX_WAIT` returns when woken, on timeout, or immediately if the word differs from
  the expected value, without missing wakes between check and wait (`AtomicWaiters`, keyed by address and also used by
  WebAssembly threads). A wake therefore does not reach a thread that waits on a second mapping of the same memory at
  another address. `FUTEX_REQUEUE` (used by `pthread_cond_broadcast`) wakes threads instead so they recheck and wait on
  the target address. In linear-memory programs, wakes affect no one, and an untimed wait throws an exception rather
  than hanging forever. Rust's standard library locks wait via `FUTEX_WAIT_BITSET` with an absolute clock deadline. The
  remaining duration is computed once at wait start, so wall-clock adjustments (`FUTEX_CLOCK_REALTIME`) do not shift an
  in-progress wait as they would on Linux.
- **Per-thread library storage (`RILICA_THREAD_AREA`)** uses native memory: 240 bytes, plus 1 KiB in libraries using
  `pthread_key_create`. Because .NET provides no thread-exit notification, a thread-static slot holds an object whose
  finalizer frees the memory once the thread exits and GC collects it; running 50,000 sequential threads keeps memory
  usage at the same level as 20,000.
- **Process-wide memory barrier (`membarrier`)** calls .NET's `Interlocked.MemoryBarrierProcessWide`. musl's fallback
  signals every thread and waits for all to handle it, which a compute-bound thread here only does at its next syscall.

### Signals

Programs can run handlers for self-sent signals (`raise`, `kill`, `pthread_kill`, `sigqueue`), timers (`setitimer`,
`alarm`), and broken pipes (`SIGPIPE`), as well as block signals, wait for them (`sigsuspend`, `sigtimedwait`), read
them from a descriptor (`signalfd`), and be terminated by them. This works in both address models on Linux, macOS, and
Windows alike: the host implements these signals itself instead of using OS signals. In a standalone executable, signals
sent to the process from outside are delivered the same way
([Signals of other processes](#signals-of-other-processes)). Programs can also send signals to other processes
([Other programs](#other-programs)).

**Handlers run at syscall boundaries:** before a syscall executes, while it blocks, or when it returns. Nothing can
preempt a .NET method mid-execution to invoke another. Incoming signals are recorded (`LinuxSyscallHost.Raise`),
waiting threads are woken, and compute-bound threads pick them up at their next syscall.

**And on reads of variables a handler may write.** A compute loop polling a handler flag (`while (!stop) step();`, such
as a database timeout check) issues no syscalls. Under C rules, handlers only communicate with other code through
`volatile sig_atomic_t` or atomic variables. The compiler therefore inserts a check before every read of a volatile or
atomic variable of any type (`SignalLooks`, excluding local variables whose address does not escape), calling
`__rilica_look_for_signals` in `sigaction.c`. That function checks a library counter—whose address the host receives
with the first handler and updates whenever a signal arrives for a thread other than the sender—and issues a no-op
syscall only when non-zero. Programs without `sigaction` get no instrumentation. When present, the counter is checked
inline (a load and a not-taken branch) and the function is called only when non-zero, adding no measurable cost to
PostgreSQL queries. (The helper is small enough for the JIT to inline, though in large methods the JIT stops inlining
once its budget is exhausted; Lua reads such a variable on every function call and return, and one-eighth of `fib`'s
runtime went to these calls.) Checks are not placed in every loop because that would penalize tight loops and C already
requires volatile or atomic accesses for signal visibility. (Consequently, a loop making no syscalls and reading no
volatile or atomic variables—such as `for (;;) { }`—will not stop even if a handler would terminate the program.)

Machine code carries no volatile annotations, so lifted code inserts checks before loop-waiting loads
([Other threads and the system in machine code](aarch64.md#other-threads-and-the-system-in-machine-code)).

All threads share one counter, and the first thread to observe it may not be the signal's target. The counter therefore
stays non-zero until no thread has a pending signal, and each thread records the last counter value it checked
(`signals_seen`). If the target thread neither makes syscalls nor reads volatile/atomic variables, a pending signal can
linger; until then, volatile/atomic reads on other threads cost 2–5 ns extra instead of a 150 ns syscall each time. The
counter also stays set when the program exits so compute-bound threads terminate at their next check. A host thread
newly entering a library skips checking until its first syscall, since it has no signals pending before then.

**The library dispatches handlers.** The host cannot call them directly: handler addresses are program pointers whose
signatures are known only to the compiler. Instead, the host returns a sentinel value (`RILICA_SIGNAL`) from the
syscall, and musl (`eng/musl/src/signal/sigaction.c`) queries which handler to run, calls it via
`rilica.call.by.registers`, reports completion to the host, and then returns the syscall result or restarts the syscall.
Programs never referencing `sigaction` pay only two comparisons per syscall. musl advertises this support via a fifth
argument to `rt_sigaction`, including when a program calls `rt_sigaction` directly (`syscall`, `svc`), so those
handlers run too. Handlers from callers without this support fail with `ENOSYS`: programs without musl never receive
`RILICA_SIGNAL`, and programs with musl that never reference `sigaction` omit the dispatch code. Referencing
`sigaction` anywhere enables it; it is not linked unconditionally with `syscall` because enabling it adds signal checks
to every volatile and atomic read.

**Linux-compatible semantics.** Each thread has its own signal mask and directed pending signals.

- **Choice of thread.** Process-directed signals go to one unblocked thread: one waiting specifically for that signal
  (`sigwait`), otherwise the oldest waiting thread, or the sender. That thread is woken and other threads leave the
  signal for it (`ThreadGroup.LeaveTo`) in case they finish a syscall before it wakes (otherwise a main thread waiting
  in `while (!got) pause();` would stay blocked if the sender ran the handler). If no wakeable thread is waiting (all
  are computing or blocked in a caller-supplied stream), the first thread to check takes it, and any thread about to
  wait wakes immediately (closing the race where a thread checked just before blocking). A thread that consumes one
  signal and stops accepting others (via `sigwait` or its handler's mask) leaves remaining signals to other threads.
- **Queueing and order.** Signals below 32 coalesce if delivered twice before handling; signals 32 and above queue. When
  multiple signals are pending, the highest-numbered handler runs first, matching Linux's nested handler order.
- **Masks.** While a handler runs, its own signal and `sa_mask` are blocked; `SA_NODEFER`, `SA_RESETHAND`, and
  `SA_SIGINFO` behave as specified, and changes to `uc_sigmask` become the mask on return. Calls with temporary masks
  (`ppoll`, `pselect`, `epoll_pwait`, `sigsuspend`) apply them only for the wait.
- **Interrupted calls** that transferred partial data return the byte count; otherwise they return `EINTR`, or restart
  under `SA_RESTART` where Linux restarts them (reads, writes, connects, file locks, named-pipe `open`, `wait*`, and
  untimed futexes restart; `poll`, `select`, `epoll`, sleeps, and timed sockets with `SO_RCVTIMEO`—or `SO_SNDTIMEO` for
  sends and connects—do not).
- **Unhandled fatal signals** that the program sends to itself terminate it with `128 + signal` (even while computing in
  a standalone process); those from other processes are described under
  [Signals of other processes](#signals-of-other-processes).
- **Stop signals** (`SIGTSTP`, `SIGSTOP`, `SIGTTIN`, `SIGTTOU`) stop the whole process of a standalone executable on
  Linux and Arm64 macOS, and are rejected elsewhere.

**Interrupting OS waits** (`SystemWait`, `WaitInterruption`). Managed waits (futexes, sleeps, emulated host descriptors)
wake directly; blocking OS calls (`read`, `poll`, `flock` on OS descriptors on Linux and macOS) require an OS signal to
interrupt. On the first wakeup, the host claims an unused OS signal (`SIGSTKFLT` on Linux, or a real-time signal if in
use; `SIGEMT` on macOS) with C's `abs` as its handler—a native handler must be machine code runnable anywhere on a
thread, which no managed method is, and `abs` safely inspects its argument and returns. Without `SA_RESTART`, the
blocked call fails with `EINTR`. Two races are handled:

- A signal arriving just before the thread enters the OS call would miss it. The thread therefore publishes entry,
  checks afterward for pending signals, and is re-signaled after 100 µs or 1 ms and then every few milliseconds until it
  sees why. Already-pending signals do not prevent entering the call: Linux only interrupts actual waits and completes
  non-blocking work regardless, so writing to a pipe with room never returns `EINTR`. `poll` and similar calls check
  once first.
- A signal arriving just after the OS call returns could interrupt an unrelated application call. A leaving thread
  therefore waits for any active signaler and issues a no-op syscall to absorb the signal before returning.

A thread that wakes with nothing to handle retries the interrupted call, as Linux does—including `connect` (network
attempts continue in the background while the retry waits, whereas Unix-domain sockets wait for space in the peer's
listen queue and `poll` would immediately report connected). Because OS socket timeouts (`SO_RCVTIMEO`) reset on each
call, threads are not woken for blocked signals.

A native thread calling a library while blocking the wakeup signal cannot be woken, and native code resetting that
signal back to its default action after the host claims it causes the next wakeup to terminate the process. On Windows,
emulated descriptors and locks check for interruption directly; console and pipe reads check every 10 ms once the
program installs a handler. If a wait on an emulated descriptor would re-wait (because arriving data was insufficient or
taken by another thread) while a signal is pending, it checks once more and then exits.

**Timers** run on .NET's clock via a dedicated host thread (`DueWork`), not the thread pool (which CPU-bound program
threads would starve). The thread starts on the first timer set.

**Signal descriptors** (`signalfd`, `SignalQueue`) do not store signals separately: signals remain pending until
consumed by `read`, `sigwaitinfo`, or a handler. Readiness for `poll`, `select`, and `epoll` is backed by a counter
(`eventfd`, native on Linux and emulated elsewhere) so polling logic needs no signal awareness. The host keeps the
counter non-zero while matching signals are pending and refreshes it whenever a signal arrives (incrementing again for
arrivals while others are pending, triggering `EPOLLET`) or is consumed.

**Faulting instructions** raise signals natively. `__rilica_fault(signal, code)` handles instructions known to fault at
compile time: the handler runs immediately, allowing CPU-probing programs to recover via `siglongjmp`. If the handler
returns, none is installed, or the signal is blocked, the program exits with an exception. Accesses to unmapped
addresses remain .NET exceptions.

**Limitations:**

- Loops that neither make syscalls nor read volatile or atomic variables are never interrupted, even by a handler that
  jumps out via `siglongjmp`.
- CPU-time timers (`ITIMER_VIRTUAL`, `ITIMER_PROF`) and `timer_create` return `ENOSYS`.
- On Windows, timers align to the system clock tick (15.6 ms unless the process raises resolution), so signals may be
  late by up to a tick (or more under load) and a 10 ms timer fires only at that interval.
- Handlers run on the thread's existing stack (`sigaltstack` is recorded and reported back). Registers in `uc_mcontext`
  are 0.
- Writes to `stdout` are not interrupted.
- Signals prefer waiting threads over compute-bound threads, whereas Linux prefers the main thread (which would handle
  it later here).
- A `signalfd` reports readable to all threads once any thread-directed signal arrives (`pthread_kill`), whereas Linux
  marks it readable only for the target thread. A `read` by another thread blocks or returns `EAGAIN`, so another thread
  re-entering `epoll_wait` or `poll` wakes immediately in a busy loop until the target thread reads its signal.

#### Signals of other processes

`kill`, Ctrl+C, Ctrl+Z, terminal resizes (`SIGWINCH`), and child exits (`SIGCHLD`) are OS signals sent to the process.
A standalone executable (`--executable`, `--main`) is the whole process, so they are meant for it. .NET installs a
native handler that is safe to run anywhere and reports each signal on one of its own threads
(`PosixSignalRegistration`), about 0.1 ms after it was sent. The host then raises it in the program as if the program
had sent it itself, so everything above applies (`LinuxSyscallHost.OutsideSignals.cs`, `HostKernel.Signals.cs`). This
is supported on Linux, Arm64 macOS, and, for console events, Windows. On Intel macOS the process keeps its default
behavior: `kill` and Ctrl+C terminate it without running a handler.

- **Only signals the program has expressed interest in are intercepted:** those it handles, blocks (including through
  `sa_mask` while a handler runs, or the temporary mask of `sigsuspend` or `ppoll`), waits for (`sigwait`), or reads
  from a `signalfd`. For all others the process keeps its previous behavior, so a program that never touches signals
  still terminates on Ctrl+C immediately, even while computing. (A program with a `SIGINT` handler keeps running in a
  loop that makes no syscalls and reads no volatile variables, where a native handler would run.) musl briefly blocks
  all signals when starting a thread and flags that call as its own (`eng/musl/src/signal/block.c`); otherwise every
  threaded program would intercept all signals.
- **The host sets OS signal actions itself** (`sigaction`). .NET cannot ignore a signal, and does not install its
  handler for one that was ignored at startup, so a program launched by `nohup` that installs a `SIGHUP` handler would
  never have it called. The host installs .NET's own handler, copied from `SIGCONT`, where it is always present. That
  .NET uses one handler for all signals is an implementation detail of .NET 10 and 11; a test fails if a later version
  changes it.
- **Signals blocked at startup** stay blocked by the OS until the program unblocks them or expresses interest in them.
  OS signal masks are per-thread, so the host unblocks these signals on a dedicated thread that lives as long as the
  process. If a program thread unblocked them and later exited, every remaining thread would still block them. On macOS,
  a signal that all threads block is queued on the process's main thread only. The program runs on another thread, so
  the host unblocks such signals as soon as the program starts.
- **Unhandled fatal signals terminate the process by the signal itself**, even if the signal was blocked and pending
  first, so the parent process sees which signal ended the program. (Self-sent signals exit with `128 + signal`.) A
  signal arriving after the program has ended, while .NET shuts down, terminates the process only if it is still
  running one second later.
- **Self-stopping programs** stop with all their threads. A program that changes terminal settings handles Ctrl+Z,
  restores the terminal, then triggers the default action (`raise(SIGTSTP)`), and resumes from there on `SIGCONT`.
- **`SIGCHLD`** reports which child exited or stopped, and how (`si_pid`, `si_status`). .NET only reports that the
  signal arrived, so the host checks each child the program started (`waitid` with `WNOWAIT`, which leaves its state
  unconsumed). On Linux the handler has run by the time `waitpid` returns, but .NET may report the signal later. If a
  wait returns a status change that has not been reported yet, the host raises `SIGCHLD` itself and drops .NET's later
  report.
- **Hosted programs and libraries** receive none of these signals: they belong to the application, which [sends a
  program its own](#a-program-inside-of-an-application). The exception is `SIGCHLD` for children they started
  themselves (`StartsProcesses`).
- **The Windows console** provides four equivalents: Ctrl+C (`SIGINT`), Ctrl+Break (`SIGQUIT`), closing the window
  (`SIGHUP`), and system shutdown (`SIGTERM`). After the last two, Windows terminates the process as soon as the
  notification returns, or after a few seconds. The host therefore does not return from it, leaving the program that
  time to exit. Windows has no way for another process to send these signals. `SIGWINCH` comes from
  [the host](#the-windows-console), which watches the window size.

Differences from native behavior:

- **Some signals never reach a handler** because .NET or the host needs them: fault signals and `SIGABRT` sent by
  another process, `SIGPIPE` (raised only by the program's own writes to a broken pipe), `SIGSTKFLT`, real-time
  signals, and `SIGUSR1` on macOS.
- **The sender is unknown:** `si_pid` is 0, which Linux uses for a process outside the program's PID namespace, and
  `si_uid` is the user of the program's own process.
- **Delivery is asynchronous.** A program that has a command signal it (`system("kill -USR1 $PPID")`) may continue
  briefly before its handler runs. If it unblocks a pending signal in that interval, its handler runs twice where Linux
  would have merged the two signals into one.
- **`SIGCHLD` sent by another process** via `kill` is dropped once the program has started any children, because it
  reports nothing about them. `SA_NOCLDWAIT` has no effect; the program must reap its children.
- **Characters typed before Ctrl+C** in a Windows console remain in the input if the program was not reading or polling
  at that time ([when keys take effect](#the-windows-console)). Linux discards them.
- **Signals in quick succession may coalesce.** Linux also coalesces `SIGCHLD`, so programs reap in a loop (`waitpid`
  with `WNOHANG`). State changes of a child that has since exited (stopped, continued) may go unreported.
- **Signals within a millisecond of each other may be reordered**, because .NET reports each on a separate thread. A
  program that blocks `SIGTSTP` may stop when it unblocks it even though `SIGCONT` followed immediately.
- **On macOS, a signal blocked at startup is lost** if it arrives before the program starts running, because it stays
  queued on the main thread.

### Sockets, and what waits for them

Sockets, pipes, counters (`eventfd`), timers (`timerfd`), `poll`, `select`, and `epoll` are supported on Linux, Windows,
and macOS (Arm64) in both address models, and file watching (`inotify`) on Linux. On Linux they use native OS
descriptors; on Windows and macOS the host emulates Linux semantics over OS primitives
([Where the system is not Linux](#where-the-system-is-not-linux)). A hosted program can also use
[an in-process network](#a-network-inside-of-an-application).

**On Linux** (x64 and Arm64), calls pass straight through. Unlike regular files (where one .NET object backs all
duplicated descriptors), each of these descriptors maps directly to an OS descriptor—including after `dup`—and syscalls
translate only the descriptor number. Programs therefore get exact kernel behavior for shared `O_NONBLOCK`, `epoll`
lifetime when one duplicate closes, `EPOLLET` edge notifications, and half-closed connections. Reimplementing this over
.NET's `Socket` would require recreating all of that and does not expose what `epoll` needs. AArch64 and x64 share
almost all constants and structs for these calls, except `struct epoll_event` (12 bytes on x64, with `data` at offset 4)
and a few `open` flag values.

**Timers (`timerfd`)** use the host's clocks. A program's monotonic clock starts at 0 with its host, so the host
converts absolute times (`TFD_TIMER_ABSTIME`) on it to the OS's clock. Absolute times of `CLOCK_REALTIME` are passed
unchanged, which keeps `TFD_TIMER_CANCEL_ON_SET` working on Linux. `CLOCK_REALTIME_ALARM` and `CLOCK_BOOTTIME_ALARM`
return `EPERM`, as they do for unprivileged programs. `CLOCK_BOOTTIME` is the same as `CLOCK_MONOTONIC`, also for
`clock_gettime`, so it does not count the time that the machine is suspended.

**File watching (`inotify`)** is supported only on Linux. Elsewhere `inotify_init1` returns `ENOSYS`: neither Windows
nor macOS reports opens, reads, and closes, and a program that expects these events would wait forever, while one
without `inotify` can check the files periodically. Removing a directory inside a watched one also reports that it was
opened and read, because the host looks into it first.

Exceptions to direct passthrough:

- **Closed descriptors leave epolls immediately.** Linux removes an open file from epolls only when every process has
  closed it. Because spawned child processes briefly inherit descriptors before `exec`—and the host application or other
  programs in the process spawn processes unknown to this program—an `epoll` could report a closed connection with a
  dangling user pointer. The host therefore deregisters descriptors from its epolls before closing the last reference
  (`KernelDescriptor.Close`). Three cases stay with Linux (and can fire while another process or the application holds a
  copy): a watched descriptor duplicated with `dup` and closed before its copy (which cannot be removed via the other
  number), a duplicated epoll whose original descriptor is closed, and real host `stdin` (which stays open in the
  application).
- **Network access is opt-in.** `LinuxSyscallHost.HasNetwork` defaults to `false` on caller-created hosts, just as files
  require `RootDirectory`. When `false`, all non-`AF_UNIX` sockets, abstract `AF_UNIX` names (visible to every process,
  including Linux's auto-bound names and `SO_PASSCRED`), network interface ioctls (`SIOCGIFHWADDR`, etc.), and name
  lookups (below) fail with `EACCES` (logged once to `Log`). Local IPC remains available: `socketpair`, pipes,
  `eventfd`, and path-based `AF_UNIX` sockets under `RootDirectory`. Path-based sockets also work when an external
  service listens there (e.g., a container engine when rooted at `/`) without enabling networking. Self-starting
  libraries (`LibraryStart`) and standalone executables (`--executable`) enable networking alongside process files;
  `eng/bench/programs/musl-run` takes `--network`.
- **`AF_UNIX` socket paths** resolve like regular files under `RootDirectory`: `bind` creates the socket under the root,
  and paths escaping the root are refused. When the host path exceeds the 107-byte address limit (common in test and
  container directories), it is addressed through its parent directory (`/proc/self/fd/N/name`). `getsockname` returns
  the path string the program passed to `bind`, and peer addresses outside the root are returned unnamed.
- **Blocking waits run outside the host lock**, letting one library thread wait for connections while others continue.
  Internal .NET signals never interrupt a program's wait (the call restarts with the remaining timeout); program signals
  do ([Signals](#signals)).
- **Polling accepts all descriptor types.** OS descriptors and process standard streams are polled via the OS; regular
  files are always ready for reading and writing (and rejected by `epoll_ctl` with `EPERM`, matching Linux).
  Caller-supplied standard streams (`LinuxSyscallHost.StandardInput`) are also treated as ready, since nothing indicates
  whether a read would block.
- **Waiting on nothing** (`poll` with no descriptors and no timeout—musl's `pause`) and `read` on `signalfd` finish when
  a signal arrives. When nothing can deliver one (the sole thread of a non-standalone program with no timer set), they
  return `ENOSYS` instead of hanging forever.
- **Broken-pipe signals** are handled by the host. OS `SIGPIPE` would terminate the host process rather than the
  program, so socket sends pass `MSG_NOSIGNAL` and .NET ignores `SIGPIPE` for pipes. A program with a handler runs it;
  otherwise it receives `EPIPE`, except a program that
  [starts by itself](compiler-packaging.md#a-program-that-starts-by-itself) and owns the process, which exits as if
  killed by the signal.
- **No descriptor passing (`SCM_RIGHTS`):** sending returns `ENOTSUP`, and received descriptors are closed with
  `MSG_CTRUNC` reported to the program. Descriptor numbers belong to the program and nothing has required this yet.
- **Allowlisted socket options only.** Some options carry pointers or descriptors (`SO_ATTACH_FILTER`,
  `TCP_ZEROCOPY_RECEIVE`, iptables options) that the kernel would dereference outside program memory. Only known safe
  options pass through; all others return `ENOPROTOOPT`.

**Host name resolution** (`getaddrinfo`, `gethostbyname`, `getnameinfo`) is handled in userspace on Linux: musl reads
`/etc/hosts` and `/etc/resolv.conf` and queries DNS servers over UDP. Windows's resolver knows more than these files can
express (VPN rules, local names), even where [the host supplies them](#files-that-linux-programs-expect). For a name
that is not in `/etc/hosts`, musl therefore queries the host before any DNS server (`eng/musl/src/network`) via two
synthetic syscalls (`RILICA_FIND_ADDRESSES`, `RILICA_FIND_NAME`), backed by .NET's `Dns` (`SystemNames`). Which resolver
runs depends on the program's root:

| The program's root (`RootDirectory`) | Who looks a name up |
|---|---|
| A directory with an `/etc/resolv.conf` in it, or `/` of Linux where there is one | musl, as natively |
| A directory without one, or no root | The system |
| All files of Windows or of macOS (`FileSystemRoot`) | The system |

**`RootDirectory` does not disable networking; only `HasNetwork` does.** With `HasNetwork`, a program in a directory
without `/etc/resolv.conf` resolves any name the host can, including corporate network names.

- `/etc/hosts` under `RootDirectory` takes precedence over both resolvers. With `FileSystemRoot` on Windows, it is
  Windows's own hosts file. Without that root, only the OS resolver consults Windows's file.
- On Linux, programs resolve names just like native musl binaries. macOS also has an `/etc/resolv.conf`, but its header
  notes most programs do not use it (`scutil --dns` shows the real configuration): `.local` names and split-DNS VPN
  servers are not resolved through it.
- Without `HasNetwork`, lookups fail with `EAI_SYSTEM` (`EACCES`), matching what musl returns when socket creation is
  refused; `/etc/hosts` entries still resolve.
- OS resolver results preserve OS address ordering; musl sorts DNS server responses itself.
- Blocking lookups run outside the host lock so other threads are not delayed.
- Signals do not interrupt OS lookups: handlers run at the next syscall, so programs timing out lookups with `alarm` and
  `siglongjmp` only jump after the OS answers or gives up.
- Raw DNS record queries (`res_query`, `res_search`) remain purely in musl, querying `127.0.0.1` when no config file
  lists a server. On Windows, [the host supplies](#files-that-linux-programs-expect) `/etc/resolv.conf`, and
  `/etc/services` for service names (`http` for 80).

nginx (HTTP, HTTP/2, reverse proxy, `sendfile`), Valkey, curl, BusyBox's `sh`, `wget`, and `nc`, and the libuv test
suite have been run on it. Of the 413 libuv 1.51.0 tests that pass natively, 356 pass here (2026-12-31), including all
that watch files. The others start processes with `fork`, pass descriptors to another process, or need CPU affinity,
`setgid`, or the title and path of the native process. Servers requiring `fork` must be configured single-process (e.g.,
nginx `master_process off`).

### Other programs

Programs can spawn child processes on Linux (x64 and Arm64) and macOS (Arm64) via `posix_spawn` and the libc functions
built on it (`posix_spawnp`, `system`, `popen`). Children run concurrently as they would beside a native program; the
parent can wait on them (`wait4`, `waitid`), send signals (`kill`), and query their process groups and sessions
(`getpgid`, `getsid`). On Windows, spawning returns `ENOSYS`. Programs that an application registers in a file system
run inside its process instead, on every OS ([Programs as files](#programs-as-files)).

**Why not `fork`.** The process belongs to .NET, and forking copies only the calling thread—leaving behind GC threads,
JIT threads, and any thread holding a runtime lock. `fork`, `vfork`, and functions built on them (`daemon`) therefore
remain unsupported, along with programs spawning children via `fork` and `execve`: shell pipelines (`a | b`) and command
substitution (`$(a)`), `git merge`, and CPython's `subprocess`. Standalone `execve` without a prior `fork` works
([Another program in the place of this one](#another-program-in-the-place-of-this-one)).

**How it works.** musl's `posix_spawn` spawns a memory-sharing helper process to execute setup syscalls sequentially
before `exec`, which cannot work here either. Instead, `eng/musl/src/process/posix_spawn.c` sends the path, arguments,
environment, file actions, and attributes to the host in one call, and the host spawns the child via OS `posix_spawn`
(`LinuxSyscallHost.Processes.cs`).

- **Descriptors:** Program descriptor numbers differ from OS descriptor numbers. The host applies file actions
  (`posix_spawn_file_actions_adddup2`, etc.) to a copy of the program's open-descriptor table, opening any `addopen`
  files as regular program files. OS `posix_spawn` then moves every inheritable (non-`FD_CLOEXEC`) descriptor in the
  child: first shifting any OS descriptor numbers colliding with target numbers above the target range, then moving each
  into its target slot so none is overwritten while still needed. The parent makes no duplicate descriptors, avoiding
  `fcntl` lock loss on close; .NET's own descriptors are marked close-on-exec.
- **Working directory:** Uses the program's working directory (which may differ from the process's) via
  `posix_spawn_file_actions_addchdir_np` (added in glibc 2.29; on older glibc, spawning from a directory other than the
  process's returns `ENOSYS`).
- **`PATH` lookup (`posix_spawnp`):** Performed by the host using the program's own `PATH` (which it may have modified),
  trying directories in order while running file actions once.
- **Signals.** The child inherits the thread's blocked mask (or the mask given in spawn attributes). Because .NET sets
  the process to ignore `SIGPIPE`—which children would inherit, preventing `yes | head -1` from ending—the host resets
  `SIGPIPE` to default unless the program ignores it itself. Signals ignored (`signal`) by a standalone executable are
  also ignored on the OS process so children inherit them: Ctrl+C thus kills a `system` child without killing the
  waiting parent, and ignoring `SIGCHLD` yields `ECHILD` on wait. Signals required by .NET or the host are left
  untouched (`SIGSEGV` and other fault signals, `SIGCONT`, `SIGSTKFLT`, real-time signals, and on macOS `SIGUSR1`, which
  .NET uses to suspend threads). Ignoring `SIGUSR1` on macOS therefore applies to the program itself but is not
  inherited by children—temporarily ignoring it process-wide is unsafe because .NET does not re-send a suspend signal
  while assuming one is in flight, causing a computing thread to stall every GC thereafter. Signals already ignored at
  process startup (`nohup`, shell `&`) are reported to standalone executables and can be un-ignored; signals blocked at
  startup are blocked on the main thread and inherited by children.
- **Permissions.** `LinuxSyscallHost.StartsProcesses` defaults to `false` on caller-created hosts because child
  processes bypass host restrictions and gain full filesystem and network access. It defaults to `true` for standalone
  executables and self-starting libraries. When `false`, or when a custom `RootDirectory` is set, spawning returns
  `EACCES` and logs once to `Log`.
- **Libraries wait only for their own children.** The host process may have other children (such as .NET `Process`
  instances) whose callers expect to reap them. Wildcard and process-group waits therefore poll the library's own
  children every 1–16 ms; waiting on a specific PID blocks in the OS. `kill` cannot reach external processes (`ESRCH`).
  Standalone executables delegate directly to the OS.

Differences from native behavior:

- **`posix_spawn_file_actions_addopen`** opens files in the parent process: opening a file locked via `fcntl` drops the
  parent's locks, and opening a named pipe (`mkfifo`) blocks other threads from opening or closing files until the peer
  end opens.
- **`kill(0, ...)` and `kill(-1, ...)`:** Of the processes of the OS, they reach only the program's children, not others
  in the group or owned by the user.
- **Caller-supplied streams** (`LinuxSyscallHost.StandardOutput`) cannot be inherited by child processes: children
  receive `/dev/null` and `Log` is notified. `signalfd` descriptors—and on macOS, emulated `eventfd`, `timerfd`,
  `epoll`, and sockets—are closed in the child.
- **In libraries**, `umask` and ignored signals are not propagated to children because both are process-wide OS
  settings.
- **`SIGTERM`, `SIGPIPE`**, and protected signals ignored at startup: .NET replaces the first two before the program
  runs, so the program sees them as default and terminates when writing to a broken pipe.
- **`ulimit -n`** is higher for children because .NET raises the process's descriptor limit to its maximum.
- **On macOS, `WUNTRACED`/`WCONTINUED` waits** can rarely miss a stop or continue arriving right after launch or stop
  and hang indefinitely, as with native macOS programs.

#### Another program in the place of this one

`execve` and its libc wrappers (`execvp`, `execl`, `fexecve`) replace a standalone executable (`--executable`, `--main`)
in place: the PID and child processes remain, and .NET is gone. Libraries return `ENOSYS`, since replacing the process
would terminate the host application.

A hosted program can replace itself with a [registered program](#programs-as-files), without a new process. The rest of
this section is about standalone executables.

The new program needs the same setup as `posix_spawn`, but OS `execve` accepts no action or attribute lists: process
descriptors, working directory, and signals must be configured before calling `execve` (which may still fail), all
while .NET threads continue running and could write into program files or lose internal descriptors (such as JIT code
memory). On Linux (`HostKernel.Replacement.cs`):

- **Isolated setup thread:** A dedicated thread unshares the descriptor table and working directory (`unshare`,
  requiring no privileges) and configures its own invisibly to other threads. Target descriptors are placed via copies
  made on this thread, preserving the process's `fcntl` locks if `execve` fails. Where `unshare` is blocked (as in
  default Docker profiles), `close_range` handles descriptors and the process's working directory is changed for the
  call. If neither is available, `EPERM` is returned and logged.
- **No managed descriptor use during replacement:** Once descriptors belong to the target program, .NET must not touch
  internal descriptors on this thread either. A single `AggressiveOptimization` method executes everything from that
  point, calling only pre-resolved libc function pointers and warmed up twice with no-op calls beforehand so nothing
  remains lazy.
- **Signal handlers:** .NET's handlers write to a pipe whose descriptor number may now point to a program file. The
  thread masks all signals while rearranging descriptors, then must unmask them before `execve` so the replacement
  program inherits them; before unmasking, it clears handlers except fault handlers and no-op handlers (matching
  post-`execve` behavior). `SIGPIPE` gets a no-op handler (cleared by `execve`) in case other threads write to a broken
  pipe meanwhile.
- **Rollback on failure:** On error, descriptors and handlers are restored and the thread exits (~0.3 ms overhead). A
  signal arriving during the few microseconds without handlers terminates the process or is dropped, just as if `execve`
  had succeeded.

macOS performs the replacement in one call (`posix_spawn` with `POSIX_SPAWN_SETEXEC`), but moves process-wide
descriptors before checking the executable. The host therefore pre-spawns the target suspended and kills it to surface
any errors first. Because `SETEXEC` rejects `FD_CLOEXEC` descriptors as `dup2` sources (unlike normal `posix_spawn`),
those descriptors are left open and added to the list of descriptors to close.

Differences from native behavior:

- **`fcntl` locks** are lost across `execve` because the replacement uses a different descriptor table.
- **`/proc/self/exe`** is `dotnet` when launched as `dotnet program.dll`. Self-re-executing programs must be packaged as
  [a native executable](compiler-packaging.md#files-that-the-system-starts).
- **`fexecve`** works on Linux only.
- **Pending blocked signals** are not passed to the new program, except, on Linux, those blocked at startup that the
  program never unblocked or [expressed interest in](#signals-of-other-processes).
- **Full descriptor tables** fail with `EMFILE` because preparation requires temporary descriptors.
- **Debuggers** locate .NET processes via diagnostic files (`/tmp/clr-debug-pipe-*`, `/tmp/dotnet-diagnostic-*`), which
  are removed before `execve`; if `execve` fails, debuggers can no longer attach.

### A program inside of an application

`HostedProgram` runs a hosted program ([A program that an application
runs](compiler-packaging.md#a-program-that-an-application-runs)) inside the application's process. `RunAsync` suffices
for most uses; `Start` returns a `RunningProgram` to which signals can be sent. Each run gets its own host, behaving
like `LinuxSyscallHost.Run` except as follows:

- **Environment:** Inherits what a child process would—process files by their own paths, environment variables, current
  directory, and network—configurable via `ProgramOptions` (which can also attach
  [an in-process network](#a-network-inside-of-an-application) and
  [other file systems](#file-systems-that-an-application-provides)). Environment variables and working directory remain
  isolated to the run regardless of changes. Two differences from a child process: `stdin` defaults to empty unless
  provided (the console belongs to the application), and starting programs of the OS requires `StartsProcesses`.
- **Dedicated thread:** Runs on its own thread with a 256 MiB stack (matching standalone executables, or 8 MiB if the OS
  refuses). `Completion` never resumes continuations on that thread, so subsequent application work cannot retain the
  program's stack.
- **Standard streams** accept any .NET `Stream` (`LinuxSyscallHost.Streams.cs`). Only async methods are called: ASP.NET
  Core request and response bodies forbid sync I/O, and task waits can be canceled by signals or program exit, whereas
  `Stream.Read` cannot. Every write flushes immediately because musl already buffers and consumers expect timely output.
  Reads pull no more from `stdin` than requested, leaving the rest for subsequent readers. When `poll` or `epoll`
  watches `stdin`, a `Stream` cannot be queried for readiness, so up to 64 KiB is pre-read and buffered for the program
  (re-arming after consumption while `epoll` watches it). Output streams always report writable and block on write like
  a partially full pipe. `IOException` maps to `EIO`; any other exception terminates the program and propagates to the
  application, as C has no matching error code. Unsupplied streams default to the host process's. On exit, in-flight
  stream calls get 1 second via their `CancellationToken` to stop; a stream ignoring cancellation stays in use after
  `Completion`.
- **Exit and failures.** `Completion` returns the exit code (`main` return value, `exit` argument, or `128 + signal`, as
  in a shell; writing to a broken pipe exits with `SIGPIPE`, 141). Unrecoverable errors (near-null access, division by
  zero, missing function) on any thread fail the run with `ProgramFailedException`.
- **Coordinated thread exit.** As natively, a thread may access another thread's stack until `exit` ends both. Here
  sibling threads run until their next syscall and could read or write a torn-down stack, crashing the application. Each
  exiting thread therefore waits until all others are exiting too (`LinuxSyscallHost.LeavesTogether`), inside an
  exception filter (run by .NET before unwinding any frame) while holding no host locks (every syscall catches and
  rethrows the exit exception outside its lock). A program with an infinite compute-only thread therefore does not finish
  on `exit` either. `pthread_exit` exits immediately, as natively.
- **Stopping.** `StopAsync`, `DisposeAsync`, and `RunAsync` cancellation send `StopSignal` (`SIGTERM`, letting servers
  close open resources) and force termination after `StopTimeout` at the next syscall regardless of signal dispositions.
  Blocking waits do not hinder either step. Because .NET cannot abort threads, a compute-only thread making no syscalls
  keeps running: `StopAsync` throws `TimeoutException` after 5 additional seconds and retains the program's memory while
  its code still executes.
- **Resource cleanup** completes before `Completion` finishes: static data, mapped pages, open files and sockets, and
  every `malloc` block are freed. Programs normally rely on process exit for this, and running ffmpeg a thousand times
  would otherwise exhaust application memory. `malloc` therefore tracks allocations in lists (`ProgramBlocks`, adding
  13 ns per `malloc` and `free`): 32 bytes before each block across 16 separately locked lists to minimize thread
  contention.
- **Process ID (`getpid`):** Each run gets a unique ID above Linux's maximum (`4,194,304`), since programs incorporate
  PIDs into unique filenames. `kill` targeting that ID signals the program itself.
- **Per-run file locks (`fcntl`)** are isolated like separate processes: they exclude sibling runs, the application, and
  external processes, end when this run closes any descriptor for the file, and stay intact when another run or the
  application closes the file. Because OS POSIX locks are process-wide, Linux and macOS emulate them with
  open-file-description locks (`F_OFD_SETLK`), placing all of a run's locks for a file on the first descriptor locked
  for it (`HostKernel.ProgramLocks.cs`). If that descriptor is read-only and another takes a write lock, the writable
  descriptor atomically takes over the locks with no gap. Four caveats differ from OS processes: (1) for a file opened
  once read-only and once write-only, a read lock cannot upgrade to write (`ENOLCK`); (2) if the first lock uses a
  write-only descriptor, subsequent read locks are acquired as write locks and exclude other readers; (3) explicit
  `F_OFD_SETLK` locks from the program may share state with its POSIX locks (neither blocks the other, and both end
  together); (4) deadlock detection (`EDEADLK`) is absent. `F_GETLK` reports the holding run's ID within the process,
  while external processes see `-1` (as for any OFD lock). On Windows the host already tracks locks per run.
- **Process impact** is limited to filesystem changes. `umask` and ignored signals are per-run. `execve` works only for
  [programs that the application registers](#programs-as-files), because replacing the process would kill the
  application. Without mounts it fails with `ENOSYS`, or with `EACCES` on Linux and macOS (Arm64) if `StartsProcesses`
  is `false`.

Limitations compared to OS processes:

- **No memory protection.** A bad pointer writes into application memory. Invalid memory accesses (other than near-null,
  which .NET turns into an exception) and unbounded recursion crash the process. Programs handling untrusted input
  belong in a separate process.
- **Uncancelable stream writes.** Because a `Stream` does not report partial progress when interrupted, signals do not
  interrupt writes to application streams: handlers run afterward, and `pthread_cancel` completes only then (natively a
  write to a full pipe aborts immediately). Program exit still cancels the wait.

### A network inside of an application

A hosted server should not expose OS ports merely by listening, two instances should be able to listen on port 80
simultaneously, and the application needs no OS port to reach an in-process server. With `ProgramNetwork`
(`ProgramOptions.Network`), programs share an isolated loopback network, like a container with no published ports.
Connections are made as follows:

- **From the application:** `ConnectAsync` returns a `Stream` and waits until a listener is ready, which avoids retry
  loops during server startup.
- **Between programs** that share a `ProgramNetwork`: a normal `connect` to `localhost`. It fails if no listener is
  ready yet; `WaitForListenerAsync` signals when one is.
- **From a program to the application:** the same, to a port of `ProgramNetwork.Listen`.

[In-process networking](../usage.md#in-process-networking-programnetwork) in the usage guide has the API and an example.
How it behaves:

- **No OS ports are opened** unless listed in `ProgramNetwork.SystemPorts`—omitting a port keeps servers private by
  default. Listed ports use the OS network exclusively for both listening and local connections.
- **Loopback addresses belong solely to this network** (`127.0.0.0/8`, `::1`, `0.0.0.0`, `localhost`). Connecting to an
  unbound port is refused even if an external OS process listens there. Non-loopback addresses route through the OS if
  `ProgramOptions.HasNetwork` permits it; otherwise the program can only reach the in-process network.
- **Deferred socket creation.** Whether a socket is virtual or OS-backed is unknown until `bind` or `connect`, yet
  programs configure options, query `getsockname`, and register with `epoll` beforehand. `NetworkSocket` records that
  state and applies it to either an in-process connection or an OS socket once bound or connected.
- **Connections behave like `socketpair` endpoints** with TCP semantics: `POLLHUP` fires only after both sides close
  (not when the peer closes while unread data remains); `shutdown` for reading is local-only; closing with unread bytes
  or zero-timeout `SO_LINGER` resets the connection (`ECONNRESET`). Up to 212,992 bytes can be buffered in flight per
  direction, allocated only while used.
- **Listen backlog:** Connecting clients never wait for backlog space regardless of the `listen` argument: up to 4,096
  unaccepted connections queue (Linux's default `net.core.somaxconn`), and further ones are refused. Each keeps up to
  212,992 bytes of sent data even after the client disconnects, so a listener that stops accepting can consume ~1 GB of
  application memory. Multiple listeners sharing a port (`SO_REUSEPORT`) take turns accepting connections.
- **Socket options** are stored and reported back without effect (e.g., `TCP_NODELAY` has no packets to send sooner).
  Options making behavioral guarantees fail with `ENOPROTOOPT`: kernel encryption (`TCP_ULP`) and zero-copy completion
  notifications (`SO_ZEROCOPY`).

**All descriptors use emulated host objects, even on Linux**
([Where the system is not Linux](#where-the-system-is-not-linux)), with the caveats noted there, because Linux `epoll`
cannot watch .NET objects. An earlier Linux-only approach replaced listening sockets with `eventfd` and accepted
connections with real `socketpair` endpoints via `dup3`, but required re-registering every watching `epoll` on swap and
maintaining a second implementation. All programs on a `ProgramNetwork` share one descriptor lock, since one program's
operations wake another's waits.

Measured with nginx 1.30 and `HttpClient` in one process (Linux x64, 4 CPUs), for a 17-byte page and a 24 MB file:

| | In-process | OS port, without `ProgramNetwork` | OS port in `SystemPorts` |
|---|---|---|---|
| 1 request at a time | 40 to 47 µs a request | 89 µs | 90 µs |
| 16 at a time | 11 to 13 µs a request | 28 µs | 28 to 30 µs |
| 256 at a time | 11 to 12 µs a request | 24 µs | 22 µs |
| 1 at a time, with 1,000 idle connections | 116 to 121 µs | 91 µs | 464 µs |
| 1 at a time, with 3,000 idle connections | 488 to 497 µs | 103 µs | 1,152 µs |
| The 24 MB file | 2.1 to 2.3 GB/s | 2.4 GB/s | 2.3 to 2.5 GB/s |

Servers holding thousands of idle external connections are better off using the OS network directly: emulated `epoll`
scans every watched descriptor on each wait.

Differences from a standalone machine:

- **UDP uses the OS network** (including DNS queries to `127.0.0.53`). Binding a UDP port outside `SystemPorts` fails
  with `EACCES` (logged to `ProgramOptions.Log`) so it is not exposed externally; binding port 0 succeeds (the OS picks
  a port, as for unbound sends). Without `HasNetwork`, UDP is unavailable except for libc `AI_ADDRCONFIG` probes.
- **Non-loopback host addresses** (e.g., `192.168.1.5`) reach OS listeners unless a program explicitly binds that
  address inside the `ProgramNetwork`.
- **Connections succeed or fail immediately**, even on non-blocking sockets (no `EINPROGRESS`).
- **Ephemeral ports can change once:** a socket bound to port 0 whose port was read via `getsockname` gets a new
  OS-chosen port if it later connects externally.
- **External connects lock a socket to the OS:** once a socket tries an external address (even if refused), it becomes
  OS-backed and can no longer connect (`ECONNREFUSED`) or listen (`EINVAL`) on the virtual network. Linux allows both,
  though most programs create a new socket per address.
- **Concurrent `bind` and `listen` on `SystemPorts`:** calling `listen` on another thread while `bind` is calling the OS
  fails with `EINVAL`, whereas Linux serializes them.
- **On Windows and macOS, `shutdown` on a `SystemPorts` listener** leaves the OS port open until `close` (only Linux
  releases the port on `shutdown`), causing external clients to hang waiting for a response.
- **Client ephemeral ports** are not reserved against another socket calling `bind` on the same port (Linux returns
  `EADDRINUSE`).
- **Application `Stream` closes both directions at once:** callers cannot send half-close EOF while waiting for a
  program that reads to EOF before replying. (Exposing a public method on the underlying stream type can add this
  without breaking existing callers.)
- **Path-based Unix sockets (`AF_UNIX`)** remain program files as usual.

A shared C socket test suite (`ProgramNetworkTests`) runs against both native Linux sockets and `ProgramNetwork` and
verifies identical behavior.

### File systems that an application provides

`ProgramOptions.Mounts` maps paths of a hosted program to file systems. [File systems](../usage.md#file-systems-mounts)
in the usage guide has the API and an example. There are four types, all derived from `ProgramFileSystem`:

- **`DirectoryFileSystem`** is a directory of the OS at another path. The host replaces the start of the path and passes
  the calls to the OS. Only links and `isReadOnly` are handled by the host (see below).
- **`MemoryFileSystem`** keeps its files in .NET memory. The host implements all calls itself and follows Linux's
  `tmpfs`.
- **`OverlayFileSystem`** combines other file systems and follows Linux's `overlayfs`.
- **`CustomFileSystem`** is the base class for file systems that the application implements itself.

#### Paths

- **Mount table.** `MountTable` finds the mount with the longest matching path. On Windows and macOS, a program without
  mounts also has a table, for [the files that the host supplies](#files-that-linux-programs-expect). Only paths to
  these files use it. All others are left to the OS.
- **Links are followed in the program's paths.** Only the host knows the mounts, so with mounts it resolves each path
  name by name (`Walk`) instead of leaving links to the OS. A link to `/etc/x` in a mounted directory leads to the
  program's `/etc/x`, as on Linux. `..` after a link leads to the parent of the link's target, also as on Linux. Each
  name costs one more call to the OS, about 0.3 µs on Linux: `stat` of a path with six names takes 2.9 µs in a mounted
  directory, 2.0 µs in memory, and 1.1 µs without mounts. Mount paths are resolved in the same way once, at the start.
- **Files that the OS does not have.** `HostPathOf` returns a path of the OS for most files. For a file in memory or in
  an overlay it returns a path that cannot exist: below `/dev/null` (on Windows, below `\\?\`), with half of a surrogate
  pair as its next name. `IsElsewhere` recognizes this path and finds the file system. A call that does not check for it
  fails with "not found" and never reaches a wrong file.
- **`/` as a mount.** The host adds the parts of `/dev` and `/proc` that a C library needs (`MountDevices`). An
  application that mounts its own `/dev` or `/proc` gets only what it provides there, except that paths of the program's
  descriptors (`/dev/fd/N`, `/proc/self/fd/N`) keep working.
- **Links of descriptors.** `readlink` on `/proc/self/fd/N` returns the program's path. For a file in memory or in an
  overlay it is the absolute path that the file had when it was opened, followed by ` (deleted)` if the path no longer
  leads to this file. This is also the result after a `rename`, where Linux returns the new path.
- **Between mounts,** also between two mounts of the same file system, `rename` and `link` fail with `EXDEV`. Renaming
  or removing a mount point fails with `EBUSY`.
- **Read-only directories.** The OS does not know that a mounted directory is read-only, so the host checks before each
  change and returns `EROFS`. This check is not a security boundary: another process can replace a directory with a link
  between the check and the call.

#### Files in memory

- **Contents** are arrays of 128 KiB, and only the first can be smaller. An array that was never written to is not
  allocated. A file is limited to 4 TiB (`EFBIG`). Real `memfd` files were rejected: making, writing, and reopening one
  takes 3.2 µs instead of 0.06 µs for 4 KiB, and Windows and macOS would need temporary files.
- **Metadata** has modes, owners, link counts, and times, with `relatime` as the rule for access times. The host checks
  permissions against the program's user. It does not check supplementary groups or the sticky bit. Set-user-ID and
  set-group-ID bits have no effect, and a write does not clear them.
- **Locks** (`fcntl`, `flock`) are kept per file (`FileLocks`) and work between all programs that use the file system.
- **`mmap` with `MAP_PRIVATE`** copies the contents. Later writes to the file do not appear in the mapping; POSIX leaves
  this open. `MADV_DONTNEED` on such a mapping fails with `EINVAL`, because the host cannot restore the file's content.
- **`mmap` with `MAP_SHARED`** needs pages of the OS. The first such call moves the contents to an unnamed file of the
  OS (`memfd` on Linux, a temporary file elsewhere). All later reads and writes use that file. On Windows, a mapped file
  cannot be shortened (`EBUSY`).
- **OS child processes** receive an open file in memory as a descriptor of that same unnamed file. On macOS, all
  descriptors of the file then share one offset.
- **Watching (`inotify`)** is not available. `inotify_add_watch` returns `ENOSPC`, as when the user has no watches left,
  because programs then check the files periodically instead.
- **Not available:** named pipes, devices, and sockets. `mkfifo` and `bind` of a Unix socket fail with `EPERM`, as on
  file systems without them. OS child processes cannot find files in memory by a path or start in such a directory
  (`ENOENT`).

#### Overlays

- **Looking up a name.** `Look` asks the layers from top to bottom until it finds something other than a directory, or a
  mark that hides the layers below. Directories found on the way are merged (`MergedDirectory`) and kept in a tree, so a
  lookup does not search the parent directories again. `stat` of a path with six names takes 3.6 µs with an upper layer
  in memory and 5.9 µs with one in a directory. `Refresh` drops the tree at the start of each run and before each access
  by the application, because the application may have changed a layer.
- **Marks are files,** not the character devices and extended attributes of `overlayfs`: they work on every OS, without
  privileges, and in memory. `.wh.name` hides `name` below, and `.wh..wh..opq` hides what lower layers have in its
  directory, as in the layers of container images. The overlay reads both kinds in every layer but writes only the
  first. Such a mark can stay when the program creates `name` again.
- **Copying up.** A file, or a directory without its contents, is copied to a temporary name (`.wh..wh.copy.*`), gets
  its mode, owner, and times, and is then renamed. If the process ends in between, programs cannot see what is left. The
  copy skips blocks of zeros. Meanwhile, calls that look up, open, or change names in the overlay wait. Reading and
  writing open files does not. If the owner may not write to the parent directory, its copy in the upper layer is made
  writable for that moment, because a program can change such a file on Linux too. If the process ends in that moment,
  the directory stays writable.
- **Open files.** `FileState` belongs to all descriptors of a file, whichever layer it came from. After a copy,
  descriptors that were opened before read from the copy, as on Linux since 4.19. Mappings made before keep the old
  contents. Locks and inode numbers stay the same. A new overlay with the same layers gives copied files other inode
  numbers.
- **Hard links.** A file with several names in a lower layer becomes a separate file once it is changed through one of
  its names.
- **Renaming a directory that exists in a lower layer** fails with `EXDEV`. Linux does the same unless `redirect_dir` is
  set.
- **Order of changes.** Removing and renaming first write the mark and then change the name. A process that ends in
  between never brings back a deleted file, and never loses a renamed one.
- **Names that differ only in case** are different files to a program. On Windows and macOS, the overlay therefore
  compares names with the list of each directory. If the upper layer is a directory there and already has such a name,
  creating the other file, copying it, or renaming a file to its name fails with `EEXIST`. If the upper layer has the
  mark of such a name, deleting or renaming the other file fails in the same way.
- **Long names.** A mark adds four bytes to a name, and names are limited to 255 bytes. A file of a lower layer whose
  name has more than 251 bytes therefore cannot be deleted or renamed (`ENAMETOOLONG`).
- **Access times** of files in a lower layer change when a program reads them, as without an overlay. `overlayfs`
  leaves them unchanged.
- **Not available:** the same as in memory. A named pipe, socket, or device in a layer is visible, but opening it fails
  with `ENXIO`.

#### Custom file systems

- **A separate base class.** The methods of `ProgramFileSystem` that the host calls are internal: they take path
  segments, return Linux error numbers, and work on structures of Linux. `CustomFileSystem` translates them into a small
  set of methods with paths, `Stream`, and exceptions. The internal methods can therefore still change. No other class
  outside the library can derive from `ProgramFileSystem`.
- **Checks in the host.** Before it calls a method that changes names, `CustomFileSystem` checks with `GetInfo` that a
  file exists (or does not) and has the right type, and with `GetNames` that a directory is empty. It holds a lock from
  the check to the change, so two programs cannot both create a file with `O_EXCL`. Opening an existing file takes this
  lock only for `O_TRUNC`, because a slow source would otherwise block all programs. If the file is renamed or replaced
  meanwhile, the host opens it again.
- **Inode numbers** are a hash of the path (56 bits), so they stay the same between runs without a list of all files. An
  open file keeps its number when it is renamed. Another file at its old path then gets the next free number.
- **Open files.** `Node` belongs to all descriptors of a file and has its locks and current path. Each `open` has its
  own stream. Only one of them writes at a time, so that `O_APPEND` works. `fstat` takes the length from the stream if
  it can seek, because `GetInfo` may not know yet what was written. After the file is removed, `fstat` returns the last
  known information.
- **Streams that cannot seek** are read in order. When a program maps such a file, the host first copies it to an
  unnamed file of the OS, and later reads use this copy.
- **`MAP_SHARED` and OS child processes** need a file of the OS. For a file that is open only for reading, the host
  makes a copy, and updates it at the next `mmap` if the length or the time of the file has changed. If the file has
  become shorter, the host makes a new copy instead, because the pages of the old one can still be mapped. A descriptor
  that a child process has received keeps the copy from that time. For writing, a copy would lose the changes, so
  `MAP_SHARED` fails with `ENODEV`, and the descriptor is closed in the child process.
- **Exceptions that are not related to I/O** (`ArgumentException`, `InvalidOperationException`) are probably bugs in the
  class. The host does not translate them into errors such as `EINVAL`, because the program would then hide the bug. It
  wraps them, which ends the program.
- **Closing.** A stream often stores its content when it is closed. If this fails, `close` returns the error, such as
  `EIO`. When a program ends, or a descriptor is replaced (`dup2`), nobody gets the error, so only `Log` does. The host
  does not hold its lock while a running program closes a file, because that may take long.
- **Not available:** hard links and creating symbolic links (`EPERM`), changing the owner (no effect), and, as in
  memory, named pipes, devices, sockets, and `inotify`. Access times are the same as modification times.

#### Programs as files

`MemoryFileSystem.AddProgram` makes a `HostedProgram` a file with mode `0755`
([usage](../usage.md#programs-as-files)). Its content is an ELF header without code, because some programs look at the
first bytes before they start a file. The code is in `LinuxSyscallHost.ProgramsInside.cs`.

- **Which program is started.** With mounts, the host resolves the path of `posix_spawn` and `execve` itself
  (`FindToStart`). For a registered program, `posix_spawn` creates a second `LinuxSyscallHost` in the process, with its
  own memory. Any other executable file in memory or in an overlay fails with `ENOEXEC`, unless it is a script (see
  below). Files outside memory and overlays, except scripts for a registered program, are started by the OS under the
  rules of [Other programs](#other-programs). With a mount at `/` this fails with `EACCES`, because an OS program would
  see files that the program itself cannot see.
- **Speed.** Starting a registered program and waiting for it takes about 0.35 ms, and 0.8 ms for `/bin/true` of the OS
  (Linux x64).
- **Descriptors** are shared as on Linux: parent and child have the same file offset, and a `flock` lock ends when both
  have closed the file. A `Descriptor` therefore counts the programs that hold it. Descriptors of the OS, such as
  sockets, are duplicated instead. `fcntl` locks belong to one program and are not inherited.
- **Processes.** `ProgramFamily` lists the program that the application started and all programs started from it. Each
  has its own process ID. As on Linux, it inherits the process group and session of its parent unless the spawn
  attributes ask for new ones. `kill` and `wait4` look in this list first and then at the children that the OS knows. A
  program whose parent has ended gets the first program as its parent, as in a container. No program waits for it then,
  so its exit status is lost.
- **End of the first program.** All others are killed, as in a container, and `Completion` waits for them. The
  application can then reuse its streams and file systems.
- **Programs that only compute.** Signals, including `SIGKILL`, take effect only at system calls. A started program in
  an endless loop without system calls therefore never ends: neither `waitpid` of its parent nor `Completion` returns,
  and `StopAsync` throws `TimeoutException`.
- **Failures.** An exception that would end a run with `ProgramFailedException` ends a started program as if by
  `SIGSEGV`, or by `SIGFPE` for a division by zero. The parent can handle this as on Linux, so the application is not
  told except by `Log`.
- **Scripts.** For a script (`#!`), the host starts the interpreter if it is a registered program. An interpreter of the
  OS could not find a script in memory or in an overlay, so the host returns `EACCES` there. At most four scripts can
  follow each other (`ELOOP`).
- **Arguments.** As on Linux, a program that is started without arguments gets an empty string as its name. Arguments
  and environment variables can have up to 128 KB each and 2 MB in total (otherwise `E2BIG`).
- **`execve`** keeps the `LinuxSyscallHost`, because it is the process to all others: it has the process ID, the
  descriptors, the children, and the `fcntl` locks. It also keeps ignored and pending signals, the signal mask, the
  timer (`setitimer`), and the `SIGCHLD` of its children, as Linux does. `ReplaceInside` ends the threads of the old
  program as `exit` does. When all have ended, its first thread frees the memory, closes `FD_CLOEXEC` descriptors,
  resets signal handlers (`MakeWay`), and runs the new program. A signal that arrives in between waits for the new
  program (`ThreadGroup.Successor`). A replacement takes about 0.2 ms. For a program of the OS, `execve` fails with
  `EACCES`, so that `execvp` continues with the next directory in `PATH`. A thread that computes without system calls
  delays the new program.

Differences from Linux:

- **`fork` is missing,** so a program that starts others with it cannot start registered programs either. `dash` forks
  even for `sh -c "ls -l"`.
- **`fexecve`** looks the program up by the path that the file had when it was opened, and fails with `ENOENT` if the
  file was renamed or deleted since.
- **Stop signals** (`SIGSTOP`, `SIGTSTP`) to a registered program fail with `ENOSYS`, because .NET cannot stop its
  threads.
- **`signalfd` descriptors** are closed in the started program. For descriptors that the parent added to an inherited
  `epoll`, `EPOLL_CTL_MOD` and `EPOLL_CTL_DEL` fail with `ENOENT` in the started program.
- **In an overlay,** a program stays registered when it is copied to the upper layer, but only in this
  `OverlayFileSystem` object. A new overlay with the same upper layer has a file there that cannot be started
  (`ENOEXEC`).

#### Tests

- `MountedFileTests` runs a C program with about 400 file operations on each type of file system and compares the
  results with those of the same program on Linux's `tmpfs`. For custom file systems, it leaves out links and `mmap`.
- `CustomFileSystemTests` covers the calls to the class of the application: their order, threads, streams, and
  exceptions. It also tests the example from [usage.md](../usage.md#custom-file-systems).
- `OverlayTests` compares about 280 results of a C program on an overlay with two lower layers with those of the same
  program on Linux's `overlayfs`.
- `MountTests` covers mount points, links across mounts, and access from the application.
- `ProgramFileTests` runs a C program that starts itself in many ways and compares about 230 results with those of the
  same program on Linux. `ProgramExecTests` does the same for `execve` with about 80 results.

### Where the system is not Linux

Windows and macOS provide sockets but lack Linux's `epoll`, `eventfd`, and `timerfd`, and Windows pipes cannot be polled
alongside sockets at all. The host therefore uses emulated .NET descriptor objects (`EmulatedDescriptors`) implementing
Linux semantics. On Linux, programs configured with [an in-process network](#a-network-inside-of-an-application) use the
same implementation.

- **`eventfd`, `timerfd`, `socketpair` endpoints, and Windows pipes are pure .NET objects.** The OS knows nothing of
  them and no other process can inherit them. macOS pipes use real OS pipes so [other programs](#other-programs) can
  inherit them, retaining macOS's 512-byte atomic write guarantee (`PIPE_BUF`) rather than Linux's 4,096 bytes.
- **All other sockets use OS APIs directly** (Winsock or macOS libc) rather than .NET's `Socket`, which hides peer-close
  details, urgent bytes, and raw socket options. Underlying sockets are always non-blocking; blocking syscalls wait via
  `poll`, just like `epoll`. `SystemSockets` shares translation logic between both OSes, converting addresses, options,
  flags, and errnos to Linux numbers.
- **Emulated `epoll` calls OS `poll`** (`WSAPoll` on Windows) for all watched OS sockets, inspects managed objects
  directly, and tracks Linux state: unconsumed edge-triggered events (`EPOLLET`), one-shot disarming (`EPOLLONESHOT`),
  nested epolls, and open-file-description identity rather than descriptor number. Each open file appears once in the
  OS `poll` list even when watched through multiple descriptors, because macOS reports events only for the last
  duplicate entry. Waiting threads are woken via a byte written to a dedicated wakeup socket when another thread updates
  watched state.
- **Peer-close detection.** OS `poll` reports less detail than Linux when the peer stops sending: Windows reports
  `POLLHUP` for both half-close and full close, while macOS reports it for whichever half is queried. The host then
  probes each half or peeks the next byte to determine which combination of `POLLIN`, `POLLRDHUP`, `POLLHUP`, and
  `POLLERR` Linux would report.
- **An emulated `timerfd` counts expirations from the clock when it is read** instead of once per expiration, so a short
  interval costs nothing while nobody reads. It wakes waiting threads once, and is armed again by the next read, as
  Linux does.

The same C test programs run on all platforms and are compared against native Linux output. On Linux they run a second
time through `EmulatedDescriptors` over Linux sockets configured to mimic `WSAPoll` and macOS `poll` behavior.

Differences from Linux:

- **Idle connections scale linearly.** Each `poll` call scans every watched descriptor: 4 µs with 1 connection, 15 µs
  with 100, and 0.3 ms with 1,000 (measured on Linux with `EmulatedDescriptors`; native `epoll` takes 2.5 µs regardless
  of count).
- **`EPOLLET` on `inotify` descriptors** (on Linux, with an in-process network) reports new events only after the
  program has read the earlier ones.
- **Setting the system clock** does not affect a `timerfd` that is already set: `CLOCK_REALTIME` timers keep their
  remaining time, and `TFD_TIMER_CANCEL_ON_SET` has no effect.
- **Path-based Unix sockets (`AF_UNIX`)** support neither abstract names nor `SO_PASSCRED`. Windows supports only
  `SOCK_STREAM` (macOS supports datagrams too), and paths exceeding `sun_path` after prepending `RootDirectory` fail
  with `ENAMETOOLONG`. `SOCK_SEQPACKET` works only with `socketpair`.
- **Network interface queries** (`SIOCGIFADDR`, etc.) return `ENODEV`; `AF_NETLINK` and `AF_PACKET` are absent.
- **Refused connections on macOS:** a socket whose `connect` was refused cannot connect elsewhere (`EISCONN`), matching
  native macOS programs (Linux allows reuse; most programs open a new socket).
- **Ancillary messages (`cmsg`:** `IP_PKTINFO`, timestamps) fail on send and are omitted on receive.
- **Performance hints** (`TCP_CORK`, `TCP_QUICKACK`, `TCP_DEFER_ACCEPT`) succeed as no-ops; other unsupported options
  return `ENOPROTOOPT` so programs do not rely on them.
- **`close` never blocks** waiting for pending sends, even with `SO_LINGER` timeout set: the OS flushes asynchronously.
- **Windows `stdin` polling** (`WatchedInputStream`): `WSAPoll` cannot watch `stdin` and Windows provides no readiness
  notification, so the host polls every 10 ms while a program waits. A pipe reports readable when bytes are queued, and
  `POLLHUP` when closed and drained (`PeekNamedPipe`); a file always. While one program thread reads `stdin`, other
  threads see it as unready so Windows does not stall them behind that read. If other code in the process reads the same
  pipe without the host knowing, `poll` blocks indefinitely regardless of timeout along with all descriptor waits. A
  socket used as `stdin` always reports ready (so reads may still block). Zero-byte pipe messages are invisible until a
  byte arrives. [Consoles](#the-windows-console) are polled at the same interval. They are readable once a line is
  complete or, without `ICANON`, once `VMIN` bytes were typed (one byte if `VMIN` is 0 or `VTIME` is set).
- **Windows before version 2004** (including Windows Server 2019) fails to report refused connections to `WSAPoll`, so
  waiting connects time out instead.
