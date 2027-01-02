<!-- Documentation style guide: see docs/Guidelines.md (Documentation / Writing style). -->

# What is supported

What Rilica compiles, what its hosts implement, what is missing, and how a missing feature shows. Use this page to
decide whether a program can run on Rilica and what to implement next. [design.md](design.md) explains how features work
and why; this page links there instead of repeating it.

The page describes commit `51674b7` (2026-12-28). It was derived from the code and by running it, not from memory; [How
this was found](#how-this-was-found) describes how to repeat that.

| Word | Meaning |
|---|---|
| **Yes** | Works, with tests |
| **Partly** | Works except for what is named |
| **No** | Missing. Nothing is decided against it |
| **Not planned** | [Decided against](#decided-against) by the project's owner |

## At a glance

| Feature | Status | Missing |
|---|---|---|
| C | Yes | 128-bit atomics; floating-point rounding modes ([C, C++ and Rust](#c-c-and-rust)) |
| C++ | Yes, for Linux | Exceptions for WebAssembly |
| Rust | Yes, for Linux | Backtraces, and processes that need `fork` ([C, C++ and Rust](#c-c-and-rust)) |
| [Builds of existing C projects](usage.md#building-existing-c-projects) | Partly, on Linux and macOS: Makefiles (tested with Lua 5.4.8, zlib 1.3.1, and BusyBox 1.37.0), Autoconf (GNU hello 2.12.1, GNU sed 4.9, Expat 2.7.1, and libpng 1.6.50), CMake (libdeflate 1.24, and libarchive 3.8.1 with zlib), Meson (pixman 0.44.2), and a `configure` of its own (nginx 1.28.0). On macOS, Lua, zlib, GNU hello, and Zstandard 1.5.7 were tested, but not Meson. A shared library becomes a .NET class library | Programs that link against a shared library |
| [C types in the exports of a library](design/typed-exports.md) | Partly: functions (also with variable arguments), variables, structures and unions (also by value), enumerations, arrays, function pointers, and macros with a value | Bit-fields; `long double` and 128-bit integers; C# methods as callbacks that have variable arguments or structures by value; macros with parameters |
| [Archive indexes](usage.md#archive-indexes) | Regular AArch64 Linux bitcode archives | Thin and mixed archives use the ordinary reader. |
| Vectors | Yes | Scalable vectors in the IR (SVE), and masked operations |
| `arm_neon.h` | Yes | Four small extensions and three kinds of ciphers ([AArch64](#aarch64)) |
| AArch64 assembly | Yes | 16-byte atomic operations; instructions that [the reported processor](design/aarch64.md#the-processor-that-a-program-finds) lacks; calls from assembly to callbacks from C# |
| Precompiled static C libraries | Partly | Libraries with `setjmp`, constructors, or thread-local variables; more is not planned. 26 of 39 tested libraries compile ([Objects of other compilers](#objects-of-other-compilers)) |
| Threads | Partly | Only in host-addressed programs |
| Files, memory, sockets, `epoll`, signals | Yes | Small things ([System calls](#system-calls)) |
| Starting programs (`posix_spawn`, `execve`) | Partly | Windows, except [programs that an application registers](design/linux-syscalls.md#programs-as-files) |
| `fork` | Not planned | |
| `dlopen` | No | |
| Terminal settings (`tcgetattr`) | Partly | Intel macOS: programs cannot read raw keypresses |
| Targets | | Only `wasm32-*`, `wasm64-*`, and `aarch64-*-linux-*`; any other target is an immediate error |

## How one finds out

A missing feature shows in one of these ways, listed from the earliest to the latest. The tables below use these names.

| Name | What happens |
|---|---|
| **Error** | `rilica compile` writes no assembly. It lists everything that it cannot compile with the functions that contain it ([What is not compiled](design/compiler-packaging.md#what-is-not-compiled)), or the undefined symbols. In a bitcode file every function counts, whether called or not; in machine code only the used ones do |
| **Warning** | The program compiles, and the warning names the function whose call cannot work ([Calls that cannot work](design/compiler-packaging.md#calls-that-cannot-work)). `--unsupported-calls error` turns these warnings into errors |
| **`ENOSYS`** | The system call fails, and `the system call N is not supported (ENOSYS)` is written once to standard error or to `LinuxSyscallHost.Log` |
| **Refused** | The call fails with another error (`ENOTSUP`, `EPERM`, `ENOMEM`), as on a Linux system that does not allow it. Usually nothing is logged |
| **Trap** | The running program ends with a .NET exception |
| **Silent** | The behavior differs from native without any message. All known cases are in [Different without a word](#different-without-a-word) |

## The IR

One function was compiled for each instruction, type, and intrinsic. Whatever is not named here compiles.

### Instructions and types

| Instruction or type | Supported | Result | Where it comes from |
|---|---|---|---|
| `invoke`, `landingpad`, `resume` | For `aarch64-*-linux-*`: [yes](design/compiler-memory-and-calls.md#exceptions-of-the-programs-language). For WebAssembly: no | Error | C++ with exceptions, Rust with `panic=unwind`, C's `cleanup` attribute with `-fexceptions` |
| `catchswitch`, `catchpad`, `catchret`, `cleanuppad`, `cleanupret` | No | Error | C++ for WebAssembly's native exceptions, and for Windows |
| `atomicrmw` with `uinc_wrap`, `udec_wrap`, `usub_cond`, `usub_sat` | No | Error | Hardly anything in C |
| Atomic operations on more than 8 bytes: `cmpxchg`, `atomicrmw`, `load atomic`, `store atomic` | No | Error. The last two compile in single-threaded programs and in unused functions | `_Atomic __int128`, `_Atomic long double`, lock-free lists that keep a counter beside a pointer |
| Integers of more than 128 bits: `udiv`, `sdiv`, `urem`, `srem`, `switch`, conversions from and to floating point, and all intrinsics (`ctpop`, `ctlz`, `bswap`, `abs`, `smax`, `fshl`, `uadd.sat`, `umul.with.overflow` ...) | No | Error | `_BitInt(256)`, which clang allows only with `-Xclang -fexperimental-max-bitint-width=256`. `--lto` creates such integers, but none with these operations were met |
| `va_arg` | No | Error | Nothing: clang emits its own code for it, which works |
| `bfloat` | No | Error | `__bf16`, and the functions of `arm_neon.h` that use it |
| Scalable vectors (`<vscale x 4 x i32>`) | No | Error | `arm_sve.h`, `-march=...+sve` |
| `target("aarch64.svcount")` | No | The compiler ends with `LLVM ERROR` without naming a function | `arm_sve.h` with SVE2.1 |
| `x86_fp80`, `ppc_fp128`, `x86_amx` | No | Error | Unsupported targets |
| Vectors in memory whose elements are not whole bytes (`<8 x i1>`, `<4 x i4>`, `<3 x i7>`, `<2 x i12>`) | No | Error | Hardly any C: clang stores all bits as one integer. Exceptions are a `_Bool` vector (`ext_vector_type(16)`) that takes the result of `__builtin_convertvector` or, in optimized code, is read from memory. LLVM also creates such a load for a vector of `bool`s that is read only to test single elements |
| Bitcasts from other types to `i1` vectors (`<8 x i8>` to `<64 x i1>`, `i8` to `<8 x i1>`), and from `i1` vectors to other vectors (`<16 x i1>` to `<2 x i8>`), `float`, or `double` | Only to extract single bits at constant indices | Error | Single bits: LLVM creates them from tests of several `bool` fields in Rust programs. Whole vectors: a `_Bool` vector (`ext_vector_type(8)`) in C that is read from memory |
| `ifunc` | No | Error | `__attribute__((ifunc))`, `target_clones` |

Also supported: integers up to 128 bits (including division), `half`, `fp128`, vectors of any other element type and
count, computed `goto`, `asm goto`, `musttail`, and the calling conventions that interpreters use.

### Intrinsics

Of 734 combinations of a target-independent intrinsic and a type, 516 compile (counted again on 2026-12-31). The others
are errors that name the intrinsic:

| Group | Intrinsics | Where they come from |
|---|---|---|
| Vectors with a mask or a length | `masked.load`, `masked.store`, `masked.gather`, `masked.scatter`, `masked.expandload`, `masked.compressstore`, all `vp.*`, `get.active.lane.mask`, `vscale`, `stepvector` | The vectorizer, for processors that have such instructions; not for plain ARMv8 or WebAssembly |
| Vector shuffles | `vector.reverse`, `vector.splice`, `vector.insert`, `vector.extract`, `vector.interleaveN`, `vector.deinterleaveN`, `vector.compress`, `matrix.*` | The same. For fixed-length vectors clang emits `shufflevector`, which is supported |
| Integers | `sshl.sat`, `ushl.sat`, `*.fix`, `*.fix.sat`; `*.with.overflow` on vectors | `_Sat`, `_Accum`, and `_Fract` of embedded C |
| Floating point | `frexp` (but the function `frexp()` works), `sincospi`; `canonicalize` on vectors; `modf` and `sincos` on `half` and on vectors; `powi` with a 64-bit exponent | `__builtin_frexp` |
| Floating-point environment | `get.rounding`, `set.rounding`, `get.fpenv`, `set.fpenv`, `get.fpmode`, `set.fpmode`, `arithmetic.fence` | `__builtin_flt_rounds`, `FLT_ROUNDS`, `-fprotect-parens` |
| Exceptions | `eh.*`, except `eh.typeid.for` for `aarch64-*-linux-*` | C++ |
| Counters | `readcyclecounter`, `readsteadycounter` | `__builtin_readcyclecounter`. In assembly `cntvct_el0` works |
| Named registers and the stack | `read_register`, `write_register`, `read_volatile_register`, `sponentry` | `__arm_rsr64`, `register ... asm("sp")`, `__builtin_sponentry` |
| Checks and annotations | `type.test`, `type.checked.load`, `annotation`, `ptr.annotation`, `allow.ubsan.check`, `ptrauth.*`, `hwasan.*`, `xray.*` | `-fsanitize=cfi`, `__attribute__((annotate))` in a function, arm64e |
| Run-time code generation | `init.trampoline`, `adjust.trampoline` | Nested functions, which clang does not support |
| Garbage collectors and other languages | `gcroot`, `experimental.stackmap`, `experimental.guard`, `experimental.deoptimize`, `localescape`, `memcpy.element.unordered.atomic` and similar, `stackguard` | Not C, C++, or Rust |

`coro.*` is not needed: clang lowers C++20 coroutines to plain functions first, and they run.

## C, C++ and Rust

| Feature | Supported | Result | Notes |
|---|---|---|---|
| C++ without exceptions | Yes | | With LLVM's libc++ as bitcode: the [.NET tool](usage.md#installing-rilica-as-a-net-tool) contains it, `eng/libcxx` builds it for Linux, and wasi-sdk's sysroot contains it for WebAssembly. Missing: `std::execution::par`, the time zones of `<chrono>`, `std::osyncstream`, `import std`, and with libc++ 18 and 19 `std::jthread` ([why](design/linux-syscalls.md#the-library-of-c-englibcxx)) |
| **C++ exceptions**, including destructors during unwinding | Partly | For WebAssembly: error (`landingpad`, `resume`) | For AArch64 Linux, [as .NET exceptions](design/compiler-memory-and-calls.md#exceptions-of-the-programs-language). An uncaught exception runs the destructors on its way before `std::terminate`. C# receives an `UnwindException` |
| **Rust** with `panic=unwind` (`catch_unwind`) or `panic=abort` | Yes | | For AArch64 Linux, with [`rilica cargo`](usage.md#rust-programs) and a rustc whose LLVM is not newer than Rilica's (23, as in Rust 1.101). Without optimization (`opt-level = 0`), only the `dev` profile and those that inherit from it |
| Rust backtraces (`RUST_BACKTRACE`, `std::backtrace`) | No | Empty, or `unsupported backtrace` | The unwinder reports no frames |
| `std::process::Command` with `uid`, `gid`, `groups`, or `pre_exec`, or with a changed `PATH` for a program named without a path | No | `ENOSYS` | Rust's `std` uses `fork` for these. Other commands work |
| Rust's unstable `carryless_mul` | No | Error (`llvm.clmul`) | |
| `setjmp`, `longjmp` | Yes | | [As .NET exceptions](design/compiler-memory-and-calls.md#going-back-to-a-place-setjmp-and-longjmp) |
| Threads (`pthread_create`) | Partly | Warning, then `EAGAIN` | Only in host-addressed programs. A linear-memory program has one thread |
| `_Thread_local` | Partly | **Silent**: one copy for all threads | One copy per thread in host-addressed programs. In linear-memory programs, and with `--state instance`, all threads share one; hosted programs do have one per thread |
| `pthread_key_create` destructors | Partly | **Silent**: not called | They run for the program's own threads, but not when [a thread that C# created](design/compiler-memory-and-calls.md#addresses-of-the-host) ends |
| Atomic integers, pointers, and floating point up to 64 bits | Yes | | Including `#pragma omp atomic` |
| `_Atomic __int128` and other 16-byte values | No | Error | .NET cannot read or change 16 bytes in one step ([why no lock](design/compiler-codegen.md#atomic-operations)). Loads and stores work in single-threaded programs |
| `fesetround`, `fetestexcept`, `FLT_ROUNDS` | No | **Silent**; `FLT_ROUNDS` is an error | Rounding is always to nearest and no flags are set, even with `#pragma STDC FENV_ACCESS ON` and `-ffp-exception-behavior=strict`, which compile |
| `dlopen` | No | Warning, then `NULL` | `dlerror` returns `Dynamic loading not supported` |
| A call through a pointer cast to another function type | No | Trap | Works if only pointer types differ. musl's `ftw` traps, because it calls a function of three arguments with four; use `nftw` |
| Integer division by zero, `INT_MIN / -1` | Undefined in C | Trap | AArch64 hardware returns 0 and `INT_MIN`; translated machine code does so too |
| Atomic operations at an unaligned address, as in a `packed` structure | Undefined in C | Trap on Arm64 (`DataMisalignedException`). **Silent** on x64 | On x64 it works within a cache line. A load across two lines can return half of each value, which native code did not show. clang 22 emits such a load like any other; where clang 18 sees that the field is `packed`, it calls `__atomic_load_8`, an undefined symbol |
| The `destructor` attribute | No | Linker warning | `atexit` handlers and the destructors of C++ static objects work |
| `ifunc`, `target_clones` | No | Error | clang 22 ignores `ifunc` for musl with a warning, which leaves an undefined symbol |
| Nested functions | No | clang rejects them | |
| `__builtin_return_address` | No | **Silent**: 0 | |
| `makecontext`, `swapcontext` | No | Error: undefined symbol | musl does not have them either |
| Inline assembly | Partly | Error with its text | For AArch64, [as machine code](design/aarch64.md#assembly-in-c). For WebAssembly, only reads and writes of a global and empty templates, which kernels contain |

## AArch64

### `arm_neon.h` and the other headers

Of the 4,257 functions that clang 18 can compile from its `arm_neon.h`, 3,995 compile. The other 262 are errors:

| Extension | Functions | Supported |
|---|---|---|
| Plain ARMv8, CRC32, RDM, DotProd, I8MM, FP16, AES, SHA-1, SHA-2, SHA-3 | | **Yes** |
| BF16 | `vbfdotq_f32`, `vbfmmlaq_f32`, `vld1_bf16`, and all others with `bfloat` | No |
| FCMA | `vcaddq_rot90_f32`, `vcmlaq_f32` | No |
| FHM | `vfmlalq_low_f16`, `vfmlslq_low_f16` | No |
| FRINTTS | `vrnd32xq_f32`, `vrnd64zq_f32` | No |
| SHA-512, SM3, SM4 | `vsha512hq_u64`, `vsm3ss1q_u32`, `vsm4eq_u32` | No |
| SVE, SME | `arm_sve.h`, `arm_sme.h` | No |

In `arm_acle.h`, `__jcvt`, `__rndr`, `__arm_rsr` and similar, and `__builtin_arm_ldrex` and `strex` are errors.

### Assembly and machine code

`rilica` reads AArch64 object files and translates them ([Machine code for
AArch64](design/aarch64.md#machine-code-for-aarch64-rilicaaarch64)). The supported instructions are those of [the
processor that a program finds](design/aarch64.md#the-processor-that-a-program-finds): ARMv8.0 with CRC32, LSE, RDM,
DotProd, I8MM, and FP16, plus AES, PMULL, SHA-1, and SHA-256 where the host has them. This covers 1,442 of Arm's 4,485
encodings.

| Instructions | Supported | Result |
|---|---|---|
| Unprivileged instructions of that processor | Yes, except the next row | |
| Atomic operations on 16 bytes (`casp` and `ldxp`/`stxp` of two `x` registers) | No | Error: .NET has no equivalent. An object for Armv8.4 or later uses plain `ldp` and `stp` instead, which are [two accesses](#different-without-a-word) |
| Privileged instructions (`hvc`, `smc`, `eret`, `msr` of a system register) | No | Error |
| Instructions of missing features (SVE, SME, SHA-512, SHA-3, SM3, SM4, BF16, FHM, FCMA, JSCVT, FRINTTS, LRCPC, pointer authentication other than hints, MTE, MOPS, CSSC, `rndr`) | No | Warning. When executed, they call the program's handler for `SIGILL`, as on such a processor. Without a handler, the program ends with an exception. Code that checks `getauxval` never reaches them |
| Rounding mode and flush-to-zero (`msr fpcr`) | No | Error for a constant, otherwise a trap |
| Floating-point status flags (`mrs fpsr`) | No | **Silent**: always 0 |
| `stxr` without a preceding `ldxr`, `msr tpidr_el0` | No | Error |
| Source lines | No | Stack traces show only the function |

SHA-3 works from C (`veor3q_u8`) but not from assembly, because the reported processor does not include it.

### Objects of other compilers

Precompiled static libraries from gcc or clang are translated in the same way (`--machine-code lift`, the default). Use
this for libraries without sources: bitcode is smaller and faster.

| Feature | Supported | Result |
|---|---|---|
| Calls in both directions, `malloc`, string functions, variables | Yes | |
| Calls of variadic functions such as `printf` and `open` | Yes | |
| `switch` through a table | Yes | Error for two rare forms, where the code does not show which table it uses or where the table ends. Trap for a form that compilers do not emit: overlapping two-byte entries read at any byte offset (`ldrh w9, [x10, x0]`) |
| A function defined by the program that is named `__stack_chk_fail`, `__cxa_throw`, `__cxa_rethrow`, or `_Unwind_Resume` and returns to machine code | No | Trap: these functions are assumed never to return |
| `setjmp`, thread-local variables (`.tdata`), constructors (`.init_array`), C++ templates (COMDAT), and landing pads | Not planned | Error. Rust's abort-only landing pads (from `extern "C"` functions) are accepted |
| Helpers from the compiler's own runtime library: `__int128` division (`__udivti3`), `long double` (`__floatditf`), `__clear_cache`, out-of-line atomics (`__aarch64_ldadd8_rel`) | Not planned | Error. `-mno-outline-atomics` avoids the last |
| Functions that only glibc has (`__printf_chk`, from `-D_FORTIFY_SOURCE`) | No | Error: undefined symbol |

Of 39 static libraries from Alpine 3.22, 26 compile completely. The others are stopped by:

- `setjmp` or `vfork`: libpng, FreeType, Lua, readline, libedit, and libarchive.
- Constructors: liblzma, libuv, libxml2, and OpenSSL's libcrypto.
- Thread-local variables: libjpeg.
- `__clear_cache`: PCRE2.
- A function that is mistaken for one that changes the stack: Oniguruma.

`--machine-code-missing trap` turns errors in single functions into traps, for libraries of which only a part is needed.

## System calls

`Rilica.LinuxSyscalls` implements 165 of the 317 system calls that Linux 6.8 has for AArch64
([The host of Linux system calls](design/linux-syscalls.md#the-host-of-linux-system-calls-rilicalinuxsyscalls)). The
other 152 return `ENOSYS`; each one was called to check.

### Answered

| Group | Calls | Limits |
|---|---|---|
| Files | `openat`, `close`, `read`, `write`, `readv`, `writev`, `pread64`, `pwrite64`, `preadv`, `pwritev`, `preadv2`, `pwritev2`, `lseek`, `sendfile`, `copy_file_range`, `ftruncate`, `truncate`, `fallocate`, `fsync`, `fdatasync`, `sync_file_range`, `sync`, `syncfs`, `fadvise64`, `readahead`, `memfd_create`, `dup`, `dup3`, `fcntl`, `flock`, `ioctl` | `ioctl` supports what [terminals](design/linux-syscalls.md#terminals) (not on Intel macOS) and sockets need. `preadv2` and `pwritev2` accept no flags (`EOPNOTSUPP`) |
| Paths | `newfstatat`, `fstat`, `faccessat`, `mkdirat`, `unlinkat`, `renameat`, `renameat2`, `linkat`, `symlinkat`, `readlinkat`, `mknodat`, `getdents64`, `getcwd`, `chdir`, `fchdir`, `statfs`, `fstatfs`, `fchmod`, `fchmodat`, `fchmodat2`, `fchown`, `fchownat`, `umask`, `utimensat` | `mknodat` creates pipes (`mkfifo`) and empty files; devices and sockets return `EPERM`. Files whose names are [not valid UTF-8](design/compiler-packaging.md#a-program-that-starts-by-itself) cannot be opened |
| Extended attributes | `getxattr` and the 11 others | Always `ENOTSUP`, as on a file system without them |
| Memory | `mmap`, `munmap`, `mprotect`, `madvise`, `msync`, `brk`, `mremap`, `shmget`, `shmat`, `shmctl`, `shmdt` | `MAP_FIXED` is refused (`ENOTSUP`), and so is every `mremap` (`ENOMEM`); C libraries copy instead. `mprotect` only affects mapped files and shared pages |
| Waiting | `epoll_create1`, `epoll_ctl`, `epoll_pwait`, `ppoll`, `pselect6`, `eventfd2`, `signalfd4`, `timerfd_create`, `timerfd_settime`, `timerfd_gettime`, `futex`, `nanosleep`, `clock_nanosleep` | Outside Linux, and in programs with a `ProgramNetwork`, setting the system clock does not affect a `timerfd` that is already set |
| Watching files | `inotify_init1`, `inotify_add_watch`, `inotify_rm_watch` | Only on Linux |
| Pipes and sockets | `pipe2`, `socket`, `socketpair`, `bind`, `listen`, `accept`, `accept4`, `connect`, `getsockname`, `getpeername`, `sendto`, `recvfrom`, `sendmsg`, `recvmsg`, `recvmmsg`, `setsockopt`, `getsockopt`, `shutdown` | Descriptors cannot be sent through a socket (`SCM_RIGHTS`). Unknown options are refused |
| Signals | `rt_sigaction`, `rt_sigprocmask`, `rt_sigpending`, `rt_sigsuspend`, `rt_sigtimedwait`, `rt_sigqueueinfo`, `sigaltstack`, `kill`, `tkill`, `tgkill`, `setitimer`, `getitimer` | [Signals that the program sends itself](design/linux-syscalls.md#signals) and, in standalone executables, [signals from other processes](design/linux-syscalls.md#signals-of-other-processes), which depend on the [OS](#by-system). The only timer is `ITIMER_REAL` |
| Processes | `execve`, `execveat`, `wait4`, `waitid`, `getpid`, `getppid`, `getpgid`, `getsid`, `exit`, `exit_group`; `posix_spawn` through a call number of the host's own | [Starting and waiting for programs](design/linux-syscalls.md#other-programs) does not work on Windows, except for [programs that an application registers](design/linux-syscalls.md#programs-as-files). `getpgid` and `getsid` know only the program itself and such programs there. `execveat` only with `AT_EMPTY_PATH` |
| Users | `getuid`, `geteuid`, `getgid`, `getegid`, `getresuid`, `getresgid`, `getgroups` | |
| Limits and usage | `prlimit64`, `getrusage`, `times`, `sysinfo` | Only the number of descriptors and the size of core files can be changed. Other limits accept their current value, otherwise `EPERM` |
| Scheduling | `getpriority`, `setpriority`, `sched_getscheduler`, `sched_setscheduler`, `sched_getparam`, `sched_setparam`, `sched_get_priority_max`, `sched_get_priority_min`, `sched_rr_get_interval`, `sched_getaffinity`, `getcpu`, `sched_yield`, `membarrier` | [What the OS supports](#by-system). musl uses `sched_setscheduler` and related calls for threads (`pthread_setschedparam`); its functions of those names always fail, on Linux too |
| Clocks and others | `clock_gettime`, `clock_getres`, `getrandom`, `uname`, `gettid`, `set_tid_address`, `prctl` | `prctl` supports only the thread's name |

### Not there

All of these return `ENOSYS`. The last column says whether the compiler warns about the C library's function; without a
warning, the failure only shows when the program runs. The table names those of the 152 calls that programs may use, and
one of each family.

| Group | Calls | Compiler warning |
|---|---|---|
| **Copying the process** (not planned) | `clone`, `clone3` | `fork`, `vfork`, `daemon`, `forkpty` |
| **Files** | `splice`, `tee`, `vmsplice`, `name_to_handle_at`, `open_by_handle_at` | Yes |
| | `openat2`, `close_range` | musl has no functions for them |
| | `statx`, `faccessat2`, `sendmmsg` | Not needed: musl falls back to other calls |
| **Events** | `fanotify_init`, `fanotify_mark` | Yes |
| | `epoll_pwait2`, `io_uring_*`, `io_*`, `pidfd_*` | musl has no functions for them |
| **Timers and clocks** | `timer_create` and related calls, `clock_settime`, `settimeofday`, `adjtimex`, `clock_adjtime` | Yes |
| **Users and sessions** | `setuid`, `setgid`, `setreuid`, `setregid`, `setresuid`, `setresgid`, `setfsuid`, `setfsgid`, `setgroups`, `setsid`, `setpgid` | Yes |
| | `capget`, `capset` | No: no musl header declares them, and libcap makes the calls itself |
| **Scheduling** | `sched_setaffinity` | Yes |
| | `sched_setattr`, `sched_getattr`, `ioprio_set`, `ioprio_get` | musl has no functions for them |
| **Memory** | `mlock`, `mlock2`, `mlockall`, `mincore`, `remap_file_pages` | Yes |
| | `memfd_secret`, `pkey_*`, `process_madvise` | musl has no functions for them |
| **Between processes** | `semget`, `msgget`, `mq_open` and related calls, `process_vm_readv`, `process_vm_writev` | Yes |
| | `get_robust_list`, `futex_waitv` | No. `pthread_mutexattr_setrobust` and `setprotocol` fail |
| **The system** | `mount`, `umount2`, `chroot`, `unshare`, `setns`, `ptrace`, `personality`, `sethostname`, `setdomainname`, `reboot`, `swapon`, `swapoff`, `quotactl`, `acct`, `vhangup`, `syslog` (`klogctl`) | Yes |
| | `pivot_root`, `seccomp`, `bpf`, `perf_event_open`, `init_module`, `landlock_*`, `userfaultfd`, `add_key`, `mbind` and the other NUMA calls | musl has no functions for them |

- Where a family starts with one call (`fanotify_init`, `mq_open`), only that call triggers the warning, because
  programs cannot reach the others without it.
- Programs make calls for which musl has no function by number (`syscall`). Nothing detects these before the program
  runs.
- `eng/musl/unsupported.txt` lists the functions that trigger a warning. It includes `sem_open`, which works within one
  process.

### By system

| Feature | Linux x64, Arm64 | macOS Arm64 | macOS x64 | Windows |
|---|---|---|---|---|
| Starting programs of the OS | Yes | Yes | No | No: `ENOSYS` |
| [Signals from other processes](design/linux-syscalls.md#signals-of-other-processes), in standalone executables | Yes | Yes, except `SIGUSR1` | No | Console events only: Ctrl+C (`SIGINT`), Ctrl+Break (`SIGQUIT`), closing the window (`SIGHUP`), shutdown (`SIGTERM`), and [window resizes](design/linux-syscalls.md#the-windows-console) (`SIGWINCH`) |
| [Terminal settings](design/linux-syscalls.md#terminals) (`tcgetattr`, `tcsetattr`), `/dev/tty` | Yes | Yes | No | [Yes](design/linux-syscalls.md#the-windows-console), without job control |
| [Devices](design/linux-syscalls.md#windows-paths-and-console) `/dev/null`, `zero`, `full`, `random`, `urandom` | The system's | The system's, which has no `full` | The same | Yes |
| [Files that Linux programs expect](design/linux-syscalls.md#files-that-linux-programs-expect): time zones, `/etc/passwd`, `/etc/services`, `/etc/resolv.conf`, `/proc/self/exe` | The system's | The system's, with the program's user added to `/etc/passwd`, and `/proc/self/exe` | The same (not run) | Yes. Most other files of `/proc` and `/etc` are missing |
| Creating pseudo-terminals (`openpty`) | Yes | No: `ENOTTY` | No | No |
| [File-backed mappings](design/linux-syscalls.md#memory) (`mmap` of a descriptor), and file locks between processes | Yes | Yes | No: mapping a file fails (`ENODEV`), and with it SQLite's `PRAGMA journal_mode=WAL` fails with an I/O error. Every requested lock is granted, which is safe only while no other process has the file open | Yes; file-backed mappings only in host-addressed programs |
| [Named semaphores and shared memory](design/linux-syscalls.md#memory) (`sem_open`, `shm_open`) | Yes; semaphores only within the process | The same | No: `ENOENT` | The same as Linux, but only in host-addressed programs |
| Shared memory segments with a key (`shmget`) | The system's | Within the process | Within the process | Within the process |
| Sockets, `epoll` | The system's | [Through `poll`](design/linux-syscalls.md#where-the-system-is-not-linux) | No sockets except `socketpair` (`EAFNOSUPPORT`); `epoll` works (not run) | Through `WSAPoll` |
| Watching files (`inotify`) | The system's | No: `ENOSYS`, without a compiler warning | The same | The same |
| Network interfaces, `AF_NETLINK`, `AF_PACKET`, `cmsg` | Yes, except in a program with a `ProgramNetwork` | No | No | No |
| [In-process network](design/linux-syscalls.md#a-network-inside-of-an-application) | TCP; UDP uses the system's network | The same | The same, but only for connections inside the process | The same |
| [File systems of the application](design/linux-syscalls.md#file-systems-that-an-application-provides) (`ProgramOptions.Mounts`): files in memory, directories at other paths, overlays, [custom file systems](design/linux-syscalls.md#custom-file-systems). Except in directories: no named pipes, devices, sockets, or `inotify`. OS child processes do not see mounts | Yes | Yes | Yes, except `MAP_SHARED` of files in memory and in custom file systems, and any `mmap` of files in directories (also as layers of an overlay) and of streams that cannot seek | Yes |
| [Programs as files](design/linux-syscalls.md#programs-as-files) (`MemoryFileSystem.AddProgram`), started with `posix_spawn`, `system`, `popen`, or `execve`. No stop signals | Yes | Yes | Yes (not run) | Yes |
| File modes and owners | Yes | Yes | Yes | Only whether a file is writable |
| Named pipes (`mkfifo`) | Yes | Yes | Yes | No: `EPERM` |
| File system space (`statfs`) | Yes | Yes | No: `ENOSYS` | Yes, except the number of files |
| Anonymous in-memory files (`memfd_create`) | Yes, with seals | A temporary file without seals (`EINVAL`) | As on Arm64 | The same |
| In-kernel copies (`copy_file_range`) | Where the file system supports them | No: the host copies the bytes | No | No |
| Priorities (`nice`, `setpriority`) | Per thread | Per process, in standalone executables | No: remembered only | Per process, in standalone executables, mapped to the five Windows priority classes |
| Scheduling policies (`pthread_setschedparam`) | What the user is allowed to do | Only the default policy, otherwise `EPERM` | The same | The same |
| Core files (`RLIMIT_CORE`) | The process's limit, in standalone executables | The same | No: remembered only | Remembered only |
| Memory, load, and process count (`sysinfo`) | Yes | Yes | Memory only | All except the load |
| Symbolic links | Yes | Yes | Yes | Where the user may create them |

### WASI

`Rilica.Wasi` has all 45 functions of `wasi_snapshot_preview1`. `path_link`, `path_symlink`, `proc_raise`, and the four
socket functions return `ENOTSUP`. Threads (`wasm32-wasip1-threads`) are missing: nothing starts one. In WebAssembly
objects that are not bitcode, vectors (`v128`), exceptions, and threads are errors.

## Different without a word

Nothing reports these differences, neither at compile time nor at run time.

| Code | What happens | Notes |
|---|---|---|
| Machine code for Armv8.4 or later that loads or stores an `_Atomic __int128` | clang emits a plain `ldp`, which such a processor executes in one step. Here it is two 8-byte accesses: with one writing and one reading thread, 11,081 of 20,000,000 reads returned half of each value | The instruction is the same as for any two registers, so it cannot be detected. As bitcode, or for an older processor, it is an error |
| `fesetround` | Returns 0 (success) and changes nothing. Results are rounded to nearest | |
| `fetestexcept` | Always 0: division by zero and overflow are not reported | |
| `mprotect` of memory without a file | Returns 0 without changing the memory. Guard pages do not guard | On purpose ([why](design/linux-syscalls.md#memory)) |
| A handler for `SIGSEGV` | Accepted but never called: an access near null ends the program with a .NET exception | |
| A handler for `SIGILL`, `SIGTRAP`, `SIGABRT`, `SIGBUS`, `SIGFPE`, `SIGSEGV`, `SIGPIPE`, `SIGSTKFLT`, real-time signals, or (on macOS) `SIGUSR1`, when another process sends the signal | Accepted but never called: .NET or the host needs the signal | Handlers do run for these signals when the program sends them to itself. [Signals of other processes](design/linux-syscalls.md#signals-of-other-processes) lists the other differences |
| A handler for any signal from another process on Intel macOS | Accepted but never called: `kill` and Ctrl+C terminate the process | |
| `__builtin_return_address(0)` | Returns 0 | |
| A program that generates machine code (`mmap` with `PROT_EXEC`) | The pages exist, but the first call into them traps | Disable the program's JIT, for example PCRE2's |
| A garbage collector that scans the stack | In linear-memory programs it misses pointers that are held only in CIL locals; MicroPython loses objects this way. In host-addressed programs it finds them, except pointers copied (`memcpy`) into an array of variable size with 16- or 32-bit elements (`int a[n]`) | [Why](design/compiler-memory-and-calls.md#the-stack) |
| Thread-local variables shared by threads, and `pthread_key_create` destructors that do not run | See [C, C++ and Rust](#c-c-and-rust) | |
| A signaling NaN constant (`__builtin_nansf("5")`) of type `float` or `half` | Becomes a quiet NaN (0x7fc00005 instead of 0x7f800005), in code and in the program's data. `double` constants are unchanged | A bug: constants pass through the compiler as `double` |
| `a * b + c` | Rounded twice, where native AArch64 code uses `fmadd`. `-ffp-contract=off` makes native code do the same | On purpose |
| `expl`, `logl`, `powl` | Have the 53-bit precision of a `double`. `sinl` and `sqrtl` have full precision | As in wasi-libc |

## Decided against

The project's owner decided against these. Do not start them without being asked:

| Feature | Decided | What was known then |
|---|---|---|
| **`fork`** and what is built on it (`vfork`, `daemon`) | 2026-12-27 | The process belongs to .NET. A forked copy has only one thread: the threads that collect garbage and compile methods are missing, and locks that they held stay locked. A trial on Linux worked, but only with a .NET setting made before the process starts, and by retrying until every other thread sleeps; on macOS a copy cannot start threads at all. `posix_spawn`, `system`, `popen`, and `execve` were implemented instead ([Other programs](design/linux-syscalls.md#other-programs)) |
| **Precompiled static libraries** beyond variadic calls | 2026-12-28 | Of the missing features, only variadic calls were chosen |

The owner chose these as stages, so the rest is not decided against.
[Programs inside an application](design/linux-syscalls.md#a-program-inside-of-an-application) can be run and stopped,
and have their own streams (first stage, 2026-12-27).
[An in-process network](design/linux-syscalls.md#a-network-inside-of-an-application) was the second (2026-12-28).
[File systems of the application](design/linux-syscalls.md#file-systems-that-an-application-provides) are the third
(requested 2026-12-31): in-memory files, mounted directories, overlays, programs registered as executable files,
and custom file systems exist. A memory limit is a later stage that waits for a request.

The following were chosen during implementation. The owner was not asked, or not about this alone, so each can change:

| Choice | Reason |
|---|---|
| Threads only in host-addressed programs | A linear-memory program has one stack pointer and one set of thread-local variables |
| A call through a pointer of another type traps | Allowing it slowed down every call: `qsort` took 10 to 20% longer |
| `mremap` is always refused | C libraries copy instead, and no tested program fails because of it |
| No descriptors through sockets; unknown options are refused | An error is better than a program that relies on a missing feature |
| `setuid`, `setsid`, and similar are refused | The process also belongs to the application |

## What to do next

### What programs ask for

Two surveys show what programs need:

- **Alpine packages:** the 876 projects of Alpine Linux 3.22's `main` for AArch64 (mostly C and C++, linked with musl)
  that contain machine code, without 37 whose packages exceed 8 MB in total. The count is the number of projects with a
  program or library that **refers to** a function of the group. It does not show whether the program is useful without
  it; many have a fallback.
- **Tested programs:** about 25 large programs that were built with Rilica and run.

| Function | Projects of 876 | Tested programs that stop there |
|---|---|---|
| `fork` (not planned) | 306 (35%) | git's `merge`, `stash`, `repack`; a shell's `a \| b` and `$(a)`; CPython's `subprocess`; PostgreSQL as a server |
| `setuid` and similar | 160 (18%), 143 of them with `fork` | None |
| `setsid`, `setpgid` | 159 (18%), all with `fork` | None |
| `dlopen` | 120 (14%) | PostgreSQL's PL/pgSQL, Valkey's Lua (works when linked in), CPython's extension modules |
| `setrlimit` (descriptors and core files are supported) | 77 (9%) | CPython's tests |
| `mlock` | 28 (3%) | None |
| `sched_setaffinity` | 19 (2%) | libuv's tests |
| `timer_create` | 13 (1%) | None |
| `splice`, `tee` | 12 (1%) | None |
| `sched_setscheduler`, `sched_setparam`, which musl itself refuses | 12 (1%) | None |
| `fetestexcept` and similar; `fesetround` | 3; 0 | None |

- **Nothing missing:** 487 of the 876 projects (56%) refer to none of these. The number was 394 before `statfs`,
  `mkfifo`, `getpriority`, `fchdir`, `sysinfo`, and related calls were added, 412 before C++ exceptions, which 98
  projects (11%) use, 459 before terminal settings, which 128 projects (15%) use, and 482 before `inotify` (33 projects)
  and `timerfd` (15). For 23 projects, terminal settings were the only thing missing.
- **One thing missing:** 40 projects need only `dlopen`, and 24 only some of the small system calls (from `setrlimit`
  on, and those for system administration).
- **Signal handlers:** 384 of the 876 projects (44%) install them. They are supported, so the table does not list them.
- **C++:** Alpine's `community` uses more C++ than `main`: 1,523 of 4,425 projects with machine code (34%) depend on
  libstdc++, according to their packages.

### A proposal

Nothing here is decided. The order follows the counts above and the estimated effort.

1. **C++ exceptions and Rust's unwinding.** The largest gap without a workaround. Both work now
   ([how](design/compiler-memory-and-calls.md#exceptions-of-the-programs-language)). Where nothing throws, they cost no
   measurable time in realistic programs, and up to 9% (JIT) or 35% (Native AOT) in small loops around a call that may
   throw.
2. **Terminal settings** (`tcgetattr`, `tcsetattr`), which programs need to read keys as they are pressed. They work now
   on Linux, Arm64 macOS ([how](design/linux-syscalls.md#terminals)), and Windows
   ([how](design/linux-syscalls.md#the-windows-console)). Intel macOS is still missing.
3. **`dlopen` of modules that were compiled with the program**: a module in the same assembly, found by its name. This
   is enough for PostgreSQL's and Valkey's modules. Separately compiled modules are a larger question: their functions,
   their memory, and the symbols that they share with the program.
4. **On demand**: starting other programs on Windows, and the rest of `arm_neon.h`.

## How this was found

- **The IR**: a textual LLVM IR file with one function for each instruction, type, or intrinsic, each compiled alone by
  `rilica compile`, so that no error hides another. To check your own program, compile it: `rilica compile` reports
  everything that is missing.
- **`arm_neon.h`**: a C function that calls each function of the header with its own types, compiled by clang 18.1.3
  with all extensions for which it generates code.
- **Machine code**: three words for each encoding of `src/Rilica.AArch64/A64Encodings.g.cs` for the processor that
  programs find, given to `rilica` in a function of their own.
- **System calls**: the numbers of Linux 6.8's `asm/unistd.h` for AArch64 without those of the `switch` in
  `src/Rilica.LinuxSyscalls/LinuxSyscallHost.SystemCalls.cs`; then a program that makes each of those by `syscall`. For
  the warnings, `eng/musl/unsupported.txt` was compared with a program that calls the others.
- **Silent differences**: small programs, run by Rilica and by `qemu-aarch64-static`, with their output compared.
- **Project counts**: `nm -D --undefined-only` of all AArch64 files in Alpine's packages, grouped by the project of each
  package (`APKINDEX`, `o:`).

A change that adds or removes a feature must update its row here.
