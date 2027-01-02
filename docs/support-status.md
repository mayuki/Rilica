<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# What is supported

What Rilica compiles, what its hosts implement, what is missing, and how unsupported features behave. Use this page to
judge whether a program can run on Rilica and where gaps remain.

This snapshot reflects commit `51674b7` (2026-12-28), verified directly against the codebase and test runs rather than
memory; see [How this was found](#how-this-was-found) to reproduce the checks.

| Status | Meaning |
|---|---|
| **Yes** | Supported and covered by tests |
| **Partly** | Supported except for the listed limitations |
| **No** | Not yet implemented (not ruled out) |
| **Not planned** | [Explicitly out of scope](#decided-against) |
| **—** | Not applicable to this target |

## At a glance

All compiled .NET assemblies run on Linux, Windows, and macOS (see [By system](#by-system) for OS-specific runtime
differences). The columns below distinguish **compilation targets**: Arm64 Linux (`aarch64-unknown-linux-musl`) and
WebAssembly (`wasm32-wasip1` / `wasm64`).

| Feature | Arm64 Linux target | WebAssembly target | Missing / Notes |
|---|---|---|---|
| Target triples | `aarch64-*-linux-*` | `wasm32-*`, `wasm64-*` | Any other target fails immediately |
| C | Yes | Yes | 128-bit atomics; floating-point rounding modes ([C, C++ and Rust](#c-c-and-rust)) |
| C++ | Yes | Partly | WebAssembly lacks C++ exceptions (`-fno-exceptions` works with `wasi-sdk` `libc++`) |
| Rust | Yes | No | Backtraces; `std::process::Command` options requiring `fork` ([C, C++ and Rust](#c-c-and-rust)). `rilica cargo` runs on Linux and macOS (WSL on Windows); compiled assemblies run on all OSes |
| [Existing C project builds](usage.md#building-existing-c-projects) (`rilica cc`/`make`/`env`) | Partly | — | Build host: Linux and macOS (WSL on Windows). Tested with Makefiles (Lua 5.4.8, zlib 1.3.1, BusyBox 1.37.0), Autoconf (GNU hello 2.12.1, GNU sed 4.9, Expat 2.7.1, libpng 1.6.50), CMake (libdeflate 1.24, libarchive 3.8.1 with zlib), Meson (pixman 0.44.2), custom `configure` (nginx 1.28.0); macOS tested with Lua, zlib, GNU hello, and Zstandard 1.5.7 (not Meson). Shared libraries compile to .NET class libraries; linking executables against `.so` is unsupported |
| [C header types for libraries](usage.md#types-from-c-headers) | Partly | — | Supports functions (including variadics), variables, structs/unions (including by value), enums, arrays, function pointers, and object-like value macros. Missing: bit-fields; `long double` and 128-bit integers; C# method callbacks taking variadics or by-value structs; function-like macros |
| [Archive indexes](usage.md#archive-indexes) | Partly | No | Regular AArch64 Linux bitcode archives only; thin and mixed archives fall back to the regular reader |
| Vectors | Yes | Yes | Scalable vectors (SVE) and masked vector operations; non-bitcode WebAssembly objects do not support `v128` |
| `arm_neon.h` | Yes | — | Four small extensions and three cipher families ([AArch64](#aarch64)) |
| AArch64 assembly | Yes | — | 16-byte atomics; instructions outside the exposed ARMv8 feature set; assembly calling back into C# callbacks |
| Precompiled static C libraries | Partly | — | Libraries using `setjmp`, constructors, or thread-local variables (further support not planned). 26 of 39 tested Alpine libraries compile ([Objects of other compilers](#objects-of-other-compilers)) |
| Threads | Partly | No | Host-addressed Arm64 Linux programs only (`wasm32-wasip1-threads` is unsupported) |
| Files, memory, sockets, `epoll`, signals | Yes | Partly | Arm64 Linux: minor gaps ([System calls](#system-calls)). WASI: files and clocks work; sockets, symlinks, and `proc_raise` return `ENOTSUP` ([WASI](#wasi)) |
| Launching programs (`posix_spawn`, `execve`) | Partly | — | On Windows hosts, only [programs registered as files](usage.md#programs-as-files) |
| `fork` | Not planned | — | |
| `dlopen` | No | No | |
| Terminal settings (`tcgetattr`) | Partly | — | Works on Linux, Arm64 macOS, and Windows hosts; missing on Intel macOS |

## How one finds out

Missing features surface at different stages, ordered from earliest to latest:

| Result | Behavior |
|---|---|
| **Error** | `rilica compile` emits no assembly and lists every unsupported construct per function or undefined symbol. All functions in bitcode inputs are checked; in machine-code objects, only linked functions are checked |
| **Warning** | Compilation succeeds with a warning naming each unsupported API call (e.g., `fork`); `--unsupported-calls error` turns warnings into errors |
| **`ENOSYS`** | The syscall returns `ENOSYS` and logs `the system call N is not supported (ENOSYS)` once to stderr or `LinuxSyscallHost.Log` |
| **Refused** | The call returns a standard Linux error (`ENOTSUP`, `EPERM`, `ENOMEM`) without logging |
| **Trap** | Execution terminates with a .NET exception |
| **Silent** | Behavior differs from native Linux without diagnostics; all known cases are listed in [Different without a word](#different-without-a-word) |

## The IR

Each instruction, type, and intrinsic was tested in isolation. Anything omitted below compiles.

### Instructions and types

| Instruction or type | Supported | Result | Source |
|---|---|---|---|
| `invoke`, `landingpad`, `resume` | `aarch64-*-linux-*`: yes. WebAssembly: no | Error | C++ exceptions, Rust `panic=unwind`, C `cleanup` attribute with `-fexceptions` |
| `catchswitch`, `catchpad`, `catchret`, `cleanuppad`, `cleanupret` | No | Error | Native WebAssembly C++ exceptions; Windows EH |
| `atomicrmw` (`uinc_wrap`, `udec_wrap`, `usub_cond`, `usub_sat`) | No | Error | Rare in C |
| Atomic ops > 8 bytes (`cmpxchg`, `atomicrmw`, `load atomic`, `store atomic`) | No | Error (`load`/`store` compile in single-threaded programs and unused functions) | `_Atomic __int128`, `_Atomic long double`, double-wide lock-free pointers |
| Integers > 128 bits: `udiv`, `sdiv`, `urem`, `srem`, `switch`, FP conversions, and intrinsics (`ctpop`, `ctlz`, `bswap`, `abs`, `smax`, `fshl`, `uadd.sat`, `umul.with.overflow`, …) | No | Error | `_BitInt(256)` (`-Xclang -fexperimental-max-bitint-width=256`). `--lto` can create >128-bit integers, though none with these ops have been observed |
| `va_arg` | No | Error | Not emitted by clang (clang lowers `va_arg` itself, which works) |
| `bfloat` | No | Error | `__bf16` and `arm_neon.h` bfloat intrinsics |
| Scalable vectors (`<vscale x 4 x i32>`) | No | Error | `arm_sve.h`, `-march=...+sve` |
| `target("aarch64.svcount")` | No | Exits with `LLVM ERROR` (no function name) | `arm_sve.h` with SVE2.1 |
| `x86_fp80`, `ppc_fp128`, `x86_amx` | No | Error | Unsupported targets |
| In-memory vectors with sub-byte elements (`<8 x i1>`, `<4 x i4>`, `<3 x i7>`, `<2 x i12>`) | No | Error | Rare in C (clang packs into integers). Exceptions: `_Bool` vectors (`ext_vector_type(16)`) from `__builtin_convertvector` or optimized loads of `bool` vectors |
| Bitcasts to `i1` vectors (`<8 x i8>` → `<64 x i1>`, `i8` → `<8 x i1>`), or from `i1` vectors to other vectors (`<16 x i1>` → `<2 x i8>`), `float`, or `double` | Constant-index single-bit extraction only | Error | Single-bit extraction occurs in Rust `bool`-field checks; whole-vector casts occur with `ext_vector_type(8)` `_Bool` loads in C |
| `ifunc` | No | Error | `__attribute__((ifunc))`, `target_clones` |

Supported features include integers up to 128 bits (including division), `half`, `fp128`, arbitrary fixed-length vectors
of byte-sized or wider elements, computed `goto`, `asm goto`, `musttail`, and interpreter calling conventions.

### Intrinsics

Of 734 target-independent intrinsic/type combinations tested (re-counted 2026-12-31), 516 compile. The remaining
unsupported intrinsics fail compilation naming the intrinsic:

| Group | Intrinsics | Source |
|---|---|---|
| Masked / variable-length vectors | `masked.load`, `masked.store`, `masked.gather`, `masked.scatter`, `masked.expandload`, `masked.compressstore`, all `vp.*`, `get.active.lane.mask`, `vscale`, `stepvector` | Auto-vectorizer on SVE/AVX-512 targets (not emitted for plain ARMv8 or WebAssembly) |
| Vector shuffles | `vector.reverse`, `vector.splice`, `vector.insert`, `vector.extract`, `vector.interleaveN`, `vector.deinterleaveN`, `vector.compress`, `matrix.*` | Same (for fixed-length vectors clang emits `shufflevector`, which works) |
| Fixed-point & saturating shifts | `sshl.sat`, `ushl.sat`, `*.fix`, `*.fix.sat`; vector `*.with.overflow` | Embedded C `_Sat`, `_Accum`, `_Fract` |
| Floating-point | `frexp` (libc `frexp()` works), `sincospi`; vector `canonicalize`; `modf`/`sincos` on `half` and vectors; `powi` with 64-bit exponent | `__builtin_frexp` |
| Floating-point environment | `get.rounding`, `set.rounding`, `get.fpenv`, `set.fpenv`, `get.fpmode`, `set.fpmode`, `arithmetic.fence` | `__builtin_flt_rounds`, `FLT_ROUNDS`, `-fprotect-parens` |
| Exceptions | `eh.*` (except `eh.typeid.for` on `aarch64-*-linux-*`) | C++ |
| Hardware counters | `readcyclecounter`, `readsteadycounter` | `__builtin_readcyclecounter` (assembly `cntvct_el0` works) |
| Named registers & stack | `read_register`, `write_register`, `read_volatile_register`, `sponentry` | `__arm_rsr64`, `register ... asm("sp")`, `__builtin_sponentry` |
| Sanitizer / CFI / metadata | `type.test`, `type.checked.load`, `annotation`, `ptr.annotation`, `allow.ubsan.check`, `ptrauth.*`, `hwasan.*`, `xray.*` | `-fsanitize=cfi`, function `__attribute__((annotate))`, arm64e |
| Trampolines | `init.trampoline`, `adjust.trampoline` | GCC nested functions (not supported by clang) |
| GC & non-C/C++/Rust runtimes | `gcroot`, `experimental.stackmap`, `experimental.guard`, `experimental.deoptimize`, `localescape`, `memcpy.element.unordered.atomic` and similar, `stackguard` | Non-C/C++/Rust languages |

`coro.*` intrinsics are unnecessary: clang lowers C++20 coroutines to regular functions before bitcode emission, and they
run cleanly.

## C, C++ and Rust

| Feature | Supported | Result | Notes |
|---|---|---|---|
| C++ without exceptions | Yes | | Uses LLVM `libc++` bitcode (bundled in [the .NET tool](usage.md#installing-rilica-as-a-net-tool), built via `eng/libcxx` for the Arm64 Linux target, or from `wasi-sdk` for WASI). Missing: `std::execution::par`, `<chrono>` time zones, `std::osyncstream`, `import std`, and `std::jthread` with `libc++` 18–19 |
| **C++ exceptions** (with stack unwinding and destructors) | Partly | WebAssembly target: error (`landingpad`, `resume`) | Supported for the Arm64 Linux target via .NET exceptions. Uncaught exceptions run destructors before `std::terminate`; C# callers receive `UnwindException` |
| **Rust** (`panic=unwind` / `catch_unwind` and `panic=abort`) | Partly | | Arm64 Linux target only (WebAssembly target unsupported). Built via [`rilica cargo`](usage.md#rust-programs) on Linux/macOS (compiled assemblies run on Linux, Windows, and macOS) with `rustc` whose LLVM is no newer than Rilica's (LLVM 23, as in Rust 1.101). With `opt-level = 0`, only `dev` and profiles inheriting from it work |
| Rust backtraces (`RUST_BACKTRACE`, `std::backtrace`) | No | Empty or `unsupported backtrace` | Unwinder reports no frames |
| `std::process::Command` with `uid`, `gid`, `groups`, `pre_exec`, or modified `PATH` for bare command names | No | `ENOSYS` | Rust `std` invokes `fork` for these options; other `Command` invocations work |
| Rust unstable `carryless_mul` | No | Error (`llvm.clmul`) | |
| `setjmp`, `longjmp` | Yes | | Implemented via .NET exceptions |
| Threads (`pthread_create`) | Partly | Warning, then `EAGAIN` | Host-addressed programs only; linear-memory programs are single-threaded |
| `_Thread_local` | Partly | **Silent**: shared across threads | Per-thread in host-addressed and `--hosted` programs; shared across threads in linear-memory and non-hosted `--state instance` programs |
| `pthread_key_create` destructors | Partly | **Silent**: not called | Run for program-created threads, but not when C#-created threads exit |
| Atomics (integers, pointers, floats ≤ 64 bits) | Yes | | Includes `#pragma omp atomic` |
| `_Atomic __int128` and other 16-byte atomics | No | Error | .NET lacks 16-byte atomic primitives (loads/stores compile in single-threaded programs) |
| `fesetround`, `fetestexcept`, `FLT_ROUNDS` | No | **Silent** (`FLT_ROUNDS`: error) | Rounding is always round-to-nearest and FP exception flags stay clear, even with `#pragma STDC FENV_ACCESS ON` and `-ffp-exception-behavior=strict` |
| `dlopen` | No | Warning, then `NULL` | `dlerror` returns `Dynamic loading not supported` |
| Indirect call through a cast-mismatched function pointer | No | Trap | Succeeds if only pointer types differ. musl's `ftw` traps because it passes 4 arguments to a 3-argument callback; use `nftw` |
| Integer division by zero, `INT_MIN / -1` | Undefined in C | Trap | AArch64 hardware returns `0` and `INT_MIN`; lifted AArch64 machine code matches hardware |
| Unaligned atomics (e.g., in `packed` structs) | Undefined in C | Trap on Arm64 (`DataMisalignedException`); **Silent** on x64 | Works within a cache line on x64, but cross-line loads can tear. clang 22 emits ordinary atomic loads; clang 18 emits `__atomic_load_8` (undefined symbol) when `packed` is visible |
| `__attribute__((destructor))` | No | Linker warning | `atexit` handlers and C++ static destructors work |
| `ifunc`, `target_clones` | No | Error | clang 22 ignores `ifunc` on musl with a warning, leaving an undefined symbol |
| Nested functions | No | Rejected by clang | |
| `__builtin_return_address` | No | **Silent**: returns `0` | |
| `makecontext`, `swapcontext` | No | Undefined symbol error | Absent from musl as well |
| Inline assembly | Partly | Error showing asm text | Supported on AArch64 via machine-code lifting; on WebAssembly, limited to global reads/writes and empty templates used by kernels |

## AArch64

### `arm_neon.h` and the other headers

Of 4,257 `arm_neon.h` functions compiled by clang 18, 3,995 compile and 262 fail with errors:

| Extension | Functions | Supported |
|---|---|---|
| Base ARMv8, CRC32, RDM, DotProd, I8MM, FP16, AES, SHA-1, SHA-2, SHA-3 | | **Yes** |
| BF16 | `vbfdotq_f32`, `vbfmmlaq_f32`, `vld1_bf16`, and all `bfloat` intrinsics | No |
| FCMA | `vcaddq_rot90_f32`, `vcmlaq_f32` | No |
| FHM | `vfmlalq_low_f16`, `vfmlslq_low_f16` | No |
| FRINTTS | `vrnd32xq_f32`, `vrnd64zq_f32` | No |
| SHA-512, SM3, SM4 | `vsha512hq_u64`, `vsm3ss1q_u32`, `vsm4eq_u32` | No |
| SVE, SME | `arm_sve.h`, `arm_sme.h` | No |

In `arm_acle.h`, `__jcvt`, `__rndr`, `__arm_rsr` (and variants), and `__builtin_arm_ldrex`/`strex` fail compilation.

### Assembly and machine code

`rilica` automatically lifts AArch64 ELF object files to IR. Supported instructions match the virtual CPU reported to
programs: ARMv8.0 with CRC32, LSE, RDM, DotProd, I8MM, and FP16, plus AES, PMULL, SHA-1, and SHA-256 when supported by
the host (1,442 of Arm's 4,485 encodings).

| Instructions | Supported | Result |
|---|---|---|
| Unprivileged instructions in that feature set | Yes (except next row) | |
| 16-byte atomics (`casp`, `ldxp`/`stxp` of two `x` registers) | No | Error (.NET has no 16-byte atomic equivalent). Armv8.4+ code uses plain `ldp`/`stp`, which execute as [two 8-byte accesses](#different-without-a-word) |
| Privileged instructions (`hvc`, `smc`, `eret`, system-register `msr`) | No | Error |
| Instructions from unsupported extensions (SVE, SME, SHA-512, SHA-3, SM3, SM4, BF16, FHM, FCMA, JSCVT, FRINTTS, LRCPC, non-hint PAC, MTE, MOPS, CSSC, `rndr`) | No | Warning. Executing one invokes the program's `SIGILL` handler (or throws an exception if unhandled); code gated on `getauxval` never hits them |
| Rounding mode / flush-to-zero (`msr fpcr`) | No | Error for constants; trap otherwise |
| FP status flags (`mrs fpsr`) | No | **Silent**: always `0` |
| `stxr` without preceding `ldxr`; `msr tpidr_el0` | No | Error |
| Source line debug info | No | Stack traces show function names only |

SHA-3 works from C (`veor3q_u8`), but not from assembly because the reported CPU feature flags omit SHA-3.

### Objects of other compilers

Precompiled AArch64 static libraries from gcc or clang are lifted automatically (`--machine-code lift`, default). Prefer
bitcode when sources are available; it produces smaller, faster assemblies.

| Feature | Supported | Result |
|---|---|---|
| Bidirectional calls, `malloc`, string functions, globals | Yes | |
| Variadic calls (`printf`, `open`, etc.) | Yes | |
| Jump-table `switch` | Yes | Error for two rare forms where the table target or bound cannot be determined; trap for overlapping 2-byte entries indexed at arbitrary byte offsets (`ldrh w9, [x10, x0]`, not emitted by compilers) |
| Program-defined `__stack_chk_fail`, `__cxa_throw`, `__cxa_rethrow`, or `_Unwind_Resume` returning to machine code | No | Trap (assumed noreturn) |
| `setjmp`, TLS (`.tdata`), constructors (`.init_array`), C++ COMDAT templates, landing pads | Not planned | Error (Rust abort-only landing pads from `extern "C"` functions are accepted) |
| Compiler runtime helpers: `__int128` division (`__udivti3`), `long double` (`__floatditf`), `__clear_cache`, outline atomics (`__aarch64_ldadd8_rel`) | Not planned | Error (`-mno-outline-atomics` avoids outline atomics) |
| glibc-only helpers (`__printf_chk` from `-D_FORTIFY_SOURCE`) | No | Undefined symbol error |

Of 39 static libraries from Alpine 3.22, 26 compile cleanly. The remaining 13 fail due to:

- `setjmp` or `vfork`: libpng, FreeType, Lua, readline, libedit, libarchive
- Constructors: liblzma, libuv, libxml2, OpenSSL `libcrypto`
- Thread-local variables: libjpeg
- `__clear_cache`: PCRE2
- Function misidentified as modifying the stack pointer: Oniguruma

Pass `--machine-code-missing trap` to turn per-function errors into runtime traps when only a subset of a library is
called.

## System calls

`Rilica.LinuxSyscalls` implements 165 of Linux 6.8's 317 AArch64 system calls; the other 152 return `ENOSYS` (each
verified by direct invocation).

### Answered

| Group | Calls | Limits |
|---|---|---|
| Files | `openat`, `close`, `read`, `write`, `readv`, `writev`, `pread64`, `pwrite64`, `preadv`, `pwritev`, `preadv2`, `pwritev2`, `lseek`, `sendfile`, `copy_file_range`, `ftruncate`, `truncate`, `fallocate`, `fsync`, `fdatasync`, `sync_file_range`, `sync`, `syncfs`, `fadvise64`, `readahead`, `memfd_create`, `dup`, `dup3`, `fcntl`, `flock`, `ioctl` | `ioctl` covers terminal (except Intel macOS) and socket operations. `preadv2`/`pwritev2` reject non-zero flags (`EOPNOTSUPP`) |
| Paths | `newfstatat`, `fstat`, `faccessat`, `mkdirat`, `unlinkat`, `renameat`, `renameat2`, `linkat`, `symlinkat`, `readlinkat`, `mknodat`, `getdents64`, `getcwd`, `chdir`, `fchdir`, `statfs`, `fstatfs`, `fchmod`, `fchmodat`, `fchmodat2`, `fchown`, `fchownat`, `umask`, `utimensat` | `mknodat` creates FIFOs (`mkfifo`) and regular files; devices/sockets return `EPERM`. Non-UTF-8 filenames cannot be opened |
| Extended attributes | `getxattr` and the 11 related syscalls | Always return `ENOTSUP` |
| Memory | `mmap`, `munmap`, `mprotect`, `madvise`, `msync`, `brk`, `mremap`, `shmget`, `shmat`, `shmctl`, `shmdt` | `MAP_FIXED` returns `ENOTSUP`; `mremap` returns `ENOMEM` (allocators copy instead). `mprotect` affects only file-backed and shared mappings |
| Waiting | `epoll_create1`, `epoll_ctl`, `epoll_pwait`, `ppoll`, `pselect6`, `eventfd2`, `signalfd4`, `timerfd_create`, `timerfd_settime`, `timerfd_gettime`, `futex`, `nanosleep`, `clock_nanosleep` | Outside Linux (and under `ProgramNetwork`), system clock jumps do not adjust already-armed `timerfd` timers |
| File watching | `inotify_init1`, `inotify_add_watch`, `inotify_rm_watch` | Linux only |
| Pipes & sockets | `pipe2`, `socket`, `socketpair`, `bind`, `listen`, `accept`, `accept4`, `connect`, `getsockname`, `getpeername`, `sendto`, `recvfrom`, `sendmsg`, `recvmsg`, `recvmmsg`, `setsockopt`, `getsockopt`, `shutdown` | No FD passing (`SCM_RIGHTS`); unknown socket options are refused |
| Signals | `rt_sigaction`, `rt_sigprocmask`, `rt_sigpending`, `rt_sigsuspend`, `rt_sigtimedwait`, `rt_sigqueueinfo`, `sigaltstack`, `kill`, `tkill`, `tgkill`, `setitimer`, `getitimer` | Self-sent signals and (in standalone executables) OS-delivered process signals ([By system](#by-system)). Only `ITIMER_REAL` is supported |
| Processes | `execve`, `execveat`, `wait4`, `waitid`, `getpid`, `getppid`, `getpgid`, `getsid`, `exit`, `exit_group`; `posix_spawn` via a host-specific syscall | On Windows, works only for [registered programs](usage.md#programs-as-files); `getpgid`/`getsid` see only the current program and registered children there. `execveat` supports only `AT_EMPTY_PATH` |
| Users | `getuid`, `geteuid`, `getgid`, `getegid`, `getresuid`, `getresgid`, `getgroups` | |
| Limits & usage | `prlimit64`, `getrusage`, `times`, `sysinfo` | Only FD count (`RLIMIT_NOFILE`) and core size (`RLIMIT_CORE`) are mutable; other limits accept only their current value (`EPERM` otherwise) |
| Scheduling | `getpriority`, `setpriority`, `sched_getscheduler`, `sched_setscheduler`, `sched_getparam`, `sched_setparam`, `sched_get_priority_max`, `sched_get_priority_min`, `sched_rr_get_interval`, `sched_getaffinity`, `getcpu`, `sched_yield`, `membarrier` | OS-dependent ([By system](#by-system)). musl's `sched_setscheduler` and related wrappers always fail, on Linux too (`pthread_setschedparam` uses them internally) |
| Clocks & misc | `clock_gettime`, `clock_getres`, `getrandom`, `uname`, `gettid`, `set_tid_address`, `prctl` | `prctl` supports only thread naming |

### Not there

All calls below return `ENOSYS`. The last column notes whether compiling against musl warns at link time (without a
warning, failure surfaces only at runtime). Representative calls are listed for each family:

| Group | Calls | Compiler warning |
|---|---|---|
| **Process cloning** (not planned) | `clone`, `clone3` | `fork`, `vfork`, `daemon`, `forkpty` |
| **Files** | `splice`, `tee`, `vmsplice`, `name_to_handle_at`, `open_by_handle_at` | Yes |
| | `openat2`, `close_range` | No musl wrapper |
| | `statx`, `faccessat2`, `sendmmsg` | Not needed (musl falls back automatically) |
| **Events** | `fanotify_init`, `fanotify_mark` | Yes |
| | `epoll_pwait2`, `io_uring_*`, `io_*`, `pidfd_*` | No musl wrapper |
| **Timers & clocks** | `timer_create` (and related), `clock_settime`, `settimeofday`, `adjtimex`, `clock_adjtime` | Yes |
| **Users & sessions** | `setuid`, `setgid`, `setreuid`, `setregid`, `setresuid`, `setresgid`, `setfsuid`, `setfsgid`, `setgroups`, `setsid`, `setpgid` | Yes |
| | `capget`, `capset` | No (undeclared in musl; libcap invokes raw `syscall`) |
| **Scheduling** | `sched_setaffinity` | Yes |
| | `sched_setattr`, `sched_getattr`, `ioprio_set`, `ioprio_get` | No musl wrapper |
| **Memory** | `mlock`, `mlock2`, `mlockall`, `mincore`, `remap_file_pages` | Yes |
| | `memfd_secret`, `pkey_*`, `process_madvise` | No musl wrapper |
| **IPC** | `semget`, `msgget`, `mq_open` (and related), `process_vm_readv`, `process_vm_writev` | Yes |
| | `get_robust_list`, `futex_waitv` | No (`pthread_mutexattr_setrobust`/`setprotocol` fail) |
| **System admin** | `mount`, `umount2`, `chroot`, `unshare`, `setns`, `ptrace`, `personality`, `sethostname`, `setdomainname`, `reboot`, `swapon`, `swapoff`, `quotactl`, `acct`, `vhangup`, `syslog` (`klogctl`) | Yes |
| | `pivot_root`, `seccomp`, `bpf`, `perf_event_open`, `init_module`, `landlock_*`, `userfaultfd`, `add_key`, `mbind` and NUMA calls | No musl wrapper |

- For multi-call families initiated by one entry point (`fanotify_init`, `mq_open`), only the entry call emits a warning.
- Direct numeric `syscall(...)` invocations are not detected at compile time.
- `eng/musl/unsupported.txt` lists all functions annotated with warnings (note: it includes `sem_open`, which works
  within a single process).

### By system

| Feature | Linux (x64, Arm64) | macOS (Arm64) | macOS (x64) | Windows |
|---|---|---|---|---|
| Launching OS programs | Yes | Yes | No | No (`ENOSYS`) |
| External process signals (standalone executables) | Yes | Yes (except `SIGUSR1`) | No | Console events only: Ctrl+C (`SIGINT`), Ctrl+Break (`SIGQUIT`), window close (`SIGHUP`), shutdown (`SIGTERM`), console resize (`SIGWINCH`) |
| Terminal settings (`tcgetattr`, `tcsetattr`), `/dev/tty` | Yes | Yes | No | Yes (no job control) |
| Devices (`/dev/null`, `zero`, `full`, `random`, `urandom`) | Host OS | Host OS (no `/dev/full`) | Same as Arm64 | Virtual devices |
| Standard Linux files (time zones, `/etc/passwd`, `/etc/services`, `/etc/resolv.conf`, `/proc/self/exe`) | Host OS | Host OS (plus current user in `/etc/passwd` and `/proc/self/exe`) | Same (untested) | Virtualized (most other `/proc` and `/etc` entries absent) |
| Pseudo-terminals (`openpty`) | Yes | No (`ENOTTY`) | No | No |
| File-backed `mmap` and cross-process file locks | Yes | Yes | No (`mmap` returns `ENODEV`, breaking SQLite WAL; locks always succeed, which is unsafe if shared with other processes) | Yes (file-backed `mmap` in host-addressed mode only) |
| Named semaphores & shared memory (`sem_open`, `shm_open`) | Yes (semaphores in-process only) | Same as Linux | No (`ENOENT`) | Same as Linux (host-addressed mode only) |
| SysV shared memory (`shmget`) | Host OS | In-process only | In-process only | In-process only |
| Sockets, `epoll` | Host OS | Emulated over `poll` | `socketpair` only (`EAFNOSUPPORT` for others); `epoll` implemented (untested) | Emulated over `WSAPoll` |
| File watching (`inotify`) | Host OS | No (`ENOSYS`, no compile warning) | Same | Same |
| Network interfaces, `AF_NETLINK`, `AF_PACKET`, `cmsg` | Yes (disabled under `ProgramNetwork`) | No | No | No |
| [In-process network](usage.md#in-process-networking-programnetwork) | TCP (UDP uses OS network) | Same | Same (in-process connections only) | Same |
| [Application file systems](usage.md#file-systems-mounts) (`ProgramOptions.Mounts`: memory, directory, overlay, [custom](usage.md#custom-file-systems); non-directory mounts lack FIFOs, devices, sockets, and `inotify`; invisible to OS children) | Yes | Yes | Yes, except `MAP_SHARED` on memory/custom mounts and any `mmap` on directory mounts, overlays, or non-seekable streams | Yes |
| [Programs as files](usage.md#programs-as-files) (`MemoryFileSystem.AddProgram` via `posix_spawn`, `system`, `popen`, `execve`; no stop signals) | Yes | Yes | Yes (untested) | Yes |
| File modes and owners | Yes | Yes | Yes | Writable bit only |
| Named pipes (`mkfifo`) | Yes | Yes | Yes | No (`EPERM`) |
| Filesystem stats (`statfs`) | Yes | Yes | No (`ENOSYS`) | Yes (except inode count) |
| Anonymous in-memory files (`memfd_create`) | Yes (with seals) | Temp file without seals (`EINVAL`) | Same as Arm64 | Same as Arm64 |
| In-kernel file copies (`copy_file_range`) | When supported by FS | User-space copy | User-space copy | User-space copy |
| Priorities (`nice`, `setpriority`) | Per thread | Per process (standalone executables) | Stored only | Per process (standalone executables, mapped to Windows priority classes) |
| Scheduling policies (`pthread_setschedparam`) | OS-permitted policies | Default policy only (`EPERM` otherwise) | Same | Same |
| Core file limit (`RLIMIT_CORE`) | Process limit (standalone executables) | Same | Stored only | Stored only |
| `sysinfo` (memory, load, process count) | Yes | Yes | Memory only | All except load average |
| Symbolic links | Yes | Yes | Yes | When permitted by Windows privileges |

### WASI

`Rilica.Wasi` implements all 45 `wasi_snapshot_preview1` functions. `path_link`, `path_symlink`, `proc_raise`, and the
four socket calls return `ENOTSUP`. Threads (`wasm32-wasip1-threads`) are unsupported. In non-bitcode WebAssembly
objects, SIMD (`v128`), exceptions, and threads fail compilation.

## Different without a word

Differences from native execution that produce no compile-time or runtime diagnostic:

| Code | Observed behavior | Notes |
|---|---|---|
| Armv8.4+ machine code loading/storing `_Atomic __int128` | clang emits plain `ldp`/`stp`, which executes here as two 8-byte accesses (in a stress test: 11,081 torn reads out of 20,000,000) | Indistinguishable from non-atomic `ldp`/`stp` in machine code; bitcode and pre-v8.4 code report an error |
| `fesetround` | Returns `0` without changing rounding mode (always round-to-nearest) | |
| `fetestexcept` | Always returns `0` (division by zero and overflow flags are not set) | |
| `mprotect` on anonymous memory | Returns `0` as a no-op; guard pages do not fault | Intentional |
| `SIGSEGV` handler | Accepted, never invoked; null dereferences throw a .NET exception | |
| External `SIGILL`, `SIGTRAP`, `SIGABRT`, `SIGBUS`, `SIGFPE`, `SIGSEGV`, `SIGPIPE`, `SIGSTKFLT`, real-time signals, or (macOS) `SIGUSR1` handlers | Accepted, never invoked for external signals (.NET or the OS reserves them) | Handlers do run when sent by the program itself |
| External signal handlers on Intel macOS | Accepted, never invoked; `kill` and Ctrl+C terminate the process | |
| `__builtin_return_address(0)` | Returns `0` | |
| Runtime JIT code generation (`mmap` with `PROT_EXEC`) | Mapping succeeds, but jumping into it traps | Disable JITs in compiled programs (e.g., PCRE2 JIT) |
| Stack-scanning garbage collectors | Linear-memory mode misses pointers held in CIL locals (breaks MicroPython). Host-addressed mode finds them, except pointers `memcpy`'d into VLAs with 16- or 32-bit elements (`int a[n]`) | |
| Shared `_Thread_local` and skipped `pthread_key_create` destructors | See [C, C++ and Rust](#c-c-and-rust) | |
| `float` / `half` signaling NaN constants (`__builtin_nansf("5")`) | Quietened (`0x7fc00005` instead of `0x7f800005`) in code and data; `double` constants are unaffected | Known bug (constants pass through the compiler as `double`) |
| `a * b + c` | Rounded twice rather than fused `fmadd` (matches native `-ffp-contract=off`) | Intentional |
| `expl`, `logl`, `powl` | 53-bit `double` precision (`sinl` and `sqrtl` have full quad precision) | Matches `wasi-libc` |

## Decided against

Features explicitly ruled out by the project owner (do not implement unless requested):

| Feature | Decided | Rationale |
|---|---|---|
| **`fork`** (`vfork`, `daemon`) | 2026-12-27 | The process is owned by the .NET runtime. Forking drops GC and JIT threads while keeping any locks they held. A Linux prototype required pre-launch runtime flags and retry loops; macOS forbids spawning threads after `fork`. Replaced by `posix_spawn`, `system`, `popen`, and `execve` |
| **Precompiled static libraries** beyond variadic calls | 2026-12-28 | Only variadic calls were approved among remaining machine-code library gaps |

Staged hosting features already delivered (not ruled out for future extensions): in-process execution with cancellation
and streams (stage 1, 2026-12-27), `ProgramNetwork` (stage 2, 2026-12-28), and `ProgramOptions.Mounts` including
in-memory files, mounted directories, overlays, registered executable programs, and custom filesystems (stage 3,
2026-12-31). Memory limits remain a potential future stage.

Implementation trade-offs that may be revisited:

| Choice | Reason |
|---|---|
| Threads only in host-addressed programs | Linear-memory programs have a single stack pointer and TLS block |
| Type-mismatched indirect calls trap | Relaxing checks slowed `qsort` by 10–20% |
| `mremap` always returns `ENOMEM` | Allocators fall back to copying; no tested program fails |
| No `SCM_RIGHTS`; unknown socket options refused | Failing explicitly is safer than silently ignoring unsupported behavior |
| `setuid`, `setsid`, and similar calls refused | The host application shares the OS process |

## What to do next

### What programs ask for

Based on two surveys:

- **Alpine packages:** 876 AArch64 projects in Alpine Linux 3.22 `main` (mostly C/C++ with musl; excluding 37 projects
  with >8 MB total package size), counting projects that *reference* each symbol (many include runtime fallbacks).
- **Tested programs:** ~25 large real-world programs built and run with Rilica.

| Function | Projects (of 876) | Tested programs blocked |
|---|---|---|
| `fork` (not planned) | 306 (35%) | `git` (`merge`, `stash`, `repack`), shell pipelines/substitutions (`a \| b`, `$(a)`), CPython `subprocess`, PostgreSQL server |
| `setuid` and related | 160 (18%; 143 also use `fork`) | None |
| `setsid`, `setpgid` | 159 (18%; all also use `fork`) | None |
| `dlopen` | 120 (14%) | PostgreSQL PL/pgSQL, Valkey Lua (works when statically linked), CPython extension modules |
| `setrlimit` (`RLIMIT_NOFILE`/`RLIMIT_CORE` supported) | 77 (9%) | CPython tests |
| `mlock` | 28 (3%) | None |
| `sched_setaffinity` | 19 (2%) | libuv tests |
| `timer_create` | 13 (1%) | None |
| `splice`, `tee` | 12 (1%) | None |
| `sched_setscheduler`, `sched_setparam` (refused by musl itself) | 12 (1%) | None |
| `fetestexcept` / `fesetround` | 3 / 0 | None |

- **No blockers:** 487 of 876 projects (56%) reference none of these (up from 394 before `statfs`/`mkfifo`/`getpriority`
  /`fchdir`/`sysinfo`, 412 before C++ exceptions [98 projects, 11%], 459 before terminal settings [128 projects, 15%; 23
  blocked solely by terminals], and 482 before `inotify` [33] and `timerfd` [15]).
- **Single blocker:** 40 projects require only `dlopen`, and 24 require only smaller syscalls (`setrlimit` and system
  admin calls).
- **Signal handlers:** 384 of 876 projects (44%) install signal handlers (supported, so excluded above).
- **C++ share:** In Alpine `community`, 1,523 of 4,425 native projects (34%) depend on `libstdc++`.

### A proposal

Tentative priority order based on impact and effort:

1. **C++ exceptions and Rust unwinding** *(implemented)* — zero measurable overhead in realistic non-throwing code
   (up to 9% JIT / 35% Native AOT in tight loops around potentially throwing calls).
2. **Terminal settings (`tcgetattr`, `tcsetattr`)** *(implemented on Linux, Arm64 macOS, and Windows)* — Intel macOS
   remains unsupported.
3. **In-assembly `dlopen`** — resolving modules linked into the same assembly by name (sufficient for PostgreSQL and
   Valkey modules; dynamically loading separate assemblies is a larger design problem).
4. **On demand** — launching external OS processes on Windows, and remaining `arm_neon.h` extensions.

## How this was found

- **IR:** Standalone textual LLVM IR functions (one per instruction, type, or intrinsic) compiled individually with
  `rilica compile` so errors do not mask one another.
- **`arm_neon.h`:** Generated C test calling every `arm_neon.h` function under clang 18.1.3 with all codegen extensions
  enabled.
- **Machine code:** Three-word test functions per encoding in `src/Rilica.AArch64/A64Encodings.g.cs` for the exposed CPU
  feature set.
- **System calls:** Diffed Linux 6.8 AArch64 `asm/unistd.h` against `src/Rilica.LinuxSyscalls/LinuxSyscallHost.SystemCalls.cs`
  and invoked each missing syscall directly; verified warnings against `eng/musl/unsupported.txt`.
- **Silent differences:** Small programs run on both Rilica and `qemu-aarch64-static` with output comparison.
- **Alpine counts:** `nm -D --undefined-only` across AArch64 binaries in Alpine packages, grouped by origin project
  (`APKINDEX`, `o:`).

Update the relevant row here whenever a change adds or removes a feature.
